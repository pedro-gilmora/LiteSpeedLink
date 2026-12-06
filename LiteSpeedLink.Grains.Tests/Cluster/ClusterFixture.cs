using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;

using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace LiteSpeedLink.Grains.Tests;

// Estado del grain Counter: cuenta y pliegue (suma de mezclas, independiente del orden) de cada (cliente, seq) aplicado. Una
// aplicacion repetida o perdida cambia el pliegue.
public readonly record struct LedgerState(long Count, ulong Ledger);

public readonly struct LedgerCodec : IStateCodec<LedgerState>
{
    public static LedgerState Create() => default;

    public static void Write(IBufferWriter<byte> writer, LedgerState state)
    {
        Span<byte> span = writer.GetSpan(16);
        BinaryPrimitives.WriteInt64LittleEndian(span, state.Count);
        BinaryPrimitives.WriteUInt64LittleEndian(span[8..], state.Ledger);
        writer.Advance(16);
    }

    public static LedgerState Read(ReadOnlySpan<byte> data) =>
        new(BinaryPrimitives.ReadInt64LittleEndian(data), BinaryPrimitives.ReadUInt64LittleEndian(data[8..]));
}

// Grain de prueba: Add(n) (input) y AddAndGet(n) ([Durable], devuelve la cuenta nueva). La operacion viaja en los args porque el
// router no lleva id de operacion: [op:1][n:8 LE].
public static class CounterGrain
{
    public const byte Add = 0;
    public const byte AddAndGet = 1;

    // splitmix64 de (cliente, seq).
    public static ulong Mix(ulong client, long seq)
    {
        ulong z = client * 0x9E3779B97F4A7C15UL + (ulong)seq;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    // Buffer nuevo por llamada: el router lo guarda sin copiar hasta confirmarlo.
    public static byte[] Args(bool durable, long n)
    {
        var args = new byte[9];
        args[0] = durable ? AddAndGet : Add;
        BinaryPrimitives.WriteInt64LittleEndian(args.AsSpan(1), n);
        return args;
    }

    // Toda ejecucion (tambien en un lider depuesto cuyo resultado nunca se compromete) queda en el libro de ejecuciones.
    public static GrainHandler<long, LedgerState> Handler(ConcurrentDictionary<(ulong Client, long Key, long Seq), int> executions) =>
        (call, args, token) =>
        {
            ReadOnlySpan<byte> span = args.Span;
            long n = BinaryPrimitives.ReadInt64LittleEndian(span[1..]);
            var next = new LedgerState(call.State.Count + n, call.State.Ledger + Mix(call.ClientId, call.Seq));
            call.State = next;
            executions.AddOrUpdate((call.ClientId, call.Key, call.Seq), 1, static (_, count) => count + 1);
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(span[0] == AddAndGet ? ClusterTestKit.Encode(next.Count) : default);
        };
}

/// <summary>
/// N hosts en una <see cref="InMemoryNetwork"/> (un <see cref="MemoryRaftStateStore"/> por host que sobrevive a los reinicios),
/// M routers (cliente r = r + 1) y un conector en proceso que llama a <see cref="GrainUnit{TKey, TCodec, TState, TStateCodec}.InvokeAsync"/>
/// del host destino y lanza si ese host esta muerto o parado.
/// </summary>
public sealed class ClusterFixture : IGrainConnector<long>, IAsyncDisposable
{
    public const int Unit = 1;

    readonly GrainUnitOptions _unitOptions;
    readonly GrainsHost?[] _hosts;
    readonly GrainUnit<long, LongCodec, LedgerState, LedgerCodec>?[] _units;
    int _failovers;

