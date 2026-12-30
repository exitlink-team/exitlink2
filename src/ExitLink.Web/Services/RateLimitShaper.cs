using System.Diagnostics;
using System.Text;
using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Infrastructure.Xray;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Services;

/// <summary>网卡上的一条整形桶：谁限速、限多少、按哪个 mark 命中。</summary>
public sealed record ShaperRule(string Kind, long RefId, string Label, int Mark, int RateMbps, int Nodes = 1);

/// <summary>限速下发的当前状态，面板上直接展示，运维不用再去服务器上敲 tc。</summary>
public sealed record ShaperStatus(bool AutoApply, bool Supported, string Reason, string? Interface,
    IReadOnlyList<ShaperRule> Rules, DateTime? AppliedAt, string? LastError, bool Applied)
{
    public int Nodes => Rules.Count(r => r.Kind == "node");
    public int Customers => Rules.Count(r => r.Kind == "customer");
}

/// <summary>
/// 把「节点限速 / 客户限速」真正落到网卡上。
///
/// 为什么这么绕：Xray 出站是同一个进程出去的，没法按客户直接限速；但出站 socket 可以打 SO_MARK，
/// 宿主机再按 mark 用 tc htb 分桶，就能做到「这个客户的流量一共 50Mbps」。
/// 面板这边负责两件事：算清楚每个节点该打哪个 mark（和 Xray 用同一份 <see cref="RateMarkPolicy"/>），
/// 以及按 mark 在默认网卡上建/更新 htb class。
///
/// 只在规则变化时重建成 tc 树（重建会有一瞬间不分桶），没变化就完全不碰网卡。
/// 非 root / 没装 tc / 容器里没 NET_ADMIN 时自动降级：状态里写清楚原因，不影响面板其它功能。
/// </summary>
public sealed class RateLimitShaper(
    IDbContextFactory<AppDbContext> dbf,
    ILogger<RateLimitShaper> log) : BackgroundService
{
    private static readonly string[] TcCandidates = ["/usr/sbin/tc", "/sbin/tc", "/usr/bin/tc", "/bin/tc"];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _tcPath;
    private string? _iface;
    private string? _probeReason;
    private bool _supported;
    private string? _appliedFingerprint;
    private DateTime? _appliedAt;
    private string? _lastError;
    private List<ShaperRule> _rules = [];
    private bool _autoApply = true;
    private bool _applied;
    // 内核/权限层面不给改网卡时，别再每分钟撞一次，也不刷屏日志；手动「立即下发」才会重试。
    private string? _blockedReason;
    private int _failStreak;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // 等 Xray 起来、库就绪再动网卡，避免启动瞬间和别的服务抢 qdisc。
        try { await Task.Delay(TimeSpan.FromSeconds(15), ct); }
        catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try { await SyncAsync(false, ct); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _lastError = ex.Message; log.LogWarning(ex, "限速下发失败"); }

            try { await Task.Delay(TimeSpan.FromSeconds(60), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>面板上「立即下发」/「清空」都走这里；force=true 时不看指纹强制重建。</summary>
    public async Task<ShaperStatus> SyncAsync(bool force, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var gateway = await db.GatewayConfigs.AsNoTracking().OrderBy(g => g.Id).FirstOrDefaultAsync(ct);
            _autoApply = gateway?.TcAutoApplyEnabled ?? true;
            _boost = OffPeakBoost(gateway);
            _rules = await BuildRulesAsync(db, _boost, ct);

            var (tc, iface, reason, supported) = Probe();
            _tcPath = tc;
            _iface = iface;
            _probeReason = reason;
            _supported = supported;

            if (!supported || tc is null || iface is null)
            {
                _lastError = null;
                _applied = false;
                return Snapshot(reason);
            }

            if (!_autoApply && !force)
                return Snapshot("自动下发已关闭，规则变化不会动网卡（可以手动点「立即下发」）");

            if (!force && _blockedReason is not null)
                return Snapshot(_blockedReason);

            var fingerprint = Fingerprint(_rules);
            if (!force && fingerprint == _appliedFingerprint && _applied)
                return Snapshot("");

            var (ok, message) = await ApplyRulesAsync(tc, iface, _rules, ct);
            _applied = ok;
            if (ok)
            {
                _failStreak = 0;
                _lastError = null;
                _blockedReason = null;
                _appliedFingerprint = fingerprint;
                _appliedAt = DateTime.UtcNow;
                log.LogInformation("限速已下发：{Iface} 上 {Count} 个桶（节点 {Nodes} / 客户 {Customers}）",
                    iface, _rules.Count, Snapshot("").Nodes, Snapshot("").Customers);
            }
            else
            {
                var friendly = Translate(message, iface);
                _lastError = friendly;
                // 同一个错误连撞两次就不是偶发了（权限/内核模块），记下来别再每分钟撞网卡。
                if (++_failStreak >= 2) _blockedReason = friendly;
                log.LogWarning("限速下发失败（第 {N} 次）：{Message}", _failStreak, message);
            }
            return Snapshot(ok ? "" : (_blockedReason ?? "下发失败：" + message));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>清空面板建的那棵 tc 树；清完状态回到「未下发」。</summary>
    public async Task<ShaperStatus> ClearAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var (tc, iface, reason, supported) = Probe();
            _probeReason = reason;
            _supported = supported;
            if (!supported || tc is null || iface is null) return Snapshot(reason);
            var (ok, message) = await ApplyRulesAsync(tc, iface, [], ct);
            _applied = false;
            if (ok) _blockedReason = null;
            _appliedFingerprint = null;
            _appliedAt = null;
            _lastError = ok ? null : message;
            return Snapshot(ok ? "已清空网卡上的限速（现在全部不限速）" : "清空失败：" + message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ShaperStatus Status() => Snapshot(_lastError is null ? "" : "上次下发失败：" + _lastError);

    private ShaperStatus Snapshot(string reason)
        => new(_autoApply, _supported, _supported ? reason : (_probeReason ?? "还没探测运行环境"),
            _iface, _rules, _appliedAt, _lastError, _applied && _supported);

    private static string Fingerprint(IReadOnlyList<ShaperRule> rules)
        => string.Join(';', rules.OrderBy(r => r.Mark).Select(r => $"{r.Mark}:{r.RateMbps}"));

    /// <summary>算这一轮该有哪些桶：节点单独限速优先，其次按客户合计。</summary>
    /// <summary>闲时倍数：1 = 不放大。按面板本地时间（UTC+8）判断。</summary>
    private int _boost = 1;

    private static int OffPeakBoost(GatewayConfig? gateway)
    {
        if (gateway is null || !gateway.OffPeakEnabled) return 1;
        var hour = DateTime.UtcNow.AddHours(8).Hour;
        var start = Math.Clamp(gateway.OffPeakStartHour, 0, 23);
        var end = Math.Clamp(gateway.OffPeakEndHour, 0, 24);
        var inWindow = start <= end ? hour >= start && hour < end : hour >= start || hour < end;
        if (!inWindow) return 1;
        return Math.Clamp(gateway.OffPeakMultiplierPercent, 100, 1000) / 100;
    }

    private static async Task<List<ShaperRule>> BuildRulesAsync(AppDbContext db, int boost, CancellationToken ct)
    {
        var custRows = await db.Customers.AsNoTracking()
            .Where(c => c.RateLimitMbps != null && c.RateLimitMbps > 0)
            .Select(c => new { c.Id, c.Name, c.RateLimitMbps })
            .ToListAsync(ct);
        var custRates = custRows.ToDictionary(c => c.Id, c => c.RateLimitMbps!.Value);
        var custNames = custRows.ToDictionary(c => c.Id, c => c.Name);

        var entries = await db.IpEntries.AsNoTracking()
            .Where(e => e.Status == EntryStatus.Enabled)
            .Select(e => new { e.Id, e.Address, e.Port, e.Remark, e.CustomerId, e.RateLimitMbps })
            .ToListAsync(ct);

        var rules = new List<ShaperRule>();
        foreach (var e in entries)
        {
            if (e.RateLimitMbps is not > 0 && (e.CustomerId is not { } cid0 || !custRates.ContainsKey(cid0))) continue;
            var custRate = e.CustomerId is { } cid && custRates.TryGetValue(cid, out var cr) ? cr : (int?)null;
            var (mark, rate) = RateMarkPolicy.Resolve(e.Id, e.CustomerId, e.RateLimitMbps, custRate);
            if (mark == 0 || rate <= 0) continue;
            if (boost > 1) rate *= boost;

            var label = string.IsNullOrWhiteSpace(e.Remark) ? $"{e.Address}:{e.Port}" : e.Remark!;
            if (e.RateLimitMbps is > 0)
            {
                var owner = e.CustomerId is { } cid2 && custNames.TryGetValue(cid2, out var cn) ? $" · 客户「{cn}」" : "";
                rules.Add(new ShaperRule("node", e.Id, $"节点 #{e.Id} {label}{owner}", mark, rate));
            }
            else
            {
                // 客户级只留客户名，具体哪几个节点由 Nodes 计数体现，一行写满反而看不清。
                var name = custNames.GetValueOrDefault(e.CustomerId!.Value, $"#{e.CustomerId}");
                rules.Add(new ShaperRule("customer", e.CustomerId!.Value, $"客户「{name}」", mark, rate));
            }
        }

        // 同一客户多个节点会给出同一个 mark：合并成一条桶，避免重复建 class。
        return rules
            .GroupBy(r => r.Mark)
            .Select(g => g.First() with { RateMbps = g.Min(x => x.RateMbps), Nodes = g.Sum(x => x.Nodes) })
            .OrderBy(r => r.Mark)
            .ToList();
    }

    private (string? Tc, string? Iface, string Reason, bool Supported) Probe()
    {
        _tcPath ??= TcCandidates.FirstOrDefault(File.Exists);
        var iface = _iface ?? DetectIface();
        if (_tcPath is null)
            return (null, null, "系统里没有 tc（iproute2），没法在网卡上整形", false);
        if (iface is null)
            return (_tcPath, null, "没识别出默认网卡，无法下发限速", false);
        if (!HasNetAdmin())
            return (_tcPath, iface, "这个运行环境没有 NET_ADMIN 权限，改不了网卡（容器部署默认就没有这个权限）", false);
        return (_tcPath, iface, "", true);
    }

    /// <summary>
    /// 直接看进程的实际能力位：euid==0 也不代表容器里能改网卡（Docker 默认就丢掉 NET_ADMIN），
    /// 与其下发一次再撞 EPERM，不如提前说清楚原因。
    /// </summary>
    private static bool HasNetAdmin()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var line = File.ReadLines("/proc/self/status")
                .FirstOrDefault(l => l.StartsWith("CapEff:", StringComparison.Ordinal));
            if (line is null) return false;
            var hex = line[(line.IndexOf(':') + 1)..].Trim();
            if (hex.Length == 0) return false;
            // CAP_NET_ADMIN = 12；空值（0000…）说明这个进程一个能力都没有。
            if (!ulong.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var caps)) return false;
            return (caps & (1UL << 12)) != 0;
        }
        catch { return false; }
    }

    private static string? DetectIface()
    {
        try
        {
            var psi = new ProcessStartInfo("ip", "-4 route show default")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(2000);
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var idx = Array.IndexOf(parts, "dev");
            return idx >= 0 && idx + 1 < parts.Length ? parts[idx + 1] : null;
        }
        catch { return null; }
    }

    private static async Task<(bool Ok, string Message)> ApplyRulesAsync(string tc, string iface,
        IReadOnlyList<ShaperRule> rules, CancellationToken ct)
    {
        // 规则为空就只把面板建的那棵树拆掉，回到「谁都不限速」。
        if (rules.Count == 0)
            return await RunScriptAsync($"set -u\n'{tc}' qdisc del dev '{iface}' root 2>/dev/null || true\n", ct);

        var sb = new StringBuilder();
        sb.AppendLine("set -u");
        sb.AppendLine($"'{tc}' qdisc del dev '{iface}' root 2>/dev/null || true");
        sb.AppendLine($"'{tc}' qdisc add dev '{iface}' root handle 1: htb default 30");
        // 默认桶给没限速的流量：足够大，不跟着被限的客户一起挨饿。
        sb.AppendLine($"'{tc}' class add dev '{iface}' parent 1: classid 1:30 htb rate 1000mbit ceil 1000mbit");
        var classId = 10;
        foreach (var r in rules)
        {
            sb.AppendLine($"'{tc}' class add dev '{iface}' parent 1: classid 1:{classId} htb rate {r.RateMbps}mbit ceil {r.RateMbps}mbit burst 128k cburst 128k");
            sb.AppendLine($"'{tc}' filter add dev '{iface}' parent 1: protocol ip handle 0x{r.Mark:x8} fw flowid 1:{classId}");
            classId++;
        }
        return await RunScriptAsync(sb.ToString(), ct);
    }

    private static async Task<(bool Ok, string Message)> RunScriptAsync(string script, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo("/bin/bash", ["-c", script])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using var p = Process.Start(psi);
            if (p is null) return (false, "无法启动 bash");
            var stderrTask = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            var err = await stderrTask;
            if (p.ExitCode == 0) return (true, "");
            var lines = (err ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct().Take(2).ToArray();
            return (false, lines.Length == 0 ? $"tc 退出码 {p.ExitCode}" : string.Join(" / ", lines));
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    /// <summary>把内核原始报错翻译成「下一步该干什么」，别让运维对着一行 RTNETLINK 发愣。</summary>
    private static string Translate(string message, string iface)
    {
        if (message.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase))
            return "内核拒绝改网卡（Operation not permitted）：容器里缺 NET_ADMIN，或宿主还有别的整形规则挡着。"
                + "给容器加 --cap-add=NET_ADMIN，或直接在宿主机 root 下跑手动脚本。";
        if (message.Contains("kind is unknown", StringComparison.OrdinalIgnoreCase))
            return $"内核没有 htb 整形模块（在 {iface} 上建不了 htb 队列）。装 iproute2 与 kernel-modules-extra（或 modprobe sch_htb）后点「立即下发」。";
        if (message.Contains("Cannot find device", StringComparison.OrdinalIgnoreCase))
            return $"网卡 {iface} 不存在了（换过网卡或改名），重启面板让它重新探测默认网卡。";
        return message;
    }

    /// <summary>把 tc 命令行的样子摊给运维看，方便和手写脚本对照。</summary>
    public static string PreviewScript(string iface, IReadOnlyList<ShaperRule> rules)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"sudo tc qdisc del dev {iface} root 2>/dev/null || true");
        sb.AppendLine($"sudo tc qdisc add dev {iface} root handle 1: htb default 30");
        sb.AppendLine($"sudo tc class add dev {iface} parent 1: classid 1:30 htb rate 1000mbit ceil 1000mbit");
        var classId = 10;
        foreach (var r in rules)
        {
            sb.AppendLine($"# {r.Label} → {r.RateMbps} Mbps (mark 0x{r.Mark:x8})");
            sb.AppendLine($"sudo tc class add dev {iface} parent 1: classid 1:{classId} htb rate {r.RateMbps}mbit ceil {r.RateMbps}mbit");
            sb.AppendLine($"sudo tc filter add dev {iface} parent 1: protocol ip handle 0x{r.Mark:x8} fw flowid 1:{classId}");
            classId++;
        }
        return sb.ToString();
    }
}
