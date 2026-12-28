namespace ExitLink.Domain.Entities;

/// <summary>
/// 面板站内通知（v1.6）：巡检异常、自动摘除、到期/配额提醒等都落一条，
/// 右上角铃铛直接读这张表，不需要配 webhook 或 Telegram 也能看到。
/// 只保留最近 30 天，由巡检器每天清一次。
/// </summary>
public class PanelNotification
{
    public long Id { get; set; }

    /// <summary>事件类型，和告警 Kind 一致（entry-unhealthy / entry-removed / entry-expiring …）。</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>级别：info / warning / critical，前端按它上色。</summary>
    public string Level { get; set; } = "warning";

    public string Title { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;

    /// <summary>关联节点（可能为空，比如面板证书告警）。</summary>
    public long? IpEntryId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>已读时间，null 表示未读。</summary>
    public DateTime? ReadAt { get; set; }
}
