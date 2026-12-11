using System.ComponentModel;
using System.Net;
using System.Security.Cryptography.X509Certificates;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.LiteSpeedLink.Client;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>
/// Contrato del propio cluster, fuera del host LSL del usuario: tramas Raft entre hosts y llamadas de grain de los clientes. TCP con
/// TLS mutuo y validacion por cadena contra la CA del cluster (politica de cadena propia, no el almacen de la maquina).
/// <list type="bullet">
/// <item><see cref="Deliver"/>: tramas de <see cref="Cluster.RaftWire"/> de un par; el remitente es el indice de topologia cuyo nombre
/// coincide con el SAN del certificado autenticado de la conexion, nunca el contenido. Otro epoch o un certificado que no es de
/// ningun host: se descarta y se cuenta.</item>
/// <item><see cref="Invoke"/>: de una unidad replicada, cuerpo <c>[prefijo GrainWire][clave][id de op, 4 bytes LE][argumentos]</c> y
/// respuesta de <see cref="Cluster.GrainWire"/>; de una colocada (<c>[GrainCluster]</c>, <c>Replicas = 1</c>), cuerpo
/// <c>[id de op, 4 bytes LE][argumentos]</c> y respuesta <c>[0][resultado]</c> o <c>[1][mensaje UTF-8]</c> (ver <see cref="PlacedReply"/>).
/// Basta un certificado valido del cluster; un epoch distinto lanza (el router lo trata como perdida).</item>
/// <item><see cref="Read"/>: lectura <c>[ReadOnly]</c> de una unidad replicada, cuerpo <c>[clave][id de op, 4 bytes LE][argumentos]</c> (sin
/// prefijo de sesion) y respuesta de <see cref="Cluster.GrainWire"/>. Una op que no es de lectura responde Failed y no se ejecuta.</item>
/// <item><see cref="Subscribe"/>: suscripcion a una operacion stream; el primer elemento es una respuesta de admision de
/// <see cref="Cluster.GrainWire"/> y los siguientes son eventos o elementos terminales. La cancelacion libera la suscripcion. Su cuerpo
/// (clave y cursor) vive lo que la suscripcion: hasta 64 KB.</item>
/// </list>
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IGrainsPeer : IServiceUnit
{
    [MaxMessageSize(Framing.MaxMessageSize)]
    ValueTask Deliver(long epoch, byte[][] frames);

    [MaxMessageSize(Framing.MaxMessageSize)]
    ValueTask<byte[]> Invoke(long epoch, int unit, byte[] body);

    [MaxMessageSize(Framing.MaxMessageSize)]
    ValueTask<byte[]> Read(long epoch, int unit, byte[] body);

    [MaxMessageSize(64 * 1024), Stream(Batch = 0)]
    IAsyncEnumerable<ReadOnlyMemory<byte>> Subscribe(long epoch, int unit, byte[] body, CancellationToken token);
}

