using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using ExitLink.Application.Abstractions;
using ExitLink.Domain.Entities;
using ExitLink.Application.Data;

namespace ExitLink.Application.Users;

public sealed class AuthService(
    AppDbContext db,
    IPasswordHasher<SystemUser> hasher) : IAuthService
{
    public async Task<SystemUser?> AuthenticateAsync(string username, string password, CancellationToken ct)
    {
        var u = await db.Users.FirstOrDefaultAsync(x => x.Username == username, ct);
        if (u is null || !u.Enabled)
        {
            return null;
        }

        var result = hasher.VerifyHashedPassword(u, u.PasswordHash, password);
        if (result == PasswordVerificationResult.Failed)
        {
            return null;
        }

        if (result == PasswordVerificationResult.SuccessRehashNeeded)
        {
            u.PasswordHash = hasher.HashPassword(u, password);
        }

        u.LastLoginAt = DateTime.UtcNow;
        u.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return u;
    }
}
