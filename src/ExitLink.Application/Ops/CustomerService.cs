using System.Security.Cryptography;
using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Application.Ops;

/// <summary>客户列表的一行：节点数、累计用量、最近到期，够判断这个客户要不要续费。</summary>
public sealed record CustomerRow(
    long Id,
    string Name,
    string? Note,
    string Token,
    bool Enabled,
    bool SelfServiceEnabled,
    long? QuotaBytes,
    int NodeCount,
    int EnabledNodes,
    long UsedBytes,
    DateTime? ExpiresAt,
    DateTime CreatedAt,
    DateTime? CustomerExpiresAt = null,
    DateTime? NodeExpiresAt = null,
    string? GroupName = null,
    int? RateLimitMbps = null,
    int? ConnLimit = null,
    string? PlanName = null);

/// <summary>客户名下的一个节点，带预测出来的「还能用几天」。</summary>
public sealed record CustomerNodeRow(
    long Id,
    string Alias,
    EntryStatus Status,
    long? QuotaBytes,
    long UsedBytes,
    DateTime? ExpiresAt,
    double AvgDailyBytes,
    double? DaysLeft);

/// <summary>新建客户的入参：额度、是否发自助地址、建的时候顺手挂上哪几个节点。</summary>
public sealed record CustomerCreateRequest(
    string Name,
    string? Note,
    long? QuotaBytes,
    bool SelfServiceEnabled,
    IReadOnlyCollection<long> NodeIds,
    DateTime? ExpiresAt = null,
    string? GroupName = null);

/// <summary>批量改配额/到期：ChangeXxx 为 false 表示这一项不动；配额传 0 表示改成不限。</summary>
public sealed record CustomerBatchEdit(
    IReadOnlyCollection<long> Ids,
    bool ChangeQuota,
    long? QuotaBytes,
    bool ChangeExpiry,
    DateTime? ExpiresAt);

public interface ICustomerService
{
    Task<IReadOnlyList<CustomerRow>> ListAsync(CancellationToken ct);
    /// <summary>带分组/关键字筛选与分页（take=0 表示不分页）。</summary>
    Task<IReadOnlyList<CustomerRow>> ListAsync(string? group, string? keyword, int skip, int take, CancellationToken ct);
    /// <summary>列表头部：总数 + 现有分组。</summary>
    Task<(int Total, List<string> Groups)> OverviewAsync(string? group, string? keyword, CancellationToken ct);
    /// <summary>按当前到期往后顺延 N 天（没有到期的按今天算）。</summary>
    Task<int> BatchRenewAsync(IReadOnlyCollection<long> ids, int days, CancellationToken ct);
    /// <summary>某客户近 N 天每日总用量（北京时间日界），自助页画曲线用。</summary>
    Task<List<(DateOnly Date, long Bytes)>> DailySeriesAsync(long customerId, int days, CancellationToken ct);
    Task<CustomerRow?> GetAsync(long id, CancellationToken ct);
    Task<CustomerRow> CreateAsync(CustomerCreateRequest request, CancellationToken ct);
    Task<CustomerRow> CreateAsync(string name, string? note, long? quotaBytes, CancellationToken ct);
    Task<bool> UpdateAsync(long id, string name, string? note, long? quotaBytes, bool enabled, DateTime? expiresAt, string? groupName, CancellationToken ct);
    Task<bool> DeleteAsync(long id, CancellationToken ct);

    /// <summary>开/关自助地址（关掉后 /me/{Token} 直接 404）。</summary>
    Task<bool> SetSelfServiceAsync(long id, bool enabled, CancellationToken ct);

    /// <summary>换一个自助页 token，旧地址立刻失效；返回新 token。</summary>
    Task<string?> RotateTokenAsync(long id, CancellationToken ct);

    Task<IReadOnlyList<CustomerNodeRow>> NodesAsync(long id, CancellationToken ct);
    Task<bool> AssignNodeAsync(long entryId, long? customerId, CancellationToken ct);

