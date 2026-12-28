namespace ExitLink.Domain.Entities;

/// <summary>
/// 每个节点每天的上/下行增量（Xray 计数器差值），用于重启后仍能算累计用量和配额。
/// 主键 (IpEntryId, Date)，Date 为服务器本地日期（yyyy-MM-dd）。
/// </summary>
public class EntryTrafficDaily
{
    public long IpEntryId { get; set; }
    public DateOnly Date { get; set; }
    public long UplinkBytes { get; set; }
    public long DownlinkBytes { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public long TotalBytes => UplinkBytes + DownlinkBytes;
}
