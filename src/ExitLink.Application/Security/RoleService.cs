using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Application.Security;

public sealed record RoleRow(long Id, string Name, bool IsSystem, List<string> Perms, int Users, string Note = "");

public interface IRoleService
{
    Task<List<RoleRow>> ListAsync(CancellationToken ct);
    Task SaveAsync(long? id, string name, string? note, IReadOnlyCollection<string> perms, CancellationToken ct);
    Task DeleteAsync(long id, CancellationToken ct);
    /// <summary>当前用户名所属角色与可用板块；找不到角色时退回 admin 全开。</summary>
    Task<(string Role, HashSet<string> Perms)> ResolveAsync(string? username, CancellationToken ct);
    /// <summary>角色下拉：名称列表。</summary>
    Task<List<string>> NamesAsync(CancellationToken ct);
}

public sealed class RoleService(IDbContextFactory<AppDbContext> dbf) : IRoleService
{
    public async Task<List<RoleRow>> ListAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        await EnsureDefaultsAsync(db, ct);
        var roles = await db.Roles.OrderBy(r => r.Id).ToListAsync(ct);
        var users = await db.Users.GroupBy(u => u.Role).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
        return roles.Select(r => new RoleRow(r.Id, r.Name, r.IsSystem,
            PermissionCatalog.Parse(r.Permissions).OrderBy(x => x).ToList(),
            users.FirstOrDefault(u => u.Key == r.Name)?.N ?? 0,
            r.Note ?? string.Empty)).ToList();
    }

    public async Task SaveAsync(long? id, string name, string? note, IReadOnlyCollection<string> perms, CancellationToken ct)
    {
        var clean = (name ?? string.Empty).Trim();
        if (clean.Length is 0 or > 32) throw new InvalidOperationException("角色名写 1~32 个字");
        var noteText = (note ?? string.Empty).Trim();
        if (noteText.Length > 200) throw new InvalidOperationException("备注最多 200 个字");
        // admin 永远全开，避免把超级管理员锁在门外。
        var csv = clean.Equals(PermissionCatalog.AdminRole, StringComparison.OrdinalIgnoreCase)
            ? PermissionCatalog.AllKeys
            : string.Join(',', perms.Where(k => PermissionCatalog.All.Any(x => x.Key == k)).Distinct());

        await using var db = await dbf.CreateDbContextAsync(ct);
        if (id is { } rid)
        {
            var role = await db.Roles.FirstOrDefaultAsync(r => r.Id == rid, ct)
                ?? throw new InvalidOperationException("角色不存在");
            if (role.IsSystem && !role.Name.Equals(clean, StringComparison.Ordinal))
                throw new InvalidOperationException("内置角色不能改名");
            role.Permissions = csv;
            role.Note = noteText;
            role.Name = clean;
        }
        else
        {
            if (await db.Roles.AnyAsync(r => r.Name == clean, ct)) throw new InvalidOperationException("已经有一个同名角色");
            db.Roles.Add(new PanelRole { Name = clean, Permissions = csv, Note = noteText });
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(long id, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var role = await db.Roles.FirstOrDefaultAsync(r => r.Id == id, ct)
            ?? throw new InvalidOperationException("角色不存在");
        if (role.IsSystem) throw new InvalidOperationException("内置角色不能删");
        if (await db.Users.AnyAsync(u => u.Role == role.Name, ct)) throw new InvalidOperationException("还有账号在用这个角色，先改掉它们的角色");
        db.Roles.Remove(role);
        await db.SaveChangesAsync(ct);
    }

    public async Task<(string Role, HashSet<string> Perms)> ResolveAsync(string? username, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        await EnsureDefaultsAsync(db, ct);
        var user = string.IsNullOrWhiteSpace(username)
            ? null
            : await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Username == username, ct);
        // 找不到账号就按「没有任何权限」处理，绝不再回退成 admin——回退成 admin 等于谁都能看全站。
        if (user is null) return (string.Empty, []);
        var roleName = string.IsNullOrWhiteSpace(user.Role) ? PermissionCatalog.AdminRole : user.Role.Trim();
        if (roleName.Equals(PermissionCatalog.AdminRole, StringComparison.OrdinalIgnoreCase))
            return (roleName, PermissionCatalog.Parse(PermissionCatalog.AllKeys));
        var role = await db.Roles.AsNoTracking().FirstOrDefaultAsync(r => r.Name == roleName, ct);
        // 角色被删/改名对不上时同样按无权处理，宁可让管理员去修，也不能放开全站。
        return role is null ? (roleName, []) : (roleName, PermissionCatalog.Parse(role.Permissions));
    }

    public async Task<List<string>> NamesAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        await EnsureDefaultsAsync(db, ct);
        return await db.Roles.OrderBy(r => r.Id).Select(r => r.Name).ToListAsync(ct);
    }

    public static async Task EnsureDefaultsAsync(AppDbContext db, CancellationToken ct)
    {
        if (await db.Roles.AnyAsync(ct))
        {
            // 老库升级上来的内置角色没有备注，补一句，免得卡片上显示「没写备注」。
            var fixedAny = false;
            foreach (var role in await db.Roles.Where(r => r.IsSystem).ToListAsync(ct))
            {
                if (!string.IsNullOrWhiteSpace(role.Note)) continue;
                role.Note = role.Name.Equals(PermissionCatalog.AdminRole, StringComparison.OrdinalIgnoreCase)
                    ? "主账号角色，全部板块永远可见，不能改权限"
                    : "查用量、看到期、回客户问题用；改配置和看代理日志不进";
                fixedAny = true;
            }
            if (fixedAny) await db.SaveChangesAsync(ct);
            return;
        }
        db.Roles.AddRange(
            new PanelRole
            {
                Name = PermissionCatalog.AdminRole, IsSystem = true, Permissions = PermissionCatalog.AllKeys,
                Note = "主账号角色，全部板块永远可见，不能改权限",
            },
            new PanelRole
            {
                Name = "客服", IsSystem = true, Permissions = PermissionCatalog.SupportDefaults,
                Note = "查用量、看到期、回客户问题用；改配置和看代理日志不进",
            });
        await db.SaveChangesAsync(ct);
    }
}
