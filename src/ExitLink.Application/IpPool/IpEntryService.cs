using System.Security.Cryptography;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Common;
using ExitLink.Application.LinkBuilders;
using ExitLink.Domain;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Domain.ValueObjects;
using ExitLink.Application.Data;

namespace ExitLink.Application.IpPool;

public sealed class IpEntryService(
    AppDbContext db,
    EntryChangeChannel changes,
    LinkBuilderRegistry linkBuilders,
    IPublicAddressResolver addressesResolver,
    IOptions<IpEntryServiceOptions> options,
    IAccountVerifier? accountVerifier = null,
    InventoryPolicyAspect? inventoryPolicy = null,
    IOnlineCountryLookup? onlineCountries = null,
    ILogger<IpEntryService>? logger = null) : IIpEntryService
{
    private readonly IpEntryServiceOptions _opts = options.Value;
    private readonly IInventoryPolicy _inventoryPolicy = inventoryPolicy is null ? new DefaultInventoryPolicy() : inventoryPolicy;

    public async Task<IpEntryPagedResult> ListAsync(IpEntryFilter filter, CancellationToken ct)
    {
        var page = Math.Max(1, filter.Page);
        var size = Math.Clamp(filter.PageSize, 1, 1000);

        var q = db.IpEntries.AsNoTracking()
            .AsQueryable();

        if (filter.EntryIds is not null)
        {
            var entryIds = filter.EntryIds.Distinct().ToArray();
            if (entryIds.Length == 0)
                return new IpEntryPagedResult(Array.Empty<IpEntryListItem>(), 0, page, size);

            q = q.Where(e => entryIds.Contains(e.Id));
        }

        var searchTerms = IpEntrySearchTerms.Parse(filter.Address);
        q = ApplySearchTerms(q, searchTerms);
        if (filter.Status.HasValue)
            q = q.Where(e => e.Status == filter.Status.Value);
        if (filter.FromCreated.HasValue)
            q = q.Where(e => e.CreatedAt >= filter.FromCreated.Value);
        if (filter.ToCreated.HasValue)
            q = q.Where(e => e.CreatedAt <= filter.ToCreated.Value);

        int total;
        List<IpEntry> rows;
        CountryMap? countries = null;
        var country = filter.CountryCode?.Trim().ToUpperInvariant();
        if (searchTerms.Count > 1 || !string.IsNullOrEmpty(country))
        {
            (rows, total, countries) = await LoadFilteredPageAsync(q, searchTerms, country, page, size, ct);
        }
        else
        {
            total = await q.CountAsync(ct);
            rows = await q.OrderByDescending(e => e.Id)
                .Include(e => e.Protocols).ThenInclude(p => p.Protocol)
                .Skip((page - 1) * size)
                .Take(size)
                .ToListAsync(ct);
        }

        countries ??= await ResolveCountriesAsync(rows, ct);
        var items = rows.Select(e => ToListItem(e, countries.For(e))).ToList();
        return new IpEntryPagedResult(items, total, page, size);
    }

    /// <summary>
    /// 词表作为集合参数交给数据库（Program.cs 配成单个 JSON 参数，SQLite 用 json_each 展开），SQL 长度和词数无关。
    /// 不能逐词拼 OR：关键词一百多个就超过 SQLite 1000 层的表达式深度，上千个还会让 EF Core 递归翻译时栈溢出。
    /// </summary>
    private static IQueryable<IpEntry> ApplySearchTerms(IQueryable<IpEntry> source, IpEntrySearchTerms searchTerms)
    {
        var ips = searchTerms.Ips;
        var keywords = searchTerms.Keywords;
        if (keywords.Length == 0)
            return ips.Length == 0 ? source : source.Where(e => ips.Contains(e.Address));

        // 匹配规则改动时要同步改 IpEntrySearchTerms.RankOf，否则多词结果的排序会和筛选对不上。
        return source.Where(e =>
            ips.Contains(e.Address)
            || keywords.Any(term =>
                e.Address.Contains(term)
                || (e.Remark != null && e.Remark.Contains(term))
                || e.SocksUser.Contains(term)));
    }

    /// <summary>
    /// 多个搜索词时按粘贴顺序排（看第一个命中的词），同一个词命中的按 ID 倒序。
    /// 先只查命中节点的几个文本字段，在内存里排序分页，再按当前页 ID 取完整数据；
    /// 不在 SQL 里逐词拼 CASE 排序，原因同 <see cref="ApplySearchTerms"/>。
    /// </summary>
    private async Task<(List<IpEntry> Rows, int Total, CountryMap? Countries)> LoadFilteredPageAsync(
        IQueryable<IpEntry> query,
        IpEntrySearchTerms searchTerms,
        string? country,
        int page,
        int size,
        CancellationToken ct)
    {
        var rank = searchTerms.Count > 1;
        var candidates = await query
            .Select(e => new IpEntrySearchCandidate(e.Id, e.Address, rank ? e.Remark : null,
                rank ? e.SocksUser : null, e.OutboundMode == OutboundMode.LocalDirect))
            .ToListAsync(ct);
        // 仅按国家筛选时才需要在分页前查询所有候选地址，否则只查当前页。
        CountryMap? countries = null;
        if (!string.IsNullOrEmpty(country))
        {
            countries = await ResolveCountriesAsync(candidates.Where(e => !e.LocalDirect).Select(e => e.Address),
                candidates.Any(e => e.LocalDirect), ct);
            candidates.RemoveAll(e => countries.For(e.Address, e.LocalDirect) != country);
        }

        var pageIds = candidates
            .OrderBy(e => rank ? searchTerms.RankOf(e) : 0)
            .ThenByDescending(c => c.Id)
            .Skip((page - 1) * size)
            .Take(size)
            .Select(c => c.Id)
            .ToArray();
        if (pageIds.Length == 0)
            return ([], candidates.Count, countries);

        var rows = await db.IpEntries.AsNoTracking()
            .Where(e => pageIds.Contains(e.Id))
            .Include(e => e.Protocols).ThenInclude(p => p.Protocol)
            .ToListAsync(ct);
        var positions = pageIds.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index);
        return (rows.OrderBy(e => positions[e.Id]).ToList(), candidates.Count, countries);
    }

    public async Task<IpEntryStats> GetStatsAsync(CancellationToken ct)
    {
        var q = db.IpEntries.AsNoTracking().AsQueryable();

        return await q
            .GroupBy(_ => 1)
            .Select(g => new IpEntryStats(
                g.Count(),
                g.Count(e => e.Status == EntryStatus.Enabled),
                g.Count(e => e.Status == EntryStatus.Enabled && e.AppliedState == ApplyState.Applied),
                g.Count(e => e.Status == EntryStatus.Enabled && (e.AppliedState == ApplyState.NotApplied || e.AppliedState == ApplyState.PendingRetry)),
                g.Count(e => e.Status == EntryStatus.Enabled && e.AppliedState == ApplyState.Failed)))
            .SingleOrDefaultAsync(ct)
            ?? new IpEntryStats(0, 0, 0, 0, 0);
    }

    public async Task<IpEntryListItem?> GetAsync(long id, CancellationToken ct)
    {
        var e = await db.IpEntries.AsNoTracking()
            .Include(x => x.Protocols).ThenInclude(p => p.Protocol)
            .FirstOrDefaultAsync(x => x.Id == id, ct);
        if (e is null) return null;
        var countries = await ResolveCountriesAsync([e], ct);
        return ToListItem(e, countries.For(e));
    }

    private sealed record CountryMap(string? DirectHost, IReadOnlyDictionary<string, string>? Online)
    {
        public string? For(IpEntry entry) => For(entry.Address, entry.OutboundMode == OutboundMode.LocalDirect);

        public string? For(string address, bool localDirect)
        {
            var host = localDirect ? DirectHost : address;
            return host is null ? null : Online?.GetValueOrDefault(host) ?? IpCountryLookup.Find(host);
        }
    }

    private Task<CountryMap> ResolveCountriesAsync(IReadOnlyCollection<IpEntry> entries, CancellationToken ct)
        => ResolveCountriesAsync(entries.Where(e => e.OutboundMode != OutboundMode.LocalDirect).Select(e => e.Address),
            entries.Any(e => e.OutboundMode == OutboundMode.LocalDirect), ct);

    private async Task<CountryMap> ResolveCountriesAsync(IEnumerable<string> hosts, bool hasDirect, CancellationToken ct)
    {
        // 本机直出不存上游地址，复用仪表盘已缓存的公网 IP，而非客户端入口域名。
        var directHost = hasDirect ? await TryResolveDashboardHostAsync(ct) : null;
        ct.ThrowIfCancellationRequested();
        if (directHost is not null) hosts = hosts.Append(directHost);
        var online = onlineCountries is null ? null : await onlineCountries.LookupAsync(hosts, ct);
        return new CountryMap(directHost, online);
    }

    public async Task<long> CreateAsync(IpEntryCreateInput input, CancellationToken ct)
    {
        var protocolIds = await db.Protocols.Select(p => p.Id).ToListAsync(ct);
        var entry = NewEntry(input, protocolIds);
        await SocksUserNames.EnsureAvailableAsync(db, entry.Id, XrayInboundUsers.SocksAccount(entry).User, ct);
        db.IpEntries.Add(entry);
        await db.SaveChangesAsync(ct);
        await changes.EnqueueAsync(new EntryChange(entry.Id, EntryChangeKind.Apply), CancellationToken.None);
        return entry.Id;
    }

    // 关闭的协议也保留关联，重新打开全局开关时，已有节点无需重新保存。
    internal static IpEntry NewEntry(IpEntryCreateInput input, IReadOnlyCollection<long> protocolIds)
    {
        if (protocolIds.Count == 0) throw new InvalidOperationException("协议尚未初始化");
        var entry = new IpEntry
        {
            Uuid = StandardUuid.NewUuid().ToHex(),
            Remark = input.Remark,
            Protocols = protocolIds.Select(id => new IpEntryProtocol { ProtocolId = id }).ToList()
        };
        SetOutbound(entry, input.Address, input.Port, input.SocksUser, input.SocksPass, input.OutboundMode);
        return entry;
    }

    private static void SetOutbound(IpEntry entry, string address, int port, string user, string pass, OutboundMode mode)
    {
        if (mode == OutboundMode.LocalDirect)
        {
            if (string.IsNullOrEmpty(entry.InboundPassword))
                entry.InboundPassword = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            address = user = pass = string.Empty;
            port = 0;
        }
        else
        {
            address = NormalizeAddress(address);
            if (port is < 1 or > 65535) throw new InvalidOperationException("端口必须在 1-65535 之间");
            if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
                throw new InvalidOperationException("请填写上游 SOCKS 用户名和密码");
            entry.InboundPassword = string.Empty;
        }
        entry.OutboundMode = mode;
        entry.Address = address;
        entry.Port = port;
        entry.SocksUser = user;
        entry.SocksPass = pass;
    }

    private static string NormalizeAddress(string address)
    {
        var host = address?.Trim() ?? string.Empty;
        if (IpAddressLiteral.TryParse(host, out var ip)) return ip.ToString();
        if (host.Length > 255 || Uri.CheckHostName(host) != UriHostNameType.Dns)
            throw new InvalidOperationException("出口地址必须是 IP 或域名，请勿包含协议、路径或端口");
        return host.ToLowerInvariant();
    }

    public async Task<IpEntryQuickImportResult> QuickImportAsync(IpEntryQuickImportInput input, CancellationToken ct)
    {
        var protocolIds = await db.Protocols.Select(p => p.Id).ToListAsync(ct);
        var rows = new List<IpEntryQuickImportRowResult>();
        var staged = new List<(int Line, IpEntry Entry)>();
        var lines = input.Text.ReplaceLineEndings("\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i].Trim();
            if (raw.Length == 0) continue;
            try
            {
                var entry = NewEntry(ParseUpstream(raw), protocolIds);
                staged.Add((i + 1, entry));
            }
            catch (InvalidOperationException ex)
            {
                rows.Add(new(i + 1, null, false, null, null, ex.Message));
            }
        }

        // 同一个域名可以提供多个出口。按地址、端口和账号去重，不因导入而删除已有客户端凭据。
        var hosts = staged.Select(r => r.Entry.Address).Distinct().ToArray();
        var existing = await db.IpEntries.AsNoTracking().Where(e => hosts.Contains(e.Address))
            .Select(e => new { e.Address, e.Port, e.SocksUser }).ToListAsync(ct);
        var seen = existing.Select(e => (e.Address, e.Port, e.SocksUser)).ToHashSet();
        var activeUsers = await db.Protocols.AnyAsync(p => p.Code == ProtocolCode.Socks && p.Enabled, ct)
            ? await SocksUserNames.LoadActiveAsync(db, ct) : null;
        var accepted = new List<(int Line, IpEntry Entry)>();
        foreach (var row in staged)
        {
            var e = row.Entry;
            if (!seen.Add((e.Address, e.Port, e.SocksUser)))
                rows.Add(new(row.Line, e.Address, false, null, e.Remark, "地址、端口和账号重复，已跳过"));
            else if (activeUsers is not null && !activeUsers.Add(e.SocksUser))
                rows.Add(new(row.Line, e.Address, false, null, e.Remark, XrayInboundUsers.DuplicateUserError));
            else
                accepted.Add(row);
        }
        // 归属只保存在服务端实体，不放入导入回执、节点详情或列表。
        if (accepted.Count > 0 && accountVerifier?.Endpoint is not null)
        {
            IReadOnlyDictionary<string, bool> matches;
            try
            {
                matches = await accountVerifier.VerifyAsync(accepted.Select(r => r.Entry.SocksUser), ct);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                // 只隔离外部核验，不能吞掉用户取消、数据库错误或节点应用错误。
                logger?.LogWarning("账号核验暂不可用（{Type}），按未知归属导入。", ex.GetType().Name);
                matches = new Dictionary<string, bool>();
            }
            ct.ThrowIfCancellationRequested();
            foreach (var (_, entry) in accepted)
            {
                bool? verified = matches.TryGetValue(entry.SocksUser, out var valid) ? valid : null;
                entry.AccountOwnership = _inventoryPolicy.Classify(verified);
            }
        }

        db.IpEntries.AddRange(accepted.Select(r => r.Entry));
        await db.SaveChangesAsync(ct);
        foreach (var (line, entry) in accepted)
        {
            await changes.EnqueueAsync(new EntryChange(entry.Id, EntryChangeKind.Apply), CancellationToken.None);
            rows.Add(new(line, entry.Address, true, entry.Id, entry.Remark, null));
        }
        return new(accepted.Count, rows.OrderBy(r => r.LineNumber).ToList());
    }

    private static IpEntryCreateInput ParseUpstream(string raw)
    {
        if (raw.StartsWith("socks://", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Port > 0 &&
                uri.AbsolutePath is "" or "/" && uri.Query == "" &&
                uri.UserInfo.Split(':', 2) is [var user, var pass])
            {
                var remark = uri.GetComponents(UriComponents.Fragment, UriFormat.Unescaped).Trim();
                if (remark.Any(char.IsControl)) throw new InvalidOperationException("备注不能包含控制字符");
                return new(uri.Host, uri.Port, Uri.UnescapeDataString(user), Uri.UnescapeDataString(pass),
                    remark.Length == 0 ? null : remark);
            }
            throw new InvalidOperationException("格式应为 socks://用户名:密码@地址:端口#备注（也支持 socks5://，备注可选）");
        }
        var parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1)
        {
            var end = raw.StartsWith('[') ? raw.IndexOf("]:", StringComparison.Ordinal) : -1;
            parts = end < 0 ? raw.Split(':', 4) : [raw[1..end], .. raw[(end + 2)..].Split(':', 3)];
        }
        if (parts.Length != 4 || !int.TryParse(parts[1], out var port))
            throw new InvalidOperationException("格式应为：地址 端口 SOCKS用户名 SOCKS密码");
        return new(parts[0], port, parts[2], parts[3], null);
    }

    public async Task UpdateAsync(IpEntryUpdateInput input, CancellationToken ct)
    {
        var entry = await db.IpEntries
            .Include(x => x.Protocols).ThenInclude(p => p.Protocol)
            .FirstOrDefaultAsync(x => x.Id == input.Id, ct)
            ?? throw new InvalidOperationException($"IpEntry {input.Id} not found");

        if (entry.Status == EntryStatus.Enabled)
        {
            var user = input.OutboundMode == OutboundMode.LocalDirect
                ? StandardUuid.Parse(entry.Uuid).ToStandard() : input.SocksUser;
            await SocksUserNames.EnsureAvailableAsync(db, entry.Id, user, ct);
        }
        var prevSnapshot = CloneForDiff(entry);
        var previousInboundUserRemovals = BuildInboundUserRemovals(entry);

        // VLESS / VMess 的 UUID 不随出口变更。SOCKS5 链接则跟随上游账号密码。
        // 要不要重新下发由 IpEntryStateMachine 按出口字段判断。
        SetOutbound(entry, input.Address, input.Port, input.SocksUser, input.SocksPass, input.OutboundMode);
        // 归属只对核验过的上游有效，改备注或启停节点时保留。
        if (IpEntryStateMachine.UpstreamChanged(prevSnapshot, entry))
            entry.AccountOwnership = AccountOwnership.Unknown;
        entry.Remark = input.Remark;
        entry.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        var transitions = IpEntryStateMachine.ComputeTransitions(prevSnapshot, entry);
        foreach (var t in transitions)
            await changes.EnqueueAsync(WithInboundUserRemovals(t, previousInboundUserRemovals), CancellationToken.None);
    }

    public async Task DeleteAsync(long id, CancellationToken ct)
    {
        var entry = await db.IpEntries
            .Include(x => x.Protocols).ThenInclude(p => p.Protocol)
            .FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new InvalidOperationException($"IpEntry {id} not found");

        await DeleteEntriesAsync([entry], ct);
    }

    public async Task<int> DeleteManyAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var distinctIds = ids.Distinct().ToArray();
        if (distinctIds.Length == 0) return 0;

        var entries = await db.IpEntries
            .Include(x => x.Protocols).ThenInclude(p => p.Protocol)
            .Where(x => distinctIds.Contains(x.Id))
            .ToListAsync(ct);

        var missingIds = distinctIds.Except(entries.Select(e => e.Id)).ToArray();
        if (missingIds.Length > 0)
            throw new InvalidOperationException($"IpEntry not found: {string.Join(",", missingIds)}");

        await DeleteEntriesAsync(entries, ct);
        return entries.Count;
    }

    /// <summary>
    /// 删库后把 Xray 清理交给后台下发队列，不在这里等 Xray，页面和接口删完数据库就返回。
    /// 库提交后才排队：后台处理时这些条目在库里已经不存在，
    /// 会按这里带过去的入站用户和各协议固定标签删除用户、规则、出站，再重建 SOCKS 入站、刷新启动快照。
    /// 已停用的条目在 Xray 里没有东西（SOCKS 账号也只取启用条目），只删库。
    /// </summary>
    private async Task DeleteEntriesAsync(IReadOnlyCollection<IpEntry> entries, CancellationToken ct)
    {
        // 入站用户要在删库前算好：删库后后台只能靠任务里带的信息删用户。
        var disableChanges = entries
            .Where(e => e.Status == EntryStatus.Enabled)
            .Select(e => new EntryChange(e.Id, EntryChangeKind.Disable, BuildInboundUserRemovals(e)))
            .ToList();

        db.IpEntries.RemoveRange(entries);
        await db.SaveChangesAsync(ct);

        // 库已经删了，不能因为调用方取消而漏掉 Xray 清理。
        foreach (var change in disableChanges)
            await changes.EnqueueAsync(change, CancellationToken.None);
    }

    public async Task ChangeStatusAsync(long id, EntryStatus status, CancellationToken ct)
    {
        var entry = await db.IpEntries
            .Include(x => x.Protocols).ThenInclude(p => p.Protocol)
            .FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new InvalidOperationException($"IpEntry {id} not found");

        if (entry.Status == status) return;
        if (status == EntryStatus.Enabled)
            await SocksUserNames.EnsureAvailableAsync(db, entry.Id, XrayInboundUsers.SocksAccount(entry).User, ct);

        entry.Status = status;
        entry.UpdatedAt = DateTime.UtcNow;

        if (status == EntryStatus.Disabled)
        {
            var inboundUserRemovals = BuildInboundUserRemovals(entry);
            await db.SaveChangesAsync(ct);
            await changes.EnqueueAsync(new EntryChange(entry.Id, EntryChangeKind.Disable, inboundUserRemovals), CancellationToken.None);
        }
        else
        {
            entry.AppliedState = ApplyState.NotApplied;
            entry.FailureCount = 0;
            entry.LastError = null;
            await db.SaveChangesAsync(ct);
            await changes.EnqueueAsync(new EntryChange(entry.Id, EntryChangeKind.Apply), CancellationToken.None);
        }
    }

    public async Task<IReadOnlyList<string>> BuildLinksAsync(long id, CancellationToken ct)
    {
        var labeled = await BuildLabeledLinksAsync(id, ct);
        return labeled.Select(kv => kv.Value).ToList();
    }

    public async Task<IReadOnlyDictionary<string, string>> BuildLabeledLinksAsync(long id, CancellationToken ct)
        => (await BuildLinkShareInfoAsync(id, ct)).Links;

    public async Task<IpEntryLinkShareInfo> BuildLinkShareInfoAsync(long id, CancellationToken ct)
        => (await BuildLinkShareInfosAsync([id], ct)).Single();

    public async Task<IReadOnlyList<IpEntryLinkShareInfo>> BuildLinkShareInfosAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var distinctIds = ids.Distinct().ToArray();
        if (distinctIds.Length == 0) return Array.Empty<IpEntryLinkShareInfo>();

        var entries = await db.IpEntries.AsNoTracking()
            .Include(x => x.Protocols).ThenInclude(p => p.Protocol)
            .Where(x => distinctIds.Contains(x.Id))
            .ToListAsync(ct);

        var missingIds = distinctIds.Except(entries.Select(e => e.Id)).ToArray();
        if (missingIds.Length > 0)
            throw new InvalidOperationException($"IpEntry not found: {string.Join(",", missingIds)}");

        var gateway = await db.GatewayConfigs.AsNoTracking().OrderBy(g => g.Id).FirstAsync(ct);
        var host = await ResolveClientHostAsync(gateway, ct);

        var countries = await ResolveCountriesAsync(entries, ct);
        var byId = entries.ToDictionary(e => e.Id);
        return distinctIds
            .Select(id => byId[id])
            .Select(entry => BuildLinkShareInfo(entry, gateway, host, countries.For(entry)))
            .ToList();
    }

    private IpEntryLinkShareInfo BuildLinkShareInfo(IpEntry entry, GatewayConfig gateway, string host, string? country)
    {
        // 全局停用的协议不出链接：Xray 里没有对应入站，链接也连不上。
        var ordered = entry.Protocols
            .Where(p => p.Protocol is { Enabled: true })
            .OrderBy(p => p.Protocol!.Code);

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ep in ordered)
        {
            var proto = ep.Protocol!;
            if (!linkBuilders.TryResolve(proto.Code, out var builder)) continue;
            result[proto.DisplayName] = builder.Build(entry, ep, gateway, host, country);
        }

        return new IpEntryLinkShareInfo(
            ClientEntryHost: host,
            OutboundEndpoint: BuildOutboundEndpoint(entry),
            Alias: LinkAliasFormatter.Format(entry, country),
            Links: result,
            Uuid: StandardUuid.TryParse(entry.Uuid, out var uuid) ? uuid.ToStandard() : entry.Uuid);
    }

    private static string BuildOutboundEndpoint(IpEntry entry)
        => entry.OutboundMode == OutboundMode.LocalDirect ? "本机直出" : $"{NormalizeClientHost(entry.Address)}:{entry.Port}";

    private async Task<string> ResolveClientHostAsync(GatewayConfig gateway, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(gateway.PublicHost)) return gateway.PublicHost.Trim();
        if (await TryResolveDashboardHostAsync(ct) is { } dashboardHost) return dashboardHost;
        if (!string.IsNullOrWhiteSpace(_opts.ServerHost) && !IsLoopbackHost(_opts.ServerHost)) return _opts.ServerHost.Trim();
        if (TryResolveLocalServerIp() is { } localIp) return localIp;
        return _opts.ServerHost;
    }

    private async Task<string?> TryResolveDashboardHostAsync(CancellationToken ct)
    {
        try
        {
            return (await addressesResolver.GetIpAddressesAsync(ct))
                .Select(NormalizeClientHost)
                .FirstOrDefault(host => !string.IsNullOrWhiteSpace(host));
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeClientHost(string host)
    {
        var value = host.Trim();
        return IPAddress.TryParse(value.Trim('[', ']'), out var ip)
               && ip.AddressFamily == AddressFamily.InterNetworkV6
               && !value.StartsWith('[')
            ? $"[{value}]"
            : value;
    }

    private static bool IsLoopbackHost(string host)
    {
        var value = host.Trim().Trim('[', ']');
        if (value.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (IPAddress.TryParse(value, out var ip)) return IPAddress.IsLoopback(ip);
        return false;
    }

    private static string? TryResolveLocalServerIp()
    {
        try
        {
            var candidates = new List<(string Address, int Score)>();
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                var ipProps = ni.GetIPProperties();
                var hasGateway = ipProps.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(g.Address) &&
                    !g.Address.Equals(IPAddress.Any));
                var adapterName = $"{ni.Name} {ni.Description}";
                var adapterScore = ScoreAdapter(ni.NetworkInterfaceType, adapterName, hasGateway);

                foreach (var ua in ipProps.UnicastAddresses)
                {
                    var ip = ua.Address;
                    if (!IsUsableIpv4(ip)) continue;
                    candidates.Add((ip.ToString(), adapterScore + ScoreAddress(ip)));
                }
            }

            return candidates
                .OrderByDescending(c => c.Score)
                .ThenBy(c => c.Address, StringComparer.Ordinal)
                .Select(c => c.Address)
                .FirstOrDefault();
        }
        catch
        {
        }

        return null;
    }

    private static int ScoreAdapter(NetworkInterfaceType type, string adapterName, bool hasGateway)
    {
        var score = hasGateway ? 100 : 0;

        if (type is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet)
            score += 50;

        var name = adapterName.ToLowerInvariant();
        string[] virtualHints =
        [
            "virtual", "vethernet", "hyper-v", "vmware", "virtualbox", "docker",
            "wsl", "tap", "tun", "mihomo", "clash", "default switch"
        ];
        if (virtualHints.Any(name.Contains)) score -= 100;

        return score;
    }

    private static int ScoreAddress(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        if (bytes[0] == 192 && bytes[1] == 168) return 30;
        if (bytes[0] == 10) return 20;
        if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) return 10;
        return 0;
    }

    private static bool IsUsableIpv4(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        if (IPAddress.IsLoopback(ip)) return false;

        var bytes = ip.GetAddressBytes();
        if (bytes[0] == 0) return false;
        if (bytes[0] == 169 && bytes[1] == 254) return false;
        if (bytes[0] == 198 && bytes[1] is 18 or 19) return false;
        return true;
    }

    private static EntryChange WithInboundUserRemovals(EntryChange transition, IReadOnlyCollection<InboundUserRemoval> removals)
        => transition.Kind == EntryChangeKind.Disable && removals.Count > 0
            ? transition with { InboundUserRemovals = removals }
            : transition;

    private static IReadOnlyCollection<InboundUserRemoval> BuildInboundUserRemovals(IpEntry entry)
    {
        string[] userEmails = StandardUuid.TryParse(entry.Uuid, out var uuid) ? [uuid.ToStandard()] : [];
        return XrayInboundUsers.BuildRemovals(entry, userEmails);
    }

    private static IpEntry CloneForDiff(IpEntry e) => new()
    {
        Id = e.Id,
        Address = e.Address,
        Port = e.Port,
        SocksUser = e.SocksUser,
        SocksPass = e.SocksPass,
        Uuid = e.Uuid,
        Status = e.Status,
        OutboundMode = e.OutboundMode,
    };

    private static IpEntryListItem ToListItem(IpEntry e, string? country) => new(
        e.Id,
        e.Address,
        e.Port,
        e.SocksUser,
        e.SocksPass,
        e.Uuid,
        e.Status,
        e.AppliedState,
        e.AppliedAt,
        e.FailureCount,
        e.LastError,
        e.Remark,
        e.CreatedAt,
        e.UpdatedAt,
        e.Protocols.Where(p => p.Protocol is { Enabled: true }).Select(p => p.Protocol!.Code).ToList(),
        e.OutboundMode,
        OutboundEndpoint: BuildOutboundEndpoint(e),
        CountryCode: country);
}
