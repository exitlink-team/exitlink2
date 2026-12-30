namespace ExitLink.Domain.Entities;

/// <summary>
/// 分组 SLA 目标：给「门店」「批发」这种分组定一个可用率目标（如 99.5%），
/// SLA 页就能算出这个组这周是否达标，未达标可以据此补时长。
/// </summary>
public class GroupSla
{
    public long Id { get; set; }
    public string GroupName { get; set; } = string.Empty;

    /// <summary>目标可用率（百分比，例 99.5）。</summary>
    public double TargetPercent { get; set; } = 99;

    public string? Note { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
