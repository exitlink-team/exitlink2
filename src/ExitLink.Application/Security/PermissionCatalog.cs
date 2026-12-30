namespace ExitLink.Application.Security;

/// <summary>
/// 面板板块权限清单：key 与路由一一对应，角色勾了哪些就能进哪些。
/// admin 角色不受限制（永远全开），其余角色按勾选放行。
/// </summary>
public static class PermissionCatalog
{
    public sealed record Item(string Key, string Label, string Group, string Route, string Hint);

    public const string AdminRole = "admin";

    public static readonly IReadOnlyList<Item> All =
    [
        new("dashboard", "仪表盘", "总览", "/", "总流量、在线数、告警概览"),
        new("nodes", "出口节点", "网络", "/ip-pool", "节点列表、协议、配额、启停"),
        new("online", "在线连接", "网络", "/online", "实时连接与来源 IP"),
        new("traffic", "流量", "网络", "/traffic", "按天、按节点的用量明细"),
        new("customers", "客户", "客户", "/ops/customers", "客户、额度、到期、自助地址"),
        new("tickets", "客户工单", "客户", "/ops/tickets", "客户在自助页提的问题，回复与关闭"),
        new("ipstock", "IP 库存池", "售卖", "/ops/ip-stock", "C 段建段、IP 入库、库存状态"),
        new("iporders", "IP 订单", "售卖", "/ops/ip-orders", "确认收款、自动分配、门户账号"),
        new("ipproducts", "商品价格", "售卖", "/ops/ip-products", "官网上架商品与定价"),
        new("ops", "运维中心", "运维", "/ops", "巡检、审计、通知、SLA"),
        new("tools", "工具箱", "运维", "/ops/tools", "备份、抓包、只读 API 令牌"),
        new("proxylogs", "代理日志", "运维", "/ops/proxy-logs", "四段转发日志与 AI 诊断"),
        new("check", "客户端自测", "运维", "/check", "用订阅地址在服务器侧代跑一次连通性自测"),
        new("settings", "运行设置", "系统", "/settings/gateway", "网关、证书、邮件、账号"),
        new("update", "系统更新", "系统", "/settings/update", "检查与安装新版本"),
    ];

    public static readonly string AllKeys = string.Join(',', All.Select(x => x.Key));

    /// <summary>客服这类一线角色默认能看的：在线连接 + 流量。</summary>
    public const string SupportDefaults = "dashboard,online,traffic,customers";

    /// <summary>把 URI 映射成板块 key，用于页面访问拦截。</summary>
    public static string? KeyForPath(string path)
    {
        var p = (path ?? "/").Split('?')[0].TrimEnd('/');
        if (p.Length == 0) p = "/";
        return p switch
        {
            "/" => "dashboard",
            "/ip-pool" => "nodes",
            "/online" => "online",
            "/traffic" => "traffic",
            _ when p.StartsWith("/ops/customers") => "customers",
            _ when p.StartsWith("/ops/tickets") => "tickets",
            _ when p.StartsWith("/ops/ip-stock") => "ipstock",
            _ when p.StartsWith("/ops/ip-orders") => "iporders",
            _ when p.StartsWith("/ops/ip-products") => "ipproducts",
            _ when p.StartsWith("/ops/line-quality") => "nodes",
            _ when p.StartsWith("/ops/tools") => "tools",
            _ when p.StartsWith("/ops/proxy-logs") => "proxylogs",
            _ when p.StartsWith("/check") => "check",
            _ when p.StartsWith("/ops") => "ops",
            _ when p.StartsWith("/settings/profile") => null, // 我的账号：登录即可访问
            _ when p.StartsWith("/settings/update") => "update",
            _ when p.StartsWith("/settings/users") => "settings",
            _ when p.StartsWith("/settings") => "settings",
            _ => null
        };
    }

    public static HashSet<string> Parse(string? csv)
        => (csv ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
