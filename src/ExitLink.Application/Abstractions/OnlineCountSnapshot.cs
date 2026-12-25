namespace ExitLink.Application.Abstractions;

/// <summary>
/// 单个节点的在线和流量快照：在线源 IP 来自 Xray statsUserOnline，流量是 Xray 本次启动以来各协议出站的累计值，不存历史。
/// </summary>
/// <param name="EntryId">IpEntry.Id</param>
/// <param name="OnlineIps">当前在线的客户端源 IP（各协议合并去重）</param>
/// <param name="UplinkBytes">Xray 本次启动以来累计上传字节数</param>
/// <param name="DownlinkBytes">Xray 本次启动以来累计下载字节数</param>
/// <param name="UplinkRateBytesPerSecond">最近采样间隔的上传速率</param>
/// <param name="DownlinkRateBytesPerSecond">最近采样间隔的下载速率</param>
public sealed record OnlineCountEntry(
    long EntryId,
    IReadOnlyList<string> OnlineIps,
    long UplinkBytes = 0,
    long DownlinkBytes = 0,
    double UplinkRateBytesPerSecond = 0,
    double DownlinkRateBytesPerSecond = 0)
{
    public int OnlineIpCount => OnlineIps.Count;
}

public sealed record OnlineCountSnapshot(
    IReadOnlyDictionary<long, OnlineCountEntry> Entries,
    int TotalOnlineIps,
    DateTimeOffset SampledAt,
    bool XrayReachable)
{
    public static OnlineCountSnapshot Empty { get; } =
        new(new Dictionary<long, OnlineCountEntry>(), 0, DateTimeOffset.MinValue, false);
}