    /// <summary>把节点批量挂到客户名下（编辑对话框里多选时用）。</summary>
    Task AssignNodesAsync(IReadOnlyCollection<long> entryIds, long? customerId, CancellationToken ct);

    /// <summary>批量改配额与到期，返回实际改到的条数。</summary>
    Task<int> BatchEditAsync(CustomerBatchEdit edit, CancellationToken ct);

    /// <summary>单独设一个客户的到期时间（UTC），传 null 表示改成长期。</summary>
    Task<bool> SetExpiryAsync(long id, DateTime? expiresAt, CancellationToken ct);

    /// <summary>客户套用的套餐名与流量额（续费/新建时记一笔，纯展示用）。</summary>
    Task<bool> SetPlanAsync(long id, string? planName, long? planQuotaBytes, int? planDays, CancellationToken ct);

    /// <summary>客户级限速（Mbps）与并发上限，传 null 表示取消限制。</summary>
    Task<bool> SetLimitsAsync(long id, int? rateMbps, int? connLimit, CancellationToken ct);

    /// <summary>批量启停，返回实际改到的条数。</summary>
    Task<int> BatchSetEnabledAsync(IReadOnlyCollection<long> ids, bool enabled, CancellationToken ct);

    /// <summary>批量删除；节点只解除归属，不会被删。</summary>
    Task<int> BatchDeleteAsync(IReadOnlyCollection<long> ids, CancellationToken ct);
}

public sealed class CustomerService(IDbContextFactory<AppDbContext> dbf) : ICustomerService
{
    private static readonly TimeSpan PanelOffset = TimeSpan.FromHours(8);

    public async Task<IReadOnlyList<CustomerRow>> ListAsync(CancellationToken ct)
        => await ListAsync(null, null, 0, 0, ct);

    public async Task<IReadOnlyList<CustomerRow>> ListAsync(string? group, string? keyword, int skip, int take, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var query = db.Customers.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(group)) query = query.Where(c => c.GroupName == group);
        if (!string.IsNullOrWhiteSpace(keyword)) query = query.Where(c => c.Name.Contains(keyword));
        if (take > 0) query = query.OrderBy(c => c.Id).Skip(skip).Take(take);
        var customers = await query.OrderBy(c => c.Id).ToListAsync(ct);
        if (customers.Count == 0) return [];

        var ids = customers.Select(c => c.Id).ToArray();
        var nodes = await db.IpEntries.AsNoTracking()
            .Where(e => e.CustomerId != null && ids.Contains(e.CustomerId.Value))
            .Select(e => new { e.Id, e.CustomerId, e.Status, e.QuotaBytes, e.ExpiresAt })
            .ToListAsync(ct);

        var nodeIds = nodes.Select(n => n.Id).ToArray();
        var usage = await UsageAsync(db, nodeIds, ct);

