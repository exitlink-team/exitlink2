using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ExitLink.Application.Data;
using ExitLink.Application.LinkBuilders;
using ExitLink.Application.Settings;
using ExitLink.Application.Users;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Infrastructure.Xray;
using ExitLink.Web.Services;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class OpsCenterTests
{
    // RFC 6238 附录 B 的种子（ASCII "12345678901234567890"）。
    private const string RfcSecret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";

    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1234567890, "005924")]
    public void Totp_MatchesRfc6238Vectors(long unixSeconds, string expected)
    {
        Assert.True(Totp.Verify(RfcSecret, expected, DateTimeOffset.FromUnixTimeSeconds(unixSeconds)));
        Assert.False(Totp.Verify(RfcSecret, "000000" == expected ? "111111" : "000000",
            DateTimeOffset.FromUnixTimeSeconds(unixSeconds)));
    }

    [Fact]
    public void Totp_AcceptsOneStepSkewAndRejectsOutOfWindow()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var code = Totp.ComputeForTest(RfcSecret, now.AddSeconds(-30));
        Assert.True(Totp.Verify(RfcSecret, code, now));
        var stale = Totp.ComputeForTest(RfcSecret, now.AddSeconds(-180));
        Assert.False(Totp.Verify(RfcSecret, stale, now));
    }

    [Theory]
    [InlineData("1.2.3.4", "1.2.3.4", true)]
    [InlineData("1.2.3.4", "1.2.3.5", false)]
    [InlineData("10.0.0.0/8", "10.9.8.7", true)]
    [InlineData("10.0.0.0/8", "11.0.0.1", false)]
    [InlineData("::ffff:1.2.3.4", "1.2.3.4", true)]
    public void AdminIpGuard_MatchesIpAndCidr(string rule, string candidate, bool expected)
        => Assert.Equal(expected, AdminIpGuard.Matches(rule, System.Net.IPAddress.Parse(candidate)));

    [Fact]
    public void HttpLink_UsesPort443TlsWhenSinglePortEnabled()
    {
        var entry = new IpEntry { Id = 7, Uuid = "11111111111141118111111111111111", Address = "203.0.113.1", SocksUser = "u1", SocksPass = "p1" };
        var protocol = new Protocol { Code = ProtocolCode.Http, DisplayName = "HTTP", InboundTag = "inbound-http", InboundPort = 8080 };
        var ep = new IpEntryProtocol { Protocol = protocol };
        var gateway = new GatewayConfig { SinglePortEnabled = true, PublicHost = "panel.example.com" };

        var link = new HttpLinkBuilder().Build(entry, ep, gateway, "panel.example.com");
        Assert.Equal("https://u1:p1@panel.example.com:443#203.0.113.1", link);

        var rocket = new HttpLinkBuilder().BuildRocket(entry, ep, gateway, "panel.example.com");
        Assert.StartsWith("https://", rocket);
        Assert.Contains(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("u1:p1@panel.example.com:443")), rocket);
    }

    [Fact]
    public async Task SinglePort_TurnsVlessIntoTlsAndFallsBackToHttpProxy()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.CreateAsync(ct);
        var config = await fixture.GenerateAsync(ct);

        var vless = config["inbounds"]!.AsArray().Single(n => n?["protocol"]?.GetValue<string>() == "vless")!;
        var stream = vless["streamSettings"]!;
        Assert.Equal("tls", stream["security"]!.GetValue<string>());
        Assert.Null(stream["realitySettings"]);
        var fallback = Assert.Single(vless["settings"]!["fallbacks"]!.AsArray())!;
        Assert.Equal("127.0.0.1:8080", fallback["dest"]!.GetValue<string>());

        var http = config["inbounds"]!.AsArray().Single(n => n?["tag"]?.GetValue<string>() == "inbound-http")!;
        Assert.Equal("127.0.0.1", http["listen"]!.GetValue<string>());
        var https = config["inbounds"]!.AsArray().Single(n => n?["tag"]?.GetValue<string>() == "inbound-https")!;
        Assert.Equal("127.0.0.1", https["listen"]!.GetValue<string>());
    }

    private sealed class Fixture(SqliteConnection connection, AppDbContext db, DbContextOptions<AppDbContext> options) : IAsyncDisposable
    {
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
                SinglePortEnabled = true,
                PublicHost = "panel.example.com"
            });
            var vless = new Protocol { Code = ProtocolCode.Vless, DisplayName = "VLESS", InboundTag = "inbound-vless", InboundPort = 443, LinkTemplate = "vless://${uuid}@${host}:${port}?security=reality#${remark}" };
            db.Protocols.Add(vless);
            db.Protocols.Add(new Protocol { Code = ProtocolCode.Http, DisplayName = "HTTP", InboundTag = "inbound-http", InboundPort = 8080 });
            db.Protocols.Add(new Protocol { Code = ProtocolCode.Https, DisplayName = "HTTPS", InboundTag = "inbound-https", InboundPort = 8443 });
            db.IpEntries.Add(new IpEntry
            {
                Id = 1,
                Uuid = "11111111111141118111111111111111",
                Address = "203.0.113.1",
                OutboundMode = OutboundMode.LocalDirect,
                InboundPassword = "secret",
                Protocols = [new IpEntryProtocol { Protocol = vless }]
            });
            await db.SaveChangesAsync(ct);
            return new Fixture(connection, db, options);
        }

        public async Task<JsonNode> GenerateAsync(CancellationToken ct)
        {
            var path = Path.Combine(Path.GetTempPath(), $"exitlink-single-port-{Guid.NewGuid():N}.json");
            try
            {
                var writer = new BootstrapConfigWriter(new Factory(options),
                    Options.Create(new XrayOptions { RuntimeConfigPath = path, StartupConfigMode = XrayStartupConfigMode.FullSnapshot }),
                    new Env(), OutboundMark.Disabled, NullLogger<BootstrapConfigWriter>.Instance);
                await writer.RegenerateAsync(ct);
                return JsonNode.Parse(await File.ReadAllTextAsync(path, ct))!;
            }
            finally { File.Delete(path); }
        }

        public async ValueTask DisposeAsync()
        {
            await db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    private sealed class Env : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "ExitLink.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
