using System.Diagnostics;
using System.Net;
using Microsoft.EntityFrameworkCore;
using ExitLink.Application.Common;
using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;

namespace ExitLink.Web.Services;

public record ProbeResult(ProtocolCode Code, string ProtocolName, bool Ok, long ElapsedMs, string? Error);

/// <summary>
/// 客户端自测：面板本机通过自己的入站代理请求一次外网，验证「账号密码 + 端口 + 出站」这条链路。
/// VLESS / VMess 需要真实客户端协议栈，面板只能验证端口监听，界面上会标注。
/// </summary>
public sealed class SelfCheckService(AppDbContext db, ILogger<SelfCheckService> log)
{
    private const string TargetUrl = "http://cp.cloudflare.com/generate_204";

    public async Task<(string Alias, IReadOnlyList<ProbeResult> Results)> CheckEntryAsync(IpEntry entry, CancellationToken ct)
    {
        var protocols = await db.IpEntryProtocols.AsNoTracking()
            .Where(p => p.IpEntryId == entry.Id)
            .Include(p => p.Protocol)
            .Where(p => p.Protocol!.Enabled)
            .OrderBy(p => p.Protocol!.Code)
            .ToListAsync(ct);

        var results = new List<ProbeResult>();
        foreach (var ep in protocols)
        {
            var proto = ep.Protocol!;
            switch (proto.Code)
            {
                case ProtocolCode.Http:
                    results.Add(await ProbeAsync(proto, $"http://{IpEntryHost()}:{proto.InboundPort}", entry, ct));
                    break;
                case ProtocolCode.Https:
                    results.Add(await ProbeAsync(proto, $"https://{IpEntryHost()}:{proto.InboundPort}", entry, ct));
                    break;
                case ProtocolCode.Socks:
                    results.Add(await ProbeAsync(proto, $"socks5://{IpEntryHost()}:{proto.InboundPort}", entry, ct));
                    break;
                default:
                    results.Add(new ProbeResult(proto.Code, proto.DisplayName, false, 0,
                        "面板无法模拟这种协议，请在客户端里连一下：端口监听正常不代表能出网"));
                    break;
            }
        }

        var alias = string.IsNullOrWhiteSpace(entry.Remark) ? entry.Address : entry.Remark!;
        return (alias, results);
    }

    private static string IpEntryHost() => "127.0.0.1";

    private async Task<ProbeResult> ProbeAsync(Protocol p, string proxyUrl, IpEntry entry, CancellationToken ct)
    {
        var (user, pass) = XrayInboundUsers.Account(entry);
        var proxy = new WebProxy(proxyUrl) { BypassProxyOnLocal = false, Credentials = new NetworkCredential(user, pass) };
        using var handler = new SocketsHttpHandler
        {
            Proxy = proxy,
            UseProxy = true,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            // HTTPS 入站现在默认自签证书，自测只关心链路通不通。
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true }
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };

        var sw = Stopwatch.StartNew();
        try
        {
            using var response = await client.GetAsync(TargetUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            sw.Stop();
            var ok = (int)response.StatusCode is >= 200 and < 400;
            return new ProbeResult(p.Code, p.DisplayName, ok, sw.ElapsedMilliseconds,
                ok ? null : $"返回 HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            sw.Stop();
            log.LogInformation(ex, "自测 {Protocol} 失败", p.DisplayName);
            return new ProbeResult(p.Code, p.DisplayName, false, sw.ElapsedMilliseconds, Simplify(ex));
        }
    }

    internal static string Simplify(Exception ex) => ex switch
    {
        HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError } => "代理隧道被拒（账号密码或入站状态不对）",
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } => "连不上本地入站端口（端口没监听或被防火墙拦）",
        TaskCanceledException => "超时（出站不通或上游太慢）",
        HttpRequestException http when (http.StatusCode ?? 0) == HttpStatusCode.ProxyAuthenticationRequired => "账号密码不对（407）",
        _ => $"{ex.GetType().Name}: {ex.Message}"
    };
}
