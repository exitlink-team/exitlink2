namespace ExitLink.Domain.Entities;

/// <summary>
/// 每小时一格的「节点级」运行指标：流量增量 + 在线人数峰值。
/// 主键 (IpEntryId, Hour)，Hour 为 UTC 整点。用于面板重启后仍能画出 24 小时 / 7 天曲线，
/// 保留 30 天，超期由 <c>MetricsRollupWorker</c> 清理。
/// </summary>
public class MetricsHour
{
    public long IpEntryId { get; set; }

    /// <summary>UTC 整点，例如 2026-12-30T03:00:00Z。</summary>
    public DateTime Hour { get; set; }

    public long UplinkBytes { get; set; }
    public long DownlinkBytes { get; set; }

    /// <summary>这一小时里见到的最多在线客户端 IP 数。</summary>
    public int PeakIps { get; set; }

    /// <summary>最近一次采样时的在线 IP 数。</summary>
    public int LastIps { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public long TotalBytes => UplinkBytes + DownlinkBytes;
}
