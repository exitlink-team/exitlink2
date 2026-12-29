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
    long? QuotaBytes,
    int NodeCount,
    int EnabledNodes,
    long UsedBytes,
    DateTime? ExpiresAt,
    DateTime CreatedAt);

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

public interface ICustomerService
{
    Task<IReadOnlyList<CustomerRow>> ListAsync(CancellationToken ct);
    Task<CustomerRow?> GetAsync(long id, CancellationToken ct);
    Task<CustomerRow> CreateAsync(string name, string? note, long? quotaBytes, CancellationToken ct);
    Task<bool> UpdateAsync(long id, string name, string? note, long? quotaBytes, bool enabled, CancellationToken ct);
    Task<bool> DeleteAsync(long id, CancellationToken ct);

    /// <summary>换一个自助页 token，旧地址立刻失效；返回新 token。</summary>
    Task<string?> RotateTokenAsync(long id, CancellationToken ct);

    Task<IReadOnlyList<CustomerNodeRow>> NodesAsync(long id, CancellationToken ct);
    Task<bool> AssignNodeAsync(long entryId, long? customerId, CancellationToken ct);

    /// <summary>把节点批量挂到客户名下（编辑对话框里多选时用）。</summary>
    Task AssignNodesAsync(IReadOnlyCollection<long> entryIds, long? customerId, CancellationToken ct);
}

public sealed class CustomerService(IDbContextFactory<AppDbContext> dbf) : ICustomerService
{
    private static readonly TimeSpan PanelOffset = TimeSpan.FromHours(8);

    public async Task<IReadOnlyList<CustomerRow>> ListAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var customers = await db.Customers.AsNoTracking().OrderBy(c => c.Id).ToListAsync(ct);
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
            var expires = mine.Where(n => n.ExpiresAt is not null).Select(n => n.ExpiresAt).Min();
            var quota = c.QuotaBytes ?? (mine.Length > 0 && mine.All(n => n.QuotaBytes is not null)
                ? mine.Sum(n => n.QuotaBytes!.Value) : null);
            return new CustomerRow(c.Id, c.Name, c.Note, c.Token, c.Enabled, quota,
                mine.Length, mine.Count(n => n.Status == EntryStatus.Enabled), used, expires, c.CreatedAt);
        }).ToList();
    }

    public async Task<CustomerRow?> GetAsync(long id, CancellationToken ct)
        => (await ListAsync(ct)).FirstOrDefault(c => c.Id == id);

    public async Task<CustomerRow> CreateAsync(string name, string? note, long? quotaBytes, CancellationToken ct)
    {
        name = name.Trim();
        if (name.Length == 0) throw new InvalidOperationException("客户名不能为空");
        if (name.Length > 64) throw new InvalidOperationException("客户名最多 64 个字");

        await using var db = await dbf.CreateDbContextAsync(ct);
        if (await db.Customers.AnyAsync(c => c.Name == name, ct))
            throw new InvalidOperationException($"已经有叫「{name}」的客户了");

        var customer = new Customer { Name = name, Note = note?.Trim(), QuotaBytes = quotaBytes, Token = NewToken() };
        db.Customers.Add(customer);
        await db.SaveChangesAsync(ct);
        return new CustomerRow(customer.Id, customer.Name, customer.Note, customer.Token, customer.Enabled,
            customer.QuotaBytes, 0, 0, 0, null, customer.CreatedAt);
    }

    public async Task<bool> UpdateAsync(long id, string name, string? note, long? quotaBytes, bool enabled, CancellationToken ct)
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

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
}
