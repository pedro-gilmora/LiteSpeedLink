using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BenchmarkDotNet.Attributes;
using LiteSpeedLink.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orleans.Configuration;
using Orleans.Connections.Security;
using Orleans.Serialization;
using Orleans.Storage;
using SourceCrafter.LiteSpeedLink.Grains.Network;
using SourceCrafter.LiteSpeedLink.Grains.Storage;

namespace LiteSpeedLink.Benchmarks.Orleans;

/// <summary>
/// Paridad con Orleans, escenarios A-E (plan <c>2026-11-28-lsl-grains-orleans-parity.md</c>): las mismas condiciones a los dos lados.
/// <list type="bullet">
/// <item>Un proceso (el de BenchmarkDotNet) con hosts y cliente sobre loopback; mismo job (<see cref="HarnessConfig"/>), mismos hosts,
/// mismo modo TLS (1.2, mutuo, certificados de la misma CA del banco), serializadores binarios (MemoryPack frente al de Orleans, tambien
/// en el almacen: <see cref="OrleansGrainStorageSerializer"/>).</item>
/// <item>Fila <c>Call</c>: <c>Add(clave 0, 1)</c>, que muta el contador de la activacion y devuelve el valor nuevo (E: ademas
/// <c>WriteStateAsync</c> antes de responder). <c>Call_x100</c>: 100 llamadas concurrentes a las claves 0..99, una por grain.</item>
/// <item>Un <c>GlobalSetup</c> por sistema (con <c>MemoryRandomization</c> BenchmarkDotNet lo repite en cada iteracion; ver C3 en PLAN.md).</item>
/// </list>
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkDotNet.Configs.BenchmarkLogicalGroupRule.ByCategory)]
public abstract class ParityBenchmarks
{
    internal const int Concurrent = 100;

    protected abstract Task StartLslAsync();

    protected abstract ValueTask StopLslAsync();

    protected abstract ValueTask<long> LslAdd(long key);

    protected abstract Task StartOrleansAsync();

    protected abstract ValueTask StopOrleansAsync();

    protected abstract ValueTask<long> OrleansAdd(int key);

    // Una llamada suelta por clave, para la sonda de latencia por llamada (--probe-latency).
    internal ValueTask<long> LslCall(long key) => LslAdd(key);

    internal ValueTask<long> OrleansCall(int key) => OrleansAdd(key);

    /// <summary>Ambos sistemas (<c>--check</c>).</summary>
    public async Task CheckAsync()
    {
        await SetupLsl();
        await CleanupLsl();
        await SetupOrleans();
        await CleanupOrleans();
    }

    [GlobalSetup(Targets = [nameof(Lsl_Call), nameof(Lsl_Call_x100)])]
    public async Task SetupLsl()
    {
        await StartLslAsync();
        // Calienta (activa las 100 claves) y valida antes de medir.
        await Lsl_Call();
        await Lsl_Call_x100();
    }

    [GlobalSetup(Targets = [nameof(Orleans_Call), nameof(Orleans_Call_x100)])]
    public async Task SetupOrleans()
    {
        await StartOrleansAsync();
        await Orleans_Call();
        await Orleans_Call_x100();
    }

    [GlobalCleanup(Targets = [nameof(Lsl_Call), nameof(Lsl_Call_x100)])]
    public async Task CleanupLsl() => await StopLslAsync();

    [GlobalCleanup(Targets = [nameof(Orleans_Call), nameof(Orleans_Call_x100)])]
    public async Task CleanupOrleans() => await StopOrleansAsync();

    [Benchmark(Baseline = true), BenchmarkCategory("Call")]
    public async Task<long> Lsl_Call() => Positive(await LslAdd(0));

    [Benchmark, BenchmarkCategory("Call")]
    public async Task<long> Orleans_Call() => Positive(await OrleansAdd(0));

    [Benchmark(Baseline = true), BenchmarkCategory("Call_x100")]
    public async Task<int> Lsl_Call_x100()
    {
        var calls = new Task<long>[Concurrent];
        for (int i = 0; i < calls.Length; i++) calls[i] = LslAdd(i).AsTask();
        return All(await Task.WhenAll(calls));
    }

    [Benchmark, BenchmarkCategory("Call_x100")]
    public async Task<int> Orleans_Call_x100()
    {
        var calls = new Task<long>[Concurrent];
        for (int i = 0; i < calls.Length; i++) calls[i] = OrleansAdd(i).AsTask();
        return All(await Task.WhenAll(calls));
    }

