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
    private static readonly string[] OpenPrefixes = ["/sub", "/check", "/_framework", "/_content", "/_blazor", "/css", "/js", "/lib", "/favicon"];
    private static (string Raw, string[] Rules, DateTime LoadedAt) _cache;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    public static bool ShouldGuard(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "/";
        return !OpenPrefixes.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    public static async Task InvokeAsync(HttpContext ctx, Func<Task> next)
    {
        string[] rules;
        try
        {
            rules = await LoadRulesAsync(ctx);
        }
        catch
        {
            // 数据库读不到时不要把人锁在外面，宁可放行。
            await next();
            return;
        }

        if (rules.Length == 0)
        {
            await next();
            return;
        }

        var ip = ctx.Connection.RemoteIpAddress;
        if (ip is not null && rules.Any(rule => Matches(rule, ip)))
        {
            await next();
            return;
        }

        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        await ctx.Response.WriteAsync($"403：当前来源 {ip} 不在面板白名单内。要改白名单请登录服务器，改数据库 GatewayConfig.AdminIpAllowList 后重启面板。");
    }

    private static async Task<string[]> LoadRulesAsync(HttpContext ctx)
    {
        var cache = _cache;
        if (cache.Rules is not null && DateTime.UtcNow - cache.LoadedAt < CacheTtl) return cache.Rules;

        var dbf = ctx.RequestServices.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await dbf.CreateDbContextAsync(ctx.RequestAborted);
        var raw = await db.GatewayConfigs.AsNoTracking().Select(g => g.AdminIpAllowList).FirstOrDefaultAsync(ctx.RequestAborted) ?? string.Empty;
        var rules = raw.Split([',', ';', '\n', '\r', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _cache = (raw, rules, DateTime.UtcNow);
        return rules;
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
