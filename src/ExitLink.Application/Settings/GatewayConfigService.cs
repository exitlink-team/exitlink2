using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Crypto;
using ExitLink.Application.Data;
using ExitLink.Application.IpPool;
using ExitLink.Domain.Enums;

namespace ExitLink.Application.Settings;

public sealed class GatewayConfigService(
    AppDbContext db,
    IXrayConfigManager configManager,
    IRealityKeypairGenerator keypairGen,
    DefaultBootstrapTemplateFile? defaultTemplate = null) : IGatewayConfigService
{
    public async Task<GatewayConfigDto> GetAsync(CancellationToken ct)
    {
        var cfg = await db.GatewayConfigs.AsNoTracking().OrderBy(g => g.Id).FirstAsync(ct);
        var enabled = await db.Protocols.AsNoTracking().Where(p => p.Enabled).Select(p => p.Code).ToListAsync(ct);
        return new GatewayConfigDto(
            cfg.RealityPrivateKey, cfg.RealityPublicKey, cfg.RealityShortIds, cfg.RealityDest,
            cfg.RealityServerNames, cfg.RealityFlow, cfg.RealitySpx, cfg.PublicHost,
            cfg.BootstrapTemplate, cfg.UpdatedAt,
            enabled.Contains(ProtocolCode.Vless), enabled.Contains(ProtocolCode.Vmess), enabled.Contains(ProtocolCode.Socks));
    }

    public async Task UpdateAsync(GatewayConfigDto dto, CancellationToken ct)
    {
        // Blazor 的作用域可持续整个会话，不能沿用上一次编辑时跟踪的网关实体。
        db.ChangeTracker.Clear();
        var shortIds = NormalizeCsv(dto.RealityShortIds);
        var publicKey = dto.RealityPublicKey.Trim();
        if (dto.VlessEnabled)
        {
            RealitySettingsRules.EnsureValid(dto.RealityFlow, dto.RealityDest, dto.RealityServerNames);
            // 首次安装如果跳过 REALITY，之后启用 VLESS 时也不能下发空密钥或不匹配的公钥。
            if (string.IsNullOrWhiteSpace(dto.RealityPrivateKey))
                throw new InvalidOperationException("开启 VLESS 前请先生成密钥对或填写 REALITY 私钥。");
            publicKey = RealityKeypairGenerator.FromPrivateKey(dto.RealityPrivateKey).PublicKey;
            if (shortIds.Length == 0) shortIds = RealityKeypairGenerator.NewShortId();
            if (shortIds.Split(',').Any(id => id.Length > 16 || id.Length % 2 != 0 || !id.All(char.IsAsciiHexDigit)))
                throw new InvalidOperationException("Short ID 应为偶数位的十六进制，长度为 2–16 个字符。");
        }
        var publicHost = NormalizePublicHost(dto.PublicHost);
        var cfg = await db.GatewayConfigs.OrderBy(g => g.Id).FirstAsync(ct);
        if (cfg.UpdatedAt != dto.UpdatedAt) throw new InvalidOperationException("设置已被修改，请刷新页面后重试。");
        var template = string.IsNullOrWhiteSpace(dto.BootstrapTemplate) ? cfg.BootstrapTemplate : dto.BootstrapTemplate;
        var protocols = await db.Protocols.ToListAsync(ct);
        var enabled = protocols.Where(p => p.Code switch
        {
            ProtocolCode.Vless => dto.VlessEnabled,
            ProtocolCode.Vmess => dto.VmessEnabled,
            ProtocolCode.Socks => dto.SocksEnabled,
            _ => false
        }).ToList();
        TemplateProtocolPorts.ValidateEnabled(enabled, template);
        if (dto.SocksEnabled && !protocols.Any(p => p.Code == ProtocolCode.Socks && p.Enabled))
            await SocksUserNames.LoadActiveAsync(db, ct);

        foreach (var protocol in protocols)
        {
            var isEnabled = enabled.Contains(protocol);
            if (protocol.Enabled == isEnabled) continue;
            protocol.Enabled = isEnabled;
            protocol.UpdatedAt = DateTime.UtcNow;
        }
        TemplateProtocolPorts.Align(protocols, template);
        cfg.RealityPrivateKey = dto.RealityPrivateKey.Trim();
        cfg.RealityPublicKey = publicKey;
        cfg.RealityShortIds = shortIds;
        cfg.RealityDest = dto.RealityDest.Trim();
        cfg.RealityServerNames = NormalizeCsv(dto.RealityServerNames);
        cfg.RealityFlow = RealitySettingsRules.NormalizeFlow(dto.RealityFlow);
        cfg.RealitySpx = string.IsNullOrWhiteSpace(dto.RealitySpx) ? "/" : dto.RealitySpx.Trim();
        cfg.PublicHost = publicHost;
        cfg.BootstrapTemplate = template;
        db.ChangeTracker.DetectChanges();
        var restart = db.Entry(cfg).Properties.Any(p => p.IsModified && p.Metadata.Name != nameof(cfg.PublicHost)) ||
            protocols.Any(p => db.Entry(p).State == EntityState.Modified);
        if (!restart && !db.Entry(cfg).Property(g => g.PublicHost).IsModified) return;
        cfg.UpdatedAt = DateTime.UtcNow;
        try
        {
            if (restart) await configManager.ApplyAsync(db, ct);
            else await db.SaveChangesAsync(ct);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<RealityKeypair> GenerateKeypairAsync(CancellationToken ct)
    {
        var kp = await keypairGen.GenerateAsync(ct);
        return new RealityKeypair(kp.PrivateKey, kp.PublicKey);
    }

    public async Task<string> ResetTemplateToDefaultAsync(CancellationToken ct)
    {
        // 只换模板，后台 REALITY 设置不动：生成启动配置时后台的值照样覆盖模板里那几项，密钥和链接都不变。
        var source = defaultTemplate ?? new DefaultBootstrapTemplateFile();
        var content = source.Read();
        var dto = await GetAsync(ct);
        await UpdateAsync(dto with { BootstrapTemplate = content }, ct);
        return content;
    }

    internal static string? NormalizePublicHost(string? host)
    {
        host = host?.Trim();
        if (string.IsNullOrWhiteSpace(host)) return null;
        if (host.Length > 255)
            throw new InvalidOperationException("统一对外入口地址不能超过 255 个字符");
        if (host.Contains("://", StringComparison.Ordinal) || host.Any(char.IsWhiteSpace) || host.Contains('/'))
            throw new InvalidOperationException("统一对外入口地址格式不正确，请只填写域名或 IP，不要带 http://、路径或端口");

        if (host.StartsWith('[') || host.EndsWith(']'))
        {
            if (host.Length > 2 && host.StartsWith('[') && host.EndsWith(']') &&
                IPAddress.TryParse(host[1..^1], out var bracketedIp) && bracketedIp.AddressFamily == AddressFamily.InterNetworkV6)
            {
                return $"[{bracketedIp}]";
            }

            throw new InvalidOperationException("IPv6 对外入口地址请使用 [::1] 这种括号格式");
        }

        if (host.Contains(':'))
        {
            if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
                return $"[{ip}]";

            throw new InvalidOperationException("统一对外入口地址不要包含端口，端口由协议配置决定");
        }

        return IPAddress.TryParse(host, out _) || Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4
            ? host
            : throw new InvalidOperationException("统一对外入口地址格式不正确，请填写有效域名或 IP");
    }

    private static string NormalizeCsv(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        return string.Join(",", s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
