using System.Net.Sockets;
using ExitLink.Application.IpPool;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace ExitLink.Infrastructure.Xray;

/// <summary>临时离线判定。只在生成节点出站时执行，不参与每次拨号或逐包处理。</summary>
public sealed class OutboundMark
{
    // 暂停打标时不探测套接字权限，也不加载归属地数据。
    public static OutboundMark Disabled { get; } = new(available: false);

    // 与 deploy/exitlink.nft 一致。上游按落地 IP 分组，直出不能按用户访问的目标 IP 分组。
    private const int NonUs = 0x01000000;
    private const int NonUsDirect = NonUs | 1;

    /// <summary>
    /// 独立限速节点的 mark 高字节。宿主机的 tc 脚本按这个段做 per-class 整形；
    /// 低 24 位放节点 ID，所以 0x02000000 | id 一定是唯一的，也不会撞上整机 QoS 的 0x01000000。
    /// 客户级限速用 0x03000000 段，两段的算法统一放在 <see cref="RateMarkPolicy"/>。
    /// </summary>
    public const int PerNodeLimitBase = RateMarkPolicy.PerNodeLimitBase;

    public static int RateLimitMark(long entryId) => RateMarkPolicy.NodeMark(entryId);
    private readonly bool _available;
    private readonly string? _directExitIp;

    // 只在服务启动时探测一次。沿用启动脚本自动检测到的公网地址，不采信手工指定的面板地址。
    public OutboundMark(ILogger<OutboundMark> log)
        : this(CanSetMark(), File.Exists(Path.Combine(AppContext.BaseDirectory, "panel-dynamic"))
            ? Environment.GetEnvironmentVariable("Panel__PublicIPv4") : null)
    {
        if (OperatingSystem.IsLinux() && !_available)
            log.LogWarning("SO_MARK unavailable; running without outbound marks.");
    }

    internal OutboundMark(bool available, string? directExitIp = null)
    {
        _available = available;
        _directExitIp = directExitIp;
    }

    internal int ForEntry(IpEntry entry, int? customerRateMbps = null)
    {
        if (!_available) return 0;
        // 节点自己限速或所属客户限速：打专用 mark，让 tc 能分桶整形。
        if (RateMarkPolicy.Resolve(entry.Id, entry.CustomerId, entry.RateLimitMbps, customerRateMbps).Mark is var marked && marked != 0)
            return marked;
        var direct = entry.OutboundMode == OutboundMode.LocalDirect;
        var country = IpCountryLookup.Find(direct ? _directExitIp : entry.Address);
        if (country is null or "US") return 0;
        return direct ? NonUsDirect : NonUs;
    }

    // Linux x64/arm64。用未连接的套接字实测，不发包，也不依赖内核版本号猜测权限。
    private static bool CanSetMark()
    {
        if (!OperatingSystem.IsLinux()) return false;
        const int solSocket = 1, soMark = 36;
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.SetRawSocketOption(solSocket, soMark, BitConverter.GetBytes(NonUs));
            Span<byte> actual = stackalloc byte[sizeof(int)];
            return socket.GetRawSocketOption(solSocket, soMark, actual) == actual.Length && BitConverter.ToInt32(actual) == NonUs;
        }
        catch (SocketException) { return false; }
    }
}