    // capacity (P4): tope de hosts; ApplyTopology arranca los que la lista nueva anade. partitions: null = las de GrainUnitOptions.
    // P4c: maxReplicas (GrainUnitOptions.MaxReplicas), hostDownMs y minHosts (ajuste automatico de la topologia).
    public ClusterFixture(int hosts, int replicas, int routers, int? seed = null, int? capacity = null, int? partitions = null, int maxReplicas = 0,
        int hostDownMs = 0, int minHosts = 0)
    {
        Seed = seed;
        Topology = new GrainTopology(1, Enumerable.Range(0, hosts).Select(i => new GrainHostInfo($"host-{i}", null)).ToArray(), capacity: capacity)
        {
            HostDownMs = hostDownMs,
            MinHosts = minHosts,
        };
        _unitOptions = new GrainUnitOptions { Replicas = replicas, Partitions = partitions ?? new GrainUnitOptions().Partitions, MaxReplicas = maxReplicas };
        Stores = Enumerable.Range(0, Topology.Capacity).Select(_ => new MemoryRaftStateStore()).ToArray();
        _hosts = new GrainsHost?[Topology.Capacity];
        _units = new GrainUnit<long, LongCodec, LedgerState, LedgerCodec>?[Topology.Capacity];
        Handler = CounterGrain.Handler(Executions);
        for (int i = 0; i < hosts; i++)
        {
            StartHost(i, null);
        }

        // Confirmacion rapida: el drenaje de los routers no espera a los 75 s por defecto.
        var options = new GrainRouterOptions { ConfirmIntervalMs = 100 };
        Routers = new GrainRouter<long, LongCodec>[routers];
        for (int r = 0; r < routers; r++)
        {
            Routers[r] = new GrainRouter<long, LongCodec>(Topology, Unit, _unitOptions.Partitions, replicas, this, options, (ulong)r + 1);
            Routers[r].Failover += _ => Interlocked.Increment(ref _failovers);
        }
    }

    public static int Rounds => int.TryParse(Environment.GetEnvironmentVariable("GRAINS_E2E_ROUNDS"), out int rounds) && rounds > 0 ? rounds : 1;

    // Semilla de los timeouts de eleccion de todas las replicas (GrainsHostOptions.RandomSeed); null = aleatoria.
    public int? Seed { get; }

    public InMemoryNetwork Network { get; } = new();

    public GrainTopology Topology { get; private set; }

    // El cluster ya arranco: los hosts que se arranquen despues llevan ExistingCluster (misma lista y epoch).
    public void MarkExisting() => Topology = new GrainTopology(Topology.Epoch, Topology.Hosts, Topology.Founders, Topology.Capacity)
    {
        HostDownMs = Topology.HostDownMs,
        MinHosts = Topology.MinHosts,
        ExistingCluster = true,
    };

    /// <summary>
    /// P4: lista nueva para todos: arranca los hosts que anade (sin estado: entran como aprendices pasivos) y la aplica a los vivos y a
    /// los routers.
    /// </summary>
    public void ApplyTopology(GrainTopology next)
    {
        int before = Topology.Count;
        Topology = next;
        for (int i = 0; i < next.Count; i++)
        {
            if (i >= before) StartHost(i, null);
            else Host(i)?.ApplyTopology(next);
        }

        foreach (GrainRouter<long, LongCodec> router in Routers) router.UpdateTopology(next);
    }

    /// <summary>Lista siguiente: epoch + 1, con <paramref name="add"/> hosts nuevos y los indices de <paramref name="remove"/> quitados.</summary>
    public GrainTopology Next(int add = 0, params int[] remove)
    {
        var hosts = Topology.Hosts.Select((h, i) => h with { Removed = h.Removed || remove.Contains(i) })
            .Concat(Enumerable.Range(Topology.Count, add).Select(i => new GrainHostInfo($"host-{i}", null))).ToArray();
        return new GrainTopology(Topology.Epoch + 1, hosts, Topology.Founders, Topology.Capacity) { HostDownMs = Topology.HostDownMs, MinHosts = Topology.MinHosts, ExistingCluster = Topology.ExistingCluster };
    }

    /// <summary>Diagnostico (P4): por particion, lideres y configuracion de cada replica viva; replicas vivas por host.</summary>
    public string Describe()
    {
        var text = new System.Text.StringBuilder();
        for (int partition = 0; partition < Partitions; partition++)
        {
            text.Append($"p{partition} leaders [{string.Join(',', LeadersOf(partition))}]:");
            for (int i = 0; i < Topology.Count; i++)
            {
                if (UnitOf(i)?.Replica(partition) is { } replica) text.Append($" h{i}{(replica.IsLeader ? "*" : "")}={replica.Configuration}");
            }

            text.AppendLine();
        }

        for (int i = 0; i < Topology.Count; i++) text.Append($"h{i} live {UnitOf(i)?.LiveReplicas} retired {UnitOf(i)?.Retirements}; ");
        return text.ToString();
    }
    /// <summary>
    /// P4c: toda particion creada (con alguna replica viva; con la lista de arranque nacen al primer uso) tiene un solo lider, sin aprendices,
    /// y sus votantes (indices de host) cumplen <paramref name="voters"/>(particion, votantes).
    /// </summary>
    public bool Settled(Func<int, int[], bool> voters)
    {
        for (int partition = 0; partition < Partitions; partition++)
        {
            if (!Enumerable.Range(0, Topology.Count).Any(i => UnitOf(i)?.Replica(partition) is not null)) continue;
            List<int> leaders = LeadersOf(partition);
            if (leaders.Count != 1 || UnitOf(leaders[0])?.Replica(partition) is not { } replica) return false;
            var config = replica.Configuration;
            if (config.Learners.Count != 0 || !voters(partition, [.. config.Voters.Select(id => id - 1)])) return false;
        }

        return true;
    }

