using ExitLink.Application.Data;
using ExitLink.Application.Ops;
using ExitLink.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Endpoints;

/// <summary>
/// 运维中心用到的表单端点：CSV 导出 / 导入、公开自测 API。
/// 批量操作和订阅管理都在 Blazor 页面里直接调 IOpsService，不绕表单。
/// </summary>
public static class OpsEndpoints
{
    public static IEndpointRouteBuilder MapOpsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/ops").RequireAuthorization();

        group.MapGet("/export.csv", async (IOpsService ops, CancellationToken ct) =>
        {
            var csv = await ops.ExportCsvAsync(ct);
            var bytes = System.Text.Encoding.UTF8.GetBytes(csv);
            return Results.File(bytes, "text/csv; charset=utf-8",
                $"exitlink-nodes-{DateTime.Now:yyyyMMdd-HHmm}.csv");
        });

        group.MapPost("/import.csv", async (HttpRequest request, IOpsService ops, CancellationToken ct) =>
        {
            string text;
            if (request.HasFormContentType)
            {
                var form = await request.ReadFormAsync(ct);
                var file = form.Files.FirstOrDefault();
                if (file is null) return Results.Redirect("/ops?import=empty");
                using var reader = new StreamReader(file.OpenReadStream());
                text = await reader.ReadToEndAsync(ct);
            }
            else
            {
                using var reader = new StreamReader(request.Body);
                text = await reader.ReadToEndAsync(ct);
            }

            var result = await ops.ImportCsvAsync(text, ct);
            var status = result.Errors.Count == 0 ? $"ok{result.Updated}" : $"warn{result.Updated}x{result.Errors.Count}";
            return Results.Redirect("/ops?import=" + Uri.EscapeDataString(status));
        }).DisableAntiforgery();

        // 公开自测：只允许用订阅 token 触发，避免变成任意节点探测器。
        endpoints.MapGet("/check/api", async (string? token, IOpsService ops, IDbContextFactory<AppDbContext> dbf,
            SelfCheckService selfCheck, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(token)) return Results.BadRequest(new { error = "缺少 token" });
            var payload = await ops.BuildPayloadAsync(token, SubscriptionFormat.Plain, ct);
            if (payload is null) return Results.NotFound(new { error = "订阅不存在或已停用" });

            await using var db = await dbf.CreateDbContextAsync(ct);
            var entry = await db.IpEntries.AsNoTracking()
                .Where(e => e.Status == ExitLink.Domain.Enums.EntryStatus.Enabled)
                .OrderBy(e => e.Id)
                .FirstOrDefaultAsync(ct);
            if (entry is null) return Results.Ok(new { alias = "", results = Array.Empty<object>(), note = "当前没有已启用的节点" });

            var (alias, results) = await selfCheck.CheckEntryAsync(entry, ct);
            return Results.Ok(new
            {
                alias,
                results = results.Select(r => new
                {
                    code = r.Code.ToString(),
                    protocol = r.ProtocolName,
                    ok = r.Ok,
                    ms = r.ElapsedMs,
                    error = r.Error
                })
            });
        }).AllowAnonymous();
        return endpoints;
    }
}