    // Cada clave solo crece (suma 1 por llamada): un 0 o negativo es un resultado incorrecto.
    internal static long Positive(long value) => value > 0 ? value : throw new InvalidOperationException($"Add returned {value}");

    static int All(long[] values)
    {
        foreach (long value in values) Positive(value);
        return values.Length;
    }
}

/// <summary>A. Un host, sin TLS: LSL P1 (<c>GrainTable</c>, estado en memoria) frente a un silo.</summary>
public class ParityA_OneHost : ParityBenchmarks
{
    TcpListener _host = null!;
    ParityLink _link = null!;
    ParityLink.ParityCounterClient _lsl = null!;
    OrleansParityCluster _orleans = null!;
    IParityGrain[] _grains = null!;

    protected override Task StartLslAsync()
    {
        _host = ParityHost.Start(0);
        _link = new ParityLink("127.0.0.1", ((IPEndPoint)_host.LocalEndpoint).Port);
        _lsl = _link.ParityCounter;
        return Task.CompletedTask;
    }

    protected override async ValueTask StopLslAsync()
    {
        await _link.DisposeAsync();
        _host.Stop();
    }

    protected override ValueTask<long> LslAdd(long key) => _lsl.AddAsync(key, 1);

    protected override async Task StartOrleansAsync()
    {
        _orleans = await OrleansParityCluster.StartAsync(silos: 1, tls: false, ParityStore.Memory);
        _grains = [.. Enumerable.Range(0, Concurrent).Select(k => _orleans.Client.GetGrain<IParityGrain>(k))];
    }

    protected override ValueTask StopOrleansAsync() => _orleans.DisposeAsync();

    protected override ValueTask<long> OrleansAdd(int key) => _grains[key].Add(1);
}

/// <summary>B. Un host, TLS mutuo: el mismo certificado a los dos lados en LSL (su modo mutuo por defecto, fijado) y en Orleans.</summary>
public class ParityB_OneHostMtls : ParityBenchmarks
{
    TcpListener _host = null!;
    ParityTlsLink _link = null!;
    ParityTlsLink.ParityCounterClient _lsl = null!;
    OrleansParityCluster _orleans = null!;
    IParityGrain[] _grains = null!;

    protected override Task StartLslAsync()
    {
        _host = ParityTlsHost.Start(0, ParityCerts.Shared.Single);
        _link = new ParityTlsLink("127.0.0.1", ((IPEndPoint)_host.LocalEndpoint).Port, ParityCerts.Shared.Single);
        _lsl = _link.ParityCounter;
        return Task.CompletedTask;
    }

    protected override async ValueTask StopLslAsync()
    {
        await _link.DisposeAsync();
        _host.Stop();
    }

    protected override ValueTask<long> LslAdd(long key) => _lsl.AddAsync(key, 1);

    protected override async Task StartOrleansAsync()
    {
        _orleans = await OrleansParityCluster.StartAsync(silos: 1, tls: true, ParityStore.Memory);
        _grains = [.. Enumerable.Range(0, Concurrent).Select(k => _orleans.Client.GetGrain<IParityGrain>(k))];
    }

    protected override ValueTask StopOrleansAsync() => _orleans.DisposeAsync();

    protected override ValueTask<long> OrleansAdd(int key) => _grains[key].Add(1);
}

/// <summary>
/// C. Tres hosts, sin TLS: grains colocados de LSL con la red de grains en texto plano (<see cref="GrainsSetup.Plaintext"/>) frente a 3
/// silos sin <c>UseTls</c>.
/// </summary>
public class ParityC_ThreeHosts : ParityBenchmarks
{
    LslParityCluster _lslCluster = null!;
    ParityClusterLink.ParityCounterClient _lsl = null!;
    OrleansParityCluster _orleans = null!;
    IParityGrain[] _grains = null!;

    protected override async Task StartLslAsync()
    {
        _lslCluster = await LslParityCluster.StartAsync(ParityStore.Memory, tls: false);
        _lsl = _lslCluster.Link.ParityCounter;
    }

    protected override ValueTask StopLslAsync() => _lslCluster.DisposeAsync();

    protected override ValueTask<long> LslAdd(long key) => _lsl.AddAsync(key, 1);

    protected override async Task StartOrleansAsync()
    {
        _orleans = await OrleansParityCluster.StartAsync(silos: 3, tls: false, ParityStore.Memory);
        _grains = [.. Enumerable.Range(0, Concurrent).Select(k => _orleans.Client.GetGrain<IParityGrain>(k))];
    }

