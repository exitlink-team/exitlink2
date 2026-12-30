using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExitLink.Application.Data;
using ExitLink.Application.IpPool;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Application.Ops;

public record SubscriptionInfo(
    long Id,
    string Token,
    string Name,
    long? IpEntryId,
    string? EntryAlias,
    bool Enabled,
    int Hits,
    DateTime? LastUsedAt,
    DateTime CreatedAt);

/// <summary>一个节点的用量 / 到期 / 健康状态，运维中心和节点列表共用。</summary>
public record EntryOpsInfo(
    long Id,
    string Alias,
    EntryStatus Status,
    DateTime? ExpiresAt,
    long? QuotaBytes,
    long UsedBytes,
    bool AutoRemoveOnFailure,
    int HealthFailures,
    DateTime? LastHealthAt,
    string? HealthError,
    string? AutoDisabledReason,
    string Address = "",
    int Port = 0,
    string SocksUser = "",
    string SocksPass = "",
    string? Remark = null,
    DateTime? CreatedAt = null,
    string? GroupName = null,
    int? RateLimitMbps = null);

/// <summary>运维页的行内编辑。DateTime 一律 UTC；Touch* 为 true 才写入，false 表示保持原值。</summary>
public record EntryOpsEdit(
    long Id,
    string? Remark = null,
    bool TouchExpiry = false,
    DateTime? ExpiresAtUtc = null,
    bool TouchQuota = false,
    long? QuotaBytes = null,
    bool? AutoRemoveOnFailure = null,
    EntryStatus? Status = null,
    string? Address = null,
    int? Port = null,
    string? SocksUser = null,
    string? SocksPass = null,
    bool TouchGroup = false,
    string? GroupName = null,
    bool TouchRateLimit = false,
    int? RateLimitMbps = null);

/// <summary>审计日志的一行，创建时间仍是 UTC，显示时转北京时间。</summary>
public record AuditEntry(
    long Id,
    string Actor,
    string Action,
    string TargetType,
    long? TargetId,
    string? TargetName,
    string? Detail,
    DateTime CreatedAt,
    bool HasSnapshot = false);

/// <summary>单节点某一天的用量。</summary>
public record EntryTrendPoint(DateOnly Date, long UpBytes, long DownBytes);

/// <summary>客户自助页要展示的东西：够看余额、到期、在用的节点，不泄露入口密码。</summary>
public record SelfServiceInfo(
    string Name,
    string Token,
    bool Enabled,
    int Nodes,
    long UpBytes,
    long DownBytes,
    long? QuotaBytes,
    DateTime? ExpiresAt,
    DateTime? LastUsedAt,
    IReadOnlyList<string> NodeAliases,
    long? CustomerId = null,
    long? EntryId = null);

public record EntryOpsBatch(
    IReadOnlyCollection<long> Ids,
    bool SetExpiry,
    DateTime? ExpiresAt,
    bool SetQuota,
    long? QuotaBytes,
    bool SetAutoRemove,
    bool AutoRemove,
    EntryStatus? Status);

public record CsvImportResult(int Updated, IReadOnlyList<string> Errors);

public interface IOpsService
{
    Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsAsync(CancellationToken ct);
    Task<SubscriptionInfo> CreateSubscriptionAsync(string name, long? ipEntryId, CancellationToken ct);
    Task<SubscriptionInfo?> ResetTokenAsync(long id, CancellationToken ct);
    Task<bool> DeleteSubscriptionAsync(long id, CancellationToken ct);
    Task<bool> SetSubscriptionEnabledAsync(long id, bool enabled, CancellationToken ct);

    /// <summary>按 token 取订阅内容；返回 null 表示 token 不存在或已停用。</summary>
    Task<SubscriptionPayload?> BuildPayloadAsync(string token, SubscriptionFormat format, CancellationToken ct);

    Task<IReadOnlyList<EntryOpsInfo>> GetEntryOpsAsync(CancellationToken ct);

    /// <summary>清零这些节点的累计用量（配额重新开始算），不动历史每日明细以外的东西。</summary>
    Task ResetUsageAsync(IReadOnlyCollection<long> ids, CancellationToken ct);

    /// <summary>批量重生入口密码。只有本机直出节点有「自己的」密码；走上游账号的节点改密码会连累上游，直接跳过并说明。</summary>
    Task<ResetPasswordResult> ResetPasswordsAsync(IReadOnlyCollection<long> ids, CancellationToken ct);

    Task<IReadOnlyList<ProtocolPortInfo>> GetProtocolPortsAsync(CancellationToken ct);

    /// <summary>改协议入站端口并重启 Xray（链接会跟着变，旧链接失效）。</summary>
    Task SetProtocolPortAsync(long protocolId, int port, CancellationToken ct);

    Task<GatewayOpsSettings> GetGatewayOpsAsync(CancellationToken ct);

    /// <summary>按 token 取客户自助页数据；token 不存在或已停用返回 null。</summary>
    Task<SelfServiceInfo?> GetSelfServiceAsync(string token, CancellationToken ct);

    /// <summary>最近 N 天每天的上/下行走量，缺的天补 0（图里不能断）。</summary>
    Task<IReadOnlyList<EntryTrendPoint>> GetEntryTrendAsync(long id, int days, CancellationToken ct);

    /// <summary>写一条审计记录。actor 由调用方给，页面用当前登录账号，后台任务用 system。</summary>
    Task RecordAuditAsync(string? actor, string action, string targetType, long? targetId, string? targetName,
        string? detail, CancellationToken ct);

    /// <summary>按时间倒序取审计记录；keyword 会在动作、对象名、详情里模糊匹配。</summary>
    Task<IReadOnlyList<AuditEntry>> ListAuditAsync(int take, string? keyword, CancellationToken ct);

    /// <summary>带改动前/后快照的审计，供回滚使用。</summary>
    Task SaveSnapshotAuditAsync(string? actor, string action, string targetType, long? targetId, string? targetName,
        string? detail, string? beforeJson, string? afterJson, CancellationToken ct);
    Task SaveGatewayOpsAsync(GatewayOpsSettings settings, CancellationToken ct);

    /// <summary>自动保存用：写库但不写审计，避免每改一个输入框就多一条审计。</summary>
    Task SaveGatewayOpsQuietAsync(GatewayOpsSettings settings, CancellationToken ct);

