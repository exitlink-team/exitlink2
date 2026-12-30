using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Application.Proxy;

/// <summary>写日志用的一条事件。</summary>
public record ProxyLogIngest(
    string Source,
    string Category,
    string Level,
    long? EntryId,
    string? EntryName,
    string? ClientIp = null,
    int? ClientPort = null,
    string? TargetHost = null,
    int? TargetPort = null,
    string? InboundTag = null,
    string? OutboundTag = null,
    int? ConnectMs = null,
    int? TlsMs = null,
    string? TlsInfo = null,
    string Message = "",
    string? Detail = null);

/// <summary>页面/CSV 用的一行。</summary>
public record ProxyLogRow(
    long Id,
    DateTime CreatedAt,
    long? EntryId,
    string? EntryName,
    string Source,
    string Category,
    string Level,
    string? ClientIp,
    int? ClientPort,
    string? TargetHost,
    int? TargetPort,
    string? InboundTag,
    string? OutboundTag,
    int? ConnectMs,
    int? TlsMs,
    string? TlsInfo,
    string Message,
    string? Detail);

/// <summary>筛选条件。时间都是 UTC，页面负责把北京时间换算过来。</summary>
public record ProxyLogQuery(
    DateTime? FromUtc = null,
    DateTime? ToUtc = null,
    long? EntryId = null,
    string? Category = null,
    string? Level = null,
    string? Keyword = null,
    int Page = 1,
    int PageSize = 50,
    string? ClientIp = null,
    bool OnlyFailed = false);

/// <summary>归因结果里的一段链路。</summary>
public record AttrSegment(string Key, string Title, string Hint, int Total, int Failed);

/// <summary>归因：把一段时间内的事件按三段链路归堆，给一句结论 + 依据。</summary>
public record ProxyAttribution(
    int Total,
    int Failed,
    IReadOnlyList<AttrSegment> Segments,
    IReadOnlyDictionary<string, int> CategoryCounts,
    string Verdict,
    string VerdictDetail,
    string? Suggest,
    IReadOnlyList<string> Evidence);

public record ProxyLogPage(
    IReadOnlyList<ProxyLogRow> Rows,
    int Total,
    int Page,
    int PageSize,
    IReadOnlyDictionary<string, int> CategoryCounts,
    IReadOnlyDictionary<string, int> LevelCounts);

public record ProxyLogStatus(
    int TotalRows,
    int Rows24h,
    DateTime? LastRowAt,
    int RetentionDays,
    string LogLevel,
    bool Enabled,
    int ProbeMinutes);

public record ProxyLogEntryOption(long Id, string Name, string? GroupName);

public interface IProxyLogService
{
    Task<int> AddAsync(IReadOnlyList<ProxyLogIngest> rows, CancellationToken ct);

    Task<ProxyLogPage> QueryAsync(ProxyLogQuery query, CancellationToken ct);

    /// <summary>拉一条连接周边的事件：同客户端端口，或同目标 ±window 秒。用于「连接详情」四段对齐。</summary>
    Task<IReadOnlyList<ProxyLogRow>> GetRelatedAsync(string? clientIp, int? clientPort, string? targetHost,
        int? targetPort, DateTime atUtc, int windowSeconds, CancellationToken ct);

    Task<ProxyLogStatus> GetStatusAsync(CancellationToken ct);

    Task<IReadOnlyList<ProxyLogEntryOption>> GetEntryOptionsAsync(CancellationToken ct);

    /// <summary>按当前筛选条件做「归因」：三段链路各挂了多少事件、失败多少，给一句人话结论。</summary>
    Task<ProxyAttribution> AttributeAsync(ProxyLogQuery query, CancellationToken ct);

    /// <summary>删掉早于 retentionDays 天的记录，返回删除条数。</summary>
    Task<int> PurgeAsync(int retentionDays, CancellationToken ct);
}

public class ProxyLogService(AppDbContext db) : IProxyLogService
{
    private const int MaxRowsPerPage = 500;

