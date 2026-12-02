using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Blueipooth.App.Services.WebBridge;

/// <summary>
/// Local root CA (persisted) + short-lived leaf certificate for the iPhone Safari HTTPS endpoint.
/// iOS only exposes the microphone (getUserMedia) to secure contexts, so the user installs this CA
/// once as a profile on the iPhone and enables it in "Certificate Trust Settings".
/// </summary>
internal static class WebBridgeCertificates
{
    private static readonly string StoreDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Blueipooth");

    private static string CaPath => Path.Combine(StoreDir, "iphone-web-ca.pfx");

    public static X509Certificate2 LoadOrCreateRootCa()
    {
        try
        {
            if (File.Exists(CaPath))
            {
                var existing = X509CertificateLoader.LoadPkcs12FromFile(CaPath, null, X509KeyStorageFlags.Exportable);
                if (existing.HasPrivateKey && existing.NotAfter > DateTime.Now.AddDays(30))
                    return existing;
                existing.Dispose();
            }
        }
        catch
        {
            // Corrupted store: regenerate below.
        }

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(
            $"CN=Blueipooth Local CA ({Environment.MachineName}), O=Blueipooth",
            rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));

        using var ca = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        byte[] pfx = ca.Export(X509ContentType.Pkcs12);
        try
        {
            Directory.CreateDirectory(StoreDir);
            File.WriteAllBytes(CaPath, pfx);
        }
        catch
        {
            // Non-fatal: CA will just be regenerated next launch.
        }
        return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
    }

    /// <summary>Leaf server cert (≤ 398 days, serverAuth EKU, IP SANs) as required by iOS.</summary>
    public static X509Certificate2 CreateLeaf(X509Certificate2 ca, IEnumerable<IPAddress> ips)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Blueipooth iPhone Bridge", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddDnsName(Environment.MachineName);
        foreach (var ip in ips.Distinct())
            san.AddIpAddress(ip);
        req.CertificateExtensions.Add(san.Build());

        byte[] serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        var notAfter = DateTimeOffset.UtcNow.AddDays(390);
        var caNotAfter = new DateTimeOffset(ca.NotAfter.ToUniversalTime());
        if (notAfter > caNotAfter) notAfter = caNotAfter;

        using var signed = req.Create(ca, notBefore, notAfter, serial);
        using var withKey = signed.CopyWithPrivateKey(rsa);
        // Re-import through PKCS#12 so SChannel gets a persisted (non-ephemeral) key.
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }
}
