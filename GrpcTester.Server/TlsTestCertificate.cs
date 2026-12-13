using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace GrpcTester.Server;

internal static class TlsTestCertificate
{
    public static X509Certificate2 Create()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var now = DateTimeOffset.UtcNow;
        var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(7));
        if (!OperatingSystem.IsWindows()) return certificate;

        // Schannel needs a key in the Windows key store. A non-persisted PFX import ties its lifetime to the certificate.
        using (certificate)
        {
            var pkcs12 = certificate.Export(X509ContentType.Pkcs12);
            try { return X509CertificateLoader.LoadPkcs12(pkcs12, null, X509KeyStorageFlags.UserKeySet); }
            finally { CryptographicOperations.ZeroMemory(pkcs12); }
        }
    }

    public static string WritePublicCertificate(X509Certificate2 certificate)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "tls-test");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "localhost.cer");
        File.WriteAllBytes(path, certificate.RawData);
        return path;
    }
}
