using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ExitLink.Web.Services;

internal static class PanelCertificate
{
    public static string Ensure(string directory, IPAddress? publicIp = null)
    {
        var path = Path.Combine(directory, "panel.pfx");
        var publicPath = Path.Combine(directory, "panel.crt");
        var now = DateTimeOffset.UtcNow;
        if (File.Exists(path))
        {
            using var current = X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.EphemeralKeySet);
            if (current.HasPrivateKey && current.NotAfter.ToUniversalTime() > now.AddDays(30) &&
                current.MatchesHostname("127.0.0.1") &&
                (publicIp is null || current.MatchesHostname(publicIp.ToString())))
            {
                File.WriteAllText(publicPath, current.ExportCertificatePem());
                return path;
            }
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        names.AddIpAddress(IPAddress.IPv6Loopback);
        if (publicIp is not null) names.AddIpAddress(publicIp);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(365));
        var temporary = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(temporary, options))
            stream.Write(cert.Export(X509ContentType.Pkcs12));
        File.Move(temporary, path, overwrite: true);
        File.WriteAllText(publicPath, cert.ExportCertificatePem());
        return path;
    }
}
