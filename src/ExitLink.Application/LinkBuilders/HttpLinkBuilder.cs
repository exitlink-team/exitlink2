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

    public const int SinglePort = 443;

    public string Build(IpEntry entry, IpEntryProtocol entryProtocol, GatewayConfig gateway, string serverHost, string? countryCode = null)
    {
        var remark = LinkAliasFormatter.Format(entry, countryCode);
        var protocol = entryProtocol.Protocol ?? throw new InvalidOperationException("Protocol is required to build link");
        var (user, pass) = XrayInboundUsers.Account(entry);
        // 单端口模式下 HTTP / HTTPS 都从 443 的 TLS 进来（VLESS 入站 fallback 到明文 HTTP 代理）。
        var scheme = gateway.SinglePortEnabled ? "https" : SchemeName;
        var port = gateway.SinglePortEnabled ? SinglePort : protocol.InboundPort;
        return $"{scheme}://{Uri.EscapeDataString(user)}:{Uri.EscapeDataString(pass)}@{Host(serverHost)}:{port}#{Uri.EscapeDataString(remark)}";
    }

    /// <summary>
    /// 同一份凭据的小火煎（Shadowrocket）导入链接。明文那条给浏览器、curl、系统代理用，
    /// 小火煎只认 base64 凭据的写法，所以两条并存，各取所需。
    /// </summary>
    public string BuildRocket(IpEntry entry, IpEntryProtocol entryProtocol, GatewayConfig gateway, string serverHost, string? countryCode = null)
    {
        var remark = LinkAliasFormatter.Format(entry, countryCode);
        var protocol = entryProtocol.Protocol ?? throw new InvalidOperationException("Protocol is required to build link");
        var (user, pass) = XrayInboundUsers.Account(entry);
        var code = gateway.SinglePortEnabled ? ProtocolCode.Https : protocol.Code;
        var port = gateway.SinglePortEnabled ? SinglePort : protocol.InboundPort;
        return ShadowrocketLink.Build(code, user, pass, Host(serverHost), port, remark);
    }

    // IPv6 入口要加方括号才能拼成合法 URL。
    internal static string Host(string serverHost) =>
        serverHost.Contains(':') && !serverHost.StartsWith('[') ? $"[{serverHost}]" : serverHost;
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
