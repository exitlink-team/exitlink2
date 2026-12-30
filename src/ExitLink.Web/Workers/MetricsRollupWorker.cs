using ExitLink.Application.Abstractions;
using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using ExitLink.Infrastructure.Xray;
using ExitLink.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Workers;

/// <summary>
/// 把「流量增量」和「在线人数」按小时落库（MetricsHour，保留 30 天）。
/// 面板重启、Xray 重启都不会再把历史曲线清空：流量页 24 小时 / 7 天曲线、在线人数曲线都读这张表。
/// </summary>
internal sealed class MetricsRollupWorker(
    IDbContextFactory<AppDbContext> dbf,
    IXrayTrafficSnapshotProvider traffic,
    IOnlineSnapshotService online,
    ILogger<MetricsRollupWorker> log) : BackgroundService
{
    public const int RetentionDays = 30;

    private XrayTrafficSnapshot _previous = XrayTrafficSnapshot.Empty;
    private DateTime _lastCleanup = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 启动先来一次，让刚重启的面板立刻补上当前这一格。
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SampleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "小时指标落库失败，等下一次采样");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task SampleAsync(CancellationToken ct)
    {
        var deltas = ReadTrafficDeltas();
        var onlineByEntry = await ReadOnlineAsync(ct);
        if (deltas.Count == 0 && onlineByEntry.Count == 0) return;

        var hour = TruncateToHour(DateTime.UtcNow);
        var ids = deltas.Keys.Concat(onlineByEntry.Keys).Distinct().ToArray();

        await using var db = await dbf.CreateDbContextAsync(ct);
        var rows = await db.MetricsHours
            .Where(m => m.Hour == hour && ids.Contains(m.IpEntryId))
            .ToDictionaryAsync(m => m.IpEntryId, ct);

        foreach (var id in ids)
        {
            if (!rows.TryGetValue(id, out var row))
            {
                row = new MetricsHour { IpEntryId = id, Hour = hour };
                db.MetricsHours.Add(row);
            }

            if (deltas.TryGetValue(id, out var d))
            {
                row.UplinkBytes += d.Up;
                row.DownlinkBytes += d.Down;
            }

            var ips = onlineByEntry.GetValueOrDefault(id);
            row.LastIps = ips;
            row.PeakIps = Math.Max(row.PeakIps, ips);
            row.UpdatedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        await CleanupAsync(db, ct);
    }

    private Dictionary<long, (long Up, long Down)> ReadTrafficDeltas()
    {
        var sample = traffic.Current;
        if (!sample.Available || sample.SampledAt is not { } sampledAt) return [];
        if (_previous.SampledAt >= sampledAt) return [];

        // Xray 重启后计数器归零，不能把「0 - 旧值」算成负增长。
        var restarted = sample.XrayUptimeSeconds < _previous.XrayUptimeSeconds;
        var before = restarted ? XrayTrafficSnapshot.Empty : _previous;
        _previous = sample;

        var deltas = new Dictionary<long, (long Up, long Down)>();
        foreach (var (id, current) in sample.Entries)
        {
            var prev = before.Entries.GetValueOrDefault(id);
            var up = Math.Max(0, current.UplinkBytes - prev.UplinkBytes);
            var down = Math.Max(0, current.DownlinkBytes - prev.DownlinkBytes);
            if (up > 0 || down > 0) deltas[id] = (up, down);
        }
        return deltas;
    }

    private async Task<Dictionary<long, int>> ReadOnlineAsync(CancellationToken ct)
    {
        try
        {
            var snapshot = await online.GetSnapshotAsync(ct);
            if (!snapshot.XrayReachable) return [];
            return snapshot.Entries.ToDictionary(e => e.Key, e => e.Value.OnlineIpCount);
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "取在线快照失败，这一分钟只记流量");
            return [];
        }
    }

    private async Task CleanupAsync(AppDbContext db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (now - _lastCleanup < TimeSpan.FromHours(1)) return;
        _lastCleanup = now;
        var cutoff = TruncateToHour(now).AddDays(-RetentionDays);
        var removed = await db.MetricsHours.Where(m => m.Hour < cutoff).ExecuteDeleteAsync(ct);
        if (removed > 0) log.LogInformation("清理超过 {Days} 天的小时指标 {Count} 行", RetentionDays, removed);
    }

    internal static DateTime TruncateToHour(DateTime value)
        => new(value.Year, value.Month, value.Day, value.Hour, 0, 0, DateTimeKind.Utc);
}
