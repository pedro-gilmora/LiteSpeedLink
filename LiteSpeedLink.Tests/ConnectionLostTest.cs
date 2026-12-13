using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Client;

namespace LiteSpeedLink.Tests;

/// <summary>
/// <see cref="StreamConnection.ConnectionLost"/>: avisa de una conexion perdida aunque no haya llamadas en curso (un router puede
/// apartar el host sin esperar a la siguiente llamada), y no avisa de la trama de cierre del host ni de la propia liberacion.
/// </summary>
public class ConnectionLostTest
{
    static CancellationToken Within(int ms = 5000) => new CancellationTokenSource(ms).Token;

    // Atiende una peticion (devuelve el entero + 100) en la conexion; devuelve el lector para seguir usandolo.
    static async Task<PipeReader> AnswerOneAsync(NetworkStream stream)
    {
        var input = PipeReader.Create(stream, new(leaveOpen: true));
        while (true)
        {
            var result = await input.ReadAsync(Within());
            var buffer = result.Buffer;
            if (Framing.TryReadFrame(ref buffer, out var id, out var content))
            {
                var value = MemoryPack.MemoryPackSerializer.Deserialize<int>(content.Slice(Framing.OpIdSize).ToArray());
                input.AdvanceTo(buffer.Start);
                await stream.WriteAsync(TestFrames.Response(id, ResponseStatus.Success, MemoryPack.MemoryPackSerializer.Serialize(value + 100)));
                return input;
            }

            input.AdvanceTo(buffer.Start, buffer.End);
            if (result.IsCompleted) throw new EndOfStreamException();
        }
    }

    /// <summary>El host corta (cierre o reset) una conexion sin nada en curso: aviso una vez, y la siguiente llamada reconecta.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FiresWhenTheServerDropsAConnectionWithNoCallInFlight(bool reset)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = Task.Run(async () =>
        {
            for (int n = 0; n < 2; n++)
            {
                using var connection = await listener.AcceptTcpClientAsync();
                await AnswerOneAsync(connection.GetStream());
                if (n == 0 && reset) connection.Client.LingerState = new LingerOption(true, 0);
                if (n == 1) await connection.GetStream().ReadAsync(new byte[1], Within());
            }
        });

        await using var client = new TcpConnection(new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port));
        var lost = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        client.ConnectionLost += ex =>
        {
            Interlocked.Increment(ref count);
            lost.TrySetResult(ex);
        };

        (await client.GetAsync<int, int>(0, 1, Within())).Should().Be(101);
        (await lost.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeAssignableTo<IOException>();

        (await client.GetAsync<int, int>(0, 2, Within())).Should().Be(102);
        await client.DisposeAsync();
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
        Volatile.Read(ref count).Should().Be(1);
    }

    /// <summary>
    /// La trama de cierre (ociosidad) no es una perdida: sin aviso, y la siguiente llamada reconecta. La perdida de la conexion nueva si
    /// avisa, una sola vez.
    /// </summary>
    [Fact]
    public async Task TheCloseFrameIsNotALoss()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = Task.Run(async () =>
        {
            // Primera: responde, trama de cierre y fin de envio (como el host ocioso); lee hasta que el cliente la cierre.
            using (var first = await listener.AcceptTcpClientAsync())
            {
                var stream = first.GetStream();
                var input = await AnswerOneAsync(stream);
                await stream.WriteAsync(TestFrames.Frame(0, []));
                first.Client.Shutdown(SocketShutdown.Send);
                while (true)
                {
                    var read = await input.ReadAsync(Within());
                    input.AdvanceTo(read.Buffer.End);
                    if (read.IsCompleted) break;
                }
            }

            // Segunda: responde y corta.
            using var second = await listener.AcceptTcpClientAsync();
            await AnswerOneAsync(second.GetStream());
        });

        await using var client = new TcpConnection(new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port));
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        client.ConnectionLost += _ =>
        {
            Interlocked.Increment(ref count);
            lost.TrySetResult();
        };

        (await client.GetAsync<int, int>(0, 1, Within())).Should().Be(101);
        (await client.GetAsync<int, int>(0, 2, Within())).Should().Be(102);
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await client.DisposeAsync();
        Volatile.Read(ref count).Should().Be(1);
    }

    /// <summary>Liberar la conexion propia no avisa: <c>DisposeAsync</c> espera al bucle de lectura, asi que al volver ya no puede avisar.</summary>
    [Fact]
    public async Task DisposingTheClientIsNotALoss()
    {
        using var server = Server.StartTcpServer(0, (op, ctx, _) => ctx.ReturnAsync(ctx.Get<int>() + 1), () => { });
        var client = new TcpConnection(new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)server.LocalEndpoint).Port));
        int count = 0;
        client.ConnectionLost += _ => Interlocked.Increment(ref count);

        (await client.GetAsync<int, int>(0, 1, Within())).Should().Be(2);
        await client.DisposeAsync();

        Volatile.Read(ref count).Should().Be(0);
    }
}
