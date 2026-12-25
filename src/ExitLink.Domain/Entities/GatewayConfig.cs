namespace ExitLink.Domain.Entities;

/// <summary>
/// 网关基础设施级配置（Reality 密钥、SNI 伪装目标等）。
/// 单例：表里固定一行 Id=1，由首次启动向导初始化。
/// </summary>
public class GatewayConfig
{
    public long Id { get; set; }

    // === Reality (VLESS) ===

    /// <summary>x25519 私钥（仅服务端用，注入到 inbound-vless.realitySettings.privateKey）。</summary>
    public string RealityPrivateKey { get; set; } = string.Empty;

    /// <summary>x25519 公钥（派生自私钥，用于客户端 VLESS 链接的 pbk 参数）。</summary>
    public string RealityPublicKey { get; set; } = string.Empty;

    /// <summary>Reality short IDs，逗号分隔（例 "a1b2c3d4,e5f60718"）。</summary>
    public string RealityShortIds { get; set; } = string.Empty;

    /// <summary>Reality target（流量伪装的真实目标，例 "example.org:443"），生成时同时写进 target 和 dest。</summary>
    public string RealityDest { get; set; } = string.Empty;

    /// <summary>Reality serverNames，逗号分隔。第一项写进客户端链接做 SNI，必须和 target 的域名一致（保存时校验）。</summary>
    public string RealityServerNames { get; set; } = string.Empty;

    /// <summary>VLESS flow，服务端只能是 "xtls-rprx-vision"（保存时校验）。</summary>
    public string RealityFlow { get; set; } = "xtls-rprx-vision";

    /// <summary>Reality shortPath（spx），例 "/"。</summary>
    public string RealitySpx { get; set; } = "/";

    // === 客户端链接默认 host（生成链接时的 ${host} 替换） ===

    /// <summary>对外服务的 host / IP，写到客户端链接的 @host:port 部分。空时自动取本机服务器 IP（见 IpEntryService.ResolveClientHostAsync）。</summary>
    public string? PublicHost { get; set; }

    public string BootstrapTemplate { get; set; } = "{}";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
