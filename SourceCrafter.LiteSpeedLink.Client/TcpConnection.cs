using System.ComponentModel;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace SourceCrafter.LiteSpeedLink.Client;

/// <summary>
/// <paramref name="cert"/>: pin del servidor y, en TLS mutuo, el certificado del cliente. <paramref name="tls"/>/<paramref name="check"/>/<paramref name="minTls"/>
/// los fija el cliente generado en compilacion; las opciones TLS se construyen una vez, no en cada reconexion. <paramref name="chainPolicy"/>: ver
/// <see cref="TlsPolicy.ForClient"/>. <paramref name="connectTimeoutMs"/>: plazo de connect + handshake TLS de cada (re)conexion
/// (<see cref="DefaultConnectTimeoutMs"/>, el mismo que el host da al handshake); al vencer, la llamada lanza <see cref="TimeoutException"/>.
/// </summary>
public sealed class TcpConnection(EndPoint endpoint, X509Certificate2? cert = default, bool coalesceStreams = true, TlsMode tls = TlsMode.Default, CertificateCheck check = CertificateCheck.Pinned,
    Func<long, int>? maxMessageSize = null, ClientContinuations continuations = ClientContinuations.PerRead, X509ChainPolicy? chainPolicy = null,
    int connectTimeoutMs = TcpConnection.DefaultConnectTimeoutMs, TlsVersion minTls = TlsVersion.Tls12) : StreamConnection(coalesceStreams, maxMessageSize, continuations)
{
    /// <summary>Igual que <c>Server.TlsHandshakeTimeoutMs</c>: un host que acepta y no completa el handshake no retiene la conexion.</summary>
    public const int DefaultConnectTimeoutMs = 10_000;

    /// <summary>Firma anterior a <c>chainPolicy</c>/<c>connectTimeoutMs</c>, conservada por compatibilidad binaria.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public TcpConnection(EndPoint endpoint, X509Certificate2? cert, bool coalesceStreams, TlsMode tls, CertificateCheck check, Func<long, int>? maxMessageSize, ClientContinuations continuations)
        : this(endpoint, cert, coalesceStreams, tls, check, maxMessageSize, continuations, null, DefaultConnectTimeoutMs)
    {
    }

    /// <summary>Firma anterior a <c>minTls</c>, conservada por compatibilidad binaria.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public TcpConnection(EndPoint endpoint, X509Certificate2? cert, bool coalesceStreams, TlsMode tls, CertificateCheck check, Func<long, int>? maxMessageSize, ClientContinuations continuations,
        X509ChainPolicy? chainPolicy, int connectTimeoutMs)
        : this(endpoint, cert, coalesceStreams, tls, check, maxMessageSize, continuations, chainPolicy, connectTimeoutMs, TlsVersion.Tls12)
    {
    }

    private readonly SslClientAuthenticationOptions? _tls = TlsPolicy.ForClient(endpoint, cert, tls, check, TlsPolicy.Protocols(minTls), chainPolicy: chainPolicy);
    private readonly int _connectTimeoutMs = connectTimeoutMs > 0 ? connectTimeoutMs : throw new ArgumentOutOfRangeException(nameof(connectTimeoutMs));
    // El cliente que se abre o el ya abierto: Close lo libera en cualquier momento, tambien a mitad del connect o del handshake.
    private TcpClient? _client;

    /// <summary>TCP keepalive de cada (re)conexion (ver <see cref="TcpKeepAlive"/>); null (por defecto): el del SO, desactivado.</summary>
    public TcpKeepAlive? KeepAlive { get; init; }

    /// <summary>
    /// Un connect rechazado (puerto sin listener) falla en el acto tambien en Windows, que si no reintenta el SYN ~2 s tras el RST (Linux ya
    /// falla en el acto). Sin retransmisiones de SYN: un SYN perdido no se reintenta dentro de este connect (la primera retransmision iria
    /// al RTO inicial de Windows, 1 s), asi que es para plazos de connect cortos con reintento propio, como los enlaces entre hosts de
    /// grains (250 ms por defecto: el connect ya vencia antes de esa retransmision). false por defecto.
    /// </summary>
    public bool FailFastOnRefused { get; init; }

    // SIO_TCP_INITIAL_RTO con TCP_INITIAL_RTO_PARAMETERS { Rtt = TCP_INITIAL_RTO_UNSPECIFIED_RTT, MaxSynRetransmissions =
    // TCP_INITIAL_RTO_NO_SYN_RETRANSMISSIONS }.
    private const int SioTcpInitialRto = unchecked((int)0x98000011);
    private static readonly byte[] s_noSynRetransmissions = [0xFF, 0xFF, 0xFE, 0x00];

    private protected override async Task<(Stream, string)> OpenAsync(CancellationToken token)
    {
        var client = new TcpClient { NoDelay = true };
        Volatile.Write(ref _client, client);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(_connectTimeoutMs);
        try
        {
            if (KeepAlive is { } keepAlive) keepAlive.Apply(client.Client);
            if (FailFastOnRefused && OperatingSystem.IsWindows()) client.Client.IOControl(SioTcpInitialRto, s_noSynRetransmissions, null);

            switch (endpoint)
            {
                case DnsEndPoint { Host: string host, Port: int port }:
                    await client.ConnectAsync(host, port, deadline.Token).ConfigureAwait(false);
                    break;

                case IPEndPoint ip:
                    await client.ConnectAsync(ip, deadline.Token).ConfigureAwait(false);
                    break;

                default:
                    throw new Exception($"Unsupported endpoint: [{endpoint}]");
            }

            Stream stream = client.GetStream();

            if (_tls is not null)
            {
                var ssl = new SslStream(stream, false);

                await ssl.AuthenticateAsClientAsync(_tls, deadline.Token).ConfigureAwait(false);

                stream = ssl;
            }

            return (stream, endpoint.ToString()!);
        }
        catch (Exception ex)
        {
            client.Dispose();
            if (deadline.IsCancellationRequested && !token.IsCancellationRequested)
                throw new TimeoutException($"Connecting to [{endpoint}] did not complete within {_connectTimeoutMs} ms.", ex);
            throw;
        }
    }

    private protected override void Close() => Volatile.Read(ref _client)?.Dispose();
}