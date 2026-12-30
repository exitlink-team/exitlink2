using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Data;
using ExitLink.Application.Ops;
using ExitLink.Application.Proxy;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Application.Security;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Services;

/// <summary>聊天里的一条消息（User=true 是用户说的）。</summary>
public sealed record AiChat(bool User, string Text);

/// <summary>AI 调用了哪个工具、拿到什么，给界面上那几个小标签用。</summary>
public sealed record AiTrace(string Tool, string Title, string Summary);

/// <summary>需要用户点一下才能执行的写操作。</summary>
public sealed record AiPending(string Kind, long EntryId, string EntryName, bool Enable, string Title,
    long? QuotaBytes = null, long? CustomerId = null, int? Days = null,
    int? RateMbps = null, int? ConnLimit = null, string? PlanName = null);

public sealed record AiContext(long? EntryId, string? EntryName, int? Minutes,
    IReadOnlyCollection<string>? Perms = null, string? Role = null);

public sealed record AiReply(string? Text, string? Error, IReadOnlyList<AiTrace> Traces, AiPending? Pending);

public interface IAiAssistantService
{
    Task<AiReply> ChatAsync(IReadOnlyList<AiChat> history, AiContext ctx, CancellationToken ct);

    /// <summary>用户点了「确认」之后真正执行写操作，返回一句人话。</summary>
    Task<(string? Text, string? Error)> ConfirmAsync(AiPending pending, CancellationToken ct);
}