    protected override ValueTask StopOrleansAsync() => _orleans.DisposeAsync();

    protected override ValueTask<long> OrleansAdd(int key) => _grains[key].Add(1);
}

/// <summary>
/// D. Tres hosts, TLS mutuo: grains colocados de LSL (<c>[GrainCluster]</c>, el cliente va al dueno) frente a 3 silos (clustering de
/// desarrollo, el cliente entra por los gateways).
/// </summary>
public class ParityD_ThreeHostsMtls : ParityBenchmarks
{
    LslParityCluster _lslCluster = null!;
    ParityClusterLink.ParityCounterClient _lsl = null!;
    OrleansParityCluster _orleans = null!;
    IParityGrain[] _grains = null!;

    protected override async Task StartLslAsync()
    {
        _lslCluster = await LslParityCluster.StartAsync(ParityStore.Memory);
        _lsl = _lslCluster.Link.ParityCounter;
    }

    protected override ValueTask StopLslAsync() => _lslCluster.DisposeAsync();

    protected override ValueTask<long> LslAdd(long key) => _lsl.AddAsync(key, 1);

    protected override async Task StartOrleansAsync()
    {
        _orleans = await OrleansParityCluster.StartAsync(silos: 3, tls: true, ParityStore.Memory);
        _grains = [.. Enumerable.Range(0, Concurrent).Select(k => _orleans.Client.GetGrain<IParityGrain>(k))];
    }

    protected override ValueTask StopOrleansAsync() => _orleans.DisposeAsync();

    protected override ValueTask<long> OrleansAdd(int key) => _grains[key].Add(1);
}

/// <summary>E. D + <c>WriteStateAsync</c> en cada llamada a Redis (LSL <c>RedisGrainStorage</c>; Orleans, su proveedor oficial).</summary>
public class ParityE_Redis : ParityBenchmarks
{
    LslParityCluster _lslCluster = null!;
    ParityClusterLink.ParityRedisCounterClient _lsl = null!;
    OrleansParityCluster _orleans = null!;
    IParityRedisGrain[] _grains = null!;

    protected override async Task StartLslAsync()
    {
        _lslCluster = await LslParityCluster.StartAsync(ParityStore.Redis);
        _lsl = _lslCluster.Link.ParityRedisCounter;
    }

    protected override ValueTask StopLslAsync() => _lslCluster.DisposeAsync();

    protected override ValueTask<long> LslAdd(long key) => _lsl.AddAsync(key, 1);

    protected override async Task StartOrleansAsync()
    {
        _orleans = await OrleansParityCluster.StartAsync(silos: 3, tls: true, ParityStore.Redis);
        _grains = [.. Enumerable.Range(0, Concurrent).Select(k => _orleans.Client.GetGrain<IParityRedisGrain>(k))];
    }

    protected override ValueTask StopOrleansAsync() => _orleans.DisposeAsync();

    protected override ValueTask<long> OrleansAdd(int key) => _grains[key].Add(1);
}

/// <summary>E. D + <c>WriteStateAsync</c> en cada llamada a PostgreSQL (LSL <c>PostgresGrainStorage</c>; Orleans, ADO.NET + Npgsql con sus scripts).</summary>
public class ParityE_Postgres : ParityBenchmarks
{
    LslParityCluster _lslCluster = null!;
    ParityClusterLink.ParityPgCounterClient _lsl = null!;
    OrleansParityCluster _orleans = null!;
    IParityPgGrain[] _grains = null!;

    protected override async Task StartLslAsync()
    {
        _lslCluster = await LslParityCluster.StartAsync(ParityStore.Postgres);
        _lsl = _lslCluster.Link.ParityPgCounter;
    }

    protected override ValueTask StopLslAsync() => _lslCluster.DisposeAsync();

    protected override ValueTask<long> LslAdd(long key) => _lsl.AddAsync(key, 1);

    protected override async Task StartOrleansAsync()
    {
        _orleans = await OrleansParityCluster.StartAsync(silos: 3, tls: true, ParityStore.Postgres);
        _grains = [.. Enumerable.Range(0, Concurrent).Select(k => _orleans.Client.GetGrain<IParityPgGrain>(k))];
    }

    protected override ValueTask StopOrleansAsync() => _orleans.DisposeAsync();

    protected override ValueTask<long> OrleansAdd(int key) => _grains[key].Add(1);
}

