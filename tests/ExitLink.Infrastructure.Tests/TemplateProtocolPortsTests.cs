using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Common;
using ExitLink.Application.Data;
using ExitLink.Application.LinkBuilders;
using ExitLink.Application.Settings;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class TemplateProtocolPortsTests
{
    [Theory]
    [InlineData("\"443\"", 20168, 443)]
    [InlineData("8443", 20168, 8443)]
    [InlineData("\"20169,7001-7100\"", 7050, 7050)]
    [InlineData("\"20169,7001-7100\"", 20168, 20169)]
    [InlineData("[\"7001-7002\", 9000]", 9000, 9000)]
    [InlineData("[\"7001-7002\", 9000]", 20168, 7001)]
    [InlineData("\"env:VLESS_PORT\"", 20168, 20168)]
    [InlineData("\"0\"", 20168, 20168)]
    [InlineData("\"100-50\"", 20168, 20168)]
    [InlineData("null", 20168, 20168)]
    public void Align_KeepsPortsTheTemplateListensOn_OtherwiseTakesTheFirst(string portJson, int current, int expected)
    {
        var protocol = new Protocol { Code = ProtocolCode.Vless, InboundTag = "inbound-vless", InboundPort = current };
        var template = "{\"inbounds\":[{\"tag\":\"inbound-vless\",\"protocol\":\"vless\",\"port\":" + portJson + "}]}";

        var changes = TemplateProtocolPorts.Align([protocol], template);

        Assert.Equal(expected, protocol.InboundPort);
        Assert.Equal(current == expected ? 0 : 1, changes.Count);
    }

    [Fact]
    public void Align_IgnoresMismatchedInbounds_AndBrokenTemplates()
    {
        // tag 对上了但协议不一致的入站不碰；模板不是合法 JSON 时什么都不改。
        var misTagged = new Protocol { Code = ProtocolCode.Vless, InboundTag = "inbound-vmess", InboundPort = 20168 };
        const string template = """{"inbounds":[{"tag":"inbound-vmess","protocol":"vmess","port":443}]}""";

        Assert.Empty(TemplateProtocolPorts.Align([misTagged], template));
        Assert.Empty(TemplateProtocolPorts.Align([misTagged], "{not json"));
        Assert.Equal(20168, misTagged.InboundPort);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("localhost")]
    [InlineData("/run/xray/vless.sock")]
    public void Align_SkipsInboundsBehindALocalReverseProxy(string listen)
    {
        // Xray 只监听本机、前面由反向代理对外收 443 时，客户端连的是代理端口，模板端口不能写进链接。
        var protocol = new Protocol { Code = ProtocolCode.Vless, InboundTag = "inbound-vless", InboundPort = 443 };
        var template = "{\"inbounds\":[{\"tag\":\"inbound-vless\",\"protocol\":\"vless\",\"listen\":\"" + listen + "\",\"port\":20168}]}";

        Assert.Empty(TemplateProtocolPorts.Align([protocol], template));
        Assert.Equal(443, protocol.InboundPort);
    }

    [Fact]
    public async Task Startup_AlignsDeploymentWhoseTemplatePortWasEditedByHand()
    {
        // 线上现状：模板里 VLESS 手改成 "443"，VMess、SOCKS 用列表和区间兼容旧端口，协议表还是老版本的种子端口，链接带着 20168。
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.CreateAsync(ct);
        await database.StartPortalAsync(ct);
        (await database.Db.Protocols.SingleAsync(p => p.Code == ProtocolCode.Vless, ct)).InboundPort = 20168;
        var gateway = await database.Db.GatewayConfigs.SingleAsync(ct);
        gateway.BootstrapTemplate = WithPorts(gateway.BootstrapTemplate,
            ("inbound-vless", "443"), ("inbound-vmess", "20169,7001-7100"), ("inbound-socks", "5001-5050"));
        await database.Db.SaveChangesAsync(ct);
        Assert.Contains(":20168?", await database.BuildVlessLinkAsync(ct));

        await database.StartPortalAsync(ct);

        var ports = await database.Db.Protocols.AsNoTracking().ToDictionaryAsync(p => p.Code, p => p.InboundPort, ct);
        Assert.Equal(443, ports[ProtocolCode.Vless]);
        Assert.Equal(20169, ports[ProtocolCode.Vmess]);
        Assert.Equal(5001, ports[ProtocolCode.Socks]);
        Assert.Contains(":443?", await database.BuildVlessLinkAsync(ct));
    }

    [Fact]
    public async Task SavingTemplate_ChangesLinkPortRightAway_AndResetRestoresDefault()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.CreateAsync(ct);
        await database.StartPortalAsync(ct);
        var service = new GatewayConfigService(database.Db, new TestConfigManager(), null!);

        var dto = await service.GetAsync(ct);
        Assert.Contains(":443?", await database.BuildVlessLinkAsync(ct));
        await service.UpdateAsync(dto with { BootstrapTemplate = WithPorts(dto.BootstrapTemplate, ("inbound-vless", "8443")) }, ct);
        Assert.Contains(":8443?", await database.BuildVlessLinkAsync(ct));

        await service.ResetTemplateToDefaultAsync(ct);
        Assert.Contains(":443?", await database.BuildVlessLinkAsync(ct));
    }

    private static string WithPorts(string template, params (string Tag, string Port)[] ports)
    {
        var root = JsonNode.Parse(template)!;
        foreach (var (tag, port) in ports)
            root["inbounds"]!.AsArray().First(n => n?["tag"]?.GetValue<string>() == tag)!["port"] = port;
        return root.ToJsonString();
    }

    private sealed class Database(SqliteConnection connection, AppDbContext db) : IAsyncDisposable
    {
        public AppDbContext Db { get; } = db;

        public static async Task<Database> CreateAsync(CancellationToken ct)
        {
            var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
            await connection.OpenAsync(ct);
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync(ct);
            await SetupTests.InstallAllProtocolsAsync(db, ct);
            return new Database(connection, db);
        }

        public Task StartPortalAsync(CancellationToken ct)
            => new SeedRunner(Db, NullLogger<SeedRunner>.Instance).RunAsync(ct);

        public async Task<string> BuildVlessLinkAsync(CancellationToken ct)
        {
            var protocol = await Db.Protocols.AsNoTracking().SingleAsync(p => p.Code == ProtocolCode.Vless, ct);
            var gateway = await Db.GatewayConfigs.AsNoTracking().SingleAsync(ct);
            var entry = new IpEntry { Id = 1, Uuid = "11111111111141118111111111111111", Address = "203.0.113.1" };
            return new VlessLinkBuilder().Build(entry, new IpEntryProtocol { Protocol = protocol }, gateway, "entry.example.test");
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
