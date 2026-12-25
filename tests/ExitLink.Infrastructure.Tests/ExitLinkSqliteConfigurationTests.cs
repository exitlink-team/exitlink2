using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ExitLink.Application.Common;
using ExitLink.Application.Data;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class ExitLinkSqliteConfigurationTests
{
    [Fact]
    public void Resolve_UsesWalCompatibleCacheAndSafeConnectionDefaults()
    {
        var resolved = ExitLinkSqliteConnectionString.Resolve(
            "Data Source=data/test.db;Cache=Shared;Foreign Keys=False;Default Timeout=1",
            Path.GetTempPath());

        var builder = new SqliteConnectionStringBuilder(resolved);

        Assert.Equal(SqliteCacheMode.Default, builder.Cache);
        Assert.Equal(true, builder.ForeignKeys);
        Assert.Equal(30, builder.DefaultTimeout);
        Assert.True(Path.IsPathRooted(builder.DataSource));
    }

    [Fact]
    public async Task ConnectionInterceptor_AppliesNormalSynchronousModeToEveryOpenedConnection()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new ExitLinkSqliteConnectionInterceptor())
            .Options;
        await using var db = new AppDbContext(options);

        await db.Database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA synchronous;";
        var value = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));

        Assert.Equal(1, value);
    }
}
