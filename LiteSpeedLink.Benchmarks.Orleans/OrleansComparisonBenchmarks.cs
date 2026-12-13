using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.LiteSpeedLink;
using System.Net;
using System.Net.Sockets;

namespace LiteSpeedLink.Benchmarks.Orleans;

/// <summary>
/// LiteSpeedLink frente a Microsoft Orleans, cada uno como lo usaria una aplicacion: contrato tipado, codigo generado, un proceso con
/// servidor y cliente sobre TCP loopback (127.0.0.1), sin TLS ni logging, cliente reutilizado y ya calentado.
/// <list type="bullet">
/// <item><c>*_Unary</c>: (1, 2) -> 3.</item>
/// <item><c>*_Stream</c>: el servidor emite 0..999 como <see cref="IAsyncEnumerable{T}"/> y el cliente los cuenta.</item>
/// <item><c>*_Unary_x100</c>: 100 llamadas unarias concurrentes. Orleans las reparte entre 100 grains (claves 0..99): un grain atiende
/// una llamada a la vez, asi que mandarlas todas a uno las pondria en fila; LiteSpeedLink las atiende en paralelo en un solo host.</item>
/// <item><c>Lsl_Unary_x100_PerRead</c>/<c>_Inline</c>: lo mismo con <c>[ServiceClient(Continuations)]</c> PerRead e Inline.</item>
/// </list>
/// Orleans: un silo con clustering de localhost y un cliente externo (<c>UseOrleansClient</c>) que entra por el gateway, el camino de red.
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkDotNet.Configs.BenchmarkLogicalGroupRule.ByCategory)]
public class OrleansComparisonBenchmarks
{
    internal const int Items = 1000, Concurrent = 100;

    private TcpListener _lslHost = null!;
    private LslBenchRemote _lslClient = null!;
    private LslBenchRemote.BenchClient _lsl = null!;
    private LslBenchRemotePerRead _lslPerReadClient = null!;
    private LslBenchRemotePerRead.BenchClient _lslPerRead = null!;
    private LslBenchRemoteInline _lslInlineClient = null!;
    private LslBenchRemoteInline.BenchClient _lslInline = null!;
    private IHost _silo = null!, _orleansClientHost = null!;
    private IBenchGrain _grain = null!;
    private IBenchGrain[] _grains = null!;

    // Cada fila monta solo lo suyo: con MemoryRandomization, BenchmarkDotNet repite GlobalSetup/GlobalCleanup en cada iteracion, y un unico
    // montaje arrancaba un silo de Orleans junto a cada iteracion de LSL (compitiendo por los cores y el pool: Async 447-493 us frente a 273).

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

