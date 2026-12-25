namespace ExitLink.Infrastructure.Xray;

public enum XrayTrafficDirection
{
    Uplink,
    Downlink
}

public readonly record struct XrayOutboundTrafficStat(
    long EntryId,
    string Protocol,
    XrayTrafficDirection Direction);

public static class XrayTrafficStatParser
{
    public static bool TryParseOutboundTrafficStat(string? name, out XrayOutboundTrafficStat stat)
    {
        stat = default;
        if (string.IsNullOrWhiteSpace(name))
            return false;

        // Format: outbound>>>out_{entryId}_{protocol}>>>traffic>>>{uplink|downlink}
        var parts = name.Split(">>>");
        if (parts.Length != 4)
            return false;
        if (!string.Equals(parts[0], "outbound", StringComparison.Ordinal)
            || !string.Equals(parts[2], "traffic", StringComparison.Ordinal))
            return false;

        var head = parts[1];
        if (!head.StartsWith("out_", StringComparison.Ordinal))
            return false;

        var body = head.AsSpan(4);
        var separator = body.IndexOf('_');
        if (separator <= 0 || separator >= body.Length - 1)
            return false;
        if (!long.TryParse(body[..separator], out var entryId) || entryId <= 0)
            return false;

        var direction = parts[3] switch
        {
            "uplink" => XrayTrafficDirection.Uplink,
            "downlink" => XrayTrafficDirection.Downlink,
            _ => (XrayTrafficDirection?)null
        };
        if (direction is null)
            return false;

        stat = new XrayOutboundTrafficStat(entryId, body[(separator + 1)..].ToString(), direction.Value);
        return true;
    }
}
