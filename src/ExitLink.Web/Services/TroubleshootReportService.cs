using System.Text;
using ExitLink.Application.Proxy;

namespace ExitLink.Web.Services;

/// <summary>一份排障报告的正文（Markdown）和给客户看的话术（纯文本）。</summary>
public sealed record TroubleshootReport(string Markdown, string ClientText, string Subject, int Rows);

/// <summary>
/// 把代理日志里的一行扩成一份能直接发出去的排障报告：
/// 当前这条的字段 + 同客户端前后 15 分钟的其他事件 + 结论 + 给客户的话。
/// 只读日志元数据，不碰包体（VLESS/REALITY 是加密的，看不到内容）。
/// </summary>
public sealed class TroubleshootReportService(IProxyLogService logs)
{
    private static readonly TimeSpan PanelOffset = TimeSpan.FromHours(8);

    public async Task<TroubleshootReport> BuildAsync(ProxyLogRow row, CancellationToken ct)
    {
        var related = new List<ProxyLogRow>();
        if (!string.IsNullOrWhiteSpace(row.ClientIp))
        {
            var page = await logs.QueryAsync(new ProxyLogQuery(
                FromUtc: row.CreatedAt.AddMinutes(-15),
                ToUtc: row.CreatedAt.AddMinutes(15),
                ClientIp: row.ClientIp,
                Page: 1,
                PageSize: 40), ct);
            related = page.Rows.Where(r => r.Id != row.Id).OrderBy(r => r.CreatedAt).ToList();
        }

        var md = new StringBuilder();
        var local = row.CreatedAt.Add(PanelOffset);
        md.AppendLine("# 连接排障报告");
        md.AppendLine();
        md.AppendLine($"- 时间：{local:yyyy-MM-dd HH:mm:ss}（北京时间）");
        md.AppendLine($"- 节点：{(row.EntryId is { } id ? $"#{id} " : "")}{row.EntryName ?? "未归属（没匹配到节点）"}");
        md.AppendLine($"- 客户端：{(row.ClientIp is null ? "-" : $"{row.ClientIp}:{row.ClientPort}")}");
        md.AppendLine($"- 目标：{(row.TargetHost is null ? "-" : $"{row.TargetHost}:{row.TargetPort}")}");
        md.AppendLine($"- 事件 / 级别：{row.Category} / {row.Level}");
        md.AppendLine($"- 耗时：TCP {(row.ConnectMs?.ToString() ?? "-")} ms / TLS {(row.TlsMs?.ToString() ?? "-")} ms");
        md.AppendLine($"- 入站 / 出站标签：{row.InboundTag ?? "-"} → {row.OutboundTag ?? "-"}");
        if (!string.IsNullOrWhiteSpace(row.TlsInfo)) md.AppendLine($"- TLS：{row.TlsInfo}");
        md.AppendLine();
        md.AppendLine("## 原始报文");
        md.AppendLine("```");
        md.AppendLine(string.IsNullOrWhiteSpace(row.Detail) ? row.Message : row.Detail);
        md.AppendLine("```");
        md.AppendLine();

        if (related.Count > 0)
        {
            md.AppendLine($"## 同一客户端前后 15 分钟的其他事件（{related.Count} 条）");
            md.AppendLine();
            md.AppendLine("| 时间 | 节点 | 事件 | 目标 | 耗时 | 结论 |");
            md.AppendLine("| --- | --- | --- | --- | --- | --- |");
            foreach (var r in related.Take(30))
            {
                md.AppendLine($"| {r.CreatedAt.Add(PanelOffset):MM-dd HH:mm:ss} | {r.EntryName ?? "-"} | {r.Category} | " +
                              $"{(r.TargetHost is null ? "-" : $"{r.TargetHost}:{r.TargetPort}")} | " +
                              $"{(r.ConnectMs?.ToString() ?? "-")} ms | {OneLine(r.Message)} |");
            }
            md.AppendLine();
        }

        var conclusion = Conclude(row, related);
        md.AppendLine("## 结论");
        md.AppendLine(conclusion);
        md.AppendLine();

        var clientText = ClientText(row, related, conclusion);
        md.AppendLine("## 可以直接发给客户的话");
        md.AppendLine();
        md.AppendLine("> " + clientText.Replace("\n", "\n> "));

        return new TroubleshootReport(md.ToString(), clientText,
            $"排障报告 {(row.EntryName ?? "未归属")} {local:MM-dd HH:mm}", related.Count + 1);
    }

    private static string OneLine(string s) => s.Replace("|", "／").Replace("\n", " ");

    /// <summary>
    /// 结论只从「能观测到的现象」推：握手有没有完成、TLS 有没有成、哪一段先断。
    /// 不下「IP 不能用」这种结论，也不猜客户端是手机还是电脑。
    /// </summary>
    private static string Conclude(ProxyLogRow row, IReadOnlyList<ProxyLogRow> related)
    {
        var category = row.Category;
        var msg = row.Message ?? "";

        if (category.Contains("EOF", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("EOF", StringComparison.OrdinalIgnoreCase))
        {
            return "连接在完成建连后由对方关闭（EOF）。如果 TLS 已完成、只是没有响应体，通常是目标网站或上游跳转先断；" +
                   "如果同一客户端短时间内多次出现，优先怀疑客户端侧的网络切换（Wi-Fi 与蜂窝切换、休眠唤醒）。";
        }
        if (row.Level.Equals("error", StringComparison.OrdinalIgnoreCase))
        {
            if (row.ConnectMs is null && row.TlsMs is null)
                return "连 TCP 都没建起来，先看节点端口与上游是否可达；这类多半出在「本机入口 → 出口节点」这一段。";
            if (row.TlsMs is not null && row.ConnectMs is not null)
                return "TCP 已完成但 TLS 没走完，常见于目标网站证书、SNI 不匹配，或中间链路重置（RST）。";
            return "事件被标记为 error，具体看上面的原始报文；同一客户端其他正常事件也在上面，可对照哪一段开始分叉。";
        }
        if (category.Contains("探测", StringComparison.OrdinalIgnoreCase))
            return "这是面板主动探测的结果，不是客户端请求。探测不通说明这条线路当前不可用，和客户端本身无关。";
        return "这条事件本身不是失败。要判断问题，建议把同一客户端相邻的几条一起看（上面已经列出），找出第一次异常的位置。";
    }

    private static string ClientText(ProxyLogRow row, IReadOnlyList<ProxyLogRow> related, string conclusion)
    {
        var node = row.EntryName ?? "这条线路";
        var when = row.CreatedAt.Add(PanelOffset).ToString("MM-dd HH:mm");
        var tail = related.Count > 0 ? $"同一时间段你这边还有 {related.Count} 条连接记录，我已一起核对。" : "";
        return $"您好，{when} 左右这条连接我这边已经查到记录：\n" +
               $"线路：{node}\n" +
               $"现象：{row.Category}（{row.Message}）\n" +
               $"判断：{conclusion}\n" +
               $"{tail}\n" +
               "麻烦您把客户端切到「全局/规则」再试一次，或换一个网络（比如手机热点）对比一下，把具体时间和访问的网站发我，我这边继续跟。";
    }
}