public enum ParityStore
{
    Memory,
    Redis,
    Postgres,
}

/// <summary>Almacenes del banco (contenedores <c>lsl-bench-redis</c> y <c>lsl-bench-postgres</c>), las mismas cadenas a los dos lados.</summary>
public static class ParityStoreSetup
{
    public const string Redis = "localhost:6379";
    // Tope del pool igual a los dos lados: el contenedor admite 100 conexiones (97 sin las reservadas) y Orleans x100 abria mas (53300).
    // Sentencias autopreparadas: opcion de la cadena de Npgsql, al alcance de un usuario de Orleans, asi que va en la cadena comun (el
    // almacen LSL la pone por defecto si falta; el ADO.NET de Orleans usa la cadena tal cual). No Reset On Close no: ver el almacen.
    public const string Postgres = "Host=localhost;Port=5432;Username=bench;Password=bench;Database=orleans;Maximum Pool Size=90;Max Auto Prepare=8";

    /// <summary>Crea el almacen LSL de la corrida (los hosts del proceso lo comparten: sus singletons son estaticos).</summary>
    public static void OpenLsl(ParityStore store)
    {
        switch (store)
        {
            case ParityStore.Redis:
                ParityRedisStore.Inner = Traced(new RedisGrainStorage(new() { ConnectionString = Redis, KeyPrefix = "lsl:parity" }));
                break;
            case ParityStore.Postgres:
                ParityPgStore.Inner = Traced(new PostgresGrainStorage(new() { ConnectionString = Postgres, Table = "lsl_parity_state" }));
                break;
        }
    }

    // FAILOVER_TRACE=1 (solo el failover): cada operacion del almacen de mas de 50 ms, para explicar un tiempo.
    static SourceCrafter.LiteSpeedLink.IGrainStorage Traced(SourceCrafter.LiteSpeedLink.IGrainStorage store)
        => Environment.GetEnvironmentVariable("FAILOVER_TRACE") == "1" ? new TracingStore(store) : store;

    sealed class TracingStore(SourceCrafter.LiteSpeedLink.IGrainStorage inner) : SourceCrafter.LiteSpeedLink.IGrainStorage, IAsyncDisposable
    {
        public async ValueTask<(byte[]? State, string? Etag)> ReadAsync(string unit, ReadOnlyMemory<byte> key)
        {
            long start = Stopwatch.GetTimestamp();
            try { return await inner.ReadAsync(unit, key); }
            finally { Report("read", start); }
        }

        public async ValueTask<string> WriteAsync(string unit, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> state, string? etag)
        {
            long start = Stopwatch.GetTimestamp();
            try { return await inner.WriteAsync(unit, key, state, etag); }
            finally { Report("write", start); }
        }

        public ValueTask<string?> ClearAsync(string unit, ReadOnlyMemory<byte> key, string? etag) => inner.ClearAsync(unit, key, etag);

        static void Report(string what, long start)
        {
            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
            if (elapsed.TotalMilliseconds > 50) Console.WriteLine($"  store {what} took {elapsed.TotalMilliseconds:F0} ms");
        }

        public ValueTask DisposeAsync() => inner is IAsyncDisposable d ? d.DisposeAsync() : default;
    }

    public static async ValueTask CloseLslAsync()
    {
        if (ParityRedisStore.Inner is IAsyncDisposable redis) await redis.DisposeAsync();
        if (ParityPgStore.Inner is IAsyncDisposable pg) await pg.DisposeAsync();
        ParityRedisStore.Inner = null;
        ParityPgStore.Inner = null;
    }

    /// <summary>Aplica los scripts oficiales de Orleans (recursos incrustados, v10.4.2) a la base <c>orleans</c> si aun no estan.</summary>
    public static async Task EnsureOrleansSchemaAsync()
    {
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(Postgres);
        await using (NpgsqlCommand check = source.CreateCommand("SELECT to_regclass('orleansquery') IS NOT NULL AND to_regclass('orleansstorage') IS NOT NULL"))
        {
            if ((bool)(await check.ExecuteScalarAsync())!) return;
        }

        foreach (string script in new[] { "PostgreSQL-Main.sql", "PostgreSQL-Persistence.sql" })
        {
            using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(script) ?? throw new InvalidOperationException($"Missing resource {script}.");
            using var reader = new StreamReader(stream);
            await using NpgsqlCommand command = source.CreateCommand(await reader.ReadToEndAsync());
            await command.ExecuteNonQueryAsync();
        }
    }
}