    public async Task<int> AddAsync(IReadOnlyList<ProxyLogIngest> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return 0;
        foreach (var r in rows)
        {
            db.ProxyLogEvents.Add(new ProxyLogEvent
            {
                CreatedAt = DateTime.UtcNow,
                EntryId = r.EntryId,
                EntryName = Truncate(r.EntryName, 128),
                Source = Truncate(r.Source, 32) ?? "xray-access",
                Category = Truncate(r.Category, 48) ?? "other",
                Level = Truncate(r.Level, 16) ?? "info",
                ClientIp = Truncate(r.ClientIp, 64),
                ClientPort = r.ClientPort,
                TargetHost = Truncate(r.TargetHost, 255),
                TargetPort = r.TargetPort,
                InboundTag = Truncate(r.InboundTag, 64),
                OutboundTag = Truncate(r.OutboundTag, 64),
                ConnectMs = r.ConnectMs,
                TlsMs = r.TlsMs,
                TlsInfo = Truncate(r.TlsInfo, 160),
                Message = Truncate(r.Message, 400) ?? string.Empty,
                Detail = Truncate(r.Detail, 2000)
            });
        }
        return await db.SaveChangesAsync(ct);
    }

    public async Task<ProxyLogPage> QueryAsync(ProxyLogQuery query, CancellationToken ct)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 10, MaxRowsPerPage);
        var q = Filter(db.ProxyLogEvents.AsNoTracking(), query);

        var total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(x => x.Id)
            .Skip((page - 1) * size).Take(size)
            .Select(x => new ProxyLogRow(x.Id, x.CreatedAt, x.EntryId, x.EntryName, x.Source, x.Category,
                x.Level, x.ClientIp, x.ClientPort, x.TargetHost, x.TargetPort, x.InboundTag, x.OutboundTag,
                x.ConnectMs, x.TlsMs, x.TlsInfo, x.Message, x.Detail))
            .ToListAsync(ct);

        // 分类统计忽略「类别 / 级别」两个筛选，方便用户看到还有别的类别可选。
        var baseQuery = Filter(db.ProxyLogEvents.AsNoTracking(), query with { Category = null, Level = null });
        var categories = await baseQuery.GroupBy(x => x.Category)
            .Select(g => new { g.Key, Count = g.Count() }).OrderByDescending(x => x.Count).Take(12).ToListAsync(ct);
        var levels = await baseQuery.GroupBy(x => x.Level)
            .Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);

        return new ProxyLogPage(rows, total, page, size,
            categories.ToDictionary(x => x.Key, x => x.Count),
            levels.ToDictionary(x => x.Key, x => x.Count));
    }

    public async Task<IReadOnlyList<ProxyLogRow>> GetRelatedAsync(string? clientIp, int? clientPort,
        string? targetHost, int? targetPort, DateTime atUtc, int windowSeconds, CancellationToken ct)
    {
        var from = atUtc.AddSeconds(-Math.Clamp(windowSeconds, 1, 600));
        var to = atUtc.AddSeconds(Math.Clamp(windowSeconds, 1, 600));
        var ip = string.IsNullOrWhiteSpace(clientIp) ? null : clientIp.Trim();

        var q = db.ProxyLogEvents.AsNoTracking()
            .Where(x => x.CreatedAt >= from && x.CreatedAt <= to)
            .Where(x => (ip != null && x.ClientIp == ip && (clientPort == null || x.ClientPort == clientPort))
                || (targetHost != null && x.TargetHost == targetHost && (targetPort == null || x.TargetPort == targetPort)));

        return await q.OrderBy(x => x.Id).Take(200)
            .Select(x => new ProxyLogRow(x.Id, x.CreatedAt, x.EntryId, x.EntryName, x.Source, x.Category,
                x.Level, x.ClientIp, x.ClientPort, x.TargetHost, x.TargetPort, x.InboundTag, x.OutboundTag,
                x.ConnectMs, x.TlsMs, x.TlsInfo, x.Message, x.Detail))
            .ToListAsync(ct);
    }

    public async Task<ProxyLogStatus> GetStatusAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var gateway = await db.GatewayConfigs.AsNoTracking().FirstAsync(ct);
        var total = await db.ProxyLogEvents.CountAsync(ct);
        var last24 = await db.ProxyLogEvents.CountAsync(x => x.CreatedAt >= now.AddHours(-24), ct);
        var last = await db.ProxyLogEvents.OrderByDescending(x => x.Id)
            .Select(x => (DateTime?)x.CreatedAt).FirstOrDefaultAsync(ct);
        return new ProxyLogStatus(total, last24, last, gateway.ProxyLogRetentionDays,
            gateway.ProxyLogLevel, gateway.ProxyLogEnabled, gateway.ProxyProbeMinutes);
    }

    public async Task<IReadOnlyList<ProxyLogEntryOption>> GetEntryOptionsAsync(CancellationToken ct)
        => await db.IpEntries.AsNoTracking()
            .OrderBy(e => e.Id)
            .Select(e => new ProxyLogEntryOption(e.Id, e.Remark ?? e.Address, e.GroupName))
            .ToListAsync(ct);

    private static readonly HashSet<string> InSegment = new(StringComparer.OrdinalIgnoreCase)
        { "tcp.accepted", "tcp.rejected", "auth.failed", "conn.reset", "conn.eof" };
    private static readonly HashSet<string> DialSegment = new(StringComparer.OrdinalIgnoreCase)
        { "dial.ok", "dial.failed", "dial.timeout", "dial.refused", "net.unreachable" };
    private static readonly HashSet<string> TargetSegment = new(StringComparer.OrdinalIgnoreCase)
        { "tls.ok", "tls.failed", "dns.failed" };

    public async Task<ProxyAttribution> AttributeAsync(ProxyLogQuery query, CancellationToken ct)
    {
        // 归因看的是「一段时间内的分布」，不分页：把筛选条件原样套上，只取类别计数。
        var baseQuery = Filter(db.ProxyLogEvents.AsNoTracking(), query with { Page = 1, PageSize = int.MaxValue });

        var grouped = await baseQuery
            .GroupBy(x => new { x.Category, x.Level })
            .Select(g => new { g.Key.Category, g.Key.Level, Count = g.Count() })
            .ToListAsync(ct);

        var counts = grouped
            .GroupBy(g => g.Category)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
        var failedByCategory = grouped
            .Where(g => g.Level == "error" || IsFailure(g.Category))
            .GroupBy(g => g.Category)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Count));

        int Sum(IEnumerable<string> keys, bool failedOnly)
            => keys.Sum(k => failedOnly
                ? failedByCategory.GetValueOrDefault(k)
                : counts.GetValueOrDefault(k));

        var segIn = new AttrSegment("client", "客户 → 本机入口", "接入、鉴权、握手", Sum(InSegment, false), Sum(InSegment, true));
        var segDial = new AttrSegment("dial", "本机 → 出口节点", "拨号、DNS、链路", Sum(DialSegment, false), Sum(DialSegment, true));
        var segTarget = new AttrSegment("target", "出口节点 → 目标站点", "TLS 握手、重置", Sum(TargetSegment, false), Sum(TargetSegment, true));

        var total = counts.Values.Sum();
        var failed = failedByCategory.Values.Sum();

        (string Verdict, string Detail, string? Suggest) verdict;
        if (total == 0)
        {
            verdict = ("这段时间没有事件", "换更长的时间范围，或确认采集是否开着（Xray 日志级别要 info 以上）。", null);
        }
        else if (segIn.Failed >= Math.Max(segDial.Failed, segTarget.Failed) && segIn.Failed > 0)
        {
            verdict = ("断在客户这一侧", $"本机入口段失败 {segIn.Failed} 次（拒绝 {counts.GetValueOrDefault("tcp.rejected")}、鉴权失败 {counts.GetValueOrDefault("auth.failed")}）。",
                "先核对这个客户的订阅是否最新、协议和端口是否对得上；这类失败换线路没用。");
        }
        else if (segDial.Failed > 0 && segDial.Failed >= segTarget.Failed)
        {
            var timeout = counts.GetValueOrDefault("dial.timeout");
            verdict = ("断在本机 → 出口节点这一段", $"拨号失败 {segDial.Failed} 次，其中超时 {timeout} 次。",
                "看这个节点的最近探测和线路质量；节点本身不通就换节点，别在客户端上折腾。");
        }
        else if (segTarget.Failed > 0)
        {
            verdict = ("断在出口节点 → 目标站点这一段", $"握手/解析失败 {segTarget.Failed} 次（TLS {counts.GetValueOrDefault("tls.failed")}、DNS {counts.GetValueOrDefault("dns.failed")}）。",
                "链路是通的，是目标站点一侧拒绝或解析不了：多见于网站风控、地区限制、目标域名本身挂了。");
        }
        else
        {
            verdict = ("这一段没看到失败", $"共 {total} 条事件，其中成功 {total - failed} 条。",
                "客户再说断，就把时间点往前挪到他复现的那几分钟再看。");
        }

        var evidence = await baseQuery
            .Where(x => x.Level == "error" || FailureCategories.Contains(x.Category))
            .OrderByDescending(x => x.CreatedAt)
            .Take(5)
            .Select(x => $"{x.CreatedAt.AddHours(8):HH:mm:ss} {(x.EntryName ?? ("#" + x.EntryId))} · {x.Category} · {x.Message}")
            .ToListAsync(ct);

        return new ProxyAttribution(total, failed, new[] { segIn, segDial, segTarget }, counts,
            verdict.Verdict, verdict.Detail, verdict.Suggest, evidence);
    }

    private static readonly string[] FailureCategories =
    {
        "tcp.rejected", "auth.failed", "dial.failed", "dial.timeout", "dial.refused",
        "dns.failed", "tls.failed", "conn.reset", "net.unreachable", "conn.eof"
    };

    private static bool IsFailure(string category) => FailureCategories.Contains(category);


    public async Task<int> PurgeAsync(int retentionDays, CancellationToken ct)
    {
        var days = Math.Clamp(retentionDays, 1, 30);
        var cutoff = DateTime.UtcNow.AddDays(-days);
        var deleted = 0;
        // 分批删，避免一次锁库太久。
        while (true)
        {
            var batch = await db.ProxyLogEvents.Where(x => x.CreatedAt < cutoff)
                .OrderBy(x => x.Id).Take(2000).ToListAsync(ct);
            if (batch.Count == 0) break;
            db.ProxyLogEvents.RemoveRange(batch);
            await db.SaveChangesAsync(ct);
            deleted += batch.Count;
            if (batch.Count < 2000) break;
        }
        return deleted;
    }

    private static IQueryable<ProxyLogEvent> Filter(IQueryable<ProxyLogEvent> q, ProxyLogQuery query)
    {
        if (query.FromUtc is { } from) q = q.Where(x => x.CreatedAt >= from);
        if (query.ToUtc is { } to) q = q.Where(x => x.CreatedAt <= to);
        if (query.EntryId is { } entry) q = q.Where(x => x.EntryId == entry);
        if (!string.IsNullOrWhiteSpace(query.Category))
            q = q.Where(x => x.Category == query.Category);
        if (!string.IsNullOrWhiteSpace(query.Level))
            q = q.Where(x => x.Level == query.Level);
        if (!string.IsNullOrWhiteSpace(query.ClientIp))
        {
            var c = query.ClientIp.Trim();
            q = q.Where(x => x.ClientIp != null && x.ClientIp.StartsWith(c));
        }
        if (query.OnlyFailed)
            q = q.Where(x => x.Level == "error"
                || x.Category == "tcp.rejected" || x.Category == "auth.failed" || x.Category == "dial.failed"
                || x.Category == "dial.timeout" || x.Category == "dial.refused" || x.Category == "dns.failed"
                || x.Category == "tls.failed" || x.Category == "conn.reset" || x.Category == "net.unreachable"
                || x.Category == "conn.eof");
        if (!string.IsNullOrWhiteSpace(query.Keyword))
        {
            var k = query.Keyword.Trim();
            q = q.Where(x => x.Message.Contains(k)
                || (x.Detail != null && x.Detail.Contains(k))
                || (x.ClientIp != null && x.ClientIp.Contains(k))
                || (x.TargetHost != null && x.TargetHost.Contains(k))
                || (x.TlsInfo != null && x.TlsInfo.Contains(k))
                || (x.EntryName != null && x.EntryName.Contains(k)));
        }
        return q;
    }

    private static string? Truncate(string? value, int max)
        => string.IsNullOrEmpty(value) ? null : (value.Length <= max ? value : value[..max]);
}
