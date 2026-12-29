using ExitLink.Application.Abstractions;
using ExitLink.Application.Data;
using ExitLink.Application.Users;
using ExitLink.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Application.Security;

public sealed record UserRow(long Id, string Name, string Role, bool Enabled, string? Avatar, DateTime? LastLoginAt, bool Totp, bool IsMe, string Display = "", string? Scope = null)
{
    public int ScopeCount => string.IsNullOrWhiteSpace(Scope) ? 0 : Scope.Split(',', StringSplitOptions.RemoveEmptyEntries).Length;
}

/// <summary>「我的账号」页要显示的东西。</summary>
public sealed record MyProfile(long Id, string Username, string DisplayName, string Role, string? Avatar, DateTime? LastLoginAt, bool Totp);

public interface IUserAdminService
{
    Task<List<UserRow>> ListAsync(string? me, CancellationToken ct);
    Task CreateAsync(string name, string password, string role, CancellationToken ct);
    Task SetRoleAsync(long id, string role, string? me, CancellationToken ct);
    Task ResetPasswordAsync(long id, string password, CancellationToken ct);
    Task SetEnabledAsync(long id, bool enabled, CancellationToken ct);
    Task DeleteAsync(long id, string? me, CancellationToken ct);
    Task SaveAvatarAsync(string me, string? base64, CancellationToken ct);
    Task<string?> AvatarOfAsync(string name, CancellationToken ct);

    /// <summary>这个账号只能看哪些客户（null = 全部）。分销/客服子账号用。</summary>
    Task<IReadOnlyList<long>?> ScopeOfAsync(string? name, CancellationToken ct);

    /// <summary>设置客户范围；传空集合表示能看全部。</summary>
    Task SetScopeAsync(long id, IReadOnlyCollection<long> customerIds, CancellationToken ct);

    /// <summary>「我的账号」：读自己的资料。</summary>
    Task<MyProfile?> MyProfileAsync(string? me, CancellationToken ct);
    /// <summary>「我的账号」：改显示名与头像（只能改自己）。</summary>
    Task SaveMyProfileAsync(string? me, string? displayName, string? avatarBase64, CancellationToken ct);
    /// <summary>「我的账号」：自助改密码，必须验旧密码。</summary>
    Task ChangeMyPasswordAsync(string? me, string? oldPassword, string? newPassword, CancellationToken ct);
}