    /// <summary>
    /// 单独改代理日志的开关 / 级别 / 保留天数 / 探测间隔。
    /// 日志配置写在 Xray 启动配置里，开了或改了级别必须重建配置并重启 Xray 才会写 access 文件。
    /// </summary>
    Task SetProxyLogAsync(bool enabled, string level, int retentionDays, int probeMinutes, CancellationToken ct);

    /// <summary>开关「限速自动下发到网卡」；真正下发由 Web 层的 RateLimitShaper 做。</summary>
    Task SetTcAutoApplyAsync(bool enabled, CancellationToken ct);

    /// <summary>读当前是否开了限速自动下发。</summary>
    Task<bool> GetTcAutoApplyAsync(CancellationToken ct);
    Task BatchUpdateAsync(EntryOpsBatch batch, CancellationToken ct);
    Task<string> ExportCsvAsync(CancellationToken ct);
    Task<CsvImportResult> ImportCsvAsync(string csv, CancellationToken ct);

    /// <summary>行内编辑：备注 / 到期 / 配额 / 自动摘除 / 状态；带上 Address 时才重建上游与入站。</summary>
    Task UpdateEntryAsync(EntryOpsEdit edit, CancellationToken ct);

    /// <summary>单节点启停（行内开关用），启用时顺手清掉上一次自动停用的原因。</summary>
    Task SetEntryStatusAsync(long id, EntryStatus status, CancellationToken ct);

    /// <summary>单节点自动摘除开关。</summary>
    Task SetEntryAutoRemoveAsync(long id, bool autoRemove, CancellationToken ct);

    /// <summary>删除节点（同时从 Xray 里摘掉入站与用户）。</summary>
    Task DeleteEntryAsync(long id, CancellationToken ct);

    /// <summary>取该节点的分协议客户端链接，用于「复制链接 / 二维码」。</summary>
    Task<IpEntryLinkShareInfo> GetEntryLinksAsync(long id, CancellationToken ct);
}

public record GatewayOpsSettings(
    string? AlertWebhookUrl,
    string? AdminIpAllowList,
    bool SinglePortEnabled,
    string? PublicHost,
    string? TelegramBotToken = null,
    string? TelegramChatId = null,
    string? ProxyCertDomain = null,
    string? CloudflareToken = null,
    bool PanelLanOnly = false,
    int AlertExpiryDays = 3,
    int AlertQuotaPercent = 80,
    int ExpireGraceDays = 0,
    bool ProxyLogEnabled = true,
    int ProxyLogRetentionDays = 7,
    string ProxyLogLevel = "info",
    int ProxyProbeMinutes = 10,
    bool PatrolEnabled = true,
    string? AiBaseUrl = null,
    string? AiModel = null,
    string? AiApiKey = null,
    bool DigestEnabled = true,
    int DigestHour = 9,
    bool TotpEnabled = false);

public record ProtocolPortInfo(long Id, ProtocolCode Code, string DisplayName, int Port, bool Enabled);

public record ResetPasswordResult(int Reset, IReadOnlyList<string> Skipped);

public enum SubscriptionFormat
{
    /// <summary>base64 包起来的链接列表，v2rayN / 小火煎 / 圈X 都认。</summary>
    Base64,
    /// <summary>纯文本链接列表，方便浏览器 / curl 直接看。</summary>
    Plain,
    /// <summary>只要 HTTP / HTTPS 的小火煎写法。</summary>
    Rocket,
    /// <summary>Clash / mihomo YAML。</summary>
    Clash
}

public record SubscriptionPayload(string Content, string ContentType, string FileName, int Nodes, long UplinkBytes, long DownlinkBytes, long? QuotaBytes, DateTime? ExpiresAt);

