using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

using BenchmarkDotNet.Attributes;

using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Client;

namespace LiteSpeedLink.Benchmarks.Scenarios;

/// <summary>PL-4: una conexion TCP con TLS mutuo y pin por operacion (connect, handshake, una llamada y cierre) contra un host de LSL.</summary>
/// <remarks>
/// 32 invocaciones por iteracion: cada una deja un puerto efimero en TIME_WAIT, y con el piloto automatico (~170 por iteracion) varias corridas
/// seguidas agotaban los puertos (SocketException 10048).
/// </remarks>
[MemoryDiagnoser]
[InvocationCount(32)]
public class TlsConnectBenchmarks
{
    private X509Certificate2 _cert = null!;
    private TcpListener _server = null!;
    private DnsEndPoint _endpoint = null!;

    [GlobalSetup]
    public void Setup()
    {
        _cert = Constants.GetDevCert();
        _server = Server.StartTcpServer(0, (op, ctx, _) => ctx.ReturnAsync(ctx.Get<int>() + 1), () => { }, _cert, tls: TlsMode.Mutual, check: CertificateCheck.Pinned);
        _endpoint = new DnsEndPoint("localhost", ((IPEndPoint)_server.LocalEndpoint).Port);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _server.Stop();
        _cert.Dispose();
    }

    [Benchmark]
    public async Task<int> ConnectTls()
    {
        await using var connection = _endpoint.AsTcpConnection(_cert, TlsMode.Mutual, CertificateCheck.Pinned);
        return await connection.GetAsync<int, int>(0, 1);
    }
}