public sealed class UserAdminService(
    IDbContextFactory<AppDbContext> dbf,
    IPasswordHasherService hasher,
    AdminPasswordPolicy policy) : IUserAdminService
{
    public async Task<List<UserRow>> ListAsync(string? me, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.Users.OrderBy(u => u.Id)
            .Select(u => new UserRow(u.Id, u.Username, u.Role, u.Enabled, u.AvatarBase64, u.LastLoginAt, u.TotpEnabled, u.Username == me, u.DisplayName, u.ScopeCustomers))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<long>?> ScopeOfAsync(string? name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        await using var db = await dbf.CreateDbContextAsync(ct);
        var raw = await db.Users.Where(u => u.Username == name).Select(u => u.ScopeCustomers).FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => long.TryParse(x.Trim(), out var v) ? v : 0).Where(x => x > 0).ToArray();
    }

    public async Task SetScopeAsync(long id, IReadOnlyCollection<long> customerIds, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct) ?? throw new InvalidOperationException("账号不存在");
        user.ScopeCustomers = customerIds.Count == 0 ? null : string.Join(",", customerIds.Distinct().Take(200));
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task CreateAsync(string name, string password, string role, CancellationToken ct)
    {
        var clean = (name ?? string.Empty).Trim();
        if (clean.Length is 0 or > 64 || clean.Any(char.IsControl)) throw new InvalidOperationException("用户名写 1~64 个字");
        if (policy.Validate(password, password) is { } err) throw new InvalidOperationException(err);
        await using var db = await dbf.CreateDbContextAsync(ct);
        if (await db.Users.AnyAsync(u => u.Username == clean, ct)) throw new InvalidOperationException("这个用户名已经有了");
        if (!await db.Roles.AnyAsync(r => r.Name == role, ct)) role = PermissionCatalog.AdminRole;
        var user = new SystemUser { Username = clean, Role = role };
        user.PasswordHash = hasher.Hash(user, password);
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
    }

    public async Task SetRoleAsync(long id, string role, string? me, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct) ?? throw new InvalidOperationException("账号不存在");
        // 自己的角色不能自己改：既防手滑给自己提权，也防把自己锁在门外。
        if (!string.IsNullOrWhiteSpace(me) && string.Equals(user.Username, me, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能改自己的角色，让另一个管理员来改");
        if (!await db.Roles.AnyAsync(r => r.Name == role, ct)) throw new InvalidOperationException("没有这个角色");
        if (user.Username == "admin" && role != PermissionCatalog.AdminRole)
            throw new InvalidOperationException("初始 admin 账号必须保留管理员角色，另建一个账号给其他人");
        user.Role = role;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task ResetPasswordAsync(long id, string password, CancellationToken ct)
    {
        if (policy.Validate(password, password) is { } err) throw new InvalidOperationException(err);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct) ?? throw new InvalidOperationException("账号不存在");
        user.PasswordHash = hasher.Hash(user, password);
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task SetEnabledAsync(long id, bool enabled, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct) ?? throw new InvalidOperationException("账号不存在");
        if (user.Username == "admin" && !enabled) throw new InvalidOperationException("不能停用初始 admin 账号");
        user.Enabled = enabled;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(long id, string? me, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct) ?? throw new InvalidOperationException("账号不存在");
        if (user.Username == "admin" || user.Username == me) throw new InvalidOperationException("admin 和当前登录账号不能删");
        db.Users.Remove(user);
        await db.SaveChangesAsync(ct);
    }

    public async Task SaveAvatarAsync(string me, string? base64, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Username == me, ct) ?? throw new InvalidOperationException("账号不存在");
        user.AvatarBase64 = string.IsNullOrWhiteSpace(base64) ? null : base64;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task<MyProfile?> MyProfileAsync(string? me, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(me)) return null;
        await using var db = await dbf.CreateDbContextAsync(ct);
        var u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Username == me, ct);
        return u is null
            ? null
            : new MyProfile(u.Id, u.Username, u.DisplayName, u.Role, u.AvatarBase64, u.LastLoginAt, u.TotpEnabled);
    }

    public async Task SaveMyProfileAsync(string? me, string? displayName, string? avatarBase64, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(me)) throw new InvalidOperationException("没有登录");
        var name = (displayName ?? string.Empty).Trim();
        if (name.Length > 32) throw new InvalidOperationException("显示名最多 32 个字");
        await using var db = await dbf.CreateDbContextAsync(ct);
        var u = await db.Users.FirstOrDefaultAsync(x => x.Username == me, ct) ?? throw new InvalidOperationException("账号不存在");
        u.DisplayName = name;
        if (avatarBase64 is not null) u.AvatarBase64 = string.IsNullOrWhiteSpace(avatarBase64) ? null : avatarBase64;
        u.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task ChangeMyPasswordAsync(string? me, string? oldPassword, string? newPassword, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(me)) throw new InvalidOperationException("没有登录");
        if (policy.Validate(newPassword ?? "", newPassword ?? "") is { } err) throw new InvalidOperationException(err);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var u = await db.Users.FirstOrDefaultAsync(x => x.Username == me, ct) ?? throw new InvalidOperationException("账号不存在");
        var check = hasher.Verify(u, u.PasswordHash, oldPassword ?? "");
        if (!check) throw new InvalidOperationException("旧密码不对");
        if (string.Equals(oldPassword, newPassword, StringComparison.Ordinal)) throw new InvalidOperationException("新密码别和旧密码一样");
        u.PasswordHash = hasher.Hash(u, newPassword!);
        u.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task<string?> AvatarOfAsync(string name, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.Users.Where(u => u.Username == name).Select(u => u.AvatarBase64).FirstOrDefaultAsync(ct);
    }
}
