namespace ExitLink.Domain.Entities;

/// <summary>
/// 网关基础设施级配置（Reality 密钥、SNI 伪装目标等）。
/// 单例：表里固定一行 Id=1，由首次启动向导初始化。
/// </summary>
public class GatewayConfig
{
    public long Id { get; set; }

    // === Reality (VLESS) ===

    /// <summary>x25519 私钥（仅服务端用，注入到 inbound-vless.realitySettings.privateKey）。</summary>
    public string RealityPrivateKey { get; set; } = string.Empty;

    /// <summary>x25519 公钥（派生自私钥，用于客户端 VLESS 链接的 pbk 参数）。</summary>
    public string RealityPublicKey { get; set; } = string.Empty;

    /// <summary>Reality short IDs，逗号分隔（例 "a1b2c3d4,e5f60718"）。</summary>
    public string RealityShortIds { get; set; } = string.Empty;

    /// <summary>Reality target（流量伪装的真实目标，例 "example.org:443"），生成时同时写进 target 和 dest。</summary>
    public string RealityDest { get; set; } = string.Empty;

    /// <summary>Reality serverNames，逗号分隔。第一项写进客户端链接做 SNI，必须和 target 的域名一致（保存时校验）。</summary>
    public string RealityServerNames { get; set; } = string.Empty;

    /// <summary>VLESS flow，服务端只能是 "xtls-rprx-vision"（保存时校验）。</summary>
    public string RealityFlow { get; set; } = "xtls-rprx-vision";

    /// <summary>Reality shortPath（spx），例 "/"。</summary>
    public string RealitySpx { get; set; } = "/";

    // === 客户端链接默认 host（生成链接时的 ${host} 替换） ===

    /// <summary>对外服务的 host / IP，写到客户端链接的 @host:port 部分。空时自动取本机服务器 IP（见 IpEntryService.ResolveClientHostAsync）。</summary>
    public string? PublicHost { get; set; }

    public string BootstrapTemplate { get; set; } = "{}";

    // === 运维扩展（v1.2） ===

    /// <summary>告警推送地址（webhook，POST JSON）。空表示不推送，只在面板里看。</summary>
    public string? AlertWebhookUrl { get; set; }

    /// <summary>
    /// 面板只对内网开放：开启后只有回环 / 私网来源（或白名单里的 IP）能打开管理页，
    /// 订阅 /sub 和自测 /check 仍然公开。配合「绑定 127.0.0.1 + Nginx 反代」使用最稳。
    /// </summary>
    public bool PanelLanOnly { get; set; }

    // === 代理日志（v1.5） ===

    /// <summary>是否开启代理日志采集：开时把 Xray 接入日志写文件并后台解析入库。</summary>
    public bool ProxyLogEnabled { get; set; } = true;

    /// <summary>日志保留天数，默认 7，过期记录由后台任务删除；取值 1~30。</summary>
    public int ProxyLogRetentionDays { get; set; } = 7;

    /// <summary>写入 Xray 配置的日志级别：info（接入/拒绝，日常够用）或 debug（更细，量大）。</summary>
    public string ProxyLogLevel { get; set; } = "info";

    /// <summary>主动探测间隔（分钟）：对每个启用节点做 TCP / TLS 握手计时，0 表示关闭探测。</summary>
    public int ProxyProbeMinutes { get; set; } = 10;

    /// <summary>面板管理入口 IP 白名单，逗号分隔（支持 CIDR）。空表示不限制。</summary>
    public string? AdminIpAllowList { get; set; }

    /// <summary>单端口多协议（实验）：VLESS 走 TLS 443，非 VLESS 流量 fallback 到本机 HTTP 代理端口。</summary>
    public bool SinglePortEnabled { get; set; }

    /// <summary>Telegram 告警：BotFather 给的 token。和 ChatId 都填了才推。</summary>
    public string? TelegramBotToken { get; set; }

    /// <summary>Telegram 告警：接收消息的 chat_id（个人或群，群是负数）。</summary>
    public string? TelegramChatId { get; set; }

    /// <summary>HTTPS 入站证书要走 DNS-01 时用的域名（A 记录指向本机）。</summary>
    public string? ProxyCertDomain { get; set; }

    /// <summary>Cloudflare API Token（Zone.DNS Edit 权限），用于写 _acme-challenge TXT 记录。</summary>
    public string? CloudflareToken { get; set; }

    /// <summary>
    /// 上游健康巡检开关（v1.6）：默认开。关掉后巡检器不再探测节点上游 SOCKS5，
    /// 也不会自动摘除；到期 / 超额 / 站内通知照旧，只是不再做连通性巡检。
    /// </summary>
    public bool PatrolEnabled { get; set; } = true;

    /// <summary>提前多少天开始提示「快到期」。0 表示不提示。</summary>
    public int AlertExpiryDays { get; set; } = 3;

    /// <summary>用量达到配额的这个百分比时提示。0 表示不提示。</summary>
    public int AlertQuotaPercent { get; set; } = 80;

    /// <summary>到期后宽限多少天才自动删除节点。0 表示只停用、永不自动删。</summary>
    public int ExpireGraceDays { get; set; }

    /// <summary>AI 诊断用的 OpenAI 兼容接口地址，例：https://api.deepseek.com/v1 。留空=不启用。</summary>
    public string? AiBaseUrl { get; set; }

    /// <summary>AI 模型名，例：deepseek-chat / qwen-plus。</summary>
    public string? AiModel { get; set; }

    /// <summary>AI 接口的 API Key（只存本机库）。</summary>
    public string? AiApiKey { get; set; }

    // === v1.10：两步验证与每日摘要 ===

    /// <summary>TOTP 密钥（Base32）。开启后登录要再输 6 位动态码。</summary>
    public string? TotpSecret { get; set; }
    public bool TotpEnabled { get; set; }

    /// <summary>每天定时推一条「今天要到期 / 超额 / 异常」的摘要。</summary>
    public bool DigestEnabled { get; set; } = true;
    public int DigestHour { get; set; } = 9;
    public DateTime? DigestLastAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
