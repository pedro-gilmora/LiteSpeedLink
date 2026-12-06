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
