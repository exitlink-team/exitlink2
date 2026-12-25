using ExitLink.Application.Setup;
using System.Collections.Frozen;
using Grpc.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xray.App.Stats.Command;

namespace ExitLink.Infrastructure.Xray;

/// <summary>一个节点各协议出站相加的累计流量（Xray 本次启动以来）。</summary>
public readonly record struct XrayTrafficTotals(
    long UplinkBytes,
    long DownlinkBytes,
    DateTimeOffset SampledAt);

public sealed record XrayTrafficSnapshot(
    bool Available,
    bool SystemStatsAvailable,
    DateTimeOffset? SampledAt,
    DateTimeOffset LastAttemptedAt,
    uint? XrayUptimeSeconds,
    ulong? XrayMemoryBytes,
    uint? XrayThreadCount,
    IReadOnlyDictionary<long, XrayTrafficTotals> Entries,
    long TotalUplinkBytes,
    long TotalDownlinkBytes,
    string? UnavailableReason)
{
    public static XrayTrafficSnapshot Empty { get; } = new(
        Available: false,
        SystemStatsAvailable: false,
        SampledAt: null,
        LastAttemptedAt: DateTimeOffset.MinValue,
        XrayUptimeSeconds: null,
        XrayMemoryBytes: null,
        XrayThreadCount: null,
        Entries: FrozenDictionary<long, XrayTrafficTotals>.Empty,
        TotalUplinkBytes: 0,
        TotalDownlinkBytes: 0,
        UnavailableReason: "not-sampled");
}

public interface IXrayTrafficSnapshotProvider
{
    XrayTrafficSnapshot Current { get; }
}

/// <summary>
/// 定时读取 Xray 的出站流量计数和系统状态，发布一份内存快照；页面只读这份快照，不写数据库。
/// 一次 QueryStats 取全部 <c>outbound>>>out_{entryId}_{protocol}>>>traffic>>>uplink|downlink</c> 计数器，
/// 同一节点的各协议相加。Xray 重启后计数从 0 开始。
/// </summary>
public sealed class XrayTrafficSnapshotProvider(
    SetupState setup,
    TrafficHistory history,
    XrayProcessHost host,
    XrayChannelFactory channels,
    IOptions<XrayOptions> options,
    ILogger<XrayTrafficSnapshotProvider> log) : BackgroundService, IXrayTrafficSnapshotProvider
{
    private const string OutboundCounterPattern = "outbound>>>out_";
    private XrayTrafficSnapshot _current = XrayTrafficSnapshot.Empty;
    private bool _loggedFailure;

    public XrayTrafficSnapshot Current => Volatile.Read(ref _current);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await setup.WaitAsync(stoppingToken);
        var interval = TimeSpan.FromSeconds(Math.Clamp(options.Value.TrafficStatsIntervalSeconds, 2, 300));
        using var timer = new PeriodicTimer(interval);
        try
        {
            do
            {
                if (host.IsReady) await SampleOnceAsync(stoppingToken);
                else
                {
                    history.ResetBaseline();
                    Volatile.Write(ref _current, XrayTrafficSnapshot.Empty with { LastAttemptedAt = DateTimeOffset.UtcNow });
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task SampleOnceAsync(CancellationToken ct)
    {
        var attemptedAt = DateTimeOffset.UtcNow;
        var client = new StatsService.StatsServiceClient(channels.Channel);
        try
        {
            var stats = await client.QueryStatsAsync(
                new QueryStatsRequest { Pattern = OutboundCounterPattern, Reset = false },
                deadline: Deadline(),
                cancellationToken: ct);

            SysStatsResponse? system = null;
            try
            {
                system = await client.GetSysStatsAsync(new SysStatsRequest(), deadline: Deadline(), cancellationToken: ct);
            }
            catch (Exception ex) when (ex is RpcException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                log.LogDebug(ex, "Xray GetSysStats failed");
            }

            var snapshot = XrayTrafficSnapshotFactory.Create(
                stats.Stat.Select(s => (s.Name, s.Value)),
                system,
                attemptedAt);
            history.Record(snapshot);
            Volatile.Write(ref _current, snapshot);
            _loggedFailure = false;
        }
        // 通道开了 ThrowOperationCanceledOnCancellation：超时可能是 OperationCanceledException，也可能是 DeadlineExceeded。
        catch (Exception ex) when (ex is RpcException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            if (!_loggedFailure)
            {
                log.LogInformation("Xray traffic stats unavailable: {Error}", ex.Message);
                _loggedFailure = true;
            }

            Volatile.Write(ref _current, Current with
            {
                Available = false,
                SystemStatsAvailable = false,
                LastAttemptedAt = attemptedAt,
                UnavailableReason = ex is RpcException rpc ? rpc.StatusCode.ToString() : "timeout"
            });
        }
    }

    private DateTime Deadline()
        => DateTime.UtcNow.AddSeconds(Math.Max(1, options.Value.GrpcCallTimeoutSeconds));
}

internal static class XrayTrafficSnapshotFactory
{
    public static XrayTrafficSnapshot Create(
        IEnumerable<(string Name, long Value)> counters,
        SysStatsResponse? system,
        DateTimeOffset sampledAt)
    {
        var uplink = new Dictionary<long, long>();
        var downlink = new Dictionary<long, long>();
        foreach (var (name, value) in counters)
        {
            if (!XrayTrafficStatParser.TryParseOutboundTrafficStat(name, out var stat))
                continue;

            var totals = stat.Direction == XrayTrafficDirection.Uplink ? uplink : downlink;
            totals[stat.EntryId] = totals.GetValueOrDefault(stat.EntryId) + Math.Max(0, value);
        }

        var entries = uplink.Keys
            .Union(downlink.Keys)
            .ToFrozenDictionary(
                id => id,
                id => new XrayTrafficTotals(uplink.GetValueOrDefault(id), downlink.GetValueOrDefault(id), sampledAt));

        return new XrayTrafficSnapshot(
            Available: true,
            SystemStatsAvailable: system is not null,
            SampledAt: sampledAt,
            LastAttemptedAt: sampledAt,
            XrayUptimeSeconds: system?.Uptime,
            XrayMemoryBytes: system?.Alloc,
            XrayThreadCount: system?.NumGoroutine,
            Entries: entries,
            TotalUplinkBytes: uplink.Values.Sum(),
            TotalDownlinkBytes: downlink.Values.Sum(),
            UnavailableReason: null);
    }
}
