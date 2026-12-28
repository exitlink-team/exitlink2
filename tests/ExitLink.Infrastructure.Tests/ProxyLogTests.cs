using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ExitLink.Application.Data;
using ExitLink.Application.Proxy;
using ExitLink.Application.Settings;
using ExitLink.Domain.Entities;
using ExitLink.Infrastructure.Xray;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

/// <summary>代理日志：Xray 日志行解析 + 入库/筛选/清理。</summary>
public sealed class ProxyLogTests
{
    [Fact]
    public void AccessLine_WithTags_ResolvesNodeAndEndpoints()
    {
        var parsed = XrayLogParser.ParseAccess(
            "2026/12/28 13:00:01.123 from 203.0.113.50:54321 accepted tcp:www.youtube.com:443 [inbound-vless >> out_42_vless]");

        Assert.NotNull(parsed);
        Assert.Equal("tcp.accepted", parsed!.Category);
        Assert.Equal(42, parsed.EntryId);
        Assert.Equal("203.0.113.50", parsed.ClientIp);
        Assert.Equal(54321, parsed.ClientPort);
        Assert.Equal("www.youtube.com", parsed.TargetHost);
        Assert.Equal(443, parsed.TargetPort);
        Assert.Equal("inbound-vless", parsed.InboundTag);
        Assert.Equal("out_42_vless", parsed.OutboundTag);
    }

    [Fact]
    public void AccessLine_Rejected_ClassifiedAsAuthFailure()
    {
        var parsed = XrayLogParser.ParseAccess(
            "2026/12/28 13:00:02 from 198.51.100.7:40000 rejected  vless: invalid request version [inbound-vless]");

        Assert.NotNull(parsed);
        Assert.Equal("auth.failed", parsed!.Category);
        Assert.Equal("warn", parsed.Level);
        Assert.Equal("198.51.100.7", parsed.ClientIp);
        Assert.Null(parsed.EntryId);
    }

    [Fact]
    public void ErrorLine_Timeout_KeepsHostAndNode()
    {
        var parsed = XrayLogParser.ParseError(
            "2026/12/28 13:00:03 [Warning] proxy/vless/outbound: failed to dial 45.0.0.1:443 > dial tcp 45.0.0.1:443: i/o timeout [inbound-vless >> out_42_vless]");

        Assert.NotNull(parsed);
        Assert.Equal("dial.timeout", parsed!.Category);
        Assert.Equal("error", parsed.Level);
        Assert.Equal(42, parsed.EntryId);
        Assert.Equal("45.0.0.1", parsed.TargetHost);
        Assert.Equal(443, parsed.TargetPort);
    }

    [Fact]
    public void ErrorLine_Tls_ClassifiedAsTlsFailure()
    {
        var parsed = XrayLogParser.ParseError(
            "2026/12/28 13:00:04 [Warning] transport/internet/tls: failed to dial x509: certificate has expired or is not yet valid [out_7_vless]");

        Assert.NotNull(parsed);
        Assert.Equal("tls.failed", parsed!.Category);
        Assert.Equal(7, parsed.EntryId);
        Assert.NotNull(parsed.TlsInfo);
    }

    [Fact]
    public void ErrorLine_Dns_ClassifiedAsDnsFailure()
    {
        var parsed = XrayLogParser.ParseError(
            "2026/12/28 13:00:05 [Warning] app/dns: failed to lookup ip for domain api.example.com: no such host");
        Assert.NotNull(parsed);
        Assert.Equal("dns.failed", parsed!.Category);
    }

    [Fact]
    public async Task Service_StoresQueriesAndPurgesByRetention()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var logs = new ProxyLogService(f.Db);

        await logs.AddAsync([
            new ProxyLogIngest("xray-access", "tcp.accepted", "info", 1, "客户A", ClientIp: "1.2.3.4", ClientPort: 5000,
                TargetHost: "youtube.com", TargetPort: 443, Message: "建立连接"),
            new ProxyLogIngest("xray-error", "dial.timeout", "error", 1, "客户A", TargetHost: "1.2.3.4", TargetPort: 443,
                Message: "拨号超时"),
            new ProxyLogIngest("probe", "probe.ok", "info", 2, "客户B", TargetHost: "5.6.7.8", TargetPort: 1080,
                ConnectMs: 32, TlsMs: 88, Message: "探测正常")
        ], ct);

        var all = await logs.QueryAsync(new ProxyLogQuery(), ct);
        Assert.Equal(3, all.Total);
        Assert.Equal(1, all.LevelCounts["error"]);

        var onlyEntry2 = await logs.QueryAsync(new ProxyLogQuery(EntryId: 2), ct);
        Assert.Equal(1, onlyEntry2.Total);
        Assert.Equal("probe.ok", Assert.Single(onlyEntry2.Rows).Category);

        var byKeyword = await logs.QueryAsync(new ProxyLogQuery(Keyword: "youtube"), ct);
        Assert.Equal(1, byKeyword.Total);

        // 手工把一条改老，验证清理只删过期的。
        var old = await f.Db.ProxyLogEvents.OrderBy(x => x.Id).FirstAsync(ct);
        old.CreatedAt = DateTime.UtcNow.AddDays(-10);
        await f.Db.SaveChangesAsync(ct);

