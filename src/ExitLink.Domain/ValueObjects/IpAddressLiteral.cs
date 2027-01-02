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

    public static bool IsPublicIpv4(IPAddress ip) => ip.GetAddressBytes() switch
    {
        [0 or 10 or 127 or >= 224, _, _, _] or [100, >= 64 and <= 127, _, _] or
        [169, 254, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or
        [192, 0, 0 or 2, _] or [192, 88, 99, _] or [198, 18 or 19, _, _] or
        [198, 51, 100, _] or [203, 0, 113, _] => false,
        [_, _, _, _] => true,
        _ => false
    };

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