    [GlobalSetup(Targets = [nameof(Lsl_Unary), nameof(Lsl_Stream), nameof(Lsl_Unary_x100), nameof(Lsl_Unary_x100_PerRead), nameof(Lsl_Unary_x100_Inline),
        nameof(Lsl_UnaryAsync), nameof(Lsl_UnaryAsync_x100)])]
    public async Task SetupLsl()
    {
        _lslHost = LslBenchHost.Start(0);
        int lslPort = ((IPEndPoint)_lslHost.LocalEndpoint).Port;
        _lslClient = new LslBenchRemote("127.0.0.1", lslPort);
        _lsl = _lslClient.Bench;
        _lslPerReadClient = new LslBenchRemotePerRead("127.0.0.1", lslPort);
        _lslPerRead = _lslPerReadClient.Bench;
        _lslInlineClient = new LslBenchRemoteInline("127.0.0.1", lslPort);
        _lslInline = _lslInlineClient.Bench;

        // Calienta y valida antes de medir: una cifra de algo incorrecto no significa nada.
        await Lsl_Unary();
        await Lsl_Stream();
        await Lsl_Unary_x100();
        await Lsl_Unary_x100_PerRead();
        await Lsl_Unary_x100_Inline().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);   // fuera del lector de la conexion Inline
        await Lsl_UnaryAsync();
        await Lsl_UnaryAsync_x100();
    }

    [GlobalSetup(Targets = [nameof(Orleans_Unary), nameof(Orleans_Stream), nameof(Orleans_Unary_x100)])]
    public async Task SetupOrleans()
    {
        int siloPort = FreePort(), gatewayPort = FreePort();

        var silo = Host.CreateApplicationBuilder();
        silo.Logging.ClearProviders();
        silo.UseOrleans(s => s.UseLocalhostClustering(siloPort, gatewayPort));
        _silo = silo.Build();
        await _silo.StartAsync();

        var client = Host.CreateApplicationBuilder();
        client.Logging.ClearProviders();
        client.UseOrleansClient(c => c.UseLocalhostClustering(gatewayPort));
        _orleansClientHost = client.Build();
        await _orleansClientHost.StartAsync();

        var cluster = _orleansClientHost.Services.GetRequiredService<IClusterClient>();
        _grain = cluster.GetGrain<IBenchGrain>(0);
        _grains = [.. Enumerable.Range(0, Concurrent).Select(k => cluster.GetGrain<IBenchGrain>(k))];

        // Calienta (y activa los 100 grains) y valida antes de medir.
        await Orleans_Unary();
        await Orleans_Stream();
        await Orleans_Unary_x100();
    }

    [GlobalCleanup(Targets = [nameof(Lsl_Unary), nameof(Lsl_Stream), nameof(Lsl_Unary_x100), nameof(Lsl_Unary_x100_PerRead), nameof(Lsl_Unary_x100_Inline),
        nameof(Lsl_UnaryAsync), nameof(Lsl_UnaryAsync_x100)])]
    public async Task CleanupLsl()
    {
        await _lslClient.DisposeAsync();
        await _lslPerReadClient.DisposeAsync();
        await _lslInlineClient.DisposeAsync();
        _lslHost.Stop();
    }

    [GlobalCleanup(Targets = [nameof(Orleans_Unary), nameof(Orleans_Stream), nameof(Orleans_Unary_x100)])]
    public async Task CleanupOrleans()
    {
        await _orleansClientHost.StopAsync();
        await _silo.StopAsync();
        _orleansClientHost.Dispose();
        _silo.Dispose();
    }

    [Benchmark(Baseline = true), BenchmarkCategory("Unary")]
    public async Task<int> Lsl_Unary() => Sum(await _lsl.AddAsync(1, 2));

    [Benchmark, BenchmarkCategory("Unary")]
    public async Task<int> Orleans_Unary() => Sum(await _grain.Add(1, 2));

    [Benchmark(Baseline = true), BenchmarkCategory("Stream")]
    public async Task<int> Lsl_Stream()
    {
        int n = 0;
        await foreach (var i in _lsl.Range(Items)) if (i == n) n++;
        return Count(n);
    }

    [Benchmark, BenchmarkCategory("Stream")]
    public async Task<int> Orleans_Stream()
    {
        int n = 0;
        await foreach (var i in _grain.Range(Items)) if (i == n) n++;
        return Count(n);
    }

    [Benchmark(Baseline = true), BenchmarkCategory("Unary_x100")]
    public async Task<int> Lsl_Unary_x100()
    {
        var calls = new Task<int>[Concurrent];
        for (int i = 0; i < calls.Length; i++) calls[i] = _lsl.AddAsync(i, 1).AsTask();
        return All(await Task.WhenAll(calls));
    }

    [Benchmark, BenchmarkCategory("Unary_x100")]
    public async Task<int> Lsl_Unary_x100_PerRead()
    {
        var calls = new Task<int>[Concurrent];
        for (int i = 0; i < calls.Length; i++) calls[i] = _lslPerRead.AddAsync(i, 1).AsTask();
        return All(await Task.WhenAll(calls));
    }

    [Benchmark, BenchmarkCategory("Unary_x100")]
    public async Task<int> Lsl_Unary_x100_Inline()
    {
        var calls = new Task<int>[Concurrent];
        for (int i = 0; i < calls.Length; i++) calls[i] = _lslInline.AddAsync(i, 1).AsTask();
        return All(await Task.WhenAll(calls));
    }

    /// <summary>Handler que termina asincrono (como uno con BD/HTTP): su respuesta sale fuera del bucle de lectura del host.</summary>
    [Benchmark, BenchmarkCategory("UnaryAsync")]
    public async Task<int> Lsl_UnaryAsync() => Sum(await _lsl.AddLaterAsync(1, 2));

    [Benchmark, BenchmarkCategory("UnaryAsync_x100")]
    public async Task<int> Lsl_UnaryAsync_x100()
    {
        var calls = new Task<int>[Concurrent];
        for (int i = 0; i < calls.Length; i++) calls[i] = _lsl.AddLaterAsync(i, 1).AsTask();
        return All(await Task.WhenAll(calls));
    }

    [Benchmark, BenchmarkCategory("Unary_x100")]
    public async Task<int> Orleans_Unary_x100()
    {
        var calls = new Task<int>[Concurrent];
        for (int i = 0; i < calls.Length; i++) calls[i] = _grains[i].Add(i, 1).AsTask();
        return All(await Task.WhenAll(calls));
    }

    private static int Sum(int sum) => sum == 3 ? sum : throw new InvalidOperationException($"Add(1, 2) returned {sum}");

    private static int Count(int n) => n == Items ? n : throw new InvalidOperationException($"Stream delivered {n} of {Items} items in order");

    private static int All(int[] sums)
    {
        for (int i = 0; i < sums.Length; i++)
            if (sums[i] != i + 1) throw new InvalidOperationException($"Add({i}, 1) returned {sums[i]}");

        return sums.Length;
    }

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}

