using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

using Microsoft.Extensions.Hosting;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.LiteSpeedLink;

namespace LiteSpeedLink.Grains.Tests;

/// <summary>
/// Cargador real: este proyecto cablea como analizadores el generador de DI, los dos de LSL y el parcial de grains, y el par
/// host/cliente de abajo se genera en su compilacion. Las llamadas van de extremo a extremo sobre TCP.
/// </summary>
[Collection(nameof(GrainsEndToEndCollection))]
public sealed class EndToEndTest
{
    public EndToEndTest() => Counter.Reset();

    static async Task Run(Func<CounterLink, Task> body)
    {
        var host = CounterHost.Start(0);

        try
        {
            var link = new CounterLink("127.0.0.1", ((IPEndPoint)host.LocalEndpoint).Port);
            // Calentamiento: la conexion se abre fuera de las medidas de tiempo.
            await link.Counter.GetAsync(-1);
            await body(link);
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public Task StatePersistsPerKey() => Run(async link =>
    {
        await link.Counter.AddAsync(1, 2);
        await link.Counter.AddAsync(1, 3);

        Assert.Equal(5, link.Counter.Get(1));
        Assert.Equal(0, link.Counter.Get(2));
    });

    [Fact]
    public Task CallsOnOneKeyNeverOverlap() => Run(async link =>
    {
        var calls = Enumerable.Range(0, 100)
            .Select(i => i % 2 == 0 ? link.Counter.AddAsync(7, 1).AsTask() : (Task)link.Counter.GetAsync(7).AsTask())
            .ToArray();

        await Task.WhenAll(calls);

        Assert.Equal(1, Counter.MaxOverlap);
        Assert.Equal(50, await link.Counter.GetAsync(7));
    });

    [Fact]
    public Task DifferentKeysRunInParallel() => Run(async link =>
    {
        var watch = Stopwatch.StartNew();

        await Task.WhenAll(link.Counter.SlowAsync(1, 300).AsTask(), link.Counter.SlowAsync(2, 300).AsTask());

        Assert.True(watch.ElapsedMilliseconds < 550, $"{watch.ElapsedMilliseconds} ms");
    });

    [Fact]
    public Task InterleavedOperationRunsDuringATurn() => Run(async link =>
    {
        var slow = link.Counter.SlowAsync(3, 500).AsTask();
        Assert.True(SpinWait.SpinUntil(() => Counter.Inside(3), TimeSpan.FromSeconds(5)));

        var watch = Stopwatch.StartNew();
        Assert.Equal(0, await link.Counter.PeekAsync(3));
        var peek = watch.ElapsedMilliseconds;

        Assert.False(slow.IsCompleted);
        Assert.True(peek < 250, $"{peek} ms");
        await slow;
    });

    [Fact]
    public Task AThrowingCallDoesNotBlockTheKey() => Run(async link =>
    {
        await Assert.ThrowsAnyAsync<Exception>(() => link.Counter.FailAsync(4).AsTask());

        var watch = Stopwatch.StartNew();
        await link.Counter.AddAsync(4, 1);
        Assert.Equal(1, await link.Counter.GetAsync(4));

        Assert.True(watch.ElapsedMilliseconds < 1000, $"{watch.ElapsedMilliseconds} ms");
    });

    [Fact]
    public Task StringKeysAreIndependent() => Run(async link =>
    {
        await link.Named.SetAsync("a", 1);
        await link.Named.SetAsync("b", 2);

        Assert.Equal(1, await link.Named.ReadAsync("a"));
        Assert.Equal(2, await link.Named.ReadAsync("b"));
    });

    [Fact]
    public Task StreamHoldsTheTurn() => Run(async link =>
    {
        Task? add = null;
        List<int> items = [];

        // La pausa entre elementos la hace el grain: el host sigue dentro del turno mientras enumera.
        await foreach (var item in link.Counter.Ticks(5, 3, CancellationToken.None))
        {
            items.Add(item);

            if (add is null)
                add = link.Counter.AddAsync(5, 1).AsTask();
            else if (item < 2)
                // El ultimo elemento sale con el cuerpo ya terminado: el Add puede completarse antes de comprobarlo.
                Assert.False(add.IsCompleted, $"Add completed during item {item}");
        }

        Assert.Equal([0, 1, 2], items);
        await add!.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await link.Counter.GetAsync(5));
        Assert.Equal(1, Counter.MaxOverlap);
    });

    [Fact]
    public async Task StoppingTheHostDisposesGrains()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddLiteSpeedLink(new CounterHost.Endpoint { Port = port });
        var app = builder.Build();
        await app.StartAsync();

        var link = new CounterLink("127.0.0.1", port);

        for (var key = 10; key < 13; key++)
            await link.Counter.AddAsync(key, 1);

        Assert.Equal(3, Counter.Created);

        await app.StopAsync();
        app.Dispose();

        Assert.Equal(3, Counter.Disposed);
    }

