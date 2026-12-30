using ExitLink.Application.Data;
using ExitLink.Domain.Enums;
using ExitLink.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Workers;

/// <summary>
/// 每天定时推一条摘要：今天到期、快超额、上游异常的节点，加上昨天的流量总量。
/// 只在配了 webhook / Telegram 时推送，站内通知表始终写一条。
/// </summary>
internal sealed class DigestWorker(
    IDbContextFactory<AppDbContext> dbf,
    IWebhookNotifier notifier,
    ILogger<DigestWorker> log) : BackgroundService
{
    private static readonly TimeSpan PanelOffset = TimeSpan.FromHours(8);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // 启动 2 分钟后先看一眼，避免守护进程和用户同时抢库。
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await RunOnceAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { log.LogWarning(ex, "每日摘要这一轮失败，等下一小时"); }

                await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var gateway = await db.GatewayConfigs.AsNoTracking().FirstOrDefaultAsync(ct);
        if (gateway is null || !gateway.DigestEnabled) return;

        var nowLocal = DateTime.UtcNow.Add(PanelOffset);
        if (nowLocal.Hour < gateway.DigestHour) return;
        var today = DateOnly.FromDateTime(nowLocal);
        if (gateway.DigestLastAt is { } last && DateOnly.FromDateTime(last.Add(PanelOffset)) >= today) return;

        var nodes = await db.IpEntries.AsNoTracking().ToListAsync(ct);
        var enabled = nodes.Where(n => n.Status == EntryStatus.Enabled).ToArray();
        var usage = await UsageAsync(db, enabled.Select(n => n.Id).ToArray(), ct);

        var expiryDays = Math.Max(1, gateway.AlertExpiryDays);
        var quotaPercent = Math.Clamp(gateway.AlertQuotaPercent, 1, 100);

        var expiring = enabled.Where(n => n.ExpiresAt is { } e && (e - DateTime.UtcNow).TotalDays <= expiryDays).ToArray();
        var nearQuota = enabled.Where(n => n.QuotaBytes is { } q && q > 0 &&
            usage.GetValueOrDefault(n.Id) * 100d / q >= quotaPercent).ToArray();
        var unhealthy = enabled.Where(n => n.HealthFailures > 0 || n.AutoDisabledReason is not null).ToArray();

        var lines = new List<string>
        {
            $"节点：启用 {enabled.Length} / 共 {nodes.Count}",
            $"今天到期或已过期：{expiring.Length} 个",
            $"用量已超 {quotaPercent}%：{nearQuota.Length} 个",
            $"上游有异常：{unhealthy.Length} 个"
        };
        if (expiring.Length > 0)
            lines.Add("要到期的：" + string.Join("；", expiring.Take(6).Select(n =>
                $"#{n.Id} {(string.IsNullOrWhiteSpace(n.Remark) ? n.Address : n.Remark)} {n.ExpiresAt!.Value.Add(PanelOffset):MM-dd HH:mm}")));
        if (nearQuota.Length > 0)
            lines.Add("快超额的：" + string.Join("；", nearQuota.Take(6).Select(n =>
            {
                var q = n.QuotaBytes!.Value;
                var used = usage.GetValueOrDefault(n.Id);
                return $"#{n.Id} {(string.IsNullOrWhiteSpace(n.Remark) ? n.Address : n.Remark)} {used * 100d / q:0}%";
            })));

        var title = $"每日摘要 {nowLocal:MM-dd}";
        var message = string.Join('\n', lines);
        var alert = new AlertEvent("daily-digest", title, message, AlertLevel.Info);

        await notifier.SendAsync(new AlertTarget(gateway.AlertWebhookUrl, gateway.TelegramBotToken, gateway.TelegramChatId), alert, ct);
        db.PanelNotifications.Add(new Domain.Entities.PanelNotification
        {
            Kind = "daily-digest",
            Level = "info",
            Title = title,
            Message = message.Length > 1000 ? message[..1000] : message,
            CreatedAt = DateTime.UtcNow
        });
        gateway.DigestLastAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        log.LogInformation("每日摘要已推送：{Message}", message);
    }

    private static async Task<Dictionary<long, long>> UsageAsync(AppDbContext db, long[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var rows = await db.EntryTrafficDailies.AsNoTracking()
            .Where(d => ids.Contains(d.IpEntryId))
            .GroupBy(d => d.IpEntryId)
            .Select(g => new { Id = g.Key, Total = g.Sum(x => x.UplinkBytes + x.DownlinkBytes) })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.Id, r => r.Total);
    }
}
