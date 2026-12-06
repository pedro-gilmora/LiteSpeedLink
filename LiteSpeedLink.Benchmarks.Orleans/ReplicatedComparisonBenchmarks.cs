using BenchmarkDotNet.Attributes;
using LiteSpeedLink.Tests;
using MemoryPack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.Configuration;
using Orleans.Runtime;
using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Network;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace LiteSpeedLink.Benchmarks.Orleans;

/// <summary>
/// Grains replicados de LiteSpeedLink frente a Orleans, en un proceso y sobre loopback, con serializadores binarios a ambos lados
/// (MemoryPack en LSL, el de Orleans en Orleans).
/// <list type="bullet">
/// <item>LSL: 3 hosts generados en 127.0.0.1-3 con TLS mutuo (<c>[Grain(Replicas = 3)]</c>, Raft por particion, archivo de estado por host)
/// y un cliente generado que enruta al lider de la particion de la clave.</item>
/// <item>Orleans: un silo con clustering de localhost y un cliente externo por el gateway, como en <see cref="OrleansComparisonBenchmarks"/>.
/// Sin replicacion ni TLS: la comparacion es "replicado frente a no replicado".</item>
/// <item><c>*_Input</c>: una llamada que muta el estado en memoria (en LSL, un input: Ok al admitirlo el lider, antes del commit).</item>
/// <item><c>*_Durable</c>: LSL <c>[Durable]</c> (Ok tras el commit en mayoria; hasta P3 el log vive en memoria de las replicas y el archivo
/// solo guarda termino y voto) frente a Orleans con <c>WriteStateAsync</c> sobre <c>AddMemoryGrainStorage</c>.</item>
/// <item><c>*_x100</c>: 100 llamadas concurrentes, claves 0..99 en ambos (una llamada por grain).</item>
/// </list>
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkDotNet.Configs.BenchmarkLogicalGroupRule.ByCategory)]
public class ReplicatedComparisonBenchmarks
{
    internal const int Concurrent = 100;

    private LslGrainsCluster _cluster = null!;
    private LslReplicatedRemote.ReplicatedBenchClient _lsl = null!;
    private IHost _silo = null!, _orleansClientHost = null!;
    private IStateGrain _grain = null!;
    private IStateGrain[] _grains = null!;

    // Una llamada suelta por clave, para la sonda de latencia por llamada (--probe-latency).
    internal ValueTask LslInputCall(int key) => _lsl.AddAsync(key, 1);

    internal ValueTask<long> LslDurableCall(int key) => _lsl.AddAndGetAsync(key, 1);

    internal ValueTask OrleansInputCall(int key) => _grains[key].Add(1);

    internal ValueTask<long> OrleansDurableCall(int key) => _grains[key].AddDurable(1);

    /// <summary>Ambos sistemas (<c>--check</c>).</summary>
    public async Task Setup()
    {
        await SetupLsl();
        await SetupOrleans();
    }

    public async Task Cleanup()
    {
        await CleanupLsl();
        await CleanupOrleans();
    }

    [GlobalSetup(Targets = [nameof(Lsl_Input), nameof(Lsl_Durable), nameof(Lsl_Input_x100), nameof(Lsl_Durable_x100), nameof(Lsl_Read), nameof(Lsl_StaleRead)])]
    public async Task SetupLsl()
    {
        _cluster = LslGrainsCluster.Start();
        _lsl = _cluster.Link.ReplicatedBench;

        // Calienta (elige lideres de las particiones tocadas) y valida antes de medir.
        await Lsl_Input();
        await Lsl_Durable();
        await Lsl_Input_x100();
        await Lsl_Durable_x100();
        await Lsl_Read();
        await Lsl_StaleRead();
    }

    [GlobalSetup(Targets = [nameof(Orleans_Input), nameof(Orleans_Durable), nameof(Orleans_Input_x100), nameof(Orleans_Durable_x100), nameof(Orleans_Read)])]
    public async Task SetupOrleans()
    {
        int siloPort = OrleansSilos.FreePort(), gatewayPort = OrleansSilos.FreePort();
        _silo = await OrleansSilos.StartSiloAsync(siloPort, gatewayPort);
        _orleansClientHost = await OrleansSilos.StartClientAsync(gatewayPort);

        var cluster = _orleansClientHost.Services.GetRequiredService<IClusterClient>();
        _grain = cluster.GetGrain<IStateGrain>(0);
        _grains = [.. Enumerable.Range(0, Concurrent).Select(k => cluster.GetGrain<IStateGrain>(k))];

        await Orleans_Input();
        await Orleans_Durable();
        await Orleans_Input_x100();
        await Orleans_Durable_x100();
        await Orleans_Read();
    }

