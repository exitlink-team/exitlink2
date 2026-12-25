using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Common;
using ExitLink.Application.Data;
using ExitLink.Application.IpPool;
using ExitLink.Application.LinkBuilders;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

/// <summary>
/// 编辑出口不换 UUID，VLESS / VMess 的旧链接继续可用。
/// </summary>
public sealed class ClientUuidTests
{
    private const string OldUuid = "0f8e3c1a5b7d4e2f9a6c8b0d1e3f5a7c";

    [Fact]
    public async Task Update_OutboundChange_KeepsUuid_AndStillReapplies()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(ct);
        var entryId = await database.AddEntryAsync(EntryStatus.Enabled, ct);
        var changes = new EntryChangeChannel();
        await using var db = database.NewContext();
        var service = CreateService(db, changes);

        // 出口地址、端口、SOCKS 账号密码全部改掉。
        await service.UpdateAsync(
            new IpEntryUpdateInput(
                entryId,
                "203.0.113.99",
                2080,
                "new-user",
                "new-pass",
                "remark"),
            ct);

        var entry = await database.Db.IpEntries.AsNoTracking().SingleAsync(e => e.Id == entryId, ct);
        Assert.Equal(OldUuid, entry.Uuid);
        Assert.Empty(entry.InboundPassword);
        Assert.Equal("203.0.113.99", entry.Address);
        Assert.Equal(2080, entry.Port);

        // 出口变了照样先停用再下发，Xray 才会换到新出口。
        var queued = await DrainAsync(changes, ct);
        Assert.Equal(new[] { EntryChangeKind.Disable, EntryChangeKind.Apply }, queued.Select(c => c.Kind));
    }

    private static IpEntryService CreateService(
        AppDbContext db,
        EntryChangeChannel changes)
        => new(
            db,
            changes,
            new LinkBuilderRegistry([]),
            null!,
            Options.Create(new IpEntryServiceOptions()));

    /// <summary>取出已排队的变更；队列为空时等一小会儿后返回空。</summary>
    private static async Task<IReadOnlyList<EntryChange>> DrainAsync(EntryChangeChannel channel, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));
        try
        {
            return await channel.ReadBatchAsync(64, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return [];
        }
    }

    private sealed class TestDatabase(
        SqliteConnection connection,
        AppDbContext db,
        DbContextOptions<AppDbContext> options) : IAsyncDisposable
    {
        public AppDbContext Db { get; } = db;

        public AppDbContext NewContext() => new(options);

        public static async Task<TestDatabase> CreateAsync(CancellationToken ct)
        {
            var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
            await connection.OpenAsync(ct);
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection)
                .Options;
            var db = new AppDbContext(options);
            await db.Database.EnsureCreatedAsync(ct);

            db.GatewayConfigs.Add(new GatewayConfig { Id = 1, PublicHost = "gw.example.test" });
            db.Protocols.Add(new Protocol
            {
                Code = ProtocolCode.Vless,
                DisplayName = "VLESS",
                InboundTag = "inbound-vless",
                InboundPort = 443,
                LinkTemplate = "vless://${uuid}@${host}:${port}"
            });
            await db.SaveChangesAsync(ct);
            return new TestDatabase(connection, db, options);
        }

        public async Task<long> AddEntryAsync(EntryStatus status, CancellationToken ct)
        {
            var vless = await Db.Protocols.SingleAsync(p => p.Code == ProtocolCode.Vless, ct);
            var entry = new IpEntry
            {
                Address = "203.0.113.10",
                Port = 1080,
                SocksUser = "old-user",
                SocksPass = "old-pass",
                Uuid = OldUuid,
                InboundPassword = "inbound-password",
                Status = status,
                AppliedState = ApplyState.Applied,
                Remark = "remark"
            };
            entry.Protocols.Add(new IpEntryProtocol
            {
                Protocol = vless,
                AppliedState = ApplyState.Applied
            });
            Db.IpEntries.Add(entry);
            await Db.SaveChangesAsync(ct);
            return entry.Id;
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
