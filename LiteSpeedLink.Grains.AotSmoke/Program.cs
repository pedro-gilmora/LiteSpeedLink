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

    int leader = -1;
    await Eventually(() => (leader = Array.FindIndex(hosts, h => h!.Value.Host.GrainsNode!.LedPartitions == 1)) >= 0, "a leader");

    hosts[leader]!.Value.Listener.Stop();
    await Eventually(() => hosts[leader]!.Value.Host.GrainsNode is null, "the stopped host releases its node");
    await hosts[leader]!.Value.Host.StopGrainsAsync();

    Check(await link.SmokeCounter.AddAndGetAsync(7, 1) == 112, "the new leader serves the committed state");

    foreach (string dir in dirs)
        Check(new FileInfo(Path.Combine(dir, "raft.state")).Length > 0, "raft state is on disk");

    Console.WriteLine($"OK {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier} leader={leader}");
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
    [Grain(Replicas = 3, Partitions = 1)]
    public interface ISmokeCounter : IServiceUnit
    {
        ValueTask Add([GrainKey] long id, int n);

        [Durable] ValueTask<long> AddAndGet([GrainKey] long id, int n);

        [Durable] long Get([GrainKey] long id);

        [Durable] ValueTask Fail([GrainKey] long id);
    }

    [MemoryPackable]
    public sealed partial class SmokeCounterState
    {
        public long Value { get; set; }
    }

    public sealed class SmokeCounter : ISmokeCounter, IGrainState<SmokeCounterState>
    {
        public SmokeCounterState State { get; set; } = new();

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
