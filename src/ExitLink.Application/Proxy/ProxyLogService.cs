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
