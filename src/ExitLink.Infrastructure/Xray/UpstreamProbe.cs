using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace ExitLink.Infrastructure.Xray;

/// <summary>一次主动探测的结果：TCP 三次握手 + （可选）TLS 握手，各自计时。</summary>
public sealed record UpstreamProbeResult(
    bool TcpOk,
    int TcpMs,
    string? TcpError,
    bool TlsOk,
    int TlsMs,
    string? TlsInfo,
    string? TlsError,
    string? Certificate);

public static class UpstreamProbe
{
    /// <summary>
    /// 对上游地址做连接探测。TLS 只在上游是域名/端口开放的情况下尝试，握手失败不算整体失败——
    /// 很多上游本来就是裸 SOCKS5，没有 TLS，探测结果里会标成「不支持 TLS」而不是故障。
    /// </summary>
    public static async Task<UpstreamProbeResult> RunAsync(string host, int port, TimeSpan tcpTimeout, CancellationToken ct)
    {
        var tcpWatch = Stopwatch.StartNew();
        using var tcp = new TcpClient();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(tcpTimeout);
            await tcp.ConnectAsync(host, port, timeout.Token);
        }
        catch (Exception ex)
        {
            tcpWatch.Stop();
            var raw = ex is OperationCanceledException ? "连接超时" : ex.Message;
            return new UpstreamProbeResult(false, (int)tcpWatch.ElapsedMilliseconds, raw, false, 0, null, null, null);
        }
        tcpWatch.Stop();
        var connectMs = (int)tcpWatch.ElapsedMilliseconds;

        var tlsWatch = Stopwatch.StartNew();
        X509Certificate2? cert = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, tcpTimeout.TotalSeconds)));
            using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false,
                (_, certificate, _, _) => { if (certificate is not null) cert = new X509Certificate2(certificate); return true; });
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.None,
                ApplicationProtocols = [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11]
            }, timeout.Token);
            tlsWatch.Stop();
            var alpn = ssl.NegotiatedApplicationProtocol == default ? "-" : System.Text.Encoding.ASCII.GetString(ssl.NegotiatedApplicationProtocol.Protocol.Span);
            var info = $"{ssl.SslProtocol} / {ssl.NegotiatedCipherSuite} / ALPN {alpn}";
            var certText = DescribeCert(cert);
            return new UpstreamProbeResult(true, connectMs, null, true, (int)tlsWatch.ElapsedMilliseconds, info, null, certText);
        }
        catch (Exception ex)
        {
            tlsWatch.Stop();
            var msg = ex is OperationCanceledException ? "TLS 握手超时" : Shorten(ex.Message, 160);
            // 端口开着但不像 TLS（裸 SOCKS5 / HTTP 代理）时，这里会报「无法识别」之类的协议错误，属正常情况。
            return new UpstreamProbeResult(true, connectMs, null, false, (int)tlsWatch.ElapsedMilliseconds, null, msg, DescribeCert(cert));
        }
    }

    private static string? DescribeCert(X509Certificate2? cert)
    {
        if (cert is null) return null;
        var days = (int)Math.Round((cert.NotAfter - DateTime.Now).TotalDays);
        var subject = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        var issuer = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: true);
        return $"{subject}（签发 {issuer}，到期 {cert.NotAfter:yyyy-MM-dd}，剩 {days} 天）";
    }

    private static string Shorten(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}
