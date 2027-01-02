namespace ExitLink.Infrastructure.Xray;

public enum XrayStartupConfigMode
{
    MinimalBootstrap,
    FullSnapshot
}

public class XrayOptions
{
    public const string SectionName = "Xray";

    /// <summary>留空时按当前 RID 自动选择 tools/xray/xray.exe 或 tools/xray/xray。</summary>
    public string? BinaryPath { get; set; }

    /// <summary>由 Linux 启动脚本在本次服务的 nftables 限速规则加载成功后开启。</summary>
    public bool ExternalIpLimitEnabled { get; set; }

    /// <summary>
    /// Xray 启动快照路径。该文件由 DB 派生生成，供 xray run -c 加载，不是源配置。
    /// </summary>
    public string RuntimeConfigPath { get; set; } = "data/xray-runtime-config.json";

    /// <summary>
    /// 启动配置写入模式。默认写完整运行态快照，避免 Xray 重启后全量 gRPC 重放。
    /// </summary>
    public XrayStartupConfigMode StartupConfigMode { get; set; } = XrayStartupConfigMode.FullSnapshot;

    /// <summary>
    /// 运行态 gRPC 变更后是否同步刷新启动配置。
    /// 托管进程异常退出后还会从数据库重新生成完整快照。
    /// </summary>
    public bool RefreshStartupSnapshotOnRuntimeChange { get; set; } = true;

    /// <summary>生成 runtime config 时是否保留缩进。生产默认压缩以减少 IO 和文件体积。</summary>
    public bool IndentRuntimeConfigJson { get; set; }

    /// <summary>Xray gRPC 端点（与 bootstrap config 中 api inbound 一致）。</summary>
    public string GrpcEndpoint { get; set; } = "http://127.0.0.1:10085";

    /// <summary>单次 Xray gRPC 查询/控制调用的默认超时时间。</summary>
    public int GrpcCallTimeoutSeconds { get; set; } = 10;

    /// <summary>Reconcile 巡检间隔。</summary>
    public int ReconcileIntervalSeconds { get; set; } = 5;

    /// <summary>Reconcile 每批 gRPC 重放的 IpEntry 数量。</summary>
    public int ReconcileBatchSize { get; set; } = 500;

    /// <summary>变更队列合批等待窗口；批量导入时可显著减少重复 gRPC 下发和启动快照生成。</summary>
    public int ReconcileBatchWindowMilliseconds { get; set; } = 250;

    /// <summary>读取 Xray 出站流量计数和系统状态的间隔（秒）。</summary>
    public int TrafficStatsIntervalSeconds { get; set; } = 5;

    /// <summary>在线统计快照缓存时间；高连接数环境可调大以减少 Xray stats gRPC 压力。</summary>
    public int OnlineStatsCacheSeconds { get; set; } = 10;

    /// <summary>批量在线统计接口不可用时，最多回退查询多少个在线用户的 IP 明细；0 表示不回退。</summary>
    public int OnlineStatsFallbackMaxUsers { get; set; }

    /// <summary>单条增量推送失败后的最大重试次数。</summary>
    public int MaxRetryAttempts { get; set; } = 3;
}
