using System.Net;
using System.Net.Quic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using FluentAssertions;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Client;

namespace LiteSpeedLink.Tests;

/// <summary>La conexion del cliente la libera el Dispose/DisposeAsync que emite el generador de DI.</summary>
public class ClientDisposalTest
{
    const string Source = """
        using SourceCrafter.DependencyInjection.Attributes;
        using SourceCrafter.LiteSpeedLink;

        namespace Probe;

        public interface IContract : IServiceUnit
        {
            int Echo(int value);
        }

        [ServiceClient(ServiceConnectionType.TRANSPORT)]
        [ServiceUnit<IContract>]
        [ServiceProvider]
        public sealed partial class Client;

        public static class Use
        {
            public static async System.Threading.Tasks.Task Run()
            {
                USE
            }
        }
        """;

    [Theory]
    [InlineData("Memory", "using var c = new Client(\"probe\");", "__connection.Dispose();")]
    [InlineData("Udp", "using var c = new Client(\"localhost\", 1);", "__connection.Dispose();")]
    [InlineData("Tcp", "await using var c = new Client(\"localhost\", 1);", "__connection.DisposeAsync()")]
    [InlineData("Local", "await using var c = new Client(\"probe\");", "__connection.DisposeAsync()")]
    public void ProviderDisposesConnection(string transport, string use, string disposal)
    {
        var r = GeneratorHarness.Run(
            Source.Replace("TRANSPORT", transport).Replace("USE", use),
            new Dictionary<string, string> { ["build_property.TargetFramework"] = "net10.0-windows" });

        r.Errors.Should().BeEmpty();
        r.Sources.Single(s => s.Key.EndsWith("Client.g.cs") && !s.Key.Contains(".client")).Value.Should().Contain(disposal);
    }

    /// <summary>
    /// MEM-8: el enumerador de stream vuelve a un pool estatico. Antes conservaba el registro de cancelacion ya liberado, y con el el
    /// CancellationTokenSource de quien llamo, mientras el enumerador siguiera en el pool (para siempre).
    /// </summary>
    [Fact]
    public async Task ADisposedStreamEnumeratorKeepsNoReferenceToTheCallersToken()
    {
        static async IAsyncEnumerable<int> Three()
        {
            for (int i = 0; i < 3; i++)
            {
                await Task.Yield();
                yield return i;
            }
        }

        var server = Server.StartTcpServer(0, (op, ctx, _) => ctx.EnumerateAsync<int, Unbatched>(Three()), () => { });
        try
        {
            await using var client = new TcpConnection(new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)server.LocalEndpoint).Port));
            var weak = await EnumerateWithOwnTokenAsync(client);

            for (int i = 0; i < 3 && weak.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            weak.IsAlive.Should().BeFalse("the pooled enumerator must not keep the caller's CancellationTokenSource");
        }
        finally
        {
            server.Stop();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<WeakReference> EnumerateWithOwnTokenAsync(TcpConnection client)
    {
        var cts = new CancellationTokenSource();
        int count = 0;
        await foreach (var _ in client.EnumerateAsync<int>(1, cts.Token)) count++;
        count.Should().Be(3);
        return new WeakReference(cts);
    }

    /// <summary>
    /// MEM-10: un canal multiplexado QUIC retirado por el host (trama de cierre) se sustituye en la siguiente llamada; antes el sustituido
    /// nunca se liberaba (ni su stream ni su lector) y DisposeAsync de la conexion solo veia el nuevo.
    /// </summary>
    [Fact]
    [RequiresPreviewFeatures]
    [SupportedOSPlatform("windows")]
    public async Task AReplacedQuicChannelIsDisposed()
    {
        if (!QuicListener.IsSupported) return;

        var cert = Constants.GetDevCert();
        await using var server = await Server.StartQuicServerAsync(0, (op, ctx, _) => ctx.ReturnAsync(ctx.Get<int>() + 1), () => { }, cert);
        await using var client = new DnsEndPoint("localhost", server.LocalEndPoint.Port).AsQuicConnection(cert, unaryStreams: 1);
        (await client.GetAsync<int, int>(0, 1)).Should().Be(2);

        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        var first = ((Array)client.GetType().GetField("_mux", Private)!.GetValue(client)!).GetValue(0)!;
        object old = first.GetType().GetProperty("Result")!.GetValue(first)!;

        // La trama de cierre del host lo retira (Retire): se simula marcandolo.
        old.GetType().GetField("_retired", Private)!.SetValue(old, true);
        (await client.GetAsync<int, int>(0, 2)).Should().Be(3);

        var disposing = old.GetType().GetField("_disposing", Private)!;
        using var within = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!(bool)disposing.GetValue(old)!) await Task.Delay(20, within.Token);
    }
}
