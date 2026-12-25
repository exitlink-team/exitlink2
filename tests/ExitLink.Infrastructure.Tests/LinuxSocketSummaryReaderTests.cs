using ExitLink.Infrastructure.Xray;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class LinuxSocketSummaryReaderTests
{
    [Fact]
    public void Parse_UsesCurrEstabAndAddsIpv4AndIpv6UdpSockets()
    {
        const string snmp = """
            Ip: Forwarding DefaultTTL InReceives
            Ip: 1 64 10
            Tcp: RtoAlgorithm RtoMin RtoMax MaxConn ActiveOpens PassiveOpens AttemptFails EstabResets CurrEstab
            Tcp: 1 200 120000 -1 100 200 3 4 72974
            """;
        const string sockstat = """
            sockets: used 83853
            TCP: inuse 37921 orphan 3182 tw 13635 alloc 79014 mem 20945
            UDP: inuse 84 mem 500
            """;
        const string sockstat6 = """
            TCP6: inuse 40898
            UDP6: inuse 4774
            """;

        var result = LinuxSocketSummaryReader.Parse(snmp, sockstat, sockstat6);

        Assert.Equal(72974, result.TcpCurrentEstablished);
        Assert.Equal(37921 + 40898, result.TcpSocketsInUse);
        Assert.Equal(84 + 4774, result.UdpSocketsInUse);
    }

    [Fact]
    public void Parse_MissingOrMalformedValues_DefaultsToZero()
    {
        var result = LinuxSocketSummaryReader.Parse(
            "Tcp: CurrEstab\nTcp: not-a-number\n",
            "TCP: inuse broken\nUDP: mem 1\n",
            "unrelated\n");

        Assert.Equal(0, result.TcpCurrentEstablished);
        Assert.Equal(0, result.TcpSocketsInUse);
        Assert.Equal(0, result.UdpSocketsInUse);
    }

    [Fact]
    public void Parse_ClampsOversizedAndNegativeCounts()
    {
        var result = LinuxSocketSummaryReader.Parse(
            "Tcp: CurrEstab\nTcp: 999999999999\n",
            "TCP: inuse -1\nUDP: inuse 999999999999\n",
            string.Empty);

        Assert.Equal(int.MaxValue, result.TcpCurrentEstablished);
        Assert.Equal(0, result.TcpSocketsInUse);
        Assert.Equal(int.MaxValue, result.UdpSocketsInUse);
    }
}