    /// <summary>
    /// P4: toda particion tiene un solo lider, su configuracion comprometida es el objetivo de la topologia vigente (votantes = colocacion
    /// sobre los activos, sin aprendices) y ningun host quitado conserva replicas.
    /// </summary>
    public bool Converged()
    {
        Span<int> ranks = stackalloc int[_unitOptions.Replicas];
        for (int partition = 0; partition < Partitions; partition++)
        {
            List<int> leaders = LeadersOf(partition);
            if (leaders.Count != 1 || UnitOf(leaders[0])?.Replica(partition) is not { } replica) return false;
            int count = Placement.Replicas(Topology, Unit, partition, ranks, PlacementScope.Active);
            var config = replica.Configuration;
            if (config.Learners.Count != 0 || config.Voters.Count != count || !ranks[..count].ToArray().All(h => config.IsVoter(h + 1))) return false;
        }

        for (int i = 0; i < Topology.Count; i++)
        {
            if (!Topology.IsActive(i) && UnitOf(i) is { LiveReplicas: > 0 }) return false;
        }

        return true;
    }

    public MemoryRaftStateStore[] Stores { get; }

    public GrainRouter<long, LongCodec>[] Routers { get; }

    public ConcurrentDictionary<(ulong Client, long Key, long Seq), int> Executions { get; } = new();

    public GrainHandler<long, LedgerState> Handler { get; }

    public int Failovers => Volatile.Read(ref _failovers);

    public int Partitions => _unitOptions.Partitions;

    public GrainsHost? Host(int index) => Volatile.Read(ref _hosts[index]);

    public GrainUnit<long, LongCodec, LedgerState, LedgerCodec>? UnitOf(int index) => Volatile.Read(ref _units[index]);

    public int PartitionOf(long key) => Placement.Partition<long, LongCodec>(key, Partitions);

    ValueTask<GrainReply> IGrainConnector<long>.CallAsync(int hostIndex, CallRequest<long> request, ReadOnlyMemory<byte> args, CancellationToken token)
    {
        if (UnitOf(hostIndex) is not { } unit)
        {
            throw new IOException($"Host {hostIndex} is down.");
        }

        return unit.InvokeAsync(request, Handler, args, token);
    }

    // Lecturas linealizables con el mismo handler (sin las ops del cable): lee la cuenta comprometida de la clave.
    ValueTask<GrainReply> IGrainConnector<long>.ReadAsync(int hostIndex, long key, ReadOnlyMemory<byte> args, CancellationToken token) =>
        UnitOf(hostIndex) is { } unit ? unit.ReadAsync(key, 0, Handler, args, token) : throw new IOException($"Host {hostIndex} is down.");

    // Muerte: el conector deja de verlo, la red tira sus envios y el host se libera (su memoria se pierde; el almacen queda sin lo
    // staged que no llego a commit).
    public async Task KillAsync(int index)
    {
        GrainsHost host = Host(index) ?? throw new InvalidOperationException($"Host {index} is already down.");
        Volatile.Write(ref _units[index], null);
        Volatile.Write(ref _hosts[index], null);
        Network.Kill(index);
        await host.DisposeAsync();
        Stores[index].Crash();
    }

    // Reinicio con perdida de memoria: GrainsHost nuevo sobre el mismo almacen; el transporte puede envolverse (espias).
    public GrainsHost Revive(int index, Func<IRaftTransport, IRaftTransport>? transport = null)
    {
        if (Host(index) is not null)
        {
            throw new InvalidOperationException($"Host {index} is alive.");
        }

        Stores[index].Crash();
        return StartHost(index, transport, revive: true);
    }

    GrainsHost StartHost(int index, Func<IRaftTransport, IRaftTransport>? transport, bool revive = false)
    {
        IRaftTransport wire = Network.Transport(index);
        var options = new GrainsHostOptions { TickIntervalMs = ClusterTestKit.TickIntervalMs, RandomSeed = Seed };
        var host = new GrainsHost(Topology, index, options, ClusterTestKit.Raft, Stores[index], transport?.Invoke(wire) ?? wire);
        var unit = host.AddUnit<long, LongCodec, LedgerState, LedgerCodec>(Unit, _unitOptions, new PartitionOptions());
        if (revive)
        {
            Network.Revive(index);
        }

        host.Start();
        Volatile.Write(ref _hosts[index], host);
        Volatile.Write(ref _units[index], unit);
        return host;
    }

