using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Data;
using ExitLink.Domain.Enums;
using ExitLink.Domain.ValueObjects;
using ExitLink.Infrastructure.Xray;
using Xray.App.Stats.Command;

namespace ExitLink.Web.Services;

public interface IOnlineSnapshotService
{
    Task<OnlineCountSnapshot> GetSnapshotAsync(CancellationToken ct);
}

/// <summary>
/// 各节点的在线源 IP 和累计流量，只在内存里，不写数据库。
/// 在线 IP 按 Xray 用户（email）取：VLESS / VMess 和本机直出用标准 UUID，SOCKS5 上游用账号，按节点合并去重。
/// 结果缓存 <see cref="XrayOptions.OnlineStatsCacheSeconds"/> 秒，多个页面同时打开也只查一次 Xray。
/// </summary>
internal sealed class OnlineSnapshotService(
    IDbContextFactory<AppDbContext> dbf,
    XrayChannelFactory channels,
    XrayProcessHost process,
    IXrayTrafficSnapshotProvider trafficSnapshots,
    IXrayController xray,
    IOptions<XrayOptions> opts,
    ILogger<OnlineSnapshotService> log) : IOnlineSnapshotService
{
    private readonly XrayOptions _opts = opts.Value;
    private readonly TimeSpan _cacheDuration = TimeSpan.FromSeconds(Math.Max(2, opts.Value.OnlineStatsCacheSeconds));
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private CachedSnapshot? _cache;
    private Dictionary<long, TrafficSample> _trafficSamples = new();
    private bool _getUsersStatsUnavailable;
    private bool _loggedGetUsersStatsUnavailable;
    private bool _loggedOnlineFallbackCap;

    public async Task<OnlineCountSnapshot> GetSnapshotAsync(CancellationToken ct)
    {
        if (!process.IsReady) return OnlineCountSnapshot.Empty;
        var cache = Volatile.Read(ref _cache);
        if (cache is not null && DateTimeOffset.UtcNow < cache.ValidUntil)
            return cache.Snapshot;

        await _refreshLock.WaitAsync(ct);
        try
        {
            cache = Volatile.Read(ref _cache);
            if (cache is not null && DateTimeOffset.UtcNow < cache.ValidUntil)
                return cache.Snapshot;

            var snapshot = await BuildSnapshotAsync(ct);
            Volatile.Write(ref _cache, new CachedSnapshot(snapshot, DateTimeOffset.UtcNow.Add(_cacheDuration)));
            return snapshot;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task<OnlineCountSnapshot> BuildSnapshotAsync(CancellationToken ct)
    {
        var sampledAt = DateTimeOffset.UtcNow;
        var (emailStats, xrayReachable) = await FetchOnlineStatsAsync(ct);
        var trafficByEntry = xrayReachable ? ComputeTraffic(trafficSnapshots.Current) : [];

        await using var db = await dbf.CreateDbContextAsync(ct);
        var socksEnabled = await db.Protocols.AnyAsync(p => (p.Code == ProtocolCode.Socks || p.Code == ProtocolCode.Http || p.Code == ProtocolCode.Https) && p.Enabled, ct);
        var entries = await db.IpEntries.AsNoTracking()
            .Where(e => e.Status == EntryStatus.Enabled)
            .Select(e => new { e.Id, e.Uuid, e.SocksUser, e.OutboundMode })
            .ToListAsync(ct);

        var result = new Dictionary<long, OnlineCountEntry>(entries.Count);
        var totalOnline = 0;
        foreach (var e in entries)
        {
            if (!StandardUuid.TryParse(e.Uuid, out var uuid))
            {
                log.LogDebug("Skipping entry {Id} with malformed UUID", e.Id);
                continue;
            }

            var socksUser = socksEnabled && e.OutboundMode == OutboundMode.Socks5Landing ? e.SocksUser : null;
            var ips = ResolveEntryOnlineIps(emailStats, uuid.ToStandard(), socksUser);
            totalOnline += ips.Length;

            trafficByEntry.TryGetValue(e.Id, out var traffic);
            result[e.Id] = new OnlineCountEntry(
                e.Id,
                ips,
                traffic.UplinkBytes,
                traffic.DownlinkBytes,
                traffic.UplinkRateBytesPerSecond,
                traffic.DownlinkRateBytesPerSecond);
        }

        return new OnlineCountSnapshot(result, totalOnline, sampledAt, xrayReachable);
    }

    internal static string[] ResolveEntryOnlineIps(
        Dictionary<string, IReadOnlyList<string>> emailStats, string uuid, string? socksUser)
        => ResolveUserOnlineIps(emailStats, uuid)
            .Concat(ResolveUserOnlineIps(emailStats, socksUser))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static IReadOnlyList<string> ResolveUserOnlineIps(Dictionary<string, IReadOnlyList<string>> emailStats, string? email)
        => !string.IsNullOrWhiteSpace(email) && emailStats.TryGetValue(email, out var ips) ? ips : [];

    private async Task<(Dictionary<string, IReadOnlyList<string>> Stats, bool XrayReachable)> FetchOnlineStatsAsync(CancellationToken ct)
    {
        var client = new StatsService.StatsServiceClient(channels.Channel);
        if (_getUsersStatsUnavailable)
            return await FetchOnlineStatsFallbackAsync(client, ct);

        try
        {
            var users = await client.GetUsersStatsAsync(
                new GetUsersStatsRequest { IncludeTraffic = false, Reset = false },
                deadline: GrpcDeadline(),
                cancellationToken: ct);

            var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            foreach (var user in users.Users)
            {
                var email = NormalizeOnlineEmail(user.Email);
                if (email is null) continue;
                result[email] = user.Ips
                    .Select(x => x.Ip)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }

            // 有的 Xray 版本 GetUsersStats 不带 IP，这时按用户逐个查。
            return result.Values.Any(ips => ips.Count > 0)
                ? (result, true)
                : await FetchOnlineStatsFallbackAsync(client, ct);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
        {
            _getUsersStatsUnavailable = true;
            if (!_loggedGetUsersStatsUnavailable)
            {
                log.LogInformation("Xray GetUsersStats is not supported by this Xray build; using per-user online stats. Limit={Limit}",
                    Math.Max(0, _opts.OnlineStatsFallbackMaxUsers));
                _loggedGetUsersStatsUnavailable = true;
            }
            return await FetchOnlineStatsFallbackAsync(client, ct);
        }
        catch (Exception ex) when (ex is RpcException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            log.LogDebug(ex, "Online user stats failed; probing Xray gRPC reachability");
            return (new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal), (await xray.ProbeAsync(ct)).Reachable);
        }
    }

    private async Task<(Dictionary<string, IReadOnlyList<string>> Stats, bool XrayReachable)> FetchOnlineStatsFallbackAsync(
        StatsService.StatsServiceClient client,
        CancellationToken ct)
    {
        try
        {
            var users = await client.GetAllOnlineUsersAsync(
                new GetAllOnlineUsersRequest(),
                deadline: GrpcDeadline(),
                cancellationToken: ct);

            var emails = users.Users
                .Select(NormalizeOnlineEmail)
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var maxUsers = Math.Max(0, _opts.OnlineStatsFallbackMaxUsers);
            if (emails.Count > maxUsers && !_loggedOnlineFallbackCap)
            {
                log.LogInformation("Online stats capped per-user IP queries. Users={Users}, Limit={Limit}", emails.Count, maxUsers);
                _loggedOnlineFallbackCap = true;
            }

            var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            foreach (var email in emails.Take(maxUsers))
            {
                try
                {
                    var ips = await client.GetStatsOnlineIpListAsync(
                        new GetStatsRequest { Name = ToOnlineStatName(email), Reset = false },
                        deadline: GrpcDeadline(),
                        cancellationToken: ct);
                    result[email] = ips.Ips.Keys
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
                {
                    result[email] = [];
                }
            }

            return (result, true);
        }
        catch (Exception ex) when (ex is RpcException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            log.LogDebug(ex, "Online user stats fallback failed; probing Xray gRPC reachability");
            return (new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal), (await xray.ProbeAsync(ct)).Reachable);
        }
    }

    /// <summary>累计流量直接取快照；速率用相邻两次快照的差值算，Xray 重启（计数回退）时这一轮速率记 0。</summary>
    private Dictionary<long, NodeTraffic> ComputeTraffic(XrayTrafficSnapshot snapshot)
    {
        if (!snapshot.Available)
            return [];

        var previous = _trafficSamples;
        var result = new Dictionary<long, NodeTraffic>(snapshot.Entries.Count);
        var nextSamples = new Dictionary<long, TrafficSample>(snapshot.Entries.Count);

        foreach (var (entryId, traffic) in snapshot.Entries)
        {
            var uplinkRate = 0d;
            var downlinkRate = 0d;
            if (previous.TryGetValue(entryId, out var prev))
            {
                var seconds = (traffic.SampledAt - prev.SampledAt).TotalSeconds;
                if (seconds > 0)
                {
                    if (traffic.UplinkBytes >= prev.UplinkBytes)
                        uplinkRate = (traffic.UplinkBytes - prev.UplinkBytes) / seconds;
                    if (traffic.DownlinkBytes >= prev.DownlinkBytes)
                        downlinkRate = (traffic.DownlinkBytes - prev.DownlinkBytes) / seconds;
                }
            }

            result[entryId] = new NodeTraffic(traffic.UplinkBytes, traffic.DownlinkBytes, uplinkRate, downlinkRate);
            nextSamples[entryId] = previous.TryGetValue(entryId, out var existing) && existing.SampledAt >= traffic.SampledAt
                ? existing
                : new TrafficSample(traffic.UplinkBytes, traffic.DownlinkBytes, traffic.SampledAt);
        }

        _trafficSamples = nextSamples;
        return result;
    }

    private static string ToOnlineStatName(string value)
        => value.StartsWith("user>>>", StringComparison.Ordinal) && value.EndsWith(">>>online", StringComparison.Ordinal)
            ? value
            : $"user>>>{value}>>>online";

    private static string? NormalizeOnlineEmail(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var statName = ToOnlineStatName(value.Trim());
        const string prefix = "user>>>";
        const string suffix = ">>>online";
        return statName.Length > prefix.Length + suffix.Length ? statName[prefix.Length..^suffix.Length] : null;
    }

    private DateTime GrpcDeadline()
        => DateTime.UtcNow.AddSeconds(Math.Max(1, _opts.GrpcCallTimeoutSeconds));

    private sealed record CachedSnapshot(OnlineCountSnapshot Snapshot, DateTimeOffset ValidUntil);

    private readonly record struct TrafficSample(long UplinkBytes, long DownlinkBytes, DateTimeOffset SampledAt);

    private readonly record struct NodeTraffic(
        long UplinkBytes,
        long DownlinkBytes,
        double UplinkRateBytesPerSecond,
        double DownlinkRateBytesPerSecond);
}
