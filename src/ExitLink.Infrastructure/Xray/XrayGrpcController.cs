using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Common;
using ExitLink.Application.Settings;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Domain.ValueObjects;
using ExitLink.Application.Data;
using Xray.App.Proxyman.Command;
using Xray.App.Router;
using Xray.App.Router.Command;
using Xray.App.Stats.Command;
using Xray.Common.Geodata;
using Xray.Common.Net;
using Xray.Common.Protocol;
using Xray.Proxy.Socks;
using Xray.Core;

namespace ExitLink.Infrastructure.Xray;

public sealed partial class XrayGrpcController(
    IDbContextFactory<AppDbContext> dbFactory,
    XrayChannelFactory channelFactory,
    BootstrapConfigWriter configWriter,
    IOptions<XrayOptions> options,
    OutboundMark outboundMark,
    ILogger<XrayGrpcController> log) : IXrayController
{
    private readonly XrayOptions _opts = options.Value;
    private readonly SemaphoreSlim _mutationLock = new(1, 1);

    public Task ApplyEnableAsync(long ipEntryId, CancellationToken ct)
        => ApplyEnableBatchAsync([ipEntryId], ct);

    public async Task ApplyEnableBatchAsync(IReadOnlyCollection<long> ipEntryIds, CancellationToken ct)
    {
        await _mutationLock.WaitAsync(ct);
        try
        {
            await ApplyEnableBatchCoreAsync(ipEntryIds, ct);
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    private async Task ApplyEnableBatchCoreAsync(IReadOnlyCollection<long> ipEntryIds, CancellationToken ct)
    {
        var ids = ipEntryIds.Distinct().ToArray();
        if (ids.Length == 0) return;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entries = await db.IpEntries
            .Include(e => e.Protocols).ThenInclude(p => p.Protocol)
            .Where(e => ids.Contains(e.Id) && e.Status == EntryStatus.Enabled)
            .ToListAsync(ct);

        foreach (var missingId in ids.Except(entries.Select(e => e.Id)))
            log.LogWarning("ApplyEnableBatch skip: entry {Id} missing or disabled", missingId);

        if (entries.Count == 0)
        {
            return;
        }

        var gateway = await db.GatewayConfigs.AsNoTracking().OrderBy(g => g.Id).FirstAsync(ct);
        // 客户级限速会影响节点出站 mark，这里一次取全，避免每个节点单独查一次库。
        var customerRates = (await db.Customers.AsNoTracking()
                .Where(c => c.RateLimitMbps != null && c.RateLimitMbps > 0)
                .Select(c => new { c.Id, c.RateLimitMbps })
                .ToListAsync(ct))
            .ToDictionary(r => r.Id, r => r.RateLimitMbps!.Value);
        var channel = channelFactory.Channel;
        var handler = new HandlerService.HandlerServiceClient(channel);
        var routing = new RoutingService.RoutingServiceClient(channel);

        try
        {
            var stats = new StatsService.StatsServiceClient(channel);
            await stats.GetSysStatsAsync(new SysStatsRequest(), deadline: GrpcDeadline(), cancellationToken: ct);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unavailable)
        {
            foreach (var entry in entries)
            {
                var protocols = EnabledEntryProtocols(entry).ToList();
                MarkApplyUnavailable(entry, protocols, ex.Message);
            }

            await db.SaveChangesAsync(ct);
            return;
        }

        Exception? accountRebuildError = null;
        if (entries.Any(HasEnabledAccountProtocol))
        {
            try
            {
                await ApplySocksInboundAccountsCoreAsync(refreshSnapshot: false, ct);
            }
            catch (Exception ex)
            {
                accountRebuildError = ex;
                log.LogWarning(ex, "Account inbound rebuild failed before apply batch. Entries={Count}", entries.Count);
            }
        }

        var batchApplied = 0;
        var batchFailed = 0;
        var batchSkipped = 0;

        foreach (var entry in entries)
        {
            var result = await ApplyEnableEntryAsync(entry, gateway, handler, routing, accountRebuildError, customerRates, ct);
            batchApplied += result.Applied;
            batchFailed += result.Failed;
            batchSkipped += result.Skipped;
        }

        await db.SaveChangesAsync(ct);
        await RefreshStartupSnapshotAfterRuntimeChangeAsync(ct);

        log.LogInformation("ApplyEnableBatch completed. Entries={Entries}, Applied={Applied}, Failed={Failed}, Skipped={Skipped}",
            entries.Count, batchApplied, batchFailed, batchSkipped);
    }

    private async Task<(int Applied, int Failed, int Skipped)> ApplyEnableEntryAsync(
        IpEntry entry,
        GatewayConfig gateway,
        HandlerService.HandlerServiceClient handler,
        RoutingService.RoutingServiceClient routing,
        Exception? accountRebuildError,
        IReadOnlyDictionary<long, int> customerRates,
        CancellationToken ct)
    {
        var enabledProtocols = EnabledEntryProtocols(entry).ToList();
        var custRate = entry.CustomerId is { } cid && customerRates.TryGetValue(cid, out var cr) ? cr : (int?)null;
        var mark = outboundMark.ForEntry(entry, custRate);
        var stdUuid = StandardUuid.Parse(entry.Uuid).ToStandard();
        int appliedCount = 0, failedCount = 0;
        var skippedCount = entry.Protocols.Count - enabledProtocols.Count;
        var errors = new List<string>();

        log.LogDebug("ApplyEnable started. EntryId={Id}, Host={Host}, Port={Port}, Protocols={Count}",
            entry.Id, entry.Address, entry.Port, enabledProtocols.Count);

        foreach (var ep in enabledProtocols)
        {
            var protocol = ep.Protocol!;
            var inboundTag = protocol.InboundTag;
            var outboundTag = XrayConfigTags.Outbound(entry.Id, protocol.Code);
            var ruleTag = XrayConfigTags.Rule(entry.Id, protocol.Code);

            try
            {
                log.LogDebug("ApplyEnable protocol. EntryId={EntryId}, Protocol={Code}, InboundTag={InboundTag}, Port={Port}, OutboundTag={OutboundTag}, RuleTag={RuleTag}",
                    entry.Id, protocol.Code, inboundTag, protocol.InboundPort, outboundTag, ruleTag);

                if (InboundProtocolNames.IsAccountProtocol(protocol.Code) && accountRebuildError is not null)
                    throw new InvalidOperationException($"{protocol.Code} inbound account rebuild failed", accountRebuildError);

                // 顺序：出站 → 路由规则 → 最后加入站用户。
                // 默认出站（模板第一个，通常是 direct）会接住匹配不到规则的流量；用户先于规则存在的那段时间，
                // 这个用户的新连接会从本机直接出去。最后加用户就不会有这个空档。
                var inboundUser = XrayInboundUsers.UsesInboundUserManager(protocol.Code)
                    ? BuildInboundUser(ep, stdUuid, gateway)
                    : null;

                // Step 1: AddOutbound (SOCKS5 → landing 或 freedom 本机直出)
                if (entry.OutboundMode == OutboundMode.LocalDirect)
                {
                    log.LogDebug("ApplyEnable AddOutbound. EntryId={EntryId}, Protocol={Code}, Tag={Tag}, Mode=LocalDirect", entry.Id, protocol.Code, outboundTag);
                }
                else
                {
                    log.LogDebug("ApplyEnable AddOutbound. EntryId={EntryId}, Protocol={Code}, Tag={Tag}, Host={Host}, Port={Port}",
                        entry.Id, protocol.Code, outboundTag, entry.Address, entry.Port);
                }
                await SafeCallAsync(() => handler.AddOutboundAsync(new AddOutboundRequest
                {
                    Outbound = BuildOutboundHandlerConfig(entry, outboundTag, mark)
                }, deadline: GrpcDeadline(), cancellationToken: ct).ResponseAsync, StatusCode.AlreadyExists, $"[{protocol.Code}] AddOutbound", ct);
                log.LogDebug("ApplyEnable AddOutbound ok. EntryId={EntryId}, Protocol={Code}, Target={Target}", entry.Id, protocol.Code,
                    entry.OutboundMode == OutboundMode.LocalDirect ? "freedom" : $"{entry.Address}:{entry.Port}");

                // Step 2: AddRule (user-email → outbound)
                var rule = new RoutingRule { Tag = outboundTag, RuleTag = ruleTag };
                rule.UserEmail.Add(XrayInboundUsers.RoutingUser(protocol.Code, entry, stdUuid));
                rule.InboundTag.Add(inboundTag);
                var routerCfg = new global::Xray.App.Router.Config();
                routerCfg.Rule.Add(rule);
                log.LogDebug("ApplyEnable AddRule. EntryId={EntryId}, Protocol={Code}, Inbound={Inbound}, Outbound={Outbound}", entry.Id, protocol.Code, inboundTag, outboundTag);
                await SafeCallAsync(() => routing.AddRuleAsync(new AddRuleRequest
                {
                    Config = TypedMessageHelper.Pack(routerCfg),
                    ShouldAppend = true
                }, deadline: GrpcDeadline(), cancellationToken: ct).ResponseAsync, StatusCode.AlreadyExists, $"[{protocol.Code}] AddRule", ct);
                log.LogDebug("ApplyEnable AddRule ok. EntryId={EntryId}, Protocol={Code}", entry.Id, protocol.Code);

                // Step 3: AlterInbound AddUser（SOCKS / HTTP / HTTPS 入站账号在批次开始前已整体重建）
                if (inboundUser is not null)
                {
                    log.LogDebug("ApplyEnable AlterInbound AddUser. EntryId={EntryId}, Protocol={Code}, Email={Email}", entry.Id, protocol.Code, inboundUser.Email);
                    await SafeCallAsync(() => handler.AlterInboundAsync(new AlterInboundRequest
                    {
                        Tag = inboundTag,
                        Operation = TypedMessageHelper.Pack(new AddUserOperation { User = inboundUser })
                    }, deadline: GrpcDeadline(), cancellationToken: ct).ResponseAsync, StatusCode.AlreadyExists, $"[{protocol.Code}] AddUser", ct);
                    log.LogDebug("ApplyEnable AddUser ok. EntryId={EntryId}, Protocol={Code}", entry.Id, protocol.Code);
                }

                ep.AppliedState = ApplyState.Applied;
                ep.AppliedAt = DateTime.UtcNow;
                appliedCount++;
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.Unavailable)
            {
                MarkApplyUnavailable(entry, enabledProtocols, ex.Message);
                failedCount += enabledProtocols.Count;
                return (appliedCount, failedCount, skippedCount);
            }
            catch (Exception ex)
            {
                log.LogWarning("ApplyEnable protocol failed. EntryId={EntryId}, Protocol={Code}, Error={Error}", entry.Id, protocol.Code, ex.Message);
                ep.AppliedState = ApplyState.Failed;
                ep.AppliedAt = null;
                errors.Add($"{protocol.Code}: {ex.Message}");
                failedCount++;
            }
        }

        log.LogInformation("ApplyEnable completed. EntryId={Id}, Total={Total}, Applied={Applied}, Failed={Failed}, Skipped={Skipped}",
            entry.Id, appliedCount + failedCount + skippedCount, appliedCount, failedCount, skippedCount);

        // 聚合 entry 级别状态：全部成功算 Applied；部分成功算 PendingRetry；全失败时失败次数到 MaxRetryAttempts 才算 Failed，否则 PendingRetry；全跳过算 NotApplied。
        entry.AppliedAt = appliedCount > 0 ? DateTime.UtcNow : null;
        entry.AppliedState = (appliedCount, failedCount) switch
        {
            (> 0, 0) => ApplyState.Applied,
            (0, > 0) => entry.FailureCount + 1 >= _opts.MaxRetryAttempts ? ApplyState.Failed : ApplyState.PendingRetry,
            (> 0, > 0) => ApplyState.PendingRetry,
            _ => ApplyState.NotApplied
        };
        entry.FailureCount = failedCount > 0 ? entry.FailureCount + 1 : 0;
        entry.LastError = errors.Count > 0 ? TruncateLastError(string.Join(" | ", errors)) : null;
        return (appliedCount, failedCount, skippedCount);
    }

    private void MarkApplyUnavailable(
        IpEntry entry,
        IReadOnlyCollection<IpEntryProtocol> protocols,
        string error)
    {
        MarkApplyFailed(entry, protocols, $"Xray gRPC unavailable: {error}");

        log.LogWarning("ApplyEnable skipped: Xray gRPC unavailable. EntryId={EntryId}, Protocols={Count}, Error={Error}",
            entry.Id, protocols.Count, error);
    }

    private void MarkApplyFailed(
        IpEntry entry,
        IReadOnlyCollection<IpEntryProtocol> protocols,
        string error)
    {
        foreach (var ep in protocols)
        {
            ep.AppliedState = ApplyState.Failed;
            ep.AppliedAt = null;
        }

        entry.AppliedAt = null;
        entry.AppliedState = entry.FailureCount + 1 >= _opts.MaxRetryAttempts ? ApplyState.Failed : ApplyState.PendingRetry;
        entry.FailureCount++;
        entry.LastError = TruncateLastError(error);
    }

    private static string TruncateLastError(string error)
        => error.Length <= 1024 ? error : error[..1024];

    private static IEnumerable<IpEntryProtocol> EnabledEntryProtocols(IpEntry entry)
        => entry.Protocols
            .Where(p => p.Protocol is { Enabled: true });

    private static bool HasEnabledAccountProtocol(IpEntry entry)
        => EnabledEntryProtocols(entry).Any(p => InboundProtocolNames.IsAccountProtocol(p.Protocol!.Code));

    public Task ApplyDisableAsync(long ipEntryId, CancellationToken ct)
        => ApplyDisableBatchAsync([ipEntryId], ct);

    public Task ApplyDisableBatchAsync(IReadOnlyCollection<long> ipEntryIds, CancellationToken ct)
        => ApplyDisableBatchAsync(ipEntryIds.Select(id => new EntryChange(id, EntryChangeKind.Disable)).ToArray(), ct);

    public async Task ApplyDisableBatchAsync(IReadOnlyCollection<EntryChange> changes, CancellationToken ct)
    {
        await _mutationLock.WaitAsync(ct);
        try
        {
            await ApplyDisableBatchCoreAsync(changes, ct);
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    private async Task ApplyDisableBatchCoreAsync(IReadOnlyCollection<EntryChange> changes, CancellationToken ct)
    {
        var ids = changes.Select(c => c.IpEntryId).Distinct().ToArray();
        if (ids.Length == 0) return;

        var metadataRemovalsByEntryId = changes
            .Where(c => c.InboundUserRemovals is { Count: > 0 })
            .GroupBy(c => c.IpEntryId)
            .ToDictionary(
                g => g.Key,
                g => MergeInboundUserRemovals(g.SelectMany(c => c.InboundUserRemovals!)));

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entries = await db.IpEntries
            .Include(e => e.Protocols).ThenInclude(p => p.Protocol)
            .Where(e => ids.Contains(e.Id))
            .ToListAsync(ct);
        var missingIds = ids.Except(entries.Select(e => e.Id)).ToArray();

        foreach (var missingId in missingIds)
            log.LogWarning("ApplyDisableBatch fallback cleanup: entry {Id} not found in database", missingId);

        var channel = channelFactory.Channel;
        var handler = new HandlerService.HandlerServiceClient(channel);
        var routing = new RoutingService.RoutingServiceClient(channel);

        if (missingIds.Length > 0)
        {
            var protocolCodes = await db.Protocols.Select(p => p.Code).ToListAsync(ct);
            foreach (var missingId in missingIds)
            {
                // 先删入站用户，再删规则和出站，避免"用户还在、规则已删"时流量走默认出站。
                var staleUserRemovals = metadataRemovalsByEntryId.GetValueOrDefault(missingId) ?? [];
                await RemoveInboundUsersAsync(handler, staleUserRemovals, ct);

                foreach (var code in protocolCodes)
                {
                    await SafeCallAsync(() => routing.RemoveRuleAsync(
                        new RemoveRuleRequest { RuleTag = XrayConfigTags.Rule(missingId, code) },
                        deadline: GrpcDeadline(), cancellationToken: ct).ResponseAsync, StatusCode.NotFound, "RemoveRule(stale)", ct);

                    await SafeCallAsync(() => handler.RemoveOutboundAsync(
                        new RemoveOutboundRequest { Tag = XrayConfigTags.Outbound(missingId, code) },
                        deadline: GrpcDeadline(), cancellationToken: ct).ResponseAsync, StatusCode.NotFound, "RemoveOutbound(stale)", ct);
                }
            }
        }

        var needsAccountRebuild = missingIds.Length > 0 || entries.Any(HasEnabledAccountProtocol);
        foreach (var entry in entries)
        {
            var stdUuid = StandardUuid.Parse(entry.Uuid).ToStandard();
            var inboundUserRemovals = BuildInboundUserRemovals(entry, stdUuid);
            if (metadataRemovalsByEntryId.TryGetValue(entry.Id, out var extraRemovals))
                inboundUserRemovals = MergeInboundUserRemovals(inboundUserRemovals.Concat(extraRemovals));

            // 先删入站用户，再删规则和出站，避免"用户还在、规则已删"时流量走默认出站从本机直接出去。
            await RemoveInboundUsersAsync(handler, inboundUserRemovals, ct);

            var protocolCodes = entry.Protocols
                .Where(p => p.Protocol is not null)
                .Select(p => p.Protocol!.Code)
                .ToList();

            foreach (var code in protocolCodes)
            {
                await SafeCallAsync(() => routing.RemoveRuleAsync(
                    new RemoveRuleRequest { RuleTag = XrayConfigTags.Rule(entry.Id, code) },
                    deadline: GrpcDeadline(), cancellationToken: ct).ResponseAsync, StatusCode.NotFound, "RemoveRule", ct);

                await SafeCallAsync(() => handler.RemoveOutboundAsync(
                    new RemoveOutboundRequest { Tag = XrayConfigTags.Outbound(entry.Id, code) },
                    deadline: GrpcDeadline(), cancellationToken: ct).ResponseAsync, StatusCode.NotFound, "RemoveOutbound", ct);
            }

            foreach (var ep in entry.Protocols.Where(p => p.Protocol is not null))
            {
                ep.AppliedState = ApplyState.NotApplied;
                ep.AppliedAt = null;
            }

            entry.AppliedState = ApplyState.NotApplied;
            entry.AppliedAt = null;
        }

        if (needsAccountRebuild)
            await ApplySocksInboundAccountsCoreAsync(refreshSnapshot: false, ct, excludedEntryIds: ids);

        if (entries.Count > 0)
            await db.SaveChangesAsync(ct);

        await RefreshStartupSnapshotAfterRuntimeChangeAsync(ct);

        log.LogInformation("ApplyDisableBatch completed. Entries={Entries}, MissingEntries={MissingEntries}", entries.Count, missingIds.Length);
    }

    public async Task<XrayProbeResult> ProbeAsync(CancellationToken ct)
    {
        try
        {
            var stats = new StatsService.StatsServiceClient(channelFactory.Channel);
            var resp = await stats.GetSysStatsAsync(new SysStatsRequest(), deadline: GrpcDeadline(), cancellationToken: ct);
            return new XrayProbeResult(true, resp.Uptime);
        }
        catch (RpcException ex)
        {
            log.LogWarning(ex, "Xray probe failed: {Status}", ex.Status.StatusCode);
            return new XrayProbeResult(false, null);
        }
    }

    public async Task ApplySocksInboundAccountsAsync(CancellationToken ct)
    {
        await _mutationLock.WaitAsync(ct);
        try
        {
            await ApplySocksInboundAccountsCoreAsync(refreshSnapshot: true, ct);
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    private async Task ApplySocksInboundAccountsCoreAsync(
        bool refreshSnapshot,
        CancellationToken ct,
        IReadOnlyCollection<long>? excludedEntryIds = null)
    {
        var excludedIds = excludedEntryIds?.Distinct().ToArray() ?? [];
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var protocols = await db.Protocols.AsNoTracking()
            .Where(p => p.Enabled)
            .ToListAsync(ct);
        var accountProtocols = protocols.Where(p => InboundProtocolNames.IsAccountProtocol(p.Code)).ToList();
        if (accountProtocols.Count == 0) return;

        var gateway = await db.GatewayConfigs.AsNoTracking()
            .OrderBy(g => g.Id)
            .FirstAsync(ct);
        var bootstrapTemplate = gateway.BootstrapTemplate;
        var dataDirectory = Path.GetDirectoryName(Path.GetFullPath(configWriter.RuntimePath))!;

        var handler = new HandlerService.HandlerServiceClient(channelFactory.Channel);
        var totalAccounts = 0;
        foreach (var protocol in accountProtocols)
        {
            var accountQuery = db.IpEntries.AsNoTracking()
                .Where(e => e.Status == EntryStatus.Enabled)
                .Where(e => e.Protocols.Any(p =>
                    p.Protocol!.Code == protocol.Code &&
                    p.Protocol!.Enabled));
            if (excludedIds.Length > 0)
                accountQuery = accountQuery.Where(e => !excludedIds.Contains(e.Id));

            var accounts = await accountQuery.Select(e => new IpEntry
            {
                Id = e.Id, OutboundMode = e.OutboundMode, Uuid = e.Uuid, InboundPassword = e.InboundPassword,
                SocksUser = e.SocksUser, SocksPass = e.SocksPass
            }).ToListAsync(ct);
            totalAccounts += accounts.Count;

            var inbound = BuildAccountInboundHandlerConfig(protocol, bootstrapTemplate, accounts, dataDirectory, gateway.PublicHost, gateway.ProxyCertDomain);

            log.LogDebug("Rebuilt inbound config {Code}: {Json}", protocol.Code,
                Google.Protobuf.JsonFormatter.Default.Format(inbound));
            try
            {
                await SafeCallAsync(() => handler.RemoveInboundAsync(
                    new RemoveInboundRequest { Tag = protocol.InboundTag },
                    deadline: GrpcDeadline(), cancellationToken: ct).ResponseAsync, StatusCode.NotFound, $"RemoveInbound({protocol.Code})", ct);
                await SafeCallAsync(() => handler.AddInboundAsync(new AddInboundRequest
                {
                    Inbound = inbound
                }, deadline: GrpcDeadline(), cancellationToken: ct).ResponseAsync, StatusCode.AlreadyExists, $"AddInbound({protocol.Code})", ct);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Rebuild {Code} failed. Tag={Tag}", protocol.Code, protocol.InboundTag);
                throw;
            }
        }

        log.LogInformation("Account inbounds reapplied via gRPC. Protocols={Protocols}, Accounts={Count}",
            string.Join(",", accountProtocols.Select(p => p.Code)), totalAccounts);
        if (refreshSnapshot) await RefreshStartupSnapshotAfterRuntimeChangeAsync(ct);
    }

    private async Task RefreshStartupSnapshotAfterRuntimeChangeAsync(CancellationToken ct)
    {
        if (!_opts.RefreshStartupSnapshotOnRuntimeChange)
            return;

        var path = await configWriter.RegenerateAsync(ct);
        log.LogDebug("Xray startup snapshot refreshed: {Path}", path);
    }

    private DateTime GrpcDeadline()
        => DateTime.UtcNow.AddSeconds(Math.Max(1, _opts.GrpcCallTimeoutSeconds));

    private static IReadOnlyCollection<InboundUserRemoval> BuildInboundUserRemovals(IpEntry entry, string stdUuid)
        => XrayInboundUsers.BuildRemovals(entry, [stdUuid]);

    private static IReadOnlyCollection<InboundUserRemoval> MergeInboundUserRemovals(IEnumerable<InboundUserRemoval> removals)
        => removals
            .Where(r => !string.IsNullOrWhiteSpace(r.InboundTag))
            .GroupBy(r => r.InboundTag.Trim(), StringComparer.Ordinal)
            .Select(g => new InboundUserRemoval(
                g.Key,
                g.SelectMany(r => r.UserEmails)
                    .Where(email => !string.IsNullOrWhiteSpace(email))
                    .Select(email => email.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()))
            .Where(r => r.UserEmails.Count > 0)
            .ToArray();

    private async Task RemoveInboundUsersAsync(HandlerService.HandlerServiceClient handler, IEnumerable<InboundUserRemoval> removals, CancellationToken ct)
    {
        foreach (var removal in removals)
        {
            foreach (var userEmail in removal.UserEmails)
            {
                var rmOp = new RemoveUserOperation { Email = userEmail };
                await SafeCallAsync(() => handler.AlterInboundAsync(new AlterInboundRequest
                {
                    Tag = removal.InboundTag,
                    Operation = TypedMessageHelper.Pack(rmOp)
                }, deadline: GrpcDeadline(), cancellationToken: ct).ResponseAsync, StatusCode.NotFound, $"AlterInbound.RemoveUser({userEmail})", ct);
            }
        }
    }

    internal static User BuildInboundUser(IpEntryProtocol entryProtocol, string stdUuid, GatewayConfig gateway)
    {
        var protocol = entryProtocol.Protocol ?? throw new InvalidOperationException("Protocol is required to build Xray user");
        return protocol.Code switch
        {
            ProtocolCode.Vless => new User
            {
                Email = stdUuid,
                Account = TypedMessageHelper.Pack(new global::Xray.Proxy.Vless.Account
                {
                    Id = stdUuid,
                    Flow = NormalizeRealityFlow(gateway.RealityFlow)
                })
            },
            ProtocolCode.Vmess => new User
            {
                Email = stdUuid,
                // NOTE: xray proto vmess Account has no AlterId field; AlterId only appears in the client link.
                Account = TypedMessageHelper.Pack(new global::Xray.Proxy.Vmess.Account
                {
                    Id = stdUuid,
                    SecuritySettings = new SecurityConfig { Type = ResolveVmessSecurityType(protocol.SettingsJson) }
                })
            },
            _ => throw new InvalidOperationException($"Unsupported protocol code: {protocol.Code}")
        };
    }

    /// <summary>
    /// SOCKS / HTTP / HTTPS 入站都靠"整入站重建 + 账号表 + 按用户名路由"工作：xray 的 socks 与 http
    /// 入站都不支持 AlterInbound(UserManager)，只能 RemoveInbound + AddInbound。
    /// </summary>
    internal static InboundHandlerConfig BuildAccountInboundHandlerConfig(
        Protocol protocol,
        string bootstrapTemplate,
        IEnumerable<IpEntry> entries,
        string? dataDirectory = null,
        string? publicHost = null,
        string? proxyCertDomain = null)
    {
        var inbound = ResolveAccountInboundTemplate(bootstrapTemplate, protocol);
        var settingsJson = inbound["settings"] as JsonObject;
        var accounts = XrayInboundUsers.Accounts(entries).ToList();
        // 空账号表在 xray 里等于不校验，会把入站变成开放代理；没有节点时用一条无法使用的占位凭据。
        if (accounts.Count == 0)
            accounts.Add((PlaceholderUser, Guid.NewGuid().ToString("N")));

        IMessage proxy;
        if (protocol.Code == ProtocolCode.Socks)
        {
            var socks = BuildSocksServerConfig(settingsJson);
            socks.AuthType = AuthType.Password;
            foreach (var (user, pass) in accounts) socks.Accounts[user] = pass;
            proxy = socks;
        }
        else
        {
            var http = BuildHttpServerConfig(settingsJson);
            foreach (var (user, pass) in accounts) http.Accounts[user] = pass;
            proxy = http;
        }

        var receiver = BuildAccountReceiverConfig(inbound, protocol, dataDirectory, publicHost, proxyCertDomain);

        return new InboundHandlerConfig
        {
            Tag = protocol.InboundTag,
            ReceiverSettings = TypedMessageHelper.Pack(receiver),
            ProxySettings = TypedMessageHelper.Pack(proxy)
        };
    }

    internal const string PlaceholderUser = "exitlink-disabled";

    private static JsonObject ResolveAccountInboundTemplate(string bootstrapTemplate, Protocol protocol)
    {
        var expected = InboundProtocolNames.For(protocol.Code)
            ?? throw new InvalidOperationException($"Unsupported account protocol: {protocol.Code}");
        var root = JsonNode.Parse(string.IsNullOrWhiteSpace(bootstrapTemplate) ? "{}" : bootstrapTemplate)
            ?? throw new InvalidOperationException("Failed to parse bootstrap template JSON from GatewayConfig");
        var inbounds = root["inbounds"] as JsonArray
            ?? throw new InvalidOperationException("bootstrap template has no inbounds[]");
        // HTTPS 与 HTTP 的 xray 协议名都是 http，必须按 tag 先定位。
        var inbound = inbounds.OfType<JsonObject>().FirstOrDefault(n =>
                string.Equals(ReadString(n, "tag"), protocol.InboundTag, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"bootstrap template has no inbound with tag '{protocol.InboundTag}'");
        if (!string.Equals(ReadString(inbound, "protocol"), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"bootstrap inbound '{protocol.InboundTag}' is not protocol={expected}");

        return inbound;
    }

    private static global::Xray.App.Proxyman.ReceiverConfig BuildAccountReceiverConfig(
        JsonObject inbound,
        Protocol protocol,
        string? dataDirectory,
        string? publicHost,
        string? proxyCertDomain = null)
    {
        var receiver = new global::Xray.App.Proxyman.ReceiverConfig
        {
            Listen = ToIpOrDomain(ReadString(inbound, "listen") ?? "0.0.0.0"),
            PortList = BuildPortList(inbound["port"], protocol.InboundPort, protocol.Code.ToString()),
            SniffingSettings = BuildSniffingConfig(inbound["sniffing"] as JsonObject)
        };

        var streamSettings = BuildStreamConfig(
            inbound["streamSettings"] as JsonObject,
            protocol.Code.ToString(),
            protocol,
            dataDirectory,
            publicHost,
            proxyCertDomain);
        if (streamSettings is not null)
            receiver.StreamSettings = streamSettings;

        return receiver;
    }

    private static global::Xray.Proxy.Socks.ServerConfig BuildSocksServerConfig(JsonObject? settings)
    {
        var socks = new global::Xray.Proxy.Socks.ServerConfig
        {
            AuthType = AuthType.Password,
            UdpEnabled = ReadBool(settings, "udp") ?? true
        };

        var userLevel = ReadUInt(settings, "userLevel");
        if (userLevel is not null)
            socks.UserLevel = userLevel.Value;

        var address = ReadString(settings, "address");
        if (!string.IsNullOrWhiteSpace(address))
            socks.Address = ToIpOrDomain(address);

        return socks;
    }

    private static global::Xray.Proxy.Http.ServerConfig BuildHttpServerConfig(JsonObject? settings)
    {
        var http = new global::Xray.Proxy.Http.ServerConfig
        {
            AllowTransparent = ReadBool(settings, "allowTransparent") ?? false
        };

        var userLevel = ReadUInt(settings, "userLevel");
        if (userLevel is not null)
            http.UserLevel = userLevel.Value;

        return http;
    }

    /// <param name="inbound">报错里用的入站名（SOCKS / VMess）。</param>
    private static PortList BuildPortList(JsonNode? node, int fallbackPort, string inbound = "SOCKS")
    {
        var ports = new PortList();
        if (node is null)
        {
            AddPortRange(ports, fallbackPort, fallbackPort, inbound);
            return ports;
        }

        if (node is JsonArray array)
        {
            foreach (var item in array)
                AddPortSpec(ports, ReadRequiredScalar(item, $"{inbound} inbound port"), inbound);
        }
        else
        {
            AddPortSpec(ports, ReadRequiredScalar(node, $"{inbound} inbound port"), inbound);
        }

        if (ports.Range.Count == 0)
            AddPortRange(ports, fallbackPort, fallbackPort, inbound);

        return ports;
    }

    private static void AddPortSpec(PortList ports, string spec, string inbound = "SOCKS")
    {
        foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bounds = part.Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (bounds.Length == 1)
            {
                var port = ParsePort(bounds[0], inbound);
                AddPortRange(ports, port, port, inbound);
            }
            else if (bounds.Length == 2)
            {
                AddPortRange(ports, ParsePort(bounds[0], inbound), ParsePort(bounds[1], inbound), inbound);
            }
            else
            {
                throw new InvalidOperationException($"Invalid {inbound} inbound port spec: {spec}");
            }
        }
    }

    private static void AddPortRange(PortList ports, int from, int to, string inbound = "SOCKS")
    {
        if (from < 1 || from > 65535 || to < 1 || to > 65535 || from > to)
            throw new InvalidOperationException($"Invalid {inbound} inbound port range: {from}-{to}");
        ports.Range.Add(new PortRange { From = (uint)from, To = (uint)to });
    }

    private static int ParsePort(string value, string inbound = "SOCKS")
        => int.TryParse(value, out var port)
            ? port
            : throw new InvalidOperationException($"Invalid {inbound} inbound port value: {value}");

    private static global::Xray.App.Proxyman.SniffingConfig BuildSniffingConfig(JsonObject? sniffingJson)
    {
        if (sniffingJson is null)
            return BuildInboundSniffingConfig();

        var sniffing = new global::Xray.App.Proxyman.SniffingConfig
        {
            Enabled = ReadBool(sniffingJson, "enabled") ?? false,
            MetadataOnly = ReadBool(sniffingJson, "metadataOnly") ?? false,
            RouteOnly = ReadBool(sniffingJson, "routeOnly") ?? false
        };

        var destOverride = sniffingJson["destOverride"] ?? sniffingJson["destinationOverride"];
        foreach (var value in ReadStringArray(destOverride))
            sniffing.DestinationOverride.Add(value);

        return sniffing;
    }

    private static global::Xray.Transport.Internet.StreamConfig? BuildStreamConfig(
        JsonObject? streamJson,
        string inbound = "SOCKS",
        Protocol? tlsProtocol = null,
        string? dataDirectory = null,
        string? publicHost = null,
        string? proxyCertDomain = null)
    {
        if (streamJson is null)
            return null;

        EnsureKnownKeys(streamJson, $"{inbound} streamSettings", "network", "sockopt", "security", "tlsSettings");
        var stream = new global::Xray.Transport.Internet.StreamConfig
        {
            ProtocolName = ReadString(streamJson, "network") ?? "tcp"
        };

        var sockopt = BuildSocketConfig(streamJson["sockopt"] as JsonObject, inbound);
        if (sockopt is not null)
            stream.SocketSettings = sockopt;

        var security = ReadString(streamJson, "security") ?? "none";
        if (string.Equals(security, "tls", StringComparison.OrdinalIgnoreCase))
        {
            if (tlsProtocol is null || string.IsNullOrEmpty(dataDirectory))
                throw new InvalidOperationException($"{inbound} streamSettings.security=tls requires a certificate context");
            var (certFile, keyFile) = ProxyTlsCertificate.Resolve(tlsProtocol, dataDirectory, publicHost, proxyCertDomain);
            if (!File.Exists(certFile) || !File.Exists(keyFile))
                throw new InvalidOperationException($"{inbound} TLS certificate not found: {certFile}");

            var tls = new global::Xray.Transport.Internet.Tls.Config();
            tls.Certificate.Add(new global::Xray.Transport.Internet.Tls.Certificate
            {
                Certificate_ = Google.Protobuf.ByteString.CopyFrom(File.ReadAllBytes(certFile)),
                Key = Google.Protobuf.ByteString.CopyFrom(File.ReadAllBytes(keyFile)),
                CertificatePath = certFile,
                KeyPath = keyFile,
                Usage = global::Xray.Transport.Internet.Tls.Certificate.Types.Usage.Encipherment
            });
            foreach (var alpn in ReadStringArray(streamJson["tlsSettings"]?["alpn"]))
                tls.NextProtocol.Add(alpn);
            if (tls.NextProtocol.Count == 0)
                tls.NextProtocol.Add("http/1.1");

            // xray 用 SecurityType 匹配 SecuritySettings 里的 TypedMessage（GetEffectiveSecuritySettings 要求 settings.Type == SecurityType），
            // JSON 配置同样把 SecurityType 写成 proto 全名，不能写 "tls"。
            stream.SecurityType = global::Xray.Transport.Internet.Tls.Config.Descriptor.FullName;
            stream.SecuritySettings.Add(TypedMessageHelper.Pack(tls));
        }
        else if (!string.Equals(security, "none", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{inbound} streamSettings.security={security} is not supported");
        }

        return stream;
    }

    internal static global::Xray.Transport.Internet.SocketConfig? BuildSocketConfig(JsonObject? sockoptJson, string inbound = "SOCKS")
    {
        if (sockoptJson is null)
            return null;

        // 默认模板的 SOCKS 入站带 tcpKeepAliveIdle / tcpKeepAliveInterval，不认的话运行中重建 SOCKS 入站会失败；
        // 与 Xray JSON 加载一致，原值映射。
        EnsureKnownKeys(sockoptJson, $"{inbound} streamSettings.sockopt",
            "acceptProxyProtocol", "accept_proxy_protocol", "tcpKeepAliveIdle", "tcpKeepAliveInterval");
        var socket = new global::Xray.Transport.Internet.SocketConfig
        {
            AcceptProxyProtocol = ReadBool(sockoptJson, "acceptProxyProtocol") ?? ReadBool(sockoptJson, "accept_proxy_protocol") ?? false,
            TcpKeepAliveIdle = ReadInt(sockoptJson, "tcpKeepAliveIdle") ?? 0,
            TcpKeepAliveInterval = ReadInt(sockoptJson, "tcpKeepAliveInterval") ?? 0
        };

        return socket;
    }

    private static int? ReadInt(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null)
            return null;

        if (node is JsonValue value)
        {
            if (value.TryGetValue<int>(out var i))
                return i;
            if (value.TryGetValue<string>(out var s) && int.TryParse(s, out var parsed))
                return parsed;
        }

        throw new InvalidOperationException($"JSON property '{key}' must be an integer");
    }

    private static string? ReadString(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null)
            return null;

        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var s))
                return s;
            if (value.TryGetValue<int>(out var i))
                return i.ToString();
            if (value.TryGetValue<uint>(out var ui))
                return ui.ToString();
            if (value.TryGetValue<bool>(out var b))
                return b ? "true" : "false";
        }

        return node.ToJsonString();
    }

    private static bool? ReadBool(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null)
            return null;

        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var b))
                return b;
            if (value.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed))
                return parsed;
        }

        throw new InvalidOperationException($"JSON property '{key}' must be a boolean");
    }

    private static uint? ReadUInt(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null)
            return null;

        if (node is JsonValue value)
        {
            if (value.TryGetValue<uint>(out var ui))
                return ui;
            if (value.TryGetValue<int>(out var i) && i >= 0)
                return (uint)i;
            if (value.TryGetValue<string>(out var s) && uint.TryParse(s, out var parsed))
                return parsed;
        }

        throw new InvalidOperationException($"JSON property '{key}' must be an unsigned integer");
    }

    private static string ReadRequiredScalar(JsonNode? node, string label)
    {
        if (node is not JsonValue value)
            throw new InvalidOperationException($"{label} must be a scalar value");
        if (value.TryGetValue<string>(out var s))
            return s;
        if (value.TryGetValue<int>(out var i))
            return i.ToString();
        if (value.TryGetValue<uint>(out var ui))
            return ui.ToString();

        throw new InvalidOperationException($"{label} must be a string or number");
    }

    private static IEnumerable<string> ReadStringArray(JsonNode? node)
    {
        if (node is null)
            yield break;

        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                var value = ReadRequiredScalar(item, "sniffing destination override");
                if (!string.IsNullOrWhiteSpace(value))
                    yield return value;
            }

            yield break;
        }

        var single = ReadRequiredScalar(node, "sniffing destination override");
        if (!string.IsNullOrWhiteSpace(single))
            yield return single;
    }

    private static void EnsureKnownKeys(JsonObject obj, string label, params string[] keys)
    {
        var allowed = keys.ToHashSet(StringComparer.Ordinal);
        var unsupported = obj.Select(p => p.Key).Where(k => !allowed.Contains(k)).ToArray();
        if (unsupported.Length > 0)
            throw new InvalidOperationException($"{label} contains unsupported fields that would be lost by gRPC inbound rebuild: {string.Join(", ", unsupported)}");
    }

    private static global::Xray.App.Proxyman.SniffingConfig BuildInboundSniffingConfig()
    {
        var sniffing = new global::Xray.App.Proxyman.SniffingConfig
        {
            Enabled = true,
            MetadataOnly = false,
            RouteOnly = false
        };
        sniffing.DestinationOverride.Add("http");
        sniffing.DestinationOverride.Add("tls");
        return sniffing;
    }

    internal static OutboundHandlerConfig BuildOutboundHandlerConfig(IpEntry entry, string outboundTag, int mark)
    {
        var outbound = entry.OutboundMode == OutboundMode.LocalDirect
            ? new OutboundHandlerConfig
            {
                Tag = outboundTag,
                ProxySettings = TypedMessageHelper.Pack(new global::Xray.Proxy.Freedom.Config())
            }
            : BuildSocksOutboundHandlerConfig(outboundTag, entry.Address, entry.Port, entry.SocksUser, entry.SocksPass);
        if (mark != 0)
        {
            outbound.SenderSettings = TypedMessageHelper.Pack(new global::Xray.App.Proxyman.SenderConfig
            {
                StreamSettings = new global::Xray.Transport.Internet.StreamConfig
                {
                    ProtocolName = "tcp",
                    SocketSettings = new global::Xray.Transport.Internet.SocketConfig { Mark = mark }
                }
            });
        }
        return outbound;
    }

    private static OutboundHandlerConfig BuildSocksOutboundHandlerConfig(
        string outboundTag,
        string host,
        int port,
        string user,
        string pass)
    {
        var socksAcc = new global::Xray.Proxy.Socks.Account
        {
            Username = user,
            Password = pass
        };
        var epUser = new User { Account = TypedMessageHelper.Pack(socksAcc) };
        var endpoint = new ServerEndpoint
        {
            Address = ToIpOrDomain(host),
            Port = (uint)port,
            User = epUser
        };
        var client = new global::Xray.Proxy.Socks.ClientConfig { Server = endpoint };

        return new OutboundHandlerConfig
        {
            Tag = outboundTag,
            ProxySettings = TypedMessageHelper.Pack(client)
        };
    }

    private static IPOrDomain ToIpOrDomain(string host)
    {
        if (IpAddressLiteral.TryParse(host, out var ip))
            return new IPOrDomain { Ip = ByteString.CopyFrom(ip.GetAddressBytes()) };
        return new IPOrDomain { Domain = host };
    }

    private static string NormalizeRealityFlow(string? flow)
        => string.IsNullOrWhiteSpace(flow) ? "xtls-rprx-vision" : flow.Trim();

    private static SecurityType ResolveVmessSecurityType(string? settingsJson)
    {
        var security = ReadSettingsString(settingsJson, "scy") ?? ReadSettingsString(settingsJson, "security");
        if (string.IsNullOrWhiteSpace(security)) return SecurityType.Auto;

        // Xray 26.11 起 SecurityType 去掉了 NONE/ZERO：JSON 配置里的 "none"/"zero" 在上游也按 auto 处理，
        // 而且服务端会拒绝客户端用 none/zero 发来的请求，这里与上游保持一致。
        return security.Trim().ToLowerInvariant() switch
        {
            "aes128_gcm" or "aes-128-gcm" => SecurityType.Aes128Gcm,
            "chacha20_poly1305" or "chacha20-poly1305" => SecurityType.Chacha20Poly1305,
            _ => SecurityType.Auto
        };
    }

    private static string? ReadSettingsString(string? json, string key)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString();
        }
        catch (JsonException) { }
        return null;
    }


    private async Task SafeCallAsync(Func<Task> action, StatusCode tolerated, string op, CancellationToken ct)
    {
        try
        {
            await action();
        }
        catch (RpcException e) when (IsTolerated(e, tolerated))
        {
            log.LogDebug("{Op} tolerated: {Detail}", op, e.Status.Detail);
        }
    }

    // Xray 把多种条件包装成 StatusCode=Unknown，只能靠 Detail 文本识别幂等变体。
    private static readonly string[] AlreadyExistsHints =
    {
        "already exists",          // proxy/vless: User <uuid> already exists
        "existing tag found",      // app/proxyman/outbound: existing tag found
        "duplicate ruletag",       // app/router: duplicate ruleTag
        "duplicate tag",
        "duplicated tag",
        "tag already taken"
    };
    private static readonly string[] NotFoundHints =
    {
        "not found",
        "not exist",
        "no such",
        "unknown tag"
    };

    private static bool IsTolerated(RpcException e, StatusCode tolerated)
    {
        if (e.StatusCode == tolerated) return true;
        var detail = e.Status.Detail ?? string.Empty;
        return tolerated switch
        {
            StatusCode.AlreadyExists => AlreadyExistsHints.Any(h => detail.Contains(h, StringComparison.OrdinalIgnoreCase)),
            StatusCode.NotFound      => NotFoundHints.Any(h => detail.Contains(h, StringComparison.OrdinalIgnoreCase)),
            _ => false
        };
    }
}
