using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ExitLink.Application.Data;
using ExitLink.Application.LinkBuilders;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

/// <summary>
/// 小火煎（Shadowrocket）导入链接：HTTP 只 base64 账号密码，HTTPS 要把账号密码+主机+端口整段 base64 并带三个参数。
/// 期望值取自客户实际能导入的小火煎链接，解码后可逐字对照。
/// </summary>
public sealed class ShadowrocketLinkTests
{
    private const string User = "l3TwQllqe5";
    private const string Pass = "WyYsvRjm";
    private const string Host = "proxy.zhizhuip.com";
    private const int Port = 5001;
    private const string Remark = "US-154.30.208.10-proxy.zhizhuip.com:5001";

    [Fact]
    public void Http_EncodesOnlyTheCredentials()
    {
        var link = ShadowrocketLink.Build(ProtocolCode.Http, User, Pass, Host, Port, Remark);

        Assert.Equal($"http://bDNUd1FsbHFlNTpXeVlzdlJqbQ==@{Host}:{Port}#US-154.30.208.10-proxy.zhizhuip.com%3A5001", link);
        Assert.Equal($"{User}:{Pass}", Decode(link["http://".Length..link.IndexOf('@')]));
    }

    [Fact]
    public void Https_EncodesCredentialsHostAndPortWithAutoParameters()
    {
        var link = ShadowrocketLink.Build(ProtocolCode.Https, User, Pass, Host, Port, Remark);

        Assert.Equal($"https://bDNUd1FsbHFlNTpXeVlzdlJqbUBwcm94eS56aGl6aHVpcC5jb206NTAwMQ==?method=auto&tfo=1&allowInsecure=1#US-154.30.208.10-proxy.zhizhuip.com%3A5001", link);
        Assert.Equal($"{User}:{Pass}@{Host}:{Port}", Decode(link["https://".Length..link.IndexOf('?')]));
    }

    [Fact]
    public void OnlyHttpAndHttpsHaveARocketVariant()
    {
        Assert.True(ShadowrocketLink.Supports(ProtocolCode.Http));
        Assert.True(ShadowrocketLink.Supports(ProtocolCode.Https));
        Assert.False(ShadowrocketLink.Supports(ProtocolCode.Socks));
        Assert.False(ShadowrocketLink.Supports(ProtocolCode.Vless));
        Assert.False(ShadowrocketLink.Supports(ProtocolCode.Vmess));
        Assert.Throws<InvalidOperationException>(() => ShadowrocketLink.Build(ProtocolCode.Socks, User, Pass, Host, Port, Remark));
    }

    [Fact]
    public void RocketVariantStaysCompatibleWithPlainLink()
    {
        var entry = new IpEntry
        {
            Id = 1, Uuid = "11111111111141118111111111111111",
            OutboundMode = OutboundMode.Socks5Landing, Address = Host, Port = Port, SocksUser = User, SocksPass = Pass
        };
        var protocol = new Protocol { Code = ProtocolCode.Https, InboundPort = 8443, DisplayName = "HTTPS" };
        var entryProtocol = new IpEntryProtocol { Protocol = protocol };

        var plain = new HttpsLinkBuilder().Build(entry, entryProtocol, new GatewayConfig(), "2001:db8::1", "US");
        var rocket = new HttpsLinkBuilder().BuildRocket(entry, entryProtocol, new GatewayConfig(), "2001:db8::1", "US");

        // 明文那条必须继续对浏览器 / curl 友好：IPv6 入口加方括号、凭据不做 base64。
        Assert.StartsWith("https://", plain, StringComparison.Ordinal);
        Assert.Contains($"@[2001:db8::1]:8443", plain, StringComparison.Ordinal);
        Assert.Contains($"{User}:{Pass}@", plain, StringComparison.Ordinal);
        Assert.Contains("?method=auto&tfo=1&allowInsecure=1#", rocket, StringComparison.Ordinal);
        Assert.DoesNotContain("@[2001:db8::1]", rocket, StringComparison.Ordinal);
        Assert.Equal("[2001:db8::1]:8443", Decode(rocket["https://".Length..rocket.IndexOf('?')]).Split('@')[1]);
    }

    private static string Decode(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
}

/// <summary>旧版（3 个协议）数据库升级后，已有出口节点必须补齐 HTTP/HTTPS 关联，否则面板里看不到这两个协议。</summary>
public sealed class SeedRunnerBackfillTests
{
    [Fact]
    public async Task Upgrade_LinksExistingEntriesToNewProtocols_AndIsIdempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = NewDatabase();
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.MigrateAsync(ct);

        var legacy = SeedRunner.CreateProtocols()
            .Where(p => p.Code is ProtocolCode.Vless or ProtocolCode.Vmess or ProtocolCode.Socks)
            .ToArray();
        db.Protocols.AddRange(legacy);
        db.Users.Add(new SystemUser { Username = "admin", PasswordHash = "x" });
        db.GatewayConfigs.Add(new GatewayConfig { BootstrapTemplate = "{\"inbounds\":[]}" });
        db.IpEntries.Add(new IpEntry
        {
            Uuid = "11111111111141118111111111111111",
            OutboundMode = OutboundMode.LocalDirect,
            Protocols = legacy.Select(p => new IpEntryProtocol { Protocol = p }).ToList()
        });
        await db.SaveChangesAsync(ct);
        Assert.Equal(3, await db.IpEntryProtocols.CountAsync(ct));

        var runner = new SeedRunner(db, NullLogger<SeedRunner>.Instance);
        Assert.True(await runner.RunAsync(ct));

        Assert.Equal(5, await db.Protocols.CountAsync(ct));
        Assert.Equal(5, await db.IpEntryProtocols.CountAsync(ct));
        var codes = await db.IpEntryProtocols.Include(p => p.Protocol).Select(p => p.Protocol!.Code).ToListAsync(ct);
        Assert.Contains(ProtocolCode.Http, codes);
        Assert.Contains(ProtocolCode.Https, codes);

        // 再跑一次不能重复插入关联行。
        Assert.True(await runner.RunAsync(ct));
        Assert.Equal(5, await db.IpEntryProtocols.CountAsync(ct));
    }

    private static AppDbContext NewDatabase()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
    }
}
