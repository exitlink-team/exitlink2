using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using ExitLink.Infrastructure.Xray;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Workers;

/// <summary>
/// 把 Xray 的累计计数器按分钟落成「每节点每天」的增量表，
/// 这样面板重启、Xray 重启、换版本之后，累计用量和配额判断都还有据可依。
/// </summary>
internal sealed class TrafficDailyWorker(
    IDbContextFactory<AppDbContext> dbf,
    IXrayTrafficSnapshotProvider traffic,
    ILogger<TrafficDailyWorker> log) : BackgroundService
{
    private XrayTrafficSnapshot _previous = XrayTrafficSnapshot.Empty;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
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
                    log.LogWarning(ex, "流量落库失败，等下一次采样");
                }

                await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task SampleAsync(CancellationToken ct)
    {
        var sample = traffic.Current;
        if (!sample.Available || sample.SampledAt is not { } sampledAt) return;
        if (_previous.SampledAt >= sampledAt) return;

        // Xray 重启后计数器归零，不能把「0 - 旧值」算成负增长。
        var restarted = sample.XrayUptimeSeconds < _previous.XrayUptimeSeconds;
        var before = restarted ? XrayTrafficSnapshot.Empty : _previous;
        _previous = sample;
        if (restarted) log.LogInformation("检测到 Xray 重启，本分钟流量增量按 0 起算");

        var deltas = new Dictionary<long, (long Up, long Down)>();
        foreach (var (id, current) in sample.Entries)
        {
            var prev = before.Entries.GetValueOrDefault(id);
            var up = Math.Max(0, current.UplinkBytes - prev.UplinkBytes);
            var down = Math.Max(0, current.DownlinkBytes - prev.DownlinkBytes);
            if (up > 0 || down > 0) deltas[id] = (up, down);
        }
        if (deltas.Count == 0) return;

        var date = DateOnly.FromDateTime(sampledAt.LocalDateTime);
        var ids = deltas.Keys.ToArray();
        await using var db = await dbf.CreateDbContextAsync(ct);
        var existing = await db.EntryTrafficDailies
            .Where(d => d.Date == date && ids.Contains(d.IpEntryId))
            .ToDictionaryAsync(d => d.IpEntryId, ct);

        foreach (var (id, delta) in deltas)
        {
            if (existing.TryGetValue(id, out var row))
            {
                row.UplinkBytes += delta.Up;
                row.DownlinkBytes += delta.Down;
                row.UpdatedAt = DateTime.UtcNow;
            }
            else
            {
                db.EntryTrafficDailies.Add(new EntryTrafficDaily
                {
                    IpEntryId = id,
                    Date = date,
                    UplinkBytes = delta.Up,
                    DownlinkBytes = delta.Down
                });
            }
        }
        await db.SaveChangesAsync(ct);
    }
}
