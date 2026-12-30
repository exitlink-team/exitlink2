using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ExitLink.Application.Data;
using ExitLink.Application.Ops;
using ExitLink.Application.Settings;
using ExitLink.Domain.Entities;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

/// <summary>运维中心：开关改成即点即存后，必须真的落库、且不刷审计。</summary>
public sealed class OpsGatewayAutoSaveTests
{
    [Fact]
    public async Task QuietSave_PersistsSwitches_AndSkipsAudit()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var ops = new OpsService(f.Db, null!, null!);

        var before = await f.Db.AuditLogs.CountAsync(ct);
        var current = await ops.GetGatewayOpsAsync(ct);
        await ops.SaveGatewayOpsQuietAsync(current with
        {
            PatrolEnabled = false,
            PanelLanOnly = true,
            SinglePortEnabled = true
        }, ct);

        var saved = await ops.GetGatewayOpsAsync(ct);
        Assert.False(saved.PatrolEnabled);
        Assert.True(saved.PanelLanOnly);
        Assert.True(saved.SinglePortEnabled);
        Assert.Equal(before, await f.Db.AuditLogs.CountAsync(ct));
    }

    [Fact]
    public async Task ExplicitSave_StillWritesAudit()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var ops = new OpsService(f.Db, null!, null!);

        var before = await f.Db.AuditLogs.CountAsync(ct);
        var current = await ops.GetGatewayOpsAsync(ct);
        await ops.SaveGatewayOpsAsync(current with { PatrolEnabled = false }, ct);

        Assert.Equal(before + 1, await f.Db.AuditLogs.CountAsync(ct));
    }

    [Fact]
    public async Task PublicHost_CanBeCleared()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var ops = new OpsService(f.Db, null!, null!);

        var current = await ops.GetGatewayOpsAsync(ct);
        await ops.SaveGatewayOpsQuietAsync(current with { PublicHost = "example.com" }, ct);
        await ops.SaveGatewayOpsQuietAsync((await ops.GetGatewayOpsAsync(ct)) with { PublicHost = "" }, ct);

        Assert.True(string.IsNullOrWhiteSpace((await ops.GetGatewayOpsAsync(ct)).PublicHost));
    }

    private sealed class Fixture(SqliteConnection connection, AppDbContext db) : IAsyncDisposable
    {
        public AppDbContext Db { get; } = db;

        public static async Task<Fixture> CreateAsync(CancellationToken ct)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync(ct);
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
            var db = new AppDbContext(options);
            await db.Database.EnsureCreatedAsync(ct);
            db.GatewayConfigs.Add(new GatewayConfig
            {
                BootstrapTemplate = new DefaultBootstrapTemplateFile().Read(),
                RealityDest = "origin.example.test:443",
                RealityServerNames = "cover.example.test",
                RealityShortIds = "a1b2c3d4",
                RealityPrivateKey = "MFYwEAYHKoZIzj0CAQYFK4EEAAoDQgAE",
                PublicHost = "panel.example.com",
                PatrolEnabled = true
            });
            await db.SaveChangesAsync(ct);
            return new Fixture(connection, db);
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
