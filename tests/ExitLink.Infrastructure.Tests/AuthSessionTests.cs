using System.Security.Claims;
using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using ExitLink.Infrastructure.Identity;
using ExitLink.Web.Endpoints;
using ExitLink.Web.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class AuthSessionTests
{
    [Fact]
    public async Task PasswordReset_RejectsOldCookiesAndSignsOutOpenPages()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var factory = new TestFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync(ct);
        var hasher = new PasswordHasherService(new PasswordHasher<SystemUser>());
        var user = new SystemUser { Username = "admin" };
        user.PasswordHash = hasher.Hash(user, "first-password");
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);

        using var openPages = new PasswordStampRevalidator(NullLoggerFactory.Instance, factory);
        var session = AuthEndpoints.CreatePrincipal(user);
        Assert.True(await AuthEndpoints.HasCurrentPasswordStampAsync(session, db, ct));
        Assert.True(await openPages.IsCurrentAsync(session));

        // 与 reset-password 命令相同，只替换密码哈希。
        user.PasswordHash = hasher.Hash(user, "second-password");
        await db.SaveChangesAsync(ct);
        Assert.False(await AuthEndpoints.HasCurrentPasswordStampAsync(session, db, ct));
        Assert.False(await openPages.IsCurrentAsync(session));
        Assert.True(await openPages.IsCurrentAsync(AuthEndpoints.CreatePrincipal(user)));
        Assert.False(await openPages.IsCurrentAsync(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    private sealed class TestFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }
}
