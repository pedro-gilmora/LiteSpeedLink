using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using FluentAssertions;

using LiteSpeedLink.Tests;

using Microsoft.Extensions.Configuration;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.DependencyInjection.MsConfiguration.Metadata;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Grains.Network;
using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

using static LiteSpeedLink.Grains.Tests.ClusterTestKit;

namespace LiteSpeedLink.Grains.Tests;

/// <summary>
/// Runtime de red sobre sockets reales: hosts en 127.0.0.1-3 (cada uno con su IP, que es su identidad: el SAN no lleva puerto), TLS
/// mutuo con una CA creada en la prueba y certificados con SAN de su IP; el cliente lleva un SAN que no es de ningun host y solo el EKU
/// de cliente.
/// </summary>
[Collection("Cluster")]
public sealed class NetworkTest(Xunit.Abstractions.ITestOutputHelper output)
{
    const int Unit = 1;
    const int Partitions = 8;

    /// <summary>Hosts en 127.0.0.2 y 127.0.0.3: macOS solo enruta 127.0.0.1 en lo0 si no se crean alias.</summary>
    public sealed class LoopbackAliasFactAttribute : FactAttribute
    {
        public LoopbackAliasFactAttribute()
        {
            if (OperatingSystem.IsMacOS()) Skip = "macOS routes only 127.0.0.1 on lo0 by default; these tests bind 127.0.0.2 and 127.0.0.3 (one IP per host identity).";
        }
    }

    static readonly X509Certificate2 Ca = TestCertificates.CreateAuthority("CN=Grains Test CA");
    static readonly X509Certificate2[] HostCerts = [.. Enumerable.Range(0, 3).Select(i => TestCertificates.CreateLeaf(Ca, $"host-{i}", Ip(i)))];
    static readonly X509Certificate2 ClientCert = TestCertificates.CreateClient(Ca, "client", "grains-client");

    // Op 0: Add (input); op 1: AddAndGet ([Durable], devuelve la cuenta); op 2: Blob ([Durable], suma 1 y devuelve tantos bytes como pida);
    // op 3: Get ([ReadOnly], linealizable); op 4: Get ([ReadOnly(MaxStalenessMs = 60000)]); op 5: lectura que muta su estado (se descarta).
    static readonly GrainOperation<long, CounterState>[] Operations =
    [
        new(0, (call, args, _) => Add(call, args, result: false), Durable: false),
        new(1, (call, args, _) => Add(call, args, result: true), Durable: true),
        new(2, (call, args, _) =>
        {
            call.State.Shadow = ++call.State.Value;
            return new(new byte[Decode(args)]);
        }, Durable: true),
        new(3, (call, _, _) => new(Encode(call.State.Value)), Durable: false, ReadOnly: true),
        new(4, (call, _, _) => new(Encode(call.State.Value)), Durable: false, ReadOnly: true, MaxStalenessMs: 60_000),
        new(5, (call, _, _) => new(Encode(++call.State.Value)), Durable: false, ReadOnly: true),
    ];

    static ValueTask<ReadOnlyMemory<byte>> Add(GrainCall<long, CounterState> call, ReadOnlyMemory<byte> args, bool result)
    {
        call.State.Value += Decode(args);
        call.State.Shadow = call.State.Value;
        return new(result ? Encode(call.State.Value) : ReadOnlyMemory<byte>.Empty);
    }

    static string Ip(int i) => $"127.0.0.{i + 1}";