    [Fact]
    public async Task StoppingTheHostWaitsForRunningCalls()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddLiteSpeedLink(new CounterHost.Endpoint { Port = port });
        var app = builder.Build();
        await app.StartAsync();

        var link = new CounterLink("127.0.0.1", port);
        var slow = link.Counter.SlowAsync(20, 800).AsTask();
        Assert.True(SpinWait.SpinUntil(() => Counter.Inside(20), TimeSpan.FromSeconds(5)));

        // StopAsync es el apagado ordenado: al volver, la llamada en curso termino y la instancia se libero, antes de que la app libere sus
        // servicios (un grain puede estar usando uno de ellos).
        await app.StopAsync();
        Assert.Equal(new[] { "slow-end:20", "dispose" }, Counter.Events.ToArray());
        app.Dispose();

        // La llamada en curso puede fallar en el cliente al cerrarse la conexion; aqui solo importa el orden en el host.
        await Task.WhenAny(slow, Task.Delay(2000));
        _ = slow.Exception;
    }
}

[CollectionDefinition(nameof(GrainsEndToEndCollection), DisableParallelization = true)]
public sealed class GrainsEndToEndCollection;

public interface ICounter : IServiceUnit
{
    ValueTask Add([GrainKey] long id, int n);

    int Get([GrainKey] long id);

    [Interleave] int Peek([GrainKey] long id);

    ValueTask Slow([GrainKey] long id, int ms);

    ValueTask Fail([GrainKey] long id);

    IAsyncEnumerable<int> Ticks([GrainKey] long id, int count, CancellationToken token);
}

[Grain]
public sealed class Counter : ICounter, IDisposable
{
    // Registro estatico: instancias creadas/liberadas, maximo solapamiento visto y claves con un cuerpo en curso.
    internal static int Created, Disposed, MaxOverlap;
    internal static readonly System.Collections.Concurrent.ConcurrentQueue<string> Events = new();
    static readonly System.Collections.Concurrent.ConcurrentDictionary<long, int> inside = new();

    int total, running;

    public Counter() => Interlocked.Increment(ref Created);

    internal static void Reset()
    {
        Created = Disposed = MaxOverlap = 0;
        Events.Clear();
        inside.Clear();
    }

    internal static bool Inside(long id) => inside.TryGetValue(id, out var n) && n > 0;

    Body Enter(long id)
    {
        var now = Interlocked.Increment(ref running);
        inside.AddOrUpdate(id, 1, static (_, n) => n + 1);

        for (int max; now > (max = Volatile.Read(ref MaxOverlap)) && Interlocked.CompareExchange(ref MaxOverlap, now, max) != max;) ;

        return new(this, id);
    }

    readonly struct Body(Counter counter, long id) : IDisposable
    {
        public void Dispose()
        {
            inside.AddOrUpdate(id, 0, static (_, n) => n - 1);
            Interlocked.Decrement(ref counter.running);
        }
    }

    public async ValueTask Add(long id, int n)
    {
        using var _ = Enter(id);
        var seen = total;
        await Task.Delay(1);
        total = seen + n;
    }

    public int Get(long id)
    {
        using var _ = Enter(id);
        Thread.SpinWait(10_000);
        return total;
    }

    public int Peek(long id) => total;

    public async ValueTask Slow(long id, int ms)
    {
        using var _ = Enter(id);
        await Task.Delay(ms);
        Events.Enqueue("slow-end:" + id);
    }

    public ValueTask Fail(long id)
    {
        using var _ = Enter(id);
        throw new InvalidOperationException("Fail");
    }

    public async IAsyncEnumerable<int> Ticks(long id, int count, [EnumeratorCancellation] CancellationToken token)
    {
        using var _ = Enter(id);

        for (var i = 0; i < count; i++)
        {
            if (i > 0) await Task.Delay(200, token);
            yield return i;
        }
    }

    public void Dispose()
    {
        Events.Enqueue("dispose");
        Interlocked.Increment(ref Disposed);
    }
}

public interface INamed : IServiceUnit
{
    ValueTask Set([GrainKey] string name, int v);

    int Read([GrainKey] string name);
}

[Grain]
public sealed class Named : INamed
{
    int value;

    public ValueTask Set(string name, int v)
    {
        value = v;
        return default;
    }

    public int Read(string name) => value;
}

[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true), ServiceProvider(exportTransients: true), Transient<ICounter, Counter>, Transient<INamed, Named>]
public partial class CounterHost;

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<ICounter>, ServiceUnit<INamed>, ServiceProvider]
public sealed partial class CounterLink;
