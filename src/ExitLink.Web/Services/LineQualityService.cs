using ExitLink.Application.Data;
using ExitLink.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Services;

/// <summary>按运营商汇总的一条线路质量：客户说「电信卡」时先看这一组整体是不是真的差。</summary>
public sealed record CarrierStat(string Carrier, int Nodes, int Enabled, int Probed, int Ok, double AvailPercent,
    int AvgMs, int P95Ms, int HandshakeOk, int HandshakeFail, double? HandshakePercent, int Slow);

/// <summary>单个节点的质量明细。</summary>
public sealed record EntryQuality(long Id, string Name, string Address, int Port, string Carrier, string Status,
    bool? LastOk, int? LastMs, string? LastError, DateTime? LastAt,
    int HandshakeOk, int HandshakeFail, double? HandshakePercent, int P95Ms, int Slow, bool Direct)
{
    /// <summary>上游出口的展示：本机直出的节点没有上游地址，不能拼成「:0」。</summary>
    public string Endpoint => Direct
        ? "本机直出"
        : string.IsNullOrWhiteSpace(Address) ? "未填上游地址" : $"{Address}:{Port}";

    /// <summary>有没有任何数据（探测或日志）；全空的分组不该占一张大卡片。</summary>
    public bool HasData => LastOk is not null || HandshakeOk + HandshakeFail > 0 || P95Ms > 0;
}

/// <summary>客户近端连接负载：一分钟的连接数、QPS、是否超了自己设的上限。</summary>
public sealed record CustomerLoad(long CustomerId, string Name, int Conn1m, double Qps, int? Limit, bool OverLimit);

public sealed record LineQualityReport(int Hours, DateTime Since, IReadOnlyList<CarrierStat> Carriers,
    IReadOnlyList<EntryQuality> Entries, IReadOnlyList<CustomerLoad> Loads, int TotalSamples);

/// <summary>
/// 线路质量：从代理日志里的接入 / 握手 / 探测事件算出「握手成功率、P95 耗时、慢请求数」，
/// 按节点和运营商两层汇总。不额外打点，全用现成采集的数据，面板不跑起来也能算（有日志就行）。
/// 阈值：单次 TCP+TLS 合计 ≥ 3000ms 记一条慢请求（客户那边的体感就是「转圈」）。
/// </summary>
public sealed class LineQualityService(IDbContextFactory<AppDbContext> dbf)
{
    public const int SlowMs = 3000;

    /// <summary>没标运营商的节点归到这一组，界面上单独说明怎么归类，放在最后一张卡。</summary>
    public const string Unlabeled = "未标注";

    private static readonly string[] FailCategories = ["tls.failed", "dial.failed", "tcp.rejected", "probe.fail", "dns.failed"];
    private static readonly string[] OkCategories = ["tcp.accepted", "probe.ok", "tls.ok"];

