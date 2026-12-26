using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ExitLink.Application.Data;
using ExitLink.Application.LinkBuilders;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

/// <summary>appsettings 的 ClientLink:VlessPort 只改 VLESS 链接端口；不填时链接端口照旧跟随模板（协议表）。</summary>
public sealed class ClientLinkPortTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VlessLink_DefaultsUseOrderedRealityParametersAndKeepDashAlias(bool legacy)
    {
        var protocol = legacy
            ? LegacyVlessProtocol(443)
            : SeedRunner.CreateProtocols().Single(p => p.Code == ProtocolCode.Vless);
        var storedTemplate = protocol.LinkTemplate;

        var link = BuildLink(protocol, new VlessLinkBuilder(), "US");

        Assert.Equal("vless://11111111-1111-4111-8111-111111111111@entry.example.test:443" +
            "?encryption=none&flow=xtls-rprx-vision&security=reality&sni=cover.example.test" +
            "&fp=chrome&pbk=pbk&sid=a1b2c3d4&spx=%2F&type=tcp&headerType=none#US-203.0.113.1", link);
        Assert.Equal(storedTemplate, protocol.LinkTemplate);
    }

    [Fact]
    public void VlessLink_PreservesCustomTemplateOrderAndAlias()
    {
        var protocol = LegacyVlessProtocol(443);
        protocol.LinkTemplate = "vless://${uuid}@${host}:${port}?type=tcp&encryption=none&flow=${flow}#${remark}";

        var link = BuildLink(protocol, new VlessLinkBuilder(), "US");

        Assert.EndsWith("?type=tcp&encryption=none&flow=xtls-rprx-vision#US-203.0.113.1", link);
    }

    [Fact]
    public void VlessLink_UsesConfiguredPort_AndLeavesTheListenPortAlone()
    {
        var protocol = LegacyVlessProtocol(inboundPort: 20168);

        var link = BuildLink(protocol, new VlessLinkBuilder(Options.Create(new ClientLinkOptions { VlessPort = 8443 })));

        Assert.Equal(8443, new Uri(link).Port);
        Assert.Equal(20168, protocol.InboundPort);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public void VlessLink_FollowsTheTemplatePort_WhenNoPortIsConfigured(int? configured)
    {
        var link = BuildLink(LegacyVlessProtocol(inboundPort: 443), new VlessLinkBuilder(Options.Create(new ClientLinkOptions { VlessPort = configured })));

        Assert.Equal(443, new Uri(link).Port);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(65535, true)]
    [InlineData(-1, false)]
    [InlineData(65536, false)]
    public void ConfiguredPort_MustBeEmptyZeroOrAValidPort(int? port, bool valid)
    {
        // Program.cs 用 ValidateDataAnnotations + ValidateOnStart，规则就是这个特性，写错端口 Portal 起不来。
        var options = new ClientLinkOptions { VlessPort = port };
        var errors = new List<ValidationResult>();

        Assert.Equal(valid, Validator.TryValidateObject(options, new ValidationContext(options), errors, validateAllProperties: true));
        if (!valid) Assert.Contains("ClientLink:VlessPort", Assert.Single(errors).ErrorMessage);
    }

    [Fact]
    public void ShippedAppSettings_KeepsLinksFollowingTheTemplate()
    {
        // 网关多处部署共用这份 appsettings.json：默认必须是不填（JSON null 也要能正常绑定，不能让启动失败）。
        // 直接读源码里的文件：测试输出目录里的 appsettings.json 可能被别的项目覆盖。
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(FindRepoRoot(), "src", "ExitLink.Web", "appsettings.json"), optional: false)
            .Build();

        var options = configuration.GetSection(ClientLinkOptions.SectionName).Get<ClientLinkOptions>();

        Assert.NotNull(options);
        Assert.Null(options.VlessPort);
    }

    [Theory]
    [InlineData("8443", 8443)]
    [InlineData(null, 20168)]
    public void Registry_GivesTheVlessBuilderThePortFromConfiguration(string? configured, int expectedPort)
    {
        // 与 Program.cs 的注册方式一致：VlessLinkBuilder 由容器创建时要拿到 ClientLink 配置，而不是落到构造函数默认值。
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ClientLink:VlessPort"] = configured })
            .Build();
        var services = new ServiceCollection();
        services.AddOptions<ClientLinkOptions>().Bind(configuration.GetSection(ClientLinkOptions.SectionName)).ValidateDataAnnotations();
        services.AddScoped<LinkBuilderRegistry>();
        services.AddScoped<ILinkBuilder, VlessLinkBuilder>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var builder = scope.ServiceProvider.GetRequiredService<LinkBuilderRegistry>().Resolve(ProtocolCode.Vless);

        Assert.Equal(expectedPort, new Uri(BuildLink(LegacyVlessProtocol(inboundPort: 20168), builder)).Port);
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ExitLink.slnx"))) return dir.FullName;
        }
        throw new InvalidOperationException("找不到仓库根目录（ExitLink.slnx）。");
    }

    private static Protocol LegacyVlessProtocol(int inboundPort) => new()
    {
        Code = ProtocolCode.Vless,
        InboundTag = "inbound-vless",
        InboundPort = inboundPort,
        LinkTemplate = "vless://${uuid}@${host}:${port}?encryption=none&security=reality&sni=${sni}&fp=chrome&pbk=${pbk}&sid=${sid}&spx=${spx}&type=tcp&headerType=none&flow=${flow}#${remark}"
    };

    private static string BuildLink(Protocol protocol, ILinkBuilder builder, string? countryCode = null)
    {
        var entry = new IpEntry { Id = 1, Uuid = "11111111111141118111111111111111", Address = "203.0.113.1" };
        var gateway = new GatewayConfig { RealityPublicKey = "pbk", RealityShortIds = "a1b2c3d4", RealityServerNames = "cover.example.test" };
        return builder.Build(entry, new IpEntryProtocol { Protocol = protocol }, gateway, "entry.example.test", countryCode);
    }
}
