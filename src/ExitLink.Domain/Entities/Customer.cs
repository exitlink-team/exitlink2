namespace ExitLink.Domain.Entities;

/// <summary>
/// 客户：一台面板可以卖给多个客户，节点挂在客户名下。
/// Token 是客户自己的自助页地址（/me/{Token}），只读、可随时重置。
/// </summary>
public class Customer
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Note { get; set; }

    /// <summary>客户分组/标签（例：门店、试用、批发），用于筛选和按组批量续费。</summary>
    public string? GroupName { get; set; }

    /// <summary>自助页 token，泄露等于用量公开，面板里可以一键重置。</summary>
    public string Token { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>是否发自助地址；关掉后 /me/{Token} 直接 404，适合只走订阅链接的客户。</summary>
    public bool SelfServiceEnabled { get; set; } = true;

    /// <summary>该客户的总配额（字节，所有节点合计），空表示按节点各自算。</summary>
    public long? QuotaBytes { get; set; }

    /// <summary>客户级到期日（整单到期），空表示只看各节点的到期。批量设到期写这里。</summary>
    public DateTime? ExpiresAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