    // Host vivo que lidera mas particiones ahora mismo (-1 si ninguno lidera).
    public int MostLeadingHost(int except = -1)
    {
        int best = -1, most = 0;
        for (int i = 0; i < _units.Length; i++)
        {
            if (i != except && UnitOf(i) is { } unit && unit.LedPartitions > most)
            {
                (best, most) = (i, unit.LedPartitions);
            }
        }

        return best;
    }

    // Hosts vivos que creen liderar la particion (un lider aislado puede seguir creyendolo un rato).
    public List<int> LeadersOf(int partition)
    {
        var leaders = new List<int>();
        for (int i = 0; i < _units.Length; i++)
        {
            if (UnitOf(i)?.Replica(partition) is { IsLeader: true })
            {
                leaders.Add(i);
            }
        }

        return leaders;
    }

    // durablePercent: porcentaje de AddAndGet; el resto son Add (inputs).
    public LoadRun StartLoad(long[] keys, int window, int durationMs = 0, int callsPerKey = 0, int seed = 1, int durablePercent = 50) =>
        new(this, keys, window, durationMs, callsPerKey, seed, durablePercent);

    /// <summary>
    /// Comprobaciones de fin de carga (la carga ya paro): toda llamada termino Ok; los routers drenan; por clave, el estado
    /// comprometido del lider (cuenta, pliegue y watermarks) es exactamente el de las llamadas emitidas, cada una una vez; los
    /// resultados [Durable] crecen estrictamente por (cliente, clave) y nunca quedan por debajo de lo sumado por ese cliente.
    /// </summary>
    public async Task VerifyAsync(LoadRun load, int timeoutMs = 30_000)
    {
        // Eventually ya escala su plazo; las demas esperas usan el escalado aqui.
        int scaledMs = ClusterTime.Ms(timeoutMs);
        await load.Completion.WaitAsync(TimeSpan.FromMilliseconds(scaledMs));
        load.Errors.Should().BeEmpty("every call completes Ok");

        ClusterTestKit.Eventually(() => load.Keys.All(key => Routers.All(router => router.Buffered(key) == 0)), timeoutMs);

        foreach (long key in load.Keys)
        {
            long count = 0;
            ulong ledger = 0;
            var last = new long[Routers.Length];
            for (int r = 0; r < Routers.Length; r++)
            {
                ulong client = (ulong)r + 1;
                List<LoadCall> calls = load.Calls(r, key);
                last[r] = calls.Count;
                long own = 0, previous = long.MinValue;
                for (int i = 0; i < calls.Count; i++)
                {
                    LoadCall call = calls[i];
                    long seq = i + 1;
                    own += call.N;
                    count += call.N;
                    ledger += CounterGrain.Mix(client, seq);
                    Executions.TryGetValue((client, key, seq), out int executed);
                    executed.Should().BeGreaterThan(0, $"client {client} key {key} seq {seq} completed Ok, so it ran");
                    if (call.Durable)
                    {
                        call.Result.Should().BeGreaterThan(previous, $"durable results grow per key per client (client {client}, key {key}, seq {seq})");
                        call.Result.Should().BeGreaterThanOrEqualTo(own, $"client {client}'s own adds up to seq {seq} are applied before it");
                        previous = call.Result;
                    }
                }
            }

            (LedgerState state, long[] watermarks) = await ReadCommittedAsync(key, last, scaledMs);
            watermarks.Should().Equal(last, $"key {key}: every issued seq is committed and nothing beyond");
            state.Count.Should().Be(count, $"key {key}: committed count equals the sum of the successful adds");
            state.Ledger.Should().Be(ledger, $"key {key}: each (client, seq) is applied exactly once");
        }

        for (int i = 0; i < _hosts.Length; i++)
        {
            Host(i)?.Fault.Should().BeNull($"host {i} never fail-stops");
        }
    }

