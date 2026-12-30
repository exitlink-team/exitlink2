using ExitLink.Application.Data;
using ExitLink.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Application.Ops;

/// <summary>一个节点「还能用多久」的预测。DaysLeft 取「配额耗尽」和「到期」里更早的那个。</summary>
public sealed record ForecastRow(
    long Id,
    string Alias,
    long UsedBytes,
    long? QuotaBytes,
    DateTime? ExpiresAt,
    double AvgDailyBytes,
    double? DaysLeft,
    string Reason);

public interface IForecastService
{
    /// <summary>按剩余天数升序，只返回真的会耗尽（有配额或到期）的启用节点。</summary>
    Task<IReadOnlyList<ForecastRow>> ListAsync(int take, CancellationToken ct);
}

public sealed class ForecastService(IDbContextFactory<AppDbContext> dbf) : IForecastService
{
    public async Task<IReadOnlyList<ForecastRow>> ListAsync(int take, CancellationToken ct)
    {
        take = Math.Clamp(take, 1, 50);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var nodes = await db.IpEntries.AsNoTracking()
            .Where(e => e.Status == EntryStatus.Enabled && (e.QuotaBytes != null || e.ExpiresAt != null))
            .Select(e => new { e.Id, e.Address, e.Port, e.Remark, e.QuotaBytes, e.ExpiresAt })
            .ToListAsync(ct);
        if (nodes.Count == 0) return [];

        var ids = nodes.Select(n => n.Id).ToArray();
        var used = await CustomerService.UsageAsync(db, ids, ct);
        var avg = await CustomerService.AvgDailyAsync(db, ids, ct);
        var rows = new List<ForecastRow>(nodes.Count);

        foreach (var n in nodes)
        {
            var u = used.GetValueOrDefault(n.Id);
            var a = avg.GetValueOrDefault(n.Id);
            double? days = null;
            var reason = "";

            if (n.QuotaBytes is { } quota)
            {
                var remain = Math.Max(0, quota - u);
                if (remain <= 0) { days = 0; reason = "配额已用完"; }
                else if (a > 0) { days = remain / a; reason = $"按最近 3 天日均 {Giga(a)} 算"; }
                else reason = "最近没有流量，算不出速度";
            }

            if (n.ExpiresAt is { } expires)
            {
                var d = Math.Max(0, (expires - DateTime.UtcNow).TotalDays);
                if (days is null || d < days)
                {
                    days = d;
                    reason = d <= 0 ? "已到期"
                        : n.QuotaBytes is null ? "按到期时间算"
                        : "到期时间比配额先用完";
                }
            }

            rows.Add(new ForecastRow(n.Id, OpsService.LinkAliasName(n.Remark, n.Address,
                OutboundMode.Socks5Landing), u, n.QuotaBytes, n.ExpiresAt, a, days is null ? null : Math.Round(days.Value, 1), reason));
        }

        return rows.OrderBy(r => r.DaysLeft ?? double.MaxValue).Take(take).ToList();
    }

    private static string Giga(double bytes) => $"{bytes / 1024d / 1024 / 1024:0.##} GB";
}
