using FluentAssertions;
using MemoryPack;
using SourceCrafter.LiteSpeedLink;
using System.Buffers.Binary;
using Xunit;

namespace LiteSpeedLink.Tests;

public partial class ServersTest
{
    /// <summary>P4: TCP fragmenta y coalesce. Dos peticiones enviadas byte a byte deben responderse bien.</summary>
    [Fact]
    public async Task TestTcpFragmentedFrames()
    {
        const int serverPort = 5005;

        using var server = Server.StartTcpServer(serverPort, HandleRequestAsync, () => { }, null, default);
        // Socket crudo: controlamos los bytes exactos. NoDelay evita que Nagle reagrupe los envios.
        using var socket = new System.Net.Sockets.TcpClient { NoDelay = true };
        await socket.ConnectAsync("localhost", serverPort);
        var stream = socket.GetStream();

        // Dos tramas contiguas (coalescencia) con corrId 1 y 2.
        byte[] wire = [.. Request(1, 3, 4), .. Request(2, 10, 20)];

        // Un byte por escritura: fuerza fragmentacion maxima en el servidor.
        foreach (var b in wire)
        {
            await stream.WriteAsync(new[] { b });
            await stream.FlushAsync();
        }

        // Respuesta: [len][corrId][status][cuerpo]. Pueden llegar en cualquier orden: se indexan por corrId.
        var responses = new Dictionary<int, int>();

        for (int i = 0; i < 2; i++)
        {
            // Longitud LEB128 (1 byte para respuestas tan cortas).
            var len = (await ReadExactly(stream, 1))[0];
            len.Should().BeLessThan(0x80);
            var frame = await ReadExactly(stream, len);

            frame[Framing.CorrelationIdSize].Should().Be((byte)ResponseStatus.Success);
            responses[BinaryPrimitives.ReadInt32LittleEndian(frame)] = MemoryPackSerializer.Deserialize<int>(frame.AsSpan(Framing.CorrelationIdSize + Framing.StatusSize));
        }

        responses.Should().Equal(new Dictionary<int, int> { [1] = 7, [2] = 30 });

        // Peticion: [len][corrId][opId=0 (suma)][(a, b, false) MemoryPack].
        static byte[] Request(int corrId, int a, int b) => TestFrames.Request(corrId, 0, MemoryPackSerializer.Serialize((a, b, false)));

        static async Task<byte[]> ReadExactly(Stream s, int count)
        {
            var buffer = new byte[count];
            // Timeout: si el framing falla, el servidor no responde y el test no debe colgarse.
            await s.ReadExactlyAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            return buffer;
        }
    }

    /// <summary>
    /// PL-3: una respuesta de ~1 MB que el serializador escribe a trozos sale en escrituras de ~16 KB (en TLS, un registro cada una), no de
    /// 4 KB. Un segmento puede perder su cola si el siguiente elemento no cabe (como mucho lo que MemoryPack reserva para uno: (100 + 1) x 3 + 8 = 311 bytes), de ahi el minimo de 15 KB.
    /// </summary>
    [Fact]
    public async Task ALargeResponseLeavesIn16KbWrites()
    {
        var input = new System.IO.Pipelines.Pipe();
        var wire = new WriteSizes();
        string[] items = [.. Enumerable.Range(0, 10_000).Select(i => new string((char)('a' + i % 26), 100))];
        var serving = Server.ServePipeAsync(input.Reader, Framing.CreateWriter(wire),
            new DelegateRequestHandler((op, ctx, _) => ctx.ReturnAsync(items)), default);

        await input.Writer.WriteAsync(TestFrames.Request(1, 0, []));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (wire.Total < 1_000_000 && DateTime.UtcNow < deadline) await Task.Delay(5);
        await input.Writer.CompleteAsync();
        await serving.WaitAsync(TimeSpan.FromSeconds(5));

        int[] sizes = wire.Sizes();
        sizes.Sum().Should().BeGreaterThan(1_000_000);
        sizes[..^1].Should().OnlyContain(size => size >= 15 * 1024, "every write but the last carries a whole 16 KB segment");
    }

    private sealed class WriteSizes : Stream
    {
        private readonly List<int> _sizes = [];

        public long Total
        {
            get
            {
                lock (_sizes) return _sizes.Sum(size => (long)size);
            }
        }

        public int[] Sizes()
        {
            lock (_sizes) return [.. _sizes];
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            lock (_sizes) _sizes.Add(buffer.Length);
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return default;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override void Flush() { }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
