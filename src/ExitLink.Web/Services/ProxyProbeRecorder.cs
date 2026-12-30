using ExitLink.Application.Proxy;
using ExitLink.Domain.Entities;
using ExitLink.Infrastructure.Xray;

namespace ExitLink.Web.Services;

/// <summary>
/// 把一个出口节点的主动探测结果写成代理日志。工作线程定时调、页面上「立即探测」也调这一份，
/// 保证两边记录的字段和口径一致。
/// </summary>
public static class ProxyProbeRecorder
{
    public static async Task ProbeAsync(IpEntry entry, IProxyLogService logs, TimeSpan timeout, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(entry.Remark) ? entry.Address : entry.Remark;
        var result = await UpstreamProbe.RunAsync(entry.Address, entry.Port, timeout, ct);

        var rows = new List<ProxyLogIngest>(2);
        if (!result.TcpOk)
        {
            rows.Add(new ProxyLogIngest("probe", "probe.tcp.failed", "error", entry.Id, name,
                TargetHost: entry.Address, TargetPort: entry.Port, ConnectMs: result.TcpMs,
                Message: $"探测：TCP 三次握手失败（{result.TcpError}）· 耗时 {result.TcpMs} ms",
                Detail: $"connect {entry.Address}:{entry.Port} → {result.TcpError}"));
        }
        else
        {
            var tlsPart = result.TlsOk
                ? $"TLS {result.TlsMs} ms（{result.TlsInfo}）"
                : $"TLS 未完成：{result.TlsError}";
            var level = result.TlsOk ? "info" : (IsTlsFault(result.TlsError) ? "warn" : "info");
            var category = result.TlsOk || !IsTlsFault(result.TlsError) ? "probe.ok" : "probe.tls.failed";
            rows.Add(new ProxyLogIngest("probe", category, level, entry.Id, name,
                TargetHost: entry.Address, TargetPort: entry.Port,
                ConnectMs: result.TcpMs, TlsMs: result.TlsMs, TlsInfo: result.TlsInfo,
                Message: $"探测：TCP {result.TcpMs} ms · {tlsPart}",
                Detail: result.Certificate));
        }

        await logs.AddAsync(rows, ct);
    }

    private static bool IsTlsFault(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return false;
        var e = error.ToLowerInvariant();
        return e.Contains("timeout") || e.Contains("x509") || e.Contains("certificate")
            || e.Contains("handshake") && !e.Contains("unexpected") || e.Contains("expired");
    }
}
