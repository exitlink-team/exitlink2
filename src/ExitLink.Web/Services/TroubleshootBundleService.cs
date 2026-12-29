using System.Text;
using ExitLink.Application.Data;
using ExitLink.Domain.Enums;
using ExitLink.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Services;

/// <summary>
/// 客户证据包：一个客户 + 一段时间 → 一份 markdown，直接发客户或喂给 AI。
/// 里面只有客观数据（配置摘要、最近探测、接入/握手成败、慢请求、相关告警），
/// 不带入站密码、不带 token 明文，避免发出去反而泄露。
/// </summary>
public sealed class TroubleshootBundleService(IDbContextFactory<AppDbContext> dbf, LineQualityService quality)
{
    public async Task<(string FileName, string Markdown)?> BuildCustomerAsync(long customerId, int minutes, CancellationToken ct)
    {
        minutes = Math.Clamp(minutes, 5, 24 * 60);
        var since = DateTime.UtcNow.AddMinutes(-minutes);
        var panel = TimeSpan.FromHours(8);

        await using var db = await dbf.CreateDbContextAsync(ct);
        var customer = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == customerId, ct);
        if (customer is null) return null;

        var nodes = await db.IpEntries.AsNoTracking()
            .Where(e => e.CustomerId == customerId)
            .OrderBy(e => e.Id)
            .ToListAsync(ct);
        var nodeIds = nodes.Select(n => n.Id).ToArray();

        var events = await db.ProxyLogEvents.AsNoTracking()
            .Where(e => e.CreatedAt >= since && e.EntryId != null && nodeIds.Contains(e.EntryId.Value))
            .OrderByDescending(e => e.CreatedAt)
            .Take(3000)
            .ToListAsync(ct);

        var notices = await db.PanelNotifications.AsNoTracking()
            .Where(n => n.CreatedAt >= since && (n.IpEntryId == null || nodeIds.Contains(n.IpEntryId.Value)))
            .OrderByDescending(n => n.CreatedAt)
            .Take(50)
            .ToListAsync(ct);

        var report = await quality.BuildAsync(Math.Max(1, minutes / 60), ct);
        var mine = report.Entries.Where(e => nodeIds.Contains(e.Id)).ToList();

        var ok = events.Count(e => e.Category is "tcp.accepted" or "probe.ok" or "tls.ok");
        var fail = events.Count(e => e.Category is "tls.failed" or "dial.failed" or "tcp.rejected" or "dns.failed" or "probe.fail");
        var slow = events.Count(e => (e.ConnectMs ?? 0) + (e.TlsMs ?? 0) >= LineQualityService.SlowMs);
        var lat = events.Where(e => (e.ConnectMs ?? 0) + (e.TlsMs ?? 0) > 0)
            .Select(e => (e.ConnectMs ?? 0) + (e.TlsMs ?? 0)).OrderBy(x => x).ToArray();
        var p50 = lat.Length == 0 ? 0 : lat[lat.Length / 2];
        var p95 = lat.Length == 0 ? 0 : lat[Math.Clamp((int)Math.Ceiling(lat.Length * 0.95) - 1, 0, lat.Length - 1)];

        var used = await db.EntryTrafficDailies.AsNoTracking()
            .Where(d => nodeIds.Contains(d.IpEntryId))
            .SumAsync(d => (long?)(d.UplinkBytes + d.DownlinkBytes), ct) ?? 0;

