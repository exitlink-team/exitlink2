using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ExitLink.Application.Settings;
using ExitLink.Domain.Entities;

namespace ExitLink.Infrastructure.Xray;

/// <summary>
/// HTTPS 入站的证书来源：协议 SettingsJson 里填了 certFile/keyFile 就用指定文件（相对路径以数据目录为基准），
/// 否则在 data/proxy-tls 下自动生成并复用自签证书。启动快照生成和 gRPC 入站重建必须拿到同一组路径。
/// </summary>
public static class ProxyTlsCertificate
{
    public static (string CertFile, string KeyFile) Resolve(Protocol protocol, string dataDirectory, string? publicHost,
        string? proxyCertDomain = null)
    {
        var (certFile, keyFile) = HttpsCertificateSettings.Read(protocol.SettingsJson);
        if (!string.IsNullOrWhiteSpace(certFile) && !string.IsNullOrWhiteSpace(keyFile))
            return (AbsoluteOrRelative(certFile, dataDirectory), AbsoluteOrRelative(keyFile, dataDirectory));

        // 走 DNS-01 签下来的正式证书优先：只要还够 20 天且覆盖目标域名就用它，过期再退回自签。
        var acme = AcmeCertificate(dataDirectory, proxyCertDomain);
        if (acme is not null) return acme.Value;

        return EnsureSelfSigned(dataDirectory, protocol.InboundTag, publicHost);
    }

    public static (string CertFile, string KeyFile)? AcmeCertificate(string dataDirectory, string? domain)
    {
        var dir = Path.Combine(dataDirectory, "proxy-tls");
        var certPath = Path.Combine(dir, "le.crt");
        var keyPath = Path.Combine(dir, "le.key");
        if (!File.Exists(certPath) || !File.Exists(keyPath)) return null;
        try
        {
            using var cert = X509Certificate2.CreateFromPemFile(certPath, keyPath);
            if (cert.NotAfter.ToUniversalTime() <= DateTimeOffset.UtcNow.AddDays(20)) return null;
            if (!string.IsNullOrWhiteSpace(domain) && !cert.MatchesHostname(domain.Trim())) return null;
            return (certPath, keyPath);
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string AbsoluteOrRelative(string path, string dataDirectory)
        => Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(dataDirectory, path));

    public static (string CertFile, string KeyFile) EnsureSelfSigned(string dataDirectory, string tag, string? publicHost)
    {
        var dir = Path.Combine(dataDirectory, "proxy-tls");
        Directory.CreateDirectory(dir);
        var certPath = Path.Combine(dir, tag + ".crt");
        var keyPath = Path.Combine(dir, tag + ".key");
        var now = DateTimeOffset.UtcNow;

        if (File.Exists(certPath) && File.Exists(keyPath))
        {
            try
            {
                using var current = X509Certificate2.CreateFromPemFile(certPath, keyPath);
                if (current.NotAfter.ToUniversalTime() > now.AddDays(30) && Covers(current, publicHost))
                    return (certPath, keyPath);
            }
            catch (CryptographicException)
            {
                // 文件损坏或被替换：重新生成。
            }
        }

        var cn = Uri.CheckHostName(publicHost) == UriHostNameType.Dns ? publicHost! : "exitlink-proxy";
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={cn}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));

        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        names.AddIpAddress(IPAddress.IPv6Loopback);
        if (Uri.CheckHostName(publicHost) == UriHostNameType.Dns) names.AddDnsName(publicHost!);
        else if (IPAddress.TryParse(publicHost, out var ip)) names.AddIpAddress(ip);
        request.CertificateExtensions.Add(names.Build());

        using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(365));

        Write(certPath, cert.ExportCertificatePem());
        Write(keyPath, rsa.ExportPkcs8PrivateKeyPem());
        return (certPath, keyPath);
    }

    private static bool Covers(X509Certificate2 cert, string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        if (Uri.CheckHostName(host) == UriHostNameType.Dns) return cert.MatchesHostname(host);
        return IPAddress.TryParse(host, out var ip) && cert.MatchesHostname(ip.ToString());
    }

    private static void Write(string path, string pem)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(path, options);
        using var writer = new StreamWriter(stream);
        writer.Write(pem);
    }
}