    public async Task<LineQualityReport> BuildAsync(int hours, CancellationToken ct)
    {
        hours = Math.Clamp(hours, 1, 24 * 30);
        var since = DateTime.UtcNow.AddHours(-hours);
        await using var db = await dbf.CreateDbContextAsync(ct);

        var entries = await db.IpEntries.AsNoTracking()
            .Select(e => new
            {
                e.Id, e.Address, e.Port, e.Remark, e.GroupName, e.Carrier, e.Status, e.OutboundMode,
                e.LastProbeOk, e.LastProbeLatencyMs, e.LastProbeError, e.LastProbeAt, e.CustomerId
            })
            .ToListAsync(ct);

        var counts = await db.ProxyLogEvents.AsNoTracking()
            .Where(e => e.CreatedAt >= since && e.EntryId != null)
            .GroupBy(e => new { e.EntryId, e.Category })
            .Select(g => new { g.Key.EntryId, g.Key.Category, N = g.Count() })
            .ToListAsync(ct);

        var samples = await db.ProxyLogEvents.AsNoTracking()
            .Where(e => e.CreatedAt >= since && e.EntryId != null && (e.ConnectMs != null || e.TlsMs != null))
            .OrderByDescending(e => e.Id)
            .Take(20000)
            .Select(e => new { e.EntryId, e.ConnectMs, e.TlsMs })
            .ToListAsync(ct);

        var sinceMinute = DateTime.UtcNow.AddMinutes(-1);
        var live = await db.ProxyLogEvents.AsNoTracking()
            .Where(e => e.CreatedAt >= sinceMinute && e.EntryId != null && e.Category == "tcp.accepted")
            .Select(e => new { e.EntryId, e.ClientIp, e.ClientPort })
            .ToListAsync(ct);

        var latByEntry = new Dictionary<long, List<int>>();
        foreach (var s in samples)
        {
            if (s.EntryId is not { } id) continue;
            var ms = (s.ConnectMs ?? 0) + (s.TlsMs ?? 0);
            if (ms <= 0) continue;
            if (!latByEntry.TryGetValue(id, out var list)) latByEntry[id] = list = [];
            list.Add(ms);
        }

        var okByEntry = new Dictionary<long, int>();
        var failByEntry = new Dictionary<long, int>();
        foreach (var c in counts)
        {
            if (c.EntryId is not { } id) continue;
            if (OkCategories.Contains(c.Category)) okByEntry[id] = okByEntry.GetValueOrDefault(id) + c.N;
            else if (FailCategories.Contains(c.Category)) failByEntry[id] = failByEntry.GetValueOrDefault(id) + c.N;
        }

        var rows = new List<EntryQuality>(entries.Count);
        foreach (var e in entries)
        {
            var lat = latByEntry.TryGetValue(e.Id, out var l) ? l : [];
            var ok = okByEntry.GetValueOrDefault(e.Id);
            var fail = failByEntry.GetValueOrDefault(e.Id);
            double? hs = ok + fail > 0 ? ok * 100d / (ok + fail) : null;
            var slow = lat.Count(x => x >= SlowMs);
            var direct = e.OutboundMode == OutboundMode.LocalDirect;
            var shown = string.IsNullOrWhiteSpace(e.Remark)
                ? (direct ? $"本机直出 #{e.Id}" : string.IsNullOrWhiteSpace(e.Address) ? $"节点 #{e.Id}" : $"{e.Address}:{e.Port}")
                : e.Remark!;
            rows.Add(new EntryQuality(e.Id, shown, e.Address ?? string.Empty, e.Port,
                EffectiveCarrier(e.Carrier, e.GroupName, e.Remark),
                e.Status.ToString(), e.LastProbeOk, e.LastProbeLatencyMs, e.LastProbeError, e.LastProbeAt,
                ok, fail, hs, P95(lat), slow, direct));
        }

        var carriers = rows
            .GroupBy(r => r.Carrier)
            .Select(g =>
            {
                var lat = g.SelectMany(r => latByEntry.TryGetValue(r.Id, out var l) ? l : []).ToList();
                var ok = g.Sum(r => r.HandshakeOk);
                var fail = g.Sum(r => r.HandshakeFail);
                var probed = g.Count(r => r.LastOk is not null);
                var up = g.Count(r => r.LastOk == true);
                return new CarrierStat(
                    g.Key,
                    g.Count(),
                    g.Count(r => r.Status == EntryStatus.Enabled.ToString()),
                    probed,
                    up,
                    probed == 0 ? 0 : up * 100d / probed,
                    lat.Count == 0 ? 0 : (int)Math.Round(lat.Average()),
                    P95(lat),
                    ok, fail,
                    ok + fail == 0 ? null : ok * 100d / (ok + fail),
                    g.Sum(r => r.Slow));
            })
            .OrderBy(c => c.Carrier == Unlabeled ? 1 : 0)
            .ThenByDescending(c => c.Nodes)
            .ToList();

        var customers = await db.Customers.AsNoTracking()
            .Select(c => new { c.Id, c.Name, c.ConnLimit })
            .ToDictionaryAsync(c => c.Id, ct);

        var entryOwner = entries.Where(e => e.CustomerId != null).ToDictionary(e => e.Id, e => e.CustomerId!.Value);
        var connByCustomer = new Dictionary<long, int>();
        foreach (var l in live)
        {
            if (l.EntryId is not { } eid) continue;
            if (!entryOwner.TryGetValue(eid, out var cid)) continue;
            connByCustomer[cid] = connByCustomer.GetValueOrDefault(cid) + 1;
        }

        var loads = customers.Values
            .Select(c =>
            {
                var conn = connByCustomer.GetValueOrDefault(c.Id);
                return new CustomerLoad(c.Id, c.Name, conn, conn / 60d, c.ConnLimit,
                    c.ConnLimit is { } lim && lim > 0 && conn > lim);
            })
            .Where(x => x.Conn1m > 0 || x.Limit is not null)
            .OrderByDescending(x => x.Conn1m)
            .ToList();

        return new LineQualityReport(hours, since, carriers, rows, loads, samples.Count);
    }

    /// <summary>没手动标运营商时按备注/分组里的关键字猜一个，猜不到写「未标注」。</summary>
    public static string EffectiveCarrier(string? carrier, string? group, string? remark)
    {
        if (!string.IsNullOrWhiteSpace(carrier)) return carrier!.Trim();
        var text = $"{group} {remark}";
        if (text.Contains("电信") || text.Contains("CTCC", StringComparison.OrdinalIgnoreCase)) return "电信";
        if (text.Contains("联通") || text.Contains("CUCC", StringComparison.OrdinalIgnoreCase)) return "联通";
        if (text.Contains("移动") || text.Contains("CMCC", StringComparison.OrdinalIgnoreCase)) return "移动";
        if (text.Contains("香港") || text.Contains("美国") || text.Contains("日本") || text.Contains("新加坡")
            || text.Contains("海外") || text.Contains("HKT") || text.Contains("HK")) return "海外";
        return Unlabeled;
    }

    private static int P95(IReadOnlyCollection<int> values)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(x => x).ToArray();
        var idx = (int)Math.Ceiling(sorted.Length * 0.95) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
    }
}
