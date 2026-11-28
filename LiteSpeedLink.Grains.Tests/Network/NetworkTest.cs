using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using FluentAssertions;

using LiteSpeedLink.Tests;

using Microsoft.Extensions.Configuration;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Grains.Network;
using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

using static LiteSpeedLink.Grains.Tests.ClusterTestKit;

namespace LiteSpeedLink.Grains.Tests;

/// <summary>
/// Runtime de red sobre sockets reales: hosts en 127.0.0.1-3 (cada uno con su IP, que es su identidad: el SAN no lleva puerto), TLS
/// mutuo con una CA creada en la prueba y certificados con SAN de su IP; el cliente lleva un SAN que no es de ningun host.
/// </summary>
[Collection("Cluster")]
public sealed class NetworkTest
{
    const int Unit = 1;
    const int Partitions = 8;

    static readonly X509Certificate2 Ca = TestCertificates.CreateAuthority("CN=Grains Test CA");
    static readonly X509Certificate2[] HostCerts = [.. Enumerable.Range(0, 3).Select(i => TestCertificates.CreateLeaf(Ca, $"host-{i}", Ip(i)))];
    static readonly X509Certificate2 ClientCert = TestCertificates.CreateLeaf(Ca, "client", "grains-client");

    // Op 0: Add (input); op 1: AddAndGet ([Durable], devuelve la cuenta).
    static readonly GrainOperation<long, CounterState>[] Operations =
    [
        new((call, args, _) => Add(call, args, result: false), Durable: false),
        new((call, args, _) => Add(call, args, result: true), Durable: true),
    ];

    static ValueTask<ReadOnlyMemory<byte>> Add(GrainCall<long, CounterState> call, ReadOnlyMemory<byte> args, bool result)
    {
        call.State.Value += Decode(args);
        call.State.Shadow = call.State.Value;
        return new(result ? Encode(call.State.Value) : ReadOnlyMemory<byte>.Empty);
    }

    static string Ip(int i) => $"127.0.0.{i + 1}";

    // [op varint][argumento]: op < 128 ocupa un byte.
    static byte[] Args(int op, long value)
    {
        var args = new byte[9];
        args[0] = (byte)op;
        BinaryPrimitives.WriteInt64LittleEndian(args.AsSpan(1), value);
        return args;
    }