/// <summary>
/// Host generado del contrato. No se arranca con <c>Start</c>: <see cref="PeerListener"/> acepta y autentica cada conexion y la sirve
/// con una instancia propia (<see cref="Session"/> lleva la identidad del par). Publicos solo porque el generador los emite asi:
/// infraestructura del paquete, no API (arrancado con <c>Start</c> no tiene sesion y cada llamada lanza).
/// </summary>
[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.Mutual, Check = CertificateCheck.Chain), ServiceProvider, Transient<IGrainsPeer, PeerEndpoint>]
[EditorBrowsable(EditorBrowsableState.Never)]
public partial class GrainsPeerHost
{
    internal PeerSession? Session { get; init; }
}

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.Mutual, Check = CertificateCheck.Chain), ServiceUnit<IGrainsPeer>, ServiceProvider]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed partial class GrainsPeerLink
{
    /// <summary>
    /// Id de LSL de <see cref="IGrainsPeer.Invoke"/> (FNV-1a de su firma; el que usa <c>GrainsPeer.InvokeAsync</c> generado). Las llamadas
    /// colocadas escriben el cuerpo en la trama y leen la respuesta del buffer del transporte, sin los arrays de la peticion y la
    /// respuesta. Copiado a mano: el generador no emite el id como constante (solo como literal dentro de cada llamada).
    /// <c>PlacedRouterTest.PlacedCallsMatchTheGeneratedInvokeAndConnection</c> fija este id, el formato de <c>PlacedRequest</c> y
    /// <see cref="Connection"/> contra el cliente generado.
    /// </summary>
    internal const long InvokeOpId = -652525487;

    /// <summary>
    /// Id de LSL de <see cref="IGrainsPeer.Read"/>, copiado a mano como <see cref="InvokeOpId"/> (las llamadas y lecturas replicadas
    /// escriben tambien el cuerpo en la trama). <c>PlacedRouterTest.ReplicatedCallsMatchTheGeneratedInvokeAndRead</c> lo fija.
    /// </summary>
    internal const long ReadOpId = -188125015;

    /// <summary>La conexion del cliente generado (su campo <c>__connection</c>).</summary>
    internal Client.TcpConnection Connection => __connection;

    // La misma conexion que el constructor generado (TLS mutuo, cadena, limites por operacion) con el plazo de connect + handshake del
    // cluster (un host recien caido no retiene la llamada los ~2 s que Windows reintenta el SYN rechazado), o en texto plano
    // (GrainsOptions.Plaintext): el TLS es del transporte, no del contrato, y el host lo sirve PeerListener.
    GrainsPeerLink(Client.TcpConnection connection) => __connection = connection;

    internal static GrainsPeerLink Connect(string address, ClusterCredentials credentials)
    {
        (string host, int port) = GrainsAddress.Parse(address);
        return new(new Client.TcpConnection(new DnsEndPoint(host, port), credentials.Certificate, coalesceStreams: false, tls: credentials.Plaintext ? TlsMode.None : TlsMode.Mutual, check: CertificateCheck.Chain,
            maxMessageSize: static id => __MaxMessageSize(id), chainPolicy: credentials.Plaintext ? null : ClusterTrust.Policy(credentials.TrustedCas),
            connectTimeoutMs: credentials.ConnectTimeoutMs) { KeepAlive = credentials.KeepAlive, MaxStreamBufferBytes = Framing.MaxFrameSize + 32, FailFastOnRefused = true });
    }
}

/// <summary>
/// Credenciales del cluster de un extremo: TLS mutuo (certificado propio y CA del cluster) o texto plano, solo si las opciones lo
/// declaran (<see cref="GrainsOptions.Plaintext"/>, puesto en codigo por <see cref="GrainsSetup.Plaintext"/> o
/// <see cref="GrainsClient.CreatePlaintext"/>): un certificado que falta nunca degrada a texto plano.
/// </summary>
internal sealed class ClusterCredentials
{
    ClusterCredentials(X509Certificate2? certificate, X509Certificate2? clusterCa, X509Certificate2[] otherCas, GrainsOptions options)
        => (Certificate, ClusterCa, TrustedCas, ConnectTimeoutMs, KeepAlive) =
            (certificate, clusterCa, clusterCa is null ? [] : [clusterCa, .. otherCas], options.ConnectTimeoutMs, KeepAliveOf(options));

    public X509Certificate2? Certificate { get; }

    public X509Certificate2? ClusterCa { get; }

    /// <summary>Raices de confianza: la CA del cluster y las demas que se acepten mientras se rota (vacio en texto plano).</summary>
    public X509Certificate2[] TrustedCas { get; }

    public int ConnectTimeoutMs { get; }

    /// <summary>De <see cref="GrainsOptions.KeepAliveTimeSeconds"/> y siguientes; null si esta desactivado (0).</summary>
    public TcpKeepAlive? KeepAlive { get; }

    public bool Plaintext => ClusterCa is null;

    static TcpKeepAlive? KeepAliveOf(GrainsOptions options)
    {
        if (options.KeepAliveTimeSeconds == 0) return null;
        if (options.KeepAliveTimeSeconds < 0 || options.KeepAliveIntervalSeconds <= 0 || options.KeepAliveRetryCount <= 0)
            throw new ArgumentException($"Grains keepalive needs positive values or KeepAliveTimeSeconds = 0 (was {options.KeepAliveTimeSeconds} s, every {options.KeepAliveIntervalSeconds} s, {options.KeepAliveRetryCount} probes).");
        return new TcpKeepAlive(options.KeepAliveTimeSeconds, options.KeepAliveIntervalSeconds, options.KeepAliveRetryCount);
    }