        var sb = new StringBuilder();
        sb.AppendLine($"# 客户「{customer.Name}」排障证据包");
        sb.AppendLine();
        sb.AppendLine($"- 生成时间：{DateTime.UtcNow.Add(panel):yyyy-MM-dd HH:mm}（北京时间）");
        sb.AppendLine($"- 统计区间：近 {minutes} 分钟（{since.Add(panel):MM-dd HH:mm} → 现在）");
        sb.AppendLine($"- 客户分组：{customer.GroupName ?? "未分组"}；节点数：{nodes.Count}；累计用量：{Gb(used)}");
        sb.AppendLine($"- 到期：{(customer.ExpiresAt is { } exp ? exp.Add(panel).ToString("yyyy-MM-dd HH:mm") + "（北京时间）" : "长期")}");
        sb.AppendLine($"- 客户级限速：{(customer.RateLimitMbps is { } rl ? rl + " Mbps" : "不限")}；并发上限：{(customer.ConnLimit is { } cl ? cl.ToString() : "不限")}");
        sb.AppendLine();
        sb.AppendLine("## 一句话结论");
        sb.AppendLine(Conclude(ok, fail, slow, p95, mine));
        sb.AppendLine();
        sb.AppendLine("## 关键指标");
        sb.AppendLine("| 指标 | 数值 |");
        sb.AppendLine("| --- | --- |");
        sb.AppendLine($"| 接入成功 / 失败 | {ok} / {fail} |");
        sb.AppendLine($"| 握手成功率 | {(ok + fail == 0 ? "无样本" : (ok * 100d / (ok + fail)).ToString("0.0") + "%")} |");
        sb.AppendLine($"| P50 / P95 耗时 | {p50} ms / {p95} ms |");
        sb.AppendLine($"| 慢请求（≥3 秒） | {slow} 次 |");
        sb.AppendLine();
        sb.AppendLine("## 节点现状");
        sb.AppendLine("| 节点 | 地址 | 状态 | 运营商 | 最近探测 | 延迟 | P95 | 握手成功率 | 慢请求 |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var n in nodes)
        {
            var q = mine.FirstOrDefault(x => x.Id == n.Id);
            sb.AppendLine($"| #{n.Id} {n.Remark ?? "-"} | {n.Address}:{n.Port} | {n.Status} | {q?.Carrier ?? "-"} | " +
                $"{(n.LastProbeOk is null ? "未检测" : n.LastProbeOk == true ? "可用" : "不可用")} | {n.LastProbeLatencyMs?.ToString() ?? "-"} ms | " +
                $"{q?.P95Ms ?? 0} ms | {(q?.HandshakePercent is { } h ? h.ToString("0.0") + "%" : "-")} | {q?.Slow ?? 0} |");
        }
        sb.AppendLine();
        sb.AppendLine("## 最近的失败与慢请求（最多 40 条）");
        var interesting = events.Where(e => e.Category is "tls.failed" or "dial.failed" or "tcp.rejected" or "dns.failed"
            || (e.ConnectMs ?? 0) + (e.TlsMs ?? 0) >= LineQualityService.SlowMs).Take(40).ToList();
        if (interesting.Count == 0)
        {
            sb.AppendLine("区间内没有失败或慢请求。");
        }
        else
        {
            sb.AppendLine("| 时间（北京） | 节点 | 类别 | 客户端 IP | 目标 | 耗时 | 说明 |");
            sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");
            foreach (var e in interesting)
            {
                var ms = (e.ConnectMs ?? 0) + (e.TlsMs ?? 0);
                sb.AppendLine($"| {e.CreatedAt.Add(panel):MM-dd HH:mm:ss} | {e.EntryName ?? "-"} | {e.Category} | {Mask(e.ClientIp)} | " +
                    $"{e.TargetHost ?? "-"}{(e.TargetPort is { } p ? ":" + p : "")} | {(ms > 0 ? ms + " ms" : "-")} | {OneLine(e.Message)} |");
            }
        }
        sb.AppendLine();
        sb.AppendLine("## 同期告警");
        if (notices.Count == 0) sb.AppendLine("区间内没有相关告警。");
        else foreach (var n in notices) sb.AppendLine($"- {n.CreatedAt.Add(panel):MM-dd HH:mm} [{n.Level}] {n.Title}：{n.Message}");
        sb.AppendLine();
        sb.AppendLine("> 本文件不含入站密码与自助地址 token，可以直接发给客户或交给 AI 分析。");
        sb.AppendLine("> 客户端 IP 已做掩码（保留前两段），需要完整 IP 请到「代理日志」页按时间筛选。");

        var name = $"exitlink-{customer.Name}-{DateTime.Now:yyyyMMdd-HHmm}.md";
        return (SafeName(name), sb.ToString());
    }

    private static string Conclude(int ok, int fail, int slow, int p95, IReadOnlyList<EntryQuality> nodes)
    {
        if (ok + fail == 0) return "这段时间没有接入记录：客户可能没连上入口，先确认客户端是否在跑、地址端口对不对。";
        var rate = ok * 100d / (ok + fail);
        var bad = nodes.Where(n => n.LastOk == false).Select(n => n.Name).ToArray();
        var parts = new List<string>();
        if (rate < 95) parts.Add($"握手成功率只有 {rate:0.0}%，属于入口或出口不稳定");
        if (p95 >= LineQualityService.SlowMs) parts.Add($"P95 达到 {p95} ms，客户体感就是转圈");
        if (slow > 0) parts.Add($"有 {slow} 次慢请求");
        if (bad.Length > 0) parts.Add($"当前不可用节点：{string.Join("、", bad)}");
        return parts.Count == 0 ? "指标正常：成功率高、延迟低，问题更可能在客户本地网络或客户端设置。" : string.Join("；", parts) + "。";
    }

    private static string Gb(long bytes) => $"{bytes / 1024d / 1024 / 1024:0.##} GB";

    private static string OneLine(string s) => s.Replace("|", "／").Replace("\n", " ");

    private static string Mask(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return "-";
        var parts = ip.Split('.');
        return parts.Length == 4 ? $"{parts[0]}.{parts[1]}.*.*" : ip;
    }

    private static string SafeName(string name)
        => string.Concat(name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
}
