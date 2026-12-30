using System.Text;
using ExitLink.Application.Common;
using ExitLink.Application.Data;
using ExitLink.Application.Proxy;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Infrastructure.Xray;
using ExitLink.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ExitLink.Web.Workers;

/// <summary>
/// 代理日志采集器：
/// 1. 跟踪 Xray 的 access / error 日志文件（增量读，按行解析成结构化事件入库）；
/// 2. 定时对每个启用节点做 TCP / TLS 主动探测，记下三段耗时（面板→节点 TCP、面板→节点 TLS）；
/// 3. 按 GatewayConfig.ProxyLogRetentionDays 定期清理过期记录（默认 7 天），日志文件过大时截断。
/// 排查时按「出口节点 + 时间」就能判断问题出在客户到入口、还是入口到节点、还是节点之后。
/// </summary>
internal sealed class ProxyLogWorker(
    IDbContextFactory<AppDbContext> dbf,
    IOptions<XrayOptions> xrayOptions,
    IHostEnvironment env,
    ILogger<ProxyLogWorker> log) : BackgroundService
{
    private const long MaxReadBytesPerTick = 2 * 1024 * 1024;
    private const int MaxRowsPerTick = 1000;
    private const long TruncateAboveBytes = 32L * 1024 * 1024;

    private readonly TailState _access = new("xray-access.log", "xray-access");
    private readonly TailState _error = new("xray-error.log", "xray-error");

    private DateTime _lastPurge = DateTime.MinValue;
    private DateTime _lastProbe = DateTime.MinValue;
    private DateTime _configLoadedAt = DateTime.MinValue;
    private bool _enabled = true;
    private int _retentionDays = 7;
    private int _probeMinutes = 10;
    private string _logLevel = "info";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation("ProxyLogWorker 启动：日志目录 {Dir}", LogDirectory());
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await TickAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    log.LogWarning(ex, "代理日志采集一轮失败，等下一轮");
                }

                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private string LogDirectory()
    {
        var runtimePath = XrayPathResolver.ResolveRelative(xrayOptions.Value.RuntimeConfigPath, env);
        return Path.GetDirectoryName(Path.GetFullPath(runtimePath))!;
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await using var db = await dbf.CreateDbContextAsync(ct);

        if (_configLoadedAt == DateTime.MinValue || (now - _configLoadedAt).TotalSeconds > 30)
        {
            var gateway = await db.GatewayConfigs.AsNoTracking().FirstAsync(ct);
            _enabled = gateway.ProxyLogEnabled;
            _retentionDays = Math.Clamp(gateway.ProxyLogRetentionDays, 1, 30);
            _probeMinutes = Math.Clamp(gateway.ProxyProbeMinutes, 0, 240);
            _logLevel = string.Equals(gateway.ProxyLogLevel, "debug", StringComparison.OrdinalIgnoreCase) ? "debug" : "info";
            _configLoadedAt = now;
        }

        if (_enabled)
        {
            var nodes = await db.IpEntries.AsNoTracking()
                .Select(e => new { e.Id, e.Address, e.Port, e.Remark })
                .ToListAsync(ct);
            var byAddress = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var byName = new Dictionary<long, string>();
            foreach (var n in nodes)
            {
                byAddress[$"{n.Address}:{n.Port}"] = n.Id;
                byAddress.TryAdd(n.Address, n.Id);
                byName[n.Id] = string.IsNullOrWhiteSpace(n.Remark) ? n.Address : n.Remark;
            }

            var dir = LogDirectory();
            await IngestAsync(db, Path.Combine(dir, _access.FileName), _access, byAddress, byName, ct);
            await IngestAsync(db, Path.Combine(dir, _error.FileName), _error, byAddress, byName, ct);
        }

        if ((now - _lastPurge).TotalMinutes >= 10)
        {
            _lastPurge = now;
            var logs = new ProxyLogService(db);
            var removed = await logs.PurgeAsync(_retentionDays, ct);
            if (removed > 0) log.LogInformation("代理日志清理：删除 {Count} 条（保留 {Days} 天）", removed, _retentionDays);
        }

        if (_enabled && _probeMinutes > 0 && (now - _lastProbe).TotalMinutes >= _probeMinutes)
        {
            _lastProbe = now;
            await ProbeAllAsync(ct);
        }
    }

    private async Task IngestAsync(AppDbContext db, string path, TailState state,
        Dictionary<string, long> byAddress, Dictionary<long, string> byName, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            state.Offset = 0;
            state.Leftover = string.Empty;
            return;
        }

        var length = new FileInfo(path).Length;
        if (length < state.Offset) // 被截断 / 轮转过
        {
            state.Offset = 0;
            state.Leftover = string.Empty;
        }
        if (length == state.Offset) return;

        var take = (int)Math.Min(MaxReadBytesPerTick, length - state.Offset);
        var buffer = new byte[take];
        await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            fs.Seek(state.Offset, SeekOrigin.Begin);
            var read = 0;
            while (read < take)
            {
                var n = await fs.ReadAsync(buffer.AsMemory(read, take - read), ct);
                if (n == 0) break;
                read += n;
            }
            take = read;
        }
        state.Offset += take;

        var text = state.Leftover + Encoding.UTF8.GetString(buffer, 0, take);
        var lines = text.Split('\n');
        state.Leftover = lines[^1];
        if (lines.Length <= 1) return;

        var rows = new List<ProxyLogIngest>();
        var dropped = 0;
        for (var i = 0; i < lines.Length - 1; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parsed = state.Source == "xray-access" ? XrayLogParser.ParseAccess(line) : XrayLogParser.ParseError(line);
            if (parsed is null) continue;
            // 「出站连通」每个连接都会打一条，只有 debug 级别才收，info 下保持库干净。
            if (parsed.Category == "dial.ok" && _logLevel != "debug") continue;

            var entryId = parsed.EntryId;
            if (entryId is null && parsed.TargetHost is { } th)
            {
                if (byAddress.TryGetValue($"{th}:{parsed.TargetPort}", out var id)) entryId = id;
                else if (byAddress.TryGetValue(th, out id)) entryId = id;
            }
            var entryName = entryId is { } eid && byName.TryGetValue(eid, out var nm) ? nm : null;

            rows.Add(new ProxyLogIngest(parsed.Source, parsed.Category, parsed.Level, entryId, entryName,
                parsed.ClientIp, parsed.ClientPort, parsed.TargetHost, parsed.TargetPort,
                parsed.InboundTag, parsed.OutboundTag, null, null, parsed.TlsInfo,
                parsed.Message, parsed.Detail));
        }

        if (rows.Count > MaxRowsPerTick)
        {
            dropped = rows.Count - MaxRowsPerTick;
            rows = rows.GetRange(rows.Count - MaxRowsPerTick, MaxRowsPerTick);
        }

        if (dropped > 0)
            rows.Add(new ProxyLogIngest("panel", "log.overflow", "warn", null, null,
                Message: $"一轮采集有 {dropped} 条日志被丢弃（超出 {MaxRowsPerTick} 条上限），可把日志级别调回 info",
                Detail: state.FileName));

        if (rows.Count > 0)
        {
            var logs = new ProxyLogService(db);
            await logs.AddAsync(rows, ct);
        }

        if (length > TruncateAboveBytes)
        {
            try
            {
                await using (var truncate = new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                {
                    // 只留空文件，避免 data 目录无限膨胀；开着的句柄是 append 写，位置会回到 0。
                }
                state.Offset = 0;
                state.Leftover = string.Empty;
                rows.Add(new ProxyLogIngest("panel", "log.truncated", "info", null, null,
                    Message: $"日志文件超过 {TruncateAboveBytes / 1024 / 1024} MB，已清空（记录早已入库）", Detail: state.FileName));
                var logs2 = new ProxyLogService(db);
                await logs2.AddAsync(rows.GetRange(rows.Count - 1, 1), ct);
            }
            catch (Exception ex)
            {
                log.LogDebug(ex, "日志文件截断失败（忽略）");
            }
        }
    }

    /// <summary>手动触发一轮探测，不受「探测间隔」限制（页面上「立即探测」用）。</summary>
    public Task ProbeOnceAsync(CancellationToken ct) => ProbeAllAsync(ct);

    private async Task ProbeAllAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var nodes = await db.IpEntries.AsNoTracking()
            .Where(e => e.Status == EntryStatus.Enabled)
            .OrderBy(e => e.Id).Take(500)
            .ToListAsync(ct);
        if (nodes.Count == 0) return;

        using var gate = new SemaphoreSlim(8);
        var timeout = TimeSpan.FromSeconds(8);
        var tasks = nodes.Select(async node =>
        {
            await gate.WaitAsync(ct);
            try
            {
                await using var scope = await dbf.CreateDbContextAsync(ct);
                var logs = new ProxyLogService(scope);
                await ProxyProbeRecorder.ProbeAsync(node, logs, timeout, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogDebug(ex, "节点 {Id} 探测失败", node.Id);
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
    }

    private sealed class TailState(string fileName, string source)
    {
        public string FileName { get; } = fileName;
        public string Source { get; } = source;
        public long Offset { get; set; }
        public string Leftover { get; set; } = string.Empty;
    }
}