    public static ClusterCredentials Of(GrainsOptions options, X509Certificate2? certificate, X509Certificate2? clusterCa, bool host,
        IEnumerable<X509Certificate2>? otherCas = null)
    {
        if (options.ConnectTimeoutMs <= 0) throw new ArgumentException($"Grains.ConnectTimeoutMs must be positive (was {options.ConnectTimeoutMs}).");
        X509Certificate2[] others = otherCas is null ? [] : [.. otherCas];
        if (options.Plaintext)
        {
            if (certificate is not null || clusterCa is not null || others.Length > 0)
                throw new ArgumentException("Plaintext grains options (GrainsSetup.Plaintext, GrainsClient.CreatePlaintext) take no certificates.");
            return new(null, null, [], options);
        }

        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(clusterCa);
        if (Array.IndexOf(others, null) >= 0) throw new ArgumentException("Other cluster CAs can't be null.", nameof(otherCas));
        if (!certificate.HasPrivateKey)
            throw new ArgumentException($"The {(host ? "host" : "client")} certificate '{certificate.Subject}' has no private key.", nameof(certificate));
        return new(certificate, clusterCa, others, options);
    }
}

// Transitorio: una instancia por llamada. Si el host generado abre un ambito por llamada, la sesion esta en su raiz (la instancia
// de la conexion), no en el ambito.
internal sealed class PeerEndpoint(GrainsPeerHost host) : IGrainsPeer
{
    public ValueTask Deliver(long epoch, byte[][] frames)
    {
        PeerSession session = Session();
        session.Sink.OnDeliver(session.Peer, epoch, frames);
        return default;
    }

    public ValueTask<byte[]> Invoke(long epoch, int unit, byte[] body) => Session().Sink.OnInvokeAsync(epoch, unit, body);

    public ValueTask<byte[]> Read(long epoch, int unit, byte[] body) => Session().Sink.OnReadAsync(epoch, unit, body);

    public IAsyncEnumerable<ReadOnlyMemory<byte>> Subscribe(long epoch, int unit, byte[] body, CancellationToken token) =>
        Session().Sink.OnSubscribe(epoch, unit, body, token);

    PeerSession Session() => host.Root.Session ?? throw new InvalidOperationException("GrainsPeerHost is served by GrainsNode only.");
}

// Peer: indice de topologia del certificado del par, o -1 si no es el de ningun host (un cliente). P4: sin identidad se vuelve a buscar en
// cada uso, con la lista vigente: un host anadido que conecto antes de que este host aplicara la lista nueva se reconoce despues.
internal sealed class PeerSession(IPeerSink sink, Func<int> identify)
{
    int _peer = identify();

    public IPeerSink Sink => sink;

    public int Peer => _peer >= 0 ? _peer : _peer = identify();
}

// Formateadores del contrato sin MakeGenericType (Native AOT), registrados antes de usarlo en cualquiera de los dos lados.
internal static class PeerWire
{
    static PeerWire()
    {
        MemoryPack.MemoryPackFormatterProvider.Register(new MemoryPack.Formatters.ArrayFormatter<byte[]>());
        MemoryPack.MemoryPackFormatterProvider.Register(new MemoryPack.Formatters.ValueTupleFormatter<long, int, byte[]>());
        MemoryPack.MemoryPackFormatterProvider.Register(new MemoryPack.Formatters.ReadOnlyMemoryFormatter<byte>());
    }

    internal static void Ensure()
    {
    }
}

internal interface IPeerSink
{
    void OnDeliver(int peer, long epoch, byte[][] frames);

    ValueTask<byte[]> OnInvokeAsync(long epoch, int unit, byte[] body);

    ValueTask<byte[]> OnReadAsync(long epoch, int unit, byte[] body);

    IAsyncEnumerable<ReadOnlyMemory<byte>> OnSubscribe(long epoch, int unit, byte[] body, CancellationToken token);
}
