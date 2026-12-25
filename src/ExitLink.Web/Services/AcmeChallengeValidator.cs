using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Certes;
using Certes.Acme;
using Certes.Acme.Resource;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace ExitLink.Web.Services;

/// <summary>申请和续期共用。实际绑定成功后才通知 CA，避免先探测端口再监听的竞态。</summary>
internal sealed class AcmeChallengeValidator(PanelHttpListener http, IPEndPoint tls,
    Func<int, CancellationToken, Task<bool>>? reserved = null)
{
    public async Task ValidateAsync(IPAddress address, IEnumerable<IChallengeContext> challenges,
        ILogger logger, CancellationToken cancellation)
    {
        var offered = challenges.ToArray();
        var httpChallenge = offered.FirstOrDefault(c => c.Type == ChallengeTypes.Http01)
            ?? throw new AcmeException("HTTP-01 unavailable.");
        if (await http.TryServeProofAsync(httpChallenge.Token, httpChallenge.KeyAuthz,
            () => SubmitAsync(httpChallenge, cancellation), cancellation)) return;

        cancellation.ThrowIfCancellationRequested();
        if (reserved is not null && await reserved(tls.Port, cancellation))
            throw new AcmeException("TCP 80 busy; TCP 443 reserved for Xray.");
        logger.LogWarning("TCP {HttpPort} 已占用，尝试 TCP {TlsPort} 的 TLS-ALPN-01 验证。", http.Port, tls.Port);
        var tlsChallenge = offered.FirstOrDefault(c => c.Type == ChallengeTypes.TlsAlpn01)
            ?? throw new AcmeException("TCP 80 busy; TLS-ALPN-01 unavailable.");
        using var certificate = CreateProof(address, tlsChallenge.KeyAuthz);
        await using var listener = PanelHttpListener.BuildListener(tls, listen => ConfigureAlpn(listen, address, certificate));
        if (!await PanelHttpListener.TryStartAsync(listener, cancellation))
            throw new AcmeException("TCP 80 and TCP 443 are both in use.");
        try { await SubmitAsync(tlsChallenge, cancellation); }
        finally { await listener.StopAsync(TimeSpan.FromSeconds(2)); }
    }

    private static async Task SubmitAsync(IChallengeContext challenge, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var result = await challenge.Validate();
        while (result.Status is ChallengeStatus.Pending or ChallengeStatus.Processing)
        {
            await Task.Delay(2000, cancellation);
            result = await challenge.Resource();
        }
        if (result.Status != ChallengeStatus.Valid) throw new AcmeException($"{challenge.Type} validation failed.");
    }

    private static void ConfigureAlpn(ListenOptions listen, IPAddress address, X509Certificate2 certificate)
    {
        var expectedName = string.Join('.', address.GetAddressBytes().Reverse()) + ".in-addr.arpa";
        var context = SslStreamCertificateContext.Create(certificate, null, offline: true);
        listen.UseHttps(new TlsHandshakeCallbackOptions
        {
            HandshakeTimeout = TimeSpan.FromSeconds(5),
            OnConnection = hello =>
            {
                if (!string.Equals(hello.ClientHelloInfo.ServerName?.TrimEnd('.'), expectedName,
                    StringComparison.OrdinalIgnoreCase))
                    throw new AuthenticationException("Unexpected ACME reverse name.");
                return ValueTask.FromResult(new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = context,
                    ApplicationProtocols = [new SslApplicationProtocol("acme-tls/1")],
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    AllowTlsResume = false
                });
            }
        });
        // TLS-ALPN-01 carries no application data. Never run HTTP or panel routes here.
        listen.Use(_ => _ => Task.CompletedTask);
    }

    // RFC 8737 §3 / RFC 8738 §6: exactly one IP SAN and a critical, DER-encoded acmeIdentifier.
    // The ephemeral key and proof never enter the panel's certificate cache.
    private static X509Certificate2 CreateProof(IPAddress address, string keyAuthorization)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={address}", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(address);
        request.CertificateExtensions.Add(san.Build());
        var identifier = new AsnWriter(AsnEncodingRules.DER);
        identifier.WriteOctetString(SHA256.HashData(Encoding.ASCII.GetBytes(keyAuthorization)));
        request.CertificateExtensions.Add(new X509Extension("1.3.6.1.5.5.7.1.31", identifier.Encode(), critical: true));
        var now = DateTimeOffset.UtcNow;
        var proof = request.CreateSelfSigned(now.AddMinutes(-5), now.AddMinutes(10));
        if (!OperatingSystem.IsWindows()) return proof;
        // Windows Schannel requires a key container for server authentication.
        using (proof) return X509CertificateLoader.LoadPkcs12(proof.Export(X509ContentType.Pkcs12), null);
    }
}
