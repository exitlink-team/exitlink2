using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ExitLink.Application.LinkBuilders;
using ExitLink.Application.Settings;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;

namespace ExitLink.Application.Data;

public sealed class SeedRunner(AppDbContext db, ILogger<SeedRunner> log, DefaultBootstrapTemplateFile? defaultTemplate = null)
{
    // 只有首次向导才能创建管理员、网关和协议。部分缺失的数据不能当作新安装。
    public async Task<bool> RunAsync(CancellationToken ct = default)
    {
        var users = await db.Users.CountAsync(ct);
        var gateways = await db.GatewayConfigs.CountAsync(ct);
        var protocols = await db.Protocols.CountAsync(ct);
        if (users == 0 && gateways == 0 && protocols == 0 && !await db.IpEntries.AnyAsync(ct))
            return false;
        if (users != 1 || gateways != 1 || (protocols != 3 && protocols != 5))
            throw new InvalidOperationException("初始化数据不完整，请检查数据库或从备份恢复。");

        // 3 = 旧版（VLESS/VMess/SOCKS）安装：补上 HTTP/HTTPS 协议行，并把新入站并进已保存的模板。
        await UpgradeProtocolsAsync(ct);
        await AlignProtocolPortsWithTemplateAsync(ct);
        return true;
    }

    private async Task UpgradeProtocolsAsync(CancellationToken ct)
    {
        var exists = await db.Protocols.Select(p => p.Code).ToListAsync(ct);
        var missing = CreateProtocols().Where(p => !exists.Contains(p.Code)).ToList();
        if (missing.Count == 0) return;

        var gateway = await db.GatewayConfigs.OrderBy(g => g.Id).FirstAsync(ct);
        gateway.BootstrapTemplate = MergeTemplateInbounds(gateway.BootstrapTemplate, missing);
        db.Protocols.AddRange(missing);
        await db.SaveChangesAsync(ct);
        log.LogWarning("Protocols {Codes} added by upgrade; enable them in 运行设置 to start listening.",
            string.Join(", ", missing.Select(p => p.Code)));
    }

    /// <summary>
    /// 把默认模板里缺失的入站补进已保存的模板。只追加，不覆盖用户改过的端口和既有入站。
    /// </summary>
    private string MergeTemplateInbounds(string template, IReadOnlyCollection<Protocol> protocols)
    {
        if (string.IsNullOrWhiteSpace(template)) return template;
        JsonNode? root;
        JsonNode? defaults;
        try
        {
            root = JsonNode.Parse(template);
            defaults = JsonNode.Parse((defaultTemplate ?? new DefaultBootstrapTemplateFile()).Read());
        }
        catch (Exception ex) when (ex is JsonException or IOException or FileNotFoundException)
        {
            log.LogWarning("Skip bootstrap template merge: {Message}", ex.Message);
            return template;
        }

        if (root?["inbounds"] is not JsonArray inbounds || defaults?["inbounds"] is not JsonArray defaultInbounds)
            return template;

        var existingTags = inbounds.OfType<JsonObject>()
            .Select(n => n["tag"]?.GetValue<string>())
            .Where(t => t is not null)
            .ToHashSet(StringComparer.Ordinal);

        var added = false;
        foreach (var protocol in protocols)
        {
            var tag = protocol.InboundTag;
            if (existingTags.Contains(tag)) continue;
            var source = defaultInbounds.OfType<JsonObject>()
                .FirstOrDefault(n => string.Equals(n["tag"]?.GetValue<string>(), tag, StringComparison.Ordinal));
            if (source is null) continue;
            inbounds.Add(source.DeepClone());
            added = true;
        }

        return added ? root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) : template;
    }

    private async Task AlignProtocolPortsWithTemplateAsync(CancellationToken ct)
    {
        var template = await db.GatewayConfigs.AsNoTracking()
            .OrderBy(g => g.Id)
            .Select(g => g.BootstrapTemplate)
            .FirstOrDefaultAsync(ct);
        var changes = TemplateProtocolPorts.Align(await db.Protocols.ToListAsync(ct), template);
        if (changes.Count == 0) return;

        await db.SaveChangesAsync(ct);
        foreach (var change in changes)
            log.LogWarning("Protocol {Code} link port {From} is not a port the bootstrap template listens on; aligned to {To}.",
                change.Code, change.From, change.To);
    }

    public static Protocol[] CreateProtocols() =>
        [
            new Protocol
            {
                Code = ProtocolCode.Vless,
                DisplayName = "VLESS Reality",
                InboundTag = "inbound-vless",
                InboundPort = 443,
                // Reality 参数（pbk/sid/sni/spx/flow）从 GatewayConfig 注入，模板里全部用占位符
                LinkTemplate = VlessLinkBuilder.DefaultTemplate,
                SettingsJson = "{}"
            },
            new Protocol
            {
                Code = ProtocolCode.Vmess,
                DisplayName = "VMess",
                InboundTag = "inbound-vmess",
                InboundPort = 10086,
                LinkTemplate = "vmess://${b64}",
                SettingsJson = """{"alterId":0,"security":"auto","network":"tcp"}"""
            },
            new Protocol
            {
                Code = ProtocolCode.Socks,
                DisplayName = "SOCKS5",
                InboundTag = "inbound-socks",
                InboundPort = 5001,
                LinkTemplate = "socks://${b64user}@${host}:${port}#${remark}",
                SettingsJson = """{"auth":"password","udp":true}""",
                // SOCKS inbound 不支持 AlterInbound(UserManager)，运行时账号通过 gRPC RemoveInbound + AddInbound 重建。
                Enabled = true
            },
            new Protocol
            {
                Code = ProtocolCode.Http,
                DisplayName = "HTTP",
                InboundTag = "inbound-http",
                InboundPort = 8080,
                LinkTemplate = "http://${user}:${pass}@${host}:${port}#${remark}",
                SettingsJson = """{"allowTransparent":false}""",
                // HTTP 入站同上：账号通过 gRPC 整入站重建，不做 AlterInbound。
                Enabled = false
            },
            new Protocol
            {
                Code = ProtocolCode.Https,
                DisplayName = "HTTPS",
                InboundTag = "inbound-https",
                InboundPort = 8443,
                LinkTemplate = "https://${user}:${pass}@${host}:${port}#${remark}",
                // certFile/keyFile 留空表示使用 data/proxy-tls 下自动生成的自签证书。
                SettingsJson = """{"allowTransparent":false,"certFile":"","keyFile":""}""",
                Enabled = false
            }
        ];
}
