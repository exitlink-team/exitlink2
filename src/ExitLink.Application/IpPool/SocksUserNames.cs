using Microsoft.EntityFrameworkCore;
using ExitLink.Application.Common;
using ExitLink.Application.Data;
using ExitLink.Domain.Enums;
using ExitLink.Domain.ValueObjects;

namespace ExitLink.Application.IpPool;

/// <summary>同一个 SOCKS5 入站只有一张用户名到密码的映射，不能让不同出口互相覆盖。</summary>
internal static class SocksUserNames
{
    public static async Task EnsureAvailableAsync(AppDbContext db, long id, string user, CancellationToken ct)
    {
        if (!await db.Protocols.AnyAsync(p => (p.Code == ProtocolCode.Socks || p.Code == ProtocolCode.Http || p.Code == ProtocolCode.Https) && p.Enabled, ct)) return;
        var directUuid = Guid.TryParseExact(user, "D", out var guid) && guid.ToString("D") == user
            ? guid.ToString("N") : null;
        if (await db.IpEntries.AnyAsync(e => e.Id != id && e.Status == EntryStatus.Enabled &&
                (e.OutboundMode == OutboundMode.LocalDirect ? e.Uuid == directUuid : e.SocksUser == user), ct))
            throw new InvalidOperationException(XrayInboundUsers.DuplicateUserError);
    }

    public static async Task<HashSet<string>> LoadActiveAsync(AppDbContext db, CancellationToken ct)
    {
        var entries = await db.IpEntries.AsNoTracking().Where(e => e.Status == EntryStatus.Enabled)
            .Select(e => new { e.OutboundMode, e.Uuid, e.SocksUser }).ToListAsync(ct);
        var users = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var user = entry.OutboundMode == OutboundMode.LocalDirect
                ? StandardUuid.Parse(entry.Uuid).ToStandard() : entry.SocksUser;
            if (!users.Add(user)) throw new InvalidOperationException(XrayInboundUsers.DuplicateUserError);
        }
        return users;
    }
}
