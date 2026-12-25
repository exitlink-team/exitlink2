using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ExitLink.Web.Services;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class PanelCertificateTests
{
    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("1.1.1.1", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("100.127.0.1", false)]
    [InlineData("169.254.0.1", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.0.0", false)]
    [InlineData("192.0.2.7", false)]
    [InlineData("198.51.100.7", false)]
    [InlineData("203.0.113.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("::1", false)]
    public void Acme_OnlyPublicIPv4(string address, bool eligible) =>
        Assert.Equal(eligible, PanelTls.IsPublic(IPAddress.Parse(address)));

    [Fact]
    public void Acme_RenewsAt72HoursAndDoesNotReorderOnEveryStart()
    {
        var now = DateTime.UtcNow;
        Assert.True(PanelTls.RenewalDue(null, now));
        Assert.True(PanelTls.RenewalDue(now.AddMinutes(-1), now));
        Assert.True(PanelTls.RenewalDue(now.AddHours(72), now));
        Assert.False(PanelTls.RenewalDue(now.AddHours(73), now));
        Assert.False(PanelTls.RenewalDue(now.AddHours(160), now));
    }

    [Fact]
    public void Acme_DoesNotOverwriteCacheWithUntrustedCertificate()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var ip = IPAddress.Parse("192.0.2.7");
            var path = PanelCertificate.Ensure(directory.FullName, ip);
            var tls = new PanelTls(directory.FullName, ip, path);
            var cache = Path.Combine(directory.FullName, "panel-acme.pem");
            PanelTls.WritePrivate(cache, "previous");
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=Test", key, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(ip);
            request.CertificateExtensions.Add(names.Build());
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
            var untrusted = cert.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem();
            Assert.Throws<CryptographicException>(() => tls.Activate(untrusted));
            Assert.Null(tls.Expires);
            Assert.Equal("previous", File.ReadAllText(cache));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(cache));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void EnablingPublicAccess_UpdatesSanOnceAndKeepsHealthChecksWorking()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = PanelCertificate.Ensure(directory.FullName);
            var publicIp = System.Net.IPAddress.Parse("192.0.2.7");
            using var local = X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.EphemeralKeySet);
            Assert.False(local.MatchesHostname(publicIp.ToString()));
            PanelCertificate.Ensure(directory.FullName, publicIp);
            using var upgraded = X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.EphemeralKeySet);
            Assert.True(upgraded.MatchesHostname(publicIp.ToString()));
            Assert.True(upgraded.MatchesHostname("127.0.0.1"));
            PanelCertificate.Ensure(directory.FullName, publicIp);
            Assert.Equal(upgraded.ExportCertificatePem(), File.ReadAllText(Path.Combine(directory.FullName, "panel.crt")));
            PanelCertificate.Ensure(directory.FullName, System.Net.IPAddress.Parse("192.0.2.9"));
            using var changed = X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.EphemeralKeySet);
            Assert.True(changed.MatchesHostname("192.0.2.9"));
            Assert.False(changed.MatchesHostname(publicIp.ToString()));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void DefaultCertificate_MatchesLoopbackAndSurvivesRestart()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = PanelCertificate.Ensure(directory.FullName);
            using var cert = X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.EphemeralKeySet);
            Assert.True(cert.HasPrivateKey);
            Assert.True(cert.MatchesHostname("127.0.0.1"));
            Assert.True(cert.MatchesHostname("localhost"));
            Assert.False(cert.MatchesHostname("example.org"));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));

            PanelCertificate.Ensure(directory.FullName);
            var pem = File.ReadAllText(Path.Combine(directory.FullName, "panel.crt"));
            Assert.Equal(cert.ExportCertificatePem(), pem);
        }
        finally { directory.Delete(recursive: true); }
    }
}
