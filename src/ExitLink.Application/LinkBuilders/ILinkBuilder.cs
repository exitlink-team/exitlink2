using ExitLink.Application.IpPool;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;

namespace ExitLink.Application.LinkBuilders;

public interface ILinkBuilder
{
    ProtocolCode Code { get; }

    /// <param name="serverHost">客户端连接到本机 Xray 入站的服务器 host（由 GatewayConfig.PublicHost 覆盖）。</param>
    /// <param name="gateway">网关配置，VLESS Reality 链接需要其中的 pbk/sid/serverName 等。</param>
    string Build(IpEntry entry, IpEntryProtocol entryProtocol, GatewayConfig gateway, string serverHost, string? countryCode = null);
}

public static class LinkAliasFormatter
{
    public static string Format(IpEntry entry, string? countryCode = null)
    {
        var direct = entry.OutboundMode == OutboundMode.LocalDirect;
        var host = direct ? "本机直出" : entry.Address.Trim();
        if (host.Length == 0) host = "未知出口";
        if (!direct) countryCode ??= IpCountryLookup.Find(host);
        return string.IsNullOrWhiteSpace(countryCode) ? host : $"{countryCode.Trim().ToUpperInvariant()}-{host}";
    }
}
