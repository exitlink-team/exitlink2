namespace ExitLink.Domain.Entities;

/// <summary>
/// 订阅令牌。客户端用 <c>/sub/{token}</c> 拉取链接列表（base64），
/// <c>/sub/{token}/clash</c> 拉取 Clash/mihomo 配置，无需登录面板。
/// </summary>
public class SubscriptionToken
{
    public long Id { get; set; }

    /// <summary>URL 里那串随机值（32 位十六进制）。</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>备注 / 客户名，只用于面板识别。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>只包含这个节点；空表示包含全部启用节点。</summary>
    public long? IpEntryId { get; set; }

    public bool Enabled { get; set; } = true;

    public int Hits { get; set; }

    public DateTime? LastUsedAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
