using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace ExitLink.Application.Settings;

/// <summary>
/// 后台 REALITY 设置的保存规则。网关设置保存、运行设置导入、用默认模板初始化新部署都走这里，挡住两类错误：
/// Flow 写成 Xray 服务端不认的值（Xray 直接启动失败，所有入站一起断）；
/// Target 和 Server Names 对不上（链接里的 SNI 拿到的是 Target 的证书，被主动探测一眼认出）。
/// </summary>
public static class RealitySettingsRules
{
    /// <summary>服务端唯一能用的流控，留空也按它处理。</summary>
    public const string VisionFlow = "xtls-rprx-vision";

    public static string NormalizeFlow(string? flow)
        => string.IsNullOrWhiteSpace(flow) ? VisionFlow : flow.Trim();

    /// <summary>返回全部问题，没有问题时为空。</summary>
    public static IReadOnlyList<string> Validate(string? flow, string? target, string? serverNames)
    {
        var errors = new List<string>();
        if (FlowError(flow) is { } flowError)
            errors.Add(flowError);
        AddTargetErrors(errors, target?.Trim() ?? string.Empty, SplitServerNames(serverNames));
        return errors;
    }

    /// <summary>有问题时抛出 <see cref="InvalidOperationException"/>，消息里是全部问题。</summary>
    public static void EnsureValid(string? flow, string? target, string? serverNames)
    {
        var errors = Validate(flow, target, serverNames);
        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join(" ", errors));
    }

    private static string? FlowError(string? flow)
    {
        var value = NormalizeFlow(flow);
        if (string.Equals(value, VisionFlow, StringComparison.Ordinal))
            return null;

        return string.Equals(value, VisionFlow + "-udp443", StringComparison.OrdinalIgnoreCase)
            ? "VLESS Flow 不能填 xtls-rprx-vision-udp443：这是客户端的写法，写在服务端 Xray 会启动失败。客户端要放行 QUIC，在客户端里改成它就行，服务端保持 xtls-rprx-vision。"
            : $"VLESS Flow 只能是 xtls-rprx-vision（留空也按它处理），填“{value}”Xray 会启动失败。";
    }

    private static void AddTargetErrors(List<string> errors, string target, IReadOnlyList<string> serverNames)
    {
        if (target.Length == 0)
            errors.Add("Target 不能为空，要写成 域名:端口，例如 www.example.com:443。");
        if (serverNames.Count == 0)
            errors.Add("Server Names 不能为空：客户端链接用第一项做 SNI。");
        foreach (var name in serverNames.Where(n => !IsDomainName(n)))
            errors.Add($"Server Names 里的“{name}”不是域名：只写域名，不要带端口、路径或通配符 *。");

        if (target.Length == 0)
            return;
        if (!TryParseTarget(target, out var targetHost))
        {
            errors.Add($"Target 格式不对：“{target}”。要写成 域名:端口，例如 www.example.com:443。");
            return;
        }

        // Target 是本机端口、Unix 套接字或 IP（例如本机 Nginx 用自己的证书）时没有域名可比，证书由管理员自己保证。
        if (targetHost is null || serverNames.Count == 0 || !IsDomainName(serverNames[0]))
            return;
        if (!string.Equals(NormalizeHost(serverNames[0]), targetHost, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"Server Names 第一项要和 Target 的域名一致：现在第一项是“{serverNames[0]}”，Target 是“{targetHost}”。" +
                       "客户端链接用第一项做 SNI，对不上时探测者用这个 SNI 连过来，拿到的是 Target 的证书，一眼就能认出是代理。");
        }
    }

    /// <summary>
    /// 和 Xray 认的写法一致：域名:端口、IPv4:端口、[IPv6]:端口、只写端口（连本机）、Unix 套接字（/ 或 @ 开头）。
    /// 只有 Target 是域名时才返回 host，用来和 Server Names 比对。
    /// </summary>
    private static bool TryParseTarget(string target, out string? host)
    {
        host = null;
        if (target.Any(char.IsWhiteSpace))
            return false;
        if (target[0] is '/' or '@')
            return target.Length > 1;
        if (target.All(char.IsAsciiDigit))
            return IsPort(target);

        var colon = target.LastIndexOf(':');
        if (colon <= 0 || !IsPort(target[(colon + 1)..]))
            return false;

        var hostPart = target[..colon];
        if (hostPart.StartsWith('[') && hostPart.EndsWith(']'))
            return IPAddress.TryParse(hostPart[1..^1], out var bracketed) && bracketed.AddressFamily == AddressFamily.InterNetworkV6;
        if (IPAddress.TryParse(hostPart, out var ip))
            return ip.AddressFamily == AddressFamily.InterNetwork; // 不带括号的 IPv6 分不清端口
        if (!IsDomainName(hostPart))
            return false;

        var normalized = NormalizeHost(hostPart);
        host = string.Equals(normalized, "localhost", StringComparison.OrdinalIgnoreCase) ? null : normalized;
        return true;
    }

    private static bool IsPort(string value)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535;

    private static bool IsDomainName(string value)
    {
        var host = NormalizeHost(value);
        return host.Length is > 0 and <= 253 && !host.Contains('*') && Uri.CheckHostName(host) == UriHostNameType.Dns;
    }

    private static string NormalizeHost(string value) => value.Trim().TrimEnd('.');

    private static IReadOnlyList<string> SplitServerNames(string? serverNames)
        => string.IsNullOrWhiteSpace(serverNames)
            ? []
            : serverNames.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
