using ExitLink.Application.Abstractions;
using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Infrastructure.Xray;
using ExitLink.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class MonitoringTests
{
    private static readonly DateTimeOffset Start = new(DateTime.Today.AddHours(12));
    private static readonly DateOnly Today = DateOnly.FromDateTime(Start.LocalDateTime);

    private static XrayTrafficSnapshot Sample(DateTimeOffset at, long up, long down, uint uptime = 100)
        => XrayTrafficSnapshot.Empty with
        {
            Available = true, SampledAt = at, XrayUptimeSeconds = uptime,
            Entries = new Dictionary<long, XrayTrafficTotals> { [1] = new(up, down, at) }
        };

    [Fact]
    public void Daily_usage_counts_deltas_once_and_survives_counter_resets()
    {
        var history = new TrafficHistory();
        history.Record(Sample(Start.AddDays(-1), 100, 200));
        history.Record(Sample(Start, 130, 250));
        history.Record(Sample(Start, 130, 250));
        history.Record(Sample(Start.AddSeconds(1), 140, 280) with { Available = false });
        history.Record(Sample(Start.AddSeconds(2), 160, 5));
        history.Record(Sample(Start.AddSeconds(3), 180, 6, 1));
        history.ResetBaseline();
        history.Record(Sample(Start.AddSeconds(4), 200, 8));
        var today = Assert.Single(history.Read(Today, Today));
        Assert.Equal(440, today.UplinkBytes);
        Assert.Equal(69, today.DownlinkBytes);
        Assert.Equal(100, Assert.Single(history.Read(Today.AddDays(-1), Today.AddDays(-1))).UplinkBytes);
    }

    [Fact]
    public void Daily_usage_preserves_only_last_14_days_without_inventing_empty_days()
    {
        var history = new TrafficHistory();
        history.Record(Sample(Start.AddDays(-14), 100, 200));
        history.Record(Sample(Start.AddDays(-13), 120, 210));
        history.Record(Sample(Start, 120, 210));
        var row = Assert.Single(history.Read(Today.AddDays(-30), Today));
        Assert.Equal(Today.AddDays(-13), row.Date);
        Assert.Equal(20, row.UplinkBytes);
        Assert.Empty(history.Read(Today, Today));
    }

    [Fact]
    public void Summary_filters_before_aggregation_and_limits_only_the_table()
    {
        DailyUsage[] data = [new(Today, 1, 2, 5, Start), new(Today, 2, 8, 1, Start), new(Today.AddDays(-1), 1, 1, 4, Start.AddDays(-1))];
        var nodes = new Dictionary<long, MonitoredNode> { [1] = new(1, "a", "东区", "alice"), [2] = new(2, "b", null, "bob") };
        var query = new TrafficOverviewQuery(Today.AddDays(-1), Today, null, 1, TrafficSortField.Uplink, true);
        var view = MonitoringService.Summarize(data, nodes, query);
        Assert.Equal(21, view.Summary.TotalBytes);
        Assert.Equal(2, view.Summary.NodeCount);
        Assert.Equal("b", Assert.Single(view.Entries).Endpoint);
        var filtered = MonitoringService.Summarize(data, nodes, query with { Search = "东区" });
        Assert.Equal(12, filtered.Summary.TotalBytes);
        Assert.Equal(2, filtered.Daily.Length);
        var empty = MonitoringService.Summarize(data, nodes, query with { Search = "missing" });
        Assert.Null(empty.Summary.LastUpdatedAt);
        Assert.Empty(empty.Daily);
    }

    [Fact]
    public async Task Online_page_groups_source_ips_across_nodes_and_ignores_deleted_nodes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var factory = new TestFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync(ct);
        db.IpEntries.AddRange(new IpEntry { Id = 1, Uuid = Guid.NewGuid().ToString(), OutboundMode = OutboundMode.LocalDirect },
            new IpEntry { Id = 2, Uuid = Guid.NewGuid().ToString(), Address = "test.example.org", Port = 1080, SocksUser = "qa" });
        await db.SaveChangesAsync(ct);
        var service = new MonitoringService(factory, new TrafficHistory());
        var snapshot = new OnlineCountSnapshot(new Dictionary<long, OnlineCountEntry>
        {
            [1] = new(1, ["2001:db8::a"]), [2] = new(2, ["2001:db8::A"]), [3] = new(3, ["192.0.2.1"])
        }, 3, Start, true);
        var row = Assert.Single(await service.GetConnectionsAsync(snapshot, ct));
        Assert.Equal(["本机直出", "test.example.org:1080"], row.Nodes.Select(n => n.Endpoint));
    }

    [Fact]
    public async Task Dashboard_reads_host_stats_without_starting_another_process()
    {
        var source = new StatsSource();
        var stats = await new RuntimeDashboardStatsService(source, source, NullLogger<RuntimeDashboardStatsService>.Instance)
            .GetAsync(TestContext.Current.CancellationToken);
        Assert.True(stats.KernelReachable);
        Assert.Equal(10, stats.BusinessUplinkBytes);
        Assert.Equal("192.0.2.1", Assert.Single(stats.IpAddresses));
        Assert.True(stats.CpuCores > 0);
        Assert.InRange(stats.MemoryUsedBytes, 0, stats.MemoryTotalBytes);
        Assert.InRange(stats.StorageUsedBytes, 0, stats.StorageTotalBytes);
    }

    private sealed class StatsSource : IXrayTrafficSnapshotProvider, IPublicAddressResolver
    {
        public XrayTrafficSnapshot Current => Sample(Start, 10, 5) with { TotalUplinkBytes = 10, TotalDownlinkBytes = 5 };
        public Task<IReadOnlyList<string>> GetIpAddressesAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>(["192.0.2.1"]);
    }

    private sealed class TestFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }
}
