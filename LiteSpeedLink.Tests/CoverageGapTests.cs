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
    [Fact]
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
    [Fact]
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
    [Fact]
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
    [Fact]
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
        var type = typeof(TcpConnection).Assembly.GetType("SourceCrafter.LiteSpeedLink.Client.MultiplexedChannel", throwOnError: true)!;
        var wire = new SyncSendStream();
        var channel = Activator.CreateInstance(type, [new System.IO.Pipelines.Pipe().Reader,
            System.IO.Pipelines.PipeWriter.Create(wire), "test", false, null, null])!;
        var get = type.GetMethod("GetAsync")!.MakeGenericMethod(typeof(int), typeof(int));

        var calls = new Task<int>[100];
        for (int i = 0; i < calls.Length; i++)
            calls[i] = ((ValueTask<int>)get.Invoke(channel, [0L, i, true, CancellationToken.None])!).AsTask();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (wire.Frames < calls.Length && DateTime.UtcNow < deadline) await Task.Delay(5);

        wire.Frames.Should().Be(calls.Length);
        wire.Writes.Should().BeLessThanOrEqualTo(10);

        await ((ValueTask)type.GetMethod("DisposeAsync")!.Invoke(channel, null)!);
        await Task.WhenAny(Task.WhenAll(calls));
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

    /// <summary>Envio que termina en linea y tarda (~1 ms), como un send de socket: sin el, todo flush seria asincrono y ya agruparia.</summary>
    private sealed class SyncSendStream : Stream
    {
        private readonly MemoryStream _sent = new();
        public int Writes;

        public int Frames
        {
            get
            {
                lock (_sent)
                {
                    var buffer = new ReadOnlySequence<byte>(_sent.ToArray());
                    int frames = 0;
                    while (Framing.TryReadFrame(ref buffer, out _)) frames++;
                    return frames;
                }
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Thread.Sleep(1);
            lock (_sent) _sent.Write(buffer.Span);
            Interlocked.Increment(ref Writes);
            return default;
        }

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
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
