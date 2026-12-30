using System;

namespace ExitLink.Domain.Entities;

/// <summary>
/// 代理链路日志：一条记录代表一次可观测的事件（接入、拒绝、拨号失败、TLS 握手、主动探测、面板动作）。
/// 排查时按「出口节点 + 时间」就能还原「客户 → 入口 → 出口节点」哪一段断了。
/// 保留期由 GatewayConfig.ProxyLogRetentionDays 控制，默认 7 天，过期由后台任务删除。
/// </summary>
public class ProxyLogEvent
{
    public long Id { get; set; }

    /// <summary>采集时间（UTC）。面板统一按固定 UTC+8 展示。</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>出口节点 ID，对应「节点运维」里的节点。解析不到节点时为空（例如只有入站标签的拒绝记录）。</summary>
    public long? EntryId { get; set; }

    /// <summary>节点名字快照，节点删掉后仍看得懂。</summary>
    public string? EntryName { get; set; }

    /// <summary>来源：xray-access / xray-error / probe / panel。</summary>
    public string Source { get; set; } = "xray-access";

    /// <summary>事件类别，例：tcp.accepted、tcp.rejected、dial.failed、tls.failed、dns.failed、probe.ok、panel.sub。</summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>级别：info / warn / error。</summary>
    public string Level { get; set; } = "info";

    /// <summary>客户端地址（连到本机入口的那一头）。</summary>
    public string? ClientIp { get; set; }

    public int? ClientPort { get; set; }

    /// <summary>访问目标（域名或 IP）。</summary>
    public string? TargetHost { get; set; }

    public int? TargetPort { get; set; }

    /// <summary>命中的入站标签（inbound-vless 等），能看出客户用的是哪个协议。</summary>
    public string? InboundTag { get; set; }

    /// <summary>命中的出站标签（out_12_vless 等），解析成节点 ID。</summary>
    public string? OutboundTag { get; set; }

    /// <summary>TCP 建连耗时（毫秒），主动探测 / 代理握手有值。</summary>
    public int? ConnectMs { get; set; }

    /// <summary>TLS 握手耗时（毫秒）。</summary>
    public int? TlsMs { get; set; }

    /// <summary>TLS 版本 / 密码套件 / ALPN 摘要，例：TLS1.3 / TLS_AES_128_GCM_SHA256 / h2。</summary>
    public string? TlsInfo { get; set; }

    /// <summary>一句话结论，列表里直接看这条。</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>原始日志行或补充细节（截断到 2000 字）。</summary>
    public string? Detail { get; set; }
}
