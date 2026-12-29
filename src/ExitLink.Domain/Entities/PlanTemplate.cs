namespace ExitLink.Domain.Entities;

/// <summary>
/// 套餐模板：续费时选一个套餐，天数和流量自动填，不用每次手打。
/// 价格只是记一笔给自己看（面板不接支付）。
/// </summary>
public class PlanTemplate
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Days { get; set; } = 30;

    /// <summary>套餐流量（GB），0 表示不限量。</summary>
    public int QuotaGb { get; set; }

    /// <summary>价格（元），0 表示不记。</summary>
    public decimal Price { get; set; }

    public string? Note { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>客户「我用了哪个套餐」的名字快照，删模板后客户页仍看得懂。</summary>
    public int SortOrder { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
