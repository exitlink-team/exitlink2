using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ExitLink.Application.Data;
using ExitLink.Application.IpPool;
using ExitLink.Domain.Enums;

namespace ExitLink.Web.Endpoints;

/// <summary>
/// 出口节点批量删除接口，给脚本用。先 POST /auth/login（表单字段 username、password）拿登录 Cookie，再带 Cookie 调用；
/// 未登录或 Cookie 过期时和 /api/gateway 一样会 302 跳到 /login。权限和页面删除一致：仅管理员。
/// </summary>
public static class IpEntryEndpoints
{
    public static IEndpointRouteBuilder MapIpEntryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/ip-entries")
            .RequireAuthorization()
            .WithTags("ip-entries");

        group.MapPost("/delete", DeleteAsync);

        return endpoints;
    }

    /// <summary>
    /// 按 Id 或出口地址批量删除，ips 参数支持 IP 和域名，按列表里的地址精确匹配。
    /// 找不到的 Id、IP 不算错误，在响应里列出来，所以重试是安全的。
    /// 删完数据库就返回；Xray 里的用户、规则和出站由后台下发队列清理，删除后短时间内这些节点可能还连得上。
    /// </summary>
    internal static async Task<IResult> DeleteAsync(
        [FromBody] DeleteIpEntriesRequest body,
        AppDbContext db,
        IIpEntryService entries,
        CancellationToken ct)
    {
        var ids = (body.Ids ?? []).Distinct().ToArray();
        var ips = (body.Ips ?? [])
            .Where(ip => !string.IsNullOrWhiteSpace(ip))
            .Select(ip => ip.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0 && ips.Length == 0)
            return Results.BadRequest(new { error = "ids 和 ips 至少要给一个" });

        var matched = await db.IpEntries.AsNoTracking()
            .Where(e => ids.Contains(e.Id) || ips.Contains(e.Address))
            .Select(e => new { e.Id, e.Address })
            .ToListAsync(ct);
        var deletedIds = matched.Select(m => m.Id).Order().ToArray();

        if (deletedIds.Length > 0)
        {
            try
            {
                // 开始删就不再跟着请求取消，免得删了库却没排上 Xray 清理。
                await entries.DeleteManyAsync(deletedIds, CancellationToken.None);
            }
            catch (InvalidOperationException ex)
            {
                // 查询和删除之间有几条被别人删了，整批没有删；重新调用即可。
                return Results.Conflict(new { error = ex.Message });
            }
            catch (UnauthorizedAccessException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
        }

        var matchedIps = matched.Select(m => m.Address).ToHashSet(StringComparer.Ordinal);
        return Results.Ok(new DeleteIpEntriesResponse(
            deletedIds.Length,
            deletedIds,
            ids.Except(deletedIds).ToArray(),
            ips.Where(ip => !matchedIps.Contains(ip)).ToArray()));
    }

    public sealed record DeleteIpEntriesRequest(long[]? Ids, string[]? Ips);

    public sealed record DeleteIpEntriesResponse(
        int Deleted,
        long[] DeletedIds,
        long[] NotFoundIds,
        string[] NotFoundIps);
}
