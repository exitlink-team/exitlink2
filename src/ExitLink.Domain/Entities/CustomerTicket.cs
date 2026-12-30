namespace ExitLink.Domain.Entities;

/// <summary>
/// 客户工单：客户在自助页提交问题，运维在面板里回一句话并关掉。
/// 和续费申请分开：续费是钱的事，工单是「我这个连不上」的事。
/// </summary>
public class CustomerTicket
{
    public long Id { get; set; }
    public long CustomerId { get; set; }

    /// <summary>客户名快照，客户删掉后仍看得懂。</summary>
    public string CustomerName { get; set; } = string.Empty;

    /// <summary>一句话标题（客户填），列表里看这行。</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>详细描述（客户填，可留空）。</summary>
    public string? Body { get; set; }

    /// <summary>客户提交时自动附上的节点 ID，方便运维直接去看哪台。</summary>
    public long? EntryId { get; set; }

    /// <summary>0 待处理 / 1 已回复 / 2 已关闭。</summary>
    public int Status { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public string? Reply { get; set; }
    public DateTime? RepliedAt { get; set; }
    public string? RepliedBy { get; set; }
}
