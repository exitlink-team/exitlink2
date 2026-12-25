using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ExitLink.Application.Crypto;
using ExitLink.Application.Data;
using ExitLink.Application.Settings;
using ExitLink.Application.Setup;
using ExitLink.Application.Users;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Infrastructure.Identity;
using ExitLink.Web.Pages;
using ExitLink.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class SetupTests
{
    private const string Password = "test-6"; // Exactly the default minimum length.
    private static readonly PasswordHasherService Hasher = new(new PasswordHasher<SystemUser>());

    private static SetupService Service(AppDbContext db, SetupState state, WriteInitialSnapshot? write = null)
        => new(db, state, new AdminPasswordPolicy(AdminPasswordPolicy.DefaultMinimumLength), Hasher, new RealityKeypairGenerator(),
            new DefaultBootstrapTemplateFile(), write ?? ((_, _) => Task.FromResult("test")), NullLogger<SetupService>.Instance);

    private static async Task<AppDbContext> EmptyDatabaseAsync(CancellationToken ct)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.EnsureCreatedAsync(ct);
        return db;
    }

    internal static async Task InstallAllProtocolsAsync(AppDbContext db, CancellationToken ct)
    {
        using var setup = new Installation();
        await Service(db, setup.State).FinishAsync(new SetupRequest
        {
            Token = setup.Token, Username = "admin", Password = Password, ConfirmPassword = Password,
            PublicHost = "proxy.example.org", VlessEnabled = true, VmessEnabled = true, SocksEnabled = true,
            Target = "www.example.org:443", ServerNames = "www.example.org"
        }, 5080, ct);
    }

    [Fact]
    public void Setup_DefaultPortsMatchSeedAndShippedTemplate()
    {
        var request = new SetupRequest();
        var protocols = SeedRunner.CreateProtocols();
        var ports = protocols.ToDictionary(p => p.Code, p => p.InboundPort);
        Assert.Equal(10086, request.VmessPort);
        Assert.Equal(request.VlessPort, ports[ProtocolCode.Vless]);
        Assert.Equal(request.VmessPort, ports[ProtocolCode.Vmess]);
        Assert.Equal(request.SocksPort, ports[ProtocolCode.Socks]);
        var template = new DefaultBootstrapTemplateFile().Read();
        TemplateProtocolPorts.ValidateEnabled(protocols, template);
        Assert.Empty(TemplateProtocolPorts.Align(protocols, template));
    }

    [Fact]
    public async Task Setup_WritesSnapshotWithinTransaction_WakesWorkersAndClosesWizard()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await EmptyDatabaseAsync(ct);
        using var setup = new Installation();
        var ready = setup.State.WaitAsync(ct);
        Assert.False(ready.IsCompleted);
        Assert.Equal(setup.Token, await File.ReadAllTextAsync(setup.TokenPath, ct));
        var service = Service(db, setup.State, async (context, token) =>
        {
            Assert.False(ready.IsCompleted);
            Assert.NotNull(context.Database.CurrentTransaction);
            Assert.Equal(3, await context.IpEntryProtocols.CountAsync(token));
            return "test";
        });
        var request = new SetupRequest
        {
            Token = setup.Token, Username = " root ", Password = Password, ConfirmPassword = Password,
            PublicHost = "2001:db8::1", VlessEnabled = true, VlessPort = 8443, CreateDirect = true,
            Target = "www.example.org:443", ServerNames = "www.example.org, example.org"
        };
        var admin = await service.FinishAsync(request, 5080, ct);
        // 已完成初始化不等于 WaitAsync(ct) 的异步延续已获调度，单核运行时尤其明显。
        Assert.True(setup.State.IsInitialized);
        await ready.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(Hasher.Verify(admin, admin.PasswordHash, Password));
        Assert.Equal("root", admin.Username);
        Assert.True(await new SeedRunner(db, NullLogger<SeedRunner>.Instance).RunAsync(ct));
        var gateway = await db.GatewayConfigs.AsNoTracking().SingleAsync(ct);
        Assert.Equal("[2001:db8::1]", gateway.PublicHost);
        Assert.Equal("www.example.org,example.org", gateway.RealityServerNames);
        Assert.Equal(RealityKeypairGenerator.FromPrivateKey(gateway.RealityPrivateKey).PublicKey, gateway.RealityPublicKey);
        Assert.Matches("^[0-9a-f]{16}$", gateway.RealityShortIds);
        Assert.DoesNotContain(gateway.RealityPrivateKey, gateway.BootstrapTemplate);
        Assert.Equal(8443, (await db.Protocols.SingleAsync(p => p.Enabled, ct)).InboundPort);
        var entry = await db.IpEntries.SingleAsync(ct);
        Assert.Equal(OutboundMode.LocalDirect, entry.OutboundMode);
        Assert.NotEmpty(entry.InboundPassword);
        Assert.False(File.Exists(setup.TokenPath));
        Assert.False(setup.State.Verify(setup.Token));
        await Assert.ThrowsAsync<SetupValidationException>(() => service.FinishAsync(request, 5080, ct));
        Assert.Equal(1, await db.Users.CountAsync(ct));
    }

    [Fact]
    public async Task SnapshotFailure_RollsBack_AllowsRetryWithoutReality()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await EmptyDatabaseAsync(ct);
        using var setup = new Installation();
        var request = new SetupRequest
        {
            Token = setup.Token, Username = "admin", Password = Password, ConfirmPassword = Password,
            PublicHost = "proxy.example.org", SocksEnabled = true, SocksPort = 6001, CreateDirect = true
        };
        var broken = Service(db, setup.State, (_, _) => throw new IOException("test"));
        await Assert.ThrowsAsync<IOException>(() => broken.FinishAsync(request, 5080, ct));
        db.ChangeTracker.Clear();
        Assert.False(await new SeedRunner(db, NullLogger<SeedRunner>.Instance).RunAsync(ct));
        Assert.True(setup.State.Verify(setup.Token));
        Assert.True(File.Exists(setup.TokenPath));
        await Service(db, setup.State).FinishAsync(request, 5080, ct);
        Assert.Empty((await db.GatewayConfigs.SingleAsync(ct)).RealityPrivateKey);
        Assert.Equal(6001, (await db.Protocols.SingleAsync(p => p.Enabled, ct)).InboundPort);
    }

    [Fact]
    public async Task Setup_ManualPrivateKey_IsNotReplacedAndDerivesPublicKey()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await EmptyDatabaseAsync(ct);
        using var setup = new Installation();
        var keys = await new RealityKeypairGenerator().GenerateAsync(ct);
        await Service(db, setup.State).FinishAsync(new SetupRequest
        {
            Token = setup.Token, Username = "admin", Password = Password, ConfirmPassword = Password,
            PublicHost = "proxy.example.org", VlessEnabled = true, Target = "www.example.org:443",
            ServerNames = "www.example.org", ManualKey = true, PrivateKey = keys.PrivateKey
        }, 5080, ct);
        var gateway = await db.GatewayConfigs.AsNoTracking().SingleAsync(ct);
        Assert.Equal(keys.PrivateKey, gateway.RealityPrivateKey);
        Assert.Equal(keys.PublicKey, gateway.RealityPublicKey);
        Assert.False(await db.IpEntries.AnyAsync(ct));
    }

    [Fact]
    public async Task EnablingVlessAfterSetup_RequiresKeyAndCalculatesPublicKeyAndShortId()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await EmptyDatabaseAsync(ct);
        using var setup = new Installation();
        await Service(db, setup.State).FinishAsync(new SetupRequest
        {
            Token = setup.Token, Username = "admin", Password = Password, ConfirmPassword = Password,
            PublicHost = "proxy.example.org", VmessEnabled = true
        }, 5080, ct);
        var settings = new GatewayConfigService(db, new TestConfigManager(), new RealityKeypairGenerator());
        var dto = (await settings.GetAsync(ct)) with
        {
            VlessEnabled = true, RealityDest = "www.example.org:443", RealityServerNames = "www.example.org"
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.UpdateAsync(dto, ct));
        var pair = await settings.GenerateKeypairAsync(ct);
        await settings.UpdateAsync(dto with { RealityPrivateKey = pair.PrivateKey }, ct);
        var saved = await settings.GetAsync(ct);
        Assert.Equal(pair.PublicKey, saved.RealityPublicKey);
        Assert.Matches("^[0-9a-f]{16}$", saved.RealityShortIds);
    }

    [Fact]
    public async Task Setup_ServerValidatesEveryStepBeforeWriting()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await EmptyDatabaseAsync(ct);
        using var setup = new Installation();
        var service = Service(db, setup.State);
        async Task Reject(int step, string? token = null, string username = "admin", string password = Password,
            string confirmation = Password, string host = "proxy.example.org", bool vless = true, int port = 443,
            bool socks = false, string target = "www.example.org:443", string names = "www.example.org", bool manual = false)
        {
            var request = new SetupRequest
            {
                Token = token ?? setup.Token, Username = username, Password = password, ConfirmPassword = confirmation,
                PublicHost = host, VlessEnabled = vless, VlessPort = port, SocksEnabled = socks,
                Target = target, ServerNames = names, ManualKey = manual, PrivateKey = "invalid"
            };
            var ex = await Assert.ThrowsAsync<SetupValidationException>(() => service.FinishAsync(request, 5080, ct));
            Assert.Equal(step, ex.Step);
        }
        await Reject(1, token: "wrong");
        await Reject(2, username: " ");
        await Reject(2, password: "short", confirmation: "short");
        await Reject(2, confirmation: "another-password");
        await Reject(3, host: "");
        await Reject(3, host: "https://example.org");
        await Reject(3, host: "example.org:123");
        await Reject(4, vless: false);
        await Reject(4, port: 5001, socks: true);
        await Reject(4, port: 0);
        await Reject(4, port: 65536);
        await Reject(4, port: 10085);
        await Reject(4, port: 5080);
        await Reject(5, target: "127.0.0.1:443");
        await Reject(5, names: "other.example.org");
        await Reject(5, manual: true);
        Assert.False(await db.Users.AnyAsync(ct));
        Assert.False(setup.State.IsInitialized);
    }

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1:5080", null, true)]
    [InlineData("::1", "localhost:5080", null, true)]
    [InlineData("::1", "[::1]:5080", null, true)]
    [InlineData("192.0.2.5", "127.0.0.1:5080", null, false)]
    [InlineData("127.0.0.1", "panel.example.org", null, false)]
    [InlineData("127.0.0.1", "localhost:5080", "Forwarded", false)]
    [InlineData("127.0.0.1", "localhost:5080", "X-Forwarded-For", false)]
    [InlineData("127.0.0.1", "localhost:5080", "X-Real-IP", false)]
    public void Setup_OnlyDirectLocalHttpsCanSkipToken(string peer, string host, string? proxyHeader, bool allowed)
    {
        using var setup = new Installation();
        var http = new DefaultHttpContext();
        http.Connection.LocalIpAddress = IPAddress.Loopback;
        http.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(host);
        http.Request.Headers.Origin = "https://" + host;
        if (proxyHeader != null) http.Request.Headers[proxyHeader] = "192.0.2.1";
        var page = new SetupModel(setup.State, new AdminPasswordPolicy(6), NullLogger<SetupModel>.Instance,
            new SetupAccess(false, null, 0))
        {
            PageContext = new PageContext { HttpContext = http }
        };
        var request = new SetupRequest { Token = "" };
        bool AutoAccepted() => System.Text.Json.JsonSerializer.SerializeToElement(
            Assert.IsType<JsonResult>(page.OnPostVerify(request)).Value).GetProperty("ok").GetBoolean();
        Assert.Equal(allowed, AutoAccepted());
        http.Request.Headers.Origin = "https://other.example.org";
        Assert.False(AutoAccepted());
        http.Request.Scheme = "http";
        http.Request.Headers.Origin = "http://" + host;
        Assert.False(AutoAccepted());
        Assert.IsType<JsonResult>(page.OnPostVerify(new SetupRequest { Token = setup.Token }));
    }

    [Theory]
    [InlineData("192.0.2.7", 20, null, true)]
    [InlineData("192.0.2.7", 900, null, false)]
    [InlineData("192.0.2.7", -120, null, false)]
    [InlineData("192.0.2.8", 20, null, false)]
    [InlineData("192.0.2.7", 20, "Forwarded", false)]
    [InlineData("192.0.2.7", 20, "X-Forwarded-For", false)]
    [InlineData("192.0.2.7", 20, "X-Real-IP", false)]
    [InlineData("127.0.0.1", 20, null, false)]
    public void PublicSetup_OnlyRecentDirectInstallerCanSkipPrivateLink(string remote, int age, string? header, bool allowed)
    {
        using var setup = new Installation();
        var http = new DefaultHttpContext();
        http.Connection.LocalIpAddress = IPAddress.Parse("10.0.0.5");
        http.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("203.0.113.1:5080");
        http.Request.Headers.Origin = "https://203.0.113.1:5080";
        if (header != null) http.Request.Headers[header] = "192.0.2.7";
        var access = new SetupAccess(true, IPAddress.Parse("192.0.2.7"), DateTimeOffset.UtcNow.ToUnixTimeSeconds() - age);
        var page = new SetupModel(setup.State, new AdminPasswordPolicy(12), NullLogger<SetupModel>.Instance, access)
        {
            PageContext = new PageContext { HttpContext = http }
        };
        bool Accepted(string? link) => System.Text.Json.JsonSerializer.SerializeToElement(
            Assert.IsType<JsonResult>(page.OnPostVerify(new SetupRequest { Token = link })).Value).GetProperty("ok").GetBoolean();
        Assert.Equal(allowed, Accepted(null));
        Assert.True(Accepted(setup.Token));
        Assert.False(new SetupAccess(true, null, 0).Allows(http));
        http.Request.Headers.Origin = "https://example.org";
        Assert.False(Accepted(null));
        http.Request.Headers.Origin = "https://203.0.113.1:5080";
        http.Request.Scheme = "http";
        Assert.False(Accepted(null));
    }

    [Fact]
    public async Task Setup_LocalAccessStillClosesAfterFirstAdministrator()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await EmptyDatabaseAsync(ct);
        using var setup = new Installation();
        var service = Service(db, setup.State);
        var request = new SetupRequest
        {
            Username = "admin", Password = Password, ConfirmPassword = Password,
            PublicHost = "proxy.example.org", VmessEnabled = true
        };
        await Assert.ThrowsAsync<SetupValidationException>(() => service.FinishAsync(request, 5080, ct));
        await service.FinishAsync(request, 5080, trustedAccess: true, ct);
        await Assert.ThrowsAsync<SetupValidationException>(() => service.FinishAsync(request, 5080, trustedAccess: true, ct));
        Assert.Equal(1, await db.Users.CountAsync(ct));
    }

    [Fact]
    public async Task RealityDetection_RequiresSetupToken()
    {
        using var setup = new Installation();
        var page = new SetupModel(setup.State, new AdminPasswordPolicy(AdminPasswordPolicy.DefaultMinimumLength), NullLogger<SetupModel>.Instance,
            new SetupAccess(false, null, 0));
        var result = await page.OnPostDetectRealityAsync(new SetupRequest { Token = "wrong" }, TestContext.Current.CancellationToken);
        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task RealityDetection_ChoosesFastestSuccessfulSite()
    {
        var match = await RealityTargets.DetectAsync((host, _) => host switch
        {
            "www.apple.com" => Task.FromResult<int?>(145),
            "www.cloudflare.com" => throw new System.Security.Authentication.AuthenticationException(),
            "www.amazon.com" => Task.FromResult<int?>(62),
            _ => throw new InvalidOperationException(host)
        }, TestContext.Current.CancellationToken);

        Assert.NotNull(match);
        Assert.Equal("www.amazon.com", match.Site.Host);
        Assert.Equal(62, match.Milliseconds);
    }

    [Fact]
    public async Task RealityDetection_NoMatchForIncompatibleOrUnreachableSites()
    {
        var match = await RealityTargets.DetectAsync((host, _) => host == "www.apple.com"
            ? Task.FromResult<int?>(null) : throw new IOException(), TestContext.Current.CancellationToken);
        Assert.Null(match);
    }

    [Fact]
    public async Task RealityDetection_TimeoutKeepsCompletedMatches()
    {
        var match = await RealityTargets.DetectAsync(async (host, ct) =>
        {
            if (host != "www.apple.com") await Task.Delay(Timeout.Infinite, ct);
            return 42;
        }, TestContext.Current.CancellationToken, timeoutMs: 50);

        Assert.Equal("www.apple.com", match?.Site.Host);
    }

    [Fact]
    public async Task RealityDetection_PropagatesCallerCancellation()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RealityTargets.DetectAsync((_, ct) => Task.FromCanceled<int?>(ct), stop.Token));
    }

    private sealed class Installation : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
        public SetupState State { get; }
        public string Token { get; }
        public string TokenPath => Path.Combine(_directory.FullName, "setup.token");
        public Installation()
        {
            State = new SetupState();
            Token = State.Prepare(_directory.FullName, false, NullLogger.Instance)!;
        }
        public void Dispose()
        {
            File.Delete(TokenPath);
            _directory.Delete();
        }
    }
}
