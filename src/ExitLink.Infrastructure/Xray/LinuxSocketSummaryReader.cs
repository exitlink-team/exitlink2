using System.Globalization;

namespace ExitLink.Infrastructure.Xray;

internal readonly record struct LinuxSocketSummary(
    int TcpCurrentEstablished,
    int TcpSocketsInUse,
    int UdpSocketsInUse);

internal static class LinuxSocketSummaryReader
{
    private const string SnmpPath = "/proc/net/snmp";
    private const string SockstatPath = "/proc/net/sockstat";
    private const string Sockstat6Path = "/proc/net/sockstat6";

    public static bool TryRead(out LinuxSocketSummary summary)
    {
        summary = default;
        if (!OperatingSystem.IsLinux() || !File.Exists(SnmpPath) || !File.Exists(SockstatPath))
            return false;

        try
        {
            var snmp = File.ReadAllText(SnmpPath);
            var sockstat = File.ReadAllText(SockstatPath);
            var sockstat6 = File.Exists(Sockstat6Path) ? File.ReadAllText(Sockstat6Path) : string.Empty;
            summary = Parse(snmp, sockstat, sockstat6);
            return true;
        }
        catch
        {
            summary = default;
            return false;
        }
    }

    internal static LinuxSocketSummary Parse(string snmp, string sockstat, string sockstat6)
    {
        var currentEstablished = ParseSnmpValue(snmp, "Tcp", "CurrEstab");
        var tcpInUse = ParseSocketValue(sockstat, "TCP", "inuse")
                       + ParseSocketValue(sockstat6, "TCP6", "inuse");
        var udpInUse = ParseSocketValue(sockstat, "UDP", "inuse")
                       + ParseSocketValue(sockstat6, "UDP6", "inuse");

        return new LinuxSocketSummary(
            ClampToInt(currentEstablished),
            ClampToInt(tcpInUse),
            ClampToInt(udpInUse));
    }

    private static long ParseSnmpValue(string content, string protocol, string field)
    {
        var lines = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 1 < lines.Length; i++)
        {
            if (!TrySplitProtocolLine(lines[i], protocol, out var headers) ||
                !TrySplitProtocolLine(lines[i + 1], protocol, out var values))
            {
                continue;
            }

            var headerParts = headers.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var valueParts = values.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var index = Array.IndexOf(headerParts, field);
            if (index < 0 || index >= valueParts.Length)
                return 0;

            return long.TryParse(valueParts[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? Math.Max(0, value)
                : 0;
        }

        return 0;
    }

    private static long ParseSocketValue(string content, string protocol, string field)
    {
        foreach (var line in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TrySplitProtocolLine(line, protocol, out var values))
                continue;

            var parts = values.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i + 1 < parts.Length; i += 2)
            {
                if (!string.Equals(parts[i], field, StringComparison.Ordinal))
                    continue;

                return long.TryParse(parts[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                    ? Math.Max(0, value)
                    : 0;
            }
        }

        return 0;
    }

    private static bool TrySplitProtocolLine(string line, string protocol, out string values)
    {
        values = string.Empty;
        var colon = line.IndexOf(':');
        if (colon <= 0 || !line.AsSpan(0, colon).Trim().Equals(protocol, StringComparison.Ordinal))
            return false;

        values = line[(colon + 1)..].Trim();
        return true;
    }

    private static int ClampToInt(long value)
        => (int)Math.Clamp(value, 0, int.MaxValue);
}
