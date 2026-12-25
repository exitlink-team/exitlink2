using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Domain.ValueObjects;

namespace ExitLink.Application.Settings;

/// <summary>
/// VLESS、VMess、SOCKS 的监听端口取自 Bootstrap 模板（启动配置和运行时重建 SOCKS 入站都沿用模板端口），
/// 客户端链接端口取自协议表。后台只能在模板里改端口，所以协议表跟着模板走：
/// 协议表端口仍是模板入站监听的端口（例如端口区间里的一个）就保留，否则改成模板入站写的第一个端口。
/// </summary>
public static class TemplateProtocolPorts
{
    public static IReadOnlyList<ProtocolPortChange> Align(IEnumerable<Protocol> protocols, string? bootstrapTemplate)
    {
        var inbounds = ReadInbounds(bootstrapTemplate);
        if (inbounds.Count == 0) return [];

        var changes = new List<ProtocolPortChange>();
        foreach (var protocol in protocols)
        {
            var inboundProtocol = protocol.Code switch
            {
                ProtocolCode.Vless => "vless",
                ProtocolCode.Vmess => "vmess",
                ProtocolCode.Socks => "socks",
                _ => null
            };
            if (inboundProtocol is null || string.IsNullOrWhiteSpace(protocol.InboundTag)) continue;

            var tag = protocol.InboundTag.Trim();
            var inbound = inbounds.FirstOrDefault(n => string.Equals(ReadString(n, "tag"), tag, StringComparison.Ordinal));
            if (inbound is null || !string.Equals(ReadString(inbound, "protocol"), inboundProtocol, StringComparison.OrdinalIgnoreCase))
                continue;
            // 只监听本机时前面另有反向代理转发，客户端连的不是模板端口，协议表保持原样。
            if (IsLocalOnlyListen(ReadString(inbound, "listen")))
                continue;
            // 认不出的写法（例如 env:PORT）保持原样，不猜。
            if (!TryReadListenPorts(inbound["port"], out var ports) || ports.Contains(protocol.InboundPort))
                continue;

            changes.Add(new ProtocolPortChange(protocol.Code, protocol.InboundPort, ports[0]));
            protocol.InboundPort = ports[0];
            protocol.UpdatedAt = DateTime.UtcNow;
        }

        return changes;
    }

    public static void ValidateEnabled(IReadOnlyList<Protocol> enabled, string template)
    {
        if (enabled.Count == 0) throw new InvalidOperationException("请至少开启一种入站协议");
        var inbounds = ReadInbounds(template);
        var api = inbounds.SingleOrDefault(i => ReadString(i, "tag") == "api");
        if (api is null || ReadString(api, "listen") != "127.0.0.1" ||
            !TryReadListenPorts(api["port"], out var apiPorts) || apiPorts.Count != 1)
            throw new InvalidOperationException("管理接口 api 必须在 127.0.0.1 上使用单个端口。");
        var occupied = apiPorts.ToHashSet();
        foreach (var protocol in enabled)
        {
            var inbound = inbounds.FirstOrDefault(n => ReadString(n, "tag") == protocol.InboundTag &&
                string.Equals(ReadString(n, "protocol"), protocol.Code.ToString(), StringComparison.OrdinalIgnoreCase));
            if (inbound is null) throw new InvalidOperationException($"模板缺少入站：{protocol.InboundTag}");
            if (!TryReadListenPorts(inbound["port"], out var ports))
                throw new InvalidOperationException($"{protocol.DisplayName} 监听端口无效");
            foreach (var port in ports)
                if (!occupied.Add(port)) throw new InvalidOperationException($"入站协议端口重复：{port}");
        }
    }

    public static bool ContainsPort(JsonArray inbounds, int port) => inbounds.OfType<JsonObject>()
        .Any(inbound => TryReadListenPorts(inbound["port"], out var ports) && ports.Contains(port));

    private static List<JsonObject> ReadInbounds(string? template)
    {
        if (string.IsNullOrWhiteSpace(template)) return [];
        try
        {
            return ((JsonNode.Parse(template) as JsonObject)?["inbounds"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>与 Xray 的端口写法一致：数字、"443"、"5001-5050"、"20169,7001-7100"，或由这些值组成的数组。</summary>
    private static bool TryReadListenPorts(JsonNode? node, out IReadOnlyList<int> ports)
    {
        ports = [];
        var parts = node is JsonArray array ? array.Select(ReadScalar).ToList() : [ReadScalar(node)];
        if (parts.Count == 0 || parts.Any(p => p is null)) return false;
        if (!PortSet.TryParse(string.Join(',', parts), out var portSet) || portSet is null) return false;

        ports = portSet.Ports;
        return true;
    }

    private static string? ReadScalar(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var number)) return number.ToString(CultureInfo.InvariantCulture);
        return value.TryGetValue<string>(out var text) ? text : null;
    }

    private static bool IsLocalOnlyListen(string? listen)
    {
        if (string.IsNullOrWhiteSpace(listen)) return false;
        var value = listen.Trim();
        // Xray 用 "/path" 或 "@name" 表示 Unix 域套接字。
        if (value.StartsWith('/') || value.StartsWith('@')) return true;
        if (string.Equals(value, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(value, out var address) && IPAddress.IsLoopback(address);
    }

    private static string? ReadString(JsonObject node, string key)
        => node[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

public sealed record ProtocolPortChange(ProtocolCode Code, int From, int To);
