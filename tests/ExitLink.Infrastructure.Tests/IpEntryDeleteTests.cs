using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Common;
using ExitLink.Application.Data;
using ExitLink.Application.IpPool;
using ExitLink.Application.LinkBuilders;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Domain.ValueObjects;
using ExitLink.Web.Endpoints;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

/// <summary>
/// 删除只等数据库：删库提交后才把 Xray 清理排进下发队列，删除时不再同步调用 Xray。
/// 服务里的 IXrayController 一律传 null，删除路径上只要同步调用 Xray 就会抛异常。
/// </summary>
public sealed class IpEntryDeleteTests
{
    [Fact]
    public async Task DeleteMany_RemovesRows_AndQueuesCleanupForEnabledEntriesOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(ct);
        var mixedEntry = await database.AddEntryAsync("203.0.113.1", EntryStatus.Enabled, ct, ProtocolCode.Vless, ProtocolCode.Socks);
        var vlessEntry = await database.AddEntryAsync("203.0.113.2", EntryStatus.Enabled, ct, ProtocolCode.Vless);
        var disabledEntry = await database.AddEntryAsync("203.0.113.3", EntryStatus.Disabled, ct, ProtocolCode.Socks);
        var changes = new EntryChangeChannel();
        await using var db = database.NewContext();
        var service = CreateService(db, changes);

        var deleted = await service.DeleteManyAsync([mixedEntry.Id, vlessEntry.Id, disabledEntry.Id], ct);

        Assert.Equal(3, deleted);
        Assert.False(await database.Db.IpEntries.AnyAsync(ct));
        Assert.False(await database.Db.IpEntryProtocols.AnyAsync(ct));

        // 已停用的条目在 Xray 里没有东西，只删库。
        var queued = await DrainAsync(changes, ct);
        Assert.All(queued, c => Assert.Equal(EntryChangeKind.Disable, c.Kind));
        Assert.Equal(new[] { mixedEntry.Id, vlessEntry.Id }, queued.Select(c => c.IpEntryId).Order());

