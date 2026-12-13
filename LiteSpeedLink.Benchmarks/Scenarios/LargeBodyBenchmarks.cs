using System.IO.Pipelines;
using BenchmarkDotNet.Attributes;
using SourceCrafter.LiteSpeedLink;

namespace LiteSpeedLink.Benchmarks.Scenarios;

/// <summary>Cuerpo grande que llega troceado (como TCP) por <c>ServePipeAsync</c>: coste de crecer el buffer frente a alquilarlo entero.</summary>
[MemoryDiagnoser]
public class LargeBodyBenchmarks
{
    private const int Chunk = 16 * 1024;

    private byte[] _frame = null!;

    [Params(1024 * 1024, 4 * 1024 * 1024)]
    public int Body { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var content = new byte[Framing.OpIdSize + Body];
        Framing.WriteOpId(content, 0);
        _frame = new byte[Framing.LengthSize(Framing.CorrelationIdSize + content.Length) + Framing.CorrelationIdSize + content.Length];
        content.CopyTo(_frame.AsSpan(Framing.WriteFrameHeader(_frame, 7, content.Length)));
    }

    [Benchmark]
    public async Task ServeChunked()
    {
        var input = new Pipe();
        var output = new Pipe();
        var serving = Server.ServePipeAsync(input.Reader, output.Writer, new DelegateRequestHandler((op, ctx, _) => ctx.ReturnAsync(0)), default);

        for (int sent = 0; sent < _frame.Length; sent += Chunk)
            await input.Writer.WriteAsync(_frame.AsMemory(sent, Math.Min(Chunk, _frame.Length - sent)));

        await input.Writer.CompleteAsync();
        await serving;
    }
}
