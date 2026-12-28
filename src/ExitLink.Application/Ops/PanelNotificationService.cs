using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Application.Ops;

/// <summary>站内通知（右上角铃铛的数据源）。</summary>
public interface IPanelNotificationService
{
    /// <summary>最近的通知，新的在上面。unreadOnly 只看未读。</summary>
    Task<IReadOnlyList<PanelNotification>> ListAsync(int take = 30, bool unreadOnly = false, CancellationToken ct = default);

    Task<int> UnreadCountAsync(CancellationToken ct = default);

    Task MarkReadAsync(long id, CancellationToken ct = default);

    Task MarkAllReadAsync(CancellationToken ct = default);

    /// <summary>手工写一条（比如「发送测试告警」也能在铃铛里看到）。</summary>
    Task AddAsync(string kind, string level, string title, string message, long? entryId = null, CancellationToken ct = default);

    /// <summary>删除超过保留天数的通知，返回删除条数。</summary>
    Task<int> PurgeAsync(int keepDays = 30, CancellationToken ct = default);
}

public sealed class PanelNotificationService(AppDbContext db) : IPanelNotificationService
{
    public async Task<IReadOnlyList<PanelNotification>> ListAsync(int take = 30, bool unreadOnly = false, CancellationToken ct = default)
    {
        var query = db.PanelNotifications.AsNoTracking().AsQueryable();
        if (unreadOnly) query = query.Where(n => n.ReadAt == null);
        return await query.OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id).Take(Math.Clamp(take, 1, 500)).ToListAsync(ct);
    }

    public Task<int> UnreadCountAsync(CancellationToken ct = default)
        => db.PanelNotifications.CountAsync(n => n.ReadAt == null, ct);

    public async Task MarkReadAsync(long id, CancellationToken ct = default)
    {
        await db.PanelNotifications
            .Where(n => n.Id == id && n.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, DateTime.UtcNow), ct);
    }

    public async Task MarkAllReadAsync(CancellationToken ct = default)
    {
        await db.PanelNotifications
            .Where(n => n.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, DateTime.UtcNow), ct);
    }

    public async Task AddAsync(string kind, string level, string title, string message, long? entryId = null, CancellationToken ct = default)
    {
        db.PanelNotifications.Add(new PanelNotification
        {
            Kind = Trim(kind, 64),
            Level = Trim(level, 16).ToLowerInvariant(),
            Title = Trim(title, 200),
            Message = Trim(message, 1000),
            IpEntryId = entryId,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<int> PurgeAsync(int keepDays = 30, CancellationToken ct = default)
    {
        var before = DateTime.UtcNow.AddDays(-Math.Clamp(keepDays, 1, 365));
        return await db.PanelNotifications.Where(n => n.CreatedAt < before).ExecuteDeleteAsync(ct);
    }

    private static string Trim(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