        // 删库后后台只能靠任务里带的入站用户删用户；SOCKS 入站账号靠整入站重建，不在这里删。
        var mixedRemoval = Assert.Single(queued.Single(c => c.IpEntryId == mixedEntry.Id).InboundUserRemovals ?? []);
        Assert.Equal("inbound-vless", mixedRemoval.InboundTag);
        Assert.Equal(new[] { StandardUuid.Parse(mixedEntry.Uuid).ToStandard() }, mixedRemoval.UserEmails);
        var vlessRemoval = Assert.Single(queued.Single(c => c.IpEntryId == vlessEntry.Id).InboundUserRemovals ?? []);
        Assert.Equal(new[] { StandardUuid.Parse(vlessEntry.Uuid).ToStandard() }, vlessRemoval.UserEmails);

    }

    [Fact]
    public async Task Delete_EnabledSocksEntry_QueuesCleanup_WithoutCallingXray()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(ct);
        var entry = await database.AddEntryAsync("203.0.113.1", EntryStatus.Enabled, ct, ProtocolCode.Vless, ProtocolCode.Socks);
        var changes = new EntryChangeChannel();
        await using var db = database.NewContext();
        var service = CreateService(db, changes);

        await service.DeleteAsync(entry.Id, ct);

        Assert.False(await database.Db.IpEntries.AnyAsync(ct));
        var change = Assert.Single(await DrainAsync(changes, ct));
        Assert.Equal(new EntryChange(entry.Id, EntryChangeKind.Disable), change with { InboundUserRemovals = null });
    }

    [Fact]
    public async Task DeleteMany_WhenDatabaseDeleteFails_QueuesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(ct);
        var entry = await database.AddEntryAsync("203.0.113.1", EntryStatus.Enabled, ct, ProtocolCode.Vless);
        var changes = new EntryChangeChannel();
        await using var db = database.NewContext(new FailingSaveChangesInterceptor());
        var service = CreateService(db, changes);

        await Assert.ThrowsAsync<DbUpdateException>(() => service.DeleteManyAsync([entry.Id], ct));

        // 库没删成就不能去删 Xray 里的用户和规则，否则节点在库里还是启用却连不上。
        Assert.True(await database.Db.IpEntries.AnyAsync(e => e.Id == entry.Id, ct));
        Assert.Empty(await DrainAsync(changes, ct));
    }

    [Fact]
    public async Task DeleteEndpoint_ByIdsAndIps_DeletesMatches_AndRetryReportsNotFound()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(ct);
        var sameIpA = await database.AddEntryAsync("203.0.113.1", EntryStatus.Enabled, ct, ProtocolCode.Vless);
        var sameIpB = await database.AddEntryAsync("203.0.113.1", EntryStatus.Disabled, ct, ProtocolCode.Vless);
        var byId = await database.AddEntryAsync("203.0.113.2", EntryStatus.Enabled, ct, ProtocolCode.Vless);
        var kept = await database.AddEntryAsync("203.0.113.9", EntryStatus.Enabled, ct, ProtocolCode.Vless);
        var changes = new EntryChangeChannel();
        await using var db = database.NewContext();
        var service = CreateService(db, changes);
        var request = new IpEntryEndpoints.DeleteIpEntriesRequest([byId.Id, 999_999], [" 203.0.113.1 ", "198.51.100.250", ""]);

        var first = Assert.IsType<Ok<IpEntryEndpoints.DeleteIpEntriesResponse>>(
            await IpEntryEndpoints.DeleteAsync(request, db, service, ct)).Value!;

        // 同一个 IP 的两条都删；找不到的 Id、IP 列出来，不算错误。
        Assert.Equal(3, first.Deleted);
        Assert.Equal(new[] { sameIpA.Id, sameIpB.Id, byId.Id }.Order(), first.DeletedIds);
        Assert.Equal(new long[] { 999_999 }, first.NotFoundIds);
        Assert.Equal(new[] { "198.51.100.250" }, first.NotFoundIps);
        Assert.Equal(new[] { kept.Id }, await database.Db.IpEntries.Select(e => e.Id).ToListAsync(ct));
        Assert.Equal(new[] { sameIpA.Id, byId.Id }, (await DrainAsync(changes, ct)).Select(c => c.IpEntryId).Order());

        // 重试是安全的：已经删掉的都报找不到。
        var retry = Assert.IsType<Ok<IpEntryEndpoints.DeleteIpEntriesResponse>>(
            await IpEntryEndpoints.DeleteAsync(request, db, service, ct)).Value!;
        Assert.Equal(0, retry.Deleted);
        Assert.Equal(new long[] { byId.Id, 999_999 }, retry.NotFoundIds);
        Assert.Equal(new[] { "203.0.113.1", "198.51.100.250" }, retry.NotFoundIps);
        Assert.Single(await database.Db.IpEntries.ToListAsync(ct));
    }

    [Fact]
    public async Task DeleteEndpoint_WithoutIdsOrIps_ReturnsBadRequest()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(ct);
        await using var db = database.NewContext();
        var service = CreateService(db, new EntryChangeChannel());

        var result = await IpEntryEndpoints.DeleteAsync(new IpEntryEndpoints.DeleteIpEntriesRequest([], ["  "]), db, service, ct);

        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }

    [Fact]
    public async Task DeleteEndpoint_IsPostOnly_AndRequiresAuthentication()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite("Data Source=:memory:"));
        builder.Services.AddScoped<IIpEntryService>(_ => throw new NotSupportedException());
        await using var app = builder.Build();

        app.MapIpEntryEndpoints();

        var endpoint = Assert.Single(((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>());
        Assert.Equal("/api/ip-entries/delete", endpoint.RoutePattern.RawText);
        Assert.Equal(new[] { "POST" }, endpoint.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods);
        // 只有一个管理员账号：登录即可调用，不再区分角色。
        Assert.NotNull(endpoint.Metadata.GetMetadata<IAuthorizeData>());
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

    private sealed class FailingSaveChangesInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
            => throw new DbUpdateException("模拟删库失败");
    }

    private sealed class TestDatabase(
        SqliteConnection connection,
        AppDbContext db,
        DbContextOptions<AppDbContext> options) : IAsyncDisposable
    {
        public AppDbContext Db { get; } = db;

        public AppDbContext NewContext(params IInterceptor[] interceptors)
            => new(new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(interceptors).Options);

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
            db.Protocols.AddRange(
                new Protocol
                {
                    Code = ProtocolCode.Vless,
                    DisplayName = "VLESS",
                    InboundTag = "inbound-vless",
                    InboundPort = 443,
                    LinkTemplate = "vless://${uuid}@${host}:${port}"
                },
                new Protocol
                {
                    Code = ProtocolCode.Socks,
                    DisplayName = "SOCKS5",
                    InboundTag = "inbound-socks",
                    InboundPort = 5001,
                    LinkTemplate = "socks://${user}:${pass}@${host}:${port}"
                });
            await db.SaveChangesAsync(ct);
            return new TestDatabase(connection, db, options);
        }

        public async Task<IpEntry> AddEntryAsync(
            string ip,
            EntryStatus status,
            CancellationToken ct,
            params ProtocolCode[] protocolCodes)
        {
            var entry = new IpEntry
            {
                Address = ip,
                Port = 1080,
                SocksUser = $"user-{Guid.NewGuid():N}",
                SocksPass = "pass",
                Uuid = StandardUuid.NewUuid().ToHex(),
                InboundPassword = "inbound-password",
                Status = status,
                AppliedState = status == EntryStatus.Enabled ? ApplyState.Applied : ApplyState.NotApplied
            };
            foreach (var code in protocolCodes)
            {
                entry.Protocols.Add(new IpEntryProtocol
                {
                    Protocol = await Db.Protocols.SingleAsync(p => p.Code == code, ct),
                    AppliedState = entry.AppliedState
                });
            }

            Db.IpEntries.Add(entry);
            await Db.SaveChangesAsync(ct);
            return entry;
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
