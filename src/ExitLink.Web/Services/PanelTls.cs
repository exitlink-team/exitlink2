using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace ExitLink.Web.Services;

/// <summary>只在 TLS 握手时取快照；已建立的连接和 Xray 均不参与换证。</summary>
internal sealed class PanelTls(string directory, IPAddress address, string fallbackPath)
{
    private readonly SslStreamCertificateContext fallback = SslStreamCertificateContext.Create(
        X509CertificateLoader.LoadPkcs12FromFile(fallbackPath, null,
            OperatingSystem.IsWindows() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet),
        null, offline: true);
    private volatile SslStreamCertificateContext? active;
    private readonly string cache = Path.Combine(directory, "panel-acme.pem");
    public string AccountFile { get; } = Path.Combine(directory, "acme-account.pem");
    public IPAddress Address { get; } = address;
    public DateTime? Expires => active?.TargetCertificate.NotAfter.ToUniversalTime();

    public static bool IsPublic(IPAddress ip) => ip.GetAddressBytes() switch
    {
        [0 or 10 or 127 or >= 224, _, _, _] or [100, >= 64 and <= 127, _, _] or
        [169, 254, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or
        [192, 0, 0 or 2, _] or [192, 88, 99, _] or [198, 18 or 19, _, _] or
        [198, 51, 100, _] or [203, 0, 113, _] => false,
        [_, _, _, _] => true,
        _ => false
    };

    public static bool RenewalDue(DateTime? expires, DateTime now) =>
        expires is null || expires <= now.AddHours(72);

    // IP 地址访问通常没有 SNI。根据本地套接字区分公网和 127.0.0.1 健康检查。
    public ValueTask<SslServerAuthenticationOptions> Handshake(TlsHandshakeCallbackContext hello)
    {
        var local = (hello.Connection.LocalEndPoint as IPEndPoint)?.Address;
        var snapshot = active;
        var usePublic = local is not null && !IPAddress.IsLoopback(local) && snapshot is not null &&
            snapshot.TargetCertificate.NotAfter.ToUniversalTime() > DateTime.UtcNow;
        return ValueTask.FromResult(new SslServerAuthenticationOptions
        {
            ServerCertificateContext = usePublic ? snapshot : fallback,
            ApplicationProtocols = [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11]
        });
    }

    public void Restore()
    {
        if (File.Exists(cache)) active = Validate(File.ReadAllText(cache));
    }

    public void Activate(string pem)
    {
        var next = Validate(pem);
        WritePrivate(cache, pem);
        active = next;
    }

    private SslStreamCertificateContext Validate(string pem)
    {
        var leaf = X509Certificate2.CreateFromPem(pem, pem);
        var issuers = new X509Certificate2Collection();
        issuers.ImportFromPem(pem);
        issuers.Remove(issuers[0]);
        using var chain = new X509Chain();
        chain.ChainPolicy.ExtraStore.AddRange(issuers);
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        if (!leaf.MatchesHostname(Address.ToString()) || !chain.Build(leaf))
            throw new CryptographicException("IP certificate or issuer chain is invalid.");
        return SslStreamCertificateContext.Create(leaf, issuers, offline: true);
    }

    public static void WritePrivate(string path, string text)
    {
        var tmp = path + "." + Path.GetRandomFileName();
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var writer = new StreamWriter(tmp, options)) writer.Write(text);
            File.Move(tmp, path, overwrite: true);
        }
        finally { File.Delete(tmp); }
    }
}
