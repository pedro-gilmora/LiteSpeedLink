using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.DependencyInjection.Constants;
using SourceCrafter.LiteSpeedLink;

namespace LiteSpeedLink.Partials.Tests.RealLoader;

/// <summary>
/// <c>[Hosted&lt;T&gt;(Lifetime.Scoped)]</c> servido por <c>ServeAsync</c>, la entrada que usa Kestrel (<c>UseLiteSpeedLink</c>): cada peticion
/// recibe su propia instancia del servicio de la app y esta se libera al acabar la peticion, con la conexion aun abierta. Un socket de
/// loopback hace de Kestrel; este proyecto compila el host generado de verdad.
/// </summary>
[Collection(nameof(RealLoaderCollection))]
public class HostedScopeTest
{
    [Fact]
    public async Task ScopedHostServiceIsDisposedAfterEachRequest()
    {
        await using var app = new ServiceCollection().AddScoped<RequestDb>().BuildServiceProvider();
        IHostedLiteSpeedLink host = new HostedScopeHost { HostServices = app };

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serving = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(stop.Token);
            var stream = socket.GetStream();
            await host.ServeAsync(System.IO.Pipelines.PipeReader.Create(stream), System.IO.Pipelines.PipeWriter.Create(stream), stop.Token);
        });

        await using var link = new HostedScopeLink("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        var (created, disposed) = (RequestDb.Created, RequestDb.Disposed);

        int first = await link.HostedScopeOps.DbIdAsync(), second = await link.HostedScopeOps.DbIdAsync();

        Assert.NotEqual(first, second);
        Assert.Equal(created + 2, RequestDb.Created);
        // Liberados con la conexion aun abierta: por peticion, no al cerrar.
        Assert.True(SpinWait.SpinUntil(() => RequestDb.Disposed == disposed + 2, TimeSpan.FromSeconds(5)),
            $"{RequestDb.Disposed - disposed} of 2 RequestDb disposed");

        stop.Cancel();
        await serving.ContinueWith(static _ => { }, TaskScheduler.Default);
    }
}

public interface IHostedScopeOps : IServiceUnit
{
    int DbId();
}

public sealed class HostedScopeOps(RequestDb db) : IHostedScopeOps
{
    public int DbId() => db.Id;
}

/// <summary>Como un DbContext: scoped en la app, una instancia por peticion LiteSpeedLink.</summary>
public sealed class RequestDb : IAsyncDisposable
{
    public static int Created, Disposed;

    public int Id { get; } = Interlocked.Increment(ref Created);

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref Disposed);
        return default;
    }
}

[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true), ServiceProvider]
[Hosted<RequestDb>(Lifetime.Scoped), Scoped<IHostedScopeOps, HostedScopeOps>]
public partial class HostedScopeHost;

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<IHostedScopeOps>, ServiceProvider]
public sealed partial class HostedScopeLink;