// ---------- LiteSpeedLink: contrato, handler, host y cliente generados ----------

public interface IBench : IServiceUnit
{
    int Add(int a, int b);
    ValueTask<int> AddLater(int a, int b);
    IAsyncEnumerable<int> Range(int count);
}

public sealed class BenchHandler : IBench
{
    public int Add(int a, int b) => a + b;

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> AddLater(int a, int b)
    {
        await Task.Yield();
        return a + b;
    }

    public async IAsyncEnumerable<int> Range(int count)
    {
        for (int i = 0; i < count; i++) yield return i;
        await Task.CompletedTask;
    }
}

[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true)]   // loopback del banco
[ServiceProvider]
[Scoped<IBench, BenchHandler>]
public partial class LslBenchHost;

// Async explicito: con PerRead por defecto, esta fila sigue midiendo la reanudacion de un work item por respuesta (la de Orleans).
[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None, Continuations = ClientContinuations.Async)]
[ServiceUnit<IBench>]
[ServiceProvider]
public sealed partial class LslBenchRemote;

/// <summary>C2: mismos contrato y host; reanudacion por lectura (por defecto) y en el lector, fijadas en compilacion.</summary>
[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None, Continuations = ClientContinuations.PerRead)]
[ServiceUnit<IBench>]
[ServiceProvider]
public sealed partial class LslBenchRemotePerRead;

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None, Continuations = ClientContinuations.Inline)]
[ServiceUnit<IBench>]
[ServiceProvider]
public sealed partial class LslBenchRemoteInline;

// ---------- Orleans: interfaz y grain ----------

public interface IBenchGrain : IGrainWithIntegerKey
{
    ValueTask<int> Add(int a, int b);
    IAsyncEnumerable<int> Range(int count);
}

public sealed class BenchGrain : Grain, IBenchGrain
{
    public ValueTask<int> Add(int a, int b) => new(a + b);

    public async IAsyncEnumerable<int> Range(int count)
    {
        for (int i = 0; i < count; i++) yield return i;
        await Task.CompletedTask;
    }
}
