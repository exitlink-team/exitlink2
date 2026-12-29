using ExitLink.Domain.Enums;

namespace ExitLink.Domain.Entities;

public class IpEntry
{
    public long Id { get; set; }
    public string Address { get; set; } = string.Empty;
    public int Port { get; set; }
    public string SocksUser { get; set; } = string.Empty;
    public string SocksPass { get; set; } = string.Empty;
    public OutboundMode OutboundMode { get; set; } = OutboundMode.Socks5Landing;
    public string Uuid { get; set; } = string.Empty;
    /// <summary>仅供没有上游账号的本机直出节点使用。</summary>
    public string InboundPassword { get; set; } = string.Empty;
    public EntryStatus Status { get; set; } = EntryStatus.Enabled;
    public ApplyState AppliedState { get; set; } = ApplyState.NotApplied;
    public DateTime? AppliedAt { get; set; }
    public int FailureCount { get; set; }
    public string? LastError { get; set; }
    public string? Remark { get; set; }

    /// <summary>分组 / 标签（客户名、国家、套餐名都行）。批量按组套用到期、配额用。</summary>
    public string? GroupName { get; set; }

    /// <summary>
    /// 该节点的上行限速（Mbps），空表示不限。开启后 Xray 给这个节点的出站打独立 fwmark，
    /// 由宿主机的 tc 脚本按 mark 分桶整形（面板只能生成脚本，容器里没有 NET_ADMIN）。
    /// </summary>
    public int? RateLimitMbps { get; set; }

    // === 运维扩展（v1.2） ===

    /// <summary>到期时间（UTC）。到期后巡检器自动停用节点，空表示长期有效。</summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary>流量配额（字节，上行+下行）。累计用量超过后自动停用，空表示不限。</summary>
    public long? QuotaBytes { get; set; }

    /// <summary>被系统自动停用时的原因（到期 / 超额 / 上游失败），手动改动状态时清空。</summary>
    public string? AutoDisabledReason { get; set; }

    /// <summary>最近一次上游连通性巡检时间（UTC）。</summary>
    public DateTime? LastHealthAt { get; set; }

    /// <summary>上游连续失败次数，成功一次即清零。</summary>
    public int HealthFailures { get; set; }

    /// <summary>最近一次巡检失败原因。</summary>
    public string? HealthError { get; set; }

    /// <summary>开启后：上游连续失败达到阈值时自动停用该节点（摘除）；关闭时只告警不动状态。</summary>
    public bool AutoRemoveOnFailure { get; set; }

    // === 节点检测（v1.7） ===

    /// <summary>最近一次「检测」时间（UTC）。手动点检测、全部检测、后台巡检都会刷新。</summary>
    public DateTime? LastProbeAt { get; set; }

    /// <summary>最近一次检测结果：true 可用、false 不可用、null 从未检测。</summary>
    public bool? LastProbeOk { get; set; }

    /// <summary>最近一次检测的端到端耗时（毫秒，TCP 建连 + 握手/认证 + 出网目标连通）。</summary>
    public int? LastProbeLatencyMs { get; set; }

    /// <summary>最近一次检测失败原因（成功时清空）。</summary>
    public string? LastProbeError { get; set; }

    // === 客户与备用（v1.10） ===

    /// <summary>归属客户；空表示没分给客户（自己用）。</summary>
    public long? CustomerId { get; set; }

    /// <summary>线路运营商：电信 / 联通 / 移动 / 海外 / 其他。线路质量按这个分组对比。</summary>
    public string? Carrier { get; set; }

    /// <summary>备用节点：主节点被自动摘除时，自动启用这个节点并告警。</summary>
    public long? BackupEntryId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public ICollection<IpEntryProtocol> Protocols { get; set; } = new List<IpEntryProtocol>();
}