    static int FreePort(string ip)
    {
        var probe = new TcpListener(IPAddress.Parse(ip), 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    // Trama Raft con un PreVote de nodeFrom a nodeTo (ids de nodo = indice + 1) para la particion 0 de la unidad.
    static byte[] PreVote(int nodeFrom, int nodeTo)
    {
        var writer = new ArrayBufferWriter<byte>();
        RaftWire.WriteBatch(writer, [new RaftEnvelope(Unit, 0, new RaftMessage { Type = RaftMessageType.PreVote, From = nodeFrom, To = nodeTo, Term = 1 })]);
        return writer.WrittenSpan.ToArray();
    }

    [Fact]
    public async Task PeersExchangeRaftOverMutualTls()
    {
        await using var cluster = new NetworkCluster();
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);

        cluster.Kick(0);
        Eventually(cluster.AllLed);

        for (int i = 0; i < 3; i++)
        {
            GrainsNode node = cluster.Nodes[i]!;
            node.UnidentifiedFrames.Should().Be(0);
            node.EpochMismatchFrames.Should().Be(0);
            // El remitente sale del certificado: cada mensaje cuadra con el y ninguno se descarta.
            node.Host.MalformedFrames.Should().Be(0);
            node.Host.DroppedMessages.Should().Be(0);
            Enumerable.Range(0, 3).Where(peer => peer != i).Sum(peer => node.Transport.Stats(peer).Sent).Should().BeGreaterThan(0, $"host {i}");
        }
    }

    [Fact]
    public async Task FrameFromWrongIdentityIsDropped()
    {
        await using var cluster = new NetworkCluster();
        GrainsNode node = await cluster.StartAsync(0);
        GrainTopology topology = cluster.Topology(epoch: 1);

        // Dice ser el host 2 (selfIndex 2, From = 3) pero presenta el certificado del host 1: cuenta la identidad del certificado.
        await using (var impostor = new LslRaftTransport(topology, 2, HostCerts[1], Ca))
        {
            impostor.Bind(2, static (_, _) => { });
            await impostor.SendAsync(0, PreVote(3, 1), default);
            Eventually(() => node.Host.DroppedMessages == 1);
        }

        // Un certificado del cluster que no es de ningun host no entrega tramas.
        await using (var client = new LslRaftTransport(topology, 1, ClientCert, Ca))
        {
            client.Bind(1, static (_, _) => { });
            await client.SendAsync(0, PreVote(2, 1), default);
            Eventually(() => node.UnidentifiedFrames == 1);
        }

        cluster.Units[0]!.LiveReplicas.Should().Be(0);

        // El host 1 con su certificado: la trama llega y crea la replica.
        await using (var peer = new LslRaftTransport(topology, 1, HostCerts[1], Ca))
        {
            peer.Bind(1, static (_, _) => { });
            await peer.SendAsync(0, PreVote(2, 1), default);
            Eventually(() => cluster.Units[0]!.LiveReplicas == 1);
        }

        node.Host.DroppedMessages.Should().Be(1);
        node.UnidentifiedFrames.Should().Be(1);
    }

    [Fact]
    public async Task FrameFromOtherEpochIsDropped()
    {
        await using var cluster = new NetworkCluster();
        GrainsNode node = await cluster.StartAsync(0);

        await using (var stale = new LslRaftTransport(cluster.Topology(epoch: 2), 1, HostCerts[1], Ca))
        {
            stale.Bind(1, static (_, _) => { });
            await stale.SendAsync(0, PreVote(2, 1), default);
            Eventually(() => node.EpochMismatchFrames == 1);
        }

        cluster.Units[0]!.LiveReplicas.Should().Be(0);

        await using (var current = new LslRaftTransport(cluster.Topology(epoch: 1), 1, HostCerts[1], Ca))
        {
            current.Bind(1, static (_, _) => { });
            await current.SendAsync(0, PreVote(2, 1), default);
            Eventually(() => cluster.Units[0]!.LiveReplicas == 1);
        }

        node.EpochMismatchFrames.Should().Be(1);

        // Un cliente de otro epoch se rechaza: su llamada nunca se sirve.
        await using GrainsClient client = GrainsClient.Create(cluster.Options(null, epoch: 2), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions { AttemptTimeoutMs = 300 });
        using var abandon = new CancellationTokenSource();
        Task<ReadOnlyMemory<byte>> call = router.CallAsync(1, false, Args(0, 1), abandon.Token).AsTask();
        Eventually(() => node.RejectedCalls > 0);
        abandon.Cancel();
        Func<Task> abandoned = () => call;
        await abandoned.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task StuckPeerDoesNotDelayOthers()
    {
        // El host 1 acepta TCP y nunca contesta: cada envio hacia el se queda en el handshake hasta su plazo (2 s).
        using var stuck = new StuckListener(Ip(1));
        await using var cluster = new NetworkCluster(port1: stuck.Port);
        await cluster.StartAsync(0);
        await cluster.StartAsync(2);

        cluster.Kick(0);
        Eventually(cluster.AllLed);

        GrainsNode node = cluster.Nodes[0]!;
        // Los hosts 0 y 2 eligen lideres (commits del estado duro y envios incluidos) mientras el primer envio al host 1 sigue colgado.
        node.Transport.Stats(1).Timeouts.Should().Be(0);
        node.Transport.Stats(2).Sent.Should().BeGreaterThan(0);

        Eventually(() => node.Transport.Stats(1).Timeouts >= 1);
        node.Transport.Stats(1).Sent.Should().Be(0);
        node.Transport.Stats(2).Failed.Should().Be(0);
    }

    [Fact]
    public async Task RouterCallsThroughTheNetwork()
    {
        await using var cluster = new NetworkCluster();
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);

        await using GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions());

        long[] totals = await Task.WhenAll(Enumerable.Range(1, 16).Select(async key =>
        {
            for (int i = 0; i < 5; i++) (await router.CallAsync(key, false, Args(0, key), default)).Length.Should().Be(0);
            return Decode(await router.CallAsync(key, true, Args(1, 1), default));
        }));

        totals.Should().Equal(Enumerable.Range(1, 16).Select(key => 5L * key + 1));
        cluster.Nodes.Should().AllSatisfy(n => n!.RejectedCalls.Should().Be(0));
    }