    [GlobalCleanup(Targets = [nameof(Lsl_Input), nameof(Lsl_Durable), nameof(Lsl_Input_x100), nameof(Lsl_Durable_x100), nameof(Lsl_Read), nameof(Lsl_StaleRead)])]
    public async Task CleanupLsl() => await _cluster.DisposeAsync();

    [GlobalCleanup(Targets = [nameof(Orleans_Input), nameof(Orleans_Durable), nameof(Orleans_Input_x100), nameof(Orleans_Durable_x100), nameof(Orleans_Read)])]
    public async Task CleanupOrleans()
    {
        await _orleansClientHost.StopAsync();
        await _silo.StopAsync();
        _orleansClientHost.Dispose();
        _silo.Dispose();
    }

    [Benchmark(Baseline = true), BenchmarkCategory("Input")]
    public async Task Lsl_Input() => await _lsl.AddAsync(0, 1);

    [Benchmark, BenchmarkCategory("Input")]
    public async Task Orleans_Input() => await _grain.Add(1);

    [Benchmark(Baseline = true), BenchmarkCategory("Durable")]
    public async Task<long> Lsl_Durable() => Positive(await _lsl.AddAndGetAsync(0, 1));

    [Benchmark, BenchmarkCategory("Durable")]
    public async Task<long> Orleans_Durable() => Positive(await _grain.AddDurable(1));

    [Benchmark(Baseline = true), BenchmarkCategory("Input_x100")]
    public async Task Lsl_Input_x100()
    {
        var calls = new Task[Concurrent];
        for (int i = 0; i < calls.Length; i++) calls[i] = _lsl.AddAsync(i, 1).AsTask();
        await Task.WhenAll(calls);
    }

    [Benchmark, BenchmarkCategory("Input_x100")]
    public async Task Orleans_Input_x100()
    {
        var calls = new Task[Concurrent];
        for (int i = 0; i < calls.Length; i++) calls[i] = _grains[i].Add(1).AsTask();
        await Task.WhenAll(calls);
    }

    [Benchmark(Baseline = true), BenchmarkCategory("Durable_x100")]
    public async Task<int> Lsl_Durable_x100()
    {
        var calls = new Task<long>[Concurrent];
        for (int i = 0; i < calls.Length; i++) calls[i] = _lsl.AddAndGetAsync(i, 1).AsTask();
        return All(await Task.WhenAll(calls));
    }

    [Benchmark, BenchmarkCategory("Durable_x100")]
    public async Task<int> Orleans_Durable_x100()
    {
        var calls = new Task<long>[Concurrent];
        for (int i = 0; i < calls.Length; i++) calls[i] = _grains[i].AddDurable(1).AsTask();
        return All(await Task.WhenAll(calls));
    }

    // Lecturas (P3c): LSL [ReadOnly] linealizable (lider con lease, estado comprometido) y con antiguedad acotada (cualquier replica);
    // Orleans lee la activacion en memoria.
    [Benchmark(Baseline = true), BenchmarkCategory("Read")]
    public async Task<long> Lsl_Read() => Positive(await _lsl.GetAsync(0));

    [Benchmark, BenchmarkCategory("Read")]
    public async Task<long> Lsl_StaleRead() => Positive(await _lsl.GetStaleAsync(0));

    [Benchmark, BenchmarkCategory("Read")]
    public async Task<long> Orleans_Read() => Positive(await _grain.Get());

    // Cada clave solo crece (suma 1 por llamada): un 0 o negativo es un resultado incorrecto.
    private static long Positive(long value) => value > 0 ? value : throw new InvalidOperationException($"AddAndGet returned {value}");

    private static int All(long[] values)
    {
        foreach (long value in values) Positive(value);
        return values.Length;
    }
}

