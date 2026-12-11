using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using FluentAssertions;

using LiteSpeedLink.Tests;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.DependencyInjection.MsConfiguration.Metadata;
using SourceCrafter.LiteSpeedLink;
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
    static readonly X509Certificate2[] HostCerts = [.. Enumerable.Range(0, 4).Select(i => TestCertificates.CreateLeaf(Ca, $"host-{i}", Ip(i)))];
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

    static byte[] SubscribeBody(long key, int op, GrainPosition? after = null, long committed = 0, GrainPosition? start = null)
    {
        var writer = new ArrayBufferWriter<byte>();
        LongCodec.Write(writer, key);
        BinaryPrimitives.WriteInt32LittleEndian(writer.GetSpan(sizeof(int)), op);
        writer.Advance(sizeof(int));
        GrainWire.WriteSubscribeCursor(writer, after, committed, start);
        return writer.WrittenSpan.ToArray();
    }

    [LoopbackAliasFact]
    public async Task NetworkSubscriptionResumesBeforeItsFirstEvent()
    {
        GrainOperation<long, CounterState>[] operations =
        [
            .. Operations,
            new(6, static (_, _, _) => throw new InvalidOperationException(), Durable: false, Stream: true),
        ];
        await using var cluster = new NetworkCluster(operations: operations, publishesEvents: true);
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        cluster.Kick(0);
        Eventually(cluster.AllLed);

        const long key = 5;
        int partition = cluster.Units[0]!.PartitionOf(key);
        int leader = Enumerable.Range(0, 3).Single(i => cluster.Units[i]!.Replica(partition) is { IsLeader: true });
        int port = int.Parse(cluster.Options(leader).Hosts[leader].Address.Split(':')[1]);
        await using var link = new GrainsPeerLink(Ip(leader), port, ClientCert, TestCertificates.TrustOnly(Ca));
        using var limit = new CancellationTokenSource(ClusterTime.Ms(10_000));

        static GrainHandler<long, CounterState> Publish(byte value) => (call, _, _) =>
        {
            call.AddEvent(new byte[] { value });
            return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);
        };

        (await cluster.Units[leader]!.InvokeAsync(new CallRequest<long>(42, key, 1, 0, true), Publish(1), default, limit.Token)).Status.Should().Be(CallStatus.Ok);
        await using var initial = link.GrainsPeer.Subscribe(cluster.Id, Unit, SubscribeBody(key, 6), limit.Token).GetAsyncEnumerator(limit.Token);
        (await initial.MoveNextAsync()).Should().BeTrue();
        GrainReply admission = GrainWire.ReadResponse(initial.Current);
        admission.Status.Should().Be(CallStatus.Ok);
        ReadOnlySpan<byte> result = admission.Result.Span;
        GrainWire.ReadSubscribeStart(ref result, out GrainPosition start, out long committed);
        await initial.DisposeAsync();

        (await cluster.Units[leader]!.InvokeAsync(new CallRequest<long>(42, key, 2, 1, true), Publish(2), default, limit.Token)).Status.Should().Be(CallStatus.Ok);
        await using var resumed = link.GrainsPeer.Subscribe(cluster.Id, Unit, SubscribeBody(key, 6, committed: committed, start: start), limit.Token).GetAsyncEnumerator(limit.Token);
        (await resumed.MoveNextAsync()).Should().BeTrue();
        GrainWire.ReadResponse(resumed.Current).Status.Should().Be(CallStatus.Ok);
        (await resumed.MoveNextAsync()).Should().BeTrue();
        StreamItem next = GrainWire.ReadStreamItem(resumed.Current);
        next.Kind.Should().Be(StreamItemKind.Event);
        next.Data.ToArray().Should().Equal(2);
    }

    [LoopbackAliasFact]
    public async Task SubscriptionDeliversEventsAndEnforcesItsAdmissionLimit()
    {
        GrainOperation<long, CounterState>[] operations =
        [
            .. Operations,
            new(6, static (call, _, _) =>
            {
                call.State.Value += 1000;
                return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);
            }, Durable: false, Stream: true),
        ];
        await using var cluster = new NetworkCluster(operations: operations, publishesEvents: true, maxSubscriptions: 1);
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        cluster.Kick(0);
        Eventually(cluster.AllLed);

        const long key = 5;
        int partition = cluster.Units[0]!.PartitionOf(key);
        int leader = Enumerable.Range(0, 3).Single(i => cluster.Units[i]!.Replica(partition) is { IsLeader: true });
        int port = int.Parse(cluster.Options(leader).Hosts[leader].Address.Split(':')[1]);
        await using var link = new GrainsPeerLink(Ip(leader), port, ClientCert, TestCertificates.TrustOnly(Ca));
        using var limit = new CancellationTokenSource(ClusterTime.Ms(10_000));

        var write = new ArrayBufferWriter<byte>();
        GrainWire.WriteRequestPrefix(write, 43, 1, 0);
        LongCodec.Write(write, key);
        BinaryPrimitives.WriteInt32LittleEndian(write.GetSpan(sizeof(int)), 6);
        write.Advance(sizeof(int));
        GrainReply forbidden = GrainWire.ReadResponse(await link.GrainsPeer.InvokeAsync(cluster.Id, Unit, write.WrittenSpan.ToArray(), limit.Token));
        forbidden.Status.Should().Be(CallStatus.Failed, "a stream operation must never execute as a write");

        byte[] malformed = SubscribeBody(key, 6);
        malformed[^2] = 2;
        await using (IAsyncEnumerator<ReadOnlyMemory<byte>> bad = link.GrainsPeer.Subscribe(cluster.Id, Unit, malformed, limit.Token).GetAsyncEnumerator(limit.Token))
            await FluentActions.Awaiting(async () => await bad.MoveNextAsync()).Should().ThrowAsync<InvalidOperationException>();
        cluster.Nodes[leader]!.RejectedCalls.Should().BeGreaterThan(0);

        await using (IAsyncEnumerator<ReadOnlyMemory<byte>> invalid = link.GrainsPeer.Subscribe(cluster.Id, Unit, SubscribeBody(key, 0), limit.Token).GetAsyncEnumerator(limit.Token))
        {
            (await invalid.MoveNextAsync()).Should().BeTrue();
            GrainWire.ReadResponse(invalid.Current).Status.Should().Be(CallStatus.Failed);
        }

        await using IAsyncEnumerator<ReadOnlyMemory<byte>> first = link.GrainsPeer.Subscribe(cluster.Id, Unit, SubscribeBody(key, 6), limit.Token).GetAsyncEnumerator(limit.Token);
        (await first.MoveNextAsync()).Should().BeTrue();
        GrainWire.ReadResponse(first.Current).Status.Should().Be(CallStatus.Ok);

        await using (IAsyncEnumerator<ReadOnlyMemory<byte>> capped = link.GrainsPeer.Subscribe(cluster.Id, Unit, SubscribeBody(key, 6), limit.Token).GetAsyncEnumerator(limit.Token))
        {
            (await capped.MoveNextAsync()).Should().BeTrue();
            GrainWire.ReadResponse(capped.Current).Status.Should().Be(CallStatus.Failed);
        }

        GrainReply reply = await cluster.Units[leader]!.InvokeAsync(new CallRequest<long>(42, key, 1, 0, true),
            static (call, _, _) =>
            {
                call.AddEvent(new byte[] { 17 });
                return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);
            }, default, limit.Token);
        reply.Status.Should().Be(CallStatus.Ok);
        (await first.MoveNextAsync()).Should().BeTrue();
        StreamItem item = GrainWire.ReadStreamItem(first.Current);
        item.Kind.Should().Be(StreamItemKind.Event);
        item.Data.ToArray().Should().Equal(17);

        await first.DisposeAsync();
        bool recovered = false;
        while (!recovered)
        {
            await using IAsyncEnumerator<ReadOnlyMemory<byte>> replacement = link.GrainsPeer.Subscribe(cluster.Id, Unit, SubscribeBody(key, 6), limit.Token).GetAsyncEnumerator(limit.Token);
            (await replacement.MoveNextAsync()).Should().BeTrue();
            CallStatus status = GrainWire.ReadResponse(replacement.Current).Status;
            status.Should().BeOneOf(CallStatus.Ok, CallStatus.Failed);
            recovered = status == CallStatus.Ok;
            if (!recovered) await Task.Delay(20, limit.Token);
        }
    }

    // S1: una clave de mas de GrainsNode.MaxKeyBytes (bytes del codec de clave, prefijo incluido, como la columna de Postgres) se rechaza
    // antes de la replica; una de 2048 bytes se sirve. Codec de la unidad: 4 bytes de longitud + UTF-8.
    [LoopbackAliasFact]
    public async Task AKeyOverTwoKilobytesIsRejected()
    {
        const int stringUnit = 2;
        GrainOperation<string, CounterState>[] operations =
        [
            new(0, static (call, _, _) =>
            {
                call.State.Shadow = ++call.State.Value;
                return ValueTask.FromResult<ReadOnlyMemory<byte>>(Encode(call.State.Value));
            }, Durable: true),
        ];
        var units = new GrainUnit<string, NullableStringCodec, CounterState, CounterCodec>[3];
        await using var cluster = new NetworkCluster();
        int adding = 0;
        cluster.BeforeStart = node =>
        {
            units[adding++] = node.AddUnit<string, NullableStringCodec, CounterState, CounterCodec>(stringUnit,
                new GrainUnitOptions { Partitions = 1, Replicas = 3 }, new PartitionOptions(), operations);
            return Task.CompletedTask;
        };
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        _ = units[0].InvokeAsync(new CallRequest<string>(99, "kick", 1, 0, true), operations[0].Handler, default, default).AsTask();
        Eventually(() => units.Any(u => u.Replica(0) is { IsLeader: true }));
        int leader = Array.FindIndex(units, u => u.Replica(0) is { IsLeader: true });
        int port = int.Parse(cluster.Options(leader).Hosts[leader].Address.Split(':')[1]);
        await using var link = new GrainsPeerLink(Ip(leader), port, ClientCert, TestCertificates.TrustOnly(Ca));
        using var limit = new CancellationTokenSource(ClusterTime.Ms(10_000));

        static byte[] Body(int keyBytes)
        {
            var writer = new ArrayBufferWriter<byte>();
            GrainWire.WriteRequestPrefix(writer, 7, 1, 0);
            NullableStringCodec.Write(writer, new string('k', keyBytes - sizeof(int)));
            BinaryPrimitives.WriteInt32LittleEndian(writer.GetSpan(sizeof(int)), 0);
            writer.Advance(sizeof(int));
            return writer.WrittenSpan.ToArray();
        }

        long rejected = cluster.Nodes[leader]!.RejectedCalls;
        await FluentActions.Awaiting(async () => await link.GrainsPeer.InvokeAsync(cluster.Id, stringUnit, Body(GrainsNode.MaxKeyBytes + 1), limit.Token))
            .Should().ThrowAsync<InvalidOperationException>();
        cluster.Nodes[leader]!.RejectedCalls.Should().Be(rejected + 1);

        GrainReply served = GrainWire.ReadResponse(await link.GrainsPeer.InvokeAsync(cluster.Id, stringUnit, Body(GrainsNode.MaxKeyBytes), limit.Token));
        served.Status.Should().Be(CallStatus.Ok);
        Decode(served.Result).Should().Be(1);
    }

    // S5: el cuerpo de Subscribe (clave + cursor) vive lo que la suscripcion; su tope es 64 KB. Un cliente que no aplica el limite (el
    // generado rechaza antes de enviar) anuncia una trama mayor y el host corta la conexion; un cliente nuevo se suscribe con normalidad.
    [LoopbackAliasFact]
    public async Task ASubscribeBodyOver64KbClosesTheConnection()
    {
        // Id de LSL de IGrainsPeer.Subscribe (FNV-1a de su firma); el error del cliente generado lo fija abajo.
        const int subscribeOpId = 1141960434;
        GrainOperation<long, CounterState>[] operations =
        [
            .. Operations,
            new(6, static (_, _, _) => throw new InvalidOperationException(), Durable: false, Stream: true),
        ];
        await using var cluster = new NetworkCluster(operations: operations, publishesEvents: true);
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        cluster.Kick(0);
        Eventually(cluster.AllLed);

        const long key = 5;
        int partition = cluster.Units[0]!.PartitionOf(key);
        int leader = Enumerable.Range(0, 3).Single(i => cluster.Units[i]!.Replica(partition) is { IsLeader: true });
        int port = int.Parse(cluster.Options(leader).Hosts[leader].Address.Split(':')[1]);
        using var limit = new CancellationTokenSource(ClusterTime.Ms(10_000));

        // El cliente generado aplica el mismo limite y no envia; su error nombra la operacion que usa la trama cruda.
        await using (var generated = new GrainsPeerLink(Ip(leader), port, ClientCert, TestCertificates.TrustOnly(Ca)))
        {
            await FluentActions.Awaiting(async () => await generated.GrainsPeer.Subscribe(cluster.Id, Unit, new byte[65_537], limit.Token).GetAsyncEnumerator(limit.Token).MoveNextAsync())
                .Should().ThrowAsync<ArgumentException>().WithMessage($"*operation {subscribeOpId}*");
        }

        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Parse(Ip(leader)), port);
            await using var ssl = new SslStream(tcp.GetStream());
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = Ip(leader),
                ClientCertificates = [ClientCert],
                RemoteCertificateValidationCallback = static (_, _, _, _) => true
            });

            // [longitud][corrId][opId][(epoch, unidad, cuerpo de 65 537 bytes)]: el host no llega a leer el cuerpo.
            var frame = new byte[Framing.FrameHeaderSize + Framing.OpIdSize + sizeof(long) + sizeof(int) + sizeof(int) + 65_537];
            Framing.WriteLength(frame, frame.Length - Framing.LengthPrefixSize);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(Framing.LengthPrefixSize), 1);
            Framing.WriteOpId(frame.AsSpan(Framing.FrameHeaderSize), subscribeOpId);
            try
            {
                await ssl.WriteAsync(frame);
                await ssl.FlushAsync();
            }
            catch (IOException)
            {
                // El host pudo cortar antes de recibirlo todo.
            }

            (await ClosedAsync(ssl)).Should().BeTrue("the host drops a connection whose Subscribe body exceeds 64 KB");
        }

        await using var link = new GrainsPeerLink(Ip(leader), port, ClientCert, TestCertificates.TrustOnly(Ca));
        await using IAsyncEnumerator<ReadOnlyMemory<byte>> normal = link.GrainsPeer.Subscribe(cluster.Id, Unit, SubscribeBody(key, 6), limit.Token).GetAsyncEnumerator(limit.Token);
        (await normal.MoveNextAsync()).Should().BeTrue();
        GrainWire.ReadResponse(normal.Current).Status.Should().Be(CallStatus.Ok);

        // Lee hasta el cierre (fin de flujo o error de E/S); false si la conexion sigue abierta pasado el plazo.
        static async Task<bool> ClosedAsync(Stream stream)
        {
            using var wait = new CancellationTokenSource(ClusterTime.Ms(10_000));
            var buffer = new byte[4096];
            try
            {
                while (await stream.ReadAsync(buffer, wait.Token) > 0)
                {
                }

                return true;
            }
            catch (IOException)
            {
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }

    [LoopbackAliasFact]
    public async Task NetworkSubscriptionResumesAfterLeaderLoss()
    {
        GrainOperation<long, CounterState>[] operations =
        [
            .. Operations,
            new(6, static (_, _, _) => throw new InvalidOperationException(), Durable: true, Stream: true),
        ];
        await using var cluster = new NetworkCluster(operations: operations, publishesEvents: true, handoff: false);
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        cluster.Kick(0);
        Eventually(cluster.AllLed);

        const long key = 5;
        int partition = cluster.Units[0]!.PartitionOf(key);
        int leader = Enumerable.Range(0, 3).Single(i => cluster.Units[i]!.Replica(partition) is { IsLeader: true });
        int port = int.Parse(cluster.Options(leader).Hosts[leader].Address.Split(':')[1]);
        await using var link = new GrainsPeerLink(Ip(leader), port, ClientCert, TestCertificates.TrustOnly(Ca));
        using var limit = new CancellationTokenSource(ClusterTime.Ms(20_000));
        await using IAsyncEnumerator<ReadOnlyMemory<byte>> first = link.GrainsPeer.Subscribe(cluster.Id, Unit, SubscribeBody(key, 6), limit.Token).GetAsyncEnumerator(limit.Token);
        (await first.MoveNextAsync()).Should().BeTrue();
        GrainWire.ReadResponse(first.Current).Status.Should().Be(CallStatus.Ok);

        static GrainHandler<long, CounterState> Publish(byte value) => (call, _, _) =>
        {
            call.AddEvent(new byte[] { value });
            return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);
        };

        GrainReply reply = await cluster.Units[leader]!.InvokeAsync(new CallRequest<long>(42, key, 1, 0, true), Publish(1), default, limit.Token);
        reply.Status.Should().Be(CallStatus.Ok);
        (await first.MoveNextAsync()).Should().BeTrue();
        StreamItem seen = GrainWire.ReadStreamItem(first.Current);
        seen.Data.ToArray().Should().Equal(1);

        await cluster.StopAsync(leader);
        Eventually(() => Enumerable.Range(0, 3).Any(i => cluster.Units[i]?.Replica(partition) is { IsLeader: true }));
        int successor = Enumerable.Range(0, 3).Single(i => cluster.Units[i]?.Replica(partition) is { IsLeader: true });
        int successorPort = int.Parse(cluster.Options(successor).Hosts[successor].Address.Split(':')[1]);
        await using var nextLink = new GrainsPeerLink(Ip(successor), successorPort, ClientCert, TestCertificates.TrustOnly(Ca));
        IAsyncEnumerator<ReadOnlyMemory<byte>>? resumed = null;
        try
        {
            while (resumed is null)
            {
                IAsyncEnumerator<ReadOnlyMemory<byte>> attempt = nextLink.GrainsPeer.Subscribe(cluster.Id, Unit, SubscribeBody(key, 6, seen.Position, seen.Committed), limit.Token).GetAsyncEnumerator(limit.Token);
                (await attempt.MoveNextAsync()).Should().BeTrue();
                CallStatus status = GrainWire.ReadResponse(attempt.Current).Status;
                if (status == CallStatus.Ok) resumed = attempt;
                else
                {
                    status.Should().BeOneOf(CallStatus.NotLeader, CallStatus.Electing);
                    await attempt.DisposeAsync();
                    await Task.Delay(20, limit.Token);
                }
            }

            reply = await cluster.Units[successor]!.InvokeAsync(new CallRequest<long>(42, key, 2, 1, true), Publish(2), default, limit.Token);
            reply.Status.Should().Be(CallStatus.Ok);
            (await resumed.MoveNextAsync()).Should().BeTrue();
            StreamItem next = GrainWire.ReadStreamItem(resumed.Current);
            next.Kind.Should().Be(StreamItemKind.Event);
            next.Data.ToArray().Should().Equal(2);
            next.Position.Index.Should().BeGreaterThan(seen.Position.Index);
        }
        finally
        {
            if (resumed is not null) await resumed.DisposeAsync();
        }
    }

    [LoopbackAliasFact]
    public async Task RouterSubscriptionResumesBeforeFirstEventAfterLeaderLoss()
    {
        GrainOperation<long, CounterState>[] operations =
        [
            .. Operations,
            new(6, static (_, _, _) => throw new InvalidOperationException(), Durable: true, Stream: true),
        ];
        await using var cluster = new NetworkCluster(operations: operations, publishesEvents: true, handoff: false);
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        cluster.Kick(0);
        Eventually(cluster.AllLed);

        const long key = 5;
        int partition = cluster.Units[0]!.PartitionOf(key);
        int leader = Enumerable.Range(0, 3).Single(i => cluster.Units[i]!.Replica(partition) is { IsLeader: true });
        await using GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions());
        using var limit = new CancellationTokenSource(ClusterTime.Ms(30_000));
        await using var subscription = router.SubscribeAsync(key, 6, null, limit.Token).GetAsyncEnumerator(limit.Token);
        Task<bool> next = subscription.MoveNextAsync().AsTask();
        try
        {
            Eventually(() => router.CachedLeader(partition) == leader);
            await cluster.StopAsync(leader);
            Eventually(() => Enumerable.Range(0, 3).Any(i => cluster.Units[i]?.Replica(partition) is { IsLeader: true }));
            int successor = Enumerable.Range(0, 3).Single(i => cluster.Units[i]?.Replica(partition) is { IsLeader: true });
            Eventually(() => cluster.Units[successor]!.Replica(partition)!.ReadAsync(key, 0).GetAwaiter().GetResult().Reply.Status == CallStatus.Ok);
            GrainReply reply = await cluster.Units[successor]!.InvokeAsync(new CallRequest<long>(42, key, 1, 0, true),
                static (call, _, _) =>
                {
                    call.AddEvent(new byte[] { 1 });
                    return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);
                }, default, limit.Token);
            reply.Status.Should().Be(CallStatus.Ok);
            (await next).Should().BeTrue();
            subscription.Current.Kind.Should().Be(StreamItemKind.Event);
            subscription.Current.Data.ToArray().Should().Equal(1);
        }
        finally
        {
            if (!next.IsCompleted)
            {
                limit.Cancel();
                try { await next; } catch (OperationCanceledException) { }
            }
        }
    }

    [LoopbackAliasFact]
    public async Task RouterResumesRepeatedReplayOverflowsAfterLeaderLoss()
    {
        GrainOperation<long, CounterState>[] operations =
        [
            .. Operations,
            new(6, static (_, _, _) => throw new InvalidOperationException(), Durable: true, Stream: true),
        ];
        await using var cluster = new NetworkCluster(
            partitionOptions: new PartitionOptions { SubscriberBuffer = 2 },
            operations: operations, publishesEvents: true, handoff: false);
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        cluster.Kick(0);
        Eventually(cluster.AllLed);

        const long key = 5;
        int partition = cluster.Units[0]!.PartitionOf(key);
        int leader = Enumerable.Range(0, 3).Single(i => cluster.Units[i]!.Replica(partition) is { IsLeader: true });
        await using GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions());
        using var limit = new CancellationTokenSource(ClusterTime.Ms(30_000));
        await using var subscription = router.SubscribeAsync(key, 6, null, limit.Token).GetAsyncEnumerator(limit.Token);
        Task<bool> next = subscription.MoveNextAsync().AsTask();
        Eventually(() => router.CachedLeader(partition) == leader);

        static GrainHandler<long, CounterState> Publish(byte value) => (call, _, _) =>
        {
            call.AddEvent(new byte[] { value });
            return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);
        };

        (await cluster.Units[leader]!.InvokeAsync(new CallRequest<long>(42, key, 1, 0, true), Publish(1), default, limit.Token)).Status.Should().Be(CallStatus.Ok);
        (await next).Should().BeTrue();
        StreamItem first = subscription.Current;
        first.Data.ToArray().Should().Equal(1);

        await cluster.StopAsync(leader);
        Eventually(() => Enumerable.Range(0, 3).Any(i => cluster.Units[i]?.Replica(partition) is { IsLeader: true }));
        int successor = Enumerable.Range(0, 3).Single(i => cluster.Units[i]?.Replica(partition) is { IsLeader: true });
        Eventually(() => cluster.Units[successor]!.Replica(partition)!.ReadAsync(key, 0).GetAwaiter().GetResult().Reply.Status == CallStatus.Ok);
        for (byte value = 2; value <= 6; value++)
            (await cluster.Units[successor]!.InvokeAsync(new CallRequest<long>(42, key, value, value - 1, true), Publish(value), default, limit.Token)).Status.Should().Be(CallStatus.Ok);

        int port = int.Parse(cluster.Options(successor).Hosts[successor].Address.Split(':')[1]);
        await using (var link = new GrainsPeerLink(Ip(successor), port, ClientCert, TestCertificates.TrustOnly(Ca)))
        await using (var replay = link.GrainsPeer.Subscribe(cluster.Id, Unit, SubscribeBody(key, 6, first.Position, first.Committed), limit.Token).GetAsyncEnumerator(limit.Token))
        {
            (await replay.MoveNextAsync()).Should().BeTrue();
            GrainWire.ReadResponse(replay.Current).Status.Should().Be(CallStatus.Ok);
            (await replay.MoveNextAsync()).Should().BeTrue();
            GrainWire.ReadStreamItem(replay.Current).Data.ToArray().Should().Equal(2);
            (await replay.MoveNextAsync()).Should().BeTrue();
            GrainWire.ReadStreamItem(replay.Current).Data.ToArray().Should().Equal(3);
            (await replay.MoveNextAsync()).Should().BeTrue();
            GrainWire.ReadStreamItem(replay.Current).Kind.Should().Be(StreamItemKind.Overflow);
        }

        for (byte expected = 2; expected <= 6; expected++)
        {
            (await subscription.MoveNextAsync()).Should().BeTrue();
            subscription.Current.Kind.Should().Be(StreamItemKind.Event);
            subscription.Current.Data.ToArray().Should().Equal(expected);
        }
    }

    [LoopbackAliasFact]
    public async Task RouterResumesAfterRealTransportBufferOverflow()
    {
        GrainOperation<long, CounterState>[] operations =
        [
            .. Operations,
            new(6, static (_, _, _) => throw new InvalidOperationException(), Durable: true, Stream: true),
        ];
        await using var cluster = new NetworkCluster(
            partitionOptions: new PartitionOptions { SnapshotMinBytes = 1 << 30 },
            operations: operations, publishesEvents: true, maxSubscriptions: 1);
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        cluster.Kick(0);
        Eventually(cluster.AllLed);

        const long key = 5;
        int partition = cluster.Units[0]!.PartitionOf(key);
        int leader = Enumerable.Range(0, 3).Single(i => cluster.Units[i]!.Replica(partition) is { IsLeader: true });
        int port = int.Parse(cluster.Options(leader).Hosts[leader].Address.Split(':')[1]);
        await using GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions());
        await using var probe = new GrainsPeerLink(Ip(leader), port, ClientCert, TestCertificates.TrustOnly(Ca));
        using var limit = new CancellationTokenSource(ClusterTime.Ms(60_000));
        await using var subscription = router.SubscribeAsync(key, 6, null, limit.Token).GetAsyncEnumerator(limit.Token);
        Task<bool> next = subscription.MoveNextAsync().AsTask();
        Eventually(() => router.CachedLeader(partition) == leader);

        static GrainHandler<long, CounterState> Publish(byte value, int size) => (call, _, _) =>
        {
            byte[] data = new byte[size];
            data[0] = value;
            call.AddEvent(data);
            return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);
        };

        (await cluster.Units[leader]!.InvokeAsync(new CallRequest<long>(42, key, 1, 0, true), Publish(1, 1), default, limit.Token)).Status.Should().Be(CallStatus.Ok);
        (await next).Should().BeTrue();
        subscription.Current.Data.Span[0].Should().Be(1);

        async Task<CallStatus> Admission()
        {
            await using var attempt = probe.GrainsPeer.Subscribe(cluster.Id, Unit, SubscribeBody(key, 6), limit.Token).GetAsyncEnumerator(limit.Token);
            (await attempt.MoveNextAsync()).Should().BeTrue();
            return GrainWire.ReadResponse(attempt.Current).Status;
        }

        (await Admission()).Should().Be(CallStatus.Failed, "the original subscription occupies the only slot");
        for (byte value = 2; value <= 18; value++)
            (await cluster.Units[leader]!.InvokeAsync(new CallRequest<long>(42, key, value, value - 1, true), Publish(value, 1 << 20), default, limit.Token)).Status.Should().Be(CallStatus.Ok);

        CallStatus status;
        while ((status = await Admission()) != CallStatus.Ok)
        {
            status.Should().Be(CallStatus.Failed);
            await Task.Delay(20, limit.Token);
        }
        cluster.Units[leader]!.Replica(partition)!.IsLeader.Should().BeTrue();

        for (byte expected = 2; expected <= 18; expected++)
        {
            (await subscription.MoveNextAsync()).Should().BeTrue();
            subscription.Current.Kind.Should().Be(StreamItemKind.Event);
            subscription.Current.Data.Length.Should().Be(1 << 20);
            subscription.Current.Data.Span[0].Should().Be(expected);
        }
    }

    [LoopbackAliasFact]
    public async Task RouterSubscriptionResumesAutomaticallyAfterLeaderLoss()
    {
        GrainOperation<long, CounterState>[] operations =
        [
            .. Operations,
            new(6, static (_, _, _) => throw new InvalidOperationException(), Durable: true, Stream: true),
        ];
        await using var cluster = new NetworkCluster(operations: operations, publishesEvents: true, handoff: false);
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        cluster.Kick(0);
        Eventually(cluster.AllLed);

        const long key = 5;
        int partition = cluster.Units[0]!.PartitionOf(key);
        int leader = Enumerable.Range(0, 3).Single(i => cluster.Units[i]!.Replica(partition) is { IsLeader: true });
        await using GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions());
        using var limit = new CancellationTokenSource(ClusterTime.Ms(30_000));
        await using var subscription = router.SubscribeAsync(key, 6, null, limit.Token).GetAsyncEnumerator(limit.Token);
        Task<bool> next = subscription.MoveNextAsync().AsTask();
        Eventually(() => router.CachedLeader(partition) == leader);

        static GrainHandler<long, CounterState> Publish(byte value) => (call, _, _) =>
        {
            call.AddEvent(new byte[] { value });
            return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);
        };

        (await cluster.Units[leader]!.InvokeAsync(new CallRequest<long>(42, key, 1, 0, true), Publish(1), default, limit.Token)).Status.Should().Be(CallStatus.Ok);
        (await next).Should().BeTrue();
        subscription.Current.Data.ToArray().Should().Equal(1);
        next = subscription.MoveNextAsync().AsTask();

        await cluster.StopAsync(leader);
        Eventually(() => Enumerable.Range(0, 3).Any(i => cluster.Units[i]?.Replica(partition) is { IsLeader: true }));
        int successor = Enumerable.Range(0, 3).Single(i => cluster.Units[i]?.Replica(partition) is { IsLeader: true });
        Eventually(() => cluster.Units[successor]!.Replica(partition)!.ReadAsync(key, 0).GetAwaiter().GetResult().Reply.Status == CallStatus.Ok);
        (await cluster.Units[successor]!.InvokeAsync(new CallRequest<long>(42, key, 2, 1, true), Publish(2), default, limit.Token)).Status.Should().Be(CallStatus.Ok);
        (await next).Should().BeTrue();
        subscription.Current.Kind.Should().Be(StreamItemKind.Event);
        subscription.Current.Data.ToArray().Should().Equal(2);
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

    // El puerto de pares negocia TLS 1.3 cuando los dos extremos lo tienen y sigue aceptando un par con solo 1.2 (Windows 10, Server 2019).
    [LoopbackAliasFact]
    public async Task PeerPortNegotiatesTls13AndStillAcceptsTls12()
    {
        await using var cluster = new NetworkCluster();
        await cluster.StartAsync(0);
        int port = int.Parse(cluster.Options(0).Hosts[0].Address.Split(':')[1]);

        foreach (var (offered, expected) in new[] { (SslProtocols.Tls12 | SslProtocols.Tls13, SslProtocols.Tls13), (SslProtocols.Tls12, SslProtocols.Tls12) })
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Parse(Ip(0)), port);
            await using var ssl = new SslStream(tcp.GetStream());
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = Ip(0),
                EnabledSslProtocols = offered,
                ClientCertificates = [HostCerts[1]],
                RemoteCertificateValidationCallback = static (_, _, _, _) => true
            });
            ssl.SslProtocol.Should().Be(expected);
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

    // La huella de genesis (fundadores, zonas, MaxHosts) viaja en lugar del epoch: otro cluster se descarta; el mismo con otro epoch se
    // atiende (P4: una lista nueva se aplica host a host).
    [LoopbackAliasFact]
    public async Task FrameFromAnotherClusterIsDropped()
    {
        await using var cluster = new NetworkCluster();
        GrainsNode node = await cluster.StartAsync(0);

        await using (var foreign = new LslRaftTransport(cluster.Topology(epoch: 1, capacity: 4), 1, HostCerts[1], Ca))
        {
            foreign.Bind(1, static (_, _) => { });
            await foreign.SendAsync(0, PreVote(2, 1), default);
            Eventually(() => node.EpochMismatchFrames == 1);
        }

        cluster.Units[0]!.LiveReplicas.Should().Be(0);

        await using (var newer = new LslRaftTransport(cluster.Topology(epoch: 2), 1, HostCerts[1], Ca))
        {
            newer.Bind(1, static (_, _) => { });
            await newer.SendAsync(0, PreVote(2, 1), default);
            Eventually(() => cluster.Units[0]!.LiveReplicas == 1);
        }

        node.EpochMismatchFrames.Should().Be(1);

        // Un cliente de otro cluster se rechaza: su llamada nunca se sirve.
        await using GrainsClient client = GrainsClient.Create(cluster.Options(null, capacity: 4), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions { AttemptTimeoutMs = 300 });
        using var abandon = new CancellationTokenSource();
        Task<ReadOnlyMemory<byte>> call = router.CallAsync(1, false, Args(0, 1), abandon.Token).AsTask();
        Eventually(() => node.RejectedCalls > 0);
        abandon.Cancel();
        Func<Task> abandoned = () => call;
        await abandoned.Should().ThrowAsync<OperationCanceledException>();
    }

    // P4 por red (TCP + TLS mutuo): un host anadido toma particiones y uno quitado las suelta y se para, sin perder ni repetir escrituras:
    // por clave, cada [Durable] Add(1) devuelve exactamente la cuenta anterior + 1.
    [LoopbackAliasFact]
    public async Task HostsJoinAndLeaveOverTheNetwork()
    {
        await using var cluster = new NetworkCluster(maxHosts: 4);
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        await using GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, cluster.Partitions, 3, new GrainRouterOptions());

        long[] keys = [.. Enumerable.Range(1, 16).Select(i => (long)i)];
        var counts = new long[keys.Length];
        using var stop = new CancellationTokenSource();
        Task[] loops = [.. keys.Select((key, k) => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                long value = Decode(await router.CallAsync(key, true, Args(1, 1), default));
                value.Should().Be(Volatile.Read(ref counts[k]) + 1, $"key {key}: each [Durable] add applies exactly once");
                Volatile.Write(ref counts[k], value);
            }
        }))];
        Eventually(() => counts.All(c => Volatile.Read(ref c) > 0), 30_000);

        await cluster.GrowAsync(client);
        Eventually(() => Enumerable.Range(0, cluster.Partitions).Any(p =>
            cluster.Units.Any(u => u?.Replica(p) is { IsLeader: true } r && r.Configuration.IsVoter(4) && r.Configuration.Learners.Count == 0)), 30_000);

        cluster.Remove(0, client);
        Eventually(() => cluster.Nodes[0]!.LiveReplicas == 0, 30_000);
        await cluster.StopAsync(0);

        long[] before = [.. counts];
        Eventually(() => Enumerable.Range(0, keys.Length).All(k => Volatile.Read(ref counts[k]) > before[k]), 30_000);
        stop.Cancel();
        await Task.WhenAll(loops);
        cluster.Nodes.Where(n => n is not null).Sum(n => n!.EpochMismatchFrames).Should().Be(0);
    }
    // P4: lo que fija la configuracion de arranque (genesis, y particiones y replicas de cada unidad) no cambia entre arranques del host:
    // con otro valor calcularia otros votantes de arranque.
    [Fact]
    public async Task HostRefusesToStartWithAnotherGenesis()
    {
        using var dir = new TestDirectory();
        int[] ports = [FreePort(Ip(0)), 1001, 1002];
        async Task StartAsync(int partitions, int? maxHosts = null)
        {
            var options = new GrainsOptions
            {
                Self = 0, StatePath = dir.File, MaxHosts = maxHosts, HandoffTimeoutMs = 0,
                Hosts = [.. Enumerable.Range(0, 3).Select(i => new GrainsHostEntry { Address = $"{Ip(i)}:{ports[i]}" })],
            };
            await using GrainsNode node = GrainsNode.Create(options, HostCerts[0], Ca, ClusterTestKit.Raft);
            node.AddUnit<long, LongCodec, CounterState, CounterCodec>(Unit, new GrainUnitOptions { Partitions = partitions, Replicas = 3 }, new PartitionOptions(), Operations);
            await node.StartAsync();
        }

        await StartAsync(4);
        await StartAsync(4);
        Func<Task> otherPartitions = () => StartAsync(8), otherCapacity = () => StartAsync(4, maxHosts: 4);
        await otherPartitions.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unit*");
        await otherCapacity.Should().ThrowAsync<InvalidOperationException>().WithMessage("*genesis*");
    }

    // Un StatePath escrito por otro formato de grains (cable y log) no se lee: el host no arranca y lo dice, en vez de malinterpretar su log.
    // Sin linea de formato, el de antes de versionarlo (0).
    [LoopbackAliasFact]
    public async Task HostRefusesAStatePathFromAnotherFormat()
    {
        using var dir = new TestDirectory();
        int[] ports = [FreePort(Ip(0)), 1001, 1002];
        async Task StartAsync()
        {
            var options = new GrainsOptions
            {
                Self = 0, StatePath = dir.File, HandoffTimeoutMs = 0,
                Hosts = [.. Enumerable.Range(0, 3).Select(i => new GrainsHostEntry { Address = $"{Ip(i)}:{ports[i]}" })],
            };
            await using GrainsNode node = GrainsNode.Create(options, HostCerts[0], Ca, ClusterTestKit.Raft);
            node.AddUnit<long, LongCodec, CounterState, CounterCodec>(Unit, new GrainUnitOptions { Partitions = 4, Replicas = 3 }, new PartitionOptions(), Operations);
            await node.StartAsync();
        }

        await StartAsync();
        string genesis = dir.File + ".genesis";
        File.ReadAllLines(genesis).Should().Contain($"format {GrainTopology.FormatVersion}");

        File.WriteAllLines(genesis, File.ReadAllLines(genesis).Where(line => !line.StartsWith("format ", StringComparison.Ordinal)));
        Func<Task> legacy = StartAsync;
        await legacy.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*format 0*format {GrainTopology.FormatVersion}*");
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
        // (uno abierto por emisor, hosts 0 y 2). La conexion siguiente al tercer plazo se abre de forma asincrona: se espera, no se lee ya.
        Eventually(() => node.PeerStats(1).Timeouts >= 3, 20_000);
        Eventually(() => stuck.Accepted >= 4);
        Eventually(() => stuck.Open <= 2);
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

    // Preparacion del pentest: un certificado de la CA del cluster fuera de su validez (caducado o aun no valido) no pasa el handshake.
    [LoopbackAliasFact]
    public async Task ExpiredOrNotYetValidCertificatesAreRejected()
    {
        await using var cluster = new NetworkCluster();
        GrainsNode node = await cluster.StartAsync(0);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 expired = TestCertificates.CreateLeafValid(Ca, "host-1", now.AddHours(-20), now.AddHours(-1), Ip(1));
        using X509Certificate2 early = TestCertificates.CreateLeafValid(Ca, "host-1", now.AddDays(1), now.AddDays(3), Ip(1));

        foreach (X509Certificate2 certificate in new[] { expired, early })
        {
            await using var sender = new LslRaftTransport(cluster.Topology(epoch: 1), 1, certificate, Ca);
            sender.Bind(1, static (_, _) => { });
            await sender.SendAsync(0, PreVote(2, 1), default);
            Eventually(() => sender.Stats(0).Failed >= 1);
            sender.Stats(0).Sent.Should().Be(0, certificate.NotAfter < now.UtcDateTime ? "an expired certificate" : "a certificate not valid yet");
        }

        node.UnidentifiedFrames.Should().Be(0);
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

    // PG-1: con 4 Deliver en vuelo por par los lotes pueden llegar desordenados (Raft lo tolera): 10.000 llamadas durables dejan en los tres
    // hosts el mismo indice aplicado por particion, el mismo termino en ese indice (log igual hasta el) y el mismo snapshot y estado de cada clave.
    [LoopbackAliasFact]
    public async Task APeerWindowKeepsTheLogIdentical()
    {
        const int keys = 50, calls = 200;
        await using var cluster = new NetworkCluster(peerWindow: 4);
        foreach (int bad in new[] { 0, GrainsOptions.MaxPeerWindow + 1 })
        {
            GrainsOptions options = cluster.Options(0);
            options.PeerWindow = bad;
            FluentActions.Invoking(() => GrainsNode.Create(options, HostCerts[0], Ca)).Should().Throw<ArgumentException>().WithMessage("*PeerWindow*");
        }

        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        await using GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, cluster.Partitions, 3, new GrainRouterOptions());

        await Task.WhenAll(Enumerable.Range(1, keys).Select(async key =>
        {
            for (int i = 1; i <= calls; i++) BinaryPrimitives.ReadInt64LittleEndian((await router.CallAsync(key, true, Args(1, 1), default)).Span).Should().Be(i);
        }));

        Eventually(() => Enumerable.Range(0, cluster.Partitions).All(p => cluster.Units.Select(u => u!.Replica(p)?.AppliedIndex ?? -1).Distinct().Count() == 1), 30_000);
        for (int p = 0; p < cluster.Partitions; p++)
        {
            var replicas = cluster.Units.Select(u => u!.Replica(p)!).ToArray();
            long applied = replicas[0].AppliedIndex;
            foreach (var replica in replicas) replica.RequestSnapshot();
            Eventually(() => replicas.All(r => r.LatestSnapshot?.LastIndex == applied), 10_000);
            var first = replicas[0].LatestSnapshot!;
            foreach (var replica in replicas.Skip(1))
            {
                replica.LatestSnapshot!.LastTerm.Should().Be(first.LastTerm);
                replica.LatestSnapshot.Data.ToArray().Should().Equal(first.Data.ToArray());
            }
        }

        for (long key = 1; key <= keys; key++)
        {
            int partition = cluster.Units[0]!.PartitionOf(key);
            foreach (var unit in cluster.Units)
            {
                long value = await unit!.Replica(partition)!.ReadStateAsync(s => s.TryGetState(key, out ReadOnlyMemory<byte> state) ? BinaryPrimitives.ReadInt64LittleEndian(state.Span) : -1);
                value.Should().Be(calls);
            }
        }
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
            // De vuelta = cada replica sigue a un lider en esta encarnacion. Con LocalLog ya vota al arrancar; los pares reconectan en su
            // siguiente envio (un connect a un host aun caido falla en el acto, SendToAStoppedPeerFailsAtOnce).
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

    // Windows reintenta ~2 s un SYN rechazado: un envio a un par parado debe fallar ya y no retener su cola (un solo Deliver en vuelo)
    // hasta ConnectTimeoutMs, o un host que vuelve de un reinicio no recibe nada de ese par hasta que vence el connect empezado mientras
    // estaba caido (reinicio rodante: un lider recien transferido a el esperaba asi ~300 ms el ack del tercer host).
    [LoopbackAliasFact]
    public async Task SendToAStoppedPeerFailsAtOnce()
    {
        var topology = new GrainTopology(1, [new GrainHostInfo($"{Ip(0)}:{FreePort(Ip(0))}", null), new GrainHostInfo($"{Ip(1)}:{FreePort(Ip(1))}", null)]);
        await using var transport = new LslRaftTransport(topology, 0, HostCerts[0], Ca, connectTimeoutMs: 5_000);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await transport.SendAsync(1, new byte[] { 1 }, default);
        while (transport.Stats(1) is { Failed: 0 } && watch.ElapsedMilliseconds < 10_000) await Task.Delay(5);

        transport.Stats(1).Should().Match<PeerSendStats>(s => s.Failed == 1 && s.Timeouts == 0);
        watch.ElapsedMilliseconds.Should().BeLessThan(500, "a refused connect fails at once instead of holding the peer's queue");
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

    // P4d: los lideres suben sus snapshots; un cluster con todo el estado perdido (directorios nuevos) arranca desde ellos. Con Memory, ademas,
    // un reinicio completo pierde el estado: la restauracion es la unica forma de recuperarlo.
    [LoopbackAliasFact]
    public Task ExportedSnapshotsRestoreAWipedLocalLogCluster() => RestoresAWipedCluster(GrainDurability.LocalLog);

    [LoopbackAliasFact]
    public Task ExportedSnapshotsRestoreAWipedMemoryCluster() => RestoresAWipedCluster(GrainDurability.Memory);

    static async Task RestoresAWipedCluster(GrainDurability durability)
    {
        // Pocas claves: quedan particiones sin datos (ni snapshot) que tras restaurar deben arrancar vacias y votar.
        const int keys = 4;
        var storage = new MemoryGrainStorage();
        // Umbrales por defecto (1024 entradas): con pocas escrituras solo hay snapshot porque la exportacion lo pide.
        await using var cluster = new NetworkCluster(durability: durability);
        cluster.BeforeStart = node =>
        {
            node.ExportSnapshotsTo(storage, TimeSpan.FromMilliseconds(20));
            return Task.CompletedTask;
        };
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        int[] used = [.. Enumerable.Range(0, keys).Select(k => cluster.Units[0]!.PartitionOf(k)).Distinct()];

        await using (GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca))
        await using (GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions()))
        {
            for (long key = 0; key < keys; key++)
            {
                for (int n = 0; n <= key % 3; n++) await router.CallAsync(key, true, Args(1, 1), default);
            }

            // Las respuestas [Durable] llegan con lo aplicado en el lider: el almacen tiene todas las escrituras cuando cubre su indice aplicado.
            foreach (int p in used)
            {
                var leader = cluster.Units.Select(u => u!.Replica(p)).Single(r => r is { IsLeader: true })!;
                Eventually(() => leader.AppliedIndex > 0 && StoredIndex(storage, cluster.Id, p) >= leader.AppliedIndex, 10_000);
            }
        }

        for (int i = 0; i < 3; i++) await cluster.StopAsync(i);
        for (int i = 0; i < 3; i++) cluster.Wipe(i);

        // Restaurar exige ExistingCluster (un host vaciado sin restaurar vuelve como aprendiz).
        cluster.BeforeStart = node => node.RestoreSnapshotsAsync(storage);
        await FluentActions.Awaiting(() => cluster.StartAsync(0)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*ExistingCluster*");
        cluster.Wipe(0);
        cluster.Existing = true;
        var restored = new List<int>();
        cluster.BeforeStart = async node => restored.Add(await node.RestoreSnapshotsAsync(storage));
        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        restored.Should().HaveCount(3).And.AllSatisfy(n => n.Should().BeGreaterThanOrEqualTo(used.Length));
        for (int i = 0; i < 3; i++)
        {
            foreach (int p in used) cluster.Units[i]!.Replica(p).Should().NotBeNull().And.Match<PartitionReplica<long, LongCodec, CounterState, CounterCodec>>(r => !r.Recovering);
        }

        Eventually(() => used.All(p => cluster.Units.Any(u => u!.Replica(p) is { IsLeader: true })), 30_000);
        await using (GrainsClient again = GrainsClient.Create(cluster.Options(null), ClientCert, Ca))
        await using (GrainRouter<long, LongCodec> reader = again.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions()))
        {
            for (long key = 0; key < keys; key++)
            {
                ReadOnlyMemory<byte> value = await reader.CallAsync(key, true, Args(1, 0), default);
                BinaryPrimitives.ReadInt64LittleEndian(value.Span).Should().Be(key % 3 + 1, $"key {key}");
            }

            long empty = Enumerable.Range(0, 1000).First(k => !used.Contains(cluster.Units[0]!.PartitionOf(k)));
            BinaryPrimitives.ReadInt64LittleEndian((await reader.CallAsync(empty, true, Args(1, 5), default)).Span).Should().Be(5, "a partition without a snapshot starts empty and elects a leader");
        }

        // Solo sobre un estado vacio: un host con estado no se restaura (y arranca sin tocar nada).
        await cluster.StopAsync(0);
        cluster.BeforeStart = node => node.RestoreSnapshotsAsync(storage);
        await FluentActions.Awaiting(() => cluster.StartAsync(0)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*empty*");

        // Un registro de otro cluster (o alterado) se rechaza antes de escribir nada.
        cluster.Wipe(0);
        byte[] key0 = ExternalSnapshots.Key(cluster.Id, Unit, used[0]);
        byte[] tampered = (await storage.ReadAsync(ExternalSnapshots.StorageUnit, key0)).State!;
        tampered[1] ^= 1;
        await storage.WriteAsync(ExternalSnapshots.StorageUnit, key0, tampered, (await storage.ReadAsync(ExternalSnapshots.StorageUnit, key0)).Etag);
        await FluentActions.Awaiting(() => cluster.StartAsync(0)).Should().ThrowAsync<InvalidDataException>();
    }

    // P4d: la subida nunca sustituye un snapshot mas nuevo del almacen (un lider depuesto con uno viejo); uno mas viejo, de otro cluster o
    // mal formado, si.
    [Fact]
    public async Task ExportNeverReplacesANewerStoredSnapshot()
    {
        var storage = new MemoryGrainStorage();
        RaftSnapshot Snapshot(long index) => new(index, 1, new RaftConfig(1, [1, 2, 3]).Encode());

        (await ExternalSnapshots.ExportAsync(storage, 7, Unit, 0, Snapshot(10))).Should().Be(10);
        (await ExternalSnapshots.ExportAsync(storage, 7, Unit, 0, Snapshot(5))).Should().Be(10);
        StoredIndex(storage, 7, 0).Should().Be(10);
        (await ExternalSnapshots.ExportAsync(storage, 7, Unit, 0, Snapshot(12))).Should().Be(12);
        StoredIndex(storage, 7, 0).Should().Be(12);

        await storage.WriteAsync(ExternalSnapshots.StorageUnit, ExternalSnapshots.Key(7, Unit, 1), new byte[] { 9, 9, 9 }, null);
        (await ExternalSnapshots.ExportAsync(storage, 7, Unit, 1, Snapshot(3))).Should().Be(3);
        StoredIndex(storage, 7, 1).Should().Be(3);
    }
    static long StoredIndex(MemoryGrainStorage storage, long cluster, int partition) =>
        storage.ReadAsync(ExternalSnapshots.StorageUnit, ExternalSnapshots.Key(cluster, Unit, partition)).AsTask().Result.State is { Length: >= 25 } blob
            ? BinaryPrimitives.ReadInt64LittleEndian(blob.AsSpan(9)) : 0;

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

    // Listo para produccion, prueba 6: metricas (System.Diagnostics.Metrics, observables: sin coste si nadie escucha), salud y logs. Cada nodo y
    // cada cliente informa con su cluster y su indice; una particion muerta deja el host Degraded; parado, Unhealthy y fuera de las metricas.
    // Con logger, el nodo escribe su arranque y, cada segundo, lo que cambio en sus contadores de problemas; el cliente, sus conexiones perdidas.
    [LoopbackAliasFact]
    public async Task MetricsHealthAndLogsReportNodesAndClients()
    {
        var logs = new CapturingLogger();
        await using var cluster = new NetworkCluster { Logger = i => logs.For("host" + i) };
        GrainsNode early = GrainsNode.Create(cluster.Options(0), HostCerts[0], Ca);
        early.CheckHealth().Status.Should().Be(GrainsHealthStatus.Unhealthy, "a node that has not started serves nothing");
        await early.DisposeAsync();

        for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
        cluster.Kick(0);
        Eventually(cluster.AllLed);
        string id = ((ulong)cluster.Id).ToString("x16");
        cluster.Nodes.Should().AllSatisfy(n => n!.CheckHealth().Status.Should().Be(GrainsHealthStatus.Healthy));
        logs.Entries.Should().Contain(e => e.Source == "host0" && e.Level == LogLevel.Information && e.Message.Contains("started"));

        Dictionary<(string Name, string? Host), long> Measure()
        {
            var values = new Dictionary<(string, string?), long>();
            using var listener = new System.Diagnostics.Metrics.MeterListener
            {
                InstrumentPublished = (instrument, l) => { if (instrument.Meter.Name == GrainsMetrics.MeterName) l.EnableMeasurementEvents(instrument); },
            };
            void Record(System.Diagnostics.Metrics.Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
            {
                string? cluster = null, host = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "lsl.grains.cluster") cluster = (string?)tag.Value;
                    else if (tag.Key is "lsl.grains.host" or "lsl.grains.client") host = tag.Key[11..] + tag.Value;
                }

                if (cluster != id) return;
                (string, string?) key = (instrument.Name, host);
                values[key] = values.GetValueOrDefault(key) + value;
            }

            listener.SetMeasurementEventCallback<int>((i, v, t, _) => Record(i, v, t));
            listener.SetMeasurementEventCallback<long>((i, v, t, _) => Record(i, v, t));
            listener.Start();
            listener.RecordObservableInstruments();
            return values;
        }

        var led = Measure();
        Enumerable.Range(0, 3).Sum(i => led.GetValueOrDefault(("lsl.grains.partitions.led", "host" + i))).Should().Be(Partitions);
        led.GetValueOrDefault(("lsl.grains.host.faulted", "host0")).Should().Be(0);
        led.Should().ContainKey(("lsl.grains.peer.sends", "host0"));

        await using GrainsClient client = GrainsClient.Create(cluster.Options(null), ClientCert, Ca, logs.For("client"));
        await using GrainRouter<long, LongCodec> router = client.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions());
        for (long key = 0; key < 16; key++) await router.CallAsync(key, true, Args(1, 1), default);

        // El lider de la particion de la clave 0 se para: el cliente pierde su conexion y sus routers cambian de lider.
        int partition = cluster.Units[0]!.PartitionOf(0);
        int leader = Enumerable.Range(0, 3).Single(i => cluster.Units[i]!.Replica(partition) is { IsLeader: true });
        await cluster.StopAsync(leader);
        await router.CallAsync(0, true, Args(1, 1), default);
        Eventually(() => client.HostsLost > 0 && client.Failovers > 0);
        var after = Measure();
        after.Keys.Should().NotContain(k => k.Host == "host" + leader, "a stopped node leaves the metrics");
        after.Where(k => k.Key.Name == "lsl.grains.client.failovers").Sum(k => k.Value).Should().Be(client.Failovers);
        after.Where(k => k.Key.Name == "lsl.grains.client.hosts_lost").Sum(k => k.Value).Should().Be(client.HostsLost);

        // Una particion muerta en un host vivo (bucle de fallos de su replica): el host sigue sirviendo el resto, Degraded.
        int alive = Enumerable.Range(0, 3).First(i => i != leader);
        GrainUnit<long, LongCodec, CounterState, CounterCodec> unit = cluster.Units[alive]!;
        for (int i = 0; i <= GrainUnit<long, LongCodec, CounterState, CounterCodec>.MaxRebuildsPerWindow; i++)
        {
            var current = unit.Replica(partition)!;
            current.FaultInjection = () => throw new InvalidOperationException("injected");
            _ = unit.InvokeAsync(new CallRequest<long>(98, 0, i + 1, 0, false), Operations[0].Handler, Encode(0), default).AsTask();
            Eventually(() => !ReferenceEquals(unit.Replica(partition), current));
        }

        unit.IsDead(partition).Should().BeTrue();
        cluster.Nodes[alive]!.CheckHealth().Should().Match<GrainsHealth>(h => h.Status == GrainsHealthStatus.Degraded && h.Description.Contains("dead"));
        Measure().GetValueOrDefault(("lsl.grains.partitions.dead", "host" + alive)).Should().Be(1);
        Measure().GetValueOrDefault(("lsl.grains.replica.rebuilds", "host" + alive)).Should().BeGreaterThan(0);
        Eventually(() => logs.Entries.Any(e => e.Source == "host" + alive && e.Level == LogLevel.Error && e.Message.Contains("dead")), 5_000);
        // Mismo tick que el de la particion muerta, pero escrito despues: esperarlo tambien.
        Eventually(() => logs.Entries.Any(e => e.Source == "host" + alive && e.Level == LogLevel.Warning && e.Message.Contains("rebuil")), 5_000);
        Eventually(() => logs.Entries.Any(e => e.Source == "client" && e.Level == LogLevel.Warning && e.Message.Contains("lost")), 5_000);

        GrainsNode stopped = cluster.Nodes[alive]!;
        await cluster.StopAsync(alive);
        stopped.CheckHealth().Status.Should().Be(GrainsHealthStatus.Unhealthy);
    }

    // Rotacion de la CA del cluster sin parar: a mitad de la rotacion, dos hosts con certificados de la CA vieja, uno y el cliente con los de la
    // nueva, y todos confian en las dos. Parado un host viejo, el viejo y el nuevo que quedan forman mayoria entre ellos y el cliente llama.
    // Sin la CA nueva en la confianza de los viejos, sus tramas se descartan: no hay mayoria.
    [LoopbackAliasFact]
    public async Task ClusterCaRotatesWithoutDowntime()
    {
        using X509Certificate2 next = TestCertificates.CreateAuthority("CN=Grains Next CA");
        X509Certificate2 host2 = TestCertificates.CreateLeaf(next, "host-2", Ip(2)), client = TestCertificates.CreateClient(next, "client", "grains-client");

        await using (var cluster = new NetworkCluster(handoff: false) { Certificate = i => i == 2 ? host2 : null, OtherCas = [next] })
        {
            for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
            await cluster.StopAsync(0);
            await using GrainsClient grains = GrainsClient.Create(cluster.Options(null), client, Ca, otherClusterCas: [next]);
            await using GrainRouter<long, LongCodec> router = grains.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions());
            using var timeout = new CancellationTokenSource(30_000);
            for (long key = 0; key < 16; key++) await router.CallAsync(key, true, Args(1, 1), timeout.Token);
        }

        // Cada particion tiene los tres hosts de votantes: parado el 0, un [Durable] necesita que el 1 y el 2 se acepten.
        await using (var cluster = new NetworkCluster(handoff: false) { Certificate = i => i == 2 ? host2 : null })
        {
            for (int i = 0; i < 3; i++) await cluster.StartAsync(i);
            await cluster.StopAsync(0);
            await using GrainsClient grains = GrainsClient.Create(cluster.Options(null), ClientCert, Ca);
            await using GrainRouter<long, LongCodec> router = grains.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions());
            using var timeout = new CancellationTokenSource(5_000);
            await FluentActions.Awaiting(() => router.CallAsync(0, true, Args(1, 1), timeout.Token).AsTask())
                .Should().ThrowAsync<OperationCanceledException>("hosts that trust only the old CA drop a host certified by the new one");
        }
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

    /// <summary>Logger que guarda cada entrada con su origen (host o cliente), para comprobar que se escribio.</summary>
    sealed class CapturingLogger
    {
        readonly System.Collections.Concurrent.ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyCollection<LogEntry> Entries => _entries;

        public ILogger For(string source) => new Logger(this, source);

        sealed class Logger(CapturingLogger owner, string source) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner._entries.Enqueue(new LogEntry(source, logLevel, formatter(state, exception)));
        }
    }

    readonly record struct LogEntry(string Source, LogLevel Level, string Message);

    /// <summary>Tres hosts (127.0.0.1-3, puertos libres) con su archivo de estado; arranca los pedidos y libera todo al final.</summary>
    sealed class NetworkCluster(int? port1 = null, int partitions = Partitions, PartitionOptions? partitionOptions = null,
        int connectTimeoutMs = GrainsOptions.DefaultConnectTimeoutMs, bool handoff = true,
        GrainOperation<long, CounterState>[]? operations = null, bool publishesEvents = false, int maxSubscriptions = 10_000, int? maxHosts = null, GrainDurability durability = GrainDurability.LocalLog,
        int peerWindow = 1) : IAsyncDisposable
    {
        readonly int[] _ports = [FreePort(Ip(0)), port1 ?? FreePort(Ip(1)), FreePort(Ip(2)), FreePort(Ip(3))];
        readonly TestDirectory[] _dirs = [new(), new(), new(), new()];

        // P4: lista vigente (hosts y quitados) y su epoch; Grow/Remove la cambian y la aplican a los nodos vivos.
        int _hosts = 3;
        long _epoch = 1;
        readonly HashSet<int> _removed = new();

        public GrainsNode?[] Nodes { get; } = new GrainsNode?[maxHosts ?? 3];

        public GrainUnit<long, LongCodec, CounterState, CounterCodec>?[] Units { get; } = new GrainUnit<long, LongCodec, CounterState, CounterCodec>?[maxHosts ?? 3];

        // capacity: MaxHosts (forma parte de la genesis: otro valor es otro cluster). Sin epoch: la lista vigente.
        public GrainsOptions Options(int? self, long? epoch = null, int? capacity = null) => new()
        {
            Epoch = epoch ?? _epoch,
            MaxHosts = capacity ?? maxHosts,
            Founders = maxHosts is null ? null : 3,
            Self = self,
            StatePath = self is int i ? _dirs[i].File : null,
            ConnectTimeoutMs = connectTimeoutMs,
            PeerWindow = peerWindow,
            MaxSubscriptions = maxSubscriptions,
            ExistingCluster = Existing,
            // Sin handoff, parar un host es una caida para el cluster.
            HandoffTimeoutMs = handoff ? new GrainsOptions().HandoffTimeoutMs : 0,
            Hosts = [.. Enumerable.Range(0, _hosts).Select(i => new GrainsHostEntry { Address = $"{Ip(i)}:{_ports[i]}", Removed = _removed.Contains(i) })],
        };

        // P4: anade el host 3 (lo arranca con la lista nueva) y la aplica a los demas y al cliente.
        public async Task GrowAsync(GrainsClient client)
        {
            _hosts = 4;
            _epoch++;
            ApplyToAll(client);
            await StartAsync(3);
        }

        // P4: quita el host i de la lista en todos (el sigue sirviendo hasta que sus replicas salen).
        public void Remove(int i, GrainsClient client)
        {
            _removed.Add(i);
            _epoch++;
            ApplyToAll(client);
        }

        void ApplyToAll(GrainsClient client)
        {
            for (int i = 0; i < Nodes.Length; i++) Nodes[i]?.ApplyTopology(Options(i));
            client.ApplyTopology(Options(null));
        }

        // Huella de genesis del cluster: va en el campo epoch de tramas y llamadas (P4).
        public long Id => (long)new GrainTopology(1, [.. Enumerable.Range(0, 3).Select(i => new GrainHostInfo($"{Ip(i)}:{_ports[i]}", null))],
            maxHosts is null ? null : 3, maxHosts).Genesis;

        public GrainTopology Topology(long epoch, int? capacity = null) =>
            new(epoch, [.. Enumerable.Range(0, 3).Select(i => new GrainHostInfo($"{Ip(i)}:{_ports[i]}", null))], capacity: capacity);

        public async Task<GrainsNode> StartAsync(int i)
        {
            GrainsNode node = GrainsNode.Create(Options(i), Certificate?.Invoke(i) ?? HostCerts[i], Ca, ClusterTestKit.Raft, new GrainsHostOptions { TickIntervalMs = ClusterTestKit.TickIntervalMs },
                Logger?.Invoke(i), OtherCas);
            Units[i] = node.AddUnit<long, LongCodec, CounterState, CounterCodec>(Unit, new GrainUnitOptions { Partitions = partitions, Replicas = 3, PublishesEvents = publishesEvents, Durability = durability }, partitionOptions ?? new PartitionOptions(), operations ?? Operations);
            try
            {
                if (BeforeStart is not null) await BeforeStart(node);
                await node.StartAsync();
            }
            catch
            {
                Units[i] = null;
                await node.DisposeAsync();
                throw;
            }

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

        public int Partitions => partitions;

        // P4: el cluster ya arranco (GrainsOptions.ExistingCluster) en los hosts que se arranquen despues.
        public bool Existing { get; set; }

        // P4d: entre AddUnit y StartAsync de cada host (exportar o restaurar snapshots).
        public Func<GrainsNode, Task>? BeforeStart { get; set; }

        // Logger de cada host (por indice), o null.
        public Func<int, ILogger?>? Logger { get; set; }

        // Rotacion de la CA: certificado de cada host (por indice; null = el de la CA de la prueba) y CAs de confianza ademas de esa.
        public Func<int, X509Certificate2?>? Certificate { get; set; }

        public X509Certificate2[]? OtherCas { get; set; }

        // P4d: un host parado pierde todo su estado (directorio nuevo).
        public void Wipe(int i)
        {
            _dirs[i].Dispose();
            _dirs[i] = new TestDirectory();
        }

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
