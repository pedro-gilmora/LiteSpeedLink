using System.Diagnostics;
using System.Net;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.LiteSpeedLink;

namespace LiteSpeedLink.Partials.Tests.RealLoader;

/// <summary>
/// PL-2 de extremo a extremo (host y cliente generados en esta compilacion): una operacion <c>[Blocking]</c> que duerme 500 ms no frena otra
/// llamada por la misma conexion; sin la marca, el handler sincrono ocupa el lector y la segunda llamada espera.
/// </summary>
[Collection(nameof(RealLoaderCollection))]
public class BlockingEndToEndTest
{
    [Fact]
    public async Task ABlockingHandlerDoesNotStallTheConnection()
    {
        // Con un solo hilo minimo en el pool (CI de un nucleo) el Sleep lo ocuparia y Echo esperaria a que el pool cree otro (~500 ms).
        ThreadPool.GetMinThreads(out int workers, out int io);
        ThreadPool.SetMinThreads(Math.Max(workers, 4), io);
        var host = BlockingOpsHost.Start(0);
        try
        {
            var client = new BlockingLink("127.0.0.1", ((IPEndPoint)host.LocalEndpoint).Port).BlockingOps;
            Assert.Equal(1, await client.EchoAsync(1));

            BlockingOps.Entered.Reset();
            Task<int> slow = client.SleepAsync(500).AsTask();
            Assert.True(BlockingOps.Entered.Wait(TimeSpan.FromSeconds(5)), "the blocking handler did not start");

            var watch = Stopwatch.StartNew();
            Assert.Equal(2, await client.EchoAsync(2));
            watch.Stop();

            Assert.True(watch.ElapsedMilliseconds < 100, $"Echo took {watch.ElapsedMilliseconds} ms behind a blocking handler");
            Assert.Equal(500, await slow);
        }
        finally
        {
            host.Stop();
        }
    }
}

public interface IBlockingOps : IServiceUnit
{
    [Blocking]
    int Sleep(int ms);

    int Echo(int value);
}

public sealed class BlockingOps : IBlockingOps
{
    public static readonly ManualResetEventSlim Entered = new();

    public int Sleep(int ms)
    {
        Entered.Set();
        Thread.Sleep(ms);
        return ms;
    }

    public int Echo(int value) => value;
}

[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true), ServiceProvider, Singleton<IBlockingOps, BlockingOps>]
public partial class BlockingOpsHost;

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<IBlockingOps>, ServiceProvider]
public sealed partial class BlockingLink;
