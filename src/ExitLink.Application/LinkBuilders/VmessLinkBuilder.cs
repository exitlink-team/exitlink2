using System.Text;
using System.Text.Json;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Domain.ValueObjects;

namespace ExitLink.Application.LinkBuilders;

public sealed class VmessLinkBuilder : ILinkBuilder
{
    public ProtocolCode Code => ProtocolCode.Vmess;

    public string Build(IpEntry entry, IpEntryProtocol entryProtocol, GatewayConfig gateway, string serverHost, string? countryCode = null)
    {
        var protocol = entryProtocol.Protocol ?? throw new InvalidOperationException("Protocol is required to build link");
        var stdUuid = StandardUuid.Parse(entry.Uuid).ToStandard();
        var remark = LinkAliasFormatter.Format(entry, countryCode);

        var alterId = 0;
        var security = "auto";
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(protocol.SettingsJson) ? "{}" : protocol.SettingsJson);
            if (doc.RootElement.TryGetProperty("alterId", out var aidEl))
            {
                if (aidEl.ValueKind == JsonValueKind.Number) alterId = aidEl.GetInt32();
                else if (aidEl.ValueKind == JsonValueKind.String && int.TryParse(aidEl.GetString(), out var parsed)) alterId = parsed;
            }

            if (doc.RootElement.TryGetProperty("security", out var securityEl) &&
                securityEl.ValueKind == JsonValueKind.String)
            {
                security = NormalizeSecurity(securityEl.GetString());
            }
        }
        catch (JsonException) { }

        var payload = new
        {
            v = "2",
            ps = remark,
            add = serverHost,
            port = protocol.InboundPort.ToString(),
            id = stdUuid,
            aid = alterId.ToString(),
            scy = security,
            net = "tcp",
            type = "none",
            host = "",
            path = "",
            tls = "",
            sni = "",
            alpn = "",
            fp = ""
        };

        var json = JsonSerializer.Serialize(payload);
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        return "vmess://" + base64;
    }

    private static string NormalizeSecurity(string? security)
    {
        if (string.IsNullOrWhiteSpace(security)) return "auto";

        // Xray 26.11 起服务端拒绝 security 为 none/zero 的 VMess 请求，链接里不再下发这两个值。
        return security.Trim().ToLowerInvariant() switch
        {
            "aes128_gcm" or "aes-128-gcm" => "aes-128-gcm",
            "chacha20_poly1305" or "chacha20-poly1305" => "chacha20-poly1305",
            _ => "auto"
        };
    }
}
