using ExitLink.Application.Data;
using ExitLink.Application.IpPool;
using ExitLink.Domain.Enums;
using ExitLink.Infrastructure.Xray;
using ExitLink.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Workers;

/// <summary>
/// 巡检器（v1.2 运维中心的核心）：
/// 1. 上游健康巡检：面板直连客户的 SOCKS5 落地，做 SOCKS5 握手认证；连续失败达到阈值时——
///    开了「自动摘除」开关的节点自动停用，没开的只推送告警；
/// 2. 到期 / 超额：到时间的、用量超配额的自动停用；
/// 3. 面板证书：到期前 7 天推送提醒。
/// 所有告警都发到「运维设置」里的 webhook，同一件事 30 分钟内只推一次。
/// </summary>
internal sealed class GuardianWorker(
    IServiceScopeFactory scopes,
    IDbContextFactory<AppDbContext> dbf,
    IWebhookNotifier notifier,
    NodeProbeService prober,
    IConfiguration cfg,
    IServiceProvider services,
    ExitLink.Web.Services.MailNotifier mail,
    ILogger<GuardianWorker> log) : BackgroundService
{
    private static readonly TimeSpan HealthAlertWindow = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan QuotaAlertWindow = TimeSpan.FromHours(12);
    private readonly Dictionary<string, DateTime> _sent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _suppressed = new(StringComparer.Ordinal);
    private DateTime? _lastNoticePurge;

    private int IntervalSeconds => Math.Clamp(cfg.GetValue("Ops:HealthCheckIntervalSeconds", 180), 30, 3600);
    private int FailureThreshold => Math.Clamp(cfg.GetValue("Ops:FailureThreshold", 3), 1, 20);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation("GuardianWorker 启动：巡检间隔 {Interval}s，摘除阈值 {Threshold} 次", IntervalSeconds, FailureThreshold);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    log.LogWarning(ex, "巡检一轮失败，等下一轮");
                }

                await Task.Delay(TimeSpan.FromSeconds(IntervalSeconds), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var gateway = await db.GatewayConfigs.AsNoTracking().FirstOrDefaultAsync(ct);
        var target = new AlertTarget(gateway?.AlertWebhookUrl, gateway?.TelegramBotToken, gateway?.TelegramChatId);

        var entries = await db.IpEntries
            .Where(e => e.Status == EntryStatus.Enabled || e.AutoDisabledReason != null)
            .ToListAsync(ct);

        var usage = await db.EntryTrafficDailies.AsNoTracking()
            .GroupBy(d => d.IpEntryId)
            .Select(g => new { Id = g.Key, Total = g.Sum(x => x.UplinkBytes + x.DownlinkBytes) })
            .ToDictionaryAsync(x => x.Id, x => x.Total, ct);

        var now = DateTime.UtcNow;

        // 维护窗口内什么都不做：不自动摘除、不告警，免得正改配置时被连环提醒打断。
        if (gateway?.MaintenanceUntil is { } maintainUntil && maintainUntil > now)
        {
            log.LogDebug("维护窗口到 {Until}，本轮巡检跳过", maintainUntil.AddHours(8));
            return;
        }

        var changed = false;
        var patrolEnabled = gateway?.PatrolEnabled ?? true;
        var alertExpiryDays = gateway?.AlertExpiryDays ?? 3;
        var alertQuotaPercent = gateway?.AlertQuotaPercent ?? 80;
        var graceDays = gateway?.ExpireGraceDays ?? 0;
        var panelOffset = TimeSpan.FromHours(8);

        foreach (var entry in entries)
        {
            var used = usage.GetValueOrDefault(entry.Id);

            // ---- 到期 / 超额 ----
            if (entry.Status == EntryStatus.Enabled)
            {
                if (entry.ExpiresAt is { } expires && expires <= now)
                {
                    await DisableAsync(entry, $"到期（{expires:yyyy-MM-dd}）", ct);
                    await AlertAsync(target, new AlertEvent("entry-expired", "节点到期已摘除",
                        $"节点 {Alias(entry)} 已于 {expires:yyyy-MM-dd} 到期，已自动停用。", AlertLevel.Warning, entry.Id),
                        QuotaAlertWindow, db, ct);
                    changed = true;
                    continue;
                }

                // ---- 提前提醒：到期前 N 天、用量到 X%（只是推消息，不动状态）----
                if (alertExpiryDays > 0 && entry.ExpiresAt is { } soon)
                {
                    var left = soon - now;
                    if (left > TimeSpan.Zero && left <= TimeSpan.FromDays(alertExpiryDays))
                    {
                        await AlertAsync(target, new AlertEvent("entry-expiring", "节点快到期",
                            $"节点 {Alias(entry)} 将于 {soon.Add(panelOffset):yyyy-MM-dd HH:mm}（北京时间）到期，还剩 {left.TotalDays:0.#} 天。" +
                            (left.TotalDays <= 1 ? "已经不足一天，记得提醒客户续费。" : string.Empty),
                            left.TotalDays <= 1 ? AlertLevel.Warning : AlertLevel.Info, entry.Id),
                            QuotaAlertWindow, db, ct);
                    }
                }

                if (alertQuotaPercent is > 0 and < 100 && entry.QuotaBytes is { } alertQuota && alertQuota > 0 && used < alertQuota)
                {
                    var pct = used * 100d / alertQuota;
                    if (pct >= alertQuotaPercent)
                    {
                        await AlertAsync(target, new AlertEvent("entry-quota-soon", "节点用量接近配额",
                            $"节点 {Alias(entry)} 已用 {Giga(used)} / {Giga(alertQuota)}（{pct:0.#}%），" +
                            $"到 100% 会自动停用；现在提醒，免得客户突然断。",
                            pct >= 95 ? AlertLevel.Warning : AlertLevel.Info, entry.Id),
                            QuotaAlertWindow, db, ct);
                    }
                }

                if (entry.QuotaBytes is { } quota && used >= quota)
                {
                    await DisableAsync(entry, $"流量超额（{Giga(used)} / {Giga(quota)}）", ct);
                    await AlertAsync(target, new AlertEvent("entry-quota", "节点流量超额已摘除",
                        $"节点 {Alias(entry)} 用量 {Giga(used)} 已超过配额 {Giga(quota)}，已自动停用。", AlertLevel.Warning, entry.Id),
                        QuotaAlertWindow, db, ct);
                    changed = true;
                    continue;
                }
            }

            // ---- 上游健康巡检（本机直出没有上游，跳过；巡检开关关掉时整段跳过）----
            if (patrolEnabled && entry.OutboundMode != OutboundMode.LocalDirect && entry.Status == EntryStatus.Enabled)
            {
                // 巡检走的是同一条检测逻辑（握手 + 认证 + CONNECT 出网），
                // 所以列表页的「可用 / 延迟」和巡检结论永远一致。
                var probe = await prober.ProbeAsync(entry, ct);
                var ok = probe.Ok;
                var error = probe.Error;
                entry.LastHealthAt = now;
                entry.LastProbeAt = now;
                entry.LastProbeOk = ok;
                entry.LastProbeLatencyMs = ok ? probe.LatencyMs : null;
                entry.LastProbeError = ok ? null : error;
                changed = true;

                if (ok)
                {
                    var wasFailing = entry.HealthFailures >= FailureThreshold;
                    entry.HealthFailures = 0;
                    entry.HealthError = null;
                    if (wasFailing)
                        await AlertAsync(target, new AlertEvent("entry-recovered", "节点上游已恢复",
                            $"节点 {Alias(entry)} 上游 {entry.Address}:{entry.Port} 重新可用了。", AlertLevel.Info, entry.Id),
                            HealthAlertWindow, db, ct);
                }
                else
                {
                    entry.HealthFailures++;
                    entry.HealthError = Shorten(error);
                    if (entry.HealthFailures >= FailureThreshold)
                    {
                        var removed = false;
                        Domain.Entities.IpEntry? switchedTo = null;
                        if (entry.AutoRemoveOnFailure)
                        {
                            // 配了备用节点：主节点判死时先把备用顶上去，再下线主节点，客户不中断。
                            if (entry.BackupEntryId is { } backupId && backupId != entry.Id)
                            {
                                var backup = await db.IpEntries.FirstOrDefaultAsync(e => e.Id == backupId, ct);
                                if (backup is { Status: EntryStatus.Disabled })
                                {
                                    await SetStatusAsync(backup, EntryStatus.Enabled, ct);
                                    backup.HealthFailures = 0;
                                    backup.HealthError = null;
                                    backup.AutoDisabledReason = null;
                                    backup.LastProbeOk = null;
                                    backup.UpdatedAt = DateTime.UtcNow;
                                    switchedTo = backup;
                                }
                            }

                            await DisableAsync(entry,
                                switchedTo is null
                                    ? $"上游连续失败 {entry.HealthFailures} 次：{entry.HealthError}"
                                    : $"上游连续失败 {entry.HealthFailures} 次，已切备用 #{switchedTo.Id}", ct);
                            removed = true;
                        }

                        var failoverNote = switchedTo is null
                            ? ""
                            : $"已自动启用备用节点 {Alias(switchedTo)}（{switchedTo.Address}:{switchedTo.Port}），主节点下线。";
                        await AlertAsync(target, new AlertEvent(
                            switchedTo is null ? (removed ? "entry-removed" : "entry-unhealthy") : "entry-failover",
                            switchedTo is null ? (removed ? "上游异常，节点已自动摘除" : "上游异常（节点未摘除）") : "上游异常，已切到备用节点",
                            $"节点 {Alias(entry)} → {entry.Address}:{entry.Port} 连续 {entry.HealthFailures} 次失败：{entry.HealthError}。" +
                            (removed ? failoverNote + "该节点开了自动摘除，已从入口下线。" : "该节点没开自动摘除，只在告警，状态未改动。"),
                            removed ? AlertLevel.Critical : AlertLevel.Warning, entry.Id),
                            HealthAlertWindow, db, ct);
                        changed = true;
                    }
                }
            }

            // 手动重新启用过的节点，顺手把自动停用原因清掉
            if (entry.Status == EntryStatus.Enabled && entry.AutoDisabledReason is not null)
                entry.AutoDisabledReason = null;
        }

        if (changed) await db.SaveChangesAsync(ct);

        // ---- 到期宽限：到期停了 N 天还没处理的，直接删掉，别让节点一直占着 ID ----
        if (graceDays > 0)
        {
            var expiredLongAgo = entries
                .Where(e => e.Status == EntryStatus.Disabled
                            && e.ExpiresAt is { } exp && exp.AddDays(graceDays) <= now
                            && e.AutoDisabledReason is not null && e.AutoDisabledReason.StartsWith("到期"))
                .Take(50)
                .ToList();
            foreach (var entry in expiredLongAgo)
            {
                try
                {
                    var name = Alias(entry);
                    // 换个上下文删，删完把本上下文里的跟踪实体摘掉，避免 SaveChanges 又去改它。
                    using var scope = scopes.CreateScope();
                    var svc = scope.ServiceProvider.GetRequiredService<IIpEntryService>();
                    await svc.DeleteAsync(entry.Id, ct);
                    db.Entry(entry).State = Microsoft.EntityFrameworkCore.EntityState.Detached;
                    db.AuditLogs.Add(new Domain.Entities.AuditLog
                    {
                        Actor = "system", Action = "entry.auto-delete", TargetType = "entry", TargetId = entry.Id,
                        TargetName = name, CreatedAt = DateTime.UtcNow,
                        Detail = $"到期后已超过 {graceDays} 天宽限期，自动删除（到期时间 {entry.ExpiresAt!.Value.Add(panelOffset):yyyy-MM-dd HH:mm} 北京时间）"
                    });
                    await db.SaveChangesAsync(ct);
                    await AlertAsync(target, new AlertEvent("entry-auto-deleted", "到期节点已自动清理",
                        $"节点 {name} 到期已超 {graceDays} 天宽限，已自动删除，客户链接同时失效。", AlertLevel.Warning, entry.Id),
                        QuotaAlertWindow, db, ct);
                    log.LogWarning("节点 {Id}({Alias}) 超出宽限期已删除", entry.Id, name);
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "宽限期清理节点 {Id} 失败", entry.Id);
                }
            }
        }

        // ---- 站内通知只留 30 天，每天清一次 ----
        if (_lastNoticePurge is null || now - _lastNoticePurge.Value >= TimeSpan.FromHours(24))
        {
            _lastNoticePurge = now;
            try
            {
                var removedNotices = await db.PanelNotifications
                    .Where(n => n.CreatedAt < now.AddDays(-30))
                    .ExecuteDeleteAsync(ct);
                if (removedNotices > 0) log.LogInformation("清理过期站内通知 {Count} 条", removedNotices);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "清理站内通知失败");
            }
        }

        // ---- 客户到期提醒：到期前 7 / 3 / 1 天各提醒一次 ----
        if (gateway?.CustomerExpiryRemind ?? true)
        {
            var customersSoon = await db.Customers.AsNoTracking()
                .Where(c => c.Enabled && c.ExpiresAt != null && c.ExpiresAt > now)
                .ToListAsync(ct);
            foreach (var customer in customersSoon)
            {
                var left = customer.ExpiresAt!.Value - now;
                var days = (int)Math.Ceiling(left.TotalDays);
                if (days is not (7 or 3 or 1)) continue;
                await AlertAsync(target, new AlertEvent("customer-expiring", "客户快到期",
                    $"客户「{customer.Name}」将于 {customer.ExpiresAt.Value.Add(panelOffset):yyyy-MM-dd HH:mm}（北京时间）到期，还剩 {days} 天。" +
                    (days == 1 ? "今天可以再催一次续费。" : "记得提前联系续费，别到点直接停。"),
                    days == 1 ? AlertLevel.Warning : AlertLevel.Info),
                    TimeSpan.FromHours(20), db, ct);
            }
        }

        // ---- 客户级：用量水位 70/90/100、并发超限、待处理续费申请 ----
        var customerUsage = await db.EntryTrafficDailies.AsNoTracking()
            .Where(d => d.Date >= DateOnly.FromDateTime(now.AddDays(-400)))
            .Join(db.IpEntries.AsNoTracking().Where(e => e.CustomerId != null), d => d.IpEntryId, e => e.Id,
                (d, e) => new { e.CustomerId, Bytes = d.UplinkBytes + d.DownlinkBytes })
            .GroupBy(x => x.CustomerId)
            .Select(g => new { Id = g.Key, Total = g.Sum(x => x.Bytes) })
            .ToDictionaryAsync(x => x.Id!.Value, x => x.Total, ct);

        var liveSince = now.AddMinutes(-1);
        var liveConn = await db.ProxyLogEvents.AsNoTracking()
            .Where(e => e.CreatedAt >= liveSince && e.Category == "tcp.accepted" && e.EntryId != null)
            .GroupBy(e => e.EntryId)
            .Select(g => new { EntryId = g.Key, N = g.Count() })
            .ToListAsync(ct);

        var ownerMap = entries.Where(e => e.CustomerId != null).ToDictionary(e => e.Id, e => e.CustomerId!.Value);
        var connByCustomer = new Dictionary<long, int>();
        foreach (var l in liveConn)
        {
            if (l.EntryId is not { } eid) continue;
            if (!ownerMap.TryGetValue(eid, out var cid)) continue;
            connByCustomer[cid] = connByCustomer.GetValueOrDefault(cid) + l.N;
        }

        var allCustomers = await db.Customers.AsNoTracking().Where(c => c.Enabled).ToListAsync(ct);
        foreach (var customer in allCustomers)
        {
            var used = customerUsage.GetValueOrDefault(customer.Id);
            var quota = customer.QuotaBytes ?? 0;
            if (quota > 0 && used > 0)
            {
                var pct = used * 100d / quota;
                foreach (var level in new[] { 70, 90, 100 })
                {
                    if (pct < level) continue;
                    if (level < 100 && pct >= (level == 70 ? 90 : 100)) continue; // 只在正好跨到这一档时提醒
                    await AlertAsync(target, new AlertEvent($"customer-quota-{level}", $"客户用量到 {level}%",
                        $"客户「{customer.Name}」已用 {Giga(used)} / {Giga(quota)}（{pct:0.#}%）。" +
                        (level >= 100 ? "已经跑满，节点到配额自动停用，赶紧催续费。" : "按这个速度很快就满，现在提醒最合适。"),
                        level >= 100 ? AlertLevel.Critical : level >= 90 ? AlertLevel.Warning : AlertLevel.Info),
                        TimeSpan.FromHours(20), db, ct);
                }
            }

            if (customer.ConnLimit is { } lim && lim > 0 && connByCustomer.GetValueOrDefault(customer.Id) > lim)
            {
                await AlertAsync(target, new AlertEvent("customer-conn-limit", "客户并发超过上限",
                    $"客户「{customer.Name}」近 1 分钟有 {connByCustomer.GetValueOrDefault(customer.Id)} 个连接，超过设定上限 {lim}。" +
                    "可能是客户端没关连接池、或者有人在压测，先看一眼代理日志再决定要不要限速。",
                    AlertLevel.Warning), TimeSpan.FromMinutes(60), db, ct);
            }
        }

        var pendingRenewals = await db.RenewalRequests.CountAsync(x => x.Status == 0, ct);
        if (pendingRenewals > 0)
        {
            await AlertAsync(target, new AlertEvent("renewal-pending", "有客户在申请续费",
                $"现在有 {pendingRenewals} 条续费申请没处理，去「客户」页顶部点一下就能看到是谁、想续多久。",
                AlertLevel.Info), TimeSpan.FromHours(12), db, ct);
        }

        // ---- 面板证书到期提醒 ----
        if (services.GetService(typeof(ExitLink.Web.Services.PanelTls)) is ExitLink.Web.Services.PanelTls tls &&
            tls.Expires is { } certExpiry)
        {
            var days = (certExpiry - now).TotalDays;
            if (days <= 7)
            {
                await AlertAsync(target, new AlertEvent("panel-cert", "面板证书快到期了",
                    $"面板证书 {certExpiry:yyyy-MM-dd HH:mm} 到期（还剩 {days:0.#} 天），请检查 80 端口是否放通以自动续期。",
                    days <= 2 ? AlertLevel.Critical : AlertLevel.Warning), QuotaAlertWindow, db, ct);
            }
        }
    }

    private async Task SetStatusAsync(Domain.Entities.IpEntry entry, EntryStatus status, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var entries = scope.ServiceProvider.GetRequiredService<IIpEntryService>();
        await entries.ChangeStatusAsync(entry.Id, status, ct);
        entry.Status = status;
        log.LogInformation("节点 {Id}({Alias}) 状态改为 {Status}", entry.Id, Alias(entry), status);
    }

    private async Task DisableAsync(Domain.Entities.IpEntry entry, string reason, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var entries = scope.ServiceProvider.GetRequiredService<IIpEntryService>();
        await entries.ChangeStatusAsync(entry.Id, EntryStatus.Disabled, ct);
        entry.Status = EntryStatus.Disabled;
        entry.AutoDisabledReason = Shorten(reason);
        log.LogWarning("节点 {Id}({Alias}) 已自动停用：{Reason}", entry.Id, Alias(entry), reason);
    }

    private async Task AlertAsync(AlertTarget target, AlertEvent alert, TimeSpan window, AppDbContext db, CancellationToken ct)
    {
        var key = $"{alert.Kind}:{alert.IpEntryId}";
        var now = DateTime.UtcNow;
        var cfg = await db.GatewayConfigs.AsNoTracking().FirstOrDefaultAsync(ct);
        if (cfg?.MaintenanceUntil is { } until && until > now) return;
        var silence = cfg is null ? window : TimeSpan.FromMinutes(Math.Clamp(cfg.AlertSilenceMinutes, 0, 1440));
        if (silence > TimeSpan.Zero && _sent.TryGetValue(key, out var last) && now - last < silence)
        {
            // 聚合：同类问题一起来了不逐条刷屏，攒到 2 / 5 / 10 / 20 / 50 条时补一条「还有多少个」。
            var n = _suppressed.GetValueOrDefault(key) + 1;
            _suppressed[key] = n;
            if (Array.IndexOf(new[] { 2, 5, 10, 20, 50, 100 }, n) >= 0)
            {
                try
                {
                    await notifier.SendAsync(target, alert with
                    {
                        Title = $"{alert.Title}（同类已达 {n} 个）",
                        Message = $"同类告警已经攒到 {n} 条，逐条明细看站内通知（右上角铃铛）。最近一条：{alert.Message}",
                        Level = alert.Level == AlertLevel.Info ? AlertLevel.Warning : alert.Level
                    }, ct);
                }
                catch { /* 汇总发不出去不影响主流程 */ }
            }
            return;
        }
        _suppressed.Remove(key);
        _sent[key] = now;
        await notifier.SendAsync(target, alert, ct);

        // 配了 SMTP 就顺手发一封邮件，手机上也能收到
        if (!string.IsNullOrWhiteSpace(cfg?.SmtpHost))
            _ = Task.Run(async () =>
            {
                try { await mail.SendAsync($"[ExitLink] {alert.Title}", alert.Message, CancellationToken.None); }
                catch { /* 邮件失败不影响站内通知 */ }
            }, CancellationToken.None);

        // 不管有没有配 webhook / Telegram，都往站内通知表写一条，右上角铃铛能直接看到。
        db.PanelNotifications.Add(new Domain.Entities.PanelNotification
        {
            Kind = alert.Kind,
            Level = alert.Level.ToString().ToLowerInvariant(),
            Title = Shorten(alert.Title, 200),
            Message = Shorten(alert.Message, 1000),
            IpEntryId = alert.IpEntryId,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        log.LogInformation("告警：{Title} {Message}", alert.Title, alert.Message);
    }

    private static string Alias(Domain.Entities.IpEntry entry)
        => string.IsNullOrWhiteSpace(entry.Remark) ? $"{entry.Address}:{entry.Port}" : entry.Remark!;

    private static string Giga(long bytes) => $"{bytes / 1024d / 1024 / 1024:0.##} GB";

    private static string Shorten(string? value)
        => Shorten(value, 256);

    private static string Shorten(string? value, int max)
        => value is null ? string.Empty : value.Length <= max ? value : value[..max];
}
