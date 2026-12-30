using ExitLink.Application.Data;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Services;

public sealed record TrafficDayPoint(DateOnly Date, long UplinkBytes, long DownlinkBytes)
{
    public long TotalBytes => UplinkBytes + DownlinkBytes;
}

public sealed record TrafficEntryPoint(
    long EntryId, string Endpoint, string? Remark, string? SocksUser,
    long UplinkBytes, long DownlinkBytes, DateTime LastUpdatedAt)
{
    public long TotalBytes => UplinkBytes + DownlinkBytes;
}

public sealed record MetricsHourPoint(DateTime Hour, long UplinkBytes, long DownlinkBytes, int PeakIps, int LastIps)
{
    public long TotalBytes => UplinkBytes + DownlinkBytes;
}

public sealed record TrafficRangeResult(
    IReadOnlyList<TrafficDayPoint> Days,
    IReadOnlyList<TrafficEntryPoint> Entries,
    DateTime? LastUpdatedAt)
{
    public long TotalBytes => Days.Sum(d => d.TotalBytes);
    public long UplinkBytes => Days.Sum(d => d.UplinkBytes);
    public long DownlinkBytes => Days.Sum(d => d.DownlinkBytes);
    public int NodeCount => Entries.Count(e => e.TotalBytes > 0);
}

/// <summary>
/// 读落库的运行数据（EntryTrafficDaily 按天、MetricsHour 按小时），
/// 面板重启不会丢历史。流量页、在线连接页、客户详情都用它，避免各自再去读内存里的临时快照。
/// </summary>
public sealed class MetricsHistoryService(IDbContextFactory<AppDbContext> dbf)
{
    /// <summary>按天 + 按节点的区间用量（数据来源 EntryTrafficDaily）。</summary>
    public async Task<TrafficRangeResult> GetTrafficRangeAsync(DateOnly fromDay, DateOnly toDay, string? search, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);

        var daily = await db.EntryTrafficDailies.AsNoTracking()
            .Where(d => d.Date >= fromDay && d.Date <= toDay)
            .GroupBy(d => d.Date)
            .Select(g => new TrafficDayPoint(g.Key, g.Sum(x => x.UplinkBytes), g.Sum(x => x.DownlinkBytes)))
            .ToListAsync(ct);

        var query = from d in db.EntryTrafficDailies.AsNoTracking()
                    join e in db.IpEntries.AsNoTracking() on d.IpEntryId equals e.Id
                    where d.Date >= fromDay && d.Date <= toDay
                    group new { d, e } by new { e.Id, e.Address, e.Port, e.Remark, e.SocksUser } into g
                    select new TrafficEntryPoint(
                        g.Key.Id,
                        g.Key.Address,
                        g.Key.Remark,
                        g.Key.SocksUser,
                        g.Sum(x => x.d.UplinkBytes),
                        g.Sum(x => x.d.DownlinkBytes),
                        g.Max(x => x.d.UpdatedAt));

        var entries = await query.ToListAsync(ct);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var key = search.Trim();
            entries = entries.Where(e =>
                (e.Endpoint?.Contains(key, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (e.Remark?.Contains(key, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (e.SocksUser?.Contains(key, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        }

        entries = entries.OrderByDescending(e => e.TotalBytes).ToList();
        return new TrafficRangeResult(daily.OrderBy(d => d.Date).ToList(), entries,
            entries.Count > 0 ? entries.Max(e => e.LastUpdatedAt) : null);
    }

    /// <summary>最近 N 小时的小时级流量与在线人数（数据来源 MetricsHour）。</summary>
    public async Task<IReadOnlyList<MetricsHourPoint>> GetRecentHoursAsync(int hours, CancellationToken ct)
    {
        hours = Math.Clamp(hours, 1, 24 * MetricsRetentionDays);
        var now = DateTime.UtcNow;
        var fromHour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc)
            .AddHours(-(hours - 1));

        await using var db = await dbf.CreateDbContextAsync(ct);
        var rows = await db.MetricsHours.AsNoTracking()
            .Where(m => m.Hour >= fromHour)
            .GroupBy(m => m.Hour)
            .Select(g => new MetricsHourPoint(
                g.Key,
                g.Sum(x => x.UplinkBytes),
                g.Sum(x => x.DownlinkBytes),
                g.Sum(x => x.PeakIps),
                g.Sum(x => x.LastIps)))
            .ToListAsync(ct);

        var byHour = rows.ToDictionary(r => r.Hour);
        var list = new List<MetricsHourPoint>(hours);
        for (var i = 0; i < hours; i++)
        {
            var hour = fromHour.AddHours(i);
            list.Add(byHour.TryGetValue(hour, out var row)
                ? row with { Hour = hour.ToLocalTime() }
                : new MetricsHourPoint(hour.ToLocalTime(), 0, 0, 0, 0));
        }
        return list;
    }

    /// <summary>某个客户最近的区间用量（客户详情抽屉用）。</summary>
    public async Task<TrafficRangeResult> GetCustomerTrafficAsync(long customerId, int days, CancellationToken ct)
    {
        days = Math.Clamp(days, 1, MetricsRetentionDays);
        var toDay = DateOnly.FromDateTime(DateTime.Now);
        var fromDay = toDay.AddDays(-(days - 1));

        await using var db = await dbf.CreateDbContextAsync(ct);
        var entryIds = await db.IpEntries.AsNoTracking()
            .Where(e => e.CustomerId == customerId)
            .Select(e => e.Id)
            .ToListAsync(ct);
        if (entryIds.Count == 0) return new TrafficRangeResult([], [], null);

        var daily = await db.EntryTrafficDailies.AsNoTracking()
            .Where(d => entryIds.Contains(d.IpEntryId) && d.Date >= fromDay && d.Date <= toDay)
            .GroupBy(d => d.Date)
            .Select(g => new TrafficDayPoint(g.Key, g.Sum(x => x.UplinkBytes), g.Sum(x => x.DownlinkBytes)))
            .OrderBy(x => x.Date)
            .ToListAsync(ct);

        var up = daily.Sum(d => d.UplinkBytes);
        var down = daily.Sum(d => d.DownlinkBytes);
        var entries = new List<TrafficEntryPoint>
        {
            new(customerId, "合计", null, null, up, down, DateTime.UtcNow)
        };
        return new TrafficRangeResult(daily, entries, DateTime.UtcNow);
    }

    public const int MetricsRetentionDays = 30;
}
