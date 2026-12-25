using ExitLink.Infrastructure.Xray;
using Xunit;
using Xray.App.Stats.Command;

namespace ExitLink.Infrastructure.Tests;

public sealed class XrayTrafficSnapshotTests
{
    private static readonly DateTimeOffset SampledAt = new(2026, 12, 19, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Create_SumsEveryProtocolOfAnEntry_AndIgnoresOtherCounters()
    {
        var snapshot = XrayTrafficSnapshotFactory.Create(
            [
                ("outbound>>>out_42_vless>>>traffic>>>uplink", 100),
                ("outbound>>>out_42_vless>>>traffic>>>downlink", 1000),
                ("outbound>>>out_42_socks>>>traffic>>>uplink", 5),
                ("outbound>>>out_42_vmess>>>traffic>>>downlink", 50),
                ("outbound>>>out_7_vless>>>traffic>>>downlink", 9),
                ("outbound>>>direct>>>traffic>>>uplink", 12345),
                ("inbound>>>inbound-vless>>>traffic>>>uplink", 777)
            ],
            new SysStatsResponse { Uptime = 60, Alloc = 2048, NumGoroutine = 12 },
            SampledAt);

        Assert.True(snapshot.Available);
        Assert.Equal(2, snapshot.Entries.Count);
        Assert.Equal(new XrayTrafficTotals(105, 1050, SampledAt), snapshot.Entries[42]);
        Assert.Equal(new XrayTrafficTotals(0, 9, SampledAt), snapshot.Entries[7]);
        Assert.Equal(105, snapshot.TotalUplinkBytes);
        Assert.Equal(1059, snapshot.TotalDownlinkBytes);
        Assert.True(snapshot.SystemStatsAvailable);
        Assert.Equal(60u, snapshot.XrayUptimeSeconds);
        Assert.Equal(2048ul, snapshot.XrayMemoryBytes);
        Assert.Equal(12u, snapshot.XrayThreadCount);
    }

    [Fact]
    public void Create_WithoutSystemStats_StillPublishesTraffic()
    {
        var snapshot = XrayTrafficSnapshotFactory.Create(
            [("outbound>>>out_1_vless>>>traffic>>>uplink", 3)],
            system: null,
            SampledAt);

        Assert.True(snapshot.Available);
        Assert.False(snapshot.SystemStatsAvailable);
        Assert.Null(snapshot.XrayUptimeSeconds);
        Assert.Equal(3, snapshot.Entries[1].UplinkBytes);
    }

    [Fact]
    public void Create_WithNoCounters_IsAvailableButEmpty()
    {
        var snapshot = XrayTrafficSnapshotFactory.Create([], system: null, SampledAt);

        Assert.True(snapshot.Available);
        Assert.Empty(snapshot.Entries);
        Assert.Equal(0, snapshot.TotalUplinkBytes);
    }

    [Theory]
    [InlineData("outbound>>>out_42_vless>>>traffic>>>uplink", 42, "vless", XrayTrafficDirection.Uplink)]
    [InlineData("outbound>>>out_3_socks>>>traffic>>>downlink", 3, "socks", XrayTrafficDirection.Downlink)]
    public void Parser_ReadsEntryProtocolAndDirection(string name, long entryId, string protocol, XrayTrafficDirection direction)
    {
        Assert.True(XrayTrafficStatParser.TryParseOutboundTrafficStat(name, out var stat));
        Assert.Equal(new XrayOutboundTrafficStat(entryId, protocol, direction), stat);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("outbound>>>direct>>>traffic>>>uplink")]
    [InlineData("outbound>>>out_0_vless>>>traffic>>>uplink")]
    [InlineData("outbound>>>out_abc_vless>>>traffic>>>uplink")]
    [InlineData("outbound>>>out_42_>>>traffic>>>uplink")]
    [InlineData("outbound>>>out_42_vless>>>traffic>>>sideways")]
    [InlineData("user>>>abc>>>online")]
    public void Parser_RejectsOtherNames(string? name)
        => Assert.False(XrayTrafficStatParser.TryParseOutboundTrafficStat(name, out _));
}
