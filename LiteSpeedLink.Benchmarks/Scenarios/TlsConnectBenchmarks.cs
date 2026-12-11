using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

using BenchmarkDotNet.Attributes;

using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Client;

namespace LiteSpeedLink.Benchmarks.Scenarios;

/// <summary>
/// TCP con TLS mutuo y pin contra un host de LSL. PL-4 (<see cref="ConnectTls"/>): una conexion por operacion (connect, handshake, una llamada y
/// cierre). PL-3 (<see cref="TlsLargeResponse"/>): una respuesta de ~1 MB que el serializador escribe a trozos, por una conexion abierta.
/// </summary>
/// <remarks>
/// 32 invocaciones por iteracion: cada conexion deja un puerto efimero en TIME_WAIT, y con el piloto automatico (~170 por iteracion) varias
/// corridas seguidas agotaban los puertos (SocketException 10048).
/// </remarks>
[MemoryDiagnoser]
[InvocationCount(32)]
public class TlsConnectBenchmarks
{
    private static readonly string[] Items = [.. Enumerable.Range(0, 10_000).Select(i => new string((char)('a' + i % 26), 100))];

    private X509Certificate2 _cert = null!;
    private TcpListener _server = null!;
    private DnsEndPoint _endpoint = null!;
    private TcpConnection _open = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        _cert = Constants.GetDevCert();
        _server = Server.StartTcpServer(0, (op, ctx, _) => op == 0 ? ctx.ReturnAsync(ctx.Get<int>() + 1) : ctx.ReturnAsync(Items), () => { },
            _cert, tls: TlsMode.Mutual, check: CertificateCheck.Pinned);
        _endpoint = new DnsEndPoint("localhost", ((IPEndPoint)_server.LocalEndpoint).Port);
        _open = _endpoint.AsTcpConnection(_cert, TlsMode.Mutual, CertificateCheck.Pinned);
        await TlsLargeResponse();
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _open.DisposeAsync();
        _server.Stop();
        _cert.Dispose();
    }

    [Benchmark]
    public async Task<int> ConnectTls()
    {
        await using var connection = _endpoint.AsTcpConnection(_cert, TlsMode.Mutual, CertificateCheck.Pinned);
        return await connection.GetAsync<int, int>(0, 1);
    }

    [Benchmark]
    public async Task<int> TlsLargeResponse() => (await _open.GetAsync<int, string[]>(1, 0))!.Length;
}