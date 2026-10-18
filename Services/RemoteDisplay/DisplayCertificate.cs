using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Kil0bitSystemMonitor.Services.RemoteDisplay;

/// <summary>
/// The display link's own TLS certificate: created once, kept DPAPI-protected for this Windows
/// user, so a phone that pinned it at pairing keeps trusting the same PC.
/// </summary>
public static class DisplayCertificate
{
    private static readonly byte[] Entropy = "MicaStats.RemoteDisplay"u8.ToArray();

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MicaStats", "remote-display.cert");

    public static X509Certificate2 LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                byte[] pfx = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
                var loaded = Load(pfx);
                if (loaded.NotAfter > DateTime.Now.AddDays(30)) return loaded;
                loaded.Dispose();
            }
            catch (CryptographicException)
            {
                // Another Windows user's file or a damaged one: make a new certificate; phones pair again.
            }
        }

        byte[] created = Create();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, ProtectedData.Protect(created, Entropy, DataProtectionScope.CurrentUser));
        return Load(created);
    }

    /// <summary>The SHA-256 of the certificate, the value a phone pins.</summary>
    public static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.RawData));

    private static byte[] Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=MicaStats Display", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        return certificate.Export(X509ContentType.Pfx);
    }

    // SChannel needs a key it can open, so the key is not ephemeral.
    private static X509Certificate2 Load(byte[] pfx) => new(pfx, (string?)null, X509KeyStorageFlags.UserKeySet);
}
