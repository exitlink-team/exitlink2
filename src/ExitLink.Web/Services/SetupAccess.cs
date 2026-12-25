using System.Net;

namespace ExitLink.Web.Services;

/// <summary>只在安装后的短时间内允许 SSH 来源直接设置。其他浏览器须使用终端提供的专属链接。</summary>
public sealed class SetupAccess(bool publicPanel, IPAddress? installerPeer, long installedAt)
{
    public bool Allows(HttpContext? http)
    {
        if (http is null || !http.Request.IsHttps || http.Connection.LocalIpAddress is not { } local ||
            http.Connection.RemoteIpAddress is not { } peer) return false;

        var request = http.Request;
        if (!string.Equals(request.Headers.Origin, $"https://{request.Host}", StringComparison.OrdinalIgnoreCase) ||
            request.Headers.ContainsKey("Forwarded") || request.Headers.ContainsKey("X-Real-IP") ||
            request.Headers.Keys.Any(name => name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("X-Original-", StringComparison.OrdinalIgnoreCase))) return false;

        if (!publicPanel)
            return IPAddress.IsLoopback(local) && IPAddress.IsLoopback(peer) &&
                request.Host.Host.ToLowerInvariant() is "127.0.0.1" or "localhost" or "[::1]";

        // 不能仅凭 Host、转发头或本机反向代理放行。NAT 下公网 IP 不一定等于服务器网卡地址。
        return installerPeer is not null && peer.Equals(installerPeer) && !IPAddress.IsLoopback(peer) &&
            !IPAddress.IsLoopback(local) && IPAddress.TryParse(request.Host.Host, out var host) &&
            !IPAddress.IsLoopback(host) && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - installedAt is >= 0 and < 900;
    }
}
