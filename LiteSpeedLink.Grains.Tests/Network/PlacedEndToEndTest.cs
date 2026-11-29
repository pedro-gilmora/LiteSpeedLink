using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

using FluentAssertions;

using LiteSpeedLink.Grains.Tests.Persistence;
using LiteSpeedLink.Tests;

using MemoryPack;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Grains.Network;
using SourceCrafter.LiteSpeedLink.Grains.Storage;

using static LiteSpeedLink.Grains.Tests.ClusterTestKit;

namespace LiteSpeedLink.Grains.Tests;

/// <summary>
/// Colocacion de grains de un host (<c>[GrainCluster]</c>, <c>Replicas = 1</c>) en tres hosts generados en 127.0.0.1-3 con TLS mutuo,
/// como Orleans: una activacion por clave en el dueno (rango 0 de <see cref="Placement.Replicas"/>), el siguiente por rango si el dueno
/// cae (lee el estado persistido) y una activacion duplicada pierde por etag. El almacen es comun a los hosts.
/// </summary>
[Collection("Cluster")]
public sealed class PlacedEndToEndTest
{
    const int Partitions = 64;

    static readonly X509Certificate2 Ca = TestCertificates.CreateAuthority("CN=Grains Placed CA");
    static readonly X509Certificate2[] HostCerts = [.. Enumerable.Range(0, 3).Select(i => TestCertificates.CreateLeaf(Ca, $"host-{i}", Ip(i)))];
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

    // El id de unidad del generador: FNV-1a de 31 bits del nombre completo del contrato.
    static int UnitId(string contract)
    {
        uint hash = 2166136261;
        foreach (char ch in contract) hash = unchecked((hash ^ ch) * 16777619);
        return (int)(hash & 0x7FFFFFFF);
    }

    // Sin StatePath: un host solo con unidades colocadas no guarda estado de Raft.
    static GrainsOptions Options(int[] ports, int? self) => new()
    {
        Epoch = 1,
        Self = self,
        Hosts = [.. Enumerable.Range(0, 3).Select(i => new GrainsHostEntry { Address = $"{Ip(i)}:{ports[i]}" })],
    };

    static Func<long, int, int> Ranks(int[] ports)
    {
        var topology = new GrainTopology(1, [.. Options(ports, null).Hosts.Select(h => new GrainHostInfo(h.Address, null))]);
        int unit = UnitId(typeof(IPlacedCounter).FullName!);
        return (key, rank) =>
        {
            var ranks = new int[3];
            Placement.Replicas(topology, unit, Placement.Partition<long, LongCodec>(key, Partitions), ranks);
            return ranks[rank];
        };
    }

    [NetworkTest.LoopbackAliasFact]
    public Task MemoryStore() => RunAsync(new MemoryGrainStorage());

    /// <summary>La misma prueba con la red de grains sin TLS (<see cref="GrainsSetup.Plaintext"/>, <see cref="GrainsClient.CreatePlaintext"/>).</summary>
    [NetworkTest.LoopbackAliasFact]
    public Task PlaintextMemoryStore() => RunAsync(new MemoryGrainStorage(), plaintext: true);

