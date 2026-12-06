using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

using LiteSpeedLink.Tests;

using MemoryPack;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Grains.Network;

using static LiteSpeedLink.Grains.Tests.ClusterTestKit;

namespace LiteSpeedLink.Grains.Tests;

/// <summary>
/// Superficie generada de extremo a extremo (cargador real): tres hosts generados, cada uno con su <see cref="GrainsNode"/> en
/// 127.0.0.1-3 con TLS mutuo, y un cliente generado que enruta por <see cref="GrainsClient"/>. Una sola particion: su lider es el host
/// que se mata.
/// </summary>
[Collection("Cluster")]
public sealed class ReplicatedEndToEndTest
{
    static readonly X509Certificate2 Ca = TestCertificates.CreateAuthority("CN=Grains E2E CA");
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

    [NetworkTest.LoopbackAliasFact]
    public async Task GeneratedEventGrainCanPublish()
    {
        int[] ports = [.. Enumerable.Range(0, 3).Select(i => FreePort(Ip(i)))];
        TestDirectory[] dirs = [new(), new(), new()];
        var hosts = new (TcpListener Listener, RoomHost Host)?[3];
        GrainsOptions Options(int? self) => new()
        {
            Epoch = 1,
            Self = self,
            StatePath = self is int i ? dirs[i].File : null,
            Hosts = [.. Enumerable.Range(0, 3).Select(i => new GrainsHostEntry { Address = $"{Ip(i)}:{ports[i]}" })],
        };

        try
        {
            for (int i = 0; i < 3; i++)
            {
                RoomHost.Next = new GrainsSetup(Options(i), HostCerts[i], Ca)
                {
                    Raft = Raft,
                    Host = new GrainsHostOptions { TickIntervalMs = TickIntervalMs },
                };
                TcpListener listener = RoomHost.Start(0);
                hosts[i] = (listener, RoomHost.Last!);
            }

            await using GrainsClient grains = GrainsClient.Create(Options(null), ClientCert, Ca);
            await using var link = new RoomLink("127.0.0.1", ((IPEndPoint)hosts[0]!.Value.Listener.LocalEndpoint).Port) { Grains = grains };
            using var timeout = new CancellationTokenSource(ClusterTime.Ms(15_000));
            Assert.Equal(1, await link.Room.LeaveAsync(7, 42, timeout.Token));
            GrainCallException error = await Assert.ThrowsAsync<GrainCallException>(() => link.Room.FailAsync(7, 43, timeout.Token).AsTask());
            Assert.Equal("room failed", error.Message);

            var recorded = new RecordingRoomCall();
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await hosts[0]!.Value.Host.TestFail(recorded, MemoryPackSerializer.Serialize((7L, 43L))));
            Assert.Equal(1, recorded.State.Count);
            RoomEvent published = RoomHost.__grains_RoomGrain_Event.Read(Assert.Single(recorded.Events).Span);
            Assert.Equal(new RoomLeft(43), published.Value);
        }
        finally
        {
            foreach (var host in hosts)
            {
                if (host is not { } h) continue;
                h.Listener.Stop();
                Eventually(() => h.Host.GrainsNode is null);
            }
            foreach (TestDirectory dir in dirs) dir.Dispose();
            RoomHost.Next = null;
            RoomHost.Last = null;
        }
    }

    [NetworkTest.LoopbackAliasFact]
    public async Task GeneratedEventStreamSurvivesLeaderFailover()
    {
        int[] ports = [.. Enumerable.Range(0, 3).Select(i => FreePort(Ip(i)))];
        TestDirectory[] dirs = [new(), new(), new()];
        var hosts = new (TcpListener Listener, RoomHost Host)?[3];
        GrainsOptions Options(int? self) => new()
        {
            Epoch = 1,
            Self = self,
            StatePath = self is int i ? dirs[i].File : null,
            Hosts = [.. Enumerable.Range(0, 3).Select(i => new GrainsHostEntry { Address = $"{Ip(i)}:{ports[i]}" })],
        };

        try
        {
            for (int i = 0; i < 3; i++)
            {
                RoomHost.Next = new GrainsSetup(Options(i), HostCerts[i], Ca)
                {
                    Raft = Raft,
                    Host = new GrainsHostOptions { TickIntervalMs = TickIntervalMs },
                };
                TcpListener listener = RoomHost.Start(0);
                hosts[i] = (listener, RoomHost.Last!);
            }

            await using GrainsClient grains = GrainsClient.Create(Options(null), ClientCert, Ca);
            await using var link = new RoomLink("127.0.0.1", ((IPEndPoint)hosts[0]!.Value.Listener.LocalEndpoint).Port) { Grains = grains };
            using var timeout = new CancellationTokenSource(ClusterTime.Ms(20_000));
            await using var stream = link.Room.Watch(7, timeout.Token).GetAsyncEnumerator(timeout.Token);
            Task<bool> next = stream.MoveNextAsync().AsTask();
            long written = 0;
            try
            {
                while (!next.IsCompleted)
                    await link.Room.LeaveAsync(7, written++, timeout.Token);
            }
            finally
            {
                if (!next.IsCompleted)
                {
                    timeout.Cancel();
                    try { await next; } catch (OperationCanceledException) { }
                }
            }

            Assert.True(await next);
            Assert.False(stream.Current.IsRewind);
            long expected = Assert.IsType<RoomLeft>(stream.Current.Value.Value).Who + 1;

            int leader = link.RoomLeader;
            Assert.InRange(leader, 0, 2);
            hosts[leader]!.Value.Listener.Stop();
            Eventually(() => hosts[leader]!.Value.Host.GrainsNode is null);

            await link.Room.LeaveAsync(7, -1, timeout.Token);
            do
            {
                Assert.True(await stream.MoveNextAsync());
                Assert.False(stream.Current.IsRewind);
                var delivered = Assert.IsType<RoomLeft>(stream.Current.Value.Value);
                if (delivered.Who == -1) break;
                Assert.Equal(expected++, delivered.Who);
            } while (true);
            Assert.Equal(written, expected);
        }
        finally
        {
            foreach (var host in hosts)
            {
                if (host is not { } h) continue;
                h.Listener.Stop();
                Eventually(() => h.Host.GrainsNode is null);
            }
            foreach (TestDirectory dir in dirs) dir.Dispose();
            RoomHost.Next = null;
            RoomHost.Last = null;
        }
    }

    sealed class RecordingRoomCall() : GrainCall<long, RoomState>(7, new RoomState(), 0, 0, 1)
    {
        public List<ReadOnlyMemory<byte>> Events { get; } = [];
        public override void AddEvent(ReadOnlyMemory<byte> data) => Events.Add(data);
    }

    // P3e: una unidad Log generada sobrevive a la caida del lider. El nuevo lider materializa el estado reaplicando el log, y lo que el lider
    // caido calculo con Clock y Random sale igual: ninguna replica diverge.
    [NetworkTest.LoopbackAliasFact]
    public async Task GeneratedLogGrainReplaysTheSameStateAfterLeaderLoss()
    {
        int[] ports = [.. Enumerable.Range(0, 3).Select(i => FreePort(Ip(i)))];
        TestDirectory[] dirs = [new(), new(), new()];
        var hosts = new (TcpListener Listener, RoomHost Host)?[3];
        GrainsOptions Options(int? self) => new()
        {
            Epoch = 1,
            Self = self,
            StatePath = self is int i ? dirs[i].File : null,
            Hosts = [.. Enumerable.Range(0, 3).Select(i => new GrainsHostEntry { Address = $"{Ip(i)}:{ports[i]}" })],
        };

        try
        {
            for (int i = 0; i < 3; i++)
            {
                RoomHost.Next = new GrainsSetup(Options(i), HostCerts[i], Ca)
                {
                    Raft = Raft,
                    Host = new GrainsHostOptions { TickIntervalMs = TickIntervalMs },
                };
                TcpListener listener = RoomHost.Start(0);
                hosts[i] = (listener, RoomHost.Last!);
            }

            await using GrainsClient grains = GrainsClient.Create(Options(null), ClientCert, Ca);
            await using var link = new TallyLink("127.0.0.1", ((IPEndPoint)hosts[0]!.Value.Listener.LocalEndpoint).Port) { Grains = grains };
            using var timeout = new CancellationTokenSource(ClusterTime.Ms(20_000));
            for (int n = 0; n < 5; n++) await link.Tally.AddAsync(9, 1, timeout.Token);
            long stamped = await link.Tally.StampAsync(9, timeout.Token);
            Assert.NotEqual(0, stamped);

            int leader = link.TallyLeader;
            Assert.InRange(leader, 0, 2);
            hosts[leader]!.Value.Listener.Stop();
            Eventually(() => hosts[leader]!.Value.Host.GrainsNode is null);

            Assert.Equal(5, await link.Tally.CountOfAsync(9, timeout.Token));
            Assert.Equal(stamped, await link.Tally.MixOfAsync(9, timeout.Token));
            Assert.NotEqual(leader, link.TallyLeader);
            foreach (var host in hosts.Where((_, i) => i != leader)) Assert.Equal(0, host!.Value.Host.GrainsNode!.LogDivergences);
        }
        finally
        {
            foreach (var host in hosts)
            {
                if (host is not { } h) continue;
                h.Listener.Stop();
                Eventually(() => h.Host.GrainsNode is null);
            }
            foreach (TestDirectory dir in dirs) dir.Dispose();
            RoomHost.Next = null;
            RoomHost.Last = null;
        }
    }

    [NetworkTest.LoopbackAliasFact]
    public async Task ReplicatedEndToEnd()
    {
        int[] ports = [.. Enumerable.Range(0, 3).Select(i => FreePort(Ip(i)))];
        TestDirectory[] dirs = [new(), new(), new()];
        var hosts = new (TcpListener Listener, ReplicatedHost Host)?[3];

        GrainsOptions Options(int? self) => new()
        {
            Epoch = 1,
            Self = self,
            StatePath = self is int i ? dirs[i].File : null,
            Hosts = [.. Enumerable.Range(0, 3).Select(i => new GrainsHostEntry { Address = $"{Ip(i)}:{ports[i]}" })],
        };

        try
        {
            for (int i = 0; i < 3; i++)
            {
                ReplicatedHost.Next = new GrainsSetup(Options(i), HostCerts[i], Ca) { Raft = Raft, Host = new GrainsHostOptions { TickIntervalMs = TickIntervalMs } };
                // El host LSL escucha en cualquier puerto: el cliente generado nunca lo usa para las operaciones replicadas.
                TcpListener listener = ReplicatedHost.Start(0);
                hosts[i] = (listener, ReplicatedHost.Last!);
                Assert.NotNull(ReplicatedHost.Last!.GrainsNode);
            }

            // Idempotente: con el nodo en marcha no vuelve a configurar ni crea otro.
            GrainsNode running = hosts[0]!.Value.Host.GrainsNode!;
            await hosts[0]!.Value.Host.StartGrainsAsync();
            Assert.Same(running, hosts[0]!.Value.Host.GrainsNode);

            await using GrainsClient grains = GrainsClient.Create(Options(null), ClientCert, Ca);
            await using var link = new ReplicatedLink("127.0.0.1", ((IPEndPoint)hosts[0]!.Value.Listener.LocalEndpoint).Port) { Grains = grains };
            ConcurrentQueue<GrainFailover> failovers = new();
            link.ReplicatedCounterFailover += failovers.Enqueue;

            for (int i = 0; i < 5; i++) await link.ReplicatedCounter.AddAsync(7, 2);

            Assert.Equal(11, await link.ReplicatedCounter.AddAndGetAsync(7, 1));
            Assert.Equal(11, link.ReplicatedCounter.Get(7));
            Assert.Equal(1, await link.ReplicatedCounter.AddAndGetAsync(8, 1));

            // Un fallo conserva lo que el handler muto antes de lanzar (spec: las mutaciones se mantienen y se replican).
            var failed = await Assert.ThrowsAsync<GrainCallException>(() => link.ReplicatedCounter.FailAsync(7).AsTask());
            Assert.Equal("fail 7", failed.Message);
            Assert.Equal(111, link.ReplicatedCounter.Get(7));

            int leader = -1;
            Eventually(() =>
            {
                int[] led = [.. Enumerable.Range(0, 3).Where(i => hosts[i]!.Value.Host.GrainsNode!.LedPartitions == 1)];
                leader = led.Length == 1 ? led[0] : -1;
                return leader >= 0;
            });

            // Parar el host generado para su nodo (onFinalize del servidor) antes de liberar el contenedor.
            hosts[leader]!.Value.Listener.Stop();
            Eventually(() => hosts[leader]!.Value.Host.GrainsNode is null);
            await hosts[leader]!.Value.Host.StopGrainsAsync();

            // El estado comprometido sobrevive, con la mutacion del fallo: lo sirve el nuevo lider.
            Assert.Equal(111, link.ReplicatedCounter.Get(7));
            Assert.Equal(112, await link.ReplicatedCounter.AddAndGetAsync(7, 1));
            Assert.Equal(2, await link.ReplicatedCounter.AddAndGetAsync(8, 1));

            // Repetir Fail en el nuevo lider da el mismo fallo y tambien conserva su mutacion.
            failed = await Assert.ThrowsAsync<GrainCallException>(() => link.ReplicatedCounter.FailAsync(7).AsTask());
            Assert.Equal("fail 7", failed.Message);
            Assert.Equal(212, link.ReplicatedCounter.Get(7));
            Eventually(() => failovers.Any(f => f.From == leader && f.To != leader));
        }
        finally
        {
            foreach (var host in hosts)
            {
                if (host is not { } h) continue;

                h.Listener.Stop();
                Eventually(() => h.Host.GrainsNode is null);
            }

            foreach (TestDirectory dir in dirs) dir.Dispose();

            ReplicatedHost.Next = null;
            ReplicatedHost.Last = null;
        }
    }
}

[Grain(Replicas = 3, Partitions = 1)]
public interface IReplicatedCounter : IServiceUnit
{
    ValueTask Add([GrainKey] long id, int n);

    [Durable] ValueTask<long> AddAndGet([GrainKey] long id, int n);

    [Durable] long Get([GrainKey] long id);

    [Durable] ValueTask Fail([GrainKey] long id);
}

[MemoryPackable]
public sealed partial class ReplicatedCounterState
{
    public long Value { get; set; }
}

public sealed class ReplicatedCounter : Grain<ReplicatedCounterState>, IReplicatedCounter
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
}

[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true), ServiceProvider(exportTransients: true), Transient<IReplicatedCounter, ReplicatedCounter>]
public partial class ReplicatedHost
{
    // Start crea el contenedor por dentro: la prueba pasa la configuracion del siguiente arranque y recoge el contenedor arrancado.
    internal static GrainsSetup? Next;
    internal static ReplicatedHost? Last;

    private partial GrainsSetup ConfigureGrains()
    {
        Last = this;
        return Next ?? throw new InvalidOperationException("No setup for this start.");
    }
}

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<IReplicatedCounter>, ServiceProvider]
public sealed partial class ReplicatedLink;
