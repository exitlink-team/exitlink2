namespace ExitLink.Web.Workers;

public enum AlertLevel
{
    Info,
    Warning,
    Critical
}

/// <summary>一条告警。Kind 用来做去重（同一节点同一类告警在一段时间内只推一次）。</summary>
public sealed record AlertEvent(
    string Kind,
    string Title,
    string Message,
    AlertLevel Level = AlertLevel.Warning,
    long? IpEntryId = null);