/// <summary>
/// Certificados del banco, de una CA propia (como los del cluster replicado): <see cref="Single"/> compartido por host y cliente en B
/// (modo mutuo por defecto de LSL, fijado), una hoja por host (SAN 127.0.0.1-3) y uno de cliente en D/E. Se exportan a una carpeta para
/// los procesos hijos del failover.
/// </summary>
public sealed class ParityCerts
{
    public const int HostCount = 3;

    static readonly Lazy<ParityCerts> s_shared = new(Create);

    public static ParityCerts Shared => s_shared.Value;

    public required X509Certificate2 Ca { get; init; }
    public required X509Certificate2 Single { get; init; }
    public required X509Certificate2[] Hosts { get; init; }
    public required X509Certificate2 Client { get; init; }

    public static string Ip(int i) => $"127.0.0.{i + 1}";

    static ParityCerts Create()
    {
        X509Certificate2 ca = TestCertificates.CreateAuthority("CN=Bench Parity CA");
        return new()
        {
            Ca = ca,
            Single = TestCertificates.CreateLeaf(ca, "single", "127.0.0.1"),
            Hosts = [.. Enumerable.Range(0, HostCount).Select(i => TestCertificates.CreateLeaf(ca, $"host-{i}", Ip(i)))],
            Client = TestCertificates.CreateClient(ca, "client", "grains-client"),
        };
    }

    public string Export()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "parity-certs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "ca.cer"), Ca.Export(X509ContentType.Cert));
        File.WriteAllBytes(Path.Combine(dir, "client.pfx"), Client.Export(X509ContentType.Pfx, ""));
        for (int i = 0; i < Hosts.Length; i++) File.WriteAllBytes(Path.Combine(dir, $"host-{i}.pfx"), Hosts[i].Export(X509ContentType.Pfx, ""));
        return dir;
    }

    public static ParityCerts Load(string dir)
    {
        static X509Certificate2 Pfx(string path) => X509CertificateLoader.LoadPkcs12FromFile(path, "", X509KeyStorageFlags.Exportable);
        X509Certificate2 host0 = Pfx(Path.Combine(dir, "host-0.pfx"));
        return new()
        {
            Ca = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(dir, "ca.cer")),
            Single = host0,
            Hosts = [host0, .. Enumerable.Range(1, HostCount - 1).Select(i => Pfx(Path.Combine(dir, $"host-{i}.pfx")))],
            Client = Pfx(Path.Combine(dir, "client.pfx")),
        };
    }

    /// <summary>Cadena hasta <see cref="Ca"/> como unica raiz, sin revocacion (lo que valida la red de grains de LSL).</summary>
    public bool Chains(X509Certificate2 certificate)
    {
        using var chain = new X509Chain { ChainPolicy = TestCertificates.TrustOnly(Ca) };
        return chain.Build(certificate);
    }
}

/// <summary>
/// Cluster LSL de grains colocados: 3 hosts generados en 127.0.0.1-3 (red de grains con TLS mutuo, o en texto plano con <c>tls: false</c>;
/// opciones por defecto, sin <c>StatePath</c>) y un cliente generado con su <see cref="GrainsClient"/>. Con <c>childIndex</c>, ese host
/// corre en un proceso hijo (failover, siempre con TLS: muerte abrupta con <see cref="Process.Kill()"/>).
/// </summary>
public sealed class LslParityCluster : IAsyncDisposable
{
    readonly ParityStore _store;
    readonly int[] _ports = [.. Enumerable.Range(0, ParityCerts.HostCount).Select(i => FreePort(ParityCerts.Ip(i)))];
    readonly List<TcpListener> _listeners = [];
    readonly ParityClusterHost?[] _hosts = new ParityClusterHost?[ParityCerts.HostCount];
    Process? _child;
    GrainsClient? _grains;

    LslParityCluster(ParityStore store) => _store = store;

    public ParityClusterLink Link { get; private set; } = null!;

