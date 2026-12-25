using Microsoft.AspNetCore.Identity;
using ExitLink.Application.Abstractions;
using ExitLink.Domain.Entities;

namespace ExitLink.Infrastructure.Identity;

public sealed class PasswordHasherService(IPasswordHasher<SystemUser> inner) : IPasswordHasherService
{
    public string Hash(SystemUser u, string password) => inner.HashPassword(u, password);

    public bool Verify(SystemUser u, string hashed, string supplied)
    {
        var r = inner.VerifyHashedPassword(u, hashed, supplied);
        return r == PasswordVerificationResult.Success || r == PasswordVerificationResult.SuccessRehashNeeded;
    }
}
