using System.Net;
using Microsoft.EntityFrameworkCore;
using ExitLink.Application.Data;

namespace ExitLink.Web.Services;

/// <summary>
/// 面板入口 IP 白名单：在「运维设置」里填了 IP / CIDR 之后，只有这些来源能打开面板（订阅 /sub 和自测页不受影响）。
/// 白名单留空等于不限制，避免填错把自己锁在门外。
/// </summary>
public static class AdminIpGuard
{
    private static readonly string[] OpenPrefixes = ["/sub", "/check", "/me", "/_framework", "/_content", "/_blazor", "/css", "/js", "/lib", "/favicon"];
    private static (string Raw, string[] Rules, bool LanOnly, DateTime LoadedAt) _cache;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    public static bool ShouldGuard(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "/";
        return !OpenPrefixes.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    public static async Task InvokeAsync(HttpContext ctx, Func<Task> next)
    {
        string[] rules;
        bool lanOnly;
        try
        {
            (rules, lanOnly) = await LoadRulesAsync(ctx);
        }
        catch
        {
            // 数据库读不到时不要把人锁在外面，宁可放行。
            await next();
            return;
        }

        var ip = ClientIp(ctx);

        if (lanOnly && ip is not null && IsPrivate(ip))
        {
            await next();
            return;
        }

        if (rules.Length == 0 && !lanOnly)
        {
            await next();
            return;
        }

        if (ip is not null && rules.Any(rule => Matches(rule, ip)))
        {
            await next();
            return;
        }

        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        await ctx.Response.WriteAsync(lanOnly
            ? $"403：面板已设为「只对内网开放」，当前来源 {ip} 不是私网地址。要远程管理请连公司 VPN、走 SSH 隧道，或登录服务器关闭该开关。"
            : $"403：当前来源 {ip} 不在面板白名单内。要改白名单请登录服务器，改数据库 GatewayConfig.AdminIpAllowList 后重启面板。");
    }

    private static async Task<(string[] Rules, bool LanOnly)> LoadRulesAsync(HttpContext ctx)
    {
        var cache = _cache;
        if (cache.Rules is not null && DateTime.UtcNow - cache.LoadedAt < CacheTtl) return (cache.Rules, cache.LanOnly);

        var dbf = ctx.RequestServices.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await dbf.CreateDbContextAsync(ctx.RequestAborted);
        var row = await db.GatewayConfigs.AsNoTracking()
            .Select(g => new { g.AdminIpAllowList, g.PanelLanOnly })
            .FirstOrDefaultAsync(ctx.RequestAborted);
        var raw = row?.AdminIpAllowList ?? string.Empty;
        var rules = raw.Split([',', ';', '\n', '\r', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _cache = (raw, rules, row?.PanelLanOnly ?? false, DateTime.UtcNow);
        return (rules, row?.PanelLanOnly ?? false);
    }

    /// <summary>反向代理后面 RemoteIpAddress 是 127.0.0.1，优先读 X-Forwarded-For 第一段。</summary>
    internal static IPAddress? ClientIp(HttpContext ctx)
    {
        var remote = ctx.Connection.RemoteIpAddress;
        if ((remote is null || IPAddress.IsLoopback(remote)) &&
            ctx.Request.Headers.TryGetValue("X-Forwarded-For", out var xff))
        {
            var first = xff.ToString().Split(',', 2)[0].Trim();
            if (IPAddress.TryParse(first, out var parsed)) return parsed;
        }
        return remote;
    }

    /// <summary>回环与 RFC1918 / ULA / 链路本地都算内网。</summary>
    internal static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (ip.GetAddressBytes()[0] & 0xFE) == 0xFC;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) ||
               (b[0] == 169 && b[1] == 254);
    }

    internal static bool Matches(string rule, IPAddress candidate)
    {
        if (rule.Contains('/') && IPNetwork.TryParse(rule, out var network))
            return network.Contains(candidate);

        if (!IPAddress.TryParse(rule.Trim('[', ']'), out var single)) return false;
        if (single.IsIPv4MappedToIPv6) single = single.MapToIPv4();
        var probe = candidate.IsIPv4MappedToIPv6 ? candidate.MapToIPv4() : candidate;
        return single.Equals(probe);
    }
}
