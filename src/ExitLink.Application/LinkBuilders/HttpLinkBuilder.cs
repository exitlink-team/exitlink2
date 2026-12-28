using ExitLink.Application.Common;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;

namespace ExitLink.Application.LinkBuilders;

/// <summary>
/// HTTP / HTTPS 代理链接：http(s)://用户名:密码@主机:端口#备注。
/// 用户名和密码与 SOCKS5 一致，直接复用上游账号；本机直出使用节点 UUID 和随机密码。
/// </summary>
public abstract class HttpLinkBuilderBase : ILinkBuilder
{
    public abstract ProtocolCode Code { get; }

    protected abstract string SchemeName { get; }

    public string Build(IpEntry entry, IpEntryProtocol entryProtocol, GatewayConfig gateway, string serverHost, string? countryCode = null)
    {
        var remark = LinkAliasFormatter.Format(entry, countryCode);
        var protocol = entryProtocol.Protocol ?? throw new InvalidOperationException("Protocol is required to build link");
        var (user, pass) = XrayInboundUsers.Account(entry);
        var host = serverHost.Contains(':') && !serverHost.StartsWith('[') ? $"[{serverHost}]" : serverHost;
        return $"{SchemeName}://{Uri.EscapeDataString(user)}:{Uri.EscapeDataString(pass)}@{host}:{protocol.InboundPort}#{Uri.EscapeDataString(remark)}";
    }
}

public sealed class HttpLinkBuilder : HttpLinkBuilderBase
{
    public override ProtocolCode Code => ProtocolCode.Http;
    protected override string SchemeName => "http";
}

public sealed class HttpsLinkBuilder : HttpLinkBuilderBase
{
    public override ProtocolCode Code => ProtocolCode.Https;
    protected override string SchemeName => "https";
}
