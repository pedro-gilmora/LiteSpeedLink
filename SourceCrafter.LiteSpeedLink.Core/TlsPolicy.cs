using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SourceCrafter.LiteSpeedLink;

/// <summary>
/// Opciones TLS construidas una vez por servidor o cliente (no por conexion) a partir de lo que el generador fija en
/// compilacion (<see cref="TlsMode"/>, <see cref="CertificateCheck"/>). El pinning compara SHA-256 en la pila, sin asignar.
/// </summary>
public static class TlsPolicy
{
    private const int Sha256Size = 32;

    /// <summary>
    /// Versiones de TLS por defecto en Tcp, Kestrel y el puerto de pares de grains: el handshake elige 1.3 cuando los dos extremos lo tienen y
    /// 1.2 si alguno no (Windows 10, Windows Server 2019, macOS como host), sin degradacion posible. Explicitas y no <see cref="SslProtocols.None"/> (lo que
    /// diga el SO): en Windows antiguos el SO aun acepta TLS 1.0/1.1. <see cref="TlsVersion.Tls13"/> deja solo 1.3.
    /// </summary>
    public const SslProtocols DefaultProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;

    /// <summary>Versiones que admite un extremo con <paramref name="minTls"/>.</summary>
    public static SslProtocols Protocols(TlsVersion minTls) => minTls is TlsVersion.Tls13 ? SslProtocols.Tls13 : DefaultProtocols;

    /// <summary>
    /// <c>null</c> = sin TLS (<see cref="TlsMode.None"/>, o <see cref="TlsMode.Default"/> sin certificado). Llamar una vez por listener: las opciones
    /// llevan el contexto del certificado ya armado sin red (los intermedios del certificado del host tienen que estar en la maquina).
    /// </summary>
    public static SslServerAuthenticationOptions? ForServer(X509Certificate2? certificate, TlsMode tls, CertificateCheck check, SslProtocols protocols)
    {
        if (tls is TlsMode.None || (tls is TlsMode.Default && certificate is null)) return null;

        ArgumentNullException.ThrowIfNull(certificate);

        // Fallo al arrancar y no en cada handshake: sin clave privada SslStream no puede presentar el certificado.
        if (!certificate.HasPrivateKey) throw new ArgumentException($"The server certificate '{certificate.Subject}' has no private key.", nameof(certificate));

        bool mutual = tls is not TlsMode.Server;

        return new()
        {
            // Una vez por listener (ForServer corre al arrancar el servidor): con solo ServerCertificate, SslStream arma este contexto, cadena
            // incluida, en cada handshake. Offline: la cadena propia se arma con lo que hay en la maquina (los intermedios del certificado del
            // host tienen que estar instalados; no se descargan); QUIC ahora envia los que encuentra.
            ServerCertificateContext = SslStreamCertificateContext.Create(certificate, additionalCertificates: null, offline: true),
            EnabledSslProtocols = protocols,
            ApplicationProtocols = [Constants.protocol, Constants.protocolStream],
            ClientCertificateRequired = mutual,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            // Con pin los errores de cadena del cliente no cuentan: se calcula sin red. SslStream (TCP) ya no descarga en el servidor; QUIC si
            // lo haria sin esta politica (un certificado ajeno podria hacer que el host descargue).
            CertificateChainPolicy = mutual && check is CertificateCheck.Pinned
                ? new X509ChainPolicy { RevocationMode = X509RevocationMode.NoCheck, DisableCertificateDownloads = true }
                : null,
            RemoteCertificateValidationCallback = mutual ? Validator(certificate, check) : null
        };
    }

    /// <summary>
    /// <c>null</c> = sin TLS. <paramref name="certificate"/> es el pin y, en <see cref="TlsMode.Mutual"/>, el certificado del cliente.
    /// <paramref name="chainPolicy"/>: politica de cadena propia (p. ej. <see cref="X509ChainTrustMode.CustomRootTrust"/> con la CA de un
    /// cluster) con la que se calcula el resultado de cadena que validan <see cref="CertificateCheck.Chain"/> y
    /// <see cref="CertificateCheck.ChainOrPinned"/>; sin ella, el almacen de la maquina. Si se pasa, manda entera: sustituye a los valores
    /// por defecto de revocacion (aqui <see cref="X509RevocationMode.NoCheck"/>) y de descarga de certificados, asi que fije en ella
    /// <see cref="X509ChainPolicy.RevocationMode"/> y <see cref="X509ChainPolicy.DisableCertificateDownloads"/>.
    /// </summary>
    public static SslClientAuthenticationOptions? ForClient(EndPoint endpoint, X509Certificate2? certificate, TlsMode tls, CertificateCheck check, SslProtocols protocols, List<SslApplicationProtocol>? applicationProtocols = null,
        X509ChainPolicy? chainPolicy = null)
    {
        if (tls is TlsMode.None || (tls is TlsMode.Default && certificate is null)) return null;

        bool mutual = tls is not TlsMode.Server;

        if (mutual)
        {
            ArgumentNullException.ThrowIfNull(certificate);

            if (!certificate.HasPrivateKey) throw new ArgumentException($"The client certificate '{certificate.Subject}' has no private key.", nameof(certificate));
        }

        return new()
        {
            TargetHost = endpoint switch
            {
                DnsEndPoint dns => dns.Host,
                IPEndPoint ip => ip.Address.ToString(),
                _ => throw new ArgumentException($"Unsupported endpoint: [{endpoint}]", nameof(endpoint))
            },
            ClientCertificates = mutual ? [certificate!] : null,
            EnabledSslProtocols = protocols,
            ApplicationProtocols = applicationProtocols,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            CertificateChainPolicy = chainPolicy,
            RemoteCertificateValidationCallback = Validator(certificate, check)
        };
    }

    /// <summary>Firma anterior a <c>chainPolicy</c>, conservada por compatibilidad binaria.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static SslClientAuthenticationOptions? ForClient(EndPoint endpoint, X509Certificate2? certificate, TlsMode tls, CertificateCheck check, SslProtocols protocols, List<SslApplicationProtocol>? applicationProtocols)
        => ForClient(endpoint, certificate, tls, check, protocols, applicationProtocols, null);

    /// <summary>Validacion del certificado remoto segun <paramref name="check"/>; el pin se calcula aqui, una vez.</summary>
    public static RemoteCertificateValidationCallback Validator(X509Certificate2? pinned, CertificateCheck check)
    {
        if (check is CertificateCheck.Chain) return static (_, _, _, errors) => errors == SslPolicyErrors.None;

        ArgumentNullException.ThrowIfNull(pinned);

        byte[] pin = pinned.GetCertHash(HashAlgorithmName.SHA256);

        return check is CertificateCheck.Pinned
            ? (_, remote, _, _) => IsPinned(remote, pin)
            : (_, remote, _, errors) => errors == SslPolicyErrors.None || IsPinned(remote, pin);
    }

    private static bool IsPinned(X509Certificate? remote, byte[] pin)
    {
        Span<byte> hash = stackalloc byte[Sha256Size];

        return remote is not null
            && remote.TryGetCertHash(HashAlgorithmName.SHA256, hash, out int written)
            && hash[..written].SequenceEqual(pin);
    }
}
