namespace ExitLink.Domain.Entities;

/// <summary>IP 库存段的类型。原生 = 运营商直采未做任何标记；广播 = 上游广播段；动态 = 可轮换池；机房 = IDC。</summary>
public static class IpStockTypes
{
    public const string Native = "native";
    public const string Broadcast = "broadcast";
    public const string Dynamic = "dynamic";
    public const string Idc = "idc";

    public static readonly (string Key, string Label)[] All =
    [
        (Native, "原生 IP"),
        (Broadcast, "广播 IP"),
        (Dynamic, "动态 IP"),
        (Idc, "机房 IP")
    ];

    public static string Label(string? key) => All.FirstOrDefault(x => x.Key == key).Label ?? "未知";
}

public static class IpStockStatus
{
    /// <summary>可售。</summary>
    public const int Available = 0;
    /// <summary>已售给客户。</summary>
    public const int Sold = 1;
    /// <summary>停用（不进库存、不可分配）。</summary>
    public const int Disabled = 2;
    /// <summary>被订单锁定，等待收款确认。</summary>
    public const int Locked = 3;

    public static string Label(int s) => s switch
    {
        Available => "可售",
        Sold => "已售",
        Disabled => "停用",
        Locked => "锁定",
        _ => "未知"
    };
}

public static class IpOrderStatus
{
    public const string Pending = "pending";     // 待支付
    public const string Paid = "paid";           // 已收款，待分配
    public const string Active = "active";       // 已开通
    public const string Short = "short";         // 库存不足，待处理
    public const string Cancelled = "cancelled";  // 已取消

    public static string Label(string? s) => s switch
    {
        Pending => "待支付",
        Paid => "待开通",
        Active => "已开通",
        Short => "库存不足",
        Cancelled => "已取消",
        _ => "未知"
    };
}

/// <summary>
/// IP 库存段。只按 C 段（/24）建段：客户侧只能看到并指定到 C 段，D 段（主机位）永远由系统分配后才知道。
/// </summary>
public class IpSegment
{
    public long Id { get; set; }

    /// <summary>归一化后的 C 段，例如 45.1.0.0/24。唯一。</summary>
    public string Cidr { get; set; } = string.Empty;

    /// <summary>IpStockTypes 之一。</summary>
    public string IpType { get; set; } = IpStockTypes.Native;

    /// <summary>对外展示的区域，例如「美国·洛杉矶」。</summary>
    public string Region { get; set; } = string.Empty;

    /// <summary>运营商，例如 Telecom / HKT / 移动。</summary>
    public string Operator { get; set; } = string.Empty;

    public string? Asn { get; set; }
    public string? Note { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>单个可售 IP。地址全局唯一，避免同一 IP 在两个段里被卖两次。</summary>
public class IpStockIp
{
    public long Id { get; set; }
    public long SegmentId { get; set; }

    public string Address { get; set; } = string.Empty;

    /// <summary>IpStockStatus。</summary>
    public int Status { get; set; } = IpStockStatus.Available;

    public long? CustomerId { get; set; }
    public long? OrderId { get; set; }

    public DateTime? SoldAt { get; set; }
    public DateTime? ExpiresAt { get; set; }

    public int Port { get; set; } = 1080;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? Note { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>可售商品：类型 + 区域 + 计费口径 + 价格。</summary>
public class IpProduct
{
    public long Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>IpStockTypes。</summary>
    public string IpType { get; set; } = IpStockTypes.Native;

    /// <summary>区域筛选，空表示全部区域。</summary>
    public string? Region { get; set; }

    /// <summary>per_ip_month / per_segment_month / per_gb。</summary>
    public string Billing { get; set; } = "per_ip_month";

    /// <summary>单价（分）。按 IP 月付时是每个 IP 每月；按段时是每段每月；按 GB 时是每 GB。</summary>
    public int PriceCents { get; set; }

    public int MinQty { get; set; } = 1;
    public int MaxQty { get; set; } = 256;
    public int Months { get; set; } = 1;
    public int BandwidthMbps { get; set; } = 20;
    public int Concurrency { get; set; } = 50;

    /// <summary>下单即开通（月结/信用客户）；关掉则等后台确认收款后再自动分配。</summary>
    public bool InstantDelivery { get; set; }

    public bool Enabled { get; set; } = true;
    public int Sort { get; set; }
    public string? Description { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>客户下的购买单。分配成功的 IP 明细写 IpOrderItem。</summary>
public class IpOrder
{
    public long Id { get; set; }
    public string OrderNo { get; set; } = string.Empty;
    public long AccountId { get; set; }
    public long CustomerId { get; set; }
    public long ProductId { get; set; }

    public string IpType { get; set; } = IpStockTypes.Native;
    public string? Region { get; set; }
    public int Qty { get; set; }
    public int Months { get; set; } = 1;
    public int UnitPriceCents { get; set; }
    public int AmountCents { get; set; }

    /// <summary>auto = 系统自动挑；cidr = 客户指定 C 段。</summary>
    public string Mode { get; set; } = "auto";
    public string? RequestedCidr { get; set; }

    /// <summary>IpOrderStatus。</summary>
    public string Status { get; set; } = IpOrderStatus.Pending;

    public string? Remark { get; set; }
    public string? FailReason { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? PaidAt { get; set; }
    public DateTime? ProvisionedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
}

public class IpOrderItem
{
    public long Id { get; set; }
    public long OrderId { get; set; }
    public long IpStockIpId { get; set; }
    public string Address { get; set; } = string.Empty;
    public DateTime? ExpiresAt { get; set; }
    public int PriceCents { get; set; }
}

/// <summary>门户（官网）客户账号。和面板员工账号完全分开，只能进 /store 下的页面。</summary>
public class PortalAccount
{
    public long Id { get; set; }
    public long CustomerId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string? Phone { get; set; }
    public string PasswordHash { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastLoginAt { get; set; }
}
