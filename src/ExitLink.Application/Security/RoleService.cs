using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Application.Security;

public sealed record RoleRow(long Id, string Name, bool IsSystem, List<string> Perms, int Users);

public interface IRoleService
{
    Task<List<RoleRow>> ListAsync(CancellationToken ct);
    Task SaveAsync(long? id, string name, IReadOnlyCollection<string> perms, CancellationToken ct);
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
            users.FirstOrDefault(u => u.Key == r.Name)?.N ?? 0)).ToList();
    }

    public async Task SaveAsync(long? id, string name, IReadOnlyCollection<string> perms, CancellationToken ct)
    {
        var clean = (name ?? string.Empty).Trim();
        if (clean.Length is 0 or > 32) throw new InvalidOperationException("角色名写 1~32 个字");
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
            role.Name = clean;
        }
        else
        {
            if (await db.Roles.AnyAsync(r => r.Name == clean, ct)) throw new InvalidOperationException("已经有一个同名角色");
            db.Roles.Add(new PanelRole { Name = clean, Permissions = csv });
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
        var user = string.IsNullOrWhiteSpace(username) ? null : await db.Users.FirstOrDefaultAsync(u => u.Username == username, ct);
        var roleName = user?.Role ?? PermissionCatalog.AdminRole;
        if (roleName.Equals(PermissionCatalog.AdminRole, StringComparison.OrdinalIgnoreCase))
            return (roleName, PermissionCatalog.Parse(PermissionCatalog.AllKeys));
        var role = await db.Roles.FirstOrDefaultAsync(r => r.Name == roleName, ct);
        return role is null
            ? (PermissionCatalog.AdminRole, PermissionCatalog.Parse(PermissionCatalog.AllKeys))
            : (roleName, PermissionCatalog.Parse(role.Permissions));
    }

    public async Task<List<string>> NamesAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        await EnsureDefaultsAsync(db, ct);
        return await db.Roles.OrderBy(r => r.Id).Select(r => r.Name).ToListAsync(ct);
    }

    public static async Task EnsureDefaultsAsync(AppDbContext db, CancellationToken ct)
    {
        if (await db.Roles.AnyAsync(ct)) return;
        db.Roles.AddRange(
            new PanelRole { Name = PermissionCatalog.AdminRole, IsSystem = true, Permissions = PermissionCatalog.AllKeys },
            new PanelRole { Name = "客服", IsSystem = true, Permissions = PermissionCatalog.SupportDefaults });
        await db.SaveChangesAsync(ct);
    }
}
