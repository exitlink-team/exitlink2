using ExitLink.Application.Data;
using ExitLink.Domain.Enums;
using ExitLink.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Endpoints;

/// <summary>
/// 只读 API（v1.10 第三档）：令牌在「运维中心 → 工具箱 → API 令牌」创建，请求带 Authorization: Bearer &lt;token&gt;。
/// 只提供读，改任何东西都得回面板，避免一个令牌泄露就把节点全下线。
/// </summary>
public static class ApiV1Endpoints
{
    public static IEndpointRouteBuilder MapApiV1Endpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1");

        group.MapGet("/summary", async (HttpContext http, ApiTokenService tokens, PanelUpdates updates, IDbContextFactory<AppDbContext> dbf, CancellationToken ct) =>
        {
            if (await Guard(http, tokens, "summary", ct) is { } deny) return deny;
            await using var db = await dbf.CreateDbContextAsync(ct);
            var today = DateOnly.FromDateTime(DateTime.Now);
            var nodes = await db.IpEntries.AsNoTracking().ToListAsync(ct);
            var traffic = await db.EntryTrafficDailies.AsNoTracking().Where(t => t.Date == today).ToListAsync(ct);
            return Results.Ok(new
            {
                panel = "ExitLink",
                version = updates.Current,
                generatedAt = DateTime.UtcNow,
                nodes = new
                {
                    total = nodes.Count,
                    enabled = nodes.Count(n => n.Status == EntryStatus.Enabled),
                    unhealthy = nodes.Count(n => n.LastProbeOk == false)
                },
                customers = await db.Customers.CountAsync(ct),
                today = new
                {
                    uplinkBytes = traffic.Sum(t => t.UplinkBytes),
                    downlinkBytes = traffic.Sum(t => t.DownlinkBytes)
                }
            });
        });

        group.MapGet("/nodes", async (HttpContext http, ApiTokenService tokens, IDbContextFactory<AppDbContext> dbf, CancellationToken ct) =>
        {
            if (await Guard(http, tokens, "nodes", ct) is { } deny) return deny;
            await using var db = await dbf.CreateDbContextAsync(ct);
            var rows = await db.IpEntries.AsNoTracking().OrderBy(e => e.Id).ToListAsync(ct);
            var traffic = await db.EntryTrafficDailies.AsNoTracking().ToListAsync(ct);
            var used = traffic.GroupBy(t => t.IpEntryId).ToDictionary(g => g.Key, g => g.Sum(x => x.TotalBytes));
            var today = DateOnly.FromDateTime(DateTime.Now);
            var map = traffic.Where(t => t.Date == today).ToDictionary(t => t.IpEntryId);
            return Results.Ok(rows.Select(e => new
            {
                e.Id,
                address = $"{e.Address}:{e.Port}",
                alias = string.IsNullOrWhiteSpace(e.Remark) ? e.Address : e.Remark,
                remark = e.Remark,
                group = e.GroupName,
                protocol = e.Protocols.Select(p => p.Protocol).ToArray(),
                status = e.Status == EntryStatus.Enabled ? "enabled" : "disabled",
                disableReason = e.AutoDisabledReason,
                quotaBytes = e.QuotaBytes,
                usedBytes = used.GetValueOrDefault(e.Id),
                todayBytes = map.TryGetValue(e.Id, out var t) ? t.TotalBytes : 0,
                expiresAt = e.ExpiresAt,
                lastProbeOk = e.LastProbeOk,
                lastProbeLatencyMs = e.LastProbeLatencyMs,
                lastProbeAt = e.LastProbeAt,
                customerId = e.CustomerId,
                backupEntryId = e.BackupEntryId
            }));
        });

        group.MapGet("/customers", async (HttpContext http, ApiTokenService tokens, IDbContextFactory<AppDbContext> dbf, CancellationToken ct) =>
        {
            if (await Guard(http, tokens, "customers", ct) is { } deny) return deny;
            await using var db = await dbf.CreateDbContextAsync(ct);
            var customers = await db.Customers.AsNoTracking().OrderBy(c => c.Id).ToListAsync(ct);
            var nodes = await db.IpEntries.AsNoTracking().ToListAsync(ct);
            var used = (await db.EntryTrafficDailies.AsNoTracking().ToListAsync(ct))
                .GroupBy(t => t.IpEntryId).ToDictionary(g => g.Key, g => g.Sum(x => x.TotalBytes));
            return Results.Ok(customers.Select(c => new
            {
                c.Id,
                c.Name,
                note = c.Note,
                enabled = c.Enabled,
                selfService = c.SelfServiceEnabled,
                // 只回掩码：自助地址等于客户看用量的钥匙，令牌不该能把它整串带走。
                selfServiceToken = c.SelfServiceEnabled ? Mask(c.Token) : null,
                group = c.GroupName,
                quotaBytes = c.QuotaBytes,
                expiresAt = c.ExpiresAt,
                nodes = nodes.Where(n => n.CustomerId == c.Id).Select(n => n.Id).ToArray(),
                usedBytes = nodes.Where(n => n.CustomerId == c.Id).Sum(n => used.GetValueOrDefault(n.Id))
            }));
        });

        group.MapGet("/usage", async (int? days, HttpContext http, ApiTokenService tokens, IDbContextFactory<AppDbContext> dbf, CancellationToken ct) =>
        {
            if (await Guard(http, tokens, "usage", ct) is { } deny) return deny;
            var span = Math.Clamp(days ?? 7, 1, 31);
            await using var db = await dbf.CreateDbContextAsync(ct);
            var from = DateOnly.FromDateTime(DateTime.Now.AddDays(-span + 1));
            var rows = await db.EntryTrafficDailies.AsNoTracking()
                .Where(t => t.Date >= from)
                .OrderBy(t => t.Date).ThenBy(t => t.IpEntryId)
                .ToListAsync(ct);
            return Results.Ok(rows.Select(t => new
            {
                date = t.Date.ToString("yyyy-MM-dd"),
                nodeId = t.IpEntryId,
                uplinkBytes = t.UplinkBytes,
                downlinkBytes = t.DownlinkBytes,
                totalBytes = t.TotalBytes
            }));
        });

        return endpoints;
    }

    /// <summary>校验令牌；不通过时直接返回 401（带上原因，方便脚本排查）。</summary>
    private static string Mask(string token) => token.Length <= 8 ? "****" : token[..4] + "****" + token[^4..];

    private static async Task<IResult?> Guard(HttpContext http, ApiTokenService tokens, string scope, CancellationToken ct)
    {
        var header = http.Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(header))
            return Results.Json(new { error = "缺少 Authorization: Bearer <token>，令牌在 运维中心 → 工具箱 创建" }, statusCode: 401);
        var token = await tokens.AuthenticateAsync(header, ct);
        if (token is null) return Results.Json(new { error = "令牌无效、已停用或已过期" }, statusCode: 401);
        return ApiTokenService.HasScope(token.Scopes, scope)
            ? null
            : Results.Json(new { error = $"这个令牌没有 {scope} 权限，去工具箱给它加上" }, statusCode: 403);
    }
}
