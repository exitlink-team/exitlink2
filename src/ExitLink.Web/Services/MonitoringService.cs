using ExitLink.Application.Abstractions;
using ExitLink.Application.Data;
using ExitLink.Application.IpPool;
using ExitLink.Domain.Enums;
using ExitLink.Infrastructure.Xray;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Services;

internal sealed record MonitoredNode(long Id, string Endpoint, string? Remark, string SocksUser)
{
    public string Label => string.IsNullOrWhiteSpace(Remark) || Remark == Endpoint
        ? $"#{Id} {Endpoint}" : $"#{Id} {Endpoint} · {Remark}";

    public bool Matches(string term) => Label.Contains(term, StringComparison.OrdinalIgnoreCase)
        || SocksUser.Contains(term, StringComparison.OrdinalIgnoreCase);
}

internal sealed record SourceConnection(string Ip, MonitoredNode[] Nodes);
internal enum TrafficSortField { Uplink, Downlink, Total }
internal sealed record TrafficOverviewQuery(DateOnly From, DateOnly To, string? Search, int Limit, TrafficSortField SortBy, bool Descending);
internal sealed record TrafficEntryUsageItem(string Endpoint, string? Remark, string SocksUser, long UplinkBytes, long DownlinkBytes, DateTimeOffset LastUpdatedAt)
{
    public long TotalBytes => UplinkBytes + DownlinkBytes;
}
internal sealed record TrafficDailyPoint(DateOnly Date, long UplinkBytes, long DownlinkBytes)
{
    public long TotalBytes => UplinkBytes + DownlinkBytes;
}
internal sealed record TrafficSummary(int NodeCount, long UplinkBytes, long DownlinkBytes, DateTimeOffset? LastUpdatedAt)
{
    public long TotalBytes => UplinkBytes + DownlinkBytes;
}
internal sealed record TrafficOverviewResult(TrafficSummary Summary, TrafficDailyPoint[] Daily, TrafficEntryUsageItem[] Entries);

internal sealed class MonitoringService(IDbContextFactory<AppDbContext> dbf, TrafficHistory history)
{
    // 监控页只投影节点标签，不读取密码或客户端凭据。
    private async Task<Dictionary<long, MonitoredNode>> GetNodesAsync(long[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.IpEntries.AsNoTracking().Where(n => ids.Contains(n.Id))
            .Select(n => new MonitoredNode(n.Id,
                n.OutboundMode == OutboundMode.LocalDirect ? "本机直出" : n.Address + ":" + n.Port,
                n.Remark, n.OutboundMode == OutboundMode.LocalDirect ? "" : n.SocksUser))
            .ToDictionaryAsync(n => n.Id, ct);
    }

    public async Task<SourceConnection[]> GetConnectionsAsync(OnlineCountSnapshot snapshot, CancellationToken ct)
    {
        var active = snapshot.Entries.Values.Where(e => e.OnlineIpCount > 0).ToArray();
        var nodes = await GetNodesAsync(active.Select(e => e.EntryId).ToArray(), ct);
        return GroupConnections(active, nodes);
    }

    internal static SourceConnection[] GroupConnections(IEnumerable<OnlineCountEntry> active, IReadOnlyDictionary<long, MonitoredNode> nodes)
        => active.Where(e => nodes.ContainsKey(e.EntryId))
            .SelectMany(e => e.OnlineIps, (e, ip) => (ip, e.EntryId))
            .GroupBy(x => x.ip, StringComparer.OrdinalIgnoreCase)
            .Select(g => new SourceConnection(g.Key, g.Select(x => nodes[x.EntryId]).DistinctBy(n => n.Id).OrderBy(n => n.Id).ToArray()))
            .ToArray();

    public async Task<TrafficOverviewResult> GetOverviewAsync(TrafficOverviewQuery query, CancellationToken ct)
    {
        var usage = history.Read(query.From, query.To);
        var nodes = await GetNodesAsync(usage.Select(x => x.EntryId).Distinct().ToArray(), ct);
        return Summarize(usage, nodes, query);
    }

    internal static TrafficOverviewResult Summarize(DailyUsage[] usage, IReadOnlyDictionary<long, MonitoredNode> nodes, TrafficOverviewQuery query)
    {
        var terms = IpEntrySearchTerms.Split(query.Search).Take(IpEntrySearchTerms.MaxTerms).ToArray();
        var matched = nodes.Values.Where(n => terms.Length == 0 || terms.Any(n.Matches)).Select(n => n.Id).ToHashSet();
        var rows = usage.Where(u => terms.Length == 0 || matched.Contains(u.EntryId)).ToArray();
        var entries = rows.GroupBy(u => u.EntryId).Select(group =>
        {
            nodes.TryGetValue(group.Key, out var node);
            return new TrafficEntryUsageItem(node?.Endpoint ?? $"#{group.Key}（已删除）", node?.Remark, node?.SocksUser ?? "",
                group.Sum(x => x.UplinkBytes), group.Sum(x => x.DownlinkBytes), group.Max(x => x.UpdatedAt));
        }).ToArray();
        var summary = new TrafficSummary(entries.Length, entries.Sum(x => x.UplinkBytes), entries.Sum(x => x.DownlinkBytes),
            entries.Max(x => (DateTimeOffset?)x.LastUpdatedAt));
        var daily = rows.GroupBy(u => u.Date).OrderBy(g => g.Key)
            .Select(g => new TrafficDailyPoint(g.Key, g.Sum(x => x.UplinkBytes), g.Sum(x => x.DownlinkBytes))).ToArray();
        long SortKey(TrafficEntryUsageItem row) => query.SortBy switch
        {
            TrafficSortField.Uplink => row.UplinkBytes,
            TrafficSortField.Downlink => row.DownlinkBytes,
            _ => row.TotalBytes
        };
        var sorted = query.Descending ? entries.OrderByDescending(SortKey) : entries.OrderBy(SortKey);
        return new(summary, daily, sorted.ThenBy(x => x.Endpoint).Take(query.Limit).ToArray());
    }
}
