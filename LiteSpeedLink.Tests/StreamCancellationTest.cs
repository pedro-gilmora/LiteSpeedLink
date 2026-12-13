using System.Net;
using System.Runtime.CompilerServices;
using FluentAssertions;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Client;
using Xunit;

namespace LiteSpeedLink.Tests;

public class StreamCancellationTest
{
    [Fact]
    public async Task BoundedSlowStreamCancelsProducerAndPreservesQueuedItems()
    {
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<byte[]> Produce([EnumeratorCancellation] CancellationToken token = default)
        {
            try
            {
                for (int i = 0; ; i++)
                {
                    await Task.Delay(2, token);
                    byte[] item = new byte[4096];
                    BitConverter.TryWriteBytes(item, i);
                    yield return item;
                }
            }
            finally
            {
                stopped.TrySetResult(token.IsCancellationRequested);
            }
        }

        var server = Server.StartTcpServer(0, (op, ctx, _) => op == 0
            ? ctx.ReturnAsync(ctx.Get<int>() * 2)
            : ctx.EnumerateAsync<byte[], Unbatched>(Produce()), () => { });
        try
        {
            await using var client = new TcpConnection(
                new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)server.LocalEndpoint).Port), coalesceStreams: false)
                { MaxStreamBufferBytes = 16384 };
            using var timeout = new CancellationTokenSource(10_000);
            await using var stream = client.EnumerateAsync<byte[]>(1, timeout.Token).GetAsyncEnumerator();

            (await stream.MoveNextAsync()).Should().BeTrue();
            BitConverter.ToInt32(stream.Current!).Should().Be(0);
            (await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();

            int expected = 1;
            Func<Task> drain = async () =>
            {
                while (await stream.MoveNextAsync())
                    BitConverter.ToInt32(stream.Current!).Should().Be(expected++);
            };
            await drain.Should().ThrowAsync<StreamBufferOverflowException>();
            await stream.DisposeAsync();
            await using var replacement = client.EnumerateAsync<byte[]>(1, timeout.Token).GetAsyncEnumerator();
            (await replacement.MoveNextAsync()).Should().BeTrue();
            BitConverter.ToInt32(replacement.Current!).Should().Be(0);
            (await client.GetAsync<int, int>(0, 21, timeout.Token)).Should().Be(42);
        }
        finally
        {
            server.Stop();
        }
    }

    /// <summary>
    /// MEM-1: una conexion que cae con un stream abierto lo cancela. Sin cliente ya no llega la trama de cancelacion; antes el productor
    /// esperaba para siempre y la conexion no terminaba de cerrarse (su hueco, su presupuesto y el propio handler seguian retenidos).
    /// </summary>
    [Fact]
    public async Task ADroppedConnectionCancelsItsOpenStreams()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<int> Produce([EnumeratorCancellation] CancellationToken token = default)
        {
            yield return 1;
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { if (token.IsCancellationRequested) cancelled.TrySetResult(); }
        }

        var input = new System.IO.Pipelines.Pipe();
        var output = new System.IO.Pipelines.Pipe();
        var serving = Server.ServePipeAsync(input.Reader, output.Writer,
            new DelegateRequestHandler((op, ctx, _) => ctx.EnumerateAsync<int, Unbatched>(Produce())), default);

        await input.Writer.WriteAsync(TestFrames.Request(1, 1, ReadOnlySpan<byte>.Empty));
        using var within = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = await output.Reader.ReadAsync(within.Token);
        first.Buffer.IsEmpty.Should().BeFalse("the stream sent its first item");
        output.Reader.AdvanceTo(first.Buffer.End);

        // El cliente cae: la entrada se completa sin trama de cancelacion.
        await input.Writer.CompleteAsync();

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Revision MEM-1: un handler que llega a su stream despues de caer la conexion (esperaba antes de EnumerateAsync) recibe un token ya
    /// cancelado; antes le tocaba uno nuevo que nadie cancelaba y el cierre de la conexion esperaba para siempre.
    /// </summary>
    [Fact]
    public async Task AStreamThatBeginsAfterTheConnectionDroppedIsCancelled()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<int> Produce([EnumeratorCancellation] CancellationToken token = default)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { if (token.IsCancellationRequested) cancelled.TrySetResult(); }
            yield break;
        }

        var input = new System.IO.Pipelines.Pipe();
        var output = new System.IO.Pipelines.Pipe();
        var serving = Server.ServePipeAsync(input.Reader, output.Writer, new DelegateRequestHandler(async (op, ctx, _) =>
        {
            await gate.Task;
            return await ctx.EnumerateAsync<int, Unbatched>(Produce());
        }), default);

        await input.Writer.WriteAsync(TestFrames.Request(1, 1, ReadOnlySpan<byte>.Empty));
        await input.Writer.CompleteAsync();
        await Task.Delay(200);
        gate.SetResult();

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>Salir del <c>await foreach</c> avisa al host: el productor infinito se cancela y la conexion sigue sana.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AbandonedStreamStopsHostProducer(bool uds, bool batched)
    {
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<int> Produce([EnumeratorCancellation] CancellationToken token = default)
        {
            try
            {
                for (int i = 0; ; i++)
                {
                    await Task.Delay(1, token);
                    yield return i;
                }
            }
            finally
            {
                stopped.TrySetResult(token.IsCancellationRequested);
            }
        }

        RequestHandler handler = (op, ctx, _) => op == 0
            ? ctx.ReturnAsync(ctx.Get<int>() * 2)
            : batched ? ctx.EnumerateAsync(Produce()) : ctx.EnumerateAsync<int, Unbatched>(Produce());

        var path = Path.Combine(Path.GetTempPath(), $"lsl-{Guid.NewGuid():N}.sock");
        IDisposable? udsServer = null;
        System.Net.Sockets.TcpListener? tcpServer = null;

        if (uds) udsServer = Server.StartUdsServer(path, handler, () => { });
        else tcpServer = Server.StartTcpServer(0, handler, () => { });

        try
        {
            await using StreamConnection client = uds
                ? new UdsConnection(path)
                : new TcpConnection(new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)tcpServer!.LocalEndpoint).Port));

            using var cts = new CancellationTokenSource(5000);
            int seen = 0;
            await foreach (var _ in client.EnumerateAsync<int>(1, cts.Token))
                if (++seen == 3) break;

            (await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3))).Should().BeTrue();
            (await client.GetAsync<int, int>(0, 21, cts.Token)).Should().Be(42);
        }
        finally
        {
            udsServer?.Dispose();
            tcpServer?.Stop();
        }
    }
}
