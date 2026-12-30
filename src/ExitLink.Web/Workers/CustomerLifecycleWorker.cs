using ExitLink.Application.Data;
using ExitLink.Application.Ops;
using ExitLink.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Workers;

/// <summary>
/// 试用与到期的自动化流水：不用等人点，到点就把状态推下去。
/// 规则：试用客户到期即停用（不给宽限）；正式客户到期后再等 ExpireGraceDays 天才停用。
/// 每次停用都写一条铃铛 + 走一次告警推送（推送受订阅开关控制）。
/// </summary>
public sealed class CustomerLifecycleWorker(
    IDbContextFactory<AppDbContext> dbf,
    IServiceScopeFactory scopes,
    IWebhookNotifier notifier,
    ILogger<CustomerLifecycleWorker> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning(ex, "客户到期流水这一轮失败"); }

            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var gateway = await db.GatewayConfigs.AsNoTracking().FirstOrDefaultAsync(ct);
        if (gateway?.MaintenanceUntil is { } until && until > DateTime.UtcNow) return;

        var graceDays = Math.Max(0, gateway?.ExpireGraceDays ?? 0);
        var now = DateTime.UtcNow;
        var target = new AlertTarget(gateway?.AlertWebhookUrl, gateway?.TelegramBotToken, gateway?.TelegramChatId);

        var candidates = await db.Customers
            .Where(c => c.Enabled && c.ExpiresAt != null && c.ExpiresAt <= now)
            .ToListAsync(ct);

        var stopped = new List<(string Name, string Reason)>();
        foreach (var c in candidates)
        {
            var deadline = c.ExpiresAt!.Value.AddDays(c.IsTrial ? 0 : graceDays);
            if (deadline > now) continue;

            c.Enabled = false;
            c.DisabledAt = now;
            c.DisabledReason = c.IsTrial ? "试用到期，系统自动停用" : $"到期超过 {graceDays} 天宽限，系统自动停用";
            c.UpdatedAt = now;
            stopped.Add((c.Name, c.DisabledReason));
        }

        if (stopped.Count == 0) return;

        await db.SaveChangesAsync(ct);
        log.LogInformation("客户生命周期：自动停用 {Count} 个（{Names}）", stopped.Count,
            string.Join("、", stopped.Take(5).Select(s => s.Name)));

        using var scope = scopes.CreateScope();
        var notices = scope.ServiceProvider.GetRequiredService<IPanelNotificationService>();
        var summary = string.Join("；", stopped.Take(5).Select(s => $"{s.Name}（{s.Reason}）"));
        await notices.AddAsync("customer-expired", "warning", $"自动停用 {stopped.Count} 个客户", summary, null, ct);

        if (target.Any)
        {
            var message = string.Join("\n", stopped.Select(s => $"· {s.Name}：{s.Reason}"));
            await notifier.SendAsync(target,
                new AlertEvent("customer-expired", $"自动停用 {stopped.Count} 个到期客户",
                    message + "\n\n续费后到「客户」页把账号重新启用即可。", AlertLevel.Warning), ct);
        }
    }
}