public sealed class OpsService(
    AppDbContext db,
    IIpEntryService entries,
    Abstractions.IXrayConfigManager configManager,
    IAuditActor? audit = null) : IOpsService
{
    private string Actor => string.IsNullOrWhiteSpace(audit?.Name) ? "admin" : audit!.Name;

    public async Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsAsync(CancellationToken ct)
    {
        var rows = await db.Subscriptions.AsNoTracking().OrderByDescending(s => s.Id).ToListAsync(ct);
        var ids = rows.Where(r => r.IpEntryId is not null).Select(r => r.IpEntryId!.Value).Distinct().ToArray();
        var aliases = ids.Length == 0
            ? new Dictionary<long, string>()
            : await db.IpEntries.AsNoTracking().Where(e => ids.Contains(e.Id))
                .Select(e => new { e.Id, e.Address, e.Remark, e.OutboundMode })
                .ToDictionaryAsync(e => e.Id, e => LinkAliasName(e.Remark, e.Address, e.OutboundMode), ct);

        return rows.Select(r => new SubscriptionInfo(
            r.Id, r.Token, r.Name, r.IpEntryId,
            r.IpEntryId is { } id ? aliases.GetValueOrDefault(id) : null,
            r.Enabled, r.Hits, r.LastUsedAt, r.CreatedAt)).ToList();
    }

    public async Task<SubscriptionInfo> CreateSubscriptionAsync(string name, long? ipEntryId, CancellationToken ct)
    {
        var token = new SubscriptionToken
        {
            Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
            Name = string.IsNullOrWhiteSpace(name) ? "默认订阅" : name.Trim()[..Math.Min(name.Trim().Length, 64)],
            IpEntryId = ipEntryId
        };
        db.Subscriptions.Add(token);
        await db.SaveChangesAsync(ct);
        string? alias = null;
        if (ipEntryId is { } id)
        {
            var entry = await db.IpEntries.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct);
            alias = entry is null ? null : LinkAliasName(entry.Remark, entry.Address, entry.OutboundMode);
        }
        return new SubscriptionInfo(token.Id, token.Token, token.Name, token.IpEntryId, alias,
            token.Enabled, token.Hits, token.LastUsedAt, token.CreatedAt);
    }

    public async Task<SubscriptionInfo?> ResetTokenAsync(long id, CancellationToken ct)
    {
        var token = await db.Subscriptions.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (token is null) return null;
        token.Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        token.Hits = 0;
        token.LastUsedAt = null;
        await db.SaveChangesAsync(ct);
        return new SubscriptionInfo(token.Id, token.Token, token.Name, token.IpEntryId, null,
            token.Enabled, token.Hits, token.LastUsedAt, token.CreatedAt);
    }

    public async Task<bool> DeleteSubscriptionAsync(long id, CancellationToken ct)
    {
        var token = await db.Subscriptions.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (token is null) return false;
        db.Subscriptions.Remove(token);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> SetSubscriptionEnabledAsync(long id, bool enabled, CancellationToken ct)
    {
        var updated = await db.Subscriptions.Where(s => s.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, enabled), ct);
        return updated > 0;
    }

    public async Task<SubscriptionPayload?> BuildPayloadAsync(string token, SubscriptionFormat format, CancellationToken ct)
    {
        var sub = await db.Subscriptions.FirstOrDefaultAsync(s => s.Token == token && s.Enabled, ct);
        // 客户自助页的 /sub/{客户token} 也要能直接用：按该客户名下启用的节点生成。
        if (sub is null) return await BuildCustomerPayloadAsync(token, format, ct);

        var query = db.IpEntries.AsNoTracking()
            .Where(e => e.Status == EntryStatus.Enabled)
            .Include(e => e.Protocols).ThenInclude(p => p.Protocol)
            .AsSplitQuery();
        if (sub.IpEntryId is { } only) query = query.Where(e => e.Id == only);
        var nodes = await query.OrderBy(e => e.Id).ToListAsync(ct);

        sub.Hits++;
        sub.LastUsedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        var ids = nodes.Select(n => n.Id).ToArray();
        var usage = await DailyTotalsAsync(ids, ct);
        var up = ids.Sum(id => usage.GetValueOrDefault(id).Up);
        var down = ids.Sum(id => usage.GetValueOrDefault(id).Down);
        var quota = nodes.Count == 1 ? nodes[0].QuotaBytes : null;
        var expires = nodes.Min(n => n.ExpiresAt);

        if (format == SubscriptionFormat.Clash)
        {
            var gateway = await db.GatewayConfigs.AsNoTracking().FirstAsync(ct);
            return new SubscriptionPayload(RenderClash(nodes, gateway), "text/yaml; charset=utf-8", "exitlink.yaml",
                nodes.Count, up, down, quota, expires);
        }

        if (nodes.Count == 0)
            return new SubscriptionPayload(string.Empty, "text/plain; charset=utf-8", "exitlink.txt", 0, up, down, quota, expires);

        // 个别节点入站账号没写完时不能让整条订阅 500：能出几条出几条。
        IReadOnlyList<IpEntryLinkShareInfo> share;
        try { share = await entries.BuildLinkShareInfosAsync(ids, ct); }
        catch { share = Array.Empty<IpEntryLinkShareInfo>(); }
        var lines = new List<string>();
        foreach (var info in share)
        {
            var source = format == SubscriptionFormat.Rocket ? info.RocketLinks : info.Links;
            lines.AddRange(source.Where(kv => format != SubscriptionFormat.Rocket || IsHttpLike(kv.Key)).Select(kv => kv.Value));
        }

        var body = string.Join('\n', lines.Where(l => !string.IsNullOrWhiteSpace(l)));
        if (format == SubscriptionFormat.Plain)
            return new SubscriptionPayload(body, "text/plain; charset=utf-8", "exitlink.txt", nodes.Count, up, down, quota, expires);

        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(body));
        return new SubscriptionPayload(encoded, "text/plain; charset=utf-8", "exitlink.txt", nodes.Count, up, down, quota, expires);
    }

    /// <summary>客户 token 的订阅：客户名下所有启用节点，配额取客户总配额（没设就用节点配额之和）。</summary>
    private async Task<SubscriptionPayload?> BuildCustomerPayloadAsync(string token, SubscriptionFormat format, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 64) return null;
        var customer = await db.Customers.FirstOrDefaultAsync(c => c.Token == token, ct);
        if (customer is null || !customer.Enabled || !customer.SelfServiceEnabled) return null;

        var nodes = await db.IpEntries.AsNoTracking()
            .Where(e => e.CustomerId == customer.Id && e.Status == EntryStatus.Enabled)
            .Include(e => e.Protocols).ThenInclude(p => p.Protocol)
            .AsSplitQuery()
            .OrderBy(e => e.Id)
            .ToListAsync(ct);

        var ids = nodes.Select(n => n.Id).ToArray();
        var usage = await DailyTotalsAsync(ids, ct);
        var up = ids.Sum(id => usage.GetValueOrDefault(id).Up);
        var down = ids.Sum(id => usage.GetValueOrDefault(id).Down);
        var quota = customer.QuotaBytes ?? (nodes.Count > 0 && nodes.All(n => n.QuotaBytes is not null)
            ? nodes.Sum(n => n.QuotaBytes!.Value) : (long?)null);
        var expires = new[] { customer.ExpiresAt, nodes.Count == 0 ? null : nodes.Min(n => n.ExpiresAt) }
            .Where(x => x is not null).Min();

        if (format == SubscriptionFormat.Clash)
        {
            var gateway = await db.GatewayConfigs.AsNoTracking().FirstAsync(ct);
            return new SubscriptionPayload(RenderClash(nodes, gateway), "text/yaml; charset=utf-8",
                $"exitlink-{customer.Name}.yaml", nodes.Count, up, down, quota, expires);
        }

        if (nodes.Count == 0)
            return new SubscriptionPayload(string.Empty, "text/plain; charset=utf-8", "exitlink.txt", 0, up, down, quota, expires);

        // 个别节点入站账号没写完时不能让整条订阅 500：能出几条出几条。
        IReadOnlyList<IpEntryLinkShareInfo> share;
        try { share = await entries.BuildLinkShareInfosAsync(ids, ct); }
        catch { share = Array.Empty<IpEntryLinkShareInfo>(); }
        var lines = new List<string>();
        foreach (var info in share)
        {
            var source = format == SubscriptionFormat.Rocket ? info.RocketLinks : info.Links;
            lines.AddRange(source.Where(kv => format != SubscriptionFormat.Rocket || IsHttpLike(kv.Key)).Select(kv => kv.Value));
        }

        var body = string.Join('\n', lines.Where(l => !string.IsNullOrWhiteSpace(l)));
        if (format == SubscriptionFormat.Plain)
            return new SubscriptionPayload(body, "text/plain; charset=utf-8", "exitlink.txt", nodes.Count, up, down, quota, expires);

        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(body));
        return new SubscriptionPayload(encoded, "text/plain; charset=utf-8", "exitlink.txt", nodes.Count, up, down, quota, expires);
    }

    private static bool IsHttpLike(string protocolName)
        => protocolName.Contains("HTTP", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<EntryOpsInfo>> GetEntryOpsAsync(CancellationToken ct)
    {
        var nodes = await db.IpEntries.AsNoTracking().OrderBy(e => e.Id).ToListAsync(ct);
        var usage = await DailyTotalsAsync(nodes.Select(n => n.Id).ToArray(), ct);
        return nodes.Select(e =>
        {
            var used = usage.GetValueOrDefault(e.Id);
            return new EntryOpsInfo(e.Id, LinkAliasName(e.Remark, e.Address, e.OutboundMode), e.Status,
                e.ExpiresAt, e.QuotaBytes, used.Up + used.Down, e.AutoRemoveOnFailure,
                e.HealthFailures, e.LastHealthAt, e.HealthError, e.AutoDisabledReason,
                e.Address, e.Port, e.SocksUser, e.SocksPass, e.Remark, e.CreatedAt,
                e.GroupName, e.RateLimitMbps);
        }).ToList();
    }

    private async Task<Dictionary<long, (long Up, long Down)>> DailyTotalsAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return new();
        var rows = await db.EntryTrafficDailies.AsNoTracking()
            .Where(d => ids.Contains(d.IpEntryId))
            .GroupBy(d => d.IpEntryId)
            .Select(g => new { Id = g.Key, Up = g.Sum(x => x.UplinkBytes), Down = g.Sum(x => x.DownlinkBytes) })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.Id, r => (r.Up, r.Down));
    }

    public async Task BatchUpdateAsync(EntryOpsBatch batch, CancellationToken ct)
    {
        if (batch.Ids.Count == 0) return;
        var ids = batch.Ids.Distinct().ToArray();
        var query = db.IpEntries.Where(e => ids.Contains(e.Id));
        if (batch.SetExpiry)
            await query.ExecuteUpdateAsync(s => s.SetProperty(e => e.ExpiresAt, batch.ExpiresAt), ct);
        if (batch.SetQuota)
            await query.ExecuteUpdateAsync(s => s.SetProperty(e => e.QuotaBytes, batch.QuotaBytes), ct);
        if (batch.SetAutoRemove)
            await query.ExecuteUpdateAsync(s => s.SetProperty(e => e.AutoRemoveOnFailure, batch.AutoRemove), ct);
        if (batch.Status is { } status)
            await query.ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, status)
                .SetProperty(e => e.AppliedState, ApplyState.NotApplied)
                .SetProperty(e => e.AppliedAt, (DateTime?)null)
                .SetProperty(e => e.AutoDisabledReason, (string?)null), ct);
        await query.ExecuteUpdateAsync(s => s.SetProperty(e => e.UpdatedAt, DateTime.UtcNow), ct);
    }

    public async Task ResetUsageAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        var list = ids.Distinct().ToArray();
        await db.EntryTrafficDailies.Where(d => list.Contains(d.IpEntryId)).ExecuteDeleteAsync(ct);
    }

    public async Task UpdateEntryAsync(EntryOpsEdit edit, CancellationToken ct)
    {
        var current = await db.IpEntries.AsNoTracking().FirstOrDefaultAsync(e => e.Id == edit.Id, ct)
            ?? throw new InvalidOperationException("节点不存在，可能已被删除，刷新后再试");

        // 改上游（地址/端口/账号/密码/备注）走主服务，入站会按新账号整体重建。
        if (!string.IsNullOrWhiteSpace(edit.Address))
        {
            await entries.UpdateAsync(new IpEntryUpdateInput(
                edit.Id,
                edit.Address.Trim(),
                edit.Port ?? current.Port,
                string.IsNullOrWhiteSpace(edit.SocksUser) ? current.SocksUser : edit.SocksUser.Trim(),
                edit.SocksPass ?? current.SocksPass,
                string.IsNullOrWhiteSpace(edit.Remark) ? null : edit.Remark.Trim()), ct);
        }

        var entry = await db.IpEntries.FirstAsync(e => e.Id == edit.Id, ct);

        // 只改备注时不动上游，避免无谓的 Xray 重建。
        if (string.IsNullOrWhiteSpace(edit.Address) && edit.Remark is not null)
            entry.Remark = string.IsNullOrWhiteSpace(edit.Remark) ? null : edit.Remark.Trim();

        if (edit.TouchExpiry) entry.ExpiresAt = edit.ExpiresAtUtc;
        if (edit.TouchQuota) entry.QuotaBytes = edit.QuotaBytes;
        if (edit.AutoRemoveOnFailure is { } autoRemove) entry.AutoRemoveOnFailure = autoRemove;
        if (edit.TouchGroup) entry.GroupName = string.IsNullOrWhiteSpace(edit.GroupName) ? null : edit.GroupName.Trim();
        if (edit.TouchRateLimit) entry.RateLimitMbps = edit.RateLimitMbps is > 0 ? edit.RateLimitMbps : null;
        entry.UpdatedAt = DateTime.UtcNow;

        // 手动启用 / 延长到期：清掉上一次「自动停用」的标记，状态才说得清。
        if (edit.Status == EntryStatus.Enabled)
        {
            entry.AutoDisabledReason = null;
            entry.HealthFailures = 0;
            entry.HealthError = null;
        }
        await db.SaveChangesAsync(ct);

        if (edit.Status is { } status && status != entry.Status)
            await entries.ChangeStatusAsync(edit.Id, status, ct);

        var before = JsonSerializer.Serialize(new
        {
            current.Remark, current.QuotaBytes, current.ExpiresAt, current.GroupName,
            current.RateLimitMbps, current.AutoRemoveOnFailure, Status = current.Status.ToString()
        });
        var after = JsonSerializer.Serialize(new
        {
            entry.Remark, entry.QuotaBytes, entry.ExpiresAt, entry.GroupName,
            entry.RateLimitMbps, entry.AutoRemoveOnFailure, Status = entry.Status.ToString()
        });
        await SaveSnapshotAuditAsync(Actor, "entry.update", "entry", edit.Id, entry.Remark ?? entry.Address,
            DescribeEdit(edit, entry), before, after, ct);
    }

    /// <summary>把一次编辑翻译成人话，审计里能直接看懂改了什么。</summary>
    private static string DescribeEdit(EntryOpsEdit edit, IpEntry entry)
    {
        var parts = new List<string>();
        if (edit.Address is not null) parts.Add($"上游 {entry.Address}:{entry.Port}/{entry.SocksUser}");
        if (edit.TouchExpiry) parts.Add($"到期 {(edit.ExpiresAtUtc is { } e ? e.Add(PanelOffset).ToString("yyyy-MM-dd HH:mm") : "长期")}");
        if (edit.TouchQuota) parts.Add($"配额 {(edit.QuotaBytes is { } q ? (q / 1024d / 1024 / 1024).ToString("0.##") + " GB" : "不限")}");
        if (edit.AutoRemoveOnFailure is { } ar) parts.Add($"自动摘除 {(ar ? "开" : "关")}");
        if (edit.TouchGroup) parts.Add($"分组 {entry.GroupName ?? "无"}");
        if (edit.TouchRateLimit) parts.Add($"限速 {(entry.RateLimitMbps is { } m ? m + " Mbps" : "不限")}");
        if (edit.Status is { } st) parts.Add($"状态 {(st == EntryStatus.Enabled ? "启用" : "停用")}");
        return parts.Count == 0 ? "无字段变化" : string.Join("；", parts);
    }

    public async Task SetEntryStatusAsync(long id, EntryStatus status, CancellationToken ct)
    {
        var entry = await db.IpEntries.FirstOrDefaultAsync(e => e.Id == id, ct)
            ?? throw new InvalidOperationException("节点不存在，可能已被删除");
        if (status == EntryStatus.Enabled)
        {
            entry.AutoDisabledReason = null;
            entry.HealthFailures = 0;
            entry.HealthError = null;
            entry.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        await entries.ChangeStatusAsync(id, status, ct);
        await RecordAuditAsync(Actor, "entry.status", "entry", id,
            entry.Remark ?? entry.Address, status == EntryStatus.Enabled ? "启用" : "停用", ct);
    }

    public async Task SetEntryAutoRemoveAsync(long id, bool autoRemove, CancellationToken ct)
        => await db.IpEntries.Where(e => e.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.AutoRemoveOnFailure, autoRemove)
            .SetProperty(e => e.UpdatedAt, DateTime.UtcNow), ct);

    public async Task DeleteEntryAsync(long id, CancellationToken ct)
    {
        var name = await db.IpEntries.AsNoTracking()
            .Where(e => e.Id == id).Select(e => e.Remark ?? e.Address).FirstOrDefaultAsync(ct);
        await entries.DeleteAsync(id, ct);
        await RecordAuditAsync(Actor, "entry.delete", "entry", id, name ?? $"#{id}", "删除节点并摘除入站", ct);
    }

    public async Task<IpEntryLinkShareInfo> GetEntryLinksAsync(long id, CancellationToken ct)
        => await entries.BuildLinkShareInfoAsync(id, ct);

    public async Task<GatewayOpsSettings> GetGatewayOpsAsync(CancellationToken ct)
    {
        var g = await db.GatewayConfigs.AsNoTracking().FirstAsync(ct);
        return new GatewayOpsSettings(g.AlertWebhookUrl, g.AdminIpAllowList, g.SinglePortEnabled, g.PublicHost,
            g.TelegramBotToken, g.TelegramChatId, g.ProxyCertDomain, g.CloudflareToken, g.PanelLanOnly,
            g.AlertExpiryDays, g.AlertQuotaPercent, g.ExpireGraceDays,
            g.ProxyLogEnabled, g.ProxyLogRetentionDays, g.ProxyLogLevel, g.ProxyProbeMinutes,
            g.PatrolEnabled, g.AiBaseUrl, g.AiModel, g.AiApiKey,
            g.DigestEnabled, g.DigestHour, g.TotpEnabled);
    }

    public Task SaveGatewayOpsAsync(GatewayOpsSettings settings, CancellationToken ct)
        => WriteGatewayOpsAsync(settings, audit: true, ct);

    public Task SaveGatewayOpsQuietAsync(GatewayOpsSettings settings, CancellationToken ct)
        => WriteGatewayOpsAsync(settings, audit: false, ct);

    private async Task WriteGatewayOpsAsync(GatewayOpsSettings settings, bool audit, CancellationToken ct)
    {
        var g = await db.GatewayConfigs.FirstAsync(ct);
        g.AlertWebhookUrl = Normalize(settings.AlertWebhookUrl, 512);
        g.AdminIpAllowList = Normalize(settings.AdminIpAllowList, 1024);
        g.SinglePortEnabled = settings.SinglePortEnabled;
        g.PublicHost = Normalize(settings.PublicHost, 255);
        g.TelegramBotToken = Normalize(settings.TelegramBotToken, 256);
        g.TelegramChatId = Normalize(settings.TelegramChatId, 64);
        g.ProxyCertDomain = Normalize(settings.ProxyCertDomain, 255);
        g.CloudflareToken = Normalize(settings.CloudflareToken, 512);
        g.PanelLanOnly = settings.PanelLanOnly;
        g.AlertExpiryDays = Math.Clamp(settings.AlertExpiryDays, 0, 60);
        g.AlertQuotaPercent = Math.Clamp(settings.AlertQuotaPercent, 0, 100);
        g.ExpireGraceDays = Math.Clamp(settings.ExpireGraceDays, 0, 365);
        g.ProxyLogEnabled = settings.ProxyLogEnabled;
        g.ProxyLogRetentionDays = Math.Clamp(settings.ProxyLogRetentionDays, 1, 30);
        g.ProxyLogLevel = string.Equals(settings.ProxyLogLevel, "debug", StringComparison.OrdinalIgnoreCase) ? "debug" : "info";
        g.ProxyProbeMinutes = Math.Clamp(settings.ProxyProbeMinutes, 0, 240);
        g.PatrolEnabled = settings.PatrolEnabled;
        g.AiBaseUrl = Normalize(settings.AiBaseUrl, 255);
        g.AiModel = Normalize(settings.AiModel, 128);
        g.AiApiKey = Normalize(settings.AiApiKey, 255);
        g.DigestEnabled = settings.DigestEnabled;
        g.DigestHour = Math.Clamp(settings.DigestHour, 0, 23);
        g.TotpEnabled = settings.TotpEnabled;
        g.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (!audit) return;
        await RecordAuditAsync(Actor, "gateway.save", "gateway", null, "运维设置",
            $"上游巡检 {(g.PatrolEnabled ? "开" : "关")}；告警通道 {(string.IsNullOrWhiteSpace(settings.AlertWebhookUrl) ? "关" : "开")}；提前 {g.AlertExpiryDays} 天提醒；配额 {g.AlertQuotaPercent}% 提醒；到期宽限 {g.ExpireGraceDays} 天；代理日志 {(g.ProxyLogEnabled ? $"开（{g.ProxyLogLevel}，留 {g.ProxyLogRetentionDays} 天，探测 {g.ProxyProbeMinutes} 分钟）" : "关")}", ct);
    }

    public async Task SetTcAutoApplyAsync(bool enabled, CancellationToken ct)
    {
        var g = await db.GatewayConfigs.FirstAsync(ct);
        g.TcAutoApplyEnabled = enabled;
        g.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await RecordAuditAsync(Actor, "gateway.tc-auto", "gateway", null, "限速下发",
            enabled ? "开启：节点 / 客户限速用 tc 自动落到网卡" : "关闭：只保留字段与告警，不改网卡", ct);
    }

    public async Task<bool> GetTcAutoApplyAsync(CancellationToken ct)
        => await db.GatewayConfigs.AsNoTracking().OrderBy(g => g.Id).Select(g => g.TcAutoApplyEnabled).FirstOrDefaultAsync(ct);

    public async Task SetProxyLogAsync(bool enabled, string level, int retentionDays, int probeMinutes, CancellationToken ct)
    {
        var g = await db.GatewayConfigs.FirstAsync(ct);
        var normalizedLevel = string.Equals(level, "debug", StringComparison.OrdinalIgnoreCase) ? "debug" : "info";
        var days = Math.Clamp(retentionDays, 1, 30);
        var probe = Math.Clamp(probeMinutes, 0, 240);

        // 只有开关或级别变了才值得断一次 Xray；改保留天数/探测间隔不碰进程。
        var restartNeeded = g.ProxyLogEnabled != enabled || !string.Equals(g.ProxyLogLevel, normalizedLevel, StringComparison.OrdinalIgnoreCase);

        g.ProxyLogEnabled = enabled;
        g.ProxyLogLevel = normalizedLevel;
        g.ProxyLogRetentionDays = days;
        g.ProxyProbeMinutes = probe;
        g.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await RecordAuditAsync(Actor, "gateway.proxy-log", "gateway", null, "代理日志",
            enabled ? $"开（{normalizedLevel}，留 {days} 天，探测 {probe} 分钟）" : $"关（留 {days} 天）", ct);

        if (restartNeeded)
        {
            // 重建启动配置：开启后 Xray 才会写 xray-access.log / xray-error.log。
            await configManager.ApplyAsync(db, ct);
        }
    }

    public async Task<ResetPasswordResult> ResetPasswordsAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return new ResetPasswordResult(0, []);
        var list = ids.Distinct().ToArray();
        var nodes = await db.IpEntries.Where(e => list.Contains(e.Id)).ToListAsync(ct);
        var skipped = new List<string>();
        var reset = 0;
        foreach (var entry in nodes)
        {
            if (entry.OutboundMode != OutboundMode.LocalDirect)
            {
                skipped.Add($"节点 {entry.Id}：走上游 SOCKS5 账号，入口凭据就是上游凭据，不能单独重置（要换请先改上游）");
                continue;
            }
            entry.InboundPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            // 账号类入站要整入站重建才认新密码，标记未下发让 Reconcile 重灌一次。
            entry.AppliedState = ApplyState.NotApplied;
            entry.AppliedAt = null;
            entry.UpdatedAt = DateTime.UtcNow;
            reset++;
        }
        await db.SaveChangesAsync(ct);
        await RecordAuditAsync(Actor, "entry.reset-password", "entry", null, string.Join(",", list),
            $"重置 {reset} 个节点的入口密码" + (skipped.Count > 0 ? $"；跳过 {skipped.Count} 个" : string.Empty), ct);
        return new ResetPasswordResult(reset, skipped);
    }

    public async Task<IReadOnlyList<ProtocolPortInfo>> GetProtocolPortsAsync(CancellationToken ct)
        => await db.Protocols.AsNoTracking().OrderBy(p => p.Code)
            .Select(p => new ProtocolPortInfo(p.Id, p.Code, p.DisplayName, p.InboundPort, p.Enabled))
            .ToListAsync(ct);

    public async Task SetProtocolPortAsync(long protocolId, int port, CancellationToken ct)
    {
        if (port is < 1 or > 65535) throw new InvalidOperationException("端口必须在 1-65535 之间");
        var protocols = await db.Protocols.ToListAsync(ct);
        var target = protocols.FirstOrDefault(p => p.Id == protocolId)
            ?? throw new InvalidOperationException("协议不存在");
        if (protocols.Any(p => p.Id != protocolId && p.Enabled && p.InboundPort == port && p.Code != target.Code))
            throw new InvalidOperationException($"端口 {port} 已被其他启用的协议占用");
        if (target.InboundPort == port) return;

        var previous = target.InboundPort;
        target.InboundPort = port;
        target.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await RecordAuditAsync(Actor, "protocol.port", "protocol", target.Id, target.DisplayName,
            $"端口 {previous} → {port}", ct);
        try
        {
            // 端口变了要重建启动配置并重启 Xray，链接里的端口也跟着改，旧链接失效。
            await configManager.ApplyAsync(db, ct);
        }
        catch
        {
            // 新配置没起来就把端口改回去，别让面板和实际监听端口不一致。
            target.InboundPort = previous;
            target.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<SelfServiceInfo?> GetSelfServiceAsync(string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 64) return null;
        var sub = await db.Subscriptions.AsNoTracking().FirstOrDefaultAsync(s => s.Token == token, ct);

        // 客户 token：把该客户名下启用的节点合并成一张自助页。
        if (sub is null)
        {
            var customer = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Token == token, ct);
            if (customer is null || !customer.Enabled || !customer.SelfServiceEnabled) return null;

            var mine = await db.IpEntries.AsNoTracking()
                .Where(e => e.CustomerId == customer.Id && e.Status == EntryStatus.Enabled)
                .Select(e => new { e.Id, e.Remark, e.Address, e.QuotaBytes, e.ExpiresAt })
                .ToListAsync(ct);
            var mineIds = mine.Select(n => n.Id).ToArray();
            var mineUsage = await DailyTotalsAsync(mineIds, ct);
            var mineUp = mineIds.Sum(i => mineUsage.GetValueOrDefault(i).Up);
            var mineDown = mineIds.Sum(i => mineUsage.GetValueOrDefault(i).Down);
            return new SelfServiceInfo(
                customer.Name, customer.Token, customer.Enabled, mine.Count, mineUp, mineDown,
                customer.QuotaBytes ?? (mine.Count > 0 && mine.All(n => n.QuotaBytes is not null)
                    ? mine.Sum(n => n.QuotaBytes!.Value) : null),
                new[] { customer.ExpiresAt, mine.Count == 0 ? null : mine.Min(n => n.ExpiresAt) }
                    .Where(x => x is not null).Min(),
                customer.UpdatedAt,
                mine.Select(n => LinkAliasName(n.Remark, n.Address, OutboundMode.Socks5Landing)).ToList(),
                customer.Id,
                null);
        }

        if (!sub.Enabled) return null;

        var query = db.IpEntries.AsNoTracking().Where(e => e.Status == EntryStatus.Enabled);
        if (sub.IpEntryId is { } id) query = query.Where(e => e.Id == id);
        var nodes = await query.Select(e => new { e.Id, e.Remark, e.Address, e.QuotaBytes, e.ExpiresAt }).ToListAsync(ct);

        var ids = nodes.Select(n => n.Id).ToArray();
        var usage = await DailyTotalsAsync(ids, ct);
        var up = ids.Sum(i => usage.GetValueOrDefault(i).Up);
        var down = ids.Sum(i => usage.GetValueOrDefault(i).Down);

        return new SelfServiceInfo(
            sub.Name, sub.Token, sub.Enabled, nodes.Count, up, down,
            nodes.Count == 1 ? nodes[0].QuotaBytes : null,
            nodes.Count == 0 ? null : nodes.Min(n => n.ExpiresAt),
            sub.LastUsedAt,
            nodes.Select(n => LinkAliasName(n.Remark, n.Address, OutboundMode.Socks5Landing)).ToList(),
            null,
            nodes.Count == 1 ? nodes[0].Id : sub.IpEntryId);
    }

    public async Task<IReadOnlyList<EntryTrendPoint>> GetEntryTrendAsync(long id, int days, CancellationToken ct)
    {
        days = Math.Clamp(days, 1, 90);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Add(PanelOffset));
        var from = today.AddDays(-(days - 1));
        var rows = await db.EntryTrafficDailies.AsNoTracking()
            .Where(d => d.IpEntryId == id && d.Date >= from && d.Date <= today)
            .ToListAsync(ct);
        var map = rows.ToDictionary(d => d.Date, d => d);
        var result = new List<EntryTrendPoint>(days);
        for (var i = 0; i < days; i++)
        {
            var day = from.AddDays(i);
            var row = map.GetValueOrDefault(day);
            result.Add(new EntryTrendPoint(day, row?.UplinkBytes ?? 0, row?.DownlinkBytes ?? 0));
        }
        return result;
    }

    public Task RecordAuditAsync(string? actor, string action, string targetType, long? targetId,
        string? targetName, string? detail, CancellationToken ct)
        => SaveSnapshotAuditAsync(actor, action, targetType, targetId, targetName, detail, null, null, ct);

    public async Task SaveSnapshotAuditAsync(string? actor, string action, string targetType, long? targetId,
        string? targetName, string? detail, string? beforeJson, string? afterJson, CancellationToken ct)
    {
        db.AuditLogs.Add(new AuditLog
        {
            Actor = string.IsNullOrWhiteSpace(actor) ? "system" : Truncate(actor, 64),
            Action = Truncate(action, 64),
            TargetType = Truncate(targetType, 32),
            TargetId = targetId,
            TargetName = Truncate(targetName, 128),
            Detail = Truncate(detail, 1024),
            BeforeJson = beforeJson,
            AfterJson = afterJson,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<AuditEntry>> ListAuditAsync(int take, string? keyword, CancellationToken ct)
    {
        var query = db.AuditLogs.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var k = keyword.Trim();
            query = query.Where(a => a.Action.Contains(k) || (a.TargetName != null && a.TargetName.Contains(k))
                || (a.Detail != null && a.Detail.Contains(k)) || a.Actor.Contains(k));
        }
        return await query.OrderByDescending(a => a.Id)
            .Take(Math.Clamp(take, 1, 500))
            .Select(a => new AuditEntry(a.Id, a.Actor, a.Action, a.TargetType, a.TargetId, a.TargetName, a.Detail, a.CreatedAt,
                !string.IsNullOrEmpty(a.BeforeJson)))
            .ToListAsync(ct);
    }

    private static string Truncate(string? value, int max)
        => string.IsNullOrEmpty(value) ? string.Empty : value.Length <= max ? value : value[..max];

    private static string? Normalize(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    private const string CsvHeader = "id,address,port,remark,status,expires_at,quota_gb,used_gb,auto_remove,health_failures,last_error";

    public async Task<string> ExportCsvAsync(CancellationToken ct)
    {
        var ops = await GetEntryOpsAsync(ct);
        var rows = await db.IpEntries.AsNoTracking().Select(e => new { e.Id, e.Address, e.Port, e.Remark }).ToListAsync(ct);
        var map = rows.ToDictionary(r => r.Id);
        var sb = new StringBuilder();
        sb.AppendLine(CsvHeader);
        foreach (var item in ops)
        {
            var row = map.GetValueOrDefault(item.Id);
            sb.Append(item.Id).Append(',')
              .Append(Csv(row?.Address)).Append(',')
              .Append(row?.Port ?? 0).Append(',')
              .Append(Csv(row?.Remark)).Append(',')
              .Append(item.Status == EntryStatus.Enabled ? "enabled" : "disabled").Append(',')
              .Append(item.ExpiresAt is { } exp ? exp.Add(PanelOffset).ToString("yyyy-MM-dd HH:mm") : string.Empty).Append(',')
              .Append(item.QuotaBytes is { } q ? (q / 1024d / 1024 / 1024).ToString("0.##") : string.Empty).Append(',')
              .Append((item.UsedBytes / 1024d / 1024 / 1024).ToString("0.##")).Append(',')
              .Append(item.AutoRemoveOnFailure ? "1" : "0").Append(',')
              .Append(item.HealthFailures).Append(',')
              .Append(Csv(item.HealthError));
            sb.AppendLine();
        }
        // BOM 让 Excel 双击打开时按 UTF-8 解析，中文备注不乱码。
        return "\uFEFF" + sb;
    }

    public async Task<CsvImportResult> ImportCsvAsync(string csv, CancellationToken ct)
    {
        var errors = new List<string>();
        var updated = 0;
        if (string.IsNullOrWhiteSpace(csv)) return new CsvImportResult(0, ["CSV 内容为空"]);
        var lines = csv.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var start = lines[0].StartsWith("id,", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        for (var i = start; i < lines.Length; i++)
        {
            var cells = SplitCsv(lines[i]);
            if (cells.Count < 5) { errors.Add($"第 {i + 1} 行：列数不足"); continue; }
            if (!long.TryParse(cells[0].Trim(), out var id)) { errors.Add($"第 {i + 1} 行：id 不合法"); continue; }
            var entry = await db.IpEntries.FirstOrDefaultAsync(e => e.Id == id, ct);
            if (entry is null) { errors.Add($"第 {i + 1} 行：节点 {id} 不存在"); continue; }

            var remark = cells[3].Trim();
            entry.Remark = string.IsNullOrWhiteSpace(remark) ? null : remark[..Math.Min(remark.Length, 255)];
            var status = cells[4].Trim().ToLowerInvariant();
            if (status is "enabled" or "启用" or "1")
            {
                if (entry.Status != EntryStatus.Enabled)
                {
                    entry.Status = EntryStatus.Enabled;
                    entry.AutoDisabledReason = null;
                }
            }
            else if (status is "disabled" or "停用" or "0")
            {
                entry.Status = EntryStatus.Disabled;
            }

            entry.ExpiresAt = ParseDate(cells[5]);
            entry.QuotaBytes = ParseQuota(cells[6]);
            if (cells.Count > 8)
            {
                entry.AutoRemoveOnFailure = cells[8].Trim() is "1" or "true" or "是" or "on";
            }
            entry.UpdatedAt = DateTime.UtcNow;
            updated++;
        }
        await db.SaveChangesAsync(ct);
        return new CsvImportResult(updated, errors);
    }

    /// <summary>CSV 里的时间按北京时间读，只写日期时按当天 00:00 算；入库统一转 UTC。</summary>
    private static DateTime? ParseDate(string? raw)
    {
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        if (!DateTime.TryParse(value, out var dt)) return null;
        var panelLocal = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
        return DateTime.SpecifyKind(panelLocal - PanelOffset, DateTimeKind.Utc);
    }

    /// <summary>面板统一显示北京时间（无夏令时，固定 UTC+8），不依赖服务器时区。</summary>
    private static readonly TimeSpan PanelOffset = TimeSpan.FromHours(8);

    private static long? ParseQuota(string? raw)
    {
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        if (!double.TryParse(value, out var gb) || gb <= 0) return null;
        return (long)(gb * 1024 * 1024 * 1024);
    }

    private static string Csv(string? value)
        => value is null ? string.Empty
            : value.Contains(',') || value.Contains('"') ? $"\"{value.Replace("\"", "\"\"")}\"" : value;

    private static List<string> SplitCsv(string line)
    {
        var cells = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else sb.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { cells.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        cells.Add(sb.ToString());
        return cells;
    }

    internal static string LinkAliasName(string? remark, string address, OutboundMode mode)
        => mode == OutboundMode.LocalDirect ? "本机直出"
            : string.IsNullOrWhiteSpace(remark) ? address : remark.Trim();

    /// <summary>Clash / mihomo 配置：每种协议一条 proxies， 全部塞进一个 select 组。</summary>
    private static string RenderClash(IReadOnlyList<IpEntry> nodes, GatewayConfig gateway)
    {
        var host = string.IsNullOrWhiteSpace(gateway.PublicHost) ? "127.0.0.1" : gateway.PublicHost.Trim();
        var names = new List<string>();
        var sb = new StringBuilder();
        sb.AppendLine("# ExitLink 订阅（由面板生成，改配置请改面板）");
        sb.AppendLine("mixed-port: 7890");
        sb.AppendLine("allow-lan: false");
        sb.AppendLine("mode: rule");
        sb.AppendLine("log-level: info");
        sb.AppendLine("proxies:");

        foreach (var entry in nodes)
        {
            var alias = LinkAliasName(entry.Remark, entry.Address, entry.OutboundMode);
            var (user, pass) = Common.XrayInboundUsers.Account(entry);
            var uuid = Domain.ValueObjects.StandardUuid.Parse(entry.Uuid).ToStandard();
            foreach (var ep in entry.Protocols.Where(p => p.Protocol is { Enabled: true }).OrderBy(p => p.Protocol!.Code))
            {
                var proto = ep.Protocol!;
                var name = $"{alias}-{proto.DisplayName}";
                names.Add(name);
                switch (proto.Code)
                {
                    case ProtocolCode.Http:
                    case ProtocolCode.Https:
                        sb.AppendLine($"  - {{ name: \"{name}\", type: http, server: {host}, port: {proto.InboundPort}, username: \"{user}\", password: \"{pass}\", tls: {(proto.Code == ProtocolCode.Https ? "true" : "false")}, skip-cert-verify: {(proto.Code == ProtocolCode.Https ? "true" : "false")} }}");
                        break;
                    case ProtocolCode.Socks:
                        sb.AppendLine($"  - {{ name: \"{name}\", type: socks5, server: {host}, port: {proto.InboundPort}, username: \"{user}\", password: \"{pass}\", udp: true }}");
                        break;
                    case ProtocolCode.Vless:
                        sb.AppendLine($"  - {{ name: \"{name}\", type: vless, server: {host}, port: {proto.InboundPort}, uuid: {uuid}, network: tcp, tls: true, udp: true, flow: {Flow(gateway)}, servername: {First(gateway.RealityServerNames)}, client-fingerprint: chrome, reality-opts: {{ public-key: {gateway.RealityPublicKey}, short-id: \"{First(gateway.RealityShortIds)}\" }} }}");
                        break;
                    case ProtocolCode.Vmess:
                        sb.AppendLine($"  - {{ name: \"{name}\", type: vmess, server: {host}, port: {proto.InboundPort}, uuid: {uuid}, alterId: 0, cipher: auto, udp: true }}");
                        break;
                }
            }
        }

        if (names.Count == 0) sb.AppendLine("  []");
        sb.AppendLine("proxy-groups:");
        sb.AppendLine("  - name: PROXY");
        sb.AppendLine("    type: select");
        sb.AppendLine("    proxies:");
        foreach (var n in names) sb.AppendLine($"      - \"{n}\"");
        sb.AppendLine("      - DIRECT");
        sb.AppendLine("rules:");
        sb.AppendLine("  - MATCH,PROXY");
        return sb.ToString();
    }

    private static string Flow(GatewayConfig gateway)
        => string.IsNullOrWhiteSpace(gateway.RealityFlow) ? "xtls-rprx-vision" : gateway.RealityFlow.Trim();

    private static string First(string csv)
    {
        if (string.IsNullOrWhiteSpace(csv)) return string.Empty;
        var idx = csv.IndexOf(',');
        return (idx >= 0 ? csv[..idx] : csv).Trim();
    }
}
