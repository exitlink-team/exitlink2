using System.Text.Json;
using System.Text.Json.Nodes;
using ExitLink.Application.Settings;

namespace ExitLink.Web.Services;

internal sealed class InboundPort(string tag, string name, bool enabled, string port)
{
    public string Tag { get; } = tag;
    public string Name { get; } = name;
    public bool Enabled { get; set; } = enabled;
    public string Port { get; set; } = port;
    private string OriginalPort { get; } = port;

    public static InboundPort[] Read(GatewayConfigDto gateway)
    {
        var root = JsonNode.Parse(gateway.BootstrapTemplate)!;
        InboundPort Item(string id, string title, bool active)
        {
            var tag = "inbound-" + id;
            var port = Find(root, tag)?["port"]?.ToString() ?? "";
            return new InboundPort(tag, title, active, port);
        }
        return [Item("vless", "VLESS · REALITY", gateway.VlessEnabled), Item("vmess", "VMess", gateway.VmessEnabled),
            Item("socks", "SOCKS5", gateway.SocksEnabled), Item("http", "HTTP", gateway.HttpEnabled),
            Item("https", "HTTPS · TLS", gateway.HttpsEnabled)];
    }

    // 只改用户显式编辑的端口；高级模板里的端口列表和区间保留原样。
    public static string Apply(string template, IEnumerable<InboundPort> rows)
    {
        var root = JsonNode.Parse(template) ?? throw new InvalidOperationException("模板不能为空。");
        var changed = false;
        foreach (var row in rows.Where(r => r.Port != r.OriginalPort))
        {
            if (!int.TryParse(row.Port, out var port) || port is < 1 or > 65535)
                throw new InvalidOperationException($"{row.Name} 端口须在 1–65535 之间。");
            var inbound = Find(root, row.Tag) ?? throw new InvalidOperationException($"模板缺少 {row.Tag}。");
            inbound["port"] = port;
            changed = true;
        }
        return changed ? root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) : template;
    }

    private static JsonObject? Find(JsonNode root, string tag) => root["inbounds"]?.AsArray().OfType<JsonObject>()
        .FirstOrDefault(node => node["tag"]?.GetValue<string>() == tag);
}
