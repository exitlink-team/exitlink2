using System.Net.Sockets;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Domain.ValueObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExitLink.Infrastructure.Xray;

/// <summary>启动快照和 gRPC 共用同一策略。只标记账号已核验为外部且地址为 IP 的 SOCKS5 出站。</summary>
public sealed class OutboundMark
{
    public static OutboundMark Disabled { get; } = new(available: false);
    public bool Available { get; }

    // 与 deploy/exitlink.nft 的 external 一致。内核按实际落地 IP 分桶。
    private const int External = 0x01000000;

    public OutboundMark(IOptions<XrayOptions> options, ILogger<OutboundMark> log)
        : this(options.Value.ExternalIpLimitEnabled && CanSetMark())
    {
        if (options.Value.ExternalIpLimitEnabled && !Available)
            log.LogWarning("SO_MARK 不可用，外部 IP 上下行限速未生效。请检查内核及 CAP_NET_RAW。");
    }

    internal OutboundMark(bool available) => Available = available;

    internal int ForEntry(IpEntry entry) =>
        Available && entry.OutboundMode == OutboundMode.Socks5Landing &&
        entry.AccountOwnership == AccountOwnership.External &&
        IpAddressLiteral.TryParse(entry.Address, out _) ? External : 0;

    // Linux x64/arm64。用未连接的套接字实测，不发包，也不依赖内核版本号猜测权限。
    private static bool CanSetMark()
    {
        if (!OperatingSystem.IsLinux()) return false;
        const int solSocket = 1, soMark = 36;
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.SetRawSocketOption(solSocket, soMark, BitConverter.GetBytes(External));
            Span<byte> actual = stackalloc byte[sizeof(int)];
            return socket.GetRawSocketOption(solSocket, soMark, actual) == actual.Length && BitConverter.ToInt32(actual) == External;
        }
        catch (SocketException) { return false; }
    }
}
