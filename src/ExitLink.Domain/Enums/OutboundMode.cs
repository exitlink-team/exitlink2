namespace ExitLink.Domain.Enums;

/// <summary>
/// IpEntry 出站工作模式。
/// </summary>
public enum OutboundMode
{
    /// <summary>SOCKS5 拨号到外部落地（默认）。需 Address/Port/SocksUser/SocksPass。</summary>
    Socks5Landing = 0,

    /// <summary>本机直出（Xray freedom 出站）。从 exitlink 服务器自身公网 IP 出网，Address/Port/SocksUser/SocksPass 字段不参与拨号。</summary>
    LocalDirect = 1,
}
