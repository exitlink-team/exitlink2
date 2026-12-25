using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Common;
using ExitLink.Domain.Enums;
using ExitLink.Application.Data;
using ExitLink.Infrastructure.Xray;

namespace ExitLink.Web.Workers;

internal sealed class ReconcileWorker(
    XrayProcessHost host,
    IDbContextFactory<AppDbContext> dbf,
    IXrayController xray,
    EntryChangeChannel channel,
    IOptions<XrayOptions> opts,
    ILogger<ReconcileWorker> log) : BackgroundService
{
    private uint? _lastUptime;
    private bool _firstProbe = true; // .NET 启动后按启动配置模式决定是否需要重灌运行态。

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation("{Worker} starting (interval={Sec}s)", nameof(ReconcileWorker), opts.Value.ReconcileIntervalSeconds);

        try
        {
            await Task.WhenAll(
                ConsumeChannelAsync(stoppingToken),
                PeriodicReconcileAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        log.LogInformation("{Worker} stopped", nameof(ReconcileWorker));
    }

    private async Task ConsumeChannelAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            IReadOnlyList<EntryChange> batch;
            try
            {
                batch = await channel.ReadBatchAsync(BatchSize, BatchWindow, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }

            try
            {
                await host.WhenReadyAsync(() => ApplyChangeBatchAsync(batch, ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 消费循环和定时巡检放在同一个 Task.WhenAll 里，这里抛出去不会让进程退出，只会让消费悄悄停掉，
                // 之后没人取下发队列。单批出错（例如记录失败状态时数据库忙）只记日志，继续处理下一批。
                log.LogError(ex, "Unexpected error while applying {Count} queued Xray changes; continuing with next batch", batch.Count);
            }
        }
    }

    private int BatchSize => Math.Max(1, opts.Value.ReconcileBatchSize);

    private TimeSpan BatchWindow => TimeSpan.FromMilliseconds(Math.Clamp(opts.Value.ReconcileBatchWindowMilliseconds, 0, 5000));

    private bool UsesFullStartupSnapshot => opts.Value.StartupConfigMode == XrayStartupConfigMode.FullSnapshot;

    private async Task ApplyChangeBatchAsync(IReadOnlyList<EntryChange> changes, CancellationToken ct)
    {
        foreach (var segment in ConsecutiveSegments(changes))
        {
            var ids = segment.Select(c => c.IpEntryId).Distinct().ToArray();
            if (ids.Length == 0) continue;

            try
            {
                switch (segment[0].Kind)
                {
                    case EntryChangeKind.Apply:
                        await xray.ApplyEnableBatchAsync(ids, ct);
                        break;
                    case EntryChangeKind.Disable:
                        await xray.ApplyDisableBatchAsync(segment, ct);
                        break;
                }
            }
            catch (RpcException ex)
            {
                log.LogWarning(ex, "gRPC error applying {Kind} segment with {Count} Xray changes", segment[0].Kind, segment.Count);
                await MarkApplyFailedAsync(segment, ex.Message, ct);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Error applying {Kind} segment with {Count} Xray changes", segment[0].Kind, segment.Count);
                await MarkApplyFailedAsync(segment, ex.Message, ct);
            }
        }
    }

    private static IEnumerable<IReadOnlyList<EntryChange>> ConsecutiveSegments(IReadOnlyList<EntryChange> changes)
    {
        if (changes.Count == 0) yield break;

        var start = 0;
        for (var i = 1; i <= changes.Count; i++)
        {
            if (i < changes.Count && changes[i].Kind == changes[start].Kind)
                continue;

            var segment = new EntryChange[i - start];
            for (var j = start; j < i; j++)
                segment[j - start] = changes[j];
            yield return segment;
            start = i;
        }
    }

    private async Task MarkApplyFailedAsync(IReadOnlyCollection<EntryChange> changes, string error, CancellationToken ct)
    {
        var ids = changes
            .Where(c => c.Kind == EntryChangeKind.Apply)
            .Select(c => c.IpEntryId)
            .Distinct()
            .ToArray();
        if (ids.Length == 0) return;

        await using var db = await dbf.CreateDbContextAsync(ct);
        var message = error.Length <= 1024 ? error : error[..1024];
        await db.Set<Domain.Entities.IpEntry>()
            .Where(e => ids.Contains(e.Id))
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.AppliedState, ApplyState.Failed)
                .SetProperty(e => e.AppliedAt, (DateTime?)null)
                .SetProperty(e => e.FailureCount, e => e.FailureCount + 1)
                .SetProperty(e => e.LastError, message), ct);
    }

    private async Task PeriodicReconcileAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(opts.Value.ReconcileIntervalSeconds);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await host.WhenReadyAsync(() => ReconcileOnceAsync(ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Reconcile iteration failed");
            }

            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal async Task ReconcileOnceAsync(CancellationToken ct)
    {
        XrayProbeResult probe;
        try
        {
            probe = await xray.ProbeAsync(ct);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Probe failed");
            _lastUptime = null;
            return;
        }

        if (!probe.Reachable)
        {
            log.LogWarning("Xray unreachable; skipping reconcile cycle");
            _lastUptime = null;
            return;
        }

        // 触发条件：(a) uptime 回退（Xray 重启）或 (b) .NET 重启后第一次 probe。
        var uptimeRegressed = _lastUptime is { } prev && probe.Uptime is { } cur && cur < prev;
        var firstAfterRestart = _firstProbe;
        if (uptimeRegressed || firstAfterRestart)
        {
            var reason = uptimeRegressed ? $"uptime regression {_lastUptime}s -> {probe.Uptime}s" : ".NET startup";
            if (UsesFullStartupSnapshot)
            {
                log.LogInformation("Reconcile reset triggered ({Reason}); full startup snapshot is active, skipping full gRPC replay", reason);
                await MarkFullSnapshotAppliedAsync(ct);
            }
            else
            {
                log.LogInformation("Reconcile reset triggered ({Reason}); marking all enabled entries NotApplied for re-apply", reason);
                await MarkEnabledEntriesNotAppliedAsync(ct);
            }
        }

        _lastUptime = probe.Uptime;
        _firstProbe = false;

        await using var db = await dbf.CreateDbContextAsync(ct);
        var pending = await db.Set<Domain.Entities.IpEntry>()
            .Where(e => e.Status == EntryStatus.Enabled
                        && (e.AppliedState == ApplyState.NotApplied || e.AppliedState == ApplyState.PendingRetry))
            .Select(e => e.Id)
            .ToListAsync(ct);

        foreach (var batch in pending.Chunk(BatchSize))
        {
            await xray.ApplyEnableBatchAsync(batch, ct);
        }

        if (pending.Count > 0)
        {
            log.LogInformation("Reconciled {Count} pending entries in batches of {BatchSize}", pending.Count, BatchSize);
        }

        log.LogDebug(
            "Reconcile cycle completed. PendingEntries={PendingEntries}, BatchSize={BatchSize}, XrayReachable={XrayReachable}",
            pending.Count,
            BatchSize,
            probe.Reachable);
    }

    private async Task MarkEnabledEntriesNotAppliedAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        await db.Set<Domain.Entities.IpEntry>()
            .Where(e => e.Status == EntryStatus.Enabled)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.AppliedState, ApplyState.NotApplied)
                .SetProperty(e => e.AppliedAt, (DateTime?)null), ct);
    }

    private async Task MarkFullSnapshotAppliedAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await using var db = await dbf.CreateDbContextAsync(ct);
        var entries = await db.Set<Domain.Entities.IpEntry>()
            .Where(e => e.Status == EntryStatus.Enabled)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.AppliedState, ApplyState.Applied)
                .SetProperty(e => e.AppliedAt, now)
                .SetProperty(e => e.FailureCount, 0)
                .SetProperty(e => e.LastError, (string?)null), ct);

        var enabledEntryIds = db.Set<Domain.Entities.IpEntry>()
            .Where(e => e.Status == EntryStatus.Enabled)
            .Select(e => e.Id);
        var enabledProtocolIds = db.Protocols
            .Where(p => p.Enabled)
            .Select(p => p.Id);
        var protocols = await db.IpEntryProtocols
            .Where(p => enabledEntryIds.Contains(p.IpEntryId))
            .Where(p => enabledProtocolIds.Contains(p.ProtocolId))
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.AppliedState, ApplyState.Applied)
                .SetProperty(p => p.AppliedAt, now), ct);

        log.LogInformation("Full startup snapshot accounted for by DB state. Entries={Entries}, Protocols={Protocols}",
            entries, protocols);
    }
}
