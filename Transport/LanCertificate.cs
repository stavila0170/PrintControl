using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PrintControl;

internal static class LanCertificate
{
    public static X509Certificate2 Open(IPAddress ip)
    {
        var name = $"PrintControl LAN {ip}";
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        var matches = store.Certificates.Find(X509FindType.FindBySubjectDistinguishedName, "CN=" + name, validOnly: false);
        var current = matches.Cast<X509Certificate2>().Where(cert => cert.HasPrivateKey &&
                cert.NotBefore <= DateTime.Now && cert.NotAfter > DateTime.Now)
            .OrderByDescending(cert => cert.NotAfter).FirstOrDefault();
        foreach (var certificate in matches)
        {
            if (certificate != current) certificate.Dispose();
        }
        if (current is not null) return current;

        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(ip);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1));
        var pfx = generated.Export(X509ContentType.Pfx);
        try
        {
            var persisted = new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
            store.Add(persisted);
            return persisted;
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }
}
