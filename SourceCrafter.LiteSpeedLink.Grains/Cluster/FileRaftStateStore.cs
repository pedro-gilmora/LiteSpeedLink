using System.Buffers;

using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

// Registros append-only; cada commit escribe los estados staged y hace Flush(true). Al abrir se compacta a un registro por particion
// (mas la encarnacion maxima), con fichero temporal y File.Move, asi que el fichero no crece sin limite entre reaperturas.
public sealed class FileRaftStateStore : IRaftStateStore
{
    const byte HardStateKind = 1;
    const byte IncarnationKind = 2;

    readonly string _path;
    readonly object _lock = new();
    // Guardado por _lock.
    readonly Dictionary<(int Unit, int Partition), HardState> _durable = new();
    readonly Dictionary<(int Unit, int Partition), HardState> _staged = new();
    long _stageSeq;
    long _flushedSeq;
    // Guardado por _ioGate: escrituras, fsync y el lote del commit en curso.
    readonly SemaphoreSlim _ioGate = new(1, 1);
    readonly ArrayBufferWriter<byte> _writer = new();
    readonly Dictionary<(int Unit, int Partition), HardState> _batch = new();
    readonly FileStream _file;
    long _incarnation;
    Exception? _fault;
    int _commitCount;

    public FileRaftStateStore(string path)
    {
        _path = path;
        if (File.Exists(path)) Replay(File.ReadAllBytes(path));
        Compact();
        _file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
    }

    // Flushes que han escrito datos (los commits sin nada staged no cuentan).
    public int CommitCount => Volatile.Read(ref _commitCount);

    public HardState Load(int unit, int partition)
    {
        lock (_lock) return _durable.TryGetValue((unit, partition), out var state) ? state : default;
    }

    public void Stage(int unit, int partition, HardState state)
    {
        // Los registros codifican sin signo; un valor negativo rompería la relectura y se tomaría por corte.
        ArgumentOutOfRangeException.ThrowIfNegative(unit);
        ArgumentOutOfRangeException.ThrowIfNegative(partition);
        ArgumentOutOfRangeException.ThrowIfNegative(state.CurrentTerm);
        ArgumentOutOfRangeException.ThrowIfNegative(state.VotedFor);
        lock (_lock)
        {
            _staged[(unit, partition)] = state;
            _stageSeq++;
        }
    }

    public bool HasStaged
    {
        get { lock (_lock) return _staged.Count > 0; }
    }

    public async ValueTask CommitAsync(CancellationToken token)
    {
        long target;
        lock (_lock)
        {
            target = _stageSeq;
            if (_flushedSeq >= target) return;
        }

        await _ioGate.WaitAsync(token);
        try
        {
            ThrowIfFaulted();
            long covered;
            lock (_lock)
            {
                // Un flush que ya corria pudo cubrir este Stage mientras esperabamos el gate.
                if (_flushedSeq >= target) return;
                covered = _stageSeq;
                _batch.Clear();
                foreach (var entry in _staged) _batch.Add(entry.Key, entry.Value);
            }

            if (_batch.Count > 0)
            {
                _writer.Clear();
                foreach (var entry in _batch) AppendHardState(_writer, entry.Key, entry.Value);
                Persist();
                Interlocked.Increment(ref _commitCount);
            }

            lock (_lock)
            {
                foreach (var entry in _batch)
                {
                    _durable[entry.Key] = entry.Value;
                    // Si un Stage posterior dejo el mismo valor ya es durable; si cambio, se conserva para el siguiente commit.
                    if (_staged.TryGetValue(entry.Key, out var staged) && staged == entry.Value) _staged.Remove(entry.Key);
                }
                _flushedSeq = covered;
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public long NextIncarnation()
    {
        _ioGate.Wait();
        try
        {
            ThrowIfFaulted();
            _writer.Clear();
            AppendIncarnation(_writer, _incarnation + 1);
            Persist();
            return ++_incarnation;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _ioGate.WaitAsync();
        try
        {
            await _file.DisposeAsync();
        }
        finally
        {
            _ioGate.Release();
        }
    }

    // Lee registros completos; el primero que no se puede decodificar (corte a mitad de escritura) descarta el resto.
    void Replay(ReadOnlySpan<byte> source)
    {
        while (!source.IsEmpty)
        {
            ReadOnlySpan<byte> record = source;
            try
            {
                switch (Varint.ReadByte(ref record))
                {
                    case HardStateKind:
                        int unit = ReadInt(ref record);
                        int partition = ReadInt(ref record);
                        long term = (long)Varint.Read(ref record);
                        int votedFor = ReadInt(ref record);
                        _durable[(unit, partition)] = new HardState(term, votedFor);
                        break;
                    case IncarnationKind:
                        _incarnation = Math.Max(_incarnation, (long)Varint.Read(ref record));
                        break;
                    default:
                        return;
                }
            }
            catch (InvalidDataException)
            {
                return;
            }
            source = record;
        }
    }

    void Compact()
    {
        _writer.Clear();
        if (_incarnation > 0) AppendIncarnation(_writer, _incarnation);
        foreach (var entry in _durable) AppendHardState(_writer, entry.Key, entry.Value);

        string temp = _path + ".compact";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(_writer.WrittenSpan);
            file.Flush(true);
        }
        File.Move(temp, _path, overwrite: true);
    }

    // Llamar con _ioGate tomado. Un fallo deja el almacen inutilizable: un registro a medias seguido de mas escrituras
    // se perderia al releer, asi que no se reintenta.
    void Persist()
    {
        try
        {
            _file.Write(_writer.WrittenSpan);
            _file.Flush(true);
        }
        catch (Exception ex)
        {
            _fault = ex;
            throw;
        }
    }

    void ThrowIfFaulted()
    {
        if (_fault is not null) throw new InvalidOperationException("Almacen de estado Raft inutilizable tras un fallo de escritura.", _fault);
    }

    static void AppendHardState(ArrayBufferWriter<byte> writer, (int Unit, int Partition) key, HardState state)
    {
        Varint.WriteByte(writer, HardStateKind);
        Varint.Write(writer, (ulong)key.Unit);
        Varint.Write(writer, (ulong)key.Partition);
        Varint.Write(writer, (ulong)state.CurrentTerm);
        Varint.Write(writer, (ulong)state.VotedFor);
    }

    static void AppendIncarnation(ArrayBufferWriter<byte> writer, long incarnation)
    {
        Varint.WriteByte(writer, IncarnationKind);
        Varint.Write(writer, (ulong)incarnation);
    }

    static int ReadInt(ref ReadOnlySpan<byte> source)
    {
        ulong value = Varint.Read(ref source);
        if (value > int.MaxValue) throw new InvalidDataException("Valor fuera de rango.");
        return (int)value;
    }
}
