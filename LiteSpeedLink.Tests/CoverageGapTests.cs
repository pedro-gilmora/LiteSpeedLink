using FluentAssertions;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Client;
using System.Buffers;
using System.Net;
using System.Reflection;
using System.Runtime.Versioning;
using Xunit;

namespace LiteSpeedLink.Tests;

/// <summary>Tests de items del plan que no tenian cobertura propia.</summary>
public partial class ServersTest
{
    /// <summary>2.4: opId de 4 bytes en little-endian (la API lo trata como long), identico por span y por secuencia (tambien partida).</summary>
    [Fact]
    public void TestFramingOpIdRoundtrip()
    {
        Span<byte> buffer = stackalloc byte[Framing.OpIdSize];
        Framing.WriteOpId(buffer, -0x01020304);

        buffer.Length.Should().Be(4);
        buffer[0].Should().Be(0xFC);
        Framing.ReadOpId(buffer).Should().Be(-0x01020304);

        var bytes = buffer.ToArray();
        var first = new Segment(bytes.AsMemory(0, 3));
        var last = first.Append(bytes.AsMemory(3));

        Framing.ReadOpId(new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length)).Should().Be(-0x01020304);
    }

    /// <summary>3.3: una trama incompleta no se consume.</summary>
    [Fact]
    public void TestFramingIncompleteFrameIsNotConsumed()
    {
        byte[] partial = [10, 0, 0, 0, 1, 2];
        var sequence = new ReadOnlySequence<byte>(partial);

        Framing.TryReadFrame(ref sequence, out _).Should().BeFalse();
        sequence.Length.Should().Be(partial.Length);
    }

    /// <summary>3.1: Dispose no recrea el RpcBuffer.</summary>
    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void TestMemoryDisposeDoesNotResurrect()
    {
        string MmfName = $"Test-{Guid.CreateVersion7()}";

        using var server = Server.StartMemoryServer(MmfName, HandleMemoryRequest, () => { });
        var connection = new MemoryConnection(MmfName, 5000);
        var field = typeof(MemoryConnection).GetField("_rpc", BindingFlags.NonPublic | BindingFlags.Instance)!;

        connection.Dispose();
        field.GetValue(connection).Should().BeNull();

        connection.Get<(int, int, bool), int>(0, (1, 2, false)).Should().Be(3);
        connection.Dispose();
        connection.Dispose();

        field.GetValue(connection).Should().BeNull();
    }

    /// <summary>3.4: una excepcion del handler llega como Failed con el mensaje, sin la traza.</summary>
    [Fact]
    [RequiresPreviewFeatures]
    [SupportedOSPlatform("windows")]
    public async Task TestTcpHandlerFailureReportsMessageOnly()
    {
        const int serverPort = 5006;

        using var server = Server.StartTcpServer(serverPort, (id, ctx, token) => throw new ArgumentException("boom"), () => { }, null, default);

        await using var connection = new DnsEndPoint("localhost", serverPort).AsTcpConnection();

        var act = async () => await connection.GetAsync<int, int>(0, 1);
        var error = (await act.Should().ThrowAsync<InvalidOperationException>()).Which;

        error.Message.Should().Contain("boom").And.NotContain(" at ");

        // La conexion sigue viva tras el fallo.
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    /// <summary>3.4 en memoria: Failed y NotFound son distinguibles.</summary>
    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void TestMemoryHandlerFailureAndNotFound()
    {
        string MmfName = $"Test-{Guid.CreateVersion7()}";

        using var server = Server.StartMemoryServer(MmfName, (op, ctx, token) => op == 0 ? throw new ArgumentException("boom") : ResponseStatus.NotFound, () => { });
        using var connection = new MemoryConnection(MmfName, 5000);

        connection.Invoking(c => c.Get<int, int>(0, 1)).Should().Throw<InvalidOperationException>().WithMessage("*boom*");
        connection.Invoking(c => c.Get<int, int>(1, 1)).Should().Throw<NotImplementedException>();
    }

    /// <summary>5.5: el servidor Memory ya no recibe un timeout muerto; onFinalize se invoca al liberarlo.</summary>
    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void TestMemoryServerDisposeRunsOnFinalize()
    {
        int finalized = 0;
        var server = Server.StartMemoryServer($"Test-{Guid.CreateVersion7()}", (op, ctx, token) => ResponseStatus.NotFound, () => finalized++);

        server.Dispose();
        finalized.Should().Be(1);
    }

    /// <summary>3.7: QUIC con un stream por RPC, muchas llamadas en vuelo sobre una conexion.</summary>
    [Fact]
    [RequiresPreviewFeatures]
    [SupportedOSPlatform("windows")]
    public async Task TestQuicConcurrentRoundtrips()
    {
        const int serverPort = 5007;
        var cert = Constants.GetDevCert();

        await using var server = await Server.StartQuicServerAsync(serverPort, HandleRequestAsync, () => { }, cert, default);
        await using var connection = new DnsEndPoint("localhost", serverPort).AsQuicConnection(cert);

        var results = await Task.WhenAll(Enumerable.Range(0, 100).Select(n => connection.GetAsync<(int, int, bool), int>(0, (n, n, false)).AsTask()));

        results.Should().Equal(Enumerable.Range(0, 100).Select(n => n * 2));
    }

    /// <summary>Pool QUIC: unarias concurrentes multiplexadas en streams reutilizables; modo por-stream (0) sigue valido.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [RequiresPreviewFeatures]
    [SupportedOSPlatform("windows")]
    public async Task TestQuicUnaryStreams(int unaryStreams)
    {
        int serverPort = 5020 + unaryStreams;
        var cert = Constants.GetDevCert();

        await using var server = await Server.StartQuicServerAsync(serverPort, HandleRequestAsync, () => { }, cert, default);
        await using var connection = new DnsEndPoint("localhost", serverPort).AsQuicConnection(cert, unaryStreams);

        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => connection.GetAsync<(int, int, bool), int>(0, (i, i, false)).AsTask()));
        results.Should().Equal(Enumerable.Range(0, 200).Select(i => i * 2));
    }

    /// <summary>5.4: certificado autofirmado utilizable para TLS y estable entre llamadas.</summary>
    [Fact]
    public void TestDevCert()
    {
        using var cert = Constants.GetDevCert();
        using var again = Constants.GetDevCert();

        cert.HasPrivateKey.Should().BeTrue();
        cert.Subject.Should().Be("CN=localhost");
        again.Thumbprint.Should().Be(cert.Thumbprint);
    }

    /// <summary>3.8: por encima del limite por endpoint UDP los datagramas se descartan sin invocar el handler.</summary>
    [WindowsFact("Linux loopback drops datagrams past the default socket buffer (rmem 208 KB): the exact count is not deterministic")]
    [SupportedOSPlatform("windows")]
    public async Task TestUdpInFlightLimit()
    {
        const int serverPort = 5008;
        int invoked = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var server = Server.StartUdpServer(serverPort, async (id, ctx, token) =>
        {
            Interlocked.Increment(ref invoked);
            await gate.Task;
            return await ctx.ReturnAsync(0);
        }, () => { });

        using var client = new System.Net.Sockets.UdpClient();
        client.Connect("127.0.0.1", serverPort);

        var datagram = new byte[Framing.CorrelationIdSize + Framing.OpIdSize];
        for (int i = 0; i < Server.MaxInFlightPerEndpoint + 50; i++)
            await client.SendAsync(datagram);

        await Task.Delay(500);
        gate.SetResult();

        invoked.Should().Be(Server.MaxInFlightPerEndpoint);
    }

    /// <summary>Limites personalizados: UDP descarta por encima de N; TCP nunca supera N en paralelo.</summary>
    [Fact]
    [RequiresPreviewFeatures]
    [SupportedOSPlatform("windows")]
    public async Task TestCustomInFlightLimits()
    {
        const int limit = 4;
        int invoked = 0, current = 0, peak = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var udp = Server.StartUdpServer(5009, async (id, ctx, token) =>
        {
            Interlocked.Increment(ref invoked);
            await gate.Task;
            return await ctx.ReturnAsync(0);
        }, () => { }, default, maxInFlightPerEndpoint: limit);

        using var client = new System.Net.Sockets.UdpClient();
        client.Connect("127.0.0.1", 5009);
        var datagram = new byte[Framing.CorrelationIdSize + Framing.OpIdSize];
        for (int i = 0; i < limit + 10; i++) await client.SendAsync(datagram);

        await Task.Delay(300);
        gate.SetResult();
        invoked.Should().Be(limit);

        using var tcp = Server.StartTcpServer(5010, async (id, ctx, token) =>
        {
            int now = Interlocked.Increment(ref current);
            for (int seen = peak; now > seen && Interlocked.CompareExchange(ref peak, now, seen) != seen; seen = peak) ;
            await Task.Delay(20, token);
            Interlocked.Decrement(ref current);
            return await ctx.ReturnAsync(ctx.Get<int>());
        }, () => { }, null, default, maxInFlightPerConnection: limit);

        await using var connection = new DnsEndPoint("localhost", 5010).AsTcpConnection();
        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(n => connection.GetAsync<int, int>(0, n).AsTask()));

        results.Should().Equal(Enumerable.Range(0, 40));
        peak.Should().BeLessThanOrEqualTo(limit);

        var invalid = () => Server.StartUdpServer(5011, (id, ctx, token) => ctx.NotFoundAsync(), () => { }, default, 0);
        invalid.Should().Throw<ArgumentOutOfRangeException>();
    }

    /// <summary>TCP sobre TLS (SslStream) con el certificado de desarrollo.</summary>
    [Fact]
    public async Task TestTcpTls()
    {
        using var cert = Constants.GetDevCert();
        using var tcp = Server.StartTcpServer(5012, (id, ctx, token) => ctx.ReturnAsync(ctx.Get<int>() * 2), () => { }, cert);

        await using var connection = new DnsEndPoint("localhost", 5012).AsTcpConnection(cert);
        (await connection.GetAsync<int, int>(0, 21)).Should().Be(42);
    }

    /// <summary>
    /// Anti-amplificacion UDP: lo enviado por peticion (en total, aviso incluido) no pasa de N x lo recibido en el cable (cabeceras IP/UDP
    /// incluidas). La respuesta que no cabe no sale; en su lugar va el aviso TooLarge sin cuerpo, cuyo coste se reserva al recibir la peticion.
    /// </summary>
    [Fact]
    public async Task TestUdpAmplificationBudget()
    {
        const int factor = 3, ipv4Udp = 28;
        using var udp = Server.StartUdpServer(5013, (id, ctx, token) => id == 1
            ? ctx.EnumerateAsync(() => Enumerable.Repeat(new byte[9], 100))
            : ctx.ReturnAsync(new string('x', ctx.Get<int>())), () => { }, default, maxAmplification: factor);

        using var client = new System.Net.Sockets.UdpClient();
        client.Connect("127.0.0.1", 5013);

        // Envia la peticion y suma lo recibido en el cable hasta el ultimo datagrama (exito, fin de stream o aviso).
        async Task<ResponseStatus> Reply(byte[] datagram)
        {
            await client.SendAsync(datagram);
            int sent = 0;

            while (true)
            {
                using var cts = new CancellationTokenSource(2000);
                var reply = (await client.ReceiveAsync(cts.Token)).Buffer;
                sent += reply.Length + ipv4Udp;
                sent.Should().BeLessThanOrEqualTo(factor * (datagram.Length + ipv4Udp));

                if ((ResponseStatus)reply[Framing.CorrelationIdSize] is var status && (status is not ResponseStatus.Success || datagram[Framing.CorrelationIdSize] != 1))
                    return status;
            }
        }

        byte[] Unary(int size) => new byte[Framing.CorrelationIdSize + Framing.OpIdSize].Concat(MemoryPack.MemoryPackSerializer.Serialize(size)).ToArray();

        (await Reply(Unary(1))).Should().Be(ResponseStatus.Success);      // respuesta pequena: cabe en el presupuesto
        (await Reply(Unary(1000))).Should().Be(ResponseStatus.TooLarge);  // 1000 caracteres por 16 bytes recibidos: solo el aviso

        // Stream de items de 50 B en el cable sobre 3 x 40: sin reserva saldrian 2 items + el aviso (133 > 120).
        var stream = new byte[Framing.CorrelationIdSize + Framing.OpIdSize];
        stream[Framing.CorrelationIdSize] = 1;
        (await Reply(stream)).Should().Be(ResponseStatus.TooLarge);
    }

    /// <summary>
    /// C1: llamadas emitidas desde un mismo hilo se agrupan en pocos envios aunque cada envio termine en linea (como el de un socket).
    /// Antes, cada llamada hacia su propio envio: 100 llamadas = 100 envios.
    /// </summary>
    [Fact]
    public async Task TestClientBatchesBurstFromOneThread()
    {
        var wire = new SyncSendStream();
        var client = TestChannel.Create(ClientContinuations.Async, wire);

        var calls = new Task<int>[100];
        for (int i = 0; i < calls.Length; i++) calls[i] = client.Call(i).AsTask();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (wire.Frames < calls.Length && DateTime.UtcNow < deadline) await Task.Delay(5);

        wire.Frames.Should().Be(calls.Length);
        wire.Writes.Should().BeLessThanOrEqualTo(10);

        await client.DisposeAsync();
        await Task.WhenAny(Task.WhenAll(calls));
    }

    /// <summary>
    /// C2: con <see cref="ClientContinuations.PerRead"/> las respuestas de una lectura reanudan a sus llamantes fuera del lector: con uno
    /// bloqueado, los demas de esa lectura siguen (un ayudante toma el resto) y la respuesta de una lectura posterior llega (en Inline este
    /// test se colgaria).
    /// </summary>
    [Fact]
    public async Task TestPerReadResumesOneReadOffTheReader()
    {
        var client = TestChannel.Create(ClientContinuations.PerRead);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new int[3];

        async Task<int> Track(int id)
        {
            int value = await client.Call(id).ConfigureAwait(false);
            Volatile.Write(ref resumed[id - 1], 1);
            if (id == 1) release.Task.Wait(TimeSpan.FromSeconds(5));
            return value;
        }

        Task<int>[] batch = [Track(1), Track(2), Track(3)];
        var later = client.Call(4).AsTask();

        await client.Respond(TestChannel.Response(1, 10), TestChannel.Response(2, 20), TestChannel.Response(3, 30));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Enumerable.Range(0, 3).Any(k => Volatile.Read(ref resumed[k]) == 0) && DateTime.UtcNow < deadline) await Task.Delay(5);
        resumed.Should().OnlyContain(r => r == 1);

        await client.Respond(TestChannel.Response(4, 40));
        (await later.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(40);

        release.SetResult();
        (await Task.WhenAll(batch).WaitAsync(TimeSpan.FromSeconds(5))).Should().Equal(10, 20, 30);

        await client.DisposeAsync();
    }

    /// <summary>
    /// C2: en PerRead un llamante que bloquea esperando otra llamada de la misma lectura no la deja sin reanudar (antes: interbloqueo
    /// permanente, ni cancelable, porque la segunda ya estaba reclamada y en cola detras de la primera).
    /// </summary>
    [Fact]
    public async Task TestPerReadCallerWaitingOnAnotherOfTheSameRead()
    {
        var client = TestChannel.Create(ClientContinuations.PerRead);
        Task<int> second = null!;

        // Id 1 (primera de la tanda): su llamante bloquea hasta que se reanude la id 2, que va detras en la misma lectura.
        async Task<int> First()
        {
            int value = await client.Call(1).ConfigureAwait(false);
            return value + (second.Wait(TimeSpan.FromSeconds(5)) ? second.Result : -1000);
        }

        var first = First();
        second = client.Call(2).AsTask();
        await client.Respond(TestChannel.Response(1, 10), TestChannel.Response(2, 20));

        (await first.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(30);

        await client.DisposeAsync();
    }

    /// <summary>
    /// C2: respuestas seguidas de la trama de cierre en la misma lectura: se entregan (no se reintentan como no procesadas). En PerRead se
    /// reclaman en el lector antes de que Retire barra lo pendiente.
    /// </summary>
    [Theory]
    [InlineData(ClientContinuations.Async)]
    [InlineData(ClientContinuations.PerRead)]
    [InlineData(ClientContinuations.Inline)]
    public async Task TestResponsesBeforeTheCloseFrameComplete(ClientContinuations continuations)
    {
        var client = TestChannel.Create(continuations);
        Task<int>[] calls = [client.Call(1).AsTask(), client.Call(2).AsTask()];

        await client.Respond(TestChannel.Response(1, 10), TestChannel.Response(2, 20), TestFrames.Frame(0, []));

        // ForceYielding: en Inline el test (y tras el, xUnit) seguiria en el lector; justo lo que Inline exige que no haga quien llama.
        (await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.ForceYielding)).Should().Equal(10, 20);

        await client.DisposeAsync();
    }

    /// <summary>C2: <c>[ServiceClient(Continuations)]</c> se fija en compilacion; PerRead (por defecto, tambien explicito) no cambia la salida.</summary>
    [Theory]
    [InlineData("", null)]
    [InlineData(", Continuations = ClientContinuations.PerRead", null)]
    [InlineData(", Continuations = ClientContinuations.Async", "Async")]
    [InlineData(", Continuations = ClientContinuations.Inline", "Inline")]
    public void TestContinuationsAreFixedAtCompileTime(string setting, string? emitted)
    {
        var r = GeneratorHarness.Run($$"""
            using SourceCrafter.DependencyInjection.Attributes;
            using SourceCrafter.LiteSpeedLink;

            namespace Probe;

            public interface IContract : IServiceUnit
            {
                int Echo(int value);
            }

            [ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None{{setting}})]
            [ServiceUnit<IContract>]
            [ServiceProvider]
            public sealed partial class Client;
            """, new Dictionary<string, string> { ["build_property.TargetFramework"] = "net10.0-windows" });

        r.Errors.Should().BeEmpty();
        var client = r.Sources.Single(s => s.Key.Contains("Client.client")).Value;

        if (emitted is null) client.Should().NotContain("continuations:");
        else client.Should().Contain(".AsTcpConnection(tls: global::SourceCrafter.LiteSpeedLink.TlsMode.None, check: global::SourceCrafter.LiteSpeedLink.CertificateCheck.Pinned, continuations: global::SourceCrafter.LiteSpeedLink.ClientContinuations." + emitted + ")");
    }

    /// <summary><c>MultiplexedChannel</c> (interno) por reflexion: peticiones a <paramref name="wire"/>, respuestas escritas a mano.</summary>
    private sealed class TestChannel
    {
        private static readonly Type ChannelType = typeof(TcpConnection).Assembly.GetType("SourceCrafter.LiteSpeedLink.Client.MultiplexedChannel", throwOnError: true)!;
        private static readonly MethodInfo Get = ChannelType.GetMethod("GetAsync")!.MakeGenericMethod(typeof(int), typeof(int));

        private readonly object _channel;
        private readonly System.IO.Pipelines.Pipe _responses = new();

        private TestChannel(ClientContinuations continuations, Stream wire) =>
            _channel = Activator.CreateInstance(ChannelType, [_responses.Reader, System.IO.Pipelines.PipeWriter.Create(wire), "test", false, null, null, continuations, null, 0])!;

        public static TestChannel Create(ClientContinuations continuations, Stream? wire = null) => new(continuations, wire ?? Stream.Null);

        /// <summary>Ids 1, 2, 3... en orden de llamada (canal nuevo, llamadas desde un hilo).</summary>
        public ValueTask<int> Call(int value) => (ValueTask<int>)Get.Invoke(_channel, [0L, value, true, CancellationToken.None])!;

        /// <summary>Todas las tramas en una sola escritura: el lector las ve en una lectura.</summary>
        public async Task Respond(params byte[][] frames) => await _responses.Writer.WriteAsync(frames.SelectMany(f => f).ToArray());

        public static byte[] Response(int id, int value) => TestFrames.Response(id, ResponseStatus.Success, MemoryPack.MemoryPackSerializer.Serialize(value));

        public async Task DisposeAsync()
        {
            await _responses.Writer.CompleteAsync();
            await (ValueTask)ChannelType.GetMethod("DisposeAsync")!.Invoke(_channel, null)!;
        }
    }

    /// <summary>C1: las respuestas de las peticiones que llegan en una misma lectura salen juntas, no con un envio cada una.</summary>
    [Fact]
    public async Task TestHostBatchesResponsesOfOneRead()
    {
        var input = new System.IO.Pipelines.Pipe();
        var wire = new SyncSendStream();
        var serving = Server.ServePipeAsync(input.Reader, System.IO.Pipelines.PipeWriter.Create(wire),
            new DelegateRequestHandler((op, ctx, _) => ctx.ReturnAsync(1)), default);

        await input.Writer.WriteAsync(Enumerable.Range(1, 100).SelectMany(id => TestFrames.Request(id, 0, [])).ToArray());

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (wire.Frames < 100 && DateTime.UtcNow < deadline) await Task.Delay(5);

        wire.Frames.Should().Be(100);
        wire.Writes.Should().BeLessThanOrEqualTo(10);

        await input.Writer.CompleteAsync();
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Respuestas de handlers asincronos (fuera del lote del lector): las que terminan mientras sale un envio esperan en la cola y salen
    /// juntas en el siguiente, no con un envio cada una. Tramas integras (tamanos de 1, 2 y 4 bytes de longitud, algunas de mas de 32 KB).
    /// </summary>
    [Fact]
    public async Task TestHostBatchesAsyncResponses()
    {
        const int Count = 200;
        var input = new System.IO.Pipelines.Pipe();
        var wire = new SyncSendStream();
        var serving = Server.ServePipeAsync(input.Reader, System.IO.Pipelines.PipeWriter.Create(wire), new DelegateRequestHandler(async (op, ctx, _) =>
        {
            int id = ctx.Get<int>();
            await Task.Yield();
            return await ctx.ReturnAsync(AsyncPayload(id));
        }), default);

        await input.Writer.WriteAsync(Enumerable.Range(1, Count).SelectMany(id => TestFrames.Request(id, 0, MemoryPack.MemoryPackSerializer.Serialize(id))).ToArray());

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (wire.Frames < Count && DateTime.UtcNow < deadline) await Task.Delay(5);

        var buffer = new ReadOnlySequence<byte>(wire.Sent());
        var seen = new HashSet<int>();
        while (Framing.TryReadFrame(ref buffer, out int id, out var content))
        {
            Framing.ReadStatus(content).Should().Be(ResponseStatus.Success);
            MemoryPack.MemoryPackSerializer.Deserialize<string>(content.Slice(Framing.StatusSize).ToArray()).Should().Be(AsyncPayload(id));
            seen.Add(id).Should().BeTrue();
        }

        buffer.Length.Should().Be(0);
        seen.Should().BeEquivalentTo(Enumerable.Range(1, Count));
        // Cada flush escribe un segmento por write (~4 KB): se cuentan los flushes.
        wire.Flushes.Should().BeLessThan(Count / 4);

        await input.Writer.CompleteAsync();
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static string AsyncPayload(int id) => new string((char)('a' + id % 26), id % 25 == 0 ? 40_000 : id * 37 % 300) + id;

    /// <summary>El cliente cierra con respuestas aun en curso (en cola o con el flush diferido): salen todas antes de cerrar.</summary>
    [Fact]
    public async Task TestHostSendsPendingResponsesBeforeClosing()
    {
        var input = new System.IO.Pipelines.Pipe();
        var wire = new SyncSendStream();
        var serving = Server.ServePipeAsync(input.Reader, System.IO.Pipelines.PipeWriter.Create(wire), new DelegateRequestHandler(async (op, ctx, _) =>
        {
            await Task.Delay(20);
            return await ctx.ReturnAsync(1);
        }), default);

        await input.Writer.WriteAsync(Enumerable.Range(1, 50).SelectMany(id => TestFrames.Request(id, 0, [])).ToArray());
        await input.Writer.CompleteAsync();

        await serving.WaitAsync(TimeSpan.FromSeconds(5));
        wire.Frames.Should().Be(50);
    }

    /// <summary>Conexion caida con respuestas asincronas pendientes: se descartan, el servicio termina sin excepcion y sin handlers colgados.</summary>
    [Fact]
    public async Task TestHostDropsPendingResponsesOnBrokenConnection()
    {
        var input = new System.IO.Pipelines.Pipe();
        var wire = new SyncSendStream { Broken = true };
        var serving = Server.ServePipeAsync(input.Reader, System.IO.Pipelines.PipeWriter.Create(wire), new DelegateRequestHandler(async (op, ctx, _) =>
        {
            await Task.Yield();
            return await ctx.ReturnAsync(1);
        }), default);

        await input.Writer.WriteAsync(Enumerable.Range(1, 100).SelectMany(id => TestFrames.Request(id, 0, [])).ToArray());
        await input.Writer.CompleteAsync();

        // Lo pendiente del writer vuelve a fallar al completarlo: IOException, la senal de conexion caida que ya atrapan los transportes.
        await FluentActions.Awaiting(() => serving.WaitAsync(TimeSpan.FromSeconds(5))).Should().ThrowAsync<IOException>();
        wire.Frames.Should().Be(0);
    }

    /// <summary>
    /// Host con handlers asincronos que esperan a que el test les de su respuesta (<see cref="Respond"/>); anota si <c>ReturnAsync</c> completo
    /// en linea (cola de salida o flush diferido) o tuvo que esperar (candado o envio). Op 1: stream abierto hasta <see cref="EndStream"/>.
    /// </summary>
    private sealed class HeldResponses
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource<object>> _pending = new();
        private readonly TaskCompletionSource _streamEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly System.IO.Pipelines.Pipe _input = new();
        private int _waiting;
        public readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> Inline = new();
        public readonly SyncSendStream Wire = new();
        public readonly Task Serving;

        public HeldResponses() => Serving = Server.ServePipeAsync(_input.Reader, System.IO.Pipelines.PipeWriter.Create(Wire), new DelegateRequestHandler(async (op, ctx, _) =>
        {
            if (op == 1) return await ctx.EnumerateAsync(OpenUntil(_streamEnd.Task));
            if (op == 2) return await ctx.ReturnAsync(0);

            int id = ctx.Get<int>();
            var held = _pending.GetOrAdd(id, _ => new());
            Interlocked.Increment(ref _waiting);
            var payload = await held.Task;
            var write = payload is Flaky flaky ? ctx.ReturnAsync(flaky) : ctx.ReturnAsync((string)payload);
            Inline[id] = write.IsCompleted;
            return await write;
        }), default);

        /// <summary>Peticiones y luego un ping sincrono cuya respuesta se espera: el lector ya no retiene nada (fuera de su lote).</summary>
        public async Task SendAsync(long op, params int[] ids)
        {
            await _input.Writer.WriteAsync(ids.SelectMany(id => TestFrames.Request(id, op, MemoryPack.MemoryPackSerializer.Serialize(id))).ToArray());
            int ping = -ids[0];
            await _input.Writer.WriteAsync(TestFrames.Request(ping, 2, []));
            await Until(() => ParseResponses(Wire.Sent(), partial: true).ContainsKey(ping));
            if (op == 0) await Until(() => Volatile.Read(ref _waiting) >= ids.Length);
        }

        /// <summary>Continuacion en linea: al volver, el handler ya llamo a ReturnAsync.</summary>
        public void Respond(int id, object payload) => _pending.GetOrAdd(id, _ => new()).SetResult(payload);

        public void EndStream() => _streamEnd.SetResult();

        public Task CompleteAsync() => _input.Writer.CompleteAsync().AsTask();

        private static async IAsyncEnumerable<int> OpenUntil(Task end)
        {
            await end;
            yield break;
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(5);
        condition().Should().BeTrue();
    }

    /// <summary>Tramas del cable, integras y sin restos (salvo <paramref name="partial"/>: sondeo con un envio a medias): corrId -> [estado][cuerpo].</summary>
    private static Dictionary<int, byte[]> ParseResponses(byte[] sent, bool partial = false)
    {
        var buffer = new ReadOnlySequence<byte>(sent);
        var frames = new Dictionary<int, byte[]>();
        while (Framing.TryReadFrame(ref buffer, out int id, out var content)) frames.Add(id, content.ToArray());
        if (!partial) buffer.Length.Should().Be(0);
        return frames;
    }

    private static T? Body<T>(byte[] frame)
    {
        ((ResponseStatus)frame[0]).Should().Be(ResponseStatus.Success);
        return MemoryPack.MemoryPackSerializer.Deserialize<T>(frame.AsSpan(Framing.StatusSize));
    }

    /// <summary>
    /// Con un envio en curso (candado tomado), las respuestas finales van a la cola sin esperar (completan en linea) salvo: la que falla al
    /// serializar (se retira a medias y se reintenta directa), la de mas de 32 KB (directa al pipe, sin crecer la cola) y las que llegan con
    /// la cola ya llena (esperan el candado). Todas salen integras.
    /// </summary>
    [Fact]
    public async Task TestHostQueuesResponsesWhileSendInFlight()
    {
        var host = new HeldResponses();
        int[] fillers = [.. Enumerable.Range(6, 8)];
        await host.SendAsync(0, [.. Enumerable.Range(1, 13)]);

        host.Wire.Block();
        host.Respond(1, "first");
        await host.Wire.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        host.Respond(2, "a");
        host.Respond(3, new Flaky { Text = "flaky", Throws = 1 });
        host.Respond(4, "b");
        host.Respond(5, new string('L', 40_000));
        foreach (int id in fillers) host.Respond(id, new string((char)('a' + id), 6_000));

        host.Inline[2].Should().BeTrue();
        host.Inline[3].Should().BeFalse();
        host.Inline[4].Should().BeTrue();
        host.Inline[5].Should().BeFalse();
        // Cola llena (32 KB): las siguientes esperan el candado (WriteSlowAsync).
        var queued = fillers.Select(id => host.Inline[id]).ToArray();
        queued.Should().Contain(true).And.Contain(false);
        queued.SkipWhile(inline => inline).Should().OnlyContain(inline => !inline);

        host.Wire.Unblock();
        await Until(() => ParseResponses(host.Wire.Sent(), partial: true).Count == 14);

        var frames = ParseResponses(host.Wire.Sent());
        Body<string>(frames[1]).Should().Be("first");
        Body<string>(frames[2]).Should().Be("a");
        Body<Flaky>(frames[3])!.Text.Should().Be("flaky");
        Body<string>(frames[4]).Should().Be("b");
        Body<string>(frames[5]).Should().Be(new string('L', 40_000));
        foreach (int id in fillers) Body<string>(frames[id]).Should().Be(new string((char)('a' + id), 6_000));

        await host.CompleteAsync();
        await host.Serving.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// PL-5: con un envio en curso (candado tomado, socket lleno), el lector no espera el candado al acabar cada lectura: deja el flush
    /// programado (sale cuando el envio suelte el candado) y sigue leyendo y despachando. Antes se quedaba en el primer lote hasta el envio.
    /// </summary>
    [Fact]
    public async Task TheReaderKeepsReadingWhileAWriterHoldsTheGate()
    {
        var input = new System.IO.Pipelines.Pipe();
        var wire = new SyncSendStream();
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int handled = 0;
        var serving = Server.ServePipeAsync(input.Reader, System.IO.Pipelines.PipeWriter.Create(wire), new DelegateRequestHandler(async (op, ctx, _) =>
        {
            if (op == 1)
            {
                parked.SetResult();
                await slow.Task;
                return await ctx.ReturnAsync(-1);
            }

            Interlocked.Increment(ref handled);
            return await ctx.ReturnAsync(ctx.Get<int>());
        }), default);

        await input.Writer.WriteAsync(TestFrames.Request(1000, 1, []));
        // Ya despachado y esperando; un ping con respuesta asegura que el lector acabo ese lote (nada retenido): la respuesta del lento la
        // envia un hilo del pool, no el lector (que si no seria el envio bloqueado).
        await parked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await input.Writer.WriteAsync(TestFrames.Request(999, 0, MemoryPack.MemoryPackSerializer.Serialize(999)));
        await Until(() => ParseResponses(wire.Sent(), partial: true).ContainsKey(999));
        wire.Block();
        slow.SetResult();
        // La respuesta del handler lento hace su flush y queda en el envio bloqueado, con el candado tomado.
        await wire.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        // Una lectura sola primero: con el codigo anterior el lector se queda en ella (espera el candado) y no lee las demas.
        await input.Writer.WriteAsync(TestFrames.Request(1, 0, MemoryPack.MemoryPackSerializer.Serialize(1)));
        await Until(() => Volatile.Read(ref handled) == 2);
        for (int id = 2; id <= 100; id++)
        {
            await input.Writer.WriteAsync(TestFrames.Request(id, 0, MemoryPack.MemoryPackSerializer.Serialize(id)));
            if (id % 10 == 0) await Task.Delay(5);
        }

        await Until(() => Volatile.Read(ref handled) == 101);

        wire.Unblock();
        await Until(() => ParseResponses(wire.Sent(), partial: true).Count == 102);
        var frames = ParseResponses(wire.Sent());
        foreach (int id in Enumerable.Range(1, 100)) Body<int>(frames[id]).Should().Be(id);
        Body<int>(frames[1000]).Should().Be(-1);

        await input.Writer.CompleteAsync();
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Revision PL-5: con un writer que no dice lo pendiente (CanGetUnflushedBytes = false) el lector no cede el flush de su lote (el flush
    /// diferido no veria lo retenido, que KeepHeld deja todo en el writer): con el candado ocupado lo espera y lo retenido sale.
    /// </summary>
    [Fact]
    public async Task AnOpaqueWriterStillFlushesWhatTheReaderHeld()
    {
        const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var wire = new SyncSendStream();
        var type = typeof(Server).Assembly.GetType("SourceCrafter.LiteSpeedLink.ResponseChannel", throwOnError: true)!;
        object channel = Activator.CreateInstance(type, new OpaqueWriter(System.IO.Pipelines.PipeWriter.Create(wire)), true, null)!;
        var gate = (SemaphoreSlim)type.GetField("_gate", Hidden)!.GetValue(channel)!;

        // Respuesta del lote del lector (candado libre): escrita y retenida, sin flush.
        type.GetMethod("Hold", Hidden)!.Invoke(channel, null);
        var write = (ValueTask<ResponseStatus>)type.GetMethod("WriteAsync")!.MakeGenericMethod(typeof(int))
            .Invoke(channel, [7, ResponseStatus.Success, 42, CancellationToken.None, false])!;
        (await write).Should().Be(ResponseStatus.Success);
        wire.Sent().Should().BeEmpty();

        // Al acabar la lectura otro tiene el candado; lo suelta despues.
        gate.Wait();
        var flush = ((ValueTask)type.GetMethod("FlushHeldAsync", Hidden)!.Invoke(channel, [true])!).AsTask();
        gate.Release();
        await flush.WaitAsync(TimeSpan.FromSeconds(5));

        await Until(() => ParseResponses(wire.Sent(), partial: true).ContainsKey(7));
        Body<int>(ParseResponses(wire.Sent())[7]).Should().Be(42);
    }

    /// <summary>PipeWriter que no informa de los bytes sin enviar (como uno de terceros), delegando todo lo demas.</summary>
    private sealed class OpaqueWriter(System.IO.Pipelines.PipeWriter inner) : System.IO.Pipelines.PipeWriter
    {
        public override bool CanGetUnflushedBytes => false;
        public override void Advance(int bytes) => inner.Advance(bytes);
        public override Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);
        public override void CancelPendingFlush() => inner.CancelPendingFlush();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);
        public override ValueTask<System.IO.Pipelines.FlushResult> FlushAsync(CancellationToken cancellationToken = default) => inner.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// Serializador que falla siempre en la cola: la trama a medias se retira (lo que sale son tramas integras) y el reintento directo cierra
    /// la conexion como sin cola (writer completado con el error): la respuesta nunca sale y el servicio termina.
    /// </summary>
    [Fact]
    public async Task TestHostClosesWhenQueuedSerializerFails()
    {
        var host = new HeldResponses();
        await host.SendAsync(0, 1, 2, 3, 4);

        host.Wire.Block();
        host.Respond(1, "first");
        await host.Wire.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        host.Respond(2, "a");
        host.Respond(3, new Flaky { Text = "poison", Throws = int.MaxValue });
        host.Respond(4, "b");
        host.Inline[2].Should().BeTrue();
        host.Inline[3].Should().BeFalse();
        host.Inline[4].Should().BeTrue();

        host.Wire.Unblock();
        await host.CompleteAsync();
        await host.Serving.WaitAsync(TimeSpan.FromSeconds(5));

        var frames = ParseResponses(host.Wire.Sent());
        frames.Keys.Should().Contain(1).And.NotContain(3).And.BeSubsetOf([-1, 1, 2, 4]);
        Body<string>(frames[1]).Should().Be("first");
    }

    /// <summary>
    /// Un stream abierto no hace "rafaga": la respuesta unaria sola hace su flush en linea (no completa con el envio bloqueado) en vez de
    /// diferirlo al pool.
    /// </summary>
    [Fact]
    public async Task TestHostFlushesUnaryInlineWhileStreamOpen()
    {
        var host = new HeldResponses();
        await host.SendAsync(1, 100);
        await host.SendAsync(0, 1);

        host.Wire.Block();
        host.Respond(1, "unary");
        host.Inline[1].Should().BeFalse();
        await host.Wire.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        host.Wire.Unblock();
        await Until(() => ParseResponses(host.Wire.Sent(), partial: true).ContainsKey(1));
        host.EndStream();
        await Until(() => ParseResponses(host.Wire.Sent(), partial: true).ContainsKey(100));
        ((ResponseStatus)ParseResponses(host.Wire.Sent())[100][0]).Should().Be(ResponseStatus.StreamEnd);

        await host.CompleteAsync();
        await host.Serving.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>Envio que termina en linea y tarda (~1 ms), como un send de socket: sin el, todo flush seria asincrono y ya agruparia.</summary>
    private sealed class SyncSendStream : Stream
    {
        private readonly MemoryStream _sent = new();
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? _gate;
        public int Writes, Flushes;
        public bool Broken;

        /// <summary>Los envios siguientes esperan a <see cref="Unblock"/> (socket con la ventana llena): el flush en curso retiene el candado.</summary>
        public void Block() => _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Unblock() => _gate!.SetResult();

        /// <summary>Un envio llego al bloqueo.</summary>
        public Task Entered => _entered.Task;

        public byte[] Sent()
        {
            lock (_sent) return _sent.ToArray();
        }

        public int Frames
        {
            get
            {
                var buffer = new ReadOnlySequence<byte>(Sent());
                int frames = 0;
                while (Framing.TryReadFrame(ref buffer, out _)) frames++;
                return frames;
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Broken) return ValueTask.FromException(new IOException("Connection reset."));
            if (_gate is { Task.IsCompleted: false } gate) return GatedAsync(gate.Task, buffer);
            Thread.Sleep(1);
            lock (_sent) _sent.Write(buffer.Span);
            Interlocked.Increment(ref Writes);
            return default;
        }

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();

        private async ValueTask GatedAsync(Task gate, ReadOnlyMemory<byte> buffer)
        {
            _entered.TrySetResult();
            await gate;
            await WriteAsync(buffer);
        }
        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Flushes);
            return Task.CompletedTask;
        }
        public override void Flush() { }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }
}

/// <summary>Respuesta cuyo serializador falla las primeras <see cref="Throws"/> veces, despues de escribir sus miembros.</summary>
[MemoryPack.MemoryPackable]
public partial class Flaky
{
    public string Text { get; set; } = "";

    [MemoryPack.MemoryPackIgnore]
    public int Throws { get; set; }

    [MemoryPack.MemoryPackOnSerialized]
    private void Check()
    {
        if (Throws-- > 0) throw new InvalidOperationException("Serializer failure.");
    }
}
