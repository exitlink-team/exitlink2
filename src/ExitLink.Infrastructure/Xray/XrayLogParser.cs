using System.Globalization;
using System.Text.RegularExpressions;

namespace ExitLink.Infrastructure.Xray;

/// <summary>一条解析后的日志事件（还没绑定节点名字）。</summary>
public sealed record ParsedXrayLine(
    string Source,
    string Category,
    string Level,
    long? EntryId,
    string? InboundTag,
    string? OutboundTag,
    string? ClientIp,
    int? ClientPort,
    string? TargetHost,
    int? TargetPort,
    string? TlsInfo,
    string Message,
    string Detail);

/// <summary>
/// 把 Xray 的 access / error 日志行解析成结构化事件。
/// 解析不出来也照样返回一条 other 事件（保留原文），排查时不至于丢东西。
/// </summary>
public static partial class XrayLogParser
{
    [GeneratedRegex(@"^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}(?:\.\d+)?\s*")]
    private static partial Regex TimePrefix();

    // Xray 26 的 access 行形如：from tcp:1.2.3.4:5678 accepted tcp:example.com:443 [inbound-vless >> out_3_vless]
    // 老版本没有 tcp:/udp: 前缀，行尾也可能再挂别的字段，所以这里只锚开头、宽松抓，不要求整行匹配。
    [GeneratedRegex(@"^from\s+(?<client>(?:tcp|udp):(?:\[[^\]]+\]:\d+|\S+?)|\[[^\]]+\]:\d+|\S+?)(?=\s+(?:accepted|rejected)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex ClientHead();

    [GeneratedRegex(@"\baccepted\s+(?<net>tcp|udp):(?<target>[^\s\]]+)", RegexOptions.IgnoreCase)]
    private static partial Regex AcceptedTarget();

    [GeneratedRegex(@"\brejected\b\s*(?<reason>[^\[]*)", RegexOptions.IgnoreCase)]
    private static partial Regex RejectedReason();

    [GeneratedRegex(@"\[(?<in>[a-z0-9_\-\.]+)\s*(?:->|>>|=>)\s*(?<out>[a-z0-9_\-\.]+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex TagPairAny();

    [GeneratedRegex(@"\[(?<in>[a-z0-9_\-\.]{2,})\]", RegexOptions.IgnoreCase)]
    private static partial Regex SingleTagAny();

    // 出站真正拨通的那一行：freedom / vless 都会打，带本地与远端 endpoint，正好补上「服务器 → 入口」这段。
    [GeneratedRegex(@"connection opened to (?:tcp|udp):(?<target>[^,\s]+), local endpoint (?<local>[^,\s]+), remote endpoint (?<remote>\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectionOpened();

    [GeneratedRegex(@"out_(\d+)_")]
    private static partial Regex OutTag();

    [GeneratedRegex(@"(?<host>(?:\d{1,3}\.){3}\d{1,3}|(?:[a-z0-9](?:[a-z0-9\-]*[a-z0-9])?\.)+[a-z]{2,}):(?<port>\d{1,5})", RegexOptions.IgnoreCase)]
    private static partial Regex HostPort();

    [GeneratedRegex(@"[\[\(](?<tag>[a-z0-9_\-]+)\s*>>\s*(?<out>[a-z0-9_\-]+)[\]\)]", RegexOptions.IgnoreCase)]
    private static partial Regex TagPair();

    public static ParsedXrayLine? ParseAccess(string rawLine)
    {
        var line = StripTime(rawLine);
        if (line.Length == 0) return null;

        if (line.StartsWith("from ", StringComparison.OrdinalIgnoreCase))
        {
            var head = ClientHead().Match(line);
            SplitEndpoint(head.Success ? head.Groups["client"].Value : null, out var ip, out var port);

            var accepted = AcceptedTarget().Match(line);
            var pair = TagPairAny().Match(line);
            string? inTag = pair.Success ? Tag(pair.Groups["in"].Value) : null;
            string? outTag = pair.Success ? Tag(pair.Groups["out"].Value) : null;
            if (inTag is null)
            {
                var single = SingleTagAny().Match(line);
                if (single.Success) inTag = Tag(single.Groups["in"].Value);
            }

            if (accepted.Success)
            {
                var net = accepted.Groups["net"].Value.ToLowerInvariant();
                SplitEndpoint(accepted.Groups["target"].Value, out var host, out var targetPort);
                var via = outTag is null ? "未命中出站标签（可能直连 / 黑洞）" : $"→ {outTag}";
                var proto = net == "udp" ? "UDP" : "TCP";
                var entry = EntryIdFromTag(outTag) ?? EntryIdFromTag(inTag);
                return new ParsedXrayLine("xray-access", "tcp.accepted", "info", entry,
                    inTag, outTag, ip, port, host, targetPort, null,
                    $"建连：{ip}:{port} → {host}:{targetPort}（{proto} · {inTag ?? "?"} {via}）", line);
            }

            var rejected = RejectedReason().Match(line);
            if (rejected.Success)
            {
                var reason = rejected.Groups["reason"].Value.Trim();
                return new ParsedXrayLine("xray-access", CategoryFromReason(reason), "warn",
                    EntryIdFromTag(outTag) ?? EntryIdFromTag(inTag), inTag, outTag, ip, port, null, null, null,
                    $"入站拒绝：{ip}:{port} 被 {inTag ?? "入口"} 拒绝（{Shorten(reason, 120)}）", line);
            }
        }

        return new ParsedXrayLine("xray-access", "other", "info", EntryIdFromTag(line), null, null, null, null,
            null, null, null, Shorten(line, 200), line);
    }

    /// <summary>解析 Xray error 日志。返回 null 表示这条是纯噪音（监听、启动、重试进度），不值得入库。</summary>
    public static ParsedXrayLine? ParseError(string rawLine)
    {
        var line = StripTime(rawLine);
        var opened = ConnectionOpened().Match(line);
        if (opened.Success)
        {
            SplitEndpoint(opened.Groups["target"].Value, out var oh, out var op);
            var single = SingleOutTag().Match(line);
            var tag = single.Success ? single.Groups["tag"].Value : null;
            return new ParsedXrayLine("xray-error", "dial.ok", "info", EntryIdFromTag(tag), null, tag,
                null, null, oh, op, null,
                $"出站已连通：{oh}:{op}（本机 {opened.Groups["local"].Value} → 远端 {opened.Groups["remote"].Value}）",
                line);
        }

        if (IsNoise(line)) return null;

        var detached = DetourTag().Match(line);
        if (detached.Success)
        {
            var tag = detached.Groups["tag"].Value;
            var target = detourTarget(line);
            return new ParsedXrayLine("xray-error", "route.detour", "info", EntryIdFromTag(tag), null, tag,
                null, null, target.host, target.port, null,
                $"路由命中：{target.host}:{target.port} 走 {tag}", rawLine);
        }

        var category = CategoryFromReason(line);
        var level = category is "dns.failed" or "auth.failed" or "tls.failed" or "dial.failed"
            or "dial.timeout" or "dial.refused" or "conn.reset" or "net.unreachable" ? "error" : "warn";

        string? host = null;
        int? port = null;
        var hp = HostPort().Match(line);
        if (hp.Success)
        {
            host = hp.Groups["host"].Value;
            port = int.TryParse(hp.Groups["port"].Value, out var p) ? p : null;
        }

        string? inTag = null;
        string? outTag = null;
        var pair = TagPair().Match(line);
        if (pair.Success)
        {
            inTag = pair.Groups["tag"].Value;
            outTag = pair.Groups["out"].Value;
        }

        return new ParsedXrayLine("xray-error", category, level, EntryIdFromTag(outTag ?? line) ?? EntryIdFromTag(SingleOutTag().Match(line).Groups["tag"].Value), inTag, outTag,
            null, null, host, port, IsTlsRelated(line) ? Shorten(line, 150) : null,
            ErrorSummary(category, line, host, port), rawLine);
    }

    /// <summary>把故障原文压成一句人话（原文仍然保留在 Detail 里，详情面板可看全）。</summary>
    private static string ErrorSummary(string category, string line, string? host, int? port)
    {
        var at = host is null ? "" : $"：{host}{(port is null ? "" : ":" + port)}";
        return category switch
        {
            "conn.eof" => $"对端断开（EOF）：请求还没读完连接就断了{at}",
            "conn.reset" => $"连接被对端重置（RST）{at}",
            "dial.timeout" => $"拨号超时：{at.TrimStart('：')} 在时限内没连上",
            "dial.refused" => $"拨号被拒：{at.TrimStart('：')} 主动拒绝连接",
            "dial.failed" => $"拨号失败{at}",
            "dns.failed" => $"DNS 解析失败{at}",
            "tls.failed" => $"TLS 握手失败{at}",
            "net.unreachable" => $"网络不可达{at}",
            "auth.failed" => $"认证失败{at}",
            "tcp.rejected" => $"入站拒绝{at}",
            _ => Shorten(TrimPrefixes(line), 160)
        };
    }

    [GeneratedRegex(@"taking detour \[(?<tag>[a-z0-9_\-]+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex DetourTag();

    [GeneratedRegex(@"\[(?<tag>out_\d+_[a-z]+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex SingleOutTag();

    [GeneratedRegex(@"for \[(?:tcp|udp):(?<target>[^\]]+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex DetourTarget();

    private static bool IsNoise(string line)
    {
        var t = line;
        if (t.Contains("listening TCP on") || t.Contains("listening UDP on")) return true;
        if (t.Contains("started") && t.Contains("core: Xray")) return true;
        if (t.Contains("Reading config")) return true;
        if (t.Contains("dialing TCP to") || t.Contains("dialing UDP to")) return true;
        if (t.Contains("TCP Connect request") || t.Contains("UDP Connect request")) return true;
        if (t.Contains("Taking detour")) return false; // 老版本首字母大写
        // 只有带故障关键词的行才入库，避免 debug 级别把库冲爆。
        var lower = t.ToLowerInvariant();
        return !(lower.Contains("failed") || lower.Contains("error") || lower.Contains("timeout")
            || lower.Contains("refused") || lower.Contains("reset") || lower.Contains("eof")
            || lower.Contains("x509") || lower.Contains("certificate") || lower.Contains("handshake")
            || lower.Contains("unreachable") || lower.Contains("invalid") || lower.Contains("rejected")
            || lower.Contains("taking detour") || lower.Contains("tls") || lower.Contains("cipher"));
    }

    private static (string? host, int? port) detourTarget(string line)
    {
        var m = DetourTarget().Match(line);
        if (!m.Success) return (null, null);
        var v = m.Groups["target"].Value;
        var colon = v.LastIndexOf(':');
        if (colon <= 0) return (v, null);
        return (v[..colon], int.TryParse(v[(colon + 1)..], out var p) ? p : null);
    }

    /// <summary>把类别翻成人话，页面和 CSV 都用得着。</summary>
    public static string DescribeCategory(string category) => category switch
    {
        "tcp.accepted" => "建连成功",
        "tcp.rejected" => "入站拒绝",
        "auth.failed" => "认证失败",
        "dial.timeout" => "拨号超时",
        "dial.refused" => "拨号被拒",
        "dial.failed" => "拨号失败",
        "dns.failed" => "DNS 解析失败",
        "tls.failed" => "TLS 握手失败",
        "conn.reset" => "连接被重置",
        "conn.eof" => "连接 EOF",
        "net.unreachable" => "网络不可达",
        "probe.ok" => "探测正常",
        "probe.tcp.failed" => "探测：TCP 不通",
        "probe.tls.failed" => "探测：TLS 异常",
        "panel.sub" => "客户端拉订阅",
        "panel.quota" => "配额拦截",
        "log.overflow" => "日志量过大截断",
        "route.detour" => "路由命中",
        "dial.ok" => "出站连通",
        "other" => "其他",
        _ => category
    };

    public static long? EntryIdFromTag(string? tag)
    {
        if (string.IsNullOrEmpty(tag)) return null;
        var m = OutTag().Match(tag);
        return m.Success && long.TryParse(m.Groups[1].Value, out var id) ? id : null;
    }

    private static string StripTime(string raw)
    {
        var s = raw.TrimEnd('\r', '\n').Trim();
        var m = TimePrefix().Match(s);
        return m.Success ? s[m.Length..].Trim() : s;
    }

    private static string CategoryFromReason(string text)
    {
        var t = text.ToLowerInvariant();
        if (t.Contains("invalid user") || t.Contains("invalid username") || t.Contains("invalid password")
            || t.Contains("authentication failed") || t.Contains("invalid request")
            || t.Contains("invalid version") || t.Contains("failed to parse request")) return "auth.failed";
        if (t.Contains("no such host") || t.Contains("dns") || t.Contains("lookup ")) return "dns.failed";
        if (t.Contains("x509") || t.Contains("certificate") || t.Contains("tls handshake") || t.Contains("tls:")) return "tls.failed";
        if (t.Contains("i/o timeout") || t.Contains("context deadline exceeded") || t.Contains("timeout")) return "dial.timeout";
        if (t.Contains("connection refused")) return "dial.refused";
        if (t.Contains("connection reset") || t.Contains("broken pipe") || t.Contains("reset by peer")) return "conn.reset";
        if (t.Contains("no route to host") || t.Contains("network is unreachable")) return "net.unreachable";
        if (t.Contains("eof")) return "conn.eof";
        if (t.Contains("dial ")) return "dial.failed";
        if (t.Length == 0) return "other";
        return "tcp.rejected";
    }

    private static bool IsTlsRelated(string text)
    {
        var t = text.ToLowerInvariant();
        return t.Contains("tls") || t.Contains("x509") || t.Contains("certificate") || t.Contains("cipher") || t.Contains("alpn");
    }

    private static string TrimPrefixes(string line)
    {
        var idx = line.IndexOf("]: ", StringComparison.Ordinal);
        if (idx > 0 && idx < 60) return line[(idx + 3)..].Trim();
        return line;
    }

    private static string? Tag(string? value)
    {
        var v = value?.Trim();
        return string.IsNullOrWhiteSpace(v) ? null : v;
    }

    private static void SplitEndpoint(string value, out string? host, out int? port)
    {
        host = null;
        port = null;
        if (string.IsNullOrWhiteSpace(value)) return;
        var v = value.Trim();
        if (v.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase) || v.StartsWith("udp:", StringComparison.OrdinalIgnoreCase))
            v = v[4..];
        if (v.StartsWith('[') && v.Contains("]:"))
        {
            var end = v.IndexOf("]:", StringComparison.Ordinal);
            host = v[1..end];
            if (int.TryParse(v[(end + 2)..], out var p)) port = p;
            return;
        }
        var colon = v.LastIndexOf(':');
        if (colon <= 0) { host = v; return; }
        host = v[..colon];
        if (int.TryParse(v[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) port = parsed;
    }

    private static string Shorten(string value, int max)
        => value.Length <= max ? value : value[..max] + "…";
}