[MemoryDiagnoser]
public class StreamPublicationBenchmarks
{
    private LslGrainsCluster _cluster = null!;
    private LslReplicatedRemote.StreamBenchClient _lsl = null!;
    private IAsyncEnumerator<GrainEvent<long>> _stream = null!;
    private CancellationTokenSource _stop = null!;
    private ValueTask<bool> _next;
    private long _sequence;

    [GlobalSetup]
    public async Task Setup()
    {
        _cluster = LslGrainsCluster.Start();
        _lsl = _cluster.Link.StreamBench;
        _stop = new CancellationTokenSource();
        _stream = _lsl.Watch(0, _stop.Token).GetAsyncEnumerator(_stop.Token);
        _next = _stream.MoveNextAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (_cluster.Link.StreamLeader < 0)
            await Task.Delay(1, limit.Token);
    }

    [Benchmark]
    public async Task Lsl_Publish()
    {
        long sequence = ++_sequence;
        await _lsl.PublishAsync(0, sequence);
        if (!await _next || _stream.Current.IsRewind || _stream.Current.Value != sequence)
            throw new InvalidOperationException($"Expected event {sequence}.");
        _next = _stream.MoveNextAsync();
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _stop.Cancel();
        try { await _next; } catch (OperationCanceledException) { }
        await _stream.DisposeAsync();
        _stop.Dispose();
        await _cluster.DisposeAsync();
    }
}

/// <summary>
/// Cluster LSL de 3 hosts generados en el proceso (127.0.0.1-3, TLS mutuo con una CA propia, Raft y opciones de host por defecto), con un
/// archivo de estado por host bajo la carpeta de salida y un cliente generado. <see cref="KillAsync"/> libera el nodo de un host sin
/// traspaso (como una caida: sus conexiones se cierran y su memoria se pierde).
/// </summary>
public sealed class LslGrainsCluster : IAsyncDisposable
{
    const int HostCount = 3;

    static readonly X509Certificate2 Ca = TestCertificates.CreateAuthority("CN=Bench Grains CA");
    static readonly X509Certificate2[] HostCerts = [.. Enumerable.Range(0, HostCount).Select(i => TestCertificates.CreateLeaf(Ca, $"host-{i}", Ip(i)))];
    static readonly X509Certificate2 ClientCert = TestCertificates.CreateClient(Ca, "client", "grains-client");

    readonly string _root = Path.Combine(AppContext.BaseDirectory, "grains-bench", Guid.NewGuid().ToString("N"));
    readonly int[] _ports = [.. Enumerable.Range(0, HostCount).Select(i => FreePort(Ip(i)))];
    readonly List<TcpListener> _listeners = [];
    GrainsClient? _grains;

    LslGrainsCluster(bool handoff)
    {
        _handoff = handoff;
        Directory.CreateDirectory(_root);
    }

    // Con handoff, parar un host pasa antes su liderazgo (spec 6.8); sin el (por defecto), parar es una caida para el cluster.
    readonly bool _handoff;

    public ReplicatedBenchHost?[] Hosts { get; } = new ReplicatedBenchHost?[HostCount];

    public LslReplicatedRemote Link { get; private set; } = null!;