    // Estado comprometido de la clave en el lider actual, cuando sus watermarks alcanzan los esperados (o el plazo vence).
    async Task<(LedgerState State, long[] Watermarks)> ReadCommittedAsync(long key, long[] expected, int timeoutMs)
    {
        int partition = PartitionOf(key);
        long deadline = Environment.TickCount64 + timeoutMs;
        (LedgerState, long[]) read = default;
        while (true)
        {
            List<int> leaders = LeadersOf(partition);
            if (leaders.Count == 1 && UnitOf(leaders[0])?.Replica(partition) is { } replica)
            {
                read = await replica.ReadStateAsync(state =>
                {
                    var watermarks = new long[expected.Length];
                    for (int r = 0; r < expected.Length; r++)
                    {
                        watermarks[r] = state.Watermark((ulong)r + 1, key);
                    }

                    return (state.TryGetState(key, out ReadOnlyMemory<byte> bytes) ? LedgerCodec.Read(bytes.Span) : default, watermarks);
                });
                if (read.Item2.AsSpan().SequenceEqual(expected))
                {
                    return read;
                }
            }

            if (Environment.TickCount64 > deadline)
            {
                return read;
            }

            await Task.Delay(5);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (GrainRouter<long, LongCodec> router in Routers)
        {
            await router.DisposeAsync();
        }

        for (int i = 0; i < _hosts.Length; i++)
        {
            if (Host(i) is { } host)
            {
                await host.DisposeAsync();
            }
        }
    }
}

public sealed class LoadCall(long n, bool durable)
{
    public long N { get; } = n;

    public bool Durable { get; } = durable;

    public long Result { get; set; }
}

/// <summary>
/// Carga continua: un bucle por (router, clave) con hasta <c>window</c> llamadas en vuelo, emitidas en orden desde ese bucle, asi
/// que la llamada i-esima de la lista lleva seq i + 1. Para por duracion (cronometro) o por numero de llamadas por clave, o con
/// <see cref="Stop"/>.
/// </summary>
public sealed class LoadRun
{
    readonly List<LoadCall>[][] _calls;
    readonly CancellationTokenSource _stop = new();
    readonly ConcurrentQueue<string> _errors = new();

    internal LoadRun(ClusterFixture fixture, long[] keys, int window, int durationMs, int callsPerKey, int seed, int durablePercent)
    {
        Keys = keys;
        _calls = new List<LoadCall>[fixture.Routers.Length][];
        var loops = new List<Task>();
        for (int r = 0; r < fixture.Routers.Length; r++)
        {
            _calls[r] = new List<LoadCall>[keys.Length];
            for (int k = 0; k < keys.Length; k++)
            {
                _calls[r][k] = new List<LoadCall>();
                int router = r, index = k;
                loops.Add(Task.Run(() => RunAsync(fixture.Routers[router], keys[index], _calls[router][index], window, callsPerKey, durablePercent, new Random(seed * 7919 + router * 131 + index))));
            }
        }

        if (durationMs > 0)
        {
            _stop.CancelAfter(durationMs);
        }

        Stopwatch = Stopwatch.StartNew();
        Completion = Task.WhenAll(loops);
    }

    public long[] Keys { get; }

    public Stopwatch Stopwatch { get; }

    public Task Completion { get; }

    public IReadOnlyCollection<string> Errors => _errors;

    public int Issued => _calls.Sum(router => router.Sum(calls => calls.Count));

    public List<LoadCall> Calls(int router, long key) => _calls[router][Array.IndexOf(Keys, key)];

    public void Stop() => _stop.Cancel();

    // Espera a que la carga lleve ms milisegundos (la duracion de la carga es la unica espera fija permitida).
    public Task At(int ms)
    {
        long remaining = ms - Stopwatch.ElapsedMilliseconds;
        return remaining > 0 ? Task.Delay((int)remaining) : Task.CompletedTask;
    }

    async Task RunAsync(GrainRouter<long, LongCodec> router, long key, List<LoadCall> calls, int window, int callsPerKey, int durablePercent, Random random)
    {
        var inFlight = new Queue<(LoadCall Call, Task<ReadOnlyMemory<byte>> Task)>();
        while (!_stop.IsCancellationRequested && (callsPerKey == 0 || calls.Count < callsPerKey))
        {
            if (inFlight.Count >= window)
            {
                await CompleteAsync(inFlight.Dequeue(), key);
                continue;
            }

            var call = new LoadCall(random.Next(1, 6), random.Next(100) < durablePercent);
            calls.Add(call);
            inFlight.Enqueue((call, router.CallAsync(key, call.Durable, CounterGrain.Args(call.Durable, call.N), default).AsTask()));
        }

        while (inFlight.Count > 0)
        {
            await CompleteAsync(inFlight.Dequeue(), key);
        }
    }

    async Task CompleteAsync((LoadCall Call, Task<ReadOnlyMemory<byte>> Task) item, long key)
    {
        try
        {
            ReadOnlyMemory<byte> result = await item.Task;
            if (item.Call.Durable)
            {
                item.Call.Result = ClusterTestKit.Decode(result);
            }
        }
        catch (Exception ex)
        {
            _errors.Enqueue($"key {key}: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
