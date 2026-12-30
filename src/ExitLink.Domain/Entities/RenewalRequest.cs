namespace ExitLink.Domain.Entities;

/// <summary>
/// 续费申请：客户在自助页点「申请续费」或者运维在面板里手动登记，都会落一条。
/// 面板客户页顶部会显示待处理条数，处理完标 Done，不删记录（留个账）。
/// </summary>
public class RenewalRequest
{
    public long Id { get; set; }
    public long CustomerId { get; set; }

    /// <summary>客户名快照，客户删掉后仍看得懂这条在说谁。</summary>
    public string CustomerName { get; set; } = string.Empty;

    /// <summary>客户留的话（想续多久、续多少），自助页只能填一段文字。</summary>
    public string? Note { get; set; }

    /// <summary>来源：self（自助页）/ panel（面板手动）/ mail（邮件回复）。</summary>
    public string Source { get; set; } = "self";

    /// <summary>0 待处理 / 1 已处理 / 2 已忽略。</summary>
    public int Status { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? HandledAt { get; set; }
    public string? HandledBy { get; set; }
    public string? HandledNote { get; set; }
}