    // [id de op, 4 bytes LE][argumento].
    static byte[] Args(int op, long value)
    {
        var args = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(args, op);
        BinaryPrimitives.WriteInt64LittleEndian(args.AsSpan(4), value);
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

    [LoopbackAliasFact]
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
            node.MalformedFrames.Should().Be(0);
            node.DroppedMessages.Should().Be(0);
            Enumerable.Range(0, 3).Where(peer => peer != i).Sum(peer => node.PeerStats(peer).Sent).Should().BeGreaterThan(0, $"host {i}");
        }
    }

    [LoopbackAliasFact]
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
            Eventually(() => node.DroppedMessages == 1);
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

        node.DroppedMessages.Should().Be(1);
        node.UnidentifiedFrames.Should().Be(1);
    }

    [LoopbackAliasFact]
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

    [LoopbackAliasFact]
    public async Task StuckPeerDoesNotDelayOthers()
    {
        // El host 1 acepta TCP y nunca contesta: cada envio hacia el se queda en el handshake hasta el plazo del envio (2 s; el de connect,
        // mas largo aqui, no interviene).
        using var stuck = new StuckListener(Ip(1));
        await using var cluster = new NetworkCluster(port1: stuck.Port, connectTimeoutMs: 10_000);
        await cluster.StartAsync(0);
        await cluster.StartAsync(2);
        cluster.Kick(0);

        GrainsNode node = cluster.Nodes[0]!;
        // Los envios a los dos pares salen en el mismo ciclo: el host 2 ya recibe mientras el primero al host 1 sigue colgado.
        Eventually(() => node.PeerStats(2).Sent > 0 && stuck.Accepted > 0);
        node.PeerStats(1).Timeouts.Should().Be(0);
        Eventually(cluster.AllLed);

        // Cada plazo vencido libera la conexion atascada (y su socket) antes de abrir otra: el par atascado no acumula sockets
        // (uno abierto por emisor, hosts 0 y 2).
        Eventually(() => node.PeerStats(1).Timeouts >= 3, 20_000);
        Eventually(() => stuck.Open <= 2);
        stuck.Accepted.Should().BeGreaterThanOrEqualTo(4);
        node.PeerStats(1).Sent.Should().Be(0);
        node.PeerStats(2).Failed.Should().Be(0);
    }

    [LoopbackAliasFact]
    public async Task ClientFromAnotherCaIsRejected()
    {
        await using var cluster = new NetworkCluster();
        GrainsNode node = await cluster.StartAsync(0);
        using X509Certificate2 otherCa = TestCertificates.CreateAuthority("CN=Other CA");
        using X509Certificate2 forged = TestCertificates.CreateLeaf(otherCa, "host-1", Ip(1));

        // Valida al host 0 con la CA buena; el host 0 rechaza su certificado en el handshake y la trama nunca llega.
        await using var outsider = new LslRaftTransport(cluster.Topology(epoch: 1), 1, forged, Ca);
        outsider.Bind(1, static (_, _) => { });
        await outsider.SendAsync(0, PreVote(2, 1), default);
        Eventually(() => outsider.Stats(0).Failed >= 1);

        outsider.Stats(0).Sent.Should().Be(0);
        node.UnidentifiedFrames.Should().Be(0);
        node.DroppedMessages.Should().Be(0);
        cluster.Units[0]!.LiveReplicas.Should().Be(0);
    }

    [LoopbackAliasFact]
    public async Task AmbiguousOrClientCertificatesAreUnidentified()
    {
        await using var cluster = new NetworkCluster();
        GrainsNode node = await cluster.StartAsync(0);
        using X509Certificate2 twoHosts = TestCertificates.CreateLeaf(Ca, "hosts-1-2", Ip(1), Ip(2));
        // SAN de un host pero sin serverAuth: un certificado de cliente nunca es un par.
        using X509Certificate2 clientAsHost = TestCertificates.CreateClient(Ca, "client-1", Ip(1));

        int expected = 0;
        foreach (X509Certificate2 certificate in new[] { twoHosts, clientAsHost })
        {
            await using var sender = new LslRaftTransport(cluster.Topology(epoch: 1), 1, certificate, Ca);
            sender.Bind(1, static (_, _) => { });
            await sender.SendAsync(0, PreVote(2, 1), default);
            expected++;
            Eventually(() => node.UnidentifiedFrames == expected);
        }

        node.DroppedMessages.Should().Be(0);
        cluster.Units[0]!.LiveReplicas.Should().Be(0);
    }

    [LoopbackAliasFact]
    public async Task LargeBacklogCatchesUpAcrossPartitions()
    {
        const int partitions = 24, calls = 4, blob = 256 * 1024;
        // Sin snapshots, el host que vuelve recibe ~24 MB de log en Appends de hasta MaxAppendBytes (1 MB) por particion, en tramas del
        // pump de hasta ~4 MB: ninguna pasa del tope de un Deliver (OversizeFrames = 0) y todas las particiones se ponen al dia.
        await using var cluster = new NetworkCluster(partitions: partitions, partitionOptions: new PartitionOptions { SnapshotMinBytes = 1 << 30 });
        await cluster.StartAsync(0);
        await cluster.StartAsync(2);
        await using GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, partitions, 3, new GrainRouterOptions());

        GrainUnit<long, LongCodec, CounterState, CounterCodec> unit0 = cluster.Units[0]!;
        long[] keys = [.. Enumerable.Range(0, partitions).Select(p => (long)Enumerable.Range(1, 100_000).First(k => unit0.PartitionOf(k) == p))];
        await Task.WhenAll(keys.Select(async key =>
        {
            for (int i = 0; i < calls; i++) (await router.CallAsync(key, true, Args(2, blob), default)).Length.Should().Be(blob);
        }));

        await cluster.StartAsync(1);
        GrainUnit<long, LongCodec, CounterState, CounterCodec> unit1 = cluster.Units[1]!;
        long deadline = Environment.TickCount64 + ClusterTime.Ms(60_000);
        while (!await CaughtUp())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("Host 1 did not catch up.");
            await Task.Delay(50);
        }

        foreach (int i in new[] { 0, 2 }) cluster.Nodes[i]!.PeerStats(1).OversizeFrames.Should().Be(0);

        async Task<bool> CaughtUp()
        {
            for (int p = 0; p < partitions; p++)
            {
                long key = keys[p];
                if (unit1.Replica(p) is not { } replica) return false;
                long value = await replica.ReadStateAsync(s => s.TryGetState(key, out ReadOnlyMemory<byte> state) ? BinaryPrimitives.ReadInt64LittleEndian(state.Span) : -1);
                if (value != calls) return false;
            }

            return true;
        }
    }

    // P3 (spec 9): reinicio rodante bajo carga sin escrituras perdidas ni duplicadas. Cada host se para con handoff (DisposeAsync) y vuelve
    // con su archivo de estado y su log (LocalLog, por defecto) antes de parar el siguiente. Ninguna llamada paga un timeout de eleccion.
    [LoopbackAliasFact]
    public async Task RollingRestartUnderLoadLosesAndDuplicatesNothing()
    {
        const int partitions = 8, keys = 32, loops = 4;
        await using var cluster = new NetworkCluster(partitions: partitions);
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        await using GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, partitions, 3, new GrainRouterOptions());

        long[] succeeded = new long[keys];
        long failures = 0, calls = 0, maxTicks = 0, measureFrom = long.MaxValue;
        long origin = System.Diagnostics.Stopwatch.GetTimestamp();
        double Since(long at) => (at - origin) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        var slow = new List<string>();
        void Phase(string what) { lock (slow) slow.Add($"--- {what} at {Since(System.Diagnostics.Stopwatch.GetTimestamp()):F0} ms"); }
        using var stop = new CancellationTokenSource();
        Task[] load = [.. Enumerable.Range(0, loops).Select(loop => Task.Run(async () =>
        {
            for (int n = loop; !stop.IsCancellationRequested; n += loops)
            {
                int key = n % keys;
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    await router.CallAsync(key, true, Args(1, 1), default);
                    Interlocked.Increment(ref succeeded[key]);
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref failures);
                }

                long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
                Interlocked.Increment(ref calls);
                // Solo cuentan las llamadas empezadas tras el arranque del cluster (las de antes esperan a la primera eleccion).
                if (started < Volatile.Read(ref measureFrom)) continue;
                if (ticks * 1000 / System.Diagnostics.Stopwatch.Frequency > 100)
                    lock (slow) slow.Add($"key {key} p{cluster.Units.FirstOrDefault(u => u is not null)?.PartitionOf(key)} at {Since(started):F0} ms took {ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F0} ms");
                for (long seen = Volatile.Read(ref maxTicks); ticks > seen; seen = Volatile.Read(ref maxTicks))
                {
                    if (Interlocked.CompareExchange(ref maxTicks, ticks, seen) == seen) break;
                }
            }
        }))];

        Eventually(cluster.AllLed, 30_000);
        Volatile.Write(ref measureFrom, System.Diagnostics.Stopwatch.GetTimestamp());

        for (int i = 0; i < 3; i++)
        {
            Phase($"stop {i}");
            await cluster.StopAsync(i);
            Phase($"stopped {i}");
            Eventually(cluster.AllLed, 30_000);
            Phase($"all led");
            await cluster.StartAsync(i);
            GrainUnit<long, LongCodec, CounterState, CounterCodec> back = cluster.Units[i]!;
            // De vuelta = cada replica sigue a un lider en esta encarnacion (sus enlaces estan arriba). Con LocalLog ya vota al arrancar, pero
            // parar otro antes haria que un handoff hacia ella esperase a la reconexion del par (ConnectTimeoutMs).
            Eventually(() => Enumerable.Range(0, partitions).All(p => back.Replica(p) is { Recovering: false, Leader: not 0 }), 60_000);
            Phase($"host {i} back");
        }

        stop.Cancel();
        await Task.WhenAll(load);
        lock (slow) foreach (string line in slow) output.WriteLine(line);

        failures.Should().Be(0);
        calls.Should().BeGreaterThan(keys * 10);
        for (long key = 0; key < keys; key++)
        {
            int p = cluster.Units[0]!.PartitionOf(key);
            var leader = cluster.Units.Select(u => u!.Replica(p)).Single(r => r is { IsLeader: true })!;
            long value = await leader.ReadStateAsync(s => s.TryGetState(key, out ReadOnlyMemory<byte> state) ? BinaryPrimitives.ReadInt64LittleEndian(state.Span) : 0);
            value.Should().Be(succeeded[key], $"key {key}: every acknowledged call applied exactly once");
        }

        double maxMs = maxTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        output.WriteLine($"calls {calls}, failures {failures}, longest call during the restarts {maxMs:F1} ms");
        maxMs.Should().BeLessThan(ClusterTime.Ms(ClusterTestKit.Raft.ElectionTimeoutMinMs), "a planned stop pays a round trip, not an election timeout");
    }

    // P3b: con LocalLog (por defecto) el cluster entero parado y vuelto conserva el estado, y sus particiones eligen lider sin esperar a una llamada.
    [LoopbackAliasFact]
    public async Task WholeClusterRestartKeepsState()
    {
        const int keys = 32;
        await using var cluster = new NetworkCluster();
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        await using (GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca))
        await using (GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions()))
        {
            for (long key = 0; key < keys; key++)
            {
                for (int n = 0; n <= key % 3; n++) await router.CallAsync(key, true, Args(1, 1), default);
            }
        }

        int[] used = [.. Enumerable.Range(0, keys).Select(k => cluster.Units[0]!.PartitionOf(k)).Distinct()];
        for (int i = 0; i < 3; i++) await cluster.StopAsync(i);
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);

        for (int i = 0; i < 3; i++)
        {
            foreach (int p in used) cluster.Units[i]!.Replica(p).Should().BeOfType<PartitionReplica<long, LongCodec, CounterState, CounterCodec>>().Which.Recovering.Should().BeFalse();
        }

        Eventually(() => used.All(p => cluster.Units.Any(u => u!.Replica(p) is { IsLeader: true })), 30_000);

        await using GrainsClient again = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> reader = again.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions());
        for (long key = 0; key < keys; key++)
        {
            ReadOnlyMemory<byte> value = await reader.CallAsync(key, true, Args(1, 0), default);
            BinaryPrimitives.ReadInt64LittleEndian(value.Span).Should().Be(key % 3 + 1, $"key {key}");
        }
    }

    // P3b: un host que vuelve con su log vota en cuanto arranca (no es un aprendiz vacio): parado otro, el que vuelve completa la mayoria.
    [LoopbackAliasFact]
    public async Task RestartedReplicaRejoinsAsAVoter()
    {
        const int keys = 32;
        await using var cluster = new NetworkCluster();
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        await using GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions());
        for (long key = 0; key < keys; key++) await router.CallAsync(key, true, Args(1, 1), default);

        int[] used = [.. Enumerable.Range(0, keys).Select(k => cluster.Units[0]!.PartitionOf(k)).Distinct()];
        await cluster.StopAsync(1);
        await cluster.StartAsync(1);
        foreach (int p in used) cluster.Units[1]!.Replica(p).Should().BeOfType<PartitionReplica<long, LongCodec, CounterState, CounterCodec>>().Which.Recovering.Should().BeFalse();

        await cluster.StopAsync(2);
        for (long key = 0; key < keys; key++)
        {
            ReadOnlyMemory<byte> value = await router.CallAsync(key, true, Args(1, 1), default);
            BinaryPrimitives.ReadInt64LittleEndian(value.Span).Should().Be(2, $"key {key}");
        }
    }

    // Revision: un host que pierde su WAL (o actualiza desde Memory) vuelve como aprendiz; una vez al dia su log es de fiar y el siguiente
    // reinicio ya vota con el.
    [LoopbackAliasFact]
    public async Task HostWithoutItsLogRejoinsAsALearnerThenAsAVoter()
    {
        const int keys = 32;
        await using var cluster = new NetworkCluster();
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        await using GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions());
        for (long key = 0; key < keys; key++) await router.CallAsync(key, true, Args(1, 1), default);

        int[] used = [.. Enumerable.Range(0, keys).Select(k => cluster.Units[0]!.PartitionOf(k)).Distinct()];
        await cluster.StopAsync(1);
        cluster.DeleteLog(1);
        await cluster.StartAsync(1);
        Eventually(() => used.All(p => cluster.Units[1]!.Replica(p) is { Recovering: false }), 30_000);

        await cluster.StopAsync(1);
        await cluster.StartAsync(1);
        foreach (int p in used) cluster.Units[1]!.Replica(p).Should().BeOfType<PartitionReplica<long, LongCodec, CounterState, CounterCodec>>().Which.Recovering.Should().BeFalse();
    }

    // Un host perdido y vuelto deja de ser sospechoso en cuanto el cliente reconecta (sonda), sin esperar a que le llegue una llamada.
    [LoopbackAliasFact]
    public async Task RestartedHostIsTrustedOnceReachable()
    {
        await using var cluster = new NetworkCluster();
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        await using GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
        client.SuspectMs = 30_000;
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions { SuspectMs = 30_000 });
        // Las particiones nacen con su primera llamada; una por host abre ademas las tres conexiones (sin conexion no hay aviso de perdida).
        for (long key = 1; key < 64; key++) await router.CallAsync(key, false, Args(0, 1), default);
        Eventually(cluster.AllLed, 30_000);

        int lost = 0;
        client.HostLost += host => { if (host == 1) Interlocked.Exchange(ref lost, 1); };
        await cluster.StopAsync(1);
        Eventually(() => Volatile.Read(ref lost) == 1);
        router.Suspected(1).Should().BeTrue();

        await cluster.StartAsync(1);
        Eventually(() => !router.Suspected(1), 5_000);
    }

    [LoopbackAliasFact]
    public async Task SnapshotLargerThanADeliverTravelsInChunks()
    {
        const int calls = 40, blob = 1024 * 1024;
        const long key = 7;
        // Los resultados durables que el cliente nunca confirma se quedan en el estado: ~40 MB en una particion. Un snapshot se toma
        // cuando lo registrado iguala al anterior, asi que el ultimo cubre >= ~32 MB, mas que el tope de un Deliver (16 MB). El host 1
        // llega despues de compactar y solo se pone al dia con ese snapshot, en trozos de MaxAppendBytes; antes iba en un solo sobre
        // que se contaba en OversizeFrames y nunca llegaba.
        await using var cluster = new NetworkCluster(partitions: 1, partitionOptions: new PartitionOptions { SnapshotMinBytes = 1 << 20 });
        await cluster.StartAsync(0);
        await cluster.StartAsync(2);
        for (long seq = 1; seq <= calls; seq++)
        {
            GrainReply reply = await InvokeOnLeader(new CallRequest<long>(99, key, seq, 0, true));
            reply.Result.Length.Should().Be(blob);
        }

        int leader = Array.FindIndex(cluster.Units, u => u?.Replica(0) is { IsLeader: true });
        PartitionReplica<long, LongCodec, CounterState, CounterCodec> leading = cluster.Units[leader]!.Replica(0)!;
        long snapshotBytes = await leading.ReadStateAsync(s =>
        {
            var writer = new ArrayBufferWriter<byte>();
            s.WriteSnapshot(writer);
            return (long)writer.WrittenCount;
        });
        snapshotBytes.Should().BeGreaterThan(16 * 1024 * 1024);

        await cluster.StartAsync(1);
        GrainUnit<long, LongCodec, CounterState, CounterCodec> unit1 = cluster.Units[1]!;
        long deadline = Environment.TickCount64 + ClusterTime.Ms(60_000);
        while (unit1.Replica(0) is not { } replica
            || await replica.ReadStateAsync(s => s.TryGetState(key, out ReadOnlyMemory<byte> state) ? BinaryPrimitives.ReadInt64LittleEndian(state.Span) : -1) != calls)
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("Host 1 did not install the snapshot.");
            await Task.Delay(50);
        }

        foreach (int i in new[] { 0, 2 }) cluster.Nodes[i]!.PeerStats(1).OversizeFrames.Should().Be(0);

        async Task<GrainReply> InvokeOnLeader(CallRequest<long> request)
        {
            long until = Environment.TickCount64 + ClusterTime.Ms(30_000);
            while (true)
            {
                foreach (int i in new[] { 0, 2 })
                {
                    GrainReply reply = await cluster.Units[i]!.InvokeAsync(request, Operations[2].Handler, Encode(blob), default);
                    if (reply.Status == CallStatus.Ok) return reply;
                }

                if (Environment.TickCount64 > until) throw new TimeoutException("No leader accepted the call.");
                await Task.Delay(20);
            }
        }
    }

    // P3c (spec 6.12): lecturas [ReadOnly] por el router. Linealizables en el lider, con antiguedad acotada en cualquier replica; ninguna
    // pasa por la sesion, y lo que una lectura mute se descarta.
    [LoopbackAliasFact]
    public async Task RouterReadsThroughTheNetwork()
    {
        const int keys = 16;
        await using var cluster = new NetworkCluster();
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        await using GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions());
        for (long key = 0; key < keys; key++)
        {
            for (int n = 0; n <= key % 3; n++) await router.CallAsync(key, true, Args(1, 1), default);
        }

        for (long key = 0; key < keys; key++)
        {
            Decode(await Read(key, 0, 3)).Should().Be(key % 3 + 1, $"linearizable read of key {key}");
            long stale = 0;
            for (int attempt = 0; attempt < 50 && stale != key % 3 + 1; attempt++)
            {
                stale = Decode(await Read(key, 60_000, 4));
                if (stale != key % 3 + 1) await Task.Delay(20);
            }

            stale.Should().Be(key % 3 + 1, $"a follower catches up with key {key}");
            Decode(await Read(key, 0, 5)).Should().Be(key % 3 + 2, "the read sees a fresh instance");
            Decode(await Read(key, 0, 3)).Should().Be(key % 3 + 1, "what a read mutates is discarded");
            router.Buffered(key).Should().Be(0, "reads never enter the session");
        }

        // Ninguna ruta ejecuta el handler de la otra: una escritura por Read falla sin ejecutarse; una lectura por Invoke falla dentro de
        // la unidad (su seq queda cubierto y la siguiente escritura de la clave sigue normal).
        await FluentActions.Awaiting(async () => await router.ReadAsync(0, 0, Args(1, 100), default)).Should().ThrowAsync<GrainCallException>();
        await FluentActions.Awaiting(async () => await router.CallAsync(0, true, Args(3, 0), default)).Should().ThrowAsync<GrainCallException>();
        Decode(await router.CallAsync(0, true, Args(1, 1), default)).Should().Be(2, "neither path ran the other's handler");

        async Task<ReadOnlyMemory<byte>> Read(long key, int staleness, int op)
        {
            using var limit = new CancellationTokenSource(ClusterTime.Ms(10_000));
            try
            {
                return await router.ReadAsync(key, staleness, Args(op, 0), limit.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Read of key {key} (op {op}, staleness {staleness}) did not answer; partition {cluster.Units[0]!.PartitionOf(key)}, cached leader {router.CachedLeader(cluster.Units[0]!.PartitionOf(key))}.");
            }
        }
    }

    // P3c: sin mayoria (lider y otro host parados) no hay lider posible. La lectura con antiguedad acotada sigue servida por la replica que
    // queda; la linealizable no se sirve.
    [LoopbackAliasFact]
    public async Task StaleReadsSurviveLeaderLoss()
    {
        const long key = 7;
        await using var cluster = new NetworkCluster(handoff: false);
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        await using GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions());
        await router.CallAsync(key, true, Args(1, 5), default);

        int p = cluster.Units[0]!.PartitionOf(key);
        int leader = Array.FindIndex(cluster.Units, u => u?.Replica(p) is { IsLeader: true });
        int survivor = Enumerable.Range(0, 3).First(i => i != leader);
        Eventually(() => cluster.Units[survivor]!.Replica(p)!.ReadAsync(key, 60_000).GetAwaiter().GetResult() is { Reply.Status: CallStatus.Ok, Found: true } read
            && CounterCodec.Read(read.State.Span).Value == 5);
        foreach (int i in Enumerable.Range(0, 3).Where(i => i != survivor)) await cluster.StopAsync(i);

        using (var limit = new CancellationTokenSource(ClusterTime.Ms(10_000)))
            Decode(await router.ReadAsync(key, 60_000, Args(4, 0), limit.Token)).Should().Be(5);

        using var linearizable = new CancellationTokenSource(ClusterTime.Ms(1_500));
        await FluentActions.Awaiting(async () => await router.ReadAsync(key, 0, Args(3, 0), linearizable.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    [LoopbackAliasFact]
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

        // Un id de op desconocido (otra version del contrato) responde Failed, sin ejecutar otra op ni rechazar la conexion.
        var unknown = await Assert.ThrowsAsync<GrainCallException>(() => router.CallAsync(1, true, Args(99, 1), default).AsTask());
        unknown.Message.Should().Be("Unknown grain operation 99.");
        Decode(await router.CallAsync(1, true, Args(1, 0), default)).Should().Be(6);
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

        // Un SAN de IP no lleva zona: una IPv6 con zona no puede identificarse.
        options.Hosts = [new() { Address = "[fe80::1%3]:5000" }];
        create.Should().Throw<ArgumentException>().WithMessage("*scope*");
    }

    /// <summary>El camino del host generado: <c>[JsonSetting&lt;GrainsOptions&gt;("Grains")]</c> (MsConfiguration) enlaza tambien el array anidado.</summary>
    [Fact]
    public void OptionsBindThroughJsonSetting()
    {
        GrainsOptions options = new GrainsSettingsProbe().Settings;

        options.Epoch.Should().Be(7);
        options.Self.Should().Be(2);
        options.StatePath.Should().Be("raft.state");
        options.Hosts.Select(h => (h.Address, h.Zone)).Should().Equal(("10.0.0.1:5000", "a"), ("node-b:5000", null), ("[::1]:5002", "c"));
    }

    /// <summary>Texto plano solo en codigo: ni la configuracion lo activa ni un certificado que falta degrada a el.</summary>
    [Fact]
    public void PlaintextIsOnlyExplicit()
    {
        const string json = """{ "Grains": { "Epoch": 1, "Self": 0, "Plaintext": true, "Hosts": [ { "Address": "127.0.0.1:5000" } ] } }""";
        IConfiguration configuration = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();
        GrainsOptions options = configuration.GetSection("Grains").Get<GrainsOptions>()!;
        options.Plaintext.Should().BeFalse();

        FluentActions.Invoking(() => GrainsNode.Create(options, null, null)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => GrainsClient.Create(options, null!, null!)).Should().Throw<ArgumentNullException>();

        GrainsSetup plain = GrainsSetup.Plaintext(options);
        plain.Options.Plaintext.Should().BeTrue();
        options.Plaintext.Should().BeFalse("the caller's options are not changed");
        FluentActions.Invoking(() => GrainsNode.Create(plain.Options, HostCerts[0], Ca)).Should().Throw<ArgumentException>().WithMessage("*no certificates*");
    }

    /// <summary>
    /// TCP keepalive de los enlaces desde <see cref="GrainsOptions"/>: por defecto 5 s / 1 s / 3 sondas en la conexion de cada host; 0 lo
    /// desactiva; valores negativos o nulos se rechazan al crear. El listener de pares aplica los mismos (mismas credenciales).
    /// </summary>
    [Fact]
    public async Task KeepAliveComesFromTheOptions()
    {
        static SourceCrafter.LiteSpeedLink.TcpKeepAlive?[] KeepAlives(GrainsClient client)
        {
            var links = (Array)typeof(GrainsClient).GetField("_links", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(client)!;
            return [.. links.Cast<object>().Select(link => ((SourceCrafter.LiteSpeedLink.Client.TcpConnection)link.GetType()
                .GetProperty("Connection", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(link)!).KeepAlive)];
        }

        GrainsOptions Options(int time, int interval = 1) => new()
        {
            Epoch = 1,
            Hosts = [new() { Address = "127.0.0.1:5000" }, new() { Address = "127.0.0.2:5000" }],
            KeepAliveTimeSeconds = time,
            KeepAliveIntervalSeconds = interval,
        };

        new GrainsOptions().KeepAliveTimeSeconds.Should().Be(5);
        await using (GrainsClient on = GrainsClient.Create(Options(5), ClientCert, Ca))
            KeepAlives(on).Should().Equal(new SourceCrafter.LiteSpeedLink.TcpKeepAlive(5, 1, 3), new SourceCrafter.LiteSpeedLink.TcpKeepAlive(5, 1, 3));

        await using (GrainsClient off = GrainsClient.Create(Options(0), ClientCert, Ca))
            KeepAlives(off).Should().AllSatisfy(k => k.Should().BeNull());

        FluentActions.Invoking(() => GrainsClient.Create(Options(5, interval: 0), ClientCert, Ca)).Should().Throw<ArgumentException>().WithMessage("*keepalive*");
        FluentActions.Invoking(() => GrainsNode.Create(Options(-1), HostCerts[0], Ca)).Should().Throw<ArgumentException>().WithMessage("*keepalive*");
    }

    /// <summary>Tres hosts (127.0.0.1-3, puertos libres) con su archivo de estado; arranca los pedidos y libera todo al final.</summary>
    sealed class NetworkCluster(int? port1 = null, int partitions = Partitions, PartitionOptions? partitionOptions = null,
        int connectTimeoutMs = GrainsOptions.DefaultConnectTimeoutMs, bool handoff = true) : IAsyncDisposable
    {
        readonly int[] _ports = [FreePort(Ip(0)), port1 ?? FreePort(Ip(1)), FreePort(Ip(2))];
        readonly TestDirectory[] _dirs = [new(), new(), new()];

        public GrainsNode?[] Nodes { get; } = new GrainsNode?[3];

        public GrainUnit<long, LongCodec, CounterState, CounterCodec>?[] Units { get; } = new GrainUnit<long, LongCodec, CounterState, CounterCodec>?[3];

        public GrainsOptions Options(int? self, long epoch = 1) => new()
        {
            Epoch = epoch,
            Self = self,
            StatePath = self is int i ? _dirs[i].File : null,
            ConnectTimeoutMs = connectTimeoutMs,
            // Sin handoff, parar un host es una caida para el cluster.
            HandoffTimeoutMs = handoff ? new GrainsOptions().HandoffTimeoutMs : 0,
            Hosts = [.. Enumerable.Range(0, 3).Select(i => new GrainsHostEntry { Address = $"{Ip(i)}:{_ports[i]}" })],
        };

        public GrainTopology Topology(long epoch) => new(epoch, [.. Enumerable.Range(0, 3).Select(i => new GrainHostInfo($"{Ip(i)}:{_ports[i]}", null))]);

        public async Task<GrainsNode> StartAsync(int i)
        {
            GrainsNode node = GrainsNode.Create(Options(i), HostCerts[i], Ca, ClusterTestKit.Raft, new GrainsHostOptions { TickIntervalMs = ClusterTestKit.TickIntervalMs });
            Units[i] = node.AddUnit<long, LongCodec, CounterState, CounterCodec>(Unit, new GrainUnitOptions { Partitions = partitions, Replicas = 3 }, partitionOptions ?? new PartitionOptions(), Operations);
            await node.StartAsync();
            return Nodes[i] = node;
        }

        // Parada planificada: DisposeAsync pasa antes el liderazgo de lo que lidera (handoff) y luego cierra.
        public async Task StopAsync(int i)
        {
            GrainsNode node = Nodes[i]!;
            Nodes[i] = null;
            Units[i] = null;
            await node.DisposeAsync();
        }

        // Las particiones nacen al primer uso: una llamada local por particion crea su replica y sus mensajes despiertan a las demas.
        // No se espera la respuesta (sin lider aun responde enseguida; si quedara aparcada, no importa).
        public void Kick(int i)
        {
            GrainUnit<long, LongCodec, CounterState, CounterCodec> unit = Units[i]!;
            for (int partition = 0; partition < partitions; partition++)
            {
                long key = Enumerable.Range(1, 1000).First(k => unit.PartitionOf(k) == partition);
                _ = unit.InvokeAsync(new CallRequest<long>(99, key, 1, 0, false), Operations[0].Handler, Encode(0), default).AsTask();
            }
        }

        public bool AllLed() => Enumerable.Range(0, partitions).All(p => Units.Any(u => u?.Replica(p) is { IsLeader: true }));

        // Pierde el WAL de un host parado (el archivo de estado duro queda): como actualizar desde Memory.
        public void DeleteLog(int i) => Directory.Delete(_dirs[i].File + ".log", recursive: true);

        public async ValueTask DisposeAsync()
        {
            foreach (GrainsNode? node in Nodes)
            {
                if (node is not null) await node.DisposeAsync();
            }

            foreach (TestDirectory dir in _dirs) dir.Dispose();
        }
    }

    /// <summary>
    /// Acepta conexiones, lee y tira lo que llega y nunca escribe: un par vivo para TCP pero atascado en el handshake. Cuenta las
    /// conexiones aceptadas y las que el cliente ya cerro.
    /// </summary>
    internal sealed class StuckListener : IDisposable
    {
        readonly TcpListener _listener;
        readonly List<Socket> _held = new();
        readonly CancellationTokenSource _stop = new();
        int _accepted;
        int _closed;

        public StuckListener(string ip)
        {
            _listener = new TcpListener(IPAddress.Parse(ip), 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        public int Port { get; }

        public int Accepted => Volatile.Read(ref _accepted);

        // Conexiones que el cliente aun no ha cerrado.
        public int Open => Accepted - Volatile.Read(ref _closed);

        async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    Socket socket = await _listener.AcceptSocketAsync(_stop.Token);
                    lock (_held) _held.Add(socket);
                    Interlocked.Increment(ref _accepted);
                    _ = DrainAsync(socket);
                }
            }
            catch (Exception)
            {
                // Parada.
            }
        }

        async Task DrainAsync(Socket socket)
        {
            var buffer = new byte[4096];
            try
            {
                while (await socket.ReceiveAsync(buffer, SocketFlags.None, _stop.Token) > 0)
                {
                }
            }
            catch (Exception)
            {
                // Reset del cliente o parada.
            }

            Interlocked.Increment(ref _closed);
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

/// <summary>Contenedor con la seccion <c>"Grains"</c> de <c>grains-settings.json</c> (junto a la prueba), como la leeria un host generado.</summary>
[JsonConfiguration("grains-settings", handleEnviroments: false)]
[JsonSetting<GrainsOptions>("Grains")]
[ServiceProvider]
public sealed partial class GrainsSettingsProbe;