    [Fact]
    public void OptionsBindFromJson()
    {
        const string json = """
            { "Grains": { "Epoch": 7, "Self": 1, "StatePath": "raft.state",
              "Hosts": [ { "Address": "10.0.0.1:5000", "Zone": "a" }, { "Address": "node-b:5000" } ] } }
            """;
        IConfiguration configuration = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();

        GrainsOptions options = configuration.GetSection("Grains").Get<GrainsOptions>()!;

        options.Epoch.Should().Be(7);
        options.Self.Should().Be(1);
        options.StatePath.Should().Be("raft.state");
        options.Hosts.Select(h => (h.Address, h.Zone)).Should().Equal(("10.0.0.1:5000", "a"), ("node-b:5000", null));

        // La identidad es el nombre o IP sin puerto: dos hosts con el mismo se rechazan.
        options.Hosts = [new() { Address = "10.0.0.1:5000" }, new() { Address = "10.0.0.1:5001" }];
        var create = () => GrainsNode.Create(options, HostCerts[0], Ca);
        create.Should().Throw<ArgumentException>().WithMessage("*appears twice*");
    }

    /// <summary>Tres hosts (127.0.0.1-3, puertos libres) con su archivo de estado; arranca los pedidos y libera todo al final.</summary>
    sealed class NetworkCluster : IAsyncDisposable
    {
        readonly int[] _ports;
        readonly TestDirectory[] _dirs = [new(), new(), new()];

        public NetworkCluster(int? port1 = null) => _ports = [FreePort(Ip(0)), port1 ?? FreePort(Ip(1)), FreePort(Ip(2))];

        public GrainsNode?[] Nodes { get; } = new GrainsNode?[3];

        public GrainUnit<long, LongCodec, CounterState, CounterCodec>?[] Units { get; } = new GrainUnit<long, LongCodec, CounterState, CounterCodec>?[3];

        public GrainsOptions Options(int? self, long epoch = 1) => new()
        {
            Epoch = epoch,
            Self = self,
            StatePath = self is int i ? _dirs[i].File : null,
            Hosts = [.. Enumerable.Range(0, 3).Select(i => new GrainsHostEntry { Address = $"{Ip(i)}:{_ports[i]}" })],
        };

        public GrainTopology Topology(long epoch) => new(epoch, [.. Enumerable.Range(0, 3).Select(i => new GrainHostInfo($"{Ip(i)}:{_ports[i]}", null))]);

        public async Task<GrainsNode> StartAsync(int i)
        {
            GrainsNode node = GrainsNode.Create(Options(i), HostCerts[i], Ca, ClusterTestKit.Raft, new GrainsHostOptions { TickIntervalMs = ClusterTestKit.TickIntervalMs });
            Units[i] = node.AddUnit<long, LongCodec, CounterState, CounterCodec>(Unit, new GrainUnitOptions { Partitions = Partitions, Replicas = 3 }, new PartitionOptions(), Operations);
            await node.StartAsync();
            return Nodes[i] = node;
        }

        // Las particiones nacen al primer uso: una llamada local por particion crea su replica y sus mensajes despiertan a las demas.
        // No se espera la respuesta (sin lider aun responde enseguida; si quedara aparcada, no importa).
        public void Kick(int i)
        {
            GrainUnit<long, LongCodec, CounterState, CounterCodec> unit = Units[i]!;
            for (int partition = 0; partition < Partitions; partition++)
            {
                long key = Enumerable.Range(1, 1000).First(k => unit.PartitionOf(k) == partition);
                _ = unit.InvokeAsync(new CallRequest<long>(99, key, 1, 0, false), Operations[0].Handler, Encode(0), default).AsTask();
            }
        }

        public bool AllLed() => Enumerable.Range(0, Partitions).All(p => Units.Any(u => u?.Replica(p) is { IsLeader: true }));

        public async ValueTask DisposeAsync()
        {
            foreach (GrainsNode? node in Nodes)
            {
                if (node is not null) await node.DisposeAsync();
            }

            foreach (TestDirectory dir in _dirs) dir.Dispose();
        }
    }

    /// <summary>Acepta conexiones y nunca lee ni escribe: un par vivo para TCP pero atascado.</summary>
    sealed class StuckListener : IDisposable
    {
        readonly TcpListener _listener;
        readonly List<Socket> _held = new();
        readonly CancellationTokenSource _stop = new();

        public StuckListener(string ip)
        {
            _listener = new TcpListener(IPAddress.Parse(ip), 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        public int Port { get; }

        async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    Socket socket = await _listener.AcceptSocketAsync(_stop.Token);
                    lock (_held) _held.Add(socket);
                }
            }
            catch (Exception)
            {
                // Parada.
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            lock (_held)
            {
                foreach (Socket socket in _held) socket.Dispose();
            }
        }
    }
}
