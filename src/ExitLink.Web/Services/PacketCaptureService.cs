using System.Diagnostics;

namespace ExitLink.Web.Services;

/// <summary>
/// 30 秒抓包（v1.10 第三档）：在服务器侧用 tcpdump 抓 30 秒流量，生成 .pcap 供下载。
/// 面板只跑一条命令、只留一个任务；没装 tcpdump 或没权限时把原因原样告诉用户。
/// </summary>
public sealed class PacketCaptureService(ILogger<PacketCaptureService> log)
{
    public const int Seconds = 30;

    private readonly object _gate = new();
    private Job? _job;

    public sealed record Job(string Id, string Filter, DateTime StartedAt, string Path, string? Error, bool Done, long SizeBytes);

    public Job? Current
    {
        get { lock (_gate) return _job; }
    }

    public bool Running
    {
        get { lock (_gate) return _job is { Done: false, Error: null }; }
    }

    public string CaptureDir { get; } = Path.Combine(AppContext.BaseDirectory, "data", "captures");

    public string? LastPath => Current is { Done: true, Error: null, SizeBytes: > 0 } j ? j.Path : null;

    public Job Start(string? filter)
    {
        lock (_gate)
        {
            if (_job is { Done: false, Error: null }) throw new InvalidOperationException("上一次抓包还没结束，等它跑完");
            Directory.CreateDirectory(CaptureDir);
            var id = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
            var path = Path.Combine(CaptureDir, $"exitlink-{id}.pcap");
            var expr = string.IsNullOrWhiteSpace(filter) ? "tcp" : filter.Trim();
            var job = new Job(id, expr, DateTime.UtcNow, path, null, false, 0);
            _job = job;

            try
            {
                var psi = new ProcessStartInfo("tcpdump")
                {
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false
                };
                foreach (var arg in new[] { "-i", "any", "-nn", "-s", "0", "-w", path, "-G", Seconds.ToString(), "-W", "1", expr })
                    psi.ArgumentList.Add(arg);

                var proc = Process.Start(psi);
                if (proc is null)
                {
                    _job = job with { Done = true, Error = "起不来 tcpdump 进程" };
                    return _job;
                }
                _ = proc.StandardError.ReadToEndAsync();
                _ = Task.Run(async () =>
                {
                    using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(Seconds + 5));
                    try { await proc.WaitForExitAsync(timer.Token); }
                    catch (OperationCanceledException) { try { proc.Kill(true); } catch { } }
                    var size = File.Exists(path) ? new FileInfo(path).Length : 0;
                    var err = proc.ExitCode != 0 && size == 0 ? "tcpdump 退出码非 0，多半是没权限（需要 root/CAP_NET_RAW）" : null;
                    lock (_gate) _job = job with { Done = true, Error = err, SizeBytes = size };
                    log.LogInformation("抓包结束：{Path}（{Size} 字节）", path, size);
                });
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "启动 tcpdump 失败");
                _job = job with { Done = true, Error = "服务器上没有 tcpdump（或没有执行权限），先装：apt-get install -y tcpdump / yum install -y tcpdump" };
            }

            return _job;
        }
    }
}