    public GrainsOptions Options(int? self) => new()
    {
        Epoch = 1,
        Self = self,
        // PLACED_TIMEOUT_MS: A/B del plazo de las llamadas colocadas (-1 sin plazo); por defecto el de GrainsOptions.
        PlacedCallTimeoutMs = int.TryParse(Environment.GetEnvironmentVariable("PLACED_TIMEOUT_MS"), out int timeoutMs) ? timeoutMs : new GrainsOptions().PlacedCallTimeoutMs,
        // HOST_SILENCE_MS: A/B de la vigilancia de silencio del cliente (0 la desactiva); por defecto la de GrainsOptions.
        HostSilenceMs = int.TryParse(Environment.GetEnvironmentVariable("HOST_SILENCE_MS"), out int silenceMs) ? silenceMs : new GrainsOptions().HostSilenceMs,
        Hosts = [.. Enumerable.Range(0, ParityCerts.HostCount).Select(i => new GrainsHostEntry { Address = $"{ParityCerts.Ip(i)}:{_ports[i]}" })],
    };

    public static async Task<LslParityCluster> StartAsync(ParityStore store, int? childIndex = null, string? certDir = null, bool tls = true)
    {
        if (!tls && childIndex is not null) throw new NotSupportedException("The failover child host runs with mutual TLS.");
        var cluster = new LslParityCluster(store);
        try
        {
            ParityCerts certs = ParityCerts.Shared;
            ParityStoreSetup.OpenLsl(store);
            for (int i = 0; i < ParityCerts.HostCount; i++)
            {
                if (i == childIndex)
                {
                    (cluster._child, _) = await ChildProcess.StartAsync(
                        $"--parity-lsl-host {i} {store} {certDir} {string.Join(' ', cluster.Options(null).Hosts.Select(h => h.Address))}");
                    continue;
                }

                ParityClusterHost.Next = tls ? new GrainsSetup(cluster.Options(i), certs.Hosts[i], certs.Ca) : GrainsSetup.Plaintext(cluster.Options(i));
                cluster._listeners.Add(ParityClusterHost.Start(0));
                cluster._hosts[i] = ParityClusterHost.Last ?? throw new InvalidOperationException("The host did not start.");
            }

            cluster._grains = tls ? GrainsClient.Create(cluster.Options(null), certs.Client, certs.Ca) : GrainsClient.CreatePlaintext(cluster.Options(null));
            // El listener LSL de un host del proceso no se usa: las llamadas con clave van por el cluster.
            cluster.Link = new ParityClusterLink("127.0.0.1", ((IPEndPoint)cluster._listeners[0].LocalEndpoint).Port) { Grains = cluster._grains };
            return cluster;
        }
        catch
        {
            await cluster.DisposeAsync();
            throw;
        }
    }

    /// <summary>El host de rango 0 de la clave (el dueno), como lo calcula el cliente generado.</summary>
    public int OwnerOf(string contract, long key)
    {
        var topology = new SourceCrafter.LiteSpeedLink.Grains.Cluster.GrainTopology(1, [.. Options(null).Hosts.Select(h => new SourceCrafter.LiteSpeedLink.Grains.Cluster.GrainHostInfo(h.Address, null))]);
        Span<int> ranks = stackalloc int[ParityCerts.HostCount];
        SourceCrafter.LiteSpeedLink.Grains.Cluster.Placement.Replicas(topology, UnitId(contract),
            SourceCrafter.LiteSpeedLink.Grains.Cluster.Placement.Partition<long, LongKey>(key, 1024), ranks);
        return ranks[0];
    }

    public void KillChild()
    {
        _child!.Kill(entireProcessTree: true);
        _child.WaitForExit();
    }

    // El id de unidad del generador: FNV-1a de 31 bits del nombre completo del contrato.
    static int UnitId(string contract)
    {
        uint hash = 2166136261;
        foreach (char ch in contract) hash = unchecked((hash ^ ch) * 16777619);
        return (int)(hash & 0x7FFFFFFF);
    }

