using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ExitLink.Application.Data;
using ExitLink.Application.Ops;
using ExitLink.Application.Settings;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

/// <summary>节点运维页这轮打磨：行内编辑、到分钟的时间、CSV 的 BOM 与北京时间解析。</summary>
public sealed class OpsEntryEditingTests
{
    [Fact]
    public async Task UpdateEntry_ByRemarkOnly_KeepsUpstreamAndWritesOpsFields()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var ops = new OpsService(f.Db, null!, null!);

        var expiry = new DateTime(2027, 1, 31, 15, 59, 0, DateTimeKind.Utc); // 北京时间 23:59
        await ops.UpdateEntryAsync(new EntryOpsEdit(
            1, "客户A", TouchExpiry: true, ExpiresAtUtc: expiry,
            TouchQuota: true, QuotaBytes: 100L * 1024 * 1024 * 1024,
            AutoRemoveOnFailure: true), ct);

        var entry = await f.Db.IpEntries.AsNoTracking().SingleAsync(e => e.Id == 1, ct);
        Assert.Equal("客户A", entry.Remark);
        Assert.Equal(expiry, entry.ExpiresAt);
        Assert.Equal(100L * 1024 * 1024 * 1024, entry.QuotaBytes);
        Assert.True(entry.AutoRemoveOnFailure);
        // 只改备注：上游不动，也不会触发入站重建。
        Assert.Equal("203.0.113.9", entry.Address);
        Assert.Equal(1080, entry.Port);
    }

    [Fact]
    public async Task UpdateEntry_TouchExpiryWithNull_ClearsToLongTerm()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var ops = new OpsService(f.Db, null!, null!);

        await ops.UpdateEntryAsync(new EntryOpsEdit(1, TouchExpiry: true, ExpiresAtUtc: null), ct);

        Assert.Null((await f.Db.IpEntries.AsNoTracking().SingleAsync(e => e.Id == 1, ct)).ExpiresAt);
    }

    [Fact]
    public async Task SetEntryAutoRemove_PersistsFlag()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var ops = new OpsService(f.Db, null!, null!);

        await ops.SetEntryAutoRemoveAsync(1, true, ct);
        Assert.True((await f.Db.IpEntries.AsNoTracking().SingleAsync(e => e.Id == 1, ct)).AutoRemoveOnFailure);
    }

    [Fact]
    public async Task ExportCsv_HasUtf8Bom_AndPanelLocalTime()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        f.Db.EntryTrafficDailies.Add(new EntryTrafficDaily
        {
            IpEntryId = 1, Date = new DateOnly(2026, 12, 28), UplinkBytes = 1L << 30, DownlinkBytes = 1L << 30
        });
        await f.Db.SaveChangesAsync(ct);
        var ops = new OpsService(f.Db, null!, null!);

        var csv = await ops.ExportCsvAsync(ct);

        Assert.StartsWith("\uFEFFid,address,port,remark", csv);
        // 库里存 UTC 15:59，导出成北京时间 23:59，客户照着 CSV 改时间不会差 8 小时。
        Assert.Contains("2027-01-01 23:59", csv);
        Assert.Contains(",2,", csv); // 用量列：2 GB
    }

    [Fact]
    public async Task ImportCsv_ParsesMinutePrecisionAsBeijingTime()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var ops = new OpsService(f.Db, null!, null!);

        var result = await ops.ImportCsvAsync(
            "id,address,port,remark,status,expires_at,quota_gb\n1,203.0.113.9,1080,客户A,enabled,2027-02-28 23:59,50", ct);

        Assert.Equal(1, result.Updated);
        Assert.Empty(result.Errors);
        var entry = await f.Db.IpEntries.AsNoTracking().SingleAsync(e => e.Id == 1, ct);
        Assert.Equal(new DateTime(2027, 2, 28, 15, 59, 0, DateTimeKind.Utc), entry.ExpiresAt);
    }

    [Fact]
    public async Task ImportCsv_DateOnlyMeansBeijingMidnight()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var ops = new OpsService(f.Db, null!, null!);

        await ops.ImportCsvAsync(
            "id,address,port,remark,status,expires_at,quota_gb\n1,203.0.113.9,1080,客户A,disabled,2027-03-01,", ct);

        var entry = await f.Db.IpEntries.AsNoTracking().SingleAsync(e => e.Id == 1, ct);
        Assert.Equal(new DateTime(2027, 2, 28, 16, 0, 0, DateTimeKind.Utc), entry.ExpiresAt);
        Assert.Equal(EntryStatus.Disabled, entry.Status);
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
                PublicHost = "panel.example.com"
            });
            db.Protocols.Add(new Protocol
            {
                Code = ProtocolCode.Vless, DisplayName = "VLESS", InboundTag = "inbound-vless",
                InboundPort = 443, LinkTemplate = "vless://${uuid}@${host}:${port}#${remark}"
            });
            db.IpEntries.Add(new IpEntry
            {
                Id = 1,
                Uuid = "11111111111141118111111111111111",
                Address = "203.0.113.9",
                Port = 1080,
                SocksUser = "u1",
                SocksPass = "p1",
                OutboundMode = OutboundMode.Socks5Landing,
                Remark = null,
                ExpiresAt = new DateTime(2027, 1, 1, 15, 59, 0, DateTimeKind.Utc)
            });
            await db.SaveChangesAsync(ct);
            return new Fixture(connection, db);
        }

        public async ValueTask DisposeAsync()
        {
            await db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