    /// <summary>
    /// Un dueno vivo para TCP pero atascado (acepta y nunca hace el handshake), como un host recien caido cuyo connect Windows reintenta:
    /// pasado <see cref="GrainsOptions.ConnectTimeoutMs"/> queda sospechoso y la llamada va al siguiente por rango, sin esperar los 10 s del
    /// plazo por defecto de LSL.
    /// </summary>
    [NetworkTest.LoopbackAliasFact]
    public async Task StuckOwnerFailsOverWithinTheConnectTimeout()
    {
        SharedPlacedStorage.Inner = new MemoryGrainStorage();
        using var stuck = new NetworkTest.StuckListener(Ip(0));
        int[] ports = [stuck.Port, FreePort(Ip(1)), FreePort(Ip(2))];
        Func<long, int, int> rank = Ranks(ports);
        var hosts = new (TcpListener Listener, PlacedHost Host)?[3];

        try
        {
            for (int i = 1; i < 3; i++)
            {
                PlacedHost.Next = new GrainsSetup(Options(ports, i), HostCerts[i], Ca);
                hosts[i] = (PlacedHost.Start(0), PlacedHost.Last!);
            }

            await using GrainsClient grains = GrainsClient.Create(Options(ports, null), ClientCert, Ca);
            await using var link = new PlacedLink("127.0.0.1", ((IPEndPoint)hosts[1]!.Value.Listener.LocalEndpoint).Port) { Grains = grains };

            long key = Enumerable.Range(0, 1000).First(k => rank(k, 0) == 0);
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            (await link.PlacedCounter.AddAsync(key, 5)).Should().Be(5);
            elapsed.Stop();

            stuck.Accepted.Should().BeGreaterThan(0, "the owner is tried first");
            (await link.PlacedCounter.WhereAsync(key)).Should().Be(rank(key, 1));
            elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "the stuck owner is given up after Grains.ConnectTimeoutMs, not LSL's 10 s");
        }
        finally
        {
            foreach (var host in hosts)
            {
                if (host is not { } h) continue;

                h.Listener.Stop();
                Eventually(() => h.Host.GrainsNode is null);
            }

            PlacedHost.Next = null;
            PlacedHost.Last = null;
        }
    }

    [PlacedRedisFact]
    public async Task RedisStore()
    {
        await using var redis = new RedisGrainStorage(new() { ConnectionString = TestStores.Redis, KeyPrefix = "lsl:test:placed:" + Guid.NewGuid().ToString("N") });
        await RunAsync(redis);
    }

    static async Task RunAsync(IGrainStorage storage, bool plaintext = false)
    {
        SharedPlacedStorage.Inner = storage;
        int[] ports = [.. Enumerable.Range(0, 3).Select(i => FreePort(Ip(i)))];
        var hosts = new (TcpListener Listener, PlacedHost Host)?[3];
        GrainsOptions Options(int? self) => PlacedEndToEndTest.Options(ports, self);
        GrainsSetup Setup(int i) => plaintext ? GrainsSetup.Plaintext(Options(i)) : new GrainsSetup(Options(i), HostCerts[i], Ca);
        GrainsClient Client() => plaintext ? GrainsClient.CreatePlaintext(Options(null)) : GrainsClient.Create(Options(null), ClientCert, Ca);
        Func<long, int, int> Rank = Ranks(ports);

        try
        {
            for (int i = 0; i < 3; i++)
            {
                PlacedHost.Next = Setup(i);
                TcpListener listener = PlacedHost.Start(0);
                hosts[i] = (listener, PlacedHost.Last!);
                Assert.NotNull(PlacedHost.Last!.GrainsNode);
            }

            int lslPort = ((IPEndPoint)hosts[0]!.Value.Listener.LocalEndpoint).Port;
            // Sospecha larga: ninguna llamada vuelve a probar el host caido durante la prueba (cada connect rechazado tarda hasta Grains.ConnectTimeoutMs).
            await using GrainsClient grains = Client();
            grains.SuspectMs = 60_000;
            await using var link = new PlacedLink("127.0.0.1", lslPort) { Grains = grains };

            // Cada clave se activa en su dueno, rango 0 de su particion; las claves se reparten entre los tres hosts.
            long[] keys = [.. Enumerable.Range(0, 24).Select(k => (long)k)];
            foreach (long key in keys)
            {
                (await link.PlacedCounter.AddAsync(key, key + 1)).Should().Be(key + 1);
                (await link.PlacedCounter.WhereAsync(key)).Should().Be(Rank(key, 0), "key {0} lives on its owner", key);
            }

            keys.Select(k => Rank(k, 0)).Distinct().Should().HaveCount(3);
            link.PlacedCounter.Get(keys[^1]).Should().Be(keys[^1] + 1);

            // Muere el dueno de la clave 0: su nodo se para (conexiones cerradas); el contenedor, con sus activaciones viejas, sigue.
            int victim = Rank(0, 0);
            long[] moved = [.. keys.Where(k => Rank(k, 0) == victim)];
            await hosts[victim]!.Value.Host.StopGrainsAsync();

            // Sus claves van al siguiente por rango, que las activa y lee el estado guardado; las demas no se mueven. Si el cliente aun no vio
            // cerrarse su conexion con el dueno parado, la primera llamada sale por ella y falla (a lo sumo una vez, sin repeticion) y deja el
            // host sospechoso; el dueno parado no la ejecuto, asi que se repite.
            foreach (long key in moved)
            {
                long added;
                try
                {
                    added = await link.PlacedCounter.AddAsync(key, 100);
                }
                catch (IOException) when (key == moved[0])
                {
                    added = await link.PlacedCounter.AddAsync(key, 100);
                }

                added.Should().Be(key + 101, "key {0} reloads its state on the next host", key);
                (await link.PlacedCounter.WhereAsync(key)).Should().Be(Rank(key, 1));
            }

            foreach (long key in keys.Except(moved)) (await link.PlacedCounter.WhereAsync(key)).Should().Be(Rank(key, 0));

            // Vuelve el dueno mientras el siguiente tiene la clave activa: dos activaciones de la misma clave. El contenedor del dueno conserva
            // la suya, con un etag viejo; un cliente sin sospechas va al dueno y su escritura pierde por etag.
            long moved0 = moved[0];
            PlacedHost.Next = Setup(victim);
            await hosts[victim]!.Value.Host.StartGrainsAsync();

            await using GrainsClient fresh = Client();
            await using var other = new PlacedLink("127.0.0.1", lslPort) { Grains = fresh };

            (await other.PlacedCounter.WhereAsync(moved0)).Should().Be(victim);
            var conflict = await Assert.ThrowsAsync<GrainCallException>(() => other.PlacedCounter.AddAsync(moved0, 1).AsTask());
            conflict.Message.Should().Contain("changed in the store");

            // Desalojada, la siguiente llamada activa otra vez la clave y lee lo que escribio el otro host.
            (await other.PlacedCounter.AddAsync(moved0, 1)).Should().Be(moved0 + 102);

            // El primer cliente aun sospecha del dueno: va al siguiente, cuya activacion ahora es la vieja.
            (await link.PlacedCounter.WhereAsync(moved0)).Should().Be(Rank(moved0, 1));
            await Assert.ThrowsAsync<GrainCallException>(() => link.PlacedCounter.AddAsync(moved0, 1).AsTask());
            (await link.PlacedCounter.AddAsync(moved0, 1)).Should().Be(moved0 + 103);

            // Una lectura de la activacion del dueno no va al almacen: como en Orleans, una activacion duplicada puede leer estado viejo;
            // solo la escritura pierde por etag, y tras el desalojo se relee lo ultimo.
            other.PlacedCounter.Get(moved0).Should().Be(moved0 + 102);
            await Assert.ThrowsAsync<GrainCallException>(() => other.PlacedCounter.AddAsync(moved0, 1).AsTask());
            (await other.PlacedCounter.AddAsync(moved0, 1)).Should().Be(moved0 + 104);
        }
        finally
        {
            foreach (var host in hosts)
            {
                if (host is not { } h) continue;

                h.Listener.Stop();
                Eventually(() => h.Host.GrainsNode is null);
            }

            PlacedHost.Next = null;
            PlacedHost.Last = null;
        }
    }

    /// <summary>Redis de <c>LSL_TEST_REDIS</c> (o el contenedor local) y las direcciones 127.0.0.2-3; se salta si falta alguno.</summary>
    public sealed class PlacedRedisFactAttribute : FactAttribute
    {
        public PlacedRedisFactAttribute()
        {
            if (OperatingSystem.IsMacOS()) Skip = "macOS routes only 127.0.0.1 on lo0 by default; these tests bind 127.0.0.2 and 127.0.0.3.";
            else if (TestStores.RedisSkip.Value is { } reason) Skip = reason;
        }
    }
}

