using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Services;

/// <summary>
/// 节点检测（v1.7）：
/// 不只 ping 端口，而是真的走一遍这条出站——
///   · SOCKS5 落地：TCP 建连 → SOCKS5 握手（带账号密码）→ 对目标域名发 CONNECT，
///     拿到成功应答才算「可用」，耗时是这三步加起来的端到端毫秒数；
///   · 本机直出：直接连检测目标，通即置为可用，耗时即建连 RTT。
/// 结果写回 IpEntry 的 LastProbe* 字段，列表页直接显示，代理日志/巡检读到的是同一份数据。
/// </summary>
public sealed class NodeProbeService(
    IDbContextFactory<AppDbContext> dbf,
    IConfiguration cfg,
    ILogger<NodeProbeService> log)
{
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(8);

    /// <summary>检测结果（返回给 UI 用，同时也已经落库）。</summary>
    public sealed record Outcome(long EntryId, bool Ok, int LatencyMs, string? Error, DateTime At);

    private string SocksTarget => cfg.GetValue("Ops:ProbeSocksTarget", "www.apple.com:443")!;

    private string[] DirectTargets => (cfg.GetValue("Ops:ProbeDirectTargets", "www.apple.com:443,1.1.1.1:443") ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>按 ID 检测一个节点：跑探测 → 写回数据库 → 返回结果。</summary>
    public async Task<Outcome?> ProbeAsync(long entryId, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var entry = await db.IpEntries.FirstOrDefaultAsync(e => e.Id == entryId, ct);
        if (entry is null) return null;

        var outcome = await ProbeAsync(entry, ct);

        entry.LastProbeAt = outcome.At;
        entry.LastProbeOk = outcome.Ok;
        entry.LastProbeLatencyMs = outcome.Ok ? outcome.LatencyMs : null;
        entry.LastProbeError = outcome.Ok ? null : Shorten(outcome.Error);
        entry.LastHealthAt = outcome.At;
        if (outcome.Ok)
        {
            entry.HealthFailures = 0;
            entry.HealthError = null;
        }
        else
        {
            entry.HealthError = Shorten(outcome.Error);
        }

        // 供 24 小时曲线用的轻量采样（测速成功时另写一条带 Mbps 的）
        db.NodeSpeedSamples.Add(new NodeSpeedSample
        {
            IpEntryId = entry.Id,
            At = outcome.At,
            Ok = outcome.Ok,
            LatencyMs = outcome.Ok ? outcome.LatencyMs : null,
            Error = Shorten(outcome.Error)
        });

        await db.SaveChangesAsync(ct);
        return outcome;
    }

    /// <summary>对内存里的实体跑一次探测（巡检器直接用，不额外查库）。</summary>
    public async Task<Outcome> ProbeAsync(IpEntry entry, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var at = DateTime.UtcNow;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            var (ok, error) = entry.OutboundMode == OutboundMode.LocalDirect
                ? await ProbeDirectAsync(timeout.Token)
                : await ProbeSocks5Async(entry, timeout.Token);

            sw.Stop();
            return new Outcome(entry.Id, ok, (int)sw.ElapsedMilliseconds, error, at);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return new Outcome(entry.Id, false, (int)sw.ElapsedMilliseconds,
                $"检测超时（{ProbeTimeout.TotalSeconds:0} 秒还没走通）", at);
        }
        catch (SocketException ex)
        {
            sw.Stop();
            return new Outcome(entry.Id, false, (int)sw.ElapsedMilliseconds, $"网络不可达（{ex.SocketErrorCode}）", at);
        }
        catch (EndOfStreamException)
        {
            sw.Stop();
            return new Outcome(entry.Id, false, (int)sw.ElapsedMilliseconds,
                "上游握手没走完就断开（端口不对、账号密码不对，或者那台不是 SOCKS5）", at);
        }
        catch (IOException ex)
        {
            sw.Stop();
            return new Outcome(entry.Id, false, (int)sw.ElapsedMilliseconds, $"连接被上游断开（{ex.Message}）", at);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            log.LogWarning(ex, "检测节点 {Id} 出错", entry.Id);
            return new Outcome(entry.Id, false, (int)sw.ElapsedMilliseconds, $"{ex.GetType().Name}: {ex.Message}", at);
        }
    }

    /// <summary>检测所有「启用」节点，最多 6 路并发；progress 回报 (已完成, 总数)。</summary>
    public async Task<(int Ok, int Fail)> ProbeAllAsync(IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var ids = await db.IpEntries.AsNoTracking()
            .Where(e => e.Status == EntryStatus.Enabled)
            .OrderBy(e => e.Id)
            .Select(e => e.Id)
            .ToListAsync(ct);

        var total = ids.Count;
        progress?.Report((0, total));
        if (total == 0) return (0, 0);

        using var gate = new SemaphoreSlim(6);
        var done = 0;
        var ok = 0;
        var fail = 0;

        await Task.WhenAll(ids.Select(async id =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var result = await ProbeAsync(id, ct);
                if (result is { Ok: true }) Interlocked.Increment(ref ok);
                else Interlocked.Increment(ref fail);
            }
            finally
            {
                gate.Release();
                progress?.Report((Interlocked.Increment(ref done), total));
            }
        }));

        return (ok, fail);
    }

    // ---- 本机直出：直接连检测目标 ----

    private async Task<(bool Ok, string? Error)> ProbeDirectAsync(CancellationToken ct)
    {
        string? last = null;
        foreach (var target in DirectTargets)
        {
            var (host, port) = SplitTarget(target);
            if (port == 0) continue;
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(host, port, ct);
                if (tcp.Connected) return (true, null);
                last = $"{host}:{port} 没连上";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw; }
            catch (SocketException ex)
            {
                last = $"{host}:{port} {ex.SocketErrorCode}";
            }
        }

        return (false, $"本机出网不通（{last ?? "没有可用的检测目标"}）");
    }

    // ---- SOCKS5 落地：握手 + 认证 + CONNECT 到目标 ----

    private async Task<(bool Ok, string? Error)> ProbeSocks5Async(IpEntry entry, CancellationToken ct)
    {
        var (targetHost, targetPort) = SplitTarget(SocksTarget);
        if (targetPort == 0) return (false, "检测目标配置不对（Ops:ProbeSocksTarget）");

        var (ok, error, tcp, _) = await OpenSocksAsync(entry, targetHost, targetPort, ct);
        using (tcp)
        {
            return (ok, error);
        }
    }

    /// <summary>
    /// 打通一条「经该节点 SOCKS5 出去」的 TCP 连接并返回流（v1.10 服务器侧测速复用同一套握手）。
    /// 返回的 TcpClient 由调用方负责释放。
    /// </summary>
    public async Task<(bool Ok, string? Error, TcpClient? Client, Stream? Stream)> OpenSocksAsync(
        IpEntry entry, string targetHost, int targetPort, CancellationToken ct)
    {
        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(entry.Address, entry.Port, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            tcp.Dispose();
            return (false, $"连不上上游 {entry.Address}:{entry.Port}（{ex.GetType().Name}）", null, null);
        }
        var stream = tcp.GetStream();

        // 1. 握手：同时提供「免认证」「用户名密码」两种方式，由上游挑
        await stream.WriteAsync(new byte[] { 0x05, 0x02, 0x00, 0x02 }, ct);
        var greeting = new byte[2];
        await stream.ReadExactlyAsync(greeting, ct);
        if (greeting[0] != 0x05) { tcp.Dispose(); return (false, $"上游不是 SOCKS5（返回 0x{greeting[0]:X2}）", null, null); }
        if (greeting[1] == 0xFF) { tcp.Dispose(); return (false, "上游拒绝了所有认证方式", null, null); }

        if (greeting[1] == 0x02)
        {
            if (string.IsNullOrEmpty(entry.SocksUser))
            { tcp.Dispose(); return (false, "上游要求账号密码，但节点上没填", null, null); }

            var user = Encoding.UTF8.GetBytes(entry.SocksUser);
            var pass = Encoding.UTF8.GetBytes(entry.SocksPass);
            var auth = new byte[3 + user.Length + pass.Length];
            auth[0] = 0x01;
            auth[1] = (byte)user.Length;
            user.CopyTo(auth, 2);
            auth[2 + user.Length] = (byte)pass.Length;
            pass.CopyTo(auth, 3 + user.Length);
            await stream.WriteAsync(auth, ct);
            var reply = new byte[2];
            await stream.ReadExactlyAsync(reply, ct);
            if (reply[1] != 0x00) { tcp.Dispose(); return (false, "上游账号或密码不对（SOCKS5 认证失败）", null, null); }
        }
        else if (greeting[1] == 0x01)
        {
            // GSSAPI 之类，面板不支持
            tcp.Dispose();
            return (false, "上游要求不支持的认证方式（非免认证/账号密码）", null, null);
        }

        // 2. CONNECT 到检测目标，验证「能真的出去」
        var hostBytes = Encoding.ASCII.GetBytes(targetHost);
        var request = new byte[4 + 1 + hostBytes.Length + 2];
        request[0] = 0x05; // VER
        request[1] = 0x01; // CONNECT
        request[2] = 0x00; // RSV
        request[3] = 0x03; // ATYP = 域名
        request[4] = (byte)hostBytes.Length;
        hostBytes.CopyTo(request, 5);
        request[5 + hostBytes.Length] = (byte)(targetPort >> 8);
        request[6 + hostBytes.Length] = (byte)(targetPort & 0xFF);
        await stream.WriteAsync(request, ct);

        var head = new byte[4];
        await stream.ReadExactlyAsync(head, ct);
        if (head[0] != 0x05) { tcp.Dispose(); return (false, "上游应答格式不对（不是 SOCKS5）", null, null); }

        // 把剩余地址字段读掉，避免留下半包（长度按 ATYP 决定）
        var skip = head[3] switch
        {
            0x01 => 4 + 2,
            0x03 => 1 + 0 + 2, // 先读 1 字节长度
            0x04 => 16 + 2,
            _ => 0
        };
        if (head[3] == 0x03)
        {
            var len = new byte[1];
            await stream.ReadExactlyAsync(len, ct);
            skip = len[0] + 2;
        }
        if (skip > 0)
        {
            var tail = new byte[skip];
            try { await stream.ReadExactlyAsync(tail, ct); } catch (Exception) { /* 读不掉不影响结论 */ }
        }

        if (head[1] == 0x00) return (true, null, tcp, stream);

        tcp.Dispose();
        return (false, head[1] switch
        {
            0x01 => "上游自身出错（SOCKS5 general failure）",
            0x02 => "上游不允许该连接（connection not allowed）",
            0x03 => "上游网络不可达",
            0x04 => "上游连不到检测目标（host unreachable）",
            0x05 => "上游连不到检测目标（connection refused）",
            0x06 => "上游解析不了域名（TTL expired / DNS 失败）",
            0x07 => "上游不支持该命令",
            0x08 => "上游不支持该地址类型",
            _ => $"上游返回未知错误码 0x{head[1]:X2}"
        }, null, null);
    }

    private static (string Host, int Port) SplitTarget(string target)
    {
        var idx = target.LastIndexOf(':');
        if (idx <= 0) return (target, 0);
        return int.TryParse(target[(idx + 1)..], out var port) ? (target[..idx], port) : (target, 0);
    }

    private static string? Shorten(string? text)
        => string.IsNullOrWhiteSpace(text) ? null : (text.Length <= 160 ? text : text[..160] + "…");
}
