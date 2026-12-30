namespace ExitLink.Domain.Entities;

/// <summary>节点测速采样：每个节点每次都记一条，页面画 24 小时曲线。</summary>
public class NodeSpeedSample
{
    public long Id { get; set; }
    public long IpEntryId { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
    public bool Ok { get; set; }
    public int? LatencyMs { get; set; }
    public double? Mbps { get; set; }
    public long Bytes { get; set; }
    public int Seconds { get; set; }
    public string? Error { get; set; }
}