        return customers.Select(c =>
        {
            var mine = nodes.Where(n => n.CustomerId == c.Id).ToArray();
            var used = mine.Sum(n => usage.GetValueOrDefault(n.Id));
            var nodeExpires = mine.Where(n => n.ExpiresAt is not null).Select(n => n.ExpiresAt).Min();
            var expires = new[] { c.ExpiresAt, nodeExpires }.Where(x => x is not null).Min();
            var quota = c.QuotaBytes ?? (mine.Length > 0 && mine.All(n => n.QuotaBytes is not null)
                ? mine.Sum(n => n.QuotaBytes!.Value) : null);
            return new CustomerRow(c.Id, c.Name, c.Note, c.Token, c.Enabled, c.SelfServiceEnabled, quota,
                mine.Length, mine.Count(n => n.Status == EntryStatus.Enabled), used, expires, c.CreatedAt,
                c.ExpiresAt, nodeExpires, c.GroupName, c.RateLimitMbps, c.ConnLimit, c.PlanName);
        }).ToList();
    }

    public async Task<CustomerRow?> GetAsync(long id, CancellationToken ct)
        => (await ListAsync(ct)).FirstOrDefault(c => c.Id == id);

    public Task<CustomerRow> CreateAsync(string name, string? note, long? quotaBytes, CancellationToken ct)
        => CreateAsync(new CustomerCreateRequest(name, note, quotaBytes, true, []), ct);

    public async Task<CustomerRow> CreateAsync(CustomerCreateRequest request, CancellationToken ct)
    {
        var name = (request.Name ?? "").Trim();
        var note = request.Note;
        var quotaBytes = request.QuotaBytes;
        if (name.Length == 0) throw new InvalidOperationException("客户名不能为空");
        if (name.Length > 64) throw new InvalidOperationException("客户名最多 64 个字");

        await using var db = await dbf.CreateDbContextAsync(ct);
        if (await db.Customers.AnyAsync(c => c.Name == name, ct))
            throw new InvalidOperationException($"已经有叫「{name}」的客户了");

        var customer = new Customer
        {
            Name = name,
            Note = note?.Trim(),
            QuotaBytes = quotaBytes,
            SelfServiceEnabled = request.SelfServiceEnabled,
            ExpiresAt = request.ExpiresAt,
            GroupName = string.IsNullOrWhiteSpace(request.GroupName) ? null : request.GroupName.Trim(),
            Token = NewToken()
        };
        db.Customers.Add(customer);
        await db.SaveChangesAsync(ct);

        // 建的时候顺手挂节点：一次落库，省得再回列表里一个个分。
        var assigned = 0;
        var nodeIds = request.NodeIds.Distinct().ToArray();
        if (nodeIds.Length > 0)
        {
            assigned = await db.IpEntries.Where(e => nodeIds.Contains(e.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.CustomerId, (long?)customer.Id)
                    .SetProperty(e => e.UpdatedAt, DateTime.UtcNow), ct);
        }

        return new CustomerRow(customer.Id, customer.Name, customer.Note, customer.Token, customer.Enabled,
            customer.SelfServiceEnabled, customer.QuotaBytes, assigned, assigned, 0, customer.ExpiresAt, customer.CreatedAt,
            customer.ExpiresAt, null, customer.GroupName, customer.RateLimitMbps, customer.ConnLimit, customer.PlanName);
    }

    public async Task<bool> UpdateAsync(long id, string name, string? note, long? quotaBytes, bool enabled, DateTime? expiresAt, string? groupName, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var customer = await db.Customers.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (customer is null) return false;
        name = name.Trim();
        if (name.Length == 0) throw new InvalidOperationException("客户名不能为空");
        if (await db.Customers.AnyAsync(c => c.Id != id && c.Name == name, ct))
            throw new InvalidOperationException($"已经有叫「{name}」的客户了");

        customer.Name = name;
        customer.Note = note?.Trim();
        customer.QuotaBytes = quotaBytes;
        customer.Enabled = enabled;
        customer.ExpiresAt = expiresAt;
        customer.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var customer = await db.Customers.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (customer is null) return false;
        // 不给客户了，但节点本身不动，避免删客户把正在跑的线路一起干掉。
        await db.IpEntries.Where(e => e.CustomerId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.CustomerId, (long?)null), ct);
        db.Customers.Remove(customer);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> SetSelfServiceAsync(long id, bool enabled, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.Customers.Where(c => c.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.SelfServiceEnabled, enabled)
                .SetProperty(c => c.UpdatedAt, DateTime.UtcNow), ct) > 0;
    }

    public async Task<string?> RotateTokenAsync(long id, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var customer = await db.Customers.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (customer is null) return null;
        customer.Token = NewToken();
        customer.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return customer.Token;
    }

    public async Task<IReadOnlyList<CustomerNodeRow>> NodesAsync(long id, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var nodes = await db.IpEntries.AsNoTracking().Where(e => e.CustomerId == id).OrderBy(e => e.Id).ToListAsync(ct);
        var ids = nodes.Select(n => n.Id).ToArray();
        var usage = await UsageAsync(db, ids, ct);
        var avg = await AvgDailyAsync(db, ids, ct);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Add(PanelOffset));

        return nodes.Select(n =>
        {
            var used = usage.GetValueOrDefault(n.Id);
            var avgBytes = avg.GetValueOrDefault(n.Id);
            double? days = null;
            if (n.QuotaBytes is { } q && q > used && avgBytes > 0)
                days = Math.Round((q - used) / avgBytes, 1);
            // 到期日只剩几天的，按到期算更准。
            if (n.ExpiresAt is { } expires)
            {
                var d = (expires - DateTime.UtcNow).TotalDays;
                if (d < 0) days = 0;
                else if (days is null || d < days) days = Math.Round(d, 1);
            }
            return new CustomerNodeRow(n.Id, OpsService.LinkAliasName(n.Remark, n.Address, n.OutboundMode),
                n.Status, n.QuotaBytes, used, n.ExpiresAt, avgBytes, days);
        }).ToList();
    }

    public async Task<bool> AssignNodeAsync(long entryId, long? customerId, CancellationToken ct)
    {
        await AssignNodesAsync([entryId], customerId, ct);
        return true;
    }

    public async Task AssignNodesAsync(IReadOnlyCollection<long> entryIds, long? customerId, CancellationToken ct)
    {
        if (entryIds.Count == 0) return;
        var ids = entryIds.Distinct().ToArray();
        await using var db = await dbf.CreateDbContextAsync(ct);
        if (customerId is { } cid && !await db.Customers.AnyAsync(c => c.Id == cid, ct))
            throw new InvalidOperationException("客户不存在，刷新后再试");
        await db.IpEntries.Where(e => ids.Contains(e.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.CustomerId, customerId)
                .SetProperty(e => e.UpdatedAt, DateTime.UtcNow), ct);
    }

    internal static async Task<Dictionary<long, long>> UsageAsync(AppDbContext db, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var rows = await db.EntryTrafficDailies.AsNoTracking()
            .Where(d => ids.Contains(d.IpEntryId))
            .GroupBy(d => d.IpEntryId)
            .Select(g => new { Id = g.Key, Total = g.Sum(x => x.UplinkBytes + x.DownlinkBytes) })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.Id, r => r.Total);
    }

    /// <summary>最近 3 个完整自然日的日均用量（北京时区算日界），用来预测「还能撑几天」。</summary>
    internal static async Task<Dictionary<long, double>> AvgDailyAsync(AppDbContext db, IReadOnlyCollection<long> ids, CancellationToken ct, int days = 3)
    {
        if (ids.Count == 0) return [];
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Add(PanelOffset));
        var from = today.AddDays(-days);
        var rows = await db.EntryTrafficDailies.AsNoTracking()
            .Where(d => ids.Contains(d.IpEntryId) && d.Date >= from && d.Date < today)
            .GroupBy(d => d.IpEntryId)
            .Select(g => new { Id = g.Key, Total = g.Sum(x => (long)(x.UplinkBytes + x.DownlinkBytes)), Days = g.Count() })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.Id, r => r.Days == 0 ? 0d : (double)r.Total / days);
    }

    public async Task<bool> SetPlanAsync(long id, string? planName, long? planQuotaBytes, int? planDays, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var customer = await db.Customers.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (customer is null) return false;
        customer.PlanName = string.IsNullOrWhiteSpace(planName) ? null : planName.Trim();
        customer.PlanQuotaBytes = planQuotaBytes;
        customer.PlanDays = planDays;
        customer.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> SetLimitsAsync(long id, int? rateMbps, int? connLimit, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var customer = await db.Customers.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (customer is null) return false;
        customer.RateLimitMbps = rateMbps is > 0 ? rateMbps : null;
        customer.ConnLimit = connLimit is > 0 ? connLimit : null;
        customer.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> SetExpiryAsync(long id, DateTime? expiresAt, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var customer = await db.Customers.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (customer is null) return false;
        customer.ExpiresAt = expiresAt;
        customer.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<int> BatchEditAsync(CustomerBatchEdit edit, CancellationToken ct)
    {
        var ids = edit.Ids.Distinct().ToArray();
        if (ids.Length == 0) return 0;
        if (!edit.ChangeQuota && !edit.ChangeExpiry) return 0;

        await using var db = await dbf.CreateDbContextAsync(ct);
        var customers = await db.Customers.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        foreach (var customer in customers)
        {
            if (edit.ChangeQuota) customer.QuotaBytes = edit.QuotaBytes;
            if (edit.ChangeExpiry) customer.ExpiresAt = edit.ExpiresAt;
            customer.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        return customers.Count;
    }

    public async Task<(int Total, List<string> Groups)> OverviewAsync(string? group, string? keyword, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var query = db.Customers.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(group)) query = query.Where(c => c.GroupName == group);
        if (!string.IsNullOrWhiteSpace(keyword)) query = query.Where(c => c.Name.Contains(keyword));
        var total = await query.CountAsync(ct);
        var groups = await db.Customers.AsNoTracking().Where(c => c.GroupName != null && c.GroupName != "")
            .Select(c => c.GroupName!).Distinct().OrderBy(x => x).ToListAsync(ct);
        return (total, groups);
    }

    public async Task<int> BatchRenewAsync(IReadOnlyCollection<long> ids, int days, CancellationToken ct)
    {
        var list = ids.Distinct().ToArray();
        if (list.Length == 0 || days == 0) return 0;
        await using var db = await dbf.CreateDbContextAsync(ct);
        var customers = await db.Customers.Where(c => list.Contains(c.Id)).ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var c in customers)
        {
            // 没到期或已过期的从「现在」起算，没到期的从原到期日顺延，避免白送时间。
            var baseline = c.ExpiresAt is { } e && e > now ? e : now;
            c.ExpiresAt = baseline.AddDays(days);
            c.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        return customers.Count;
    }

    public async Task<List<(DateOnly Date, long Bytes)>> DailySeriesAsync(long customerId, int days, CancellationToken ct)
    {
        var span = Math.Clamp(days, 1, 90);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var nodeIds = await db.IpEntries.AsNoTracking().Where(e => e.CustomerId == customerId).Select(e => e.Id).ToListAsync(ct);
        var from = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8).AddDays(-span + 1));
        var rows = nodeIds.Count == 0
            ? []
            : await db.EntryTrafficDailies.AsNoTracking()
                .Where(t => nodeIds.Contains(t.IpEntryId) && t.Date >= from).ToListAsync(ct);
        return Enumerable.Range(0, span)
            .Select(i => from.AddDays(i))
            .Select(d => (d, rows.Where(r => r.Date == d).Sum(r => r.TotalBytes)))
            .ToList();
    }

    public async Task<int> BatchSetEnabledAsync(IReadOnlyCollection<long> ids, bool enabled, CancellationToken ct)
    {
        var list = ids.Distinct().ToArray();
        if (list.Length == 0) return 0;
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.Customers.Where(c => list.Contains(c.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Enabled, enabled)
                .SetProperty(c => c.UpdatedAt, DateTime.UtcNow), ct);
    }

    public async Task<int> BatchDeleteAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var list = ids.Distinct().ToArray();
        if (list.Length == 0) return 0;
        await using var db = await dbf.CreateDbContextAsync(ct);
        await db.IpEntries.Where(e => e.CustomerId != null && list.Contains(e.CustomerId.Value))
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.CustomerId, (long?)null), ct);
        return await db.Customers.Where(c => list.Contains(c.Id)).ExecuteDeleteAsync(ct);
    }

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
}
