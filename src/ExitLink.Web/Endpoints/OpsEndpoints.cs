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

        // 抓包产物下载（工具箱「30 秒抓包」直接给链接，不走页面渲染）
        group.MapGet("/tools/pcap/{file}", (string file, ExitLink.Web.Services.PacketCaptureService pcap) =>
        {
            var safe = System.IO.Path.GetFileName(file);
            if (!safe.EndsWith(".pcap", StringComparison.OrdinalIgnoreCase)) return Results.NotFound();
            var path = System.IO.Path.Combine(pcap.CaptureDir, safe);
            return System.IO.File.Exists(path)
                ? Results.File(path, "application/vnd.tcpdump.pcap", safe)
                : Results.NotFound();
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

        // 客户证据包：点一下就下载一份 markdown，直接发客户或丢给 AI 分析
        group.MapGet("/customers/{id:long}/bundle", async (long id, int? minutes,
            ExitLink.Web.Services.TroubleshootBundleService bundle, CancellationToken ct) =>
        {
            var built = await bundle.BuildCustomerAsync(id, minutes ?? 30, ct);
            return built is { } b
                ? Results.File(System.Text.Encoding.UTF8.GetBytes(b.Markdown), "text/markdown; charset=utf-8", b.FileName)
                : Results.NotFound();
        });

        // 单节点限速脚本：面板只负责生成，宿主机 root 自己执行（容器里没有 NET_ADMIN）。
        group.MapGet("/tc-node.sh", async (IOpsService ops, CancellationToken ct) =>
        {
            var script = await BuildNodeTcScriptAsync(ops, ct);
            var bytes = System.Text.Encoding.UTF8.GetBytes(script);
            return Results.File(bytes, "text/x-shellscript; charset=utf-8", "exitlink-node-bandwidth.sh");
        });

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

    private static async Task<string> BuildNodeTcScriptAsync(IOpsService ops, CancellationToken ct)
    {
        var entries = await ops.GetEntryOpsAsync(ct);
        var limited = entries.Where(e => e.RateLimitMbps is > 0).OrderBy(e => e.Id).ToList();
        var sb = new System.Text.StringBuilder();

        sb.Append("""
#!/usr/bin/env bash
# ExitLink 每节点限速（上传方向）。由面板 /ops/tc-node.sh 生成；面板里改了限速值要重新下载执行。
# 用法：sudo bash exitlink-node-bandwidth.sh          应用
#       sudo bash exitlink-node-bandwidth.sh --clear  清空
# 说明：
#   上传 = 服务器发出（客户端下载）。下行（客户端上传）没法按节点 mark 分桶，
#   要整机额度请先跑 scripts/tc-bandwidth.sh。
#   Xray 侧给限速节点打的 mark 是 0x02000000 | 节点ID，脚本按 mark 精确匹配。
set -euo pipefail
if [[ ${EUID} -ne 0 ]]; then echo '需要 root 执行' >&2; exit 1; fi
iface=${IFACE:-$(ip -4 route show default | awk '{print $5; exit}')}
[[ -n ${iface:-} ]] || { echo '找不到默认网卡，用 IFACE=eth0 指定' >&2; exit 1; }

if [[ ${1:-} == --clear ]]; then
  tc qdisc del dev "$iface" root 2>/dev/null || true
  echo "已清空 $iface 上的每节点限速"
  exit 0
fi

tc qdisc del dev "$iface" root 2>/dev/null || true
tc qdisc add dev "$iface" root handle 1: htb default 9999
tc class add dev "$iface" parent 1: classid 1:9999 htb rate 1000mbit ceil 1000mbit

""");

        if (limited.Count == 0)
            sb.AppendLine("# 当前没有节点配置限速（节点运维 → 编辑 → 上行限速），这里只有根 class。");

        var classId = 10;
        foreach (var entry in limited)
        {
            var mark = 0x02000000 | (int)(entry.Id & 0x00FFFFFF);
            var rate = entry.RateLimitMbps + "mbit";
            var name = (entry.Remark ?? entry.Address).Replace('"', '\'');
            sb.AppendLine("# 节点 " + entry.Id + " " + name + " → " + entry.RateLimitMbps + " Mbps (mark 0x" + mark.ToString("x8") + ")");
            sb.AppendLine("tc class add dev \"$iface\" parent 1: classid 1:" + classId + " htb rate " + rate + " ceil " + rate + " burst 128k cburst 128k");
            sb.AppendLine("tc filter add dev \"$iface\" parent 1: protocol ip handle 0x" + mark.ToString("x8") + " fw flowid 1:" + classId);
            sb.AppendLine("tc filter add dev \"$iface\" parent 1: protocol ipv6 handle 0x" + mark.ToString("x8") + " fw flowid 1:" + classId);
            sb.AppendLine();
            classId++;
        }

        sb.AppendLine("echo '已应用；查看：tc -s class show dev '\"$iface\"");
        return sb.ToString();
    }
}
