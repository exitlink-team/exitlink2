using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

namespace ExitLink.Web.Services;

internal static class RealityTargets
{
    internal sealed record Preset(string Name, string Host);
    internal sealed record Match(Preset Site, int Milliseconds);

    // 仅连接内置站点，不接受来自表单的检测地址。
    public static IReadOnlyList<Preset> Presets { get; } =
    [
        new("Apple", "www.apple.com"),
        new("Cloudflare", "www.cloudflare.com"),
        new("Amazon", "www.amazon.com")
    ];

    public const string Hint = "选择站点可自动填写下方两项。自动检测会由服务器连接这三个站点，选出支持 TLS 1.3 和 HTTP/2 的最快站点。";
    public const string Unavailable = "未检测到可用站点，已保留原值。请重试或手动填写。";

    public static Task<Match?> DetectAsync(CancellationToken ct) => DetectAsync(MeasureAsync, ct);

    internal static async Task<Match?> DetectAsync(Func<string, CancellationToken, Task<int?>> measure,
        CancellationToken ct, int timeoutMs = 5000)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        var results = await Task.WhenAll(Presets.Select(CheckAsync));
        ct.ThrowIfCancellationRequested();
        return results.OfType<Match>().MinBy(result => result.Milliseconds);

        async Task<Match?> CheckAsync(Preset site)
        {
            try
            {
                var ms = await measure(site.Host, timeout.Token);
                return ms is int elapsed ? new Match(site, elapsed) : null;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { return null; }
            catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException or NotSupportedException)
            {
                return null;
            }
        }
    }

    private static async Task<int?> MeasureAsync(string host, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        var timer = Stopwatch.StartNew();
        await tcp.ConnectAsync(host, 443, ct);
        using var tls = new SslStream(tcp.GetStream());
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = host,
            EnabledSslProtocols = SslProtocols.Tls13,
            ApplicationProtocols = [SslApplicationProtocol.Http2]
        }, ct);
        return tls.NegotiatedApplicationProtocol == SslApplicationProtocol.Http2 ? (int)timer.ElapsedMilliseconds : null;
    }
}
