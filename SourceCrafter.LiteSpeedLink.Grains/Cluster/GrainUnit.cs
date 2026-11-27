using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

// Lo que el host necesita de una unidad sin conocer sus tipos genericos.
internal interface IGrainUnitRuntime
{
    int Unit { get; }

    int LiveReplicas { get; }

    bool Deliver(int partition, RaftMessage message);

    void TickAll();

    ValueTask CloseAsync();
}

/// <summary>
/// Particiones de una unidad de grains en este host. Las replicas se crean al primer uso (llamada o mensaje Raft), solo en las
/// particiones de las que este host es replica. Una replica caida se sustituye por otra nueva (encarnacion nueva, log vacio:
/// vuelve como aprendiz).
/// </summary>
public sealed class GrainUnit<TKey, TCodec, TState, TStateCodec> : IGrainUnitRuntime
    where TKey : notnull, IEquatable<TKey>
    where TCodec : struct, IKeyCodec<TKey>
    where TStateCodec : struct, IStateCodec<TState>
{
    readonly GrainsHost _host;
    readonly GrainUnitOptions _options;
    readonly PartitionOptions _partitionOptions;
    readonly bool[] _member;
    readonly PartitionReplica<TKey, TCodec, TState, TStateCodec>?[] _replicas;

    // Creacion, sustitucion y cierre van bajo este cerrojo; la lectura de _replicas no.
    readonly object _gate = new();
    volatile bool _closed;
    int _live;

    internal GrainUnit(GrainsHost host, int unit, GrainUnitOptions options, PartitionOptions partitionOptions)
    {
        _host = host;
        _options = options;
        _partitionOptions = partitionOptions;
        Unit = unit;
        _replicas = new PartitionReplica<TKey, TCodec, TState, TStateCodec>?[options.Partitions];
        _member = new bool[options.Partitions];
        Span<int> ranks = stackalloc int[options.Replicas];
        for (int partition = 0; partition < options.Partitions; partition++)
        {
            Placement.Replicas(host.Topology, unit, partition, ranks);
            _member[partition] = ranks.Contains(host.SelfIndex);
        }
    }

    public int Unit { get; }

    public int Partitions => _options.Partitions;

    public int Replicas => _options.Replicas;

    public int LiveReplicas => Volatile.Read(ref _live);

    // Diagnostico: particiones cuya replica local se cree lider ahora mismo.
    public int LedPartitions
    {
        get
        {
            int led = 0;
            for (int i = 0; i < _replicas.Length; i++)
            {
                if (Volatile.Read(ref _replicas[i]) is { IsLeader: true })
                {
                    led++;
                }
            }

            return led;
        }
    }

    public int PartitionOf(TKey key) => Placement.Partition<TKey, TCodec>(key, _options.Partitions);

    public bool IsReplica(int partition) => _member[partition];

    // Diagnostico: la replica viva de la particion, o null si no se ha creado (o el host esta cerrado).
    public PartitionReplica<TKey, TCodec, TState, TStateCodec>? Replica(int partition) => Volatile.Read(ref _replicas[partition]);

    /// <summary>
    /// Calcula la particion y entrega la llamada a su replica (creandola si hace falta). Un host que no es replica, o cerrado,
    /// responde NotLeader(0).
    /// </summary>
    public ValueTask<GrainReply> InvokeAsync(CallRequest<TKey> request, GrainHandler<TKey, TState> handler, ReadOnlyMemory<byte> args, CancellationToken token)
    {
        int partition = PartitionOf(request.Key);
        if (!_member[partition] || GetOrCreate(partition) is not { } replica)
        {
            return new ValueTask<GrainReply>(new GrainReply(CallStatus.NotLeader, 0, 0, 0, default));
        }

        return replica.InvokeAsync(request, handler, args, token);
    }

    // false: particion fuera de rango o ajena, o host cerrado.
    bool IGrainUnitRuntime.Deliver(int partition, RaftMessage message)
    {
        if ((uint)partition >= (uint)_member.Length || !_member[partition] || GetOrCreate(partition) is not { } replica)
        {
            return false;
        }

        replica.Deliver(message);
        return true;
    }

    void IGrainUnitRuntime.TickAll()
    {
        for (int i = 0; i < _replicas.Length; i++)
        {
            Volatile.Read(ref _replicas[i])?.Tick();
        }
    }

    async ValueTask IGrainUnitRuntime.CloseAsync()
    {
        var closing = new List<PartitionReplica<TKey, TCodec, TState, TStateCodec>>();
        lock (_gate)
        {
            _closed = true;
            for (int i = 0; i < _replicas.Length; i++)
            {
                if (_replicas[i] is { } replica)
                {
                    closing.Add(replica);
                    Volatile.Write(ref _replicas[i], null);
                }
            }

            Volatile.Write(ref _live, 0);
        }

        foreach (var replica in closing)
        {
            await replica.DisposeAsync().ConfigureAwait(false);
        }
    }

    PartitionReplica<TKey, TCodec, TState, TStateCodec>? GetOrCreate(int partition)
    {
        if (Volatile.Read(ref _replicas[partition]) is { } existing)
        {
            return existing;
        }

        Exception? failure = null;
        PartitionReplica<TKey, TCodec, TState, TStateCodec>? created = null;
        lock (_gate)
        {
            if (_closed)
            {
                return null;
            }

            if (_replicas[partition] is { } raced)
            {
                return raced;
            }

            try
            {
                created = Create(partition);
                Volatile.Write(ref _replicas[partition], created);
                Interlocked.Increment(ref _live);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }

        // Crear una replica solo falla si el almacen falla (Load/NextIncarnation): fail-stop del host.
        if (failure is not null)
        {
            _host.FailStop(failure);
        }

        return created;
    }

    // Llamar con _gate tomado. Votantes = replicas en orden de rango, como id de nodo (indice + 1).
    PartitionReplica<TKey, TCodec, TState, TStateCodec> Create(int partition)
    {
        Span<int> ranks = stackalloc int[_options.Replicas];
        Placement.Replicas(_host.Topology, Unit, partition, ranks);
        var voters = new int[ranks.Length];
        for (int i = 0; i < ranks.Length; i++)
        {
            voters[i] = ranks[i] + 1;
        }

        var replica = new PartitionReplica<TKey, TCodec, TState, TStateCodec>(
            Unit, partition, _host.SelfIndex + 1, voters, _host.Raft, _partitionOptions, _host.Store, _host.Pump, _host.Clock);
        replica.Faulted += _ => Rebuild(partition, replica);
        return replica;
    }

    // En el executor de la replica caida (sus llamadas pendientes ya respondieron Electing).
    void Rebuild(int partition, PartitionReplica<TKey, TCodec, TState, TStateCodec> faulted)
    {
        Exception? failure = null;
        lock (_gate)
        {
            if (_closed || !ReferenceEquals(_replicas[partition], faulted))
            {
                return;
            }

            try
            {
                Volatile.Write(ref _replicas[partition], Create(partition));
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }

        if (failure is not null)
        {
            _host.FailStop(failure);
            return;
        }

        _host.CountRebuild();
        _ = faulted.DisposeAsync();
    }
}
