using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ExitLink.Application.Common;
using ExitLink.Application.Data;
using ExitLink.Application.LinkBuilders;
using ExitLink.Application.Settings;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Infrastructure.Xray;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class BootstrapConfigWriterTests
{
    private const string FirstUuid = "11111111-1111-4111-8111-111111111111";
    private const string SecondUuid = "22222222-2222-4222-8222-222222222222";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Regenerate_UsesOneVlessInboundForAllEntries(bool legacyAlreadyInTemplate)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.CreateAsync(legacyAlreadyInTemplate, ct);
        var config = await fixture.GenerateAsync(ct);

        var inbound = Assert.Single(config["inbounds"]!.AsArray(), n => n?["protocol"]?.GetValue<string>() == "vless")!;
        Assert.Equal("vless-main", inbound["tag"]!.GetValue<string>());
        Assert.Equal(24443, inbound["port"]!.GetValue<int>());
        var reality = inbound["streamSettings"]!["realitySettings"]!.AsObject();
        // 模板里残留的 target/dest 两个旧值都必须被后台的同一个值覆盖。
        Assert.Equal(fixture.Gateway.RealityDest, reality["target"]!.GetValue<string>());
        Assert.Equal(fixture.Gateway.RealityDest, reality["dest"]!.GetValue<string>());
        Assert.Equal(fixture.Gateway.RealityPrivateKey, reality["privateKey"]!.GetValue<string>());
        Assert.Equal(["cover.example.test", "alt.example.test"], reality["serverNames"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(["a1b2c3d4"], reality["shortIds"]!.AsArray().Select(n => n!.GetValue<string>()));
        var clients = inbound["settings"]!["clients"]!.AsArray();
        Assert.Equal([FirstUuid, SecondUuid], clients.Select(n => n!["id"]!.GetValue<string>()).Order());
        Assert.All(clients, n => Assert.Equal("xtls-rprx-vision", n!["flow"]!.GetValue<string>()));
        foreach (var id in new[] { 1, 2 })
        {
            var rule = Assert.Single(config["routing"]!["rules"]!.AsArray(), n => n?["ruleTag"]?.GetValue<string>() == $"rule_{id}_vless")!;
            Assert.Equal("vless-main", Assert.Single(rule["inboundTag"]!.AsArray())!.GetValue<string>());
            Assert.Equal(id == 1 ? FirstUuid : SecondUuid, Assert.Single(rule["user"]!.AsArray())!.GetValue<string>());
            Assert.Contains(config["outbounds"]!.AsArray(), n => n?["tag"]?.GetValue<string>() == rule["outboundTag"]!.GetValue<string>());
        }
        Assert.DoesNotContain("15673", config.ToJsonString());
    }

    [Fact]
    public async Task LinksAndGrpcUsers_UseGlobalRealitySettings()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.CreateAsync(true, ct);
        var entries = await fixture.Db.IpEntries.Include(e => e.Protocols).ThenInclude(p => p.Protocol).ToListAsync(ct);
        foreach (var entry in entries)
        {
            var ep = Assert.Single(entry.Protocols);
            Assert.Equal("vless-main", ep.Protocol!.InboundTag);
            Assert.Equal(24443, ep.Protocol!.InboundPort);
            var uri = new Uri(new VlessLinkBuilder().Build(entry, ep, fixture.Gateway, "entry.example.test"));
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
            Assert.Equal(24443, uri.Port);
            Assert.Equal("cover.example.test", query["sni"].ToString());
            Assert.Equal(fixture.Gateway.RealityPublicKey, query["pbk"].ToString());
            Assert.Equal("a1b2c3d4", query["sid"].ToString());
            Assert.Equal("xtls-rprx-vision", query["flow"].ToString());
            var user = XrayGrpcController.BuildInboundUser(ep, uri.UserInfo, fixture.Gateway);
            var account = global::Xray.Proxy.Vless.Account.Parser.ParseFrom(user.Account.Value);
            Assert.Equal(uri.UserInfo, account.Id);
            Assert.Equal(query["flow"].ToString(), account.Flow);
        }
    }

    [Fact]
    public async Task Regenerate_AfterRealityChange_UpdatesListenerAndLinksTogether()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.CreateAsync(true, ct);
        await fixture.GenerateAsync(ct);
        fixture.Gateway.RealityDest = "new-origin.example.test:8443";
        fixture.Gateway.RealityServerNames = "new-cover.example.test";
        fixture.Gateway.RealityShortIds = "11223344";
        await fixture.Db.SaveChangesAsync(ct);
        var config = await fixture.GenerateAsync(ct);
        var reality = Assert.Single(config["inbounds"]!.AsArray(), n => n?["protocol"]?.GetValue<string>() == "vless")!["streamSettings"]!["realitySettings"]!;
        Assert.Equal("new-origin.example.test:8443", reality["target"]!.GetValue<string>());
        Assert.Equal("new-origin.example.test:8443", reality["dest"]!.GetValue<string>());
        Assert.Equal("new-cover.example.test", Assert.Single(reality["serverNames"]!.AsArray())!.GetValue<string>());
        Assert.Equal("11223344", Assert.Single(reality["shortIds"]!.AsArray())!.GetValue<string>());
        var entry = await fixture.Db.IpEntries.Include(e => e.Protocols).ThenInclude(p => p.Protocol).FirstAsync(ct);
        var link = new VlessLinkBuilder().Build(entry, Assert.Single(entry.Protocols), fixture.Gateway, "entry.example.test");
        Assert.Contains("sni=new-cover.example.test", link);
        Assert.Contains("sid=11223344", link);
    }

    [Fact]
    public async Task Regenerate_KeepsTemplateListenPort()
    {
        // 后台只能在模板里改 VLESS 监听端口（线上就是手工改成了 "443"）。生成器不能拿协议表的端口改写它，
        // 否则重新生成后 Xray 会悄悄换端口，已下发的客户端全部断开。
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.CreateAsync(true, ct);
        var template = JsonNode.Parse(fixture.Gateway.BootstrapTemplate)!;
        template["inbounds"]!.AsArray().First(n => n?["tag"]?.GetValue<string>() == "inbound-vless")!["port"] = "443";
        fixture.Gateway.BootstrapTemplate = template.ToJsonString();
        fixture.Protocol.InboundPort = 20168;
        await fixture.Db.SaveChangesAsync(ct);
        var config = await fixture.GenerateAsync(ct);
        var inbound = Assert.Single(config["inbounds"]!.AsArray(), n => n?["protocol"]?.GetValue<string>() == "vless")!;
        Assert.Equal("443", inbound["port"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(XrayStartupConfigMode.MinimalBootstrap)]
    [InlineData(XrayStartupConfigMode.FullSnapshot)]
    public async Task Regenerate_DisabledVless_RemovesListenersAndRouting(XrayStartupConfigMode mode)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.CreateAsync(true, ct);
        fixture.Protocol.Enabled = false;
        await fixture.Db.SaveChangesAsync(ct);
        var config = await fixture.GenerateAsync(ct, mode);
        Assert.DoesNotContain(config["inbounds"]!.AsArray(), n => n?["protocol"]?.GetValue<string>() == "vless");
        Assert.DoesNotContain(config["routing"]!["rules"]!.AsArray(), n => n?["ruleTag"]?.GetValue<string>()?.EndsWith("_vless") == true);
        Assert.DoesNotContain("15673", config.ToJsonString());
    }

    [Fact]
    public async Task Socks_LinkSnapshotAndGrpcReuseUpstreamCredentials()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.CreateAsync(false, ct);
        var protocol = new Protocol { Code = ProtocolCode.Socks, InboundTag = "inbound-socks", InboundPort = 5001 };
        var entry = await fixture.Db.IpEntries.FirstAsync(e => e.Id == 1, ct);
        entry.OutboundMode = OutboundMode.Socks5Landing;
        entry.Address = "edge.example.org";
        entry.Port = 1080;
        entry.SocksUser = "upstream";
        entry.SocksPass = "upstream-secret";
        var ep = new IpEntryProtocol { Protocol = protocol };
        entry.Protocols.Add(ep);
        var template = JsonNode.Parse(fixture.Gateway.BootstrapTemplate)!;
        var inbound = template["inbounds"]!.AsArray().Single(n => n!["protocol"]!.GetValue<string>() == "socks")!;
        inbound["settings"]!["auth"] = "noauth";
        fixture.Gateway.BootstrapTemplate = template.ToJsonString();
        await fixture.Db.SaveChangesAsync(ct);

        var link = new SocksLinkBuilder().Build(entry, ep, fixture.Gateway, "proxy.example.org");
        var encoded = link["socks://".Length..link.IndexOf('@')];
        Assert.Equal($"{entry.SocksUser}:{entry.SocksPass}", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
        var config = await fixture.GenerateAsync(ct);
        var settings = config["inbounds"]!.AsArray().Single(n => n!["protocol"]!.GetValue<string>() == "socks")!["settings"]!;
        Assert.Equal("password", settings["auth"]!.GetValue<string>());
        var account = Assert.Single(settings["users"]!.AsArray())!;
        Assert.Equal(entry.SocksUser, account["user"]!.GetValue<string>());
        Assert.Equal(entry.SocksPass, account["pass"]!.GetValue<string>());
        var rule = config["routing"]!["rules"]!.AsArray().Single(n => n?["ruleTag"]?.GetValue<string>() == "rule_1_socks")!;
        Assert.Equal(entry.SocksUser, rule["user"]![0]!.GetValue<string>());
        var server = config["outbounds"]!.AsArray().Single(n => n!["tag"]!.GetValue<string>() == "out_1_socks")!["settings"]!["servers"]![0]!;
        Assert.Equal(entry.Address, server["address"]!.GetValue<string>());
        Assert.Equal(entry.SocksUser, server["users"]![0]!["user"]!.GetValue<string>());
        Assert.Equal(entry.SocksPass, server["users"]![0]!["pass"]!.GetValue<string>());

        var handler = XrayGrpcController.BuildAccountInboundHandlerConfig(protocol, fixture.Gateway.BootstrapTemplate,
            [entry]);
        var grpc = global::Xray.Proxy.Socks.ServerConfig.Parser.ParseFrom(handler.ProxySettings.Value);
        Assert.Equal(global::Xray.Proxy.Socks.AuthType.Password, grpc.AuthType);
        Assert.Equal(entry.SocksPass, grpc.Accounts[entry.SocksUser]);
        Assert.DoesNotContain(FirstUuid, grpc.Accounts.Keys);
        Assert.Equal(FirstUuid, XrayInboundUsers.RoutingUser(ProtocolCode.Vless, entry, FirstUuid));
        Assert.Equal(FirstUuid, XrayInboundUsers.RoutingUser(ProtocolCode.Vmess, entry, FirstUuid));
    }

    [Theory]
    [InlineData(XrayStartupConfigMode.MinimalBootstrap)]
    [InlineData(XrayStartupConfigMode.FullSnapshot)]
    public async Task OnlyEnabledListenersRemain_ApiUnaffected(XrayStartupConfigMode mode)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.CreateAsync(false, ct);
        fixture.Protocol.Enabled = false;
        fixture.Db.Protocols.AddRange(
            new Protocol { Code = ProtocolCode.Vmess, InboundTag = "inbound-vmess", Enabled = false },
            new Protocol { Code = ProtocolCode.Socks, InboundTag = "inbound-socks" });
        await fixture.Db.SaveChangesAsync(ct);
        var config = await fixture.GenerateAsync(ct, mode);
        Assert.Equal(["api", "inbound-socks"], config["inbounds"]!.AsArray().Select(n => n!["tag"]!.GetValue<string>()));
        Assert.Contains("inbound-vmess", fixture.Gateway.BootstrapTemplate);
    }

    [Theory]
    [InlineData("1.0.0.1", 0x01000000)]
    [InlineData("::ffff:1.0.0.1", 0x01000000)]
    [InlineData("2400:3200::1", 0x01000000)]
    [InlineData("8.8.8.8", 0)]
    [InlineData("2001:4860:4860::8888", 0)]
    [InlineData("10.0.0.10", 0)]
    [InlineData("2001:db8::1", 0)]
    [InlineData("edge.example.org", 0)]
    public void Mark_OnlyKnownNonUsExits_UsesDirectIpInsteadOfStaleAddress(string address, int expected)
    {
        var entry = new IpEntry { Address = address };
        var policy = new OutboundMark(available: true);
        Assert.Equal(0, OutboundMark.Disabled.ForEntry(entry));
        Assert.Equal(expected, policy.ForEntry(entry));
        entry.OutboundMode = OutboundMode.LocalDirect;
        entry.Address = "1.0.0.1";
        Assert.Equal(0, OutboundMark.Disabled.ForEntry(entry));
        Assert.Equal(0, policy.ForEntry(entry));
        Assert.Equal(expected == 0 ? 0 : 0x01000001,
            new OutboundMark(available: true, directExitIp: address).ForEntry(entry));
    }

    [Fact]
    public async Task Mark_SnapshotAndGrpcAgreeAcrossProtocols_LeavesTemplateAndOtherOutboundsAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.CreateAsync(false, ct);
        var entry = await fixture.Db.IpEntries.SingleAsync(e => e.Id == 1, ct);
        entry.OutboundMode = OutboundMode.Socks5Landing;
        entry.Address = "1.0.0.1";
        entry.Port = 1080;
        entry.SocksUser = "test";
        entry.SocksPass = "test-password";
        entry.Protocols.Add(new IpEntryProtocol { Protocol = new Protocol { Code = ProtocolCode.Socks, InboundTag = "inbound-socks", InboundPort = 5001 } });
        entry.Protocols.Add(new IpEntryProtocol { Protocol = new Protocol { Code = ProtocolCode.Vmess, InboundTag = "inbound-vmess", InboundPort = 10086 } });
        await fixture.Db.SaveChangesAsync(ct);
        var policy = new OutboundMark(available: true);
        var config = await fixture.GenerateAsync(ct, mark: true);
        var outbounds = config["outbounds"]!.AsArray();
        Assert.Equal(3, outbounds.Count(o => o?["streamSettings"]?["sockopt"]?["mark"] is not null));
        foreach (var code in new[] { "socks", "vmess", "vless" })
        {
            var tag = $"out_1_{code}";
            var json = outbounds.Single(o => o!["tag"]!.GetValue<string>() == tag)!;
            var handler = XrayGrpcController.BuildOutboundHandlerConfig(entry, tag, policy.ForEntry(entry));
            var sender = global::Xray.App.Proxyman.SenderConfig.Parser.ParseFrom(handler.SenderSettings.Value);
            Assert.Equal(global::Xray.App.Proxyman.SenderConfig.Descriptor.FullName, handler.SenderSettings.Type);
            Assert.Equal(0x01000000, sender.StreamSettings.SocketSettings.Mark);
            Assert.Equal(sender.StreamSettings.SocketSettings.Mark, json["streamSettings"]!["sockopt"]!["mark"]!.GetValue<int>());
        }
        Assert.DoesNotContain("\"mark\"", fixture.Gateway.BootstrapTemplate);
        Assert.DoesNotContain("\"mark\"", (await fixture.GenerateAsync(ct)).ToJsonString());
        entry.Address = "8.8.8.8";
        await fixture.Db.SaveChangesAsync(ct);
        Assert.Null(XrayGrpcController.BuildOutboundHandlerConfig(entry, "out_1_socks", policy.ForEntry(entry)).SenderSettings);
        Assert.DoesNotContain("\"mark\"", (await fixture.GenerateAsync(ct, mark: true)).ToJsonString());
    }

    [Fact]
    public async Task GeneratedSnapshot_PassesRealXrayConfigValidation()
    {
        var binary = Environment.GetEnvironmentVariable("XRAY_TEST_BINARY");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(binary), "Set XRAY_TEST_BINARY to run the real Xray config check.");
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.CreateAsync(true, ct);
        var socks = new Protocol { Code = ProtocolCode.Socks, InboundTag = "inbound-socks", InboundPort = 5001 };
        var vmess = new Protocol { Code = ProtocolCode.Vmess, InboundTag = "inbound-vmess", InboundPort = 10086 };
        var http = new Protocol { Code = ProtocolCode.Http, InboundTag = "inbound-http", InboundPort = 8080 };
        var https = new Protocol { Code = ProtocolCode.Https, InboundTag = "inbound-https", InboundPort = 8443 };
        foreach (var entry in await fixture.Db.IpEntries.ToListAsync(ct))
        {
            if (entry.Id == 1)
            {
                entry.OutboundMode = OutboundMode.Socks5Landing;
                entry.Address = "1.0.0.1";
                entry.Port = 1080;
                entry.SocksUser = "upstream";
                entry.SocksPass = "test-password";
            }
            entry.Protocols.Add(new IpEntryProtocol { Protocol = socks });
            entry.Protocols.Add(new IpEntryProtocol { Protocol = vmess });
            entry.Protocols.Add(new IpEntryProtocol { Protocol = http });
            entry.Protocols.Add(new IpEntryProtocol { Protocol = https });
        }
        await fixture.Db.SaveChangesAsync(ct);
        var config = await fixture.GenerateAsync(ct, mark: true);
        var path = Path.Combine(Path.GetTempPath(), $"exitlink-vless-validate-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(path, config.ToJsonString(), ct);
            var start = new ProcessStartInfo(binary!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "run", "-test", "-config", path }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(timeout.Token); }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            var output = await stdout + await stderr;
            Assert.True(process.ExitCode == 0, output);
            Assert.Contains("Configuration OK", output);
        }
        finally { File.Delete(path); }
    }

    private sealed class Fixture(SqliteConnection connection, AppDbContext db, DbContextOptions<AppDbContext> options, GatewayConfig gateway, Protocol protocol) : IAsyncDisposable
    {
        public AppDbContext Db { get; } = db;
        public GatewayConfig Gateway { get; } = gateway;
        public Protocol Protocol { get; } = protocol;

        public static async Task<Fixture> CreateAsync(bool legacyInTemplate, CancellationToken ct)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync(ct);
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
            var db = new AppDbContext(options);
            await db.Database.EnsureCreatedAsync(ct);
            var template = JsonNode.Parse(new DefaultBootstrapTemplateFile().Read())!;
            var main = template["inbounds"]!.AsArray().First(n => n?["tag"]?.GetValue<string>() == "inbound-vless")!;
            // 正常部署里模板监听端口与协议表（链接用）一致。
            main["port"] = 24443;
            main["streamSettings"]!["realitySettings"]!["target"] = "stale-target.example.test:443";
            main["streamSettings"]!["realitySettings"]!["dest"] = "other-target.example.test:443";
            if (legacyInTemplate)
            {
                var old = main.DeepClone();
                old["tag"] = "inbound-vless-legacy-15673";
                old["port"] = 15673;
                template["inbounds"]!.AsArray().Add(old);
            }
            var gateway = new GatewayConfig
            {
                BootstrapTemplate = template.ToJsonString(), RealityDest = "origin.example.test:443",
                RealityServerNames = "cover.example.test,alt.example.test", RealityShortIds = "a1b2c3d4",
                // RFC 7748 测试密钥，不使用生产凭据。
                RealityPrivateKey = Convert.ToBase64String(Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a")).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
                RealityPublicKey = "test-public-key", RealityFlow = "xtls-rprx-vision", RealitySpx = "/"
            };
            var protocol = new Protocol
            {
                Code = ProtocolCode.Vless, DisplayName = "VLESS", InboundTag = "vless-main", InboundPort = 24443,
                LinkTemplate = "vless://${uuid}@${host}:${port}?security=reality&sni=${sni}&pbk=${pbk}&sid=${sid}&flow=${flow}&spx=${spx}#${remark}"
            };
            db.GatewayConfigs.Add(gateway);
            db.Protocols.Add(protocol);
            foreach (var (id, uuid) in new[] { (1, FirstUuid), (2, SecondUuid) })
            {
                db.IpEntries.Add(new IpEntry
                {
                    Id = id, Uuid = uuid.Replace("-", ""), Address = "203.0.113.1", OutboundMode = OutboundMode.LocalDirect,
                    InboundPassword = $"inbound-{id}",
                    Protocols = [new IpEntryProtocol { Protocol = protocol }]
                });
            }
            await db.SaveChangesAsync(ct);
            return new Fixture(connection, db, options, gateway, protocol);
        }

        public async Task<JsonNode> GenerateAsync(CancellationToken ct, XrayStartupConfigMode mode = XrayStartupConfigMode.FullSnapshot, bool mark = false)
        {
            var path = Path.Combine(Path.GetTempPath(), $"exitlink-vless-{Guid.NewGuid():N}.json");
            try
            {
                var writer = new BootstrapConfigWriter(new TestDbContextFactory(options),
                    Microsoft.Extensions.Options.Options.Create(new XrayOptions { RuntimeConfigPath = path, StartupConfigMode = mode }),
                    new TestHostEnvironment(), mark ? new OutboundMark(available: true) : OutboundMark.Disabled,
                    NullLogger<BootstrapConfigWriter>.Instance);
                await writer.RegenerateAsync(ct);
                return JsonNode.Parse(await File.ReadAllTextAsync(path, ct))!;
            }
            finally { File.Delete(path); }
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private sealed class TestDbContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "ExitLink.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
