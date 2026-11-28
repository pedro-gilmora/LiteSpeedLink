using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

using FluentAssertions;

using LiteSpeedLink.Tests;

using MemoryPack;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Grains.Network;

using Xunit.Abstractions;

using static LiteSpeedLink.Grains.Tests.ClusterTestKit;

namespace LiteSpeedLink.Grains.Tests;

/// <summary>
/// KillTheLeaderUnderLoad de P2c1 sobre sockets con la superficie generada: tres hosts generados (127.0.0.1-3, TLS mutuo, archivo de estado
/// propio) y cuatro clientes generados, cada uno con su <see cref="GrainsClient"/>. Carga continua sobre 48 claves en 64 particiones; muere
/// el host que mas lidera (su nodo se libera sin traspaso) y vuelve sin memoria sobre el mismo archivo.
/// <para>
/// Exactamente una vez sobre lo comprometido, desde el propio estado del grain: cada llamada lleva (cliente, indice) y el grain suma su
/// mezcla al libro, guarda el ultimo indice por cliente y cuenta los saltos. Cada bucle acaba con un durable, asi que su Ok implica todo lo
/// anterior de ese (cliente, clave) comprometido; despues un <c>Read</c> durable lee el estado comprometido de cada clave.
/// </para>
/// Rondas: GRAINS_E2E_ROUNDS (1 por defecto); semilla GRAINS_E2E_SEED.
/// </summary>
[Collection("Cluster")]
public sealed class NetworkKillTheLeaderTest(ITestOutputHelper output)
{
    const int HostCount = 3, Clients = 4, KeyCount = 48, Window = 4;

    static readonly X509Certificate2 Ca = TestCertificates.CreateAuthority("CN=Grains Load CA");
    static readonly X509Certificate2[] HostCerts = [.. Enumerable.Range(0, HostCount).Select(i => TestCertificates.CreateLeaf(Ca, $"host-{i}", Ip(i)))];
    static readonly X509Certificate2 ClientCert = TestCertificates.CreateClient(Ca, "client", "grains-client");

    static string Ip(int i) => $"127.0.0.{i + 1}";

