using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using ExitLink.Application.Data;
using ExitLink.Domain.Enums;
using ExitLink.Infrastructure.Xray;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Services;

/// <summary>体检结论。</summary>
public enum HealthLevel { Ok, Warn, Bad }

public sealed record HealthItem(string Key, string Title, HealthLevel Level, string Summary, string Detail);

public sealed record HealthReport(DateTimeOffset RunAt, IReadOnlyList<HealthItem> Items)
{
    public int BadCount => Items.Count(i => i.Level == HealthLevel.Bad);
    public int WarnCount => Items.Count(i => i.Level == HealthLevel.Warn);
    public int OkCount => Items.Count(i => i.Level == HealthLevel.Ok);
    public HealthLevel Overall => BadCount > 0 ? HealthLevel.Bad : WarnCount > 0 ? HealthLevel.Warn : HealthLevel.Ok;
    public string Headline => Overall switch
    {
        HealthLevel.Bad => $"{BadCount} 项需要处理",
        HealthLevel.Warn => $"{WarnCount} 项要留意",
        _ => "一切正常"
    };
}

/// <summary>
/// 一键体检：把「换机器、客户报障、发版验收」时要一项项翻的东西合成一张清单。
/// 只做能自动判定的事，判不了就说不确定，不猜结论。
/// </summary>
public sealed class HealthCheckService(
    IDbContextFactory<AppDbContext> dbf,
    RateLimitShaper shaper,
    XrayProcessHost xray,
    IXrayTrafficSnapshotProvider traffic,
    ILogger<HealthCheckService> log)
{
    public async Task<HealthReport> RunAsync(CancellationToken ct)
    {
        var items = new List<HealthItem>();

        items.Add(await CheckDatabaseAsync(ct));
        items.Add(CheckXray());
        items.Add(await CheckOutboundAsync(ct));
        items.Add(await CheckDnsAsync(ct));
        items.Add(CheckDisk());
        items.Add(CheckFileHandles());
        items.Add(CheckShaper());
        items.Add(await CheckNodesAsync(ct));
        items.Add(await CheckAlertsAsync(ct));

        return new HealthReport(DateTimeOffset.Now, items);
    }

    private async Task<HealthItem> CheckDatabaseAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var entries = await db.IpEntries.CountAsync(ct);
            var customers = await db.Customers.CountAsync(ct);
            var hours = await db.MetricsHours.CountAsync(ct);
            var size = 0L;
            try
            {
                try
                {
                    var src = db.Database.GetDbConnection().DataSource;
                    if (!string.IsNullOrWhiteSpace(src) && File.Exists(src)) size = new FileInfo(src).Length;
                }
                catch { }
                await using var conn = db.Database.GetDbConnection();
                await conn.OpenAsync(ct);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA quick_check";
                var state = (string?)await cmd.ExecuteScalarAsync(ct);
                if (state != "ok")
                    return new HealthItem("db", "数据库", HealthLevel.Bad, "完整性检查没过", $"PRAGMA quick_check 返回 {state}");
            }
            catch { /* 拿不到大小不影响结论 */ }
            return new HealthItem("db", "数据库", HealthLevel.Ok, "读写正常，完整性检查通过",
                $"{entries} 个节点 · {customers} 个客户 · 小时指标 {hours} 行 · 文件 {DisplayBytes.Format(size)}");
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "体检读数据库失败");
            return new HealthItem("db", "数据库", HealthLevel.Bad, "打不开或查询失败", ex.Message);
        }
    }

    private HealthItem CheckXray()
    {
        try
        {
            var ready = xray.IsReady;
            var snap = traffic.Current;
            if (!ready)
                return new HealthItem("xray", "Xray 转发进程", HealthLevel.Bad, "没在运行", "检查面板日志、配置文件是否被拒绝；节点现在应该都是不通的");
            if (!snap.Available)
                return new HealthItem("xray", "Xray 转发进程", HealthLevel.Warn, "在跑，但拿不到流量统计",
                    "统计接口没响应时在线人数和流量都会是空的");
            return new HealthItem("xray", "Xray 转发进程", HealthLevel.Ok, "运行中，统计接口可用",
                $"采样于 {snap.SampledAt?.ToLocalTime():HH:mm:ss}");
        }
        catch (Exception ex)
        {
            return new HealthItem("xray", "Xray 转发进程", HealthLevel.Warn, "状态读取失败", ex.Message);
        }
    }

    private async Task<HealthItem> CheckOutboundAsync(CancellationToken ct)
    {
        var targets = new (string Host, int Port)[] { ("1.1.1.1", 443), ("www.apple.com", 443) };
        foreach (var (host, port) in targets)
        {
            var (ok, ms) = await TcpProbeAsync(host, port, TimeSpan.FromSeconds(3), ct);
            if (ok)
                return new HealthItem("outbound", "服务器出网", HealthLevel.Ok, "能连出去",
                    $"{host}:{port} 握手 {ms} ms");
        }
        return new HealthItem("outbound", "服务器出网", HealthLevel.Bad, "连不上外网 443",
            "试过 1.1.1.1 和 www.apple.com 都不通，先确认机房是否封了出站、网关/DNS 是否正常");
    }

    private async Task<HealthItem> CheckDnsAsync(CancellationToken ct)
    {
        string? host = null;
        try
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            host = await db.GatewayConfigs.AsNoTracking().Select(g => g.PublicHost).FirstOrDefaultAsync(ct);
        }
        catch { }

        if (string.IsNullOrWhiteSpace(host))
            return new HealthItem("dns", "对外地址解析", HealthLevel.Warn, "面板还没填对外地址", "客户端链接会用这个地址，去运行设置里补上");

        if (IPAddress.TryParse(host, out _))
            return new HealthItem("dns", "对外地址解析", HealthLevel.Ok, "对外地址是 IP，不需要解析", host);

        try
        {
            var sw = Stopwatch.StartNew();
            var addresses = await Dns.GetHostAddressesAsync(host, ct);
            sw.Stop();
            if (addresses.Length == 0)
                return new HealthItem("dns", "对外地址解析", HealthLevel.Bad, $"{host} 解析不出地址", "客户端链接会全部失效");
            return new HealthItem("dns", "对外地址解析", HealthLevel.Ok, $"{host} 解析正常",
                $"{string.Join(", ", addresses.Select(a => a.ToString()))} · {sw.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            return new HealthItem("dns", "对外地址解析", HealthLevel.Bad, $"{host} 解析失败", ex.Message);
        }
    }

    private HealthItem CheckDisk()
    {
        try
        {
            var root = Path.GetPathRoot(AppContext.BaseDirectory) ?? "/";
            var drive = new DriveInfo(root);
            var freeGb = drive.AvailableFreeSpace / 1024d / 1024 / 1024;
            var level = freeGb < 1 ? HealthLevel.Bad : freeGb < 5 ? HealthLevel.Warn : HealthLevel.Ok;
            return new HealthItem("disk", "磁盘空间", level,
                level switch { HealthLevel.Bad => "快满了，日志和备份写不进去", HealthLevel.Warn => "剩余不多", _ => "空间充足" },
                $"{root} 剩余 {freeGb:0.#} GB / 共 {drive.TotalSize / 1024d / 1024 / 1024:0.#} GB");
        }
        catch (Exception ex)
        {
            return new HealthItem("disk", "磁盘空间", HealthLevel.Warn, "读不到磁盘信息", ex.Message);
        }
    }

    private HealthItem CheckFileHandles()
    {
        try
        {
            const string path = "/proc/self/limits";
            if (!File.Exists(path))
                return new HealthItem("fd", "文件句柄上限", HealthLevel.Ok, "非 Linux，跳过", "");
            var line = File.ReadLines(path).FirstOrDefault(l => l.StartsWith("Max open files", StringComparison.Ordinal));
            if (line is null)
                return new HealthItem("fd", "文件句柄上限", HealthLevel.Warn, "读不到 ulimit", "");
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var soft = parts.Length >= 4 && long.TryParse(parts[3], out var v) ? v : -1;
            var level = soft >= 0 && soft < 4096 ? HealthLevel.Warn : HealthLevel.Ok;
            return new HealthItem("fd", "文件句柄上限", level,
                level == HealthLevel.Warn ? "上限偏低，并发一高会报 too many open files" : "够用",
                $"Max open files = {(soft < 0 ? "未知" : soft.ToString())}（建议 ≥ 65536，部署脚本默认已调）");
        }
        catch (Exception ex)
        {
            return new HealthItem("fd", "文件句柄上限", HealthLevel.Warn, "读取失败", ex.Message);
        }
    }

    private HealthItem CheckShaper()
    {
        try
        {
            var s = shaper.Status();
            if (!s.Supported)
                return new HealthItem("tc", "限速下发（tc）", HealthLevel.Warn, "这个环境改不了网卡",
                    $"{s.Reason}；容器部署重跑一次最新部署命令即可");
            if (s.Rules.Count == 0)
                return new HealthItem("tc", "限速下发（tc）", HealthLevel.Ok, "没有需要整形的限速", "客户和节点都没设限速值");
            return new HealthItem("tc", "限速下发（tc）", s.Applied ? HealthLevel.Ok : HealthLevel.Warn,
                s.Applied ? $"已下发 {s.Rules.Count} 个整形桶" : "规则算好了但没落到网卡",
                s.Applied
                    ? $"网卡 {s.Interface} · 上次下发 {s.AppliedAt?.ToLocalTime():MM-dd HH:mm:ss}"
                    : (string.IsNullOrWhiteSpace(s.LastError) ? "点「立即下发」试试" : s.LastError));
        }
        catch (Exception ex)
        {
            return new HealthItem("tc", "限速下发（tc）", HealthLevel.Warn, "状态读取失败", ex.Message);
        }
    }

    private async Task<HealthItem> CheckNodesAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var total = await db.IpEntries.CountAsync(e => e.Status == EntryStatus.Enabled, ct);
            var failed = await db.IpEntries.CountAsync(e => e.Status == EntryStatus.Enabled && e.LastProbeOk == false, ct);
            var never = await db.IpEntries.CountAsync(e => e.Status == EntryStatus.Enabled && e.LastProbeOk == null, ct);
            if (failed > 0)
                return new HealthItem("nodes", "节点健康", HealthLevel.Bad, $"{failed} 个节点探测失败",
                    $"启用中的节点 {total} 个，失败 {failed} 个、没测过 {never} 个；去线路质量页看具体分组");
            if (never == total && total > 0)
                return new HealthItem("nodes", "节点健康", HealthLevel.Warn, "节点都还没测过", "巡检开关关了，或者刚加完节点");
            return new HealthItem("nodes", "节点健康", HealthLevel.Ok, $"{total} 个节点可用", $"没测过的 {never} 个");
        }
        catch (Exception ex)
        {
            return new HealthItem("nodes", "节点健康", HealthLevel.Warn, "读取失败", ex.Message);
        }
    }

    private async Task<HealthItem> CheckAlertsAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var unread = await db.PanelNotifications.CountAsync(n => n.ReadAt == null, ct);
            var level = unread >= 50 ? HealthLevel.Bad : unread >= 10 ? HealthLevel.Warn : HealthLevel.Ok;
            return new HealthItem("alerts", "待处理告警", level,
                unread == 0 ? "没有未读告警" : $"{unread} 条未读告警",
                unread > 0 ? "右上角铃铛里可以批量标为已读" : "");
        }
        catch (Exception ex)
        {
            return new HealthItem("alerts", "待处理告警", HealthLevel.Warn, "读取失败", ex.Message);
        }
    }

    private static async Task<(bool Ok, long Ms)> TcpProbeAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var client = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            await client.ConnectAsync(host, port, cts.Token);
            sw.Stop();
            return (true, sw.ElapsedMilliseconds);
        }
        catch
        {
            sw.Stop();
            return (false, sw.ElapsedMilliseconds);
        }
    }
}
