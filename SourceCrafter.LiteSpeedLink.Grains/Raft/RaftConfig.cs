using System.Buffers;

using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Raft;

/// <summary>
/// Configuracion de un grupo Raft (P4): votantes, aprendices (reciben el log; no votan, no hacen campana ni cuentan para commit, lease o
/// CheckQuorum) y el epoch de la topologia que la pidio. Va completa en cada entry <see cref="RaftEntryKind.Config"/> y en la cabecera de
/// cada snapshot. Cambios de un servidor (tesis de Ongaro, 4.1): ver <see cref="RaftNode.ProposeConfig"/>.
/// </summary>
public sealed class RaftConfig
{
    readonly int[] _voters;
    readonly int[] _learners;

    public RaftConfig(long epoch, IReadOnlyList<int> voters, IReadOnlyList<int>? learners = null)
    {
        ArgumentNullException.ThrowIfNull(voters);
        ArgumentOutOfRangeException.ThrowIfNegative(epoch);
        if (voters.Count < 1) throw new ArgumentException("A Raft configuration needs at least one voter.", nameof(voters));
        _voters = [.. voters];
        _learners = learners is null ? [] : [.. learners];
        for (int i = 0; i < _voters.Length + _learners.Length; i++)
        {
            int id = i < _voters.Length ? _voters[i] : _learners[i - _voters.Length];
            if (id < 1) throw new ArgumentException("Raft node ids must be >= 1.", nameof(voters));
            for (int j = 0; j < i; j++)
                if ((j < _voters.Length ? _voters[j] : _learners[j - _voters.Length]) == id)
                    throw new ArgumentException($"Raft node {id} appears twice in a configuration.", nameof(voters));
        }

        Epoch = epoch;
    }

    public long Epoch { get; }

    public IReadOnlyList<int> Voters => _voters;

    public IReadOnlyList<int> Learners => _learners;

    public bool IsVoter(int id) => Array.IndexOf(_voters, id) >= 0;

    public bool IsLearner(int id) => Array.IndexOf(_learners, id) >= 0;

    public bool IsMember(int id) => IsVoter(id) || IsLearner(id);

    /// <summary>Mismos votantes y aprendices (el orden no cuenta) y mismo epoch.</summary>
    public bool SameAs(RaftConfig other) =>
        Epoch == other.Epoch && _voters.Length == other._voters.Length && _learners.Length == other._learners.Length
        && _voters.All(other.IsVoter) && _learners.All(other.IsLearner);

    /// <summary>
    /// Un solo cambio de servidor respecto a esta: anadir un aprendiz, promover un aprendiz a votante o quitar un miembro; el epoch no
    /// baja y quedan al menos 3 votantes. Un cambio de mas de un servidor podria juntar dos mayorias disjuntas.
    /// </summary>
    public bool IsSingleChangeTo(RaftConfig next)
    {
        if (next.Epoch < Epoch || next._voters.Length < 3) return false;
        int votersAdded = next._voters.Count(id => !IsVoter(id)), votersRemoved = _voters.Count(id => !next.IsVoter(id));
        int learnersAdded = next._learners.Count(id => !IsLearner(id)), learnersRemoved = _learners.Count(id => !next.IsLearner(id));
        return (votersAdded, votersRemoved, learnersAdded, learnersRemoved) switch
        {
            (0, 0, 1, 0) => !IsMember(next._learners.First(id => !IsLearner(id))),
            (1, 0, 0, 1) => IsLearner(next._voters.First(id => !IsVoter(id))),
            (0, 1, 0, 0) or (0, 0, 0, 1) => true,
            _ => false,
        };
    }

    public override string ToString() => $"e{Epoch} voters [{string.Join(',', _voters)}] learners [{string.Join(',', _learners)}]";

    public void Write(IBufferWriter<byte> writer)
    {
        Varint.Write(writer, (ulong)Epoch);
        Varint.Write(writer, (ulong)_voters.Length);
        foreach (int id in _voters) Varint.Write(writer, (ulong)id);
        Varint.Write(writer, (ulong)_learners.Length);
        foreach (int id in _learners) Varint.Write(writer, (ulong)id);
    }

    public byte[] Encode()
    {
        var writer = new ArrayBufferWriter<byte>(16);
        Write(writer);
        return writer.WrittenSpan.ToArray();
    }

    public static RaftConfig Read(ref ReadOnlySpan<byte> source)
    {
        ulong epoch = Varint.Read(ref source);
        if (epoch > long.MaxValue) throw new InvalidDataException("Epoch de configuracion invalido.");
        int[] voters = ReadIds(ref source);
        int[] learners = ReadIds(ref source);
        try
        {
            return new RaftConfig((long)epoch, voters, learners);
        }
        catch (ArgumentException e)
        {
            throw new InvalidDataException("Configuracion Raft invalida.", e);
        }
    }

    public static RaftConfig Decode(ReadOnlySpan<byte> data)
    {
        RaftConfig config = Read(ref data);
        if (!data.IsEmpty) throw new InvalidDataException("Bytes sobrantes tras la configuracion Raft.");
        return config;
    }

    /// <summary>Datos del llamador de un snapshot: lo que sigue a la cabecera de configuracion (<see cref="RaftNode.SnapshotHeader"/>).</summary>
    public static ReadOnlyMemory<byte> SnapshotBody(ReadOnlyMemory<byte> snapshotData)
    {
        ReadOnlySpan<byte> source = snapshotData.Span;
        Read(ref source);
        return snapshotData[(snapshotData.Length - source.Length)..];
    }

    static int[] ReadIds(ref ReadOnlySpan<byte> source)
    {
        int count = Varint.ReadCount(ref source);
        // Un grupo Raft real tiene unos pocos miembros: un recuento enorme es un dato corrupto, no una asignacion.
        if (count > 255) throw new InvalidDataException("Configuracion Raft con demasiados miembros.");
        var ids = new int[count];
        for (int i = 0; i < count; i++)
        {
            ulong id = Varint.Read(ref source);
            if (id is 0 or > int.MaxValue) throw new InvalidDataException("Id de nodo invalido en la configuracion Raft.");
            ids[i] = (int)id;
        }

        return ids;
    }
}
