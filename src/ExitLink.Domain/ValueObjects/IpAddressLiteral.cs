using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace ExitLink.Domain.ValueObjects;

public static class IpAddressLiteral
{
    public static bool TryParse(string? value, out IPAddress address)
    {
        address = default!;
        if (string.IsNullOrWhiteSpace(value)) return false;

        var normalized = value.Trim();
        if (!IsStrictIpv4(normalized) && !IsIpv6Literal(normalized)) return false;

        return IPAddress.TryParse(normalized, out address!);
    }

    private static bool IsStrictIpv4(string value)
    {
        var parts = value.Split('.');
        if (parts.Length != 4) return false;

        foreach (var part in parts)
        {
            if (part.Length == 0 || part.Any(x => !char.IsAsciiDigit(x))) return false;
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var octet) || octet > 255) return false;
        }

        return true;
    }

    private static bool IsIpv6Literal(string value)
        => value.Contains(':', StringComparison.Ordinal) &&
           IPAddress.TryParse(value, out var ip) &&
           ip.AddressFamily == AddressFamily.InterNetworkV6;
}
