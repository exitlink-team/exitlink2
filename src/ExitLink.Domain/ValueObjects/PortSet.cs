using System.Globalization;

namespace ExitLink.Domain.ValueObjects;

/// <summary>
/// 端口集合，用来解析模板里的入站端口写法。支持单端口、逗号列表、闭区间及其混合写法。
/// </summary>
public sealed class PortSet
{
    private readonly int[] _ports;

    private PortSet(int[] ports)
    {
        _ports = ports;
        NormalizedExpression = BuildNormalizedExpression(ports);
    }

    public IReadOnlyList<int> Ports => _ports;

    public string NormalizedExpression { get; }

    public static PortSet Parse(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
            throw new FormatException("端口集合不能为空");

        var ports = new List<int>();
        var seen = new HashSet<int>();
        var segments = expression.Split(',');
        foreach (var rawSegment in segments)
        {
            var segment = rawSegment.Trim();
            if (segment.Length == 0)
                throw new FormatException("端口集合包含空白项");

            var rangeParts = segment.Split('-');
            if (rangeParts.Length == 1)
            {
                AddPort(ParsePort(rangeParts[0]), ports, seen);
                continue;
            }

            if (rangeParts.Length != 2)
                throw new FormatException($"端口项“{segment}”格式不正确");

            var start = ParsePort(rangeParts[0]);
            var end = ParsePort(rangeParts[1]);
            if (start > end)
                throw new FormatException($"端口范围“{segment}”必须从小到大");

            for (var port = start; port <= end; port++)
                AddPort(port, ports, seen);
        }

        if (ports.Count == 0)
            throw new FormatException("端口集合不能为空");

        return new PortSet(ports.ToArray());
    }

    public static bool TryParse(string? expression, out PortSet? portSet)
    {
        try
        {
            portSet = Parse(expression);
            return true;
        }
        catch (FormatException)
        {
            portSet = null;
            return false;
        }
    }

    public override string ToString() => NormalizedExpression;

    private static int ParsePort(string value)
    {
        value = value.Trim();
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            throw new FormatException($"端口“{value}”必须是 1-65535 之间的整数");
        }

        return port;
    }

    private static void AddPort(int port, ICollection<int> ports, ISet<int> seen)
    {
        if (seen.Add(port)) ports.Add(port);
    }

    private static string BuildNormalizedExpression(IReadOnlyList<int> ports)
    {
        var segments = new List<string>();
        var start = ports[0];
        var end = start;

        for (var i = 1; i < ports.Count; i++)
        {
            var port = ports[i];
            if (port == end + 1)
            {
                end = port;
                continue;
            }

            segments.Add(FormatSegment(start, end));
            start = end = port;
        }

        segments.Add(FormatSegment(start, end));
        return string.Join(',', segments);
    }

    private static string FormatSegment(int start, int end)
        => start == end
            ? start.ToString(CultureInfo.InvariantCulture)
            : $"{start.ToString(CultureInfo.InvariantCulture)}-{end.ToString(CultureInfo.InvariantCulture)}";
}
