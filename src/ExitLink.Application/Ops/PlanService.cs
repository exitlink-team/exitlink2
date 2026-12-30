using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Application.Ops;

public sealed record PlanRow(long Id, string Name, int Days, int QuotaGb, decimal Price, string? Note, bool Enabled, int Customers);

public sealed record GroupSlaRow(string GroupName, double TargetPercent, string? Note, int Customers, int Nodes,
    double ActualPercent, int Samples, bool Met);

public interface IPlanService
{
    Task<IReadOnlyList<PlanRow>> ListAsync(CancellationToken ct);
    Task<long> SaveAsync(long id, string name, int days, int quotaGb, decimal price, string? note, bool enabled, CancellationToken ct);
    Task<bool> DeleteAsync(long id, CancellationToken ct);
    Task<IReadOnlyList<GroupSlaRow>> SlaAsync(int days, CancellationToken ct);
    Task SaveSlaAsync(string group, double target, string? note, CancellationToken ct);
    Task DeleteSlaAsync(string group, CancellationToken ct);
}

public sealed class PlanService(IDbContextFactory<AppDbContext> dbf) : IPlanService
{
    public async Task<IReadOnlyList<PlanRow>> ListAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var plans = await db.PlanTemplates.AsNoTracking().OrderBy(p => p.SortOrder).ThenBy(p => p.Id).ToListAsync(ct);
        var used = await db.Customers.AsNoTracking()
            .Where(c => c.PlanName != null)
            .GroupBy(c => c.PlanName!)
            .Select(g => new { Name = g.Key, N = g.Count() })
            .ToDictionaryAsync(x => x.Name, x => x.N, ct);
        return plans.Select(p => new PlanRow(p.Id, p.Name, p.Days, p.QuotaGb, p.Price, p.Note, p.Enabled,
            used.GetValueOrDefault(p.Name))).ToList();
    }

    public async Task<long> SaveAsync(long id, string name, int days, int quotaGb, decimal price, string? note, bool enabled, CancellationToken ct)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) throw new InvalidOperationException("套餐名不能为空");
        await using var db = await dbf.CreateDbContextAsync(ct);
        if (await db.PlanTemplates.AnyAsync(p => p.Id != id && p.Name == name, ct))
            throw new InvalidOperationException($"已经有叫「{name}」的套餐了");

        var row = id > 0 ? await db.PlanTemplates.FirstOrDefaultAsync(p => p.Id == id, ct) : null;
        if (row is null)
        {
            row = new PlanTemplate { Name = name };
            db.PlanTemplates.Add(row);
            row.SortOrder = await db.PlanTemplates.CountAsync(ct);
        }
        row.Name = name;
        row.Days = Math.Clamp(days, 1, 3650);
        row.QuotaGb = Math.Max(0, quotaGb);
        row.Price = Math.Max(0, price);
        row.Note = note;
        row.Enabled = enabled;
        await db.SaveChangesAsync(ct);
        return row.Id;
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.PlanTemplates.Where(p => p.Id == id).ExecuteDeleteAsync(ct) > 0;
    }

    /// <summary>按分组算实际可用率：用代理日志里的接入成功/失败次数近似（样本少时给个提示）。</summary>
    public async Task<IReadOnlyList<GroupSlaRow>> SlaAsync(int days, CancellationToken ct)
    {
        days = Math.Clamp(days, 1, 90);
        var since = DateTime.UtcNow.AddDays(-days);
        await using var db = await dbf.CreateDbContextAsync(ct);

        var targets = await db.GroupSlas.AsNoTracking().ToListAsync(ct);
        var entries = await db.IpEntries.AsNoTracking()
            .Select(e => new { e.Id, e.GroupName, e.CustomerId })
            .ToListAsync(ct);
        var customers = await db.Customers.AsNoTracking()
            .Select(c => new { c.Id, c.GroupName })
            .ToListAsync(ct);

        var counts = await db.ProxyLogEvents.AsNoTracking()
            .Where(x => x.CreatedAt >= since && x.EntryId != null)
            .GroupBy(x => new { x.EntryId, x.Category })
            .Select(g => new { g.Key.EntryId, g.Key.Category, N = g.Count() })
            .ToListAsync(ct);

        var okByEntry = counts.Where(c => c.Category is "tcp.accepted" or "probe.ok" or "tls.ok")
            .GroupBy(c => c.EntryId!.Value).ToDictionary(g => g.Key, g => g.Sum(x => x.N));
        var failByEntry = counts.Where(c => c.Category is "tls.failed" or "dial.failed" or "tcp.rejected" or "dns.failed" or "probe.fail")
            .GroupBy(c => c.EntryId!.Value).ToDictionary(g => g.Key, g => g.Sum(x => x.N));

        var groups = customers.Select(c => c.GroupName ?? "未分组").Distinct()
            .Concat(targets.Select(t => t.GroupName)).Distinct().OrderBy(g => g).ToList();

        var rows = new List<GroupSlaRow>();
        foreach (var group in groups)
        {
            var nodeIds = entries.Where(e => (e.GroupName ?? "") == group
                || (e.CustomerId is { } cid && customers.Any(x => x.Id == cid && (x.GroupName ?? "未分组") == group)))
                .Select(e => e.Id).ToHashSet();
            var ok = nodeIds.Sum(id => okByEntry.GetValueOrDefault(id));
            var fail = nodeIds.Sum(id => failByEntry.GetValueOrDefault(id));
            var samples = ok + fail;
            var actual = samples == 0 ? 0 : ok * 100d / samples;
            var target = targets.FirstOrDefault(t => t.GroupName == group)?.TargetPercent ?? 99;
            rows.Add(new GroupSlaRow(group, target,
                targets.FirstOrDefault(t => t.GroupName == group)?.Note,
                customers.Count(c => (c.GroupName ?? "未分组") == group),
                nodeIds.Count, Math.Round(actual, 2), samples, samples > 0 && actual >= target));
        }
        return rows;
    }

    public async Task SaveSlaAsync(string group, double target, string? note, CancellationToken ct)
    {
        group = (group ?? "").Trim();
        if (group.Length == 0) throw new InvalidOperationException("分组名不能为空");
        await using var db = await dbf.CreateDbContextAsync(ct);
        var row = await db.GroupSlas.FirstOrDefaultAsync(x => x.GroupName == group, ct);
        if (row is null)
        {
            row = new GroupSla { GroupName = group };
            db.GroupSlas.Add(row);
        }
        row.TargetPercent = Math.Clamp(target, 0, 100);
        row.Note = note;
        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteSlaAsync(string group, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        await db.GroupSlas.Where(x => x.GroupName == group).ExecuteDeleteAsync(ct);
    }
}
