using ExitLink.Domain.Enums;

namespace ExitLink.Domain.Entities;

public class IpEntry
{
    public long Id { get; set; }
    public string Address { get; set; } = string.Empty;
    public int Port { get; set; }
    public string SocksUser { get; set; } = string.Empty;
    public string SocksPass { get; set; } = string.Empty;
    public AccountOwnership AccountOwnership { get; set; } = AccountOwnership.Unknown;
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
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public ICollection<IpEntryProtocol> Protocols { get; set; } = new List<IpEntryProtocol>();
}
