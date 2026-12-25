using ExitLink.Domain.Enums;

namespace ExitLink.Domain.Entities;

public class Protocol
{
    public long Id { get; set; }
    public ProtocolCode Code { get; set; }
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// 与 Bootstrap 模板中入站 tag 一致（如 inbound-vless / inbound-vmess / inbound-socks）。
    /// </summary>
    public string InboundTag { get; set; } = string.Empty;

    /// <summary>
    /// 客户端链接端口。VLESS/VMess/SOCKS 实际监听端口以模板为准、这里跟着对齐（TemplateProtocolPorts）。
    /// </summary>
    public int InboundPort { get; set; }

    /// <summary>
    /// 链接模板，只有 VlessLinkBuilder 使用。占位符：${uuid} ${host} ${port} ${remark} ${pbk} ${sid} ${sni} ${spx} ${flow}。
    /// </summary>
    public string LinkTemplate { get; set; } = string.Empty;

    /// <summary>
    /// 协议级附加配置（JSON）。目前只读 VMess 的 alterId/security；Reality 参数在 GatewayConfig。
    /// </summary>
    public string SettingsJson { get; set; } = "{}";

    public bool Enabled { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
