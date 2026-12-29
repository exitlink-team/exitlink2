using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Services;

/// <summary>
/// 服务器侧测速（v1.10 第三档）：真从服务器经这条节点下载一个测速文件，算 Mbps 并写入 NodeSpeedSample，
/// 页面据此画最近 24 小时的延迟 / 带宽曲线——看的是「服务器到出口」的真实质量，不是客户本地感受。
/// </summary>
public sealed class NodeSpeedTestService(
    IDbContextFactory<AppDbContext> dbf,
    NodeProbeService prober,
    IConfiguration cfg,
    ILogger<NodeSpeedTestService> log)
{
    public sealed record SpeedOutcome(long EntryId, bool Ok, double? Mbps, long Bytes, double Seconds, int? LatencyMs, string? Error, DateTime At);

    private string SpeedHost => cfg.GetValue("Ops:SpeedHost", "speed.cloudflare.com")!;
    private string SpeedPath => cfg.GetValue("Ops:SpeedPath", "/__down?bytes=15000000")!;
    private int MaxSeconds => cfg.GetValue("Ops:SpeedMaxSeconds", 10);

    public async Task<SpeedOutcome?> TestAsync(long entryId, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var entry = await db.IpEntries.FirstOrDefaultAsync(e => e.Id == entryId, ct);
        if (entry is null) return null;

        var outcome = await TestAsync(entry, ct);

        db.NodeSpeedSamples.Add(new NodeSpeedSample
        {
            IpEntryId = entry.Id,
            At = outcome.At,
            Ok = outcome.Ok,
            LatencyMs = outcome.LatencyMs,
            Mbps = outcome.Mbps,
            Bytes = outcome.Bytes,
            Seconds = (int)Math.Round(outcome.Seconds),
            Error = outcome.Error
        });
        // 只留 7 天，别让曲线表长成数据坟场
        var cutoff = DateTime.UtcNow.AddDays(-7);
        await db.NodeSpeedSamples.Where(s => s.At < cutoff).ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
        return outcome;
    }

    private async Task<SpeedOutcome> TestAsync(IpEntry entry, CancellationToken ct)
    {
        var at = DateTime.UtcNow;
        var sw = Stopwatch.StartNew();
        TcpClient? tcp = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(MaxSeconds + 6));

            Stream raw;
            if (entry.OutboundMode == OutboundMode.LocalDirect)
            {
                tcp = new TcpClient();
                await tcp.ConnectAsync(SpeedHost, 443, timeout.Token);
                raw = tcp.GetStream();
            }
            else
            {
                var (ok, error, client, stream) = await prober.OpenSocksAsync(entry, SpeedHost, 443, timeout.Token);
                if (!ok || client is null || stream is null)
                {
                    sw.Stop();
                    return new SpeedOutcome(entry.Id, false, null, 0, sw.Elapsed.TotalSeconds, null, error ?? "节点连不通", at);
                }
                tcp = client;
                raw = stream;
            }

            using (tcp)
            using (raw)
            {
                var connectMs = (int)sw.ElapsedMilliseconds;
                var ssl = new SslStream(raw, false, static (_, _, _, _) => true);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = SpeedHost,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, timeout.Token);

                var req = Encoding.ASCII.GetBytes(
                    $"GET {SpeedPath} HTTP/1.1\r\nHost: {SpeedHost}\r\nUser-Agent: ExitLink-SpeedTest/1.10\r\nAccept: */*\r\nConnection: close\r\n\r\n");
                await ssl.WriteAsync(req, timeout.Token);

                // 先把响应头读掉
                var headBuf = new StringBuilder();
                var one = new byte[1];
                while (!headBuf.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    if (await ssl.ReadAsync(one, timeout.Token) == 0) break;
                    headBuf.Append((char)one[0]);
                    if (headBuf.Length > 8192) break;
                }
                var header = headBuf.ToString();
                if (header.StartsWith("HTTP/", StringComparison.Ordinal) && !header.Contains(" 200 ") && !header.Contains(" 206 "))
                {
                    sw.Stop();
                    var firstLine = header.Split("\r\n")[0];
                    return new SpeedOutcome(entry.Id, false, null, 0, sw.Elapsed.TotalSeconds, connectMs,
                        $"测速站点返回 {firstLine}（可在运行设置里换 Ops:SpeedHost / Ops:SpeedPath）", at);
                }

                var buf = new byte[64 * 1024];
                long total = 0;
                var dl = Stopwatch.StartNew();
                while (dl.Elapsed < TimeSpan.FromSeconds(MaxSeconds))
                {
                    var read = await ssl.ReadAsync(buf, timeout.Token);
                    if (read == 0) break;
                    total += read;
                }
                dl.Stop();
                sw.Stop();

                if (total <= 0)
                {
                    return new SpeedOutcome(entry.Id, false, null, 0, sw.Elapsed.TotalSeconds, connectMs,
                        "下到 0 字节，测速站点可能被墙或限流", at);
                }

                var mbps = total * 8d / 1_000_000d / Math.Max(dl.Elapsed.TotalSeconds, 0.05);
                log.LogInformation("节点 {Id} 测速：{Bytes} 字节 / {Sec:0.0}s = {Mbps:0.0} Mbps", entry.Id, total, dl.Elapsed.TotalSeconds, mbps);
                return new SpeedOutcome(entry.Id, true, Math.Round(mbps, 1), total, dl.Elapsed.TotalSeconds, connectMs, null, at);
            }
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new SpeedOutcome(entry.Id, false, null, 0, sw.Elapsed.TotalSeconds, null, "测速超时（网络太差或节点挂了）", at);
        }
        catch (Exception ex)
        {
            sw.Stop();
            log.LogWarning(ex, "节点 {Id} 测速出错", entry.Id);
            return new SpeedOutcome(entry.Id, false, null, 0, sw.Elapsed.TotalSeconds, null, $"{ex.GetType().Name}: {ex.Message}", at);
        }
    }

    /// <summary>最近 N 小时的曲线数据（按时间升序）。</summary>
    public async Task<IReadOnlyList<NodeSpeedSample>> RecentAsync(long entryId, int hours, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var from = DateTime.UtcNow.AddHours(-hours);
        return await db.NodeSpeedSamples.AsNoTracking()
            .Where(s => s.IpEntryId == entryId && s.At >= from)
            .OrderBy(s => s.At)
            .Take(600)
            .ToListAsync(ct);
    }
}
