using System.Buffers.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ExitLink.Application.Data;
using ExitLink.Application.Settings;
using ExitLink.Application.Crypto;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class RealitySettingsRulesTests
{
    // RFC 7748 6.1 的测试密钥，不使用生产凭据。
    private static readonly string RfcPrivateKey = Base64Url.EncodeToString(Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a"));
    private static readonly string RfcPublicKey = Base64Url.EncodeToString(Convert.FromHexString("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a"));

    [Theory]
    [InlineData("", "www.example.org:443", "www.example.org")]
    [InlineData("xtls-rprx-vision", "www.example.org:443", "www.example.org,example.org")]
    [InlineData(null, "WWW.Example.COM.:443", "www.example.com")]
    // 本机 Nginx、Unix 套接字或 IP 做目标时没有域名可比，只检查格式。
    [InlineData(null, "127.0.0.1:8443", "my.example.com")]
    [InlineData(null, "[::1]:8443", "my.example.com")]
    [InlineData(null, "localhost:8443", "my.example.com")]
    [InlineData(null, "8443", "my.example.com")]
    [InlineData(null, "/dev/shm/nginx.sock", "my.example.com")]
    [InlineData(null, "@nginx", "my.example.com")]
    public void Validate_AcceptsUsableSettings(string? flow, string target, string serverNames)
        => Assert.Empty(RealitySettingsRules.Validate(flow, target, serverNames));

    [Theory]
    [InlineData("xtls-rprx-vision-udp443", "客户端的写法")]
    [InlineData("XTLS-RPRX-VISION-UDP443", "客户端的写法")]
    [InlineData("xtls-rprx-direct", "只能是 xtls-rprx-vision")]
    [InlineData("none", "只能是 xtls-rprx-vision")]
    public void Validate_RejectsFlowsTheXrayServerRefuses(string flow, string expected)
    {
        var error = Assert.Single(RealitySettingsRules.Validate(flow, "www.example.org:443", "www.example.org"));
        Assert.Contains(expected, error);
    }

    [Theory]
    // SNI 是 apple，目标却是 Google。
    [InlineData("dl.google.com:443", "www.apple.com,www.cloudflare.com")]
    // 只把目标域名补到后面也不行：链接用的是第一项。
    [InlineData("dl.google.com:443", "www.apple.com,dl.google.com")]
    public void Validate_RejectsLinkSniThatTheTargetDoesNotServe(string target, string serverNames)
    {
        var error = Assert.Single(RealitySettingsRules.Validate(null, target, serverNames));
        Assert.Contains("第一项要和 Target 的域名一致", error);
        Assert.Contains("www.apple.com", error);
    }

    [Theory]
    [InlineData("", "example.com", "Target 不能为空")]
    [InlineData("www.example.com", "www.example.com", "Target 格式不对")]
    [InlineData("https://www.example.com:443", "www.example.com", "Target 格式不对")]
    [InlineData("www.example.com:0", "www.example.com", "Target 格式不对")]
    [InlineData("www.example.com:70000", "www.example.com", "Target 格式不对")]
    [InlineData("::1:443", "www.example.com", "Target 格式不对")]
    [InlineData("www.example.com:443", "", "Server Names 不能为空")]
    [InlineData("www.example.com:443", "*.example.com", "不是域名")]
    [InlineData("www.example.com:443", "www.example.com:443", "不是域名")]
    [InlineData("www.example.com:443", "1.2.3.4", "不是域名")]
    public void Validate_RejectsMalformedValues(string target, string serverNames, string expected)
        => Assert.Contains(RealitySettingsRules.Validate(null, target, serverNames), e => e.Contains(expected));

    [Fact]
    public void ShippedTemplate_ListensOn443_WithoutSharedKeysOrTarget()
    {
        var file = new DefaultBootstrapTemplateFile();
        var template = file.Read();

        var vless = JsonNode.Parse(template)!["inbounds"]!.AsArray().First(n => n?["tag"]?.GetValue<string>() == "inbound-vless")!;
        Assert.Equal(443, vless["port"]!.GetValue<int>());
        var reality = vless["streamSettings"]!["realitySettings"]!.AsObject();
        foreach (var field in new[] { "privateKey", "shortIds", "serverNames", "target", "dest" })
            Assert.False(reality.ContainsKey(field));
    }

    [Fact]
    public async Task Keypair_AutoIsFresh_AndManualDerivesPublicKey()
    {
        var ct = TestContext.Current.CancellationToken;
        var keys = new RealityKeypairGenerator();
        var first = await keys.GenerateAsync(ct);
        Assert.NotEqual(first, await keys.GenerateAsync(ct));
        Assert.Equal(first, RealityKeypairGenerator.FromPrivateKey(first.PrivateKey));
        Assert.Equal(RfcPublicKey, RealityKeypairGenerator.FromPrivateKey(RfcPrivateKey).PublicKey);
        Assert.Throws<FormatException>(() => RealityKeypairGenerator.FromPrivateKey("invalid"));
        Assert.Throws<FormatException>(() => RealityKeypairGenerator.FromPrivateKey(new string('!', 43)));
    }

    [Fact]
    public void TemplateFile_ResolvesRelativePathsAgainstTheAppDirectory()
    {
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, DefaultBootstrapTemplateFile.FileName), new DefaultBootstrapTemplateFile().Path);
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "data", "my-template.json"),
            new DefaultBootstrapTemplateFile(Path.Combine("data", "my-template.json")).Path);
        var absolute = Path.Combine(Path.GetTempPath(), "elsewhere.json");
        Assert.Equal(absolute, DefaultBootstrapTemplateFile.FromConfiguration(Configuration(absolute)).Path);
    }

    [Fact]
    public void TemplateFile_ExplainsWhatIsWrong()
    {
        using var dir = new TempDirectory();
        var missing = new DefaultBootstrapTemplateFile(Path.Combine(dir.Path, "missing.json"));
        Assert.Contains(missing.Path, Assert.Throws<InvalidOperationException>(missing.Read).Message);

        var broken = dir.Write("broken.json", "{ \"inbounds\": [ ");
        Assert.Contains("不是合法 JSON", Assert.Throws<InvalidOperationException>(broken.Read).Message);

        var noReality = dir.Write("no-reality.json", """{"inbounds":[{"tag":"inbound-vless","protocol":"vless","port":443}]}""");
        Assert.Contains("realitySettings", Assert.Throws<InvalidOperationException>(noReality.Read).Message);
    }

    [Fact]
    public async Task Seed_LeavesFreshDatabaseEmpty_AndRejectsPartialSetup()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);

        var runner = new SeedRunner(db, NullLogger<SeedRunner>.Instance);
        Assert.False(await runner.RunAsync(ct));
        Assert.False(await db.Users.AnyAsync(ct));
        Assert.False(await db.GatewayConfigs.AnyAsync(ct));
        Assert.False(await db.Protocols.AnyAsync(ct));
        db.Protocols.AddRange(SeedRunner.CreateProtocols());
        await db.SaveChangesAsync(ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(ct));
    }

    private static IConfiguration Configuration(string templatePath)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [DefaultBootstrapTemplateFile.PathSettingKey] = templatePath })
            .Build();

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "exitlink-template-tests", Guid.NewGuid().ToString("N"))).FullName;

        public DefaultBootstrapTemplateFile Write(string name, string content)
        {
            var path = System.IO.Path.Combine(Path, name);
            File.WriteAllText(path, content);
            return new DefaultBootstrapTemplateFile(path);
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
