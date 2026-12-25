using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Common;
using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Infrastructure.Xray;
using ExitLink.Web.Workers;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class ReconcileWorkerTests
{
    [Fact]
    public async Task ReconcileOnceAsync_FullSnapshot_MarksEnabledEntriesAppliedOnStartupAndAfterXrayRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        await using (var db = new AppDbContext(options))
        {
            await db.Database.EnsureCreatedAsync(ct);
            db.IpEntries.Add(new IpEntry
            {
                Id = 42,
                Address = "203.0.113.42",
                Port = 1080,
                Uuid = Guid.NewGuid().ToString("N"),
                AppliedState = ApplyState.NotApplied
            });
            await db.SaveChangesAsync(ct);
        }

        var worker = new ReconcileWorker(
            null!, // ReconcileOnceAsync 不启动进程
            new TestDbContextFactory(options),
            new TestXrayController(new XrayProbeResult(true, 5_000), new XrayProbeResult(true, 30)),
            new EntryChangeChannel(),
            Options.Create(new XrayOptions()),
            NullLogger<ReconcileWorker>.Instance);

        // .NET 刚启动：完整启动快照已经包含所有启用节点，直接记为已应用，不再逐条 gRPC 重放。
        await worker.ReconcileOnceAsync(ct);
        Assert.Equal(ApplyState.Applied, await ReadAppliedStateAsync(options, 42, ct));

        // uptime 回退说明 Xray 重启过，同样由启动快照承载运行态。
        await SetAppliedStateAsync(options, 42, ApplyState.NotApplied, ct);
        await worker.ReconcileOnceAsync(ct);
        Assert.Equal(ApplyState.Applied, await ReadAppliedStateAsync(options, 42, ct));
    }

    private static async Task<ApplyState> ReadAppliedStateAsync(DbContextOptions<AppDbContext> options, long id, CancellationToken ct)
    {
        await using var db = new AppDbContext(options);
        return await db.IpEntries.Where(e => e.Id == id).Select(e => e.AppliedState).SingleAsync(ct);
    }

    private static async Task SetAppliedStateAsync(DbContextOptions<AppDbContext> options, long id, ApplyState state, CancellationToken ct)
    {
        await using var db = new AppDbContext(options);
        await db.IpEntries.Where(e => e.Id == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.AppliedState, state), ct);
    }

    private sealed class TestDbContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CreateDbContext());
    }

    private sealed class TestXrayController(params XrayProbeResult[] probes) : IXrayController
    {
        private readonly Queue<XrayProbeResult> _probes = new(probes);

        public Task<XrayProbeResult> ProbeAsync(CancellationToken ct) => Task.FromResult(_probes.Dequeue());

        public Task ApplyEnableAsync(long ipEntryId, CancellationToken ct) => Task.CompletedTask;

        public Task ApplyEnableBatchAsync(IReadOnlyCollection<long> ipEntryIds, CancellationToken ct) => Task.CompletedTask;

        public Task ApplyDisableAsync(long ipEntryId, CancellationToken ct) => Task.CompletedTask;

        public Task ApplyDisableBatchAsync(IReadOnlyCollection<long> ipEntryIds, CancellationToken ct) => Task.CompletedTask;

        public Task ApplyDisableBatchAsync(IReadOnlyCollection<EntryChange> changes, CancellationToken ct) => Task.CompletedTask;

        public Task ApplySocksInboundAccountsAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