    public static int FreePort(string ip)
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
        foreach (ParityClusterHost? host in _hosts) if (host is not null) await host.StopGrainsAsync();
        foreach (TcpListener listener in _listeners) listener.Stop();
        if (_child is { HasExited: false }) KillChild();
        _child?.Dispose();
        ParityClusterHost.Next = null;
        ParityClusterHost.Last = null;
        await ParityStoreSetup.CloseLslAsync();
    }

    /// <summary>Proceso hijo (<c>--parity-lsl-host index store certDir addr0 addr1 addr2</c>): un host colocado que espera a que lo maten.</summary>
    public static async Task RunHostAsync(string[] args)
    {
        int self = int.Parse(args[1]);
        var store = Enum.Parse<ParityStore>(args[2]);
        ParityCerts certs = ParityCerts.Load(args[3]);
        var options = new GrainsOptions { Epoch = 1, Self = self, Hosts = [.. args[4..].Select(a => new GrainsHostEntry { Address = a })] };
        ParityStoreSetup.OpenLsl(store);
        ParityClusterHost.Next = new GrainsSetup(options, certs.Hosts[self], certs.Ca);
        ParityClusterHost.Start(0);
        Console.WriteLine("READY");
        await Task.Delay(Timeout.Infinite);
    }

    readonly struct LongKey : SourceCrafter.LiteSpeedLink.Replication.IKeyCodec<long>
    {
        // Como el codec generado (MemoryPack de un long: 8 bytes little-endian).
        public static void Write(System.Buffers.IBufferWriter<byte> writer, long key)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(writer.GetSpan(8), key);
            writer.Advance(8);
        }

        public static long Read(ref ReadOnlySpan<byte> source)
        {
            long key = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(source);
            source = source[8..];
            return key;
        }
    }
}

/// <summary>
/// Orleans con las mismas condiciones: N silos en el proceso (clustering de desarrollo, el primero es el primario), cliente externo con
/// todos los gateways, TLS 1.2 mutuo opcional (el mismo certificado que LSL en B; una hoja por silo y la de cliente en D/E, validadas por
/// cadena hasta la CA), y el almacen del escenario con el serializador binario de Orleans. Con <c>lastInChild</c>, el ultimo silo corre en
/// un proceso hijo (failover).
/// </summary>
public sealed class OrleansParityCluster : IAsyncDisposable
{
    readonly List<IHost> _silos = [];
    Process? _child;
    IHost? _clientHost;

    public IClusterClient Client { get; private set; } = null!;

    /// <summary>Puerto de silo del proceso hijo (las activaciones que mueren con el).</summary>
    public int ChildSiloPort { get; private set; }

    public static async Task<OrleansParityCluster> StartAsync(int silos, bool tls, ParityStore store, bool tuned = false, bool lastInChild = false, string? certDir = null)
    {
        if (store is ParityStore.Postgres) await ParityStoreSetup.EnsureOrleansSchemaAsync();
        var cluster = new OrleansParityCluster();
        try
        {
            int[] siloPorts = [.. Enumerable.Range(0, silos).Select(_ => OrleansSilos.FreePort())];
            int[] gatewayPorts = [.. Enumerable.Range(0, silos).Select(_ => OrleansSilos.FreePort())];
            ParityCerts certs = ParityCerts.Shared;
            for (int i = 0; i < silos; i++)
            {
                int? primary = i == 0 ? null : siloPorts[0];
                if (lastInChild && i == silos - 1)
                {
                    (cluster._child, _) = await ChildProcess.StartAsync(
                        $"--parity-silo {siloPorts[i]} {gatewayPorts[i]} {siloPorts[0]} {i} {store} {(tuned ? "tuned" : "default")} {certDir}");
                    cluster.ChildSiloPort = siloPorts[i];
                    continue;
                }

                cluster._silos.Add(await StartSiloAsync(siloPorts[i], gatewayPorts[i], primary, tls ? SiloTls(certs, silos, i) : null, store, tuned));
            }

            var client = Host.CreateApplicationBuilder();
            client.Logging.ClearProviders();
            client.UseOrleansClient(c =>
            {
                c.UseLocalhostClustering(gatewayPorts);
                if (tls) c.UseTls(silos == 1 ? certs.Single : certs.Client, o => Configure(o, Trust(certs, silos)));
            });
            cluster._clientHost = client.Build();
            await cluster._clientHost.StartAsync();
            cluster.Client = cluster._clientHost.Services.GetRequiredService<IClusterClient>();

            var management = cluster.Client.GetGrain<IManagementGrain>(0);
            for (long deadline = Environment.TickCount64 + 60_000; (await management.GetHosts(onlyActive: true)).Count < silos; await Task.Delay(50))
            {
                if (Environment.TickCount64 > deadline) throw new TimeoutException("Not every silo joined the cluster.");
            }

            return cluster;
        }
        catch
        {
            await cluster.DisposeAsync();
            throw;
        }
    }

    // Un silo: el certificado compartido (B) o el suyo (D/E). Validacion: fijado (B, como el modo mutuo por defecto de LSL) o cadena.
    static (X509Certificate2 Certificate, Func<X509Certificate2, bool> Trust) SiloTls(ParityCerts certs, int silos, int index)
        => (silos == 1 ? certs.Single : certs.Hosts[index], Trust(certs, silos));

