namespace ExitLink.Domain.Entities;

/// <summary>
/// 运维操作审计：谁在什么时候改了什么。只追加，不修改、不删除（面板不提供删除入口）。
/// 目标用「类型 + ID + 名字」三段，节点被删掉之后仍看得懂这条记录在说谁。
/// </summary>
public class AuditLog
{
    public long Id { get; set; }

    /// <summary>操作人（当前面板账号）。系统自己做的动作写 system。</summary>
    public string Actor { get; set; } = "system";

    /// <summary>动作代码，例：entry.update、entry.delete、entry.batch、gateway.save、subscription.reset。</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>对象类型：entry / gateway / subscription / certificate / protocol。</summary>
    public string TargetType { get; set; } = string.Empty;

    /// <summary>对象 ID，可为空（网关这类单例配置）。</summary>
    public long? TargetId { get; set; }

    /// <summary>对象名字（备注名、订阅名、协议名），方便直接看懂。</summary>
    public string? TargetName { get; set; }

    /// <summary>改了什么，人话描述。</summary>
    public string? Detail { get; set; }

    /// <summary>改动前的快照（JSON）。有快照的审计记录可以一键回滚。</summary>
    public string? BeforeJson { get; set; }

    /// <summary>改动后的快照（JSON），回滚后再回滚一次会用到。</summary>
    public string? AfterJson { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
