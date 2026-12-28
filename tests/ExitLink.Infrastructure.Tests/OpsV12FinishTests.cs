using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Data;
using ExitLink.Application.Ops;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Infrastructure.Xray;
using ExitLink.Web.Services;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

/// <summary>v1.2 收尾这批功能的回归：协议端口、批量重置密码、内网判定、ACME 证书选择。</summary>
public sealed class OpsV12FinishTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.5.4", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.9", true)]
    [InlineData("169.254.1.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("::1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("2001:4860::1", false)]
    public void AdminIpGuard_TreatsRfc1918AndLoopbackAsPrivate(string ip, bool expected)
        => Assert.Equal(expected, AdminIpGuard.IsPrivate(System.Net.IPAddress.Parse(ip)));

    [Fact]
    public async Task SetProtocolPort_UpdatesPortAndRestartsXray()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var config = new FakeConfigManager();
        var ops = new OpsService(f.Db, null!, config);

        var http = await f.Db.Protocols.SingleAsync(p => p.Code == ProtocolCode.Http, ct);
        await ops.SetProtocolPortAsync(http.Id, 18080, ct);

        Assert.Equal(18080, (await f.Db.Protocols.AsNoTracking().SingleAsync(p => p.Id == http.Id, ct)).InboundPort);
        Assert.Equal(1, config.Applied);
    }

    [Fact]
    public async Task SetProtocolPort_RejectsPortTakenByAnotherEnabledProtocol()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var config = new FakeConfigManager();
        var ops = new OpsService(f.Db, null!, config);

        var http = await f.Db.Protocols.SingleAsync(p => p.Code == ProtocolCode.Http, ct);
        var https = await f.Db.Protocols.SingleAsync(p => p.Code == ProtocolCode.Https, ct);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ops.SetProtocolPortAsync(http.Id, https.InboundPort, ct));
        Assert.Contains("占用", ex.Message);
        Assert.Equal(0, config.Applied);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(70000)]
    public async Task SetProtocolPort_RejectsOutOfRange(int port)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var ops = new OpsService(f.Db, null!, new FakeConfigManager());
        var http = await f.Db.Protocols.SingleAsync(p => p.Code == ProtocolCode.Http, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ops.SetProtocolPortAsync(http.Id, port, ct));
    }

    [Fact]
    public async Task ResetPasswords_OnlyTouchesLocalDirectAndSaysWhyItSkippedOthers()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var ops = new OpsService(f.Db, null!, new FakeConfigManager());

        var result = await ops.ResetPasswordsAsync([1, 2], ct);

        Assert.Equal(1, result.Reset);
        Assert.Single(result.Skipped);
        Assert.Contains("上游", result.Skipped[0]);

        var local = await f.Db.IpEntries.AsNoTracking().SingleAsync(e => e.Id == 1, ct);
        Assert.NotEqual("oldpass", local.InboundPassword);
        Assert.Equal(32, local.InboundPassword!.Length);
        Assert.Equal(ApplyState.NotApplied, local.AppliedState);

        var upstream = await f.Db.IpEntries.AsNoTracking().SingleAsync(e => e.Id == 2, ct);
        Assert.Equal(string.Empty, upstream.InboundPassword ?? string.Empty);
    }

    [Fact]
    public void ProxyTls_AcmeCertificateIsIgnoredWhenFileMissing()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"exitlink-tls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            Assert.Null(ProxyTlsCertificate.AcmeCertificate(dir, "proxy.example.com"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class FakeConfigManager : IXrayConfigManager
    {
        public int Applied { get; private set; }

        public Task ApplyAsync(AppDbContext db, CancellationToken ct)
        {
            Applied++;
            return Task.CompletedTask;
        }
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

            db.GatewayConfigs.Add(new GatewayConfig { BootstrapTemplate = "{}", PublicHost = "panel.example.com" });
            db.Protocols.Add(new Protocol { Code = ProtocolCode.Socks, DisplayName = "SOCKS5", InboundTag = "inbound-socks", InboundPort = 5080 });
            db.Protocols.Add(new Protocol { Code = ProtocolCode.Http, DisplayName = "HTTP", InboundTag = "inbound-http", InboundPort = 8080 });
            db.Protocols.Add(new Protocol { Code = ProtocolCode.Https, DisplayName = "HTTPS", InboundTag = "inbound-https", InboundPort = 8443 });
            db.IpEntries.Add(new IpEntry
            {
                Id = 1,
                Uuid = "11111111111141118111111111111111",
                Address = "203.0.113.1",
                OutboundMode = OutboundMode.LocalDirect,
                InboundPassword = "oldpass",
                AppliedState = ApplyState.Applied
            });
            db.IpEntries.Add(new IpEntry
            {
                Id = 2,
                Uuid = "22222222222242228222222222222222",
                Address = "198.51.100.7",
                Port = 1080,
                SocksUser = "up1",
                SocksPass = "uppass",
                OutboundMode = OutboundMode.Socks5Landing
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
