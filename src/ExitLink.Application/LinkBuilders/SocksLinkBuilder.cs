using ExitLink.Application.Common;
using System.Text;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;

namespace ExitLink.Application.LinkBuilders;

public sealed class SocksLinkBuilder : ILinkBuilder
{
    public ProtocolCode Code => ProtocolCode.Socks;

    public string Build(IpEntry entry, IpEntryProtocol entryProtocol, GatewayConfig gateway, string serverHost, string? countryCode = null)
    {
        var remark = LinkAliasFormatter.Format(entry, countryCode);
        var protocol = entryProtocol.Protocol ?? throw new InvalidOperationException("Protocol is required to build link");
        var (user, pass) = XrayInboundUsers.SocksAccount(entry);
        var userInfo = $"{user}:{pass}";
        var userInfoB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(userInfo));
        return $"socks://{userInfoB64}@{serverHost}:{protocol.InboundPort}#{Uri.EscapeDataString(remark)}";
    }
}
