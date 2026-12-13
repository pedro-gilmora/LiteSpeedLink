using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;

using PartialProbe;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.LiteSpeedLink;

namespace LiteSpeedLink.Partials.Tests.RealLoader;

/// <summary>
/// Cargador real: este proyecto cablea como analizadores el generador de DI, los dos de LSL y solo el parcial TestA, y los
/// pares host/cliente de abajo se generan en su compilacion. Que los contadores se muevan prueba que Roslyn cargo TestA
/// (<c>LslPartialLoadTrigger</c>) y que el registro lo descubrio; las llamadas van de extremo a extremo.
/// </summary>
[Collection(nameof(RealLoaderCollection))]
public class EndToEndTest
{
    public EndToEndTest() => Counters.Reset();

    [LiteSpeedLink.Tests.WindowsFact]
    [SupportedOSPlatform("windows")]
    public void MemoryHost_BeforeCallRuns_AndSyncPathTurnedAsync()
    {
        var name = $"Partials-{Guid.CreateVersion7()}";
        using var host = MemoryOpsHost.Start(name);
        var client = new MemoryLink(name).MemoryOps;

        for (var i = 0; i < 3; i++)
            Assert.Equal(5 + i, client.Add(2 + i, 3));

        Assert.Equal(3, Counters.Count("Add"));

        // MarkAwait: el handler, sincrono en LSL, ahora devuelve ValueTask.
        var handler = typeof(MemoryOpsHost).GetMethods(BindingFlags.NonPublic | BindingFlags.Instance).Single(m => m.Name.StartsWith("__Add_", StringComparison.Ordinal));
        Assert.Equal(typeof(ValueTask<ResponseStatus>), handler.ReturnType);
    }

    [Fact]
    public async Task TcpHost_WithMiddlewareAndRetry()
    {
        TcpOps.FlakyCalls = 0;
        var host = TcpOpsHost.Start(0);

        try
        {
            var client = new TcpLink("127.0.0.1", ((IPEndPoint)host.LocalEndpoint).Port).TcpOps;

            Assert.Equal(42, await client.FlakyAsync(21));
            Assert.Equal(2, TcpOps.FlakyCalls);
            Assert.True(Counters.Count("Log") > 0);
            // El before-call queda fuera del bucle de reintento: una vez por peticion.
            Assert.Equal(1, Counters.Count("Flaky"));
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public async Task Stream_ScopeDisposedAfterLastItem()
    {
        var host = TcpOpsHost.Start(0);

        try
        {
            var client = new TcpLink("127.0.0.1", ((IPEndPoint)host.LocalEndpoint).Port).TcpOps;
            List<bool> seen = [];

            // Cada elemento es Counters.ScopeOpen leido por la implementacion mientras el host enumera.
            await foreach (var open in client.Live(3, CancellationToken.None))
                seen.Add(open);

            Assert.Equal([true, true, true], seen);
            Assert.Equal(1, Counters.Count("Live"));
            // El cliente puede ver el fin antes de que el handler del host salga del using.
            Assert.True(SpinWait.SpinUntil(() => !Counters.ScopeOpen, TimeSpan.FromSeconds(5)));
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public async Task Client_RouteUsed()
    {
        var host = TcpOpsHost.Start(0);

        try
        {
            var client = new TcpLink("127.0.0.1", ((IPEndPoint)host.LocalEndpoint).Port).TcpOps;

            Assert.Equal(1, client.Echo(1));
            Assert.Equal(1, Counters.Count("Route"));

            Assert.Equal(2, await client.EchoAsync(2));
            Assert.Equal(2, Counters.Count("Route"));
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public async Task Lifecycle_StartersBeforeListening_StoppersAroundTheContainerRelease()
    {
        Lifecycle.Clear();
        var host = LifecycleOpsHost.Start(0);
        Assert.Equal("start", string.Join(",", Lifecycle.Steps));

        // Crea el singleton liberable del contenedor.
        Assert.Equal(1, await new LifecycleLink("127.0.0.1", ((IPEndPoint)host.LocalEndpoint).Port).LifecycleOps.PingAsync());

        host.Stop();

        Assert.True(SpinWait.SpinUntil(() => Lifecycle.Steps.Length == 4, TimeSpan.FromSeconds(5)), string.Join(",", Lifecycle.Steps));
        Assert.Equal("start,before,disposed,after", string.Join(",", Lifecycle.Steps));
    }

    [Fact]
    public void Lifecycle_FailedStartRunsEveryStopperInReverse()
    {
        using var taken = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        taken.ExclusiveAddressUse = true;
        taken.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
        taken.Listen();
        Lifecycle.Clear();

        Assert.ThrowsAny<System.Net.Sockets.SocketException>(() => LifecycleOpsHost.Start(((IPEndPoint)taken.LocalEndPoint!).Port));
        Assert.Equal("start,after,before", string.Join(",", Lifecycle.Steps));
    }
}

[CollectionDefinition(nameof(RealLoaderCollection), DisableParallelization = true)]
public sealed class RealLoaderCollection;

public interface IMemoryOps : IServiceUnit
{
    [MarkA, MarkAwait] int Add(int a, int b);
}

public sealed class MemoryOps : IMemoryOps
{
    public int Add(int a, int b) => a + b;
}

[ServiceHost, ServiceProvider, Scoped<IMemoryOps, MemoryOps>]
public partial class MemoryOpsHost;

[ServiceClient, ServiceUnit<IMemoryOps>, ServiceProvider]
public sealed partial class MemoryLink;

public sealed class Log : IMiddleware, IAsyncMiddleware
{
    public TRes Invoke<TState, TRes>(TState state, Func<TState, TRes> next)
    {
        Counters.Hit("Log");
        return next(state);
    }

    public ValueTask<TRes> InvokeAsync<TState, TRes>(TState state, Func<TState, CancellationToken, ValueTask<TRes>> next, CancellationToken token)
    {
        Counters.Hit("Log");
        return next(state, token);
    }
}

public interface ITcpOps : IServiceUnit
{
    [MarkA, ServerMiddleware<Log>, ServerRetry(2)] int Flaky(int n);

    [MarkA] IAsyncEnumerable<bool> Live(int count, CancellationToken token);

    [MarkA] int Echo(int n);
}

public sealed class TcpOps : ITcpOps
{
    internal static int FlakyCalls;

    public int Flaky(int n) => Interlocked.Increment(ref FlakyCalls) == 1 ? throw new TimeoutException() : n * 2;

    public async IAsyncEnumerable<bool> Live(int count, [EnumeratorCancellation] CancellationToken token)
    {
        for (var i = 0; i < count; i++)
        {
            await Task.Yield();
            yield return Counters.ScopeOpen;
        }
    }

    public int Echo(int n) => n;
}

[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true), ServiceProvider, Singleton<Log>, Scoped<ITcpOps, TcpOps>]
public partial class TcpOpsHost;

[ServiceClient(ServiceConnectionType.Tcp), ServiceUnit<ITcpOps>, ServiceProvider]
public sealed partial class TcpLink;

public interface ILifecycleOps : IServiceUnit
{
    int Ping();
}

public sealed class LifecycleOps(LifecycleResource resource) : ILifecycleOps
{
    public int Ping() => resource is null ? 0 : 1;
}

[MarkLifecycle, ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true), ServiceProvider, Singleton<LifecycleResource>, Scoped<ILifecycleOps, LifecycleOps>]
public partial class LifecycleOpsHost;

[ServiceClient(ServiceConnectionType.Tcp), ServiceUnit<ILifecycleOps>, ServiceProvider]
public sealed partial class LifecycleLink;