/// <summary>
/// 站内 AI 助手：不只读日志，整站都能查——节点剩余流量 / 到期 / 在线、代理日志、订阅、探测。
/// 走 OpenAI 兼容的 function calling；模型不支持工具时会退回「先摘一份站点摘要再问」的单轮模式。
/// 写操作（启停节点、清零用量）一律要用户在界面上点确认，执行后写审计（actor=AI 助手）。
/// </summary>
internal sealed class AiAssistantService(
    HttpClient http,
    IDbContextFactory<AppDbContext> dbf,
    IOpsService ops,
    IProxyLogService logs,
    IOnlineSnapshotService online,
    NodeProbeService prober,
    NodeSpeedTestService speedTest,
    ICustomerService customers,
    ExitLink.Application.Ops.IPlanService plans,
    ILogger<AiAssistantService> log) : IAiAssistantService
{
    private const int MaxRounds = 5;
    private static readonly TimeSpan PanelOffset = TimeSpan.FromHours(8);

    private const string SystemPrompt =
        "你是 ExitLink 转发面板站内的运维助手，能查整站数据（节点、流量、到期、在线、代理日志、订阅）并按需调用工具。\n" +
        "规则：\n" +
        "1. 先判断用户问的是哪一类（节点/流量/到期/在线/日志/订阅/站点状态），缺参数就先用工具查，不要反问答废话。\n" +
        "2. 能查到就直接给数值，带上单位和时间（时间一律北京时间 UTC+8），例如「剩余 12.6 GB，2026-01-15 12:00 到期，还有 18 天」。\n" +
        "3. 排障时按链路分段讲：客户 → 本机入口 → 出口节点 → 目标。指出是哪一段断，给依据（时间 + 事件）。\n" +
        "4. VLESS/REALITY 是加密隧道，只有连接级元数据，看不到包体和字节；不要编造日志里没有的东西。\n" +
        "5. 启停节点、清零用量属于写操作，必须先让用户确认，不要假装已经做完。\n" +
        "6. 回答用中文，短句、分点，先给结论。不要输出 Markdown 表格以外的复杂排版。";

    /// <summary>工具名 → 需要哪个板块权限。没在这张表里的工具默认按仪表盘放行。</summary>
    private static readonly Dictionary<string, string> ToolScope = new(StringComparer.OrdinalIgnoreCase)
    {
        ["node_list"] = "nodes",
        ["node_detail"] = "nodes",
        ["node_toggle"] = "nodes",
        ["node_reset_usage"] = "nodes",
        ["set_node_quota"] = "nodes",
        ["probe_node"] = "nodes",
        ["speed_test"] = "nodes",
        ["proxy_logs"] = "proxylogs",
        ["online_now"] = "online",
        ["site_status"] = "dashboard",
        ["subscription_list"] = "customers",
        ["customer_list"] = "customers",
        ["extend_customer"] = "customers",
        ["set_customer_limit"] = "customers",
        ["apply_plan"] = "customers",
        ["traffic_today"] = "traffic"
    };

    private sealed record ToolDef(string Name, object Json);

    private static readonly ToolDef[] ToolDefs = new[]
    {
        Tool("node_list", "列出所有节点及其实时状态：别名、状态、地址、已用/配额/剩余流量、到期时间与剩余天数、在线 IP 数、最近探测结果。查「还有多少流量」「多久到期」时用。",
            new { type = "object", properties = new { }, required = Array.Empty<string>() }),
        Tool("node_detail", "单个节点的详情：协议与端口、SOCKS 账号（密码已脱敏）、分组、限速、自动摘除、最近错误、最近 7 天每日流量。",
            new
            {
                type = "object",
                properties = new
                {
                    node = new { type = "string", description = "节点 ID（如 3）或别名关键字" }
                },
                required = new[] { "node" }
            }),
        Tool("proxy_logs", "查代理日志。可按节点、最近多少分钟、事件类别（tcp.accepted 建连成功 / dial.timeout 拨号超时 / dial.refused / dial.failed / connection.reset / eof / tls.handshake / dns / tcp.rejected 入站拒绝 / probe.ok / probe.fail）、级别（info/warn/error）、客户端 IP、关键字过滤。",
            new
            {
                type = "object",
                properties = new
                {
                    node = new { type = "string", description = "节点 ID 或别名关键字，留空为全部" },
                    minutes = new { type = "integer", description = "最近多少分钟，默认 60，最大 1440" },
                    category = new { type = "string", description = "事件类别，可留空" },
                    level = new { type = "string", description = "info / warn / error，可留空" },
                    client = new { type = "string", description = "客户端 IP，可留空" },
                    keyword = new { type = "string", description = "在目标域名 / 消息里模糊匹配，可留空" },
                    limit = new { type = "integer", description = "最多返回多少条，默认 40，最大 100" }
                },
                required = Array.Empty<string>()
            }),
        Tool("online_now", "当前在线情况：总在线 IP 数、每个节点在线 IP 和本次进程启动以来的上下行累计。",
            new { type = "object", properties = new { }, required = Array.Empty<string>() }),
        Tool("site_status", "面板与采集状态：Xray 日志采集开关、级别、保留天数、探测间隔、日志总条数、24 小时条数、最近一条时间、当前 AI 模型。",
            new { type = "object", properties = new { }, required = Array.Empty<string>() }),
        Tool("subscription_list", "客户订阅列表：名称、绑定节点、是否启用、访问次数、最近使用时间。",
            new { type = "object", properties = new { }, required = Array.Empty<string>() }),
        Tool("probe_node", "立刻从面板探测一个节点（TCP 建连 + 出网目标），返回可用性与耗时。用户说「测一下」「还能不能用」时用。",
            new
            {
                type = "object",
                properties = new { node = new { type = "string", description = "节点 ID 或别名关键字" } },
                required = new[] { "node" }
            }),
        Tool("speed_test", "服务器侧测速：从服务器经这个节点下载测速文件，返回真实带宽（Mbps）与延迟。用户问「速度多少」「带宽够不够」「卡不卡」时用。",
            new
            {
                type = "object",
                properties = new { node = new { type = "string", description = "节点 ID 或别名关键字" } },
                required = new[] { "node" }
            }),
        Tool("customer_list", "客户列表：名称、节点数、已用流量、配额、到期、是否开了自助页。用户问「哪个客户快用完了」「客户情况」时用。",
            new { type = "object", properties = new { }, required = Array.Empty<string>() }),
        Tool("traffic_today", "今日流量排行：每个节点今天的上行 / 下行 / 合计，以及全站合计。用户问「今天跑了多少」「哪个节点最费流量」时用。",
            new
            {
                type = "object",
                properties = new { top = new { type = "integer", description = "只看前几名，默认 10" } },
                required = Array.Empty<string>()
            }),
        Tool("node_toggle", "启用 / 停用节点。属于写操作，调用后界面会弹确认，不要在执行前就说已经改好。",
            new
            {
                type = "object",
                properties = new
                {
                    node = new { type = "string", description = "节点 ID 或别名关键字" },
                    enable = new { type = "boolean", description = "true 启用，false 停用" }
                },
                required = new[] { "node", "enable" }
            }),
        Tool("node_reset_usage", "把节点累计用量清零（配额重新开始算）。属于写操作，调用后界面会弹确认。",
            new
            {
                type = "object",
                properties = new { node = new { type = "string", description = "节点 ID 或别名关键字" } },
                required = new[] { "node" }
            }),
        Tool("set_node_quota", "改节点的流量配额（GB）。属于写操作，调用后界面会弹确认，不要先说改好了。",
            new
            {
                type = "object",
                properties = new
                {
                    node = new { type = "string", description = "节点 ID 或别名关键字" },
                    gb = new { type = "number", description = "新的配额，单位 GB；0 表示改成不限制" }
                },
                required = new[] { "node", "gb" }
            }),
        Tool("extend_customer", "给客户续期若干天（从原到期日顺延，没有到期就从现在算）。属于写操作，调用后界面会弹确认。",
            new
            {
                type = "object",
                properties = new
                {
                    customer = new { type = "string", description = "客户名字或 ID" },
                    days = new { type = "integer", description = "续多少天，常用 30 / 90 / 365" }
                },
                required = new[] { "customer", "days" }
            }),
        Tool("set_customer_limit", "改单个客户的限速与并发上限（rateMbps=每个客户端限速 Mbps，0 或省略表示不限；conn=并发连接上限，0 表示不限）。属于写操作，调用后界面会弹确认。",
            new
            {
                type = "object",
                properties = new
                {
                    customer = new { type = "string", description = "客户名字或 ID" },
                    rateMbps = new { type = "integer", description = "限速 Mbps，0 表示不限" },
                    conn = new { type = "integer", description = "并发连接上限，0 表示不限" }
                },
                required = new[] { "customer" }
            }),
        Tool("apply_plan", "把某个套餐套到客户身上：按套餐天数顺延到期、按套餐流量改配额、并记下套餐名。属于写操作，调用后界面会弹确认。",
            new
            {
                type = "object",
                properties = new
                {
                    customer = new { type = "string", description = "客户名字或 ID" },
                    plan = new { type = "string", description = "套餐名（可写部分关键字），用套餐列表里的名字" }
                },
                required = new[] { "customer", "plan" }
            })
    };

    private static ToolDef Tool(string name, string description, object parameters)
        => new(name, new { type = "function", function = new { name, description, parameters } });

    public async Task<AiReply> ChatAsync(IReadOnlyList<AiChat> history, AiContext ctx, CancellationToken ct)
    {
        var cfg = await LoadConfigAsync(ct);
        if (string.IsNullOrWhiteSpace(cfg.BaseUrl) || string.IsNullOrWhiteSpace(cfg.Model))
            return Fail("还没配置 AI：运维中心 → AI 诊断，填接口地址和模型名后再试。");
        if (string.IsNullOrWhiteSpace(cfg.ApiKey))
            return Fail("还没填 API Key：运维中心 → AI 诊断。");

        var allowed = AllowedKeys(ctx);
        var allowTools = ToolDefs
            .Where(d => allowed.Contains(ToolScope.GetValueOrDefault(d.Name, "dashboard")))
            .Select(d => d.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var denied = PermissionCatalog.All.Where(x => !allowed.Contains(x.Key)).Select(x => x.Label).ToArray();
        if (allowTools.Count == 0)
        {
            var who = string.IsNullOrWhiteSpace(ctx.Role) ? "当前账号" : $"当前账号（角色 {ctx.Role}）";
            var list = denied.Length == 0 ? "全部板块" : string.Join("、", denied);
            return Fail($"{who}没有可查询的板块权限（未开通：{list}）。要看数据请联系管理员在「用户与角色」里开通。");
        }

        // 用户问的明显是没开通的板块：直接拒绝，不把问题发给模型，免得它顺手猜一个数出来。
        var ask = history.LastOrDefault(m => m.User)?.Text ?? "";
        if (DenyLabel(ask, allowed) is { } deniedLabel)
            return Fail($"您没有这个权限查看（{deniedLabel}板块未对当前账号开放）。需要看的话请管理员在「用户与角色」里给「{ctx.Role}」勾上「{deniedLabel}」。");

        var traces = new List<AiTrace>();
        var messages = new List<object>
        {
            new { role = "system", content = SystemPrompt },
            new { role = "system", content = ContextLine(ctx) },
            new { role = "system", content = PermissionLine(ctx, allowed, denied) }
        };
        foreach (var m in history.TakeLast(12))
            messages.Add(new { role = m.User ? "user" : "assistant", content = m.Text });

        try
        {
            for (var round = 0; round < MaxRounds; round++)
            {
                var (content, calls, toolUnsupported) = await SendAsync(cfg, messages, withTools: true, ct, allowTools);
                if (toolUnsupported)
                {
                    // 模型不支持 function calling：补一份站点摘要，单轮回答。
                    var digest = await DigestAsync(ctx, allowed, ct);
                    var plain = new List<object>
                    {
                        new { role = "system", content = SystemPrompt + "\n下面这次请求不能用工具，站点数据摘要已附在最后，直接基于它回答。" },
                        new { role = "system", content = "站点数据摘要：\n" + digest }
                    };
                    plain.AddRange(messages.Skip(2));
                    var (text, _, _) = await SendAsync(cfg, plain, withTools: false, ct);
                    return new AiReply(text, null, traces, null);
                }

                if (calls.Count == 0)
                    return new AiReply(string.IsNullOrWhiteSpace(content) ? "（模型没有返回内容）" : content!.Trim(), null, traces, null);

                // 先把助手这一轮的工具调用请求塞回历史
                messages.Add(new { role = "assistant", content = content, tool_calls = calls.Select(c => new { id = c.Id, type = "function", function = new { name = c.Name, arguments = c.Args } }).ToArray() });

                foreach (var call in calls)
                {
                    if (call.Name is "node_toggle" or "node_reset_usage" or "set_node_quota" or "extend_customer"
                        or "set_customer_limit" or "apply_plan")
                    {
                        var (pending, note) = await MakePendingAsync(call, ct);
                        if (pending is null) { messages.Add(ToolMsg(call.Id, note)); continue; }
                        var label = call.Name switch
                        {
                            "node_toggle" => pending.Enable ? "准备启用节点" : "准备停用节点",
                            "node_reset_usage" => "准备清零用量",
                            "set_node_quota" => "准备改配额",
                            "set_customer_limit" => "准备改客户限速",
                            "apply_plan" => "准备套用套餐",
                            _ => "准备续期客户"
                        };
                        traces.Add(new AiTrace(call.Name, label, pending.Title));
                        return new AiReply(pending.Title, null, traces, pending);
                    }

                    var (result, trace) = await RunToolAsync(call, ctx, ct);
                    if (trace is not null) traces.Add(trace);
                    messages.Add(ToolMsg(call.Id, result));
                }
            }

            return new AiReply("这个问题要查的东西有点多，先给你查到的一部分：\n" + string.Join("\n", traces.Select(t => "· " + t.Summary)), null, traces, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new AiReply(null, "AI 接口 90 秒没回，换更快的模型或检查网络。", traces, null);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "AI 助手调用异常");
            return new AiReply(null, $"调用失败：{ex.Message}", traces, null);
        }
    }

    public async Task<(string? Text, string? Error)> ConfirmAsync(AiPending pending, CancellationToken ct)
    {
        try
        {
            if (pending.Kind == "node_toggle")
            {
                await ops.SetEntryStatusAsync(pending.EntryId, pending.Enable ? EntryStatus.Enabled : EntryStatus.Disabled, ct);
                await ops.RecordAuditAsync("AI 助手", pending.Enable ? "启用节点" : "停用节点", "IpEntry", pending.EntryId,
                    pending.EntryName, "由站内 AI 助手在用户确认后执行", ct);
                return ($"已{(pending.Enable ? "启用" : "停用")}「{pending.EntryName}」，Xray 配置已同步。", null);
            }

            if (pending.Kind == "node_quota" && pending.QuotaBytes is { } quotaBytes)
            {
                await ops.UpdateEntryAsync(new ExitLink.Application.Ops.EntryOpsEdit(pending.EntryId, TouchQuota: true, QuotaBytes: quotaBytes), ct);
                await ops.RecordAuditAsync("AI 助手", "改配额", "IpEntry", pending.EntryId, pending.EntryName,
                    quotaBytes == 0 ? "由 AI 助手改成不限" : $"由 AI 助手改成 {quotaBytes / 1024d / 1024 / 1024:0.##} GB", ct);
                return ($"已把「{pending.EntryName}」的配额改成 {(quotaBytes == 0 ? "不限" : $"{quotaBytes / 1024d / 1024 / 1024:0.##} GB")}。", null);
            }

            if (pending.Kind == "customer_extend" && pending.CustomerId is { } customerId && pending.Days is { } days)
            {
                await customers.BatchRenewAsync([customerId], days, ct);
                await ops.RecordAuditAsync("AI 助手", "客户续期", "Customer", customerId, pending.EntryName,
                    $"由 AI 助手续 {days} 天", ct);
                return ($"已给客户「{pending.EntryName}」续 {days} 天。", null);
            }

            if (pending.Kind == "customer_limit" && pending.CustomerId is { } limId)
            {
                await customers.SetLimitsAsync(limId, pending.RateMbps, pending.ConnLimit, ct);
                var txt = $"限速 {(pending.RateMbps is > 0 ? pending.RateMbps + " Mbps" : "不限")}、并发 {(pending.ConnLimit is > 0 ? pending.ConnLimit.ToString() : "不限")}";
                await ops.RecordAuditAsync("AI 助手", "改客户限速", "Customer", limId, pending.EntryName, $"由 AI 助手改成 {txt}", ct);
                return ($"已把客户「{pending.EntryName}」改成{txt}。", null);
            }

            if (pending.Kind == "customer_plan" && pending.CustomerId is { } planId && pending.PlanName is { } planName)
            {
                var plan = (await plans.ListAsync(ct)).FirstOrDefault(x => x.Name == planName);
                if (plan is null) return (null, "套餐不存在了，可能刚被删");
                if (plan.Days is > 0) await customers.BatchRenewAsync([planId], plan.Days, ct);
                var quota = plan.QuotaGb > 0 ? (long?)((long)plan.QuotaGb * 1024 * 1024 * 1024) : null;
                if (quota is not null)
                    await customers.BatchEditAsync(new ExitLink.Application.Ops.CustomerBatchEdit([planId], true, quota, false, null), ct);
                await customers.SetPlanAsync(planId, plan.Name, quota, plan.Days, ct);
                await ops.RecordAuditAsync("AI 助手", "套用套餐", "Customer", planId, pending.EntryName,
                    $"由 AI 助手套用套餐「{plan.Name}」：{plan.Days} 天 / {(quota is null ? "不限" : $"{quota / 1024d / 1024 / 1024:0.##} GB")}", ct);
                return ($"已把套餐「{plan.Name}」套到客户「{pending.EntryName}」：顺延 {plan.Days} 天，配额 {(quota is null ? "不限" : $"{quota / 1024d / 1024 / 1024:0.##} GB")}。", null);
            }

            if (pending.Kind == "node_reset_usage")
            {
                await ops.ResetUsageAsync(new[] { pending.EntryId }, ct);
                await ops.RecordAuditAsync("AI 助手", "清零用量", "IpEntry", pending.EntryId, pending.EntryName,
                    "由站内 AI 助手在用户确认后执行", ct);
                return ($"已把「{pending.EntryName}」的累计用量清零，配额重新开始算。", null);
            }

            return (null, "这个操作还不支持自动执行。");
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "AI 助手确认操作失败");
            return (null, $"执行失败：{ex.Message}");
        }
    }

    // ==== 与模型通信 ====

    private sealed record ToolCall(string Id, string Name, string Args);

    private async Task<(string? Content, List<ToolCall> Calls, bool ToolUnsupported)> SendAsync(
        Cfg cfg, List<object> messages, bool withTools, CancellationToken ct, IReadOnlyCollection<string>? allowTools = null)
    {
        var url = cfg.BaseUrl.TrimEnd('/') + "/chat/completions";
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.ApiKey!.Trim());

        var payload = new Dictionary<string, object?>
        {
            ["model"] = cfg.Model!.Trim(),
            ["temperature"] = 0.2,
            ["messages"] = messages
        };
        if (withTools)
        {
            var defs = allowTools is null
                ? ToolDefs
                : ToolDefs.Where(d => allowTools.Contains(d.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (defs.Length == 0)
            {
                // 一个工具都不许用：直接当成"不支持工具调用"，只给板块内的摘要，避免模型瞎猜。
                payload["messages"] = messages;
            }
            else
            {
                payload["tools"] = defs.Select(d => d.Json).ToArray();
                payload["tool_choice"] = "auto";
            }
        }

        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(90));
        using var resp = await http.SendAsync(req, cts.Token);
        var body = await resp.Content.ReadAsStringAsync(cts.Token);

        if (!resp.IsSuccessStatusCode)
        {
            if (withTools && (int)resp.StatusCode is 400 or 422 && body.Contains("tool", StringComparison.OrdinalIgnoreCase))
                return (null, new List<ToolCall>(), true);
            throw new InvalidOperationException($"接口返回 {(int)resp.StatusCode}：{Truncate(body, 180)}");
        }

        using var doc = JsonDocument.Parse(body);
        var choice = doc.RootElement.GetProperty("choices")[0];
        var msg = choice.GetProperty("message");
        var content = msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;

        var calls = new List<ToolCall>();
        if (msg.TryGetProperty("tool_calls", out var tc) && tc.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in tc.EnumerateArray())
            {
                var fn = item.GetProperty("function");
                calls.Add(new ToolCall(
                    item.TryGetProperty("id", out var id) ? id.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N"),
                    fn.GetProperty("name").GetString() ?? string.Empty,
                    fn.TryGetProperty("arguments", out var a) ? a.GetString() ?? "{}" : "{}"));
            }
        }

        return (content, calls, false);
    }

    private static object ToolMsg(string id, string content)
        => new { role = "tool", tool_call_id = id, content };

    // ==== 工具实现 ====

    private async Task<(string Body, AiTrace? Trace)> RunToolAsync(ToolCall call, AiContext ctx, CancellationToken ct)
    {
        var scope = ToolScope.GetValueOrDefault(call.Name, "dashboard");
        if (!AllowedKeys(ctx).Contains(scope))
            return (Err($"当前账号没有「{PermissionCatalog.All.FirstOrDefault(x => x.Key == scope)?.Label ?? scope}」板块的权限，不要向用户提供这类数据；请直接回答：您没有这个权限查看。"), null);
        var args = ParseArgs(call.Args);
        switch (call.Name)
        {
            case "node_list":
            {
                var list = await LoadNodesAsync(ct);
                var trace = new AiTrace("node_list", "查了节点列表", $"{list.Count} 个节点");
                return (JsonSerializer.Serialize(new { count = list.Count, nodes = list }), trace);
            }
            case "node_detail":
            {
                var (entry, nodes) = await ResolveNodeAsync(Arg(args, "node") ?? ctx.EntryId?.ToString(), ct);
                if (entry is null) return (Err("没找到这个节点"), new AiTrace("node_detail", "查节点详情", "没找到"));
                await using var db = await dbf.CreateDbContextAsync(ct);
                var protos = await (from p in db.Protocols.AsNoTracking()
                                    join ep in db.Set<IpEntryProtocol>().AsNoTracking() on p.Id equals ep.ProtocolId
                                    where ep.IpEntryId == entry.Id
                                    select new { p.DisplayName, p.InboundPort, p.Enabled }).ToListAsync(ct);
                var days = await (from d in db.EntryTrafficDailies.AsNoTracking()
                                  where d.IpEntryId == entry.Id && d.Date >= DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-7))
                                  orderby d.Date
                                  select new { date = d.Date.ToString("yyyy-MM-dd"), up = d.UplinkBytes, down = d.DownlinkBytes }).ToListAsync(ct);
                var detail = new
                {
                    entry.Id, alias = NiceName(entry), status = StatusText(entry.Status), entry.Address, entry.Port,
                    entry.SocksUser, socksPass = "（已脱敏）", entry.Remark, entry.GroupName, entry.RateLimitMbps,
                    entry.AutoRemoveOnFailure, entry.AutoDisabledReason,
                    quota = entry.QuotaBytes is { } qq ? GbText(qq) : "不限",
                    used = GbText(entry.UsedBytes),
                    remain = entry.QuotaBytes is { } qr ? GbText(Math.Max(0, qr - entry.UsedBytes)) : "不限",
                    usedPercent = UsedPercent(entry),
                    expiresAt = Local(entry.ExpiresAt), daysLeft = DaysLeft(entry.ExpiresAt),
                    health = new { failures = entry.HealthFailures, lastAt = Local(entry.LastHealthAt), error = entry.HealthError },
                    protocols = protos, last7Days = days
                };
                return (JsonSerializer.Serialize(detail), new AiTrace("node_detail", "查节点详情", $"#{entry.Id} {entry.Alias}"));
            }
            case "proxy_logs":
            {
                var limit = Math.Clamp(ArgInt(args, "limit") ?? 40, 5, 100);
                var minutes = Math.Clamp(ArgInt(args, "minutes") ?? ctx.Minutes ?? 60, 1, 1440);
                long? entryId = null;
                var nodeText = Arg(args, "node");
                if (!string.IsNullOrWhiteSpace(nodeText))
                {
                    var (entry, _) = await ResolveNodeAsync(nodeText, ct);
                    if (entry is not null) entryId = entry.Id;
                }
                else if (ctx.EntryId is { } ctxId) entryId = ctxId;

                var page = await logs.QueryAsync(new ProxyLogQuery(
                    FromUtc: DateTime.UtcNow.AddMinutes(-minutes),
                    EntryId: entryId,
                    Category: NullIfEmpty(Arg(args, "category")),
                    Level: NullIfEmpty(Arg(args, "level")),
                    ClientIp: NullIfEmpty(Arg(args, "client")),
                    Keyword: NullIfEmpty(Arg(args, "keyword")),
                    Page: 1,
                    PageSize: limit), ct);

                var rows = page.Rows.Select(r => new
                {
                    at = r.CreatedAt.Add(PanelOffset).ToString("MM-dd HH:mm:ss"),
                    node = r.EntryName ?? "未归属",
                    category = ExitLink.Infrastructure.Xray.XrayLogParser.DescribeCategory(r.Category),
                    level = r.Level,
                    client = r.ClientIp is null ? null : $"{r.ClientIp}:{r.ClientPort}",
                    target = r.TargetHost is null ? null : $"{r.TargetHost}:{r.TargetPort}",
                    ms = r.ConnectMs,
                    msg = Truncate(r.Message, 160)
                }).ToList();

                var trace = new AiTrace("proxy_logs", "查了代理日志", $"{page.Total} 条命中，取最近 {rows.Count} 条 / 近 {minutes} 分钟");
                return (JsonSerializer.Serialize(new { total = page.Total, minutes, categories = page.CategoryCounts, rows }), trace);
            }
            case "online_now":
            {
                var snap = await online.GetSnapshotAsync(ct);
                var nodes = await LoadNodesAsync(ct);
                var rows = nodes.Select(n =>
                {
                    snap.Entries.TryGetValue(n.Id, out var e);
                    return new
                    {
                        n.Id, alias = n.Alias, onlineIps = e?.OnlineIps.Count ?? 0,
                        ips = e?.OnlineIps.Take(5).ToArray() ?? Array.Empty<string>(),
                        upMb = Math.Round((e?.UplinkBytes ?? 0) / 1024d / 1024, 2),
                        downMb = Math.Round((e?.DownlinkBytes ?? 0) / 1024d / 1024, 2)
                    };
                }).ToList();
                var trace = new AiTrace("online_now", "查了在线情况", $"总在线 {snap.TotalOnlineIps} 个 IP");
                return (JsonSerializer.Serialize(new { xrayReachable = snap.XrayReachable, totalOnlineIps = snap.TotalOnlineIps, sampledAt = snap.SampledAt.ToOffset(PanelOffset).ToString("HH:mm:ss"), nodes = rows }), trace);
            }
            case "site_status":
            {
                var st = await logs.GetStatusAsync(ct);
                var cfg = await LoadConfigAsync(ct);
                var nodes = await LoadNodesAsync(ct);
                var body = new
                {
                    logEnabled = st.Enabled, level = st.LogLevel, retentionDays = st.RetentionDays,
                    probeMinutes = st.ProbeMinutes, totalRows = st.TotalRows, rows24h = st.Rows24h,
                    lastRowAt = Local(st.LastRowAt), nodes = nodes.Count,
                    nodesEnabled = nodes.Count(x => x.Status == nameof(EntryStatus.Enabled)),
                    aiModel = cfg.Model, serverTime = DateTime.UtcNow.Add(PanelOffset).ToString("yyyy-MM-dd HH:mm:ss")
                };
                return (JsonSerializer.Serialize(body), new AiTrace("site_status", "查了站点状态", $"{nodes.Count} 节点 / 24h {st.Rows24h} 条日志"));
            }
            case "speed_test":
            {
                var (entry, _) = await ResolveNodeAsync(Arg(args, "node") ?? ctx.EntryId?.ToString(), ct);
                if (entry is null) return (Err("没找到这个节点"), new AiTrace("speed_test", "服务器侧测速", "没找到"));
                var outcome = await speedTest.TestAsync(entry.Id, ct);
                if (outcome is null) return (Err("测速没跑起来"), new AiTrace("speed_test", "服务器侧测速", "失败"));
                var body = new
                {
                    entry.Id, entry.Alias, ok = outcome.Ok,
                    mbps = outcome.Mbps, mb = Math.Round(outcome.Bytes / 1024d / 1024, 1),
                    seconds = Math.Round(outcome.Seconds, 1), connectMs = outcome.LatencyMs,
                    error = outcome.Error, at = outcome.At.Add(PanelOffset).ToString("HH:mm:ss")
                };
                var note = outcome.Ok ? $"{outcome.Mbps:0.0} Mbps" : (outcome.Error ?? "失败");
                return (JsonSerializer.Serialize(body), new AiTrace("speed_test", "给节点测了速", $"#{entry.Id} {entry.Alias} → {note}"));
            }
            case "customer_list":
            {
                var rows = (await customers.ListAsync(ct)).Take(50).Select(c => new
                {
                    c.Id, c.Name, nodes = c.NodeCount, enabledNodes = c.EnabledNodes,
                    used = GbText(c.UsedBytes), quota = c.QuotaBytes is { } q ? GbText(q) : "不限",
                    usedPercent = c.QuotaBytes is { } q2 && q2 > 0 ? (int)Math.Round(c.UsedBytes * 100d / q2) : (int?)null,
                    expiresAt = Local(c.ExpiresAt), selfService = c.SelfServiceEnabled, enabled = c.Enabled
                }).ToList();
                return (JsonSerializer.Serialize(new { count = rows.Count, customers = rows }),
                    new AiTrace("customer_list", "查了客户", $"{rows.Count} 个客户"));
            }
            case "traffic_today":
            {
                var top = Math.Clamp(ArgInt(args, "top") ?? 10, 1, 50);
                var today = DateOnly.FromDateTime(DateTime.Now);
                await using var db = await dbf.CreateDbContextAsync(ct);
                var rows = await db.EntryTrafficDailies.AsNoTracking().Where(t => t.Date == today).ToListAsync(ct);
                var names = (await ops.GetEntryOpsAsync(ct)).ToDictionary(e => e.Id, e => e.Alias);
                var list = rows.OrderByDescending(t => t.TotalBytes).Take(top).Select(t => new
                {
                    nodeId = t.IpEntryId,
                    alias = names.GetValueOrDefault(t.IpEntryId, "#" + t.IpEntryId),
                    up = GbText(t.UplinkBytes), down = GbText(t.DownlinkBytes), total = GbText(t.TotalBytes)
                }).ToList();
                var body = new
                {
                    date = today.ToString("yyyy-MM-dd"),
                    total = GbText(rows.Sum(t => t.TotalBytes)),
                    top = list
                };
                return (JsonSerializer.Serialize(body), new AiTrace("traffic_today", "看了今天的流量", $"合计 {GbText(rows.Sum(t => t.TotalBytes))}"));
            }
            case "subscription_list":
            {
                var subs = await ops.ListSubscriptionsAsync(ct);
                var rows = subs.Select(s => new
                {
                    s.Id, s.Name, s.Enabled, hits = s.Hits,
                    node = s.EntryAlias ?? "-", lastUsedAt = Local(s.LastUsedAt)
                }).ToList();
                return (JsonSerializer.Serialize(new { count = rows.Count, items = rows }), new AiTrace("subscription_list", "查了订阅", $"{rows.Count} 条"));
            }
            case "probe_node":
            {
                var (entry, _) = await ResolveNodeAsync(Arg(args, "node") ?? ctx.EntryId?.ToString(), ct);
                if (entry is null) return (Err("没找到这个节点"), new AiTrace("probe_node", "探测节点", "没找到"));
                var outcome = await prober.ProbeAsync(entry.Id, ct);
                if (outcome is null) return (Err("探测没跑起来"), new AiTrace("probe_node", "探测节点", "失败"));
                var body = new
                {
                    entry.Id, entry.Alias, ok = outcome.Ok, latencyMs = outcome.LatencyMs,
                    error = outcome.Error, at = outcome.At.Add(PanelOffset).ToString("HH:mm:ss")
                };
                return (JsonSerializer.Serialize(body),
                    new AiTrace("probe_node", "探测了节点", $"#{entry.Id} {entry.Alias} → {(outcome.Ok ? $"{outcome.LatencyMs} ms" : "失败")}"));
            }
            default:
                return (Err($"没有这个工具：{call.Name}"), null);
        }
    }

    private async Task<(AiPending? Pending, string Note)> MakePendingAsync(ToolCall call, CancellationToken ct)
    {
        var args = ParseArgs(call.Args);

        async Task<CustomerRow?> FindCustomerAsync(string keyword)
        {
            var all = await customers.ListAsync(ct);
            return long.TryParse(keyword, out var cid)
                ? all.FirstOrDefault(c => c.Id == cid)
                : all.FirstOrDefault(c => c.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        if (call.Name is "set_customer_limit" or "apply_plan")
        {
            var kw = (Arg(args, "customer") ?? "").Trim();
            if (kw.Length == 0) return (null, Err("要说清楚是哪个客户"));
            var c = await FindCustomerAsync(kw);
            if (c is null) return (null, Err($"没找到客户「{kw}」"));

            if (call.Name == "set_customer_limit")
            {
                var rate = (int)(ArgNum(args, "rateMbps") ?? 0);
                var conn = (int)(ArgNum(args, "conn") ?? 0);
                if (rate < 0 || conn < 0) return (null, Err("限速和并发不能是负数"));
                var t = $"需要你确认：把客户「{c.Name}」改成限速 {(rate > 0 ? rate + " Mbps" : "不限")}、并发 {(conn > 0 ? conn.ToString() : "不限")}？（0 或留空表示不限）";
                return (new AiPending("customer_limit", c.Id, c.Name, true, t, CustomerId: c.Id,
                    RateMbps: rate > 0 ? rate : null, ConnLimit: conn > 0 ? conn : null), t);
            }

            var planKey = (Arg(args, "plan") ?? "").Trim();
            if (planKey.Length == 0) return (null, Err("要说清楚套哪个套餐"));
            var allPlans = await plans.ListAsync(ct);
            var plan = allPlans.FirstOrDefault(x => x.Name.Contains(planKey, StringComparison.OrdinalIgnoreCase));
            if (plan is null) return (null, Err($"没找到套餐「{planKey}」，现在有：{string.Join("、", allPlans.Select(x => x.Name))}"));

            var title = $"需要你确认：给客户「{c.Name}」套用套餐「{plan.Name}」？顺延 {plan.Days} 天，" +
                        $"配额 {(plan.QuotaGb > 0 ? $"{plan.QuotaGb} GB" : "不限")}，价格 ¥{plan.Price:0.##}（只记给你自己看）。";
            return (new AiPending("customer_plan", c.Id, c.Name, true, title, CustomerId: c.Id, Days: plan.Days,
                PlanName: plan.Name), title);
        }

        if (call.Name == "extend_customer")
        {
            var keyword = (Arg(args, "customer") ?? "").Trim();
            var days = (int)(ArgNum(args, "days") ?? 0);
            if (keyword.Length == 0 || days is <= 0 or > 3650) return (null, Err("要说清楚给哪个客户续多少天"));
            var hit = await FindCustomerAsync(keyword);
            if (hit is null) return (null, Err($"没找到客户「{keyword}」"));
            var title = $"需要你确认：给客户「{hit.Name}」续 {days} 天？" +
                        (hit.ExpiresAt is { } e ? $"当前到期 {e.Add(PanelOffset):yyyy-MM-dd HH:mm}（北京时间）。" : "当前是长期有效，续期后变成 {天数} 起算的到期。");
            return (new AiPending("customer_extend", hit.Id, hit.Name, true, title, CustomerId: hit.Id, Days: days), title);
        }

        var (entry, _) = await ResolveNodeAsync(Arg(args, "node"), ct);
        if (entry is null) return (null, Err("没找到这个节点"));

        var name = NiceName(entry);
        if (call.Name == "node_toggle")
        {
            var enable = ArgBool(args, "enable") ?? false;
            var title = enable
                ? $"需要你确认：启用「#{entry.Id} {name}」？"
                : $"需要你确认：停用「#{entry.Id} {name}」？停用后这个节点的客户端会立刻连不上。";
            return (new AiPending("node_toggle", entry.Id, name, enable, title), title);
        }

        if (call.Name == "set_node_quota")
        {
            var gb = ArgNum(args, "gb") ?? -1;
            if (gb < 0) return (null, Err("配额要给一个不小于 0 的 GB 数"));
            var bytes = (long)Math.Round(gb * 1024 * 1024 * 1024);
            var quotaTitle = gb == 0
                ? $"需要你确认：把「#{entry.Id} {name}」的配额改成不限？"
                : $"需要你确认：把「#{entry.Id} {name}」的配额改成 {gb:0.##} GB？已超配额的话会立刻停用。";
            return (new AiPending("node_quota", entry.Id, name, true, quotaTitle, QuotaBytes: bytes), quotaTitle);
        }

        var resetTitle = $"需要你确认：把「#{entry.Id} {name}」的累计用量清零？配额会重新开始算。";
        return (new AiPending("node_reset_usage", entry.Id, name, true, resetTitle), resetTitle);
    }

    // ==== 数据装配 ====

    private sealed record NodeRow(
        long Id, string Alias, string Status, string Address, int Port, string? GroupName,
        string Used, string Quota, string Remain, int? UsedPercent, string? ExpiresAt, int? DaysLeft,
        int OnlineIps, string? Probe, string? AutoDisabled);

    private async Task<List<NodeRow>> LoadNodesAsync(CancellationToken ct)
    {
        var entries = await ops.GetEntryOpsAsync(ct);
        OnlineCountSnapshot? snap = null;
        try { snap = await online.GetSnapshotAsync(ct); } catch (Exception ex) { log.LogDebug(ex, "AI 助手取在线快照失败"); }

        return entries.Take(80).Select(e => new NodeRow(
            e.Id, NiceName(e), StatusText(e.Status),
            e.Address, e.Port, e.GroupName,
            GbText(e.UsedBytes), e.QuotaBytes is { } q ? GbText(q) : "不限",
            e.QuotaBytes is { } q2 ? GbText(Math.Max(0, q2 - e.UsedBytes)) : "不限",
            UsedPercent(e), Local(e.ExpiresAt), DaysLeft(e.ExpiresAt),
            snap is not null && snap.Entries.TryGetValue(e.Id, out var oe) ? oe.OnlineIpCount : 0,
            e.LastHealthAt is null ? null : (e.HealthError is null ? "正常" : Truncate(e.HealthError, 40)),
            e.AutoDisabledReason)).ToList();
    }

    private async Task<(EntryOpsInfo? Entry, IReadOnlyList<EntryOpsInfo> All)> ResolveNodeAsync(string? key, CancellationToken ct)
    {
        var all = await ops.GetEntryOpsAsync(ct);
        if (string.IsNullOrWhiteSpace(key))
            return (all.Count == 1 ? all[0] : null, all);

        var k = key.Trim().TrimStart('#');
        if (long.TryParse(k, out var id))
        {
            var byId = all.FirstOrDefault(x => x.Id == id);
            if (byId is not null) return (byId, all);
        }

        var hit = all.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Alias) && x.Alias.Contains(k, StringComparison.OrdinalIgnoreCase))
                  ?? all.FirstOrDefault(x => x.Address.Contains(k, StringComparison.OrdinalIgnoreCase))
                  ?? all.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.GroupName) && x.GroupName.Contains(k, StringComparison.OrdinalIgnoreCase))
                  ?? all.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Remark) && x.Remark.Contains(k, StringComparison.OrdinalIgnoreCase));
        return (hit, all);
    }

    /// <summary>模型不支持工具时用的整站摘要，一次给全。</summary>
    /// <summary>问题里点到哪个被禁板块就返回它的中文名；同时点到已开通板块时放行（交给模型按权限回答）。</summary>
    private static string? DenyLabel(string text, HashSet<string> allowed)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var words = new (string Key, string[] Words)[]
        {
            ("online", ["在线", "连接数", "并发"]),
            ("nodes", ["节点", "出口", "IP 池", "端口"]),
            ("customers", ["客户", "套餐", "续费", "自助页"]),
            ("proxylogs", ["日志", "抓包", "报文", "握手"]),
            ("traffic", ["流量", "用量", "跑了多少"]),
            ("ops", ["巡检", "告警", "SLA", "可用性"]),
            ("tools", ["备份", "令牌", "API token", "测速"]),
            ("settings", ["设置", "证书", "SMTP", "邮箱"]),
            ("update", ["更新", "升级"]),
            ("dashboard", ["仪表盘", "总览", "概览"])
        };
        var hitDenied = words.Where(w => !allowed.Contains(w.Key) && w.Words.Any(x => text.Contains(x, StringComparison.OrdinalIgnoreCase)))
            .Select(w => PermissionCatalog.All.FirstOrDefault(i => i.Key == w.Key)?.Label ?? w.Key)
            .ToArray();
        if (hitDenied.Length == 0) return null;
        var hitAllowed = words.Any(w => allowed.Contains(w.Key) && w.Words.Any(x => text.Contains(x, StringComparison.OrdinalIgnoreCase)));
        return hitAllowed ? null : hitDenied[0];
    }

    /// <summary>当前账号能看的板块；ctx.Perms 为空时按 admin 全开（站内没有登录态调用的场景）。</summary>
    private static HashSet<string> AllowedKeys(AiContext ctx)
        => ctx.Perms is null
            ? PermissionCatalog.Parse(PermissionCatalog.AllKeys)
            : ctx.Perms.ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string PermissionLine(AiContext ctx, HashSet<string> allowed, string[] denied)
    {
        var ok = PermissionCatalog.All.Where(x => allowed.Contains(x.Key)).Select(x => x.Label);
        var me = string.IsNullOrWhiteSpace(ctx.Role) ? "当前账号" : $"当前账号（角色 {ctx.Role}）";
        var sb = new StringBuilder();
        sb.Append($"{me}能看的板块：{string.Join("、", ok)}。\n");
        if (denied.Length > 0)
        {
            sb.Append($"没开通的板块：{string.Join("、", denied)}。这些板块的数据一律不许查、不许猜、不许给数字；" +
                      "用户问到就只回一句「您没有这个权限查看」，并提示联系管理员开通对应板块。\n");
        }
        sb.Append("工具只下发了你有权限的那部分，不要假装查过没下发的工具。");
        return sb.ToString();
    }

    private async Task<string> DigestAsync(AiContext ctx, HashSet<string> allowed, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"站点时间 {DateTime.UtcNow.Add(PanelOffset):yyyy-MM-dd HH:mm:ss}（UTC+8）。");

        if (allowed.Contains("dashboard"))
        {
            var st = await logs.GetStatusAsync(ct);
            sb.AppendLine($"日志采集 {(st.Enabled ? "已开启" : "已关闭")}，级别 {st.LogLevel}，保留 {st.RetentionDays} 天，近 24h {st.Rows24h} 条。");
        }

        if (allowed.Contains("nodes") || allowed.Contains("online") || allowed.Contains("traffic"))
        {
            var nodes = await LoadNodesAsync(ct);
            var showOnline = allowed.Contains("online");
            sb.AppendLine(showOnline
                ? "节点：ID | 别名 | 状态 | 地址 | 已用/配额 GB | 剩余 GB | 到期 | 剩余天 | 在线 IP | 上次探测"
                : "节点：ID | 别名 | 状态 | 地址 | 已用/配额 GB | 剩余 GB | 到期 | 剩余天 | 上次探测");
            foreach (var n in nodes)
                sb.AppendLine(showOnline
                    ? $"{n.Id} | {n.Alias} | {n.Status} | {n.Address}:{n.Port} | 已用 {n.Used} / 配额 {n.Quota} | 剩 {n.Remain} | 到期 {n.ExpiresAt ?? "长期"} | 剩 {n.DaysLeft?.ToString() ?? "-"} 天 | 在线 {n.OnlineIps} | {n.Probe ?? "-"}"
                    : $"{n.Id} | {n.Alias} | {n.Status} | {n.Address}:{n.Port} | 已用 {n.Used} / 配额 {n.Quota} | 剩 {n.Remain} | 到期 {n.ExpiresAt ?? "长期"} | 剩 {n.DaysLeft?.ToString() ?? "-"} 天 | {n.Probe ?? "-"}");
        }

        if (allowed.Contains("proxylogs"))
        {
            var page = await logs.QueryAsync(new ProxyLogQuery(FromUtc: DateTime.UtcNow.AddMinutes(-(ctx.Minutes ?? 60)),
                EntryId: ctx.EntryId, Page: 1, PageSize: 40), ct);
            sb.AppendLine($"最近 {ctx.Minutes ?? 60} 分钟日志（共 {page.Total} 条）：时间 | 节点 | 事件 | 客户端 | 目标 | 结论");
            foreach (var r in page.Rows)
                sb.AppendLine($"{r.CreatedAt.Add(PanelOffset):MM-dd HH:mm:ss} | {r.EntryName ?? "未归属"} | {r.Category} | {r.ClientIp}:{r.ClientPort} | {r.TargetHost}:{r.TargetPort} | {Truncate(r.Message, 120)}");
        }

        sb.AppendLine($"（未开通的板块：{string.Join("、", PermissionCatalog.All.Where(x => !allowed.Contains(x.Key)).Select(x => x.Label))}，这些数据不要提供。）");
        return sb.ToString();
    }

    private static string ContextLine(AiContext ctx)
    {
        var node = ctx.EntryId is { } id ? $"#{id} {ctx.EntryName}".Trim() : "全部节点";
        var win = ctx.Minutes is { } m ? $"最近 {m} 分钟" : "未指定时间窗";
        return $"界面上下文：当前焦点 {node}，{win}。用户没另外说的时候，日志类问题就按这个范围查。";
    }

    private async Task<Cfg> LoadConfigAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var g = await db.GatewayConfigs.AsNoTracking().FirstAsync(ct);
        return new Cfg(g.AiBaseUrl, g.AiModel, g.AiApiKey);
    }

    private sealed record Cfg(string? BaseUrl, string? Model, string? ApiKey);

    // ==== 小工具 ====

    private static AiReply Fail(string message) => new(null, message, Array.Empty<AiTrace>(), null);

    private static JsonElement ParseArgs(string json)
    {
        try { using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json); return doc.RootElement.Clone(); }
        catch { using var doc = JsonDocument.Parse("{}"); return doc.RootElement.Clone(); }
    }

    private static string? Arg(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        if (!e.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(v.GetString()) ? null : v.GetString(),
            JsonValueKind.Number => v.ToString(),
            _ => null
        };
    }

    private static int? ArgInt(JsonElement e, string name)
    {
        var s = Arg(e, name);
        return int.TryParse(s, out var i) ? i : null;
    }

    private static double? ArgNum(JsonElement e, string name)
        => e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.Number => v.GetDouble(),
                JsonValueKind.String when double.TryParse(v.GetString(), out var d) => d,
                _ => null
            }
            : null;

    private static bool? ArgBool(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(v.GetString(), out var b) ? b : null,
            _ => null
        };
    }

    private static string Err(string message) => JsonSerializer.Serialize(new { error = message });

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string StatusText(EntryStatus s) => s switch
    {
        EntryStatus.Enabled => "启用",
        EntryStatus.Disabled => "停用",
        _ => s.ToString()
    };

    private static string GbText(long bytes)
    {
        var gb = bytes / 1024d / 1024 / 1024;
        return gb >= 1 ? gb.ToString("0.##") + " GB" : (bytes / 1024d / 1024).ToString("0.#") + " MB";
    }

    /// <summary>节点显示名：优先备注，去掉开头的 #，避免出现「#3 #3 美国自测」。</summary>
    private static string NiceName(EntryOpsInfo e)
    {
        var name = !string.IsNullOrWhiteSpace(e.Remark) ? e.Remark!
            : !string.IsNullOrWhiteSpace(e.Alias) ? e.Alias!
            : e.Address;
        // 面板里备注常写成「#3 美国自测」，回答时只留「美国自测」，避免与节点 ID 重复
        return System.Text.RegularExpressions.Regex.Replace(name, @"^\s*#?\s*\d+\s*[\-·:：]?\s*", "").Trim();
    }

    private static int? UsedPercent(EntryOpsInfo e)
        => e.QuotaBytes is { } q && q > 0 ? (int)Math.Round(e.UsedBytes * 100d / q) : null;

    private static string? Local(DateTime? utc) => utc?.Add(PanelOffset).ToString("yyyy-MM-dd HH:mm");

    private static int? DaysLeft(DateTime? utc)
        => utc is { } t ? (int)Math.Floor((t - DateTime.UtcNow).TotalDays) : null;

    private static string Truncate(string? s, int max)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max]);
}
