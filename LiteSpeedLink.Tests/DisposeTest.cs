using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Client;
using Xunit;

namespace LiteSpeedLink.Tests;

public class DisposeTest
{
    /// <summary>5.6: con el servidor vivo, DisposeAsync no cuelga (el lector se desbloquea al cerrar el socket antes que el canal).</summary>
    [Fact]
    public async Task TcpDisposeDoesNotHang()
    {
        var server = Server.StartTcpServer(0, (op, ctx, _) => ctx.ReturnAsync(ctx.Get<int>()), () => { });
        try
        {
            var client = new TcpConnection(new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)server.LocalEndpoint).Port));
            await AssertDisposeAsync(client);
        }
        finally { server.Stop(); }
    }

    [Fact]
    public async Task UdsDisposeDoesNotHang()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lsl-{Guid.NewGuid():N}.sock");
        using var uds = Server.StartUdsServer(path, (op, ctx, _) => ctx.ReturnAsync(ctx.Get<int>()), () => { });
        await AssertDisposeAsync(new UdsConnection(path));
    }

    private static async Task AssertDisposeAsync(StreamConnection client)
    {
        Assert.Equal(7, await client.GetAsync<int, int>(0, 7, new CancellationTokenSource(3000).Token));
        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// TLS: el par deja de leer, una peticion grande queda a medio volcar (en el pool, con otra llamada en vuelo) y su llamada se cancela;
    /// liberar la conexion no lanza (SslStream rechaza la escritura concurrente del cierre con <see cref="NotSupportedException"/>) y el
    /// par ve el socket cerrado.
    /// </summary>
    [Fact]
    public async Task DisposeWithACancelledWriteStillFlushing()
    {
        using var authority = TestCertificates.CreateAuthority();
        using var hostCert = TestCertificates.CreateLeaf(authority, "host", "127.0.0.1");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var connection = ((IPEndPoint)listener.LocalEndpoint).AsTcpConnection(tls: TlsMode.Server, check: CertificateCheck.Chain,
                chainPolicy: TestCertificates.TrustOnly(authority));
            var accepting = listener.AcceptSocketAsync();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            // Pequena: se vuelca en linea y queda esperando una respuesta que no llega (en vuelo).
            var waiting = connection.GetAsync<int, int>(0, 1, stop.Token).AsTask();
            using var server = await accepting.WaitAsync(TimeSpan.FromSeconds(5));
            await using (var ssl = new SslStream(new NetworkStream(server, ownsSocket: false), leaveInnerStreamOpen: true))
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = hostCert }).WaitAsync(TimeSpan.FromSeconds(5));

                // Sin leer nunca mas: 8 x 3 MB no caben en los buferes del socket y el volcado queda pendiente.
                using var cancel = new CancellationTokenSource(300);
                var payload = new byte[3 * 1024 * 1024];
                var big = Enumerable.Range(0, 8).Select(_ => connection.GetAsync<byte[], int>(0, payload, cancel.Token).AsTask()).ToArray();
                foreach (var call in big)
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call).WaitAsync(TimeSpan.FromSeconds(5));

                await connection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

                Assert.True(await ClosedByClient(server));
                await Assert.ThrowsAnyAsync<Exception>(() => waiting).WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    // Lee del socket hasta fin de flujo (o reset): true si el cliente cerro su lado antes del plazo.
    static async Task<bool> ClosedByClient(Socket server)
    {
        var buffer = new byte[64 * 1024];
        using var deadline = new CancellationTokenSource(5000);
        try
        {
            while (await server.ReceiveAsync(buffer, SocketFlags.None, deadline.Token) > 0) { }
            return true;
        }
        catch (SocketException) { return true; }
        catch (OperationCanceledException) { return false; }
    }
}