    static Func<X509Certificate2, bool> Trust(ParityCerts certs, int silos)
    {
        if (silos != 1) return certs.Chains;
        byte[] pin = certs.Single.GetCertHash(HashAlgorithmName.SHA256);
        return remote => remote.GetCertHash(HashAlgorithmName.SHA256).AsSpan().SequenceEqual(pin);
    }

    static void Configure(TlsOptions o, Func<X509Certificate2, bool> trust)
    {
        o.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;   // la de LSL sobre TCP (TlsPolicy.DefaultProtocols: 1.3 entre estas maquinas)
        o.RemoteCertificateMode = RemoteCertificateMode.RequireCertificate;
        o.ClientCertificateMode = RemoteCertificateMode.RequireCertificate;
        o.CheckCertificateRevocation = false;
        o.RemoteCertificateValidation = (certificate, _, _) => trust(certificate);
    }

    public static async Task<IHost> StartSiloAsync(int siloPort, int gatewayPort, int? primarySiloPort, (X509Certificate2 Certificate, Func<X509Certificate2, bool> Trust)? tls,
        ParityStore store, bool tuned)
    {
        var silo = Host.CreateApplicationBuilder();
        silo.Logging.ClearProviders();
        silo.UseOrleans(s =>
        {
            s.UseLocalhostClustering(siloPort, gatewayPort, primarySiloPort is int primary ? new IPEndPoint(IPAddress.Loopback, primary) : null);
            if (tls is { } t) s.UseTls(t.Certificate, o => Configure(o, t.Trust));
            switch (store)
            {
                case ParityStore.Redis:
                    s.AddRedisGrainStorage(ParityStores.Redis, b => b.Configure<Serializer>((o, serializer) =>
                    {
                        o.ConfigurationOptions = StackExchange.Redis.ConfigurationOptions.Parse(ParityStoreSetup.Redis);
                        o.GrainStorageSerializer = new OrleansGrainStorageSerializer(serializer);
                    }));
                    break;
                case ParityStore.Postgres:
                    s.AddAdoNetGrainStorage(ParityStores.Postgres, b => b.Configure<Serializer>((o, serializer) =>
                    {
                        o.Invariant = "Npgsql";
                        o.ConnectionString = ParityStoreSetup.Postgres;
                        o.GrainStorageSerializer = new OrleansGrainStorageSerializer(serializer);
                    }));
                    break;
            }

            if (tuned) s.Configure<ClusterMembershipOptions>(OrleansSilos.Tune);
        });
        IHost host = silo.Build();
        await host.StartAsync();
        return host;
    }

    public void KillChild()
    {
        _child!.Kill(entireProcessTree: true);
        _child.WaitForExit();
    }

    public async ValueTask DisposeAsync()
    {
        if (_clientHost is not null)
        {
            await _clientHost.StopAsync();
            _clientHost.Dispose();
        }

        if (_child is { HasExited: false }) KillChild();
        _child?.Dispose();
        for (int i = _silos.Count - 1; i >= 0; i--)
        {
            await _silos[i].StopAsync();
            _silos[i].Dispose();
        }
    }

    /// <summary>Proceso hijo (<c>--parity-silo siloPort gatewayPort primarySiloPort index store default|tuned certDir</c>), siempre con TLS mutuo.</summary>
    public static async Task RunSiloAsync(string[] args)
    {
        ParityCerts certs = ParityCerts.Load(args[7]);
        int index = int.Parse(args[4]);
        using IHost silo = await StartSiloAsync(int.Parse(args[1]), int.Parse(args[2]), int.Parse(args[3]), (certs.Hosts[index], certs.Chains),
            Enum.Parse<ParityStore>(args[5]), tuned: args[6] == "tuned");
        Console.WriteLine("READY");
        await Task.Delay(Timeout.Infinite);
    }
}

/// <summary>Procesos hijos del failover: el mismo ejecutable con otro modo; listo cuando escribe <c>READY</c>.</summary>
public static class ChildProcess
{
    public static async Task<(Process Child, string Ready)> StartAsync(string arguments)
    {
        Process child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, arguments) { RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false })!;
        try
        {
            while (true)
            {
                string? line = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
                if (line is null) throw new InvalidOperationException($"Child '{arguments}' exited before it was ready.");
                if (line.StartsWith("READY", StringComparison.Ordinal)) return (child, line);
            }
        }
        catch
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            child.Dispose();
            throw;
        }
    }
}