    public static LslGrainsCluster Start(bool handoff = false)
    {
        var cluster = new LslGrainsCluster(handoff);
        try
        {
            for (int i = 0; i < HostCount; i++) cluster.StartHost(i);

            cluster._grains = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
            // El listener LSL del host 0 no se usa: las operaciones replicadas van por el cluster.
            cluster.Link = new LslReplicatedRemote("127.0.0.1", ((IPEndPoint)cluster._listeners[0].LocalEndpoint).Port) { Grains = cluster._grains };
            return cluster;
        }
        catch
        {
            cluster.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    public void StartHost(int i)
    {
        ReplicatedBenchHost.Next = new GrainsSetup(Options(i), HostCerts[i], Ca);
        _listeners.Add(ReplicatedBenchHost.Start(0));
        Hosts[i] = ReplicatedBenchHost.Last;
    }

    // Sin handoff (Start por defecto) el host cae sin traspaso, como un proceso muerto; con Start(handoff: true), parada planificada.
    public async Task KillAsync(int i)
    {
        await Hosts[i]!.StopGrainsAsync();
        Hosts[i] = null;
    }

    GrainsOptions Options(int? self) => new()
    {
        Epoch = 1,
        Self = self,
        StatePath = self is int i ? Path.Combine(_root, $"host-{i}.state") : null,
        HandoffTimeoutMs = _handoff ? new GrainsOptions().HandoffTimeoutMs : 0,
        Hosts = [.. Enumerable.Range(0, HostCount).Select(i => new GrainsHostEntry { Address = $"{Ip(i)}:{_ports[i]}" })],
    };

    static string Ip(int i) => $"127.0.0.{i + 1}";

    static int FreePort(string ip)
    {
        var probe = new TcpListener(IPAddress.Parse(ip), 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        if (Link is not null) await Link.DisposeAsync();
        if (_grains is not null) await _grains.DisposeAsync();
        foreach (ReplicatedBenchHost? host in Hosts) if (host is not null) await host.StopGrainsAsync();
        foreach (TcpListener listener in _listeners) listener.Stop();
        ReplicatedBenchHost.Next = null;
        ReplicatedBenchHost.Last = null;
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

/// <summary>Montaje de Orleans compartido por las filas y el escenario de failover: clustering de localhost (desarrollo), sin logging.</summary>
public static class OrleansSilos
{
    public const string Storage = "bench";

    public static async Task<IHost> StartSiloAsync(int siloPort, int gatewayPort, int? primarySiloPort = null, bool tuned = false)
    {
        var silo = Host.CreateApplicationBuilder();
        silo.Logging.ClearProviders();
        silo.UseOrleans(s =>
        {
            s.UseLocalhostClustering(siloPort, gatewayPort, primarySiloPort is int primary ? new IPEndPoint(IPAddress.Loopback, primary) : null)
                .AddMemoryGrainStorage(Storage);
            // Failover afinado (--failover): deteccion de un silo caido en ~2 s en vez de ~15 s, a costa de falsos positivos bajo pausas.
            if (tuned) s.Configure<ClusterMembershipOptions>(Tune);
        });
        IHost host = silo.Build();
        await host.StartAsync();
        return host;
    }

    public static void Tune(ClusterMembershipOptions o)
    {
        o.ProbeTimeout = TimeSpan.FromSeconds(1);
        o.NumMissedProbesLimit = 2;
    }

    public static async Task<IHost> StartClientAsync(params int[] gatewayPorts)
    {
        var client = Host.CreateApplicationBuilder();
        client.Logging.ClearProviders();
        client.UseOrleansClient(c => c.UseLocalhostClustering(gatewayPorts));
        IHost host = client.Build();
        await host.StartAsync();
        return host;
    }

    public static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}

// ---------- LiteSpeedLink: contratos replicados, grains, host y cliente generados ----------

// Durabilidad de las unidades del banco, fijada en compilacion como en una app: dotnet build -p:BenchDurability=Memory|LocalLog|LocalLogSync.
static class BenchDurability
{
#if BENCH_DURABILITY_MEMORY
    public const GrainDurability Value = GrainDurability.Memory;
#elif BENCH_DURABILITY_LOCALLOGSYNC
    public const GrainDurability Value = GrainDurability.LocalLogSync;
#else
    public const GrainDurability Value = GrainDurability.LocalLog;
#endif
}

// Replicacion de la unidad principal del banco: dotnet build -p:BenchReplication=State|Log.
static class BenchReplication
{
#if BENCH_REPLICATION_LOG
    public const GrainReplication Value = GrainReplication.Log;
#else
    public const GrainReplication Value = GrainReplication.State;
#endif
}

[Grain(Replicas = 3, Durability = BenchDurability.Value, Replication = BenchReplication.Value)]
public interface IReplicatedBench : IServiceUnit
{
    ValueTask Add([GrainKey] long id, int n);

    [Durable] ValueTask<long> AddAndGet([GrainKey] long id, int n);

    [ReadOnly] ValueTask<long> Get([GrainKey] long id);

    [ReadOnly(MaxStalenessMs = 1000)] ValueTask<long> GetStale([GrainKey] long id);
}

/// <summary>Sonda del failover: una sola particion, asi que su lider es el host con <c>LedPartitions == 1</c>.</summary>
[Grain(Replicas = 3, Partitions = 1, Durability = BenchDurability.Value)]
public interface IFailoverProbe : IServiceUnit
{
    ValueTask Add([GrainKey] long id, int n);

    [Durable] ValueTask<long> AddAndGet([GrainKey] long id, int n);
}

[Grain(Replicas = 3, Partitions = 1, Durability = BenchDurability.Value)]
public interface IStreamBench : IServiceUnit
{
    ValueTask Publish([GrainKey] long id, long value);

    IAsyncEnumerable<GrainEvent<long>> Watch([GrainKey] long id, CancellationToken token = default);
}

[MemoryPackable]
public sealed partial class BenchCounterState
{
    public long Value { get; set; }
}

public sealed class ReplicatedBench : SourceCrafter.LiteSpeedLink.Grain<BenchCounterState>, IReplicatedBench
{
    public ValueTask Add(long id, int n)
    {
        State.Value += n;
        return default;
    }

    public ValueTask<long> AddAndGet(long id, int n) => new(State.Value += n);

    public ValueTask<long> Get(long id) => new(State.Value);

    public ValueTask<long> GetStale(long id) => new(State.Value);
}

public sealed class FailoverProbe : SourceCrafter.LiteSpeedLink.Grain<BenchCounterState>, IFailoverProbe
{
    public ValueTask Add(long id, int n)
    {
        State.Value += n;
        return default;
    }

    public ValueTask<long> AddAndGet(long id, int n) => new(State.Value += n);
}

public sealed class StreamBench : SourceCrafter.LiteSpeedLink.Grain<BenchCounterState, long>, IStreamBench
{
    public ValueTask Publish(long id, long value)
    {
        State.Value = value;
        base.Publish(value);
        return default;
    }

    public IAsyncEnumerable<GrainEvent<long>> Watch(long id, CancellationToken token = default) => Subscription();
}

[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true)]   // el listener LSL no se usa
[ServiceProvider(exportTransients: true)]
[Transient<IReplicatedBench, ReplicatedBench>]
[Transient<IFailoverProbe, FailoverProbe>]
[Transient<IStreamBench, StreamBench>]
public partial class ReplicatedBenchHost
{
    // Start crea el contenedor por dentro: se pasa la configuracion del siguiente arranque y se recoge el contenedor arrancado.
    internal static GrainsSetup? Next;
    internal static ReplicatedBenchHost? Last;

    private partial GrainsSetup ConfigureGrains()
    {
        Last = this;
        return Next ?? throw new InvalidOperationException("No setup for this start.");
    }
}

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None)]
[ServiceUnit<IReplicatedBench>]
[ServiceUnit<IFailoverProbe>]
[ServiceUnit<IStreamBench>]
[ServiceProvider]
public sealed partial class LslReplicatedRemote
{
    internal int StreamLeader => __grains_StreamBench.CachedLeader(0);
}

// ---------- Orleans: grain con estado persistente y sonda de failover ----------

[GenerateSerializer]
public sealed class OrleansCounterState
{
    [Id(0)] public long Value { get; set; }
}

public interface IStateGrain : IGrainWithIntegerKey
{
    ValueTask Add(int n);

    ValueTask<long> AddDurable(int n);

    // Lectura del estado en memoria de la activacion (unica en el cluster): el equivalente de [ReadOnly] de LSL.
    ValueTask<long> Get();
}

public sealed class StateGrain([PersistentState("counter", OrleansSilos.Storage)] global::Orleans.Runtime.IPersistentState<OrleansCounterState> counter) : Grain, IStateGrain
{
    public ValueTask Add(int n)
    {
        counter.State.Value += n;
        return default;
    }

    public async ValueTask<long> AddDurable(int n)
    {
        counter.State.Value += n;
        await counter.WriteStateAsync();
        return counter.State.Value;
    }

    public ValueTask<long> Get() => new(counter.State.Value);
}

/// <summary>Devuelve el puerto del silo que lo aloja: el escenario de failover busca una clave alojada en el silo que va a matar.</summary>
public interface IProbeGrain : IGrainWithIntegerKey
{
    ValueTask<int> SiloPort();
}

public sealed class ProbeGrain(ILocalSiloDetails silo) : Grain, IProbeGrain
{
    public ValueTask<int> SiloPort() => new(silo.SiloAddress.Endpoint.Port);
}
