using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LocalShare.Core;

/// <summary>
/// Trajni identitet uređaja: samopotpisani certifikat. Id je SHA-256 otisak certifikata,
/// pa se ne može lažirati bez privatnog ključa.
/// </summary>
public sealed class DeviceIdentity : IDisposable
{
    public X509Certificate2 Certificate { get; }
    public string Id { get; }

    private DeviceIdentity(X509Certificate2 certificate)
    {
        Certificate = certificate;
        Id = IdOf(certificate);
    }

    public static string IdOf(X509Certificate certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.GetRawCertData()));

    public static DeviceIdentity LoadOrCreate(string dataDir)
    {
        var file = Path.Combine(dataDir, "identitet.bin");
        if (File.Exists(file))
        {
            try
            {
                return new DeviceIdentity(Import(Unprotect(File.ReadAllBytes(file))));
            }
            catch (CryptographicException)
            {
                // Datoteka je oštećena ili kopirana s drugog računala. Čuvamo je i radimo novi identitet;
                // druga računala će tražiti ponovno uparivanje.
                File.Move(file, file + ".neispravno", overwrite: true);
            }
        }

        var pfx = CreatePfx();
        var temp = file + ".tmp";
        File.WriteAllBytes(temp, Protect(pfx));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, file, overwrite: true);
        return new DeviceIdentity(Import(pfx));
    }

    private static byte[] CreatePfx()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=LocalShare", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], false));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(50));
        return cert.Export(X509ContentType.Pfx);
    }

    // Bez EphemeralKeySet: Windows (Schannel) takav ključ ne može koristiti za TLS.
    private static X509Certificate2 Import(byte[] pfx) => X509CertificateLoader.LoadPkcs12(pfx, null);

    private static byte[] Protect(byte[] data) => OperatingSystem.IsWindows()
        ? ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser) : data;

    private static byte[] Unprotect(byte[] data) => OperatingSystem.IsWindows()
        ? ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser) : data;

    public void Dispose() => Certificate.Dispose();
}
