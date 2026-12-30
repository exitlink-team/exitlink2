using ExitLink.Application.Data;
using ExitLink.Application.Ops;
using ExitLink.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

/// <summary>站内通知：写入、未读计数、标记已读、过期清理。巡检开关默认值也在这里锁一下。</summary>
public sealed class PanelNoticeTests
{
    [Fact]
    public void PatrolEnabled_DefaultsToOn()
    {
        Assert.True(new GatewayConfig().PatrolEnabled);
    }

    [Fact]
    public async Task Add_List_Count_MarkRead()
    {
        await using var fx = await Fixture.CreateAsync();
        var svc = new PanelNotificationService(fx.Db);

        await svc.AddAsync("entry-unhealthy", "Warning", "上游异常", "节点 A 连续 3 次失败", 7);
        await svc.AddAsync("entry-expiring", "Info", "节点快到期", "还有 1 天", 8);

        var list = await svc.ListAsync(10);
        Assert.Equal(2, list.Count);
        Assert.Equal("节点快到期", list[0].Title); // 新的在上面
        Assert.Equal("info", list[0].Level);
        Assert.Equal(2, await svc.UnreadCountAsync());

        await svc.MarkReadAsync(list[0].Id);
        Assert.Equal(1, await svc.UnreadCountAsync());

        var unread = await svc.ListAsync(10, unreadOnly: true);
        Assert.Single(unread);
        Assert.Equal("上游异常", unread[0].Title);

        await svc.MarkAllReadAsync();
        Assert.Equal(0, await svc.UnreadCountAsync());
    }

    [Fact]
    public async Task Purge_RemovesOnlyOldRows()
    {
        await using var fx = await Fixture.CreateAsync();
        var svc = new PanelNotificationService(fx.Db);

        fx.Db.PanelNotifications.Add(new PanelNotification
        {
            Kind = "entry-unhealthy", Level = "warning", Title = "旧的", Message = "35 天前",
            CreatedAt = DateTime.UtcNow.AddDays(-35)
        });
        fx.Db.PanelNotifications.Add(new PanelNotification
        {
            Kind = "entry-unhealthy", Level = "warning", Title = "新的", Message = "刚才",
            CreatedAt = DateTime.UtcNow
        });
        await fx.Db.SaveChangesAsync();

        var removed = await svc.PurgeAsync(30);
        Assert.Equal(1, removed);
        var left = await svc.ListAsync(10);
        Assert.Single(left);
        Assert.Equal("新的", left[0].Title);
    }

    [Fact]
    public async Task Add_TrimsLongMessage()
    {
        await using var fx = await Fixture.CreateAsync();
        var svc = new PanelNotificationService(fx.Db);

        await svc.AddAsync("entry-removed", "Critical", "被摘除", new string('x', 2000));
        var list = await svc.ListAsync(5);
        Assert.Single(list);
        Assert.Equal(1000, list[0].Message.Length);
        Assert.Equal("critical", list[0].Level);
    }

    private sealed class Fixture(SqliteConnection connection, AppDbContext db) : IAsyncDisposable
    {
        public AppDbContext Db { get; } = db;

        public static async Task<Fixture> CreateAsync(CancellationToken ct = default)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync(ct);
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
            var db = new AppDbContext(options);
            await db.Database.EnsureCreatedAsync(ct);
            return new Fixture(connection, db);
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
