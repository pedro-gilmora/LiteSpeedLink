using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

using LiteSpeedLink.Grains.AotSmoke;
using LiteSpeedLink.Tests;

using MemoryPack;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Grains.Network;

// Tres hosts generados con TLS mutuo y estado de Raft en archivo (en Linux, el fsync del directorio va por libc), un cliente generado,
// la caida del lider y el relevo: lo mismo que ReplicatedEndToEndTest, publicado con Native AOT. Sale con 0 si todo cuadra.
var ca = TestCertificates.CreateAuthority("CN=Grains AOT CA");
X509Certificate2[] hostCerts = [.. Enumerable.Range(0, 3).Select(i => TestCertificates.CreateLeaf(ca, $"host-{i}", Ip(i)))];
var clientCert = TestCertificates.CreateClient(ca, "client", "grains-client");
int[] ports = [.. Enumerable.Range(0, 3).Select(i => FreePort(Ip(i)))];
string[] dirs = [.. Enumerable.Range(0, 3).Select(_ => Directory.CreateTempSubdirectory("lsl-aot-").FullName)];
var hosts = new (TcpListener Listener, SmokeHost Host)?[3];

GrainsOptions Options(int? self) => new()
{
    Epoch = 1,
    Self = self,
    StatePath = self is int i ? Path.Combine(dirs[i], "raft.state") : null,
    Hosts = [.. Enumerable.Range(0, 3).Select(i => new GrainsHostEntry { Address = $"{Ip(i)}:{ports[i]}" })],
};

try
{
    for (int i = 0; i < 3; i++)
    {
        SmokeHost.Next = new GrainsSetup(Options(i), hostCerts[i], ca);
        TcpListener listener = SmokeHost.Start(0);
        hosts[i] = (listener, SmokeHost.Last!);
    }

    await using GrainsClient grains = GrainsClient.Create(Options(null), clientCert, ca);
    await using var link = new SmokeLink("127.0.0.1", ((IPEndPoint)hosts[0]!.Value.Listener.LocalEndpoint).Port) { Grains = grains };

    for (int i = 0; i < 5; i++) await link.SmokeCounter.AddAsync(7, 2);
    Check(await link.SmokeCounter.AddAndGetAsync(7, 1) == 11, "replicated writes");

    try
    {
        await link.SmokeCounter.FailAsync(7);
        Check(false, "a failing call throws");
    }
    catch (GrainCallException e)
    {
        Check(e.Message == "fail 7", "failure message crosses the wire");
    }

    Check(link.SmokeCounter.Get(7) == 111, "a failure keeps its mutations");

    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await using var stream = link.SmokeCounter.Watch(7).GetAsyncEnumerator(timeout.Token);
    Task<bool> next = stream.MoveNextAsync().AsTask();
    long sent = 0;
    try
    {
        while (!next.IsCompleted)
            await link.SmokeCounter.EmitAsync(7, sent++, timeout.Token);
    }
    finally
    {
        if (!next.IsCompleted)
        {
            timeout.Cancel();
            try { await next; } catch (OperationCanceledException) { }
        }
    }
    Check(await next && !stream.Current.IsRewind, "generated event stream");

    int leader = -1;
    await Eventually(() => (leader = Array.FindIndex(hosts, h => h!.Value.Host.GrainsNode!.LedPartitions == 1)) >= 0, "a leader");

    hosts[leader]!.Value.Listener.Stop();
    await Eventually(() => hosts[leader]!.Value.Host.GrainsNode is null, "the stopped host releases its node");
    await hosts[leader]!.Value.Host.StopGrainsAsync();

    Check(await link.SmokeCounter.AddAndGetAsync(7, 1) == 112, "the new leader serves the committed state");
    await link.SmokeCounter.EmitAsync(7, -1, timeout.Token);
    do
    {
        Check(await stream.MoveNextAsync(), "event stream resumes");
        Check(!stream.Current.IsRewind, "durable stream never rewinds");
    } while (stream.Current.Value != -1);

    foreach (var host in hosts)
        if (host!.Value.Host.GrainsNode is { } node) Check(node.LogDivergences == 0, "replayed Log calls match the leader");

    foreach (string dir in dirs)
        Check(new FileInfo(Path.Combine(dir, "raft.state")).Length > 0, "raft state is on disk");

#if SMOKE_REPLICATION_LOG
    const string replication = "Log";
#else
    const string replication = "State";
#endif
    Console.WriteLine($"OK {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier} leader={leader} replication={replication}");
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine("FAIL " + e);
    return 1;
}
finally
{
    foreach (var host in hosts)
        if (host is { } h)
        {
            h.Listener.Stop();
            await h.Host.StopGrainsAsync();
        }

    foreach (string dir in dirs) Directory.Delete(dir, true);
}

static string Ip(int i) => $"127.0.0.{i + 1}";

static int FreePort(string ip)
{
    var probe = new TcpListener(IPAddress.Parse(ip), 0);
    probe.Start();
    int port = ((IPEndPoint)probe.LocalEndpoint).Port;
    probe.Stop();
    return port;
}

static void Check(bool condition, string what)
{
    if (!condition) throw new InvalidOperationException("Failed: " + what);
}

static async Task Eventually(Func<bool> condition, string what)
{
    var clock = Stopwatch.StartNew();
    while (!condition())
    {
        if (clock.ElapsedMilliseconds > 15_000) throw new TimeoutException("Timed out waiting for " + what);
        await Task.Delay(10);
    }
}

namespace LiteSpeedLink.Grains.AotSmoke
{
#if SMOKE_REPLICATION_LOG
    [Grain(Replicas = 3, Partitions = 1, Replication = GrainReplication.Log)]
#else
    [Grain(Replicas = 3, Partitions = 1)]
#endif
    public interface ISmokeCounter : IServiceUnit
    {
        ValueTask Add([GrainKey] long id, int n);

        [Durable] ValueTask<long> AddAndGet([GrainKey] long id, int n);

        [Durable] long Get([GrainKey] long id);

        [Durable] ValueTask Fail([GrainKey] long id);

        [Durable] ValueTask Emit([GrainKey] long id, long value);

        [Durable] IAsyncEnumerable<GrainEvent<long>> Watch([GrainKey] long id);
    }

    [MemoryPackable]
    public sealed partial class SmokeCounterState
    {
        public long Value { get; set; }
    }

    public sealed class SmokeCounter : Grain<SmokeCounterState, long>, ISmokeCounter
    {
        public ValueTask Add(long id, int n)
        {
            State.Value += n;
            return default;
        }

        public ValueTask<long> AddAndGet(long id, int n) => new(State.Value += n);

        public long Get(long id) => State.Value;

        public ValueTask Fail(long id)
        {
            State.Value += 100;
            throw new InvalidOperationException("fail " + id);
        }

        public ValueTask Emit(long id, long value)
        {
            Publish(value);
            return default;
        }

        public IAsyncEnumerable<GrainEvent<long>> Watch(long id) => Subscription();
    }

    [ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true), ServiceProvider(exportTransients: true), Transient<ISmokeCounter, SmokeCounter>]
    public partial class SmokeHost
    {
        internal static GrainsSetup? Next;
        internal static SmokeHost? Last;

        private partial GrainsSetup ConfigureGrains()
        {
            Last = this;
            return Next ?? throw new InvalidOperationException("No setup for this start.");
        }
    }

    [ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<ISmokeCounter>, ServiceProvider]
    public sealed partial class SmokeLink;
}