        var removed = await logs.PurgeAsync(7, ct);
        Assert.Equal(1, removed);
        Assert.Equal(2, await f.Db.ProxyLogEvents.CountAsync(ct));
    }

    [Fact]
    public async Task Service_StatusReflectsGatewayConfig()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var gateway = await f.Db.GatewayConfigs.FirstAsync(ct);
        gateway.ProxyLogRetentionDays = 5;
        gateway.ProxyLogLevel = "debug";
        gateway.ProxyProbeMinutes = 0;
        await f.Db.SaveChangesAsync(ct);

        var logs = new ProxyLogService(f.Db);
        var status = await logs.GetStatusAsync(ct);

        Assert.Equal(5, status.RetentionDays);
        Assert.Equal("debug", status.LogLevel);
        Assert.Equal(0, status.ProbeMinutes);
        Assert.True(status.Enabled);
    }

    // 下面三条是 Xray 26.6.27 真实输出的日志行（本机跑 socks 入站抓的），用来锁格式：
    // 1) 客户端地址带 tcp: 前缀；2) 入/出站用 -> 分隔；3) 失败行也是 [Info] 级别，必须靠内容分类。
    [Fact]
    public void AccessLine_UdpWithPrefixAndTrailingJunk_StillFillsClient()
    {
        var parsed = XrayLogParser.ParseAccess(
            "2026/12/28 16:23:23.005 from udp:223.245.20.26:61728 accepted udp:stun.l.google.com:19302 [inbound-vless >> out_3_vless] session=7ff1 ttl=30");

        Assert.NotNull(parsed);
        Assert.Equal("tcp.accepted", parsed!.Category);
        Assert.Equal("223.245.20.26", parsed.ClientIp);
        Assert.Equal(61728, parsed.ClientPort);
        Assert.Equal("stun.l.google.com", parsed.TargetHost);
        Assert.Equal(19302, parsed.TargetPort);
        Assert.Equal(3, parsed.EntryId);
        Assert.Contains("UDP", parsed.Message);
    }

    [Fact]
    public void ErrorLine_ConnectionOpened_ParsedAsOutboundOk()
    {
        var parsed = XrayLogParser.ParseError(
            "2026/12/28 16:23:23.020 [Info] [282513614] proxy/freedom: connection opened to tcp:38.147.185.59:443, local endpoint 10.0.0.5:44120, remote endpoint 38.147.185.59:443");

        Assert.NotNull(parsed);
        Assert.Equal("dial.ok", parsed!.Category);
        Assert.Equal("38.147.185.59", parsed.TargetHost);
        Assert.Equal(443, parsed.TargetPort);
    }

    [Fact]
    public void RealXrayLine_Accepted_UsesArrowSeparatorAndTcpPrefix()
    {
        var parsed = XrayLogParser.ParseAccess(
            "2026/12/28 14:18:14.443038 from tcp:127.0.0.1:47340 accepted tcp:example.com:80 [inbound-vless -> out_42_socks]");

        Assert.NotNull(parsed);
        Assert.Equal("tcp.accepted", parsed!.Category);
        Assert.Equal("127.0.0.1", parsed.ClientIp);
        Assert.Equal(47340, parsed.ClientPort);
        Assert.Equal("example.com", parsed.TargetHost);
        Assert.Equal(80, parsed.TargetPort);
        Assert.Equal(42, parsed.EntryId);
        Assert.Equal("out_42_socks", parsed.OutboundTag);
    }

    [Fact]
    public void RealXrayLine_RejectedWithoutTags()
    {
        var parsed = XrayLogParser.ParseAccess(
            "2026/12/28 14:18:15.454101 from tcp:127.0.0.1:47352 rejected  proxy/socks: invalid username or password");

        Assert.NotNull(parsed);
        Assert.Equal("auth.failed", parsed!.Category);
        Assert.NotEqual("info", parsed.Level);
        Assert.Equal("127.0.0.1", parsed.ClientIp);
    }

    [Fact]
    public void RealXrayLine_FailedToProcess_IsErrorEvenAtInfoLevel()
    {
        var parsed = XrayLogParser.ParseError(
            "2026/12/28 14:18:15.446073 [Info] [1892209328] app/proxyman/outbound: failed to process outbound traffic > proxy/socks: failed to find an available destination > common/retry: [dial tcp 127.0.0.1:9: connect: connection refused] > common/retry: all retry attempts failed");

        Assert.NotNull(parsed);
        Assert.Equal("dial.refused", parsed!.Category);
        Assert.Equal("error", parsed.Level);
        Assert.Equal("127.0.0.1", parsed.TargetHost);
        Assert.Equal(9, parsed.TargetPort);
    }

    [Fact]
    public void RealXrayLine_DetourIsRouteDecision()
    {
        var parsed = XrayLogParser.ParseError(
            "2026/12/28 14:18:14.442927 [Info] [1892209328] app/dispatcher: taking detour [out_42_socks] for [tcp:example.com:80]");

        Assert.NotNull(parsed);
        Assert.Equal("route.detour", parsed!.Category);
        Assert.Equal(42, parsed.EntryId);
        Assert.Equal("example.com", parsed.TargetHost);
    }

    [Fact]
    public void NoiseLines_AreDropped()
    {
        Assert.Null(XrayLogParser.ParseError("2026/12/28 14:18:11.448129 [Info] transport/internet/tcp: listening TCP on 127.0.0.1:28080"));
        Assert.Null(XrayLogParser.ParseError("2026/12/28 14:18:14.544378 [Info] [1892209328] transport/internet/tcp: dialing TCP to tcp:127.0.0.1:9"));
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
            await db.SaveChangesAsync(ct);
            return new Fixture(connection, db);
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
