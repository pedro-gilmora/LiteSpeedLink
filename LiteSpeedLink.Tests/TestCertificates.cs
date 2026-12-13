using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LiteSpeedLink.Tests;

/// <summary>
/// Certificados de prueba creados en ejecucion: una CA propia y hojas firmadas por ella con SAN (IP o DNS), validos para servidor y
/// cliente. Se recargan desde PFX: SChannel no usa claves efimeras en TLS. Enlazado tambien en LiteSpeedLink.Grains.Tests.
/// </summary>
public static class TestCertificates
{
    static readonly Oid ServerAuth = new("1.3.6.1.5.5.7.3.1"), ClientAuth = new("1.3.6.1.5.5.7.3.2");

    public static X509Certificate2 CreateAuthority(string name = "CN=LSL Test CA")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
        return Reload(created);
    }

    /// <summary>
    /// Hoja firmada por <paramref name="authority"/> con EKU de servidor y de cliente; cada SAN es una IP si se puede leer como tal, si no
    /// un nombre DNS.
    /// </summary>
    public static X509Certificate2 CreateLeaf(X509Certificate2 authority, string name, params string[] subjectAlternativeNames)
        => Create(authority, name, [ServerAuth, ClientAuth], subjectAlternativeNames);

    /// <summary>Como <see cref="CreateLeaf"/> con otra validez (caducado o aun no valido).</summary>
    public static X509Certificate2 CreateLeafValid(X509Certificate2 authority, string name, DateTimeOffset notBefore, DateTimeOffset notAfter,
        params string[] subjectAlternativeNames)
        => Create(authority, name, [ServerAuth, ClientAuth], subjectAlternativeNames, notBefore, notAfter);

    /// <summary>Como <see cref="CreateLeaf"/> pero solo con el EKU de cliente.</summary>
    public static X509Certificate2 CreateClient(X509Certificate2 authority, string name, params string[] subjectAlternativeNames)
        => Create(authority, name, [ClientAuth], subjectAlternativeNames);

    static X509Certificate2 Create(X509Certificate2 authority, string name, OidCollection usages, string[] subjectAlternativeNames,
        DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, false));
        if (subjectAlternativeNames.Length > 0)
        {
            var san = new SubjectAlternativeNameBuilder();
            foreach (string entry in subjectAlternativeNames)
            {
                if (IPAddress.TryParse(entry, out IPAddress? ip)) san.AddIpAddress(ip);
                else san.AddDnsName(entry);
            }

            request.CertificateExtensions.Add(san.Build());
        }

        var serial = new byte[16];
        RandomNumberGenerator.Fill(serial);
        serial[0] &= 0x7F;
        using var issued = request.Create(authority, notBefore ?? DateTimeOffset.UtcNow.AddHours(-1), notAfter ?? DateTimeOffset.UtcNow.AddDays(6), serial);
        using var withKey = issued.CopyWithPrivateKey(key);
        return Reload(withKey);
    }

    /// <summary>Confianza solo en <paramref name="authority"/>, sin revocacion (las CA de prueba no publican CRL).</summary>
    public static X509ChainPolicy TrustOnly(X509Certificate2 authority)
    {
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true,
        };
        policy.CustomTrustStore.Add(authority);
        return policy;
    }

    static X509Certificate2 Reload(X509Certificate2 certificate)
        => X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx, ""), "", X509KeyStorageFlags.Exportable);
}
