using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ExitLink.Application.Data;
using ExitLink.Application.Ops;
using ExitLink.Application.Settings;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Infrastructure.Xray;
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

    [Fact]
    public void OutboundMark_RateLimitedEntry_UsesPerNodeMark()
    {
        var mark = new OutboundMark(available: true);
        var entry = new IpEntry { Id = 42, Address = "203.0.113.9", RateLimitMbps = 20 };

        Assert.Equal(OutboundMark.RateLimitMark(42), mark.ForEntry(entry));
        Assert.Equal(0x02000000 | 42, OutboundMark.RateLimitMark(42));
        Assert.NotEqual(OutboundMark.RateLimitMark(42), OutboundMark.RateLimitMark(43));
    }

    [Fact]
    public async Task Trend_FillsMissingDaysWithZero()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        f.Db.EntryTrafficDailies.Add(new EntryTrafficDaily
        {
            IpEntryId = 1, Date = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8)).AddDays(-2),
            UplinkBytes = 1024, DownlinkBytes = 2048
        });
        await f.Db.SaveChangesAsync(ct);
        var ops = new OpsService(f.Db, null!, null!);

        var points = await ops.GetEntryTrendAsync(1, 7, ct);

        Assert.Equal(7, points.Count);
        Assert.Equal(1024, points[4].UpBytes);
        Assert.All(points.Where(p => p.Date != points[4].Date), p => Assert.Equal(0, p.UpBytes));
    }

    [Fact]
    public async Task Audit_RecordsAndListsNewestFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var ops = new OpsService(f.Db, null!, null!);

        await ops.RecordAuditAsync("admin", "entry.update", "entry", 1, "客户A", "到期 2027-02-01 23:59", ct);
        await ops.RecordAuditAsync("system", "entry.auto-delete", "entry", 2, "客户B", "宽限期到，自动删除", ct);

        var list = await ops.ListAuditAsync(10, null, ct);
        Assert.Equal(2, list.Count);
        Assert.Equal("system", list[0].Actor);
        Assert.Single(await ops.ListAuditAsync(10, "客户A", ct));
    }

    [Fact]
    public async Task SelfService_ReturnsNullWhenTokenDisabled()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        f.Db.Subscriptions.Add(new SubscriptionToken { Token = "tmptoken", Name = "客户A", Enabled = false });
        await f.Db.SaveChangesAsync(ct);
        var ops = new OpsService(f.Db, null!, null!);

        Assert.Null(await ops.GetSelfServiceAsync("tmptoken", ct));
    }

    [Fact]
    public async Task SelfService_ReportsUsageQuotaAndNodes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        f.Db.Subscriptions.Add(new SubscriptionToken { Token = "goodtoken", Name = "客户A", Enabled = true });
        f.Db.EntryTrafficDailies.Add(new EntryTrafficDaily
        {
            IpEntryId = 1, Date = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8)),
            UplinkBytes = 1L << 30, DownlinkBytes = 2L << 30
        });
        var entry = await f.Db.IpEntries.SingleAsync(e => e.Id == 1, ct);
        entry.QuotaBytes = 10L << 30;
        entry.Remark = "客户A-香港";
        await f.Db.SaveChangesAsync(ct);
        var ops = new OpsService(f.Db, null!, null!);

        var info = await ops.GetSelfServiceAsync("goodtoken", ct);

        Assert.NotNull(info);
        Assert.Equal("客户A", info!.Name);
        Assert.Equal(1, info.Nodes);
        Assert.Equal(3L << 30, info.UpBytes + info.DownBytes);
        Assert.Equal(10L << 30, info.QuotaBytes);
        Assert.Contains("客户A-香港", info.NodeAliases);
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
