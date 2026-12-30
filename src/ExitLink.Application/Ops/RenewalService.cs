using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Application.Ops;

public sealed record RenewalRow(long Id, long CustomerId, string CustomerName, string? Note, string Source,
    int Status, DateTime CreatedAt, DateTime? HandledAt, string? HandledBy, string? HandledNote);

public interface IRenewalService
{
    Task<IReadOnlyList<RenewalRow>> ListAsync(int status, CancellationToken ct);
    Task<int> PendingCountAsync(CancellationToken ct);
    Task<bool> CreateAsync(long customerId, string? note, string source, CancellationToken ct);
    Task<bool> HandleAsync(long id, int status, string actor, string? note, CancellationToken ct);
}

public sealed class RenewalService(IDbContextFactory<AppDbContext> dbf) : IRenewalService
{
    public async Task<IReadOnlyList<RenewalRow>> ListAsync(int status, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.RenewalRequests.AsNoTracking()
            .Where(x => status < 0 || x.Status == status)
            .OrderByDescending(x => x.CreatedAt)
            .Take(200)
            .Select(x => new RenewalRow(x.Id, x.CustomerId, x.CustomerName, x.Note, x.Source, x.Status,
                x.CreatedAt, x.HandledAt, x.HandledBy, x.HandledNote))
            .ToListAsync(ct);
    }

    public async Task<int> PendingCountAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.RenewalRequests.CountAsync(x => x.Status == 0, ct);
    }

    public async Task<bool> CreateAsync(long customerId, string? note, string source, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var customer = await db.Customers.FirstOrDefaultAsync(x => x.Id == customerId, ct);
        if (customer is null) return false;

        // 同一个客户已经有待处理的申请就不再堆，改成覆盖备注（客户连点两下也只算一条）
        var pending = await db.RenewalRequests.FirstOrDefaultAsync(x => x.CustomerId == customerId && x.Status == 0, ct);
        if (pending is not null)
        {
            pending.Note = (note ?? pending.Note)?.Length > 500 ? note![..500] : (note ?? pending.Note);
            pending.CreatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return true;
        }

        db.RenewalRequests.Add(new RenewalRequest
        {
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            Note = note?.Length > 500 ? note[..500] : note,
            Source = source,
            Status = 0,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> HandleAsync(long id, int status, string actor, string? note, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var row = await db.RenewalRequests.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return false;
        row.Status = Math.Clamp(status, 0, 2);
        row.HandledAt = DateTime.UtcNow;
        row.HandledBy = actor;
        row.HandledNote = note?.Length > 500 ? note[..500] : note;

        db.AuditLogs.Add(new AuditLog
        {
            Actor = actor,
            Action = "renewal.handle",
            TargetType = "customer",
            TargetId = row.CustomerId,
            TargetName = row.CustomerName,
            Detail = row.Status == 1 ? "续费申请已处理" : "续费申请已忽略",
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        return true;
    }
}
