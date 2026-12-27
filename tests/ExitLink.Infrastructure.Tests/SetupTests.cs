using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ExitLink.Application.Abstractions;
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
    private const string Password = "071592"; // Six digits, including a leading zero.
    private static readonly PasswordHasherService Hasher = new(new PasswordHasher<SystemUser>());

    private static SetupService Service(AppDbContext db, SetupState state, WriteInitialSnapshot? write = null)
        => new(db, state, new AdminPasswordPolicy(AdminPasswordPolicy.DefaultMinimumLength), Hasher, new RealityKeypairGenerator(),
            new DefaultBootstrapTemplateFile(), write ?? ((_, _) => Task.FromResult("test")));

    private static async Task<AppDbContext> EmptyDatabaseAsync(CancellationToken ct)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.EnsureCreatedAsync(ct);
        return db;
    }

    internal static async Task InstallAllProtocolsAsync(AppDbContext db, CancellationToken ct)
    {
        var state = new SetupState();
        await Service(db, state).FinishAsync(new SetupRequest
        {
            Username = "admin", Password = Password, ConfirmPassword = Password,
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
        var state = new SetupState();
        var ready = state.WaitAsync(ct);
        Assert.False(ready.IsCompleted);
        var service = Service(db, state, async (context, token) =>
        {
            Assert.False(ready.IsCompleted);
            Assert.NotNull(context.Database.CurrentTransaction);
            Assert.Equal(3, await context.IpEntryProtocols.CountAsync(token));
            return "test";
        });
        var request = new SetupRequest
        {
            Username = " root ", Password = Password, ConfirmPassword = Password,
            PublicHost = "2001:db8::1", VlessEnabled = true, VlessPort = 8443, CreateDirect = true,
            Target = "www.example.org:443", ServerNames = "www.example.org, example.org"
        };
        var admin = await service.FinishAsync(request, 5080, ct);
        // 已完成初始化不等于 WaitAsync(ct) 的异步延续已获调度，单核运行时尤其明显。
        Assert.True(state.IsInitialized);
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
        await Assert.ThrowsAsync<SetupValidationException>(() => service.FinishAsync(request, 5080, ct));
        Assert.Equal(1, await db.Users.CountAsync(ct));
    }

    [Fact]
    public async Task SnapshotFailure_RollsBack_AllowsRetryWithoutReality()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await EmptyDatabaseAsync(ct);
        var state = new SetupState();
        var request = new SetupRequest
        {
            Username = "admin", Password = Password, ConfirmPassword = Password,
            PublicHost = "proxy.example.org", SocksEnabled = true, SocksPort = 6001, CreateDirect = true
        };
        var broken = Service(db, state, (_, _) => throw new IOException("test"));
        await Assert.ThrowsAsync<IOException>(() => broken.FinishAsync(request, 5080, ct));
        db.ChangeTracker.Clear();
        Assert.False(await new SeedRunner(db, NullLogger<SeedRunner>.Instance).RunAsync(ct));
        Assert.False(state.IsInitialized);
        await Service(db, state).FinishAsync(request, 5080, ct);
        Assert.Empty((await db.GatewayConfigs.SingleAsync(ct)).RealityPrivateKey);
        Assert.Equal(6001, (await db.Protocols.SingleAsync(p => p.Enabled, ct)).InboundPort);
    }

    [Fact]
    public async Task Setup_ManualPrivateKey_IsNotReplacedAndDerivesPublicKey()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await EmptyDatabaseAsync(ct);
        var state = new SetupState();
        var keys = await new RealityKeypairGenerator().GenerateAsync(ct);
        await Service(db, state).FinishAsync(new SetupRequest
        {
            Username = "admin", Password = Password, ConfirmPassword = Password,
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
        var state = new SetupState();
        await Service(db, state).FinishAsync(new SetupRequest
        {
            Username = "admin", Password = Password, ConfirmPassword = Password,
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
        var state = new SetupState();
        var service = Service(db, state);
        async Task Reject(int step, string username = "admin", string password = Password,
            string confirmation = Password, string host = "proxy.example.org", bool vless = true, int port = 443,
            bool socks = false, string target = "www.example.org:443", string names = "www.example.org", bool manual = false)
        {
            var request = new SetupRequest
            {
                Username = username, Password = password, ConfirmPassword = confirmation,
                PublicHost = host, VlessEnabled = vless, VlessPort = port, SocksEnabled = socks,
                Target = target, ServerNames = names, ManualKey = manual, PrivateKey = "invalid"
            };
            var ex = await Assert.ThrowsAsync<SetupValidationException>(() => service.FinishAsync(request, 5080, ct));
            Assert.Equal(step, ex.Step);
        }
        await Reject(1, username: " ");
        await Reject(1, password: "07159", confirmation: "07159");
        await Reject(1, confirmation: "another-password");
        await Reject(2, host: "");
        await Reject(2, host: "https://example.org");
        await Reject(2, host: "example.org:123");
        await Reject(3, vless: false);
        await Reject(3, port: 5001, socks: true);
        await Reject(3, port: 0);
        await Reject(3, port: 65536);
        await Reject(3, port: 10085);
        await Reject(3, port: 5080);
        await Reject(4, target: "127.0.0.1:443");
        await Reject(4, names: "other.example.org");
        await Reject(4, manual: true);
        Assert.False(await db.Users.AnyAsync(ct));
        Assert.False(state.IsInitialized);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Setup_UsesDatabaseStateAndRemovesLegacyCredential(bool initialized)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await EmptyDatabaseAsync(ct);
        if (initialized) await InstallAllProtocolsAsync(db, ct);
        var dir = Directory.CreateTempSubdirectory();
        var legacyPath = Path.Combine(dir.FullName, "setup.token");
        try
        {
            await File.WriteAllTextAsync(legacyPath, "obsolete", ct);
            var state = new SetupState();
            var ready = await new SeedRunner(db, NullLogger<SeedRunner>.Instance).RunAsync(ct);
            state.Prepare(dir.FullName, ready, NullLogger.Instance);
            Assert.Equal(initialized, state.IsInitialized);
            Assert.False(File.Exists(legacyPath));

            var page = new SetupModel(state, new AdminPasswordPolicy(AdminPasswordPolicy.DefaultMinimumLength), NullLogger<SetupModel>.Instance);
            var result = await page.OnPostDetectAsync(new TestAddressResolver(), ct);
            if (initialized)
            {
                Assert.IsType<NotFoundResult>(result);
                Assert.IsType<NotFoundResult>(await page.OnPostDetectRealityAsync(ct));
                Assert.IsType<NotFoundResult>(await page.OnPostFinishAsync(new SetupRequest(), Service(db, state), ct));
            }
            else Assert.IsType<JsonResult>(result);
        }
        finally
        {
            File.Delete(legacyPath);
            dir.Delete();
        }
    }

    [Fact]
    public async Task Setup_ConcurrentSubmissionsCanOnlyCreateOneAdministrator()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(dir.FullName, "test.db"), Pooling = false
            }.ToString()).Options;
        try
        {
            await using var db = new AppDbContext(options);
            await db.Database.EnsureCreatedAsync(ct);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<string?> Submit(string name)
            {
                await using var context = new AppDbContext(options);
                // 独立的状态模拟两个都已进入向导的请求，不能仅靠内存标志防重。
                var service = Service(context, new SetupState());
                await start.Task.WaitAsync(ct);
                try
                {
                    var user = await service.FinishAsync(new SetupRequest
                    {
                        Username = name, Password = Password, ConfirmPassword = Password,
                        PublicHost = "proxy.example.org", VmessEnabled = true
                    }, 5080, ct);
                    return user.Username;
                }
                catch (SetupValidationException) { return null; }
            }
            var first = Submit("first");
            var second = Submit("second");
            start.SetResult();
            var results = await Task.WhenAll(first, second);
            var winner = Assert.Single(results, name => name is not null);
            Assert.Equal(winner, (await db.Users.SingleAsync(ct)).Username);
            Assert.Equal(1, await db.GatewayConfigs.CountAsync(ct));
            Assert.Equal(3, await db.Protocols.CountAsync(ct));
        }
        finally { dir.Delete(recursive: true); }
    }

    private sealed class TestAddressResolver : IPublicAddressResolver
    {
        public Task<IReadOnlyList<string>> GetIpAddressesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(["192.0.2.1"]);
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
}
