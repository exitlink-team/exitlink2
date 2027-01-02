using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ExitLink.Application.Common;
using ExitLink.Application.Data;
using ExitLink.Application.IpPool;
using ExitLink.Application.LinkBuilders;
using ExitLink.Application.Settings;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Web.Services;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class GlobalProtocolTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_RejectsOldDatabaseBeforeMigration(bool hasHistory)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE IpEntry (Ip TEXT NOT NULL);", ct);
        if (hasHistory)
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE __EFMigrationsHistory (MigrationId TEXT PRIMARY KEY, ProductVersion TEXT NOT NULL);
                INSERT INTO __EFMigrationsHistory VALUES ('20260101000000_InitialCreate','10.0.0');
                """, ct);
        }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.EnsureCompatibleDatabaseAsync(ct));
        Assert.Contains("数据库与 ExitLink 不兼容", error.Message);
        Assert.Equal(1, await db.Database.ExecuteSqlRawAsync("INSERT INTO IpEntry VALUES ('203.0.113.1');", ct));
    }

    [Fact]
    public async Task Migrations_AreCompleteAndEnforceUniqueUuid()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await OpenDatabaseAsync(ct);
        Assert.Equal(db.Database.GetMigrations(), await db.Database.GetAppliedMigrationsAsync(ct));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(ct));
        Assert.False(db.Database.HasPendingModelChanges());
        var id = await Entries(db).CreateAsync(new("", 0, "", "", null, OutboundMode.LocalDirect), ct);
        var uuid = await db.IpEntries.Where(e => e.Id == id).Select(e => e.Uuid).SingleAsync(ct);
        db.IpEntries.Add(new IpEntry { Uuid = uuid });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(ct));
        Assert.Equal(2067, Assert.IsType<SqliteException>(error.InnerException).SqliteExtendedErrorCode);
    }

    [Fact]
    public async Task AccountOwnership_MigrationPreservesExistingEntriesAsUnknown()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.MigrateAsync("20261220170547_InitialCreate", ct);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO IpEntry (Address, Port, SocksUser, SocksPass, OutboundMode, Uuid, InboundPassword,
                                 Status, AppliedState, FailureCount, Remark, CreatedAt, UpdatedAt)
            VALUES ('edge.example.org', 1080, 'alice', 'test', 0, 'existing', '',
                    0, 'NotApplied', 0, 'original', CURRENT_TIMESTAMP, CURRENT_TIMESTAMP);
            """, ct);

        await db.EnsureCompatibleDatabaseAsync(ct);
        await db.Database.MigrateAsync(ct);

        var entry = await db.IpEntries.AsNoTracking().SingleAsync(ct);
        Assert.Equal(AccountOwnership.Unknown, entry.AccountOwnership);
        Assert.Equal(("existing", "alice", "original"), (entry.Uuid, entry.SocksUser, entry.Remark));
    }

    [Theory]
    [InlineData(AccountOwnership.Owned, "other.example.org", 1080, "alice", "test")]
    [InlineData(AccountOwnership.External, "edge.example.org", 1081, "alice", "test")]
    [InlineData(AccountOwnership.Owned, "edge.example.org", 1080, "bob", "test")]
    [InlineData(AccountOwnership.External, "edge.example.org", 1080, "alice", "changed")]
    public async Task AccountOwnership_PersistsUntilUpstreamChanges(AccountOwnership ownership,
        string host, int port, string user, string password)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await OpenDatabaseAsync(ct);
        var service = Entries(db);
        await service.QuickImportAsync(new("edge.example.org 1080 alice test"), ct);
        var entry = await db.IpEntries.SingleAsync(ct);
        Assert.Equal(AccountOwnership.Unknown, entry.AccountOwnership);
        entry.AccountOwnership = ownership;
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        await service.UpdateAsync(new(entry.Id, "EDGE.example.org", 1080, "alice", "test", "renamed"), ct);
        Assert.Equal(ownership, await db.IpEntries.Select(e => e.AccountOwnership).SingleAsync(ct));
        await service.UpdateAsync(new(entry.Id, host, port, user, password, "renamed"), ct);
        Assert.Equal(AccountOwnership.Unknown, await db.IpEntries.Select(e => e.AccountOwnership).SingleAsync(ct));
    }

    [Fact]
    public async Task GlobalToggle_AppliesToExistingDirectNode_WithoutChangingCredentials()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await OpenDatabaseAsync(ct);
        var settings = new GatewayConfigService(db, new TestConfigManager(), null!);
        var dto = await settings.GetAsync(ct);
        await settings.UpdateAsync(dto with { PublicHost = "proxy.example.org", VmessEnabled = false, SocksEnabled = false }, ct);
        var service = Entries(db);
        var id = await service.CreateAsync(new("", 0, "", "", null, OutboundMode.LocalDirect), ct);
        Assert.Equal(3, await db.IpEntryProtocols.CountAsync(ct));
        Assert.StartsWith("vless://", Assert.Single(await service.BuildLinksAsync(id, ct)));
        var entry = await db.IpEntries.AsNoTracking().SingleAsync(ct);
        Assert.Equal(32, entry.InboundPassword.Length);
        await settings.UpdateAsync((await settings.GetAsync(ct)) with { VlessEnabled = false, SocksEnabled = true }, ct);
        var share = await service.BuildLinkShareInfoAsync(id, ct);
        var link = Assert.Single(share.Links).Value;
        var credentials = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{share.Uuid}:{entry.InboundPassword}"));
        Assert.StartsWith($"socks://{credentials}@proxy.example.org:5001#", link);
        Assert.Equal([ProtocolCode.Socks], (await service.GetAsync(id, ct))!.Protocols);
        await settings.UpdateAsync((await settings.GetAsync(ct)) with { VmessEnabled = true }, ct);
        Assert.Contains(await service.BuildLinksAsync(id, ct), l => l.StartsWith("vmess://"));
    }

    [Fact]
    public async Task InvalidProtocolSelection_DoesNotMutateSettings()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await OpenDatabaseAsync(ct);
        var settings = new GatewayConfigService(db, new TestConfigManager(), null!);
        var dto = await settings.GetAsync(ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.UpdateAsync(dto with
            { VlessEnabled = false, VmessEnabled = false, SocksEnabled = false }, ct));
        var root = System.Text.Json.Nodes.JsonNode.Parse(dto.BootstrapTemplate)!;
        root["inbounds"]!.AsArray().Single(n => n!["protocol"]!.GetValue<string>() == "vmess")!["port"] = "440-445";
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.UpdateAsync(dto with
            { BootstrapTemplate = root.ToJsonString(), PublicHost = "changed.example.org" }, ct));
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(dto, await settings.GetAsync(ct));
    }

    [Fact]
    public async Task Import_HandlesDomainsIpv6AndEscapedCredentials_AndDoesNotReplaceExistingNodes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await OpenDatabaseAsync(ct);
        var service = Entries(db);
        var result = await service.QuickImportAsync(new("""
            EDGE.example.org 1080 alice secret
            edge.example.org:1081:bob:test:pass
            socks5://a%40b:p%3Ass@[2001:db8::1]:1080
            edge.example.org:1080:alice:replacement
            bad/host 1080 user pass
            """), ct);
        Assert.Equal(3, result.Created);
        Assert.Equal([true, true, true, false, false], result.Rows.Select(r => r.Success));
        var entries = await db.IpEntries.AsNoTracking().Include(e => e.Protocols).OrderBy(e => e.Id).ToListAsync(ct);
        Assert.All(entries, e => Assert.Equal(3, e.Protocols.Count));
        Assert.All(entries, e => Assert.Empty(e.InboundPassword));
        Assert.Equal("edge.example.org", entries[0].Address);
        Assert.Equal("test:pass", entries[1].SocksPass);
        Assert.Equal("2001:db8::1", entries[2].Address);
        Assert.Equal("a@b", entries[2].SocksUser);
        Assert.Equal("p:ss", entries[2].SocksPass);
        Assert.Equal(0, (await service.QuickImportAsync(new("edge.example.org 1080 alice new"), ct)).Created);
        Assert.Equal(entries[0].Uuid, (await db.IpEntries.AsNoTracking().SingleAsync(e => e.SocksUser == "alice", ct)).Uuid);
    }

    [Fact]
    public async Task Import_SocksUrls_SaveOptionalRemarksAndKeepExistingCredentials()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await OpenDatabaseAsync(ct);
        var result = await Entries(db).QuickImportAsync(new("""
            socks://demo:example@192.0.2.13:5001#US-192.0.2.13
            socks5://a%40b:p%23ss%3A1@edge.example.org:1080#%E9%A6%99%E6%B8%AF%20A%231
            SOCKS://bob:test@[2001:db8::5]:2080
            socks5://demo:changed@192.0.2.13:5001#duplicate
            socks://bad:secret@edge.example.org:1080/path#invalid
            socks://eve:secret@edge.example.org:1080#bad%0Aline
            """), ct);
        Assert.Equal(3, result.Created);
        Assert.Equal([true, true, true, false, false, false], result.Rows.Select(r => r.Success));
        Assert.Equal(["US-192.0.2.13", "香港 A#1", null, "duplicate", null, null], result.Rows.Select(r => r.Remark));
        Assert.All(result.Rows.Where(r => !r.Success), r => Assert.DoesNotContain("secret", r.Error));
        var entries = await db.IpEntries.AsNoTracking().OrderBy(e => e.Id).ToListAsync(ct);
        Assert.Equal(3, entries.Count);
        Assert.Equal(("192.0.2.13", 5001, "demo", "example", "US-192.0.2.13"),
            (entries[0].Address, entries[0].Port, entries[0].SocksUser, entries[0].SocksPass, entries[0].Remark));
        Assert.Equal(("a@b", "p#ss:1", "香港 A#1"), (entries[1].SocksUser, entries[1].SocksPass, entries[1].Remark));
        Assert.Null(entries[2].Remark);
    }

    [Fact]
    public async Task Socks_LinkReflectsCredentialChanges_UuidRemainsStable()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await OpenDatabaseAsync(ct);
        var service = Entries(db);
        var gateway = await db.GatewayConfigs.SingleAsync(ct);
        gateway.PublicHost = "proxy.example.org";
        var id = await service.CreateAsync(new("upstream.example.org", 1080, "alice", "first", null), ct);
        var before = await service.BuildLinkShareInfoAsync(id, ct);
        Assert.Equal("alice:first", SocksCredentials(before));
        await service.UpdateAsync(new(id, "new.example.org", 2080, "new-user", "second:pwd", null), ct);
        var after = await service.BuildLinkShareInfoAsync(id, ct);
        Assert.Equal("new-user:second:pwd", SocksCredentials(after));
        Assert.Equal(before.Uuid, after.Uuid);
        Assert.DoesNotContain("upstream.example.org", after.Links["SOCKS5"]);

        await service.UpdateAsync(new(id, "", 0, "", "", null, OutboundMode.LocalDirect), ct);
        var direct = await service.BuildLinkShareInfoAsync(id, ct);
        Assert.StartsWith(after.Uuid + ":", SocksCredentials(direct));
        Assert.NotEmpty((await db.IpEntries.SingleAsync(ct)).InboundPassword);

        static string SocksCredentials(IpEntryLinkShareInfo share)
        {
            var link = share.Links["SOCKS5"];
            Assert.Contains("@proxy.example.org:5001#", link);
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(link["socks://".Length..link.IndexOf('@')]));
        }
    }

    [Fact]
    public async Task Socks_RejectsAmbiguousRoutesOnlyWhenEnabled()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await OpenDatabaseAsync(ct);
        var settings = new GatewayConfigService(db, new TestConfigManager(), null!);
        var service = Entries(db);
        var first = await service.CreateAsync(new("edge.example.org", 1080, "alice", "one", null), ct);
        var other = new IpEntryCreateInput("other.example.org", 1081, "alice", "two", null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(other, ct));
        var imported = await service.QuickImportAsync(new("""
            edge2.example.org 1080 alice another
            edge3.example.org 1080 bob three
            edge4.example.org 1080 bob four
            """), ct);
        Assert.Equal([false, true, false], imported.Rows.Select(r => r.Success));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateAsync(
            new(first, "edge.example.org", 1080, "bob", "one", null), ct));
        Assert.False(db.ChangeTracker.HasChanges());
        await service.ChangeStatusAsync(first, EntryStatus.Disabled, ct);
        await service.CreateAsync(other, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ChangeStatusAsync(first, EntryStatus.Enabled, ct));
        var dto = await settings.GetAsync(ct);
        await settings.UpdateAsync(dto with { SocksEnabled = false }, ct);
        await service.ChangeStatusAsync(first, EntryStatus.Enabled, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.UpdateAsync(dto, ct));
        Assert.False((await settings.GetAsync(ct)).SocksEnabled);
    }

    [Fact]
    public void OnlineIps_CombineSocksAndUuidWithoutDoubleCounting()
    {
        var stats = new Dictionary<string, IReadOnlyList<string>>
        {
            ["uuid"] = ["192.0.2.1"], ["alice"] = ["192.0.2.1", "192.0.2.2"]
        };
        Assert.Equal(["192.0.2.1", "192.0.2.2"], OnlineSnapshotService.ResolveEntryOnlineIps(stats, "uuid", "alice"));
        Assert.Equal(["192.0.2.1"], OnlineSnapshotService.ResolveEntryOnlineIps(stats, "uuid", null));
    }

    [Fact]
    public async Task Settings_RestartsOnlyForStartupChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await OpenDatabaseAsync(ct);
        var manager = new TestConfigManager();
        var settings = new GatewayConfigService(db, manager, null!);
        var first = await settings.GetAsync(ct);
        await settings.UpdateAsync(first with { PublicHost = "new.example.org" }, ct);
        Assert.Equal(0, manager.Restarts);
        var dto = await settings.GetAsync(ct);
        await settings.UpdateAsync(dto with { VmessEnabled = false }, ct);
        await settings.UpdateAsync(await settings.GetAsync(ct), ct);
        Assert.Equal(1, manager.Restarts);
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.UpdateAsync(first, ct));
        var current = await settings.GetAsync(ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.UpdateAsync(current with
        {
            BootstrapTemplate = current.BootstrapTemplate.Replace("127.0.0.1", "0.0.0.0")
        }, ct));
        Assert.Equal(1, manager.Restarts);
    }

    private static IpEntryService Entries(AppDbContext db) => new(db, new EntryChangeChannel(),
        new LinkBuilderRegistry([new VlessLinkBuilder(), new VmessLinkBuilder(), new SocksLinkBuilder()]),
        null!, Options.Create(new IpEntryServiceOptions()));

    private static async Task<AppDbContext> OpenDatabaseAsync(CancellationToken ct)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(ct);
        await db.EnsureCompatibleDatabaseAsync(ct);
        await db.Database.MigrateAsync(ct);
        await db.EnsureCompatibleDatabaseAsync(ct);
        await SetupTests.InstallAllProtocolsAsync(db, ct);
        return db;
    }
}

internal sealed class TestConfigManager : ExitLink.Application.Abstractions.IXrayConfigManager
{
    public int Restarts { get; private set; }
    public async Task ApplyAsync(AppDbContext db, CancellationToken ct)
    {
        Restarts++;
        await db.SaveChangesAsync(ct);
    }
}
