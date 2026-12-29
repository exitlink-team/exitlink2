using System.Text.Json;
using ExitLink.Application.Data;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Application.Ops;

public sealed record RollbackResult(bool Ok, string Message);

public interface IRollbackService
{
    Task<RollbackResult> RollbackAsync(long auditId, string actor, CancellationToken ct);
}

/// <summary>
/// 配置回滚：审计记录里带 BeforeJson 的（节点编辑、客户编辑）可以一键恢复成改动前的样子。
/// 回滚本身也写一条审计，并带上这次回滚前的快照，所以回滚错了还能再滚回去。
/// </summary>
public sealed class RollbackService(IDbContextFactory<AppDbContext> dbf,
    ExitLink.Application.Ops.IOpsService ops, ExitLink.Application.Ops.ICustomerService customers) : IRollbackService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<RollbackResult> RollbackAsync(long auditId, string actor, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var log = await db.AuditLogs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == auditId, ct);
        if (log is null) return new(false, "审计记录不存在");
        if (string.IsNullOrWhiteSpace(log.BeforeJson)) return new(false, "这条记录没有改动前快照，不能回滚");

        if (log.TargetType == "entry" && log.TargetId is { } entryId)
        {
            var snap = JsonSerializer.Deserialize<EntrySnapshot>(log.BeforeJson, Json);
            var entry = await db.IpEntries.AsNoTracking().FirstOrDefaultAsync(e => e.Id == entryId, ct);
            if (snap is null || entry is null) return new(false, "节点已删除，无法回滚");

            var now = new EntrySnapshot(entry.Remark, entry.QuotaBytes, entry.ExpiresAt, entry.GroupName,
                entry.RateLimitMbps, entry.AutoRemoveOnFailure, entry.Status.ToString());
            await ops.UpdateEntryAsync(new EntryOpsEdit(entryId,
                Remark: snap.Remark,
                TouchExpiry: snap.ExpiresAt is not null,
                ExpiresAtUtc: snap.ExpiresAt,
                TouchQuota: true,
                QuotaBytes: snap.QuotaBytes,
                AutoRemoveOnFailure: snap.AutoRemoveOnFailure,
                TouchGroup: true,
                GroupName: snap.GroupName,
                TouchRateLimit: true,
                RateLimitMbps: snap.RateLimitMbps), ct);
            await ops.SaveSnapshotAuditAsync(actor, "entry.rollback", "entry", entryId, entry.Remark ?? entry.Address,
                $"回滚到 #{auditId} 之前的状态", JsonSerializer.Serialize(now, Json), JsonSerializer.Serialize(snap, Json), ct);
            return new(true, $"已把节点「{entry.Remark ?? entry.Address}」恢复到改动前");
        }

        if (log.TargetType == "customer" && log.TargetId is { } customerId)
        {
            var snap = JsonSerializer.Deserialize<CustomerSnapshot>(log.BeforeJson, Json);
            var customer = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == customerId, ct);
            if (snap is null || customer is null) return new(false, "客户已删除，无法回滚");

            var now = new CustomerSnapshot(customer.Name, customer.Note, customer.QuotaBytes, customer.ExpiresAt,
                customer.GroupName, customer.Enabled, customer.RateLimitMbps, customer.ConnLimit);
            await customers.UpdateAsync(customerId, snap.Name, snap.Note, snap.QuotaBytes, snap.Enabled, snap.ExpiresAt, snap.GroupName, ct);
            await customers.SetLimitsAsync(customerId, snap.RateLimitMbps, snap.ConnLimit, ct);
            await ops.SaveSnapshotAuditAsync(actor, "customer.rollback", "customer", customerId, snap.Name,
                $"回滚到 #{auditId} 之前的状态", JsonSerializer.Serialize(now, Json), JsonSerializer.Serialize(snap, Json), ct);
            return new(true, $"已把客户「{snap.Name}」恢复到改动前");
        }

        return new(false, "这类记录暂不支持回滚（目前支持节点编辑、客户编辑）");
    }

    private sealed record EntrySnapshot(string? Remark, long? QuotaBytes, DateTime? ExpiresAt, string? GroupName,
        int? RateLimitMbps, bool AutoRemoveOnFailure, string Status);

    private sealed record CustomerSnapshot(string Name, string? Note, long? QuotaBytes, DateTime? ExpiresAt,
        string? GroupName, bool Enabled, int? RateLimitMbps, int? ConnLimit);
}