    static int FreePort(string ip)
    {
        var probe = new TcpListener(IPAddress.Parse(ip), 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    [NetworkTest.LoopbackAliasFact]
    public async Task KillTheLeaderUnderLoad()
    {
        int baseSeed = int.TryParse(Environment.GetEnvironmentVariable("GRAINS_E2E_SEED"), out int fixedSeed) ? fixedSeed : Random.Shared.Next(1, 100_000);
        for (int round = 0; round < ClusterFixture.Rounds; round++)
        {
            int seed = baseSeed + round;
            try
            {
                await RoundAsync(round, seed);
            }
            catch
            {
                output.WriteLine($"round {round} FAILED with seed {seed} (rerun: GRAINS_E2E_SEED={baseSeed} GRAINS_E2E_ROUNDS={round + 1})");
                throw;
            }
        }
    }

    async Task RoundAsync(int round, int seed)
    {
        long[] keys = [.. Enumerable.Range(0, KeyCount).Select(i => (long)i * 7919 + round * 104_729L)];
        int[] ports = [.. Enumerable.Range(0, HostCount).Select(i => FreePort(Ip(i)))];
        TestDirectory[] dirs = [.. Enumerable.Range(0, HostCount).Select(_ => new TestDirectory())];
        var hosts = new LoadLedgerHost?[HostCount];
        var listeners = new List<TcpListener>();
        var grains = new List<GrainsClient>();
        var links = new List<LoadLedgerLink>();

        GrainsOptions Options(int? self) => new()
        {
            Epoch = 1,
            Self = self,
            StatePath = self is int i ? dirs[i].File : null,
            Hosts = [.. Enumerable.Range(0, HostCount).Select(i => new GrainsHostEntry { Address = $"{Ip(i)}:{ports[i]}" })],
        };

        LoadLedgerHost Start(int i)
        {
            LoadLedgerHost.Next = new GrainsSetup(Options(i), HostCerts[i], Ca) { Raft = Raft, Host = new GrainsHostOptions { TickIntervalMs = TickIntervalMs, RandomSeed = seed } };
            // El listener de LSL no se usa para las operaciones replicadas; se cierra al final (su onFinalize no tiene nodo que parar).
            listeners.Add(LoadLedgerHost.Start(0));
            return LoadLedgerHost.Last!;
        }

        try
        {
            for (int i = 0; i < HostCount; i++) hosts[i] = Start(i);

            int lslPort = ((IPEndPoint)listeners[0].LocalEndpoint).Port;
            var failovers = new ConcurrentQueue<GrainFailover>();
            for (int c = 0; c < Clients; c++)
            {
                GrainsClient client = GrainsClient.Create(Options(null), ClientCert, Ca);
                grains.Add(client);
                var link = new LoadLedgerLink("127.0.0.1", lslPort) { Grains = client };
                link.LoadLedgerFailover += failovers.Enqueue;
                links.Add(link);
            }

            var load = new NetworkLoad(links, keys, seed);
            await load.At(1000);
            // Las particiones se crean al tocarlas: los lideres cuentan las particiones con carga (plazo escalado: en una maquina lenta las
            // elecciones de las 48 claves pueden no haber acabado al segundo 1).
            Eventually(() => hosts.Sum(h => h!.GrainsNode!.LedPartitions) > 16, 5000);
            int victim = -1, most = 0;
            for (int i = 0; i < HostCount; i++)
            {
                int led = hosts[i]!.GrainsNode!.LedPartitions;
                if (led > most) (victim, most) = (i, led);
            }

            victim.Should().BeGreaterThanOrEqualTo(0, "some host leads partitions under load");
            // Muerte: el nodo se libera sin traspaso (deja de aceptar, cierra sus conexiones y su almacen; la memoria se pierde).
            await hosts[victim]!.StopGrainsAsync();
            hosts[victim] = null;
            await load.At(2000);
            // Vuelta: proceso de host nuevo, mismo archivo de estado y misma direccion; nace sin memoria (aprendiz hasta ponerse al dia).
            hosts[victim] = Start(victim);
            await load.At(3000);
            load.Stop();

            await load.Completion.WaitAsync(TimeSpan.FromMilliseconds(ClusterTime.Ms(30_000)));
            load.Errors.Should().BeEmpty("every call completes Ok");

            foreach (long key in keys)
            {
                long count = 0;
                ulong ledger = 0;
                for (int c = 0; c < Clients; c++)
                {
                    List<LoadCall> calls = load.Calls(c, key);
                    long own = 0, previous = long.MinValue;
                    for (int i = 0; i < calls.Count; i++)
                    {
                        LoadCall call = calls[i];
                        own += call.N;
                        count += call.N;
                        ledger += CounterGrain.Mix((ulong)c + 1, i + 1);
                        if (call.Durable)
                        {
                            call.Result.Should().BeGreaterThan(previous, $"durable results grow per key per client (client {c}, key {key}, call {i + 1})");
                            call.Result.Should().BeGreaterThanOrEqualTo(own, $"client {c}'s own adds up to call {i + 1} are applied before it");
                            previous = call.Result;
                        }
                    }
                }

                LoadLedgerState state = await links[0].LoadLedger.ReadAsync(key).AsTask().WaitAsync(TimeSpan.FromMilliseconds(ClusterTime.Ms(10_000)));
                state.Violations.Should().Be(0, $"key {key}: every (client, call) is applied once and in order");
                state.Applied.Should().Equal(Enumerable.Range(0, Clients).Select(c => (long)load.Calls(c, key).Count), $"key {key}: every issued call is committed and nothing beyond");
                state.Count.Should().Be(count, $"key {key}: committed count equals the sum of the successful adds");
                state.Ledger.Should().Be(ledger, $"key {key}: each (client, call) is applied exactly once");
            }

            failovers.Should().Contain(f => f.From == victim, "the routers saw the killed leader's partitions move");
            foreach (LoadLedgerHost? host in hosts) host!.GrainsNode!.Fault.Should().BeNull("no host fail-stops");
            output.WriteLine($"round {round} (seed {seed}): killed {victim} (led {most}), {load.Issued} calls in {load.Stopwatch.ElapsedMilliseconds} ms, {failovers.Count} failovers");
        }
        finally
        {
            foreach (LoadLedgerLink link in links) await link.DisposeAsync();
            foreach (GrainsClient client in grains) await client.DisposeAsync();
            foreach (LoadLedgerHost? host in hosts) if (host is not null) await host.StopGrainsAsync();
            foreach (TcpListener listener in listeners) listener.Stop();
            foreach (TestDirectory dir in dirs) dir.Dispose();

            LoadLedgerHost.Next = null;
            LoadLedgerHost.Last = null;
        }
    }

    /// <summary>Carga continua: un bucle por (cliente, clave) con hasta <see cref="Window"/> llamadas en vuelo; el ultimo es durable.</summary>
    sealed class NetworkLoad
    {
        readonly List<LoadCall>[][] _calls;
        readonly CancellationTokenSource _stop = new();
        readonly ConcurrentQueue<string> _errors = new();
        readonly long[] _keys;

        public NetworkLoad(List<LoadLedgerLink> links, long[] keys, int seed)
        {
            _keys = keys;
            _calls = new List<LoadCall>[links.Count][];
            var loops = new List<Task>();
            for (int c = 0; c < links.Count; c++)
            {
                _calls[c] = new List<LoadCall>[keys.Length];
                for (int k = 0; k < keys.Length; k++)
                {
                    var calls = _calls[c][k] = new List<LoadCall>();
                    int client = c, index = k;
                    loops.Add(Task.Run(() => RunAsync(links[client].LoadLedger, client, keys[index], calls, new Random(seed * 7919 + client * 131 + index))));
                }
            }

            Stopwatch = Stopwatch.StartNew();
            Completion = Task.WhenAll(loops);
        }

        public Stopwatch Stopwatch { get; }

        public Task Completion { get; }

        public IReadOnlyCollection<string> Errors => _errors;

        public int Issued => _calls.Sum(client => client.Sum(calls => calls.Count));

        public List<LoadCall> Calls(int client, long key) => _calls[client][Array.IndexOf(_keys, key)];

        public void Stop() => _stop.Cancel();

        // La duracion de la carga es la unica espera fija (como en P2c1).
        public Task At(int ms)
        {
            long remaining = ms - Stopwatch.ElapsedMilliseconds;
            return remaining > 0 ? Task.Delay((int)remaining) : Task.CompletedTask;
        }

        async Task RunAsync(LoadLedgerLink.LoadLedgerClient grain, int client, long key, List<LoadCall> calls, Random random)
        {
            var inFlight = new Queue<(LoadCall Call, Task<long> Task)>();
            bool last = false;
            while (!last)
            {
                if (inFlight.Count >= Window)
                {
                    await CompleteAsync(inFlight.Dequeue(), key);
                    continue;
                }

                // Al parar, una llamada durable mas: su Ok implica todo lo anterior de este (cliente, clave) comprometido.
                last = _stop.IsCancellationRequested;
                var call = new LoadCall(random.Next(1, 6), last || random.Next(2) == 0);
                calls.Add(call);
                long index = calls.Count;
                inFlight.Enqueue((call, call.Durable
                    ? grain.AddAndGetAsync(key, client, index, (int)call.N).AsTask()
                    : InputAsync(grain.AddAsync(key, client, index, (int)call.N))));
            }

            while (inFlight.Count > 0) await CompleteAsync(inFlight.Dequeue(), key);
        }

        static async Task<long> InputAsync(ValueTask call)
        {
            await call;
            return 0;
        }

        async Task CompleteAsync((LoadCall Call, Task<long> Task) item, long key)
        {
            try
            {
                long result = await item.Task;
                if (item.Call.Durable) item.Call.Result = result;
            }
            catch (Exception ex)
            {
                _errors.Enqueue($"key {key}: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}

[Grain(Replicas = 3, Partitions = 64)]
public interface ILoadLedger : IServiceUnit
{
    ValueTask Add([GrainKey] long id, int client, long index, int n);

    [Durable] ValueTask<long> AddAndGet([GrainKey] long id, int client, long index, int n);

    [Durable] ValueTask<LoadLedgerState> Read([GrainKey] long id);
}

/// <summary>
/// Cuenta, libro (suma de mezclas de (cliente, indice), independiente del orden) y ultimo indice aplicado por cliente; un indice que no es
/// el siguiente del cliente (repeticion, perdida o desorden) cuenta en <see cref="Violations"/>.
/// </summary>
[MemoryPackable]
public sealed partial class LoadLedgerState
{
    public long Count { get; set; }

    public ulong Ledger { get; set; }

    public long[] Applied { get; set; } = new long[4];

    public long Violations { get; set; }
}

public sealed class LoadLedger : ILoadLedger, IGrainState<LoadLedgerState>
{
    public LoadLedgerState State { get; set; } = new();

    public ValueTask Add(long id, int client, long index, int n)
    {
        Apply(client, index, n);
        return default;
    }

    public ValueTask<long> AddAndGet(long id, int client, long index, int n) => new(Apply(client, index, n));

    public ValueTask<LoadLedgerState> Read(long id) => new(State);

    long Apply(int client, long index, int n)
    {
        if (index != State.Applied[client] + 1) State.Violations++;
        State.Applied[client] = index;
        State.Ledger += CounterGrain.Mix((ulong)client + 1, index);
        return State.Count += n;
    }
}

[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true), ServiceProvider(exportTransients: true), Transient<ILoadLedger, LoadLedger>]
public partial class LoadLedgerHost
{
    // Start crea el contenedor por dentro: la prueba pasa la configuracion del siguiente arranque y recoge el contenedor arrancado.
    internal static GrainsSetup? Next;
    internal static LoadLedgerHost? Last;

    private partial GrainsSetup ConfigureGrains()
    {
        Last = this;
        return Next ?? throw new InvalidOperationException("No setup for this start.");
    }
}

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<ILoadLedger>, ServiceProvider]
public sealed partial class LoadLedgerLink;
