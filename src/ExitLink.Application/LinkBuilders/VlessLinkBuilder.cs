using Microsoft.Extensions.Options;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Domain.ValueObjects;

namespace ExitLink.Application.LinkBuilders;

public sealed class VlessLinkBuilder(IOptions<ClientLinkOptions>? options = null) : ILinkBuilder
{
    internal const string DefaultTemplate =
        "vless://${uuid}@${host}:${port}?encryption=none&flow=${flow}&security=reality&sni=${sni}&fp=chrome&pbk=${pbk}&sid=${sid}&spx=${spx}&type=tcp&headerType=none#${remark}";
    private const string LegacyDefaultTemplate =
        "vless://${uuid}@${host}:${port}?encryption=none&security=reality&sni=${sni}&fp=chrome&pbk=${pbk}&sid=${sid}&spx=${spx}&type=tcp&headerType=none&flow=${flow}#${remark}";

    // appsettings 指定了 ClientLink:VlessPort 就只改链接端口，不碰协议表和模板，Xray 监听端口不变。
    private readonly int? _linkPortOverride = options?.Value.VlessPort is int port and > 0 ? port : null;

    public ProtocolCode Code => ProtocolCode.Vless;

    public string Build(IpEntry entry, IpEntryProtocol entryProtocol, GatewayConfig gateway, string serverHost, string? countryCode = null)
    {
        var protocol = entryProtocol.Protocol ?? throw new InvalidOperationException("Protocol is required to build link");
        var stdUuid = StandardUuid.Parse(entry.Uuid).ToStandard();
        var remark = LinkAliasFormatter.Format(entry, countryCode);

        // 单端口模式下 VLESS 不再是 REALITY，而是同 443 上的 TLS（非 VLESS 流量 fallback 到 HTTP 代理）。
        if (gateway.SinglePortEnabled)
        {
            var sni = string.IsNullOrWhiteSpace(gateway.PublicHost) ? serverHost : gateway.PublicHost.Trim();
            var tlsPort = protocol.InboundPort > 0 ? protocol.InboundPort : 443;
            return $"vless://{stdUuid}@{serverHost}:{tlsPort}?encryption=none&security=tls&sni={sni}&fp=chrome" +
                   $"&type=tcp&headerType=none&flow={Uri.EscapeDataString(NormalizeRealityFlow(gateway.RealityFlow))}#{Uri.EscapeDataString(remark)}";
        }
        var template = protocol.LinkTemplate == LegacyDefaultTemplate ? DefaultTemplate : protocol.LinkTemplate;

        var firstSid = FirstOrEmpty(gateway.RealityShortIds);
        var firstSni = FirstOrEmpty(gateway.RealityServerNames);
        var flow = NormalizeRealityFlow(gateway.RealityFlow);

        var link = template
            .Replace("${uuid}", stdUuid)
            .Replace("${host}", serverHost)
            .Replace("${port}", (_linkPortOverride ?? protocol.InboundPort).ToString())
            .Replace("${remark}", Uri.EscapeDataString(remark))
            .Replace("${pbk}", gateway.RealityPublicKey)
            .Replace("${sid}", firstSid)
            .Replace("${sni}", firstSni)
            .Replace("${spx}", Uri.EscapeDataString(gateway.RealitySpx))
            .Replace("${flow}", Uri.EscapeDataString(flow));

        return string.IsNullOrWhiteSpace(flow)
            ? link.Replace("&flow=", string.Empty).Replace("?flow=&", "?")
            : link;
    }

    private static string FirstOrEmpty(string csv)
    {
        if (string.IsNullOrWhiteSpace(csv)) return string.Empty;
        var idx = csv.IndexOf(',');
        return (idx >= 0 ? csv[..idx] : csv).Trim();
    }

    private static string NormalizeRealityFlow(string? flow)
        => string.IsNullOrWhiteSpace(flow) ? "xtls-rprx-vision" : flow.Trim();
}