[Grain(Partitions = 64, Storage = "placed")]
public interface IPlacedCounter : IServiceUnit
{
    ValueTask<long> Add([GrainKey] long id, long n);

    ValueTask<int> Where([GrainKey] long id);

    long Get([GrainKey] long id);
}

[MemoryPackable]
public sealed partial class PlacedCounterState
{
    public long Value { get; set; }
}

public sealed class PlacedCounter(int self) : IPlacedCounter, IPersistentGrain<PlacedCounterState>
{
    public IPersistentState<PlacedCounterState> State { get; set; } = null!;

    public async ValueTask<long> Add(long id, long n)
    {
        State.State.Value += n;
        await State.WriteStateAsync();
        return State.State.Value;
    }

    // El host que sirve la llamada (su Grains.Self).
    public ValueTask<int> Where(long id) => new(self);

    public long Get(long id) => State.State.Value;
}

/// <summary>El almacen comun de los hosts de la prueba (cada host tiene su contenedor).</summary>
public sealed class SharedPlacedStorage : IGrainStorage
{
    internal static IGrainStorage Inner = new MemoryGrainStorage();

    public ValueTask<(byte[]? State, string? Etag)> ReadAsync(string unit, ReadOnlyMemory<byte> key) => Inner.ReadAsync(unit, key);

    public ValueTask<string> WriteAsync(string unit, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> state, string? etag) => Inner.WriteAsync(unit, key, state, etag);

    public ValueTask<string?> ClearAsync(string unit, ReadOnlyMemory<byte> key, string? etag) => Inner.ClearAsync(unit, key, etag);
}

[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true), ServiceProvider(exportTransients: true),
 Transient<IPlacedCounter, PlacedCounter>(source: nameof(_Counter)), Singleton<IGrainStorage, SharedPlacedStorage>("placed"), GrainCluster]
public partial class PlacedHost
{
    // Start crea el contenedor por dentro: la prueba pasa la configuracion del siguiente arranque y recoge el contenedor arrancado.
    internal static GrainsSetup? Next;
    internal static PlacedHost? Last;
    int _self = -1;

    private partial GrainsSetup ConfigureGrains()
    {
        Last = this;
        GrainsSetup setup = Next ?? throw new InvalidOperationException("No setup for this start.");
        _self = setup.Options.Self ?? -1;
        return setup;
    }

    // Los singletons del contenedor son estaticos (compartidos por los tres hosts): el indice va por la instancia.
    static PlacedCounter _Counter([Root] PlacedHost host) => new(host._self);
}

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<IPlacedCounter>, ServiceProvider, GrainCluster]
public sealed partial class PlacedLink;
