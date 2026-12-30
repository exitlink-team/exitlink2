using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MudBlazor.Services;
using Serilog;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Common;
using ExitLink.Application.Crypto;
using ExitLink.Application.Data;
using ExitLink.Application.IpPool;
using ExitLink.Application.IpStore;
using ExitLink.Application.LinkBuilders;
using ExitLink.Application.Ops;
using ExitLink.Application.Settings;
using ExitLink.Application.Setup;
using ExitLink.Application.Users;
using ExitLink.Domain.Entities;
using ExitLink.Infrastructure.Identity;
using ExitLink.Infrastructure.Xray;
using ExitLink.Web.Components;
using ExitLink.Web.Endpoints;
using ExitLink.Web.Services;
using ExitLink.Web.Workers;

var resetPassword = args is ["reset-password", ..];
if (resetPassword && args.Length != 1)
{
    Console.Error.WriteLine("用法：reset-password（请按提示输入密码，不要在命令行中传递密码）");
    Environment.ExitCode = 1;
    return;
}
var builder = WebApplication.CreateBuilder(resetPassword ? [] : args);

// ---------- Serilog ----------
builder.Host.UseSerilog((ctx, services, cfg) => cfg
    .ReadFrom.Configuration(ctx.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext());

// ---------- Configuration shortcuts ----------
var cfg = builder.Configuration;
// 安装器传入的是浏览器使用的 IP，不一定在本机网卡上（例如 NAT）。
var panelAddress = cfg["Panel:PublicIPv4"];
var publicPanel = !string.IsNullOrEmpty(panelAddress);
IPAddress? panelIp = null;
if (publicPanel)
{
    if (panelAddress != "auto" && (!IPAddress.TryParse(panelAddress, out panelIp) ||
        panelIp.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
        panelIp.ToString() != panelAddress || IPAddress.IsLoopback(panelIp) || panelIp.Equals(IPAddress.Any)))
        throw new InvalidOperationException("Invalid Panel:PublicIPv4.");
    cfg["Urls"] = "https://0.0.0.0:5080";
}

var sqliteConnectionString = cfg.GetConnectionString("Sqlite")
    ?? throw new InvalidOperationException("ConnectionStrings:Sqlite is required.");
var sqlite = ExitLinkSqliteConnectionString.Resolve(
    sqliteConnectionString,
    ExitLinkPathResolver.GetBasePath(builder.Environment));

var databasePath = new SqliteConnectionStringBuilder(sqlite).DataSource;
var dataDirectory = Path.GetDirectoryName(Path.GetFullPath(databasePath))!;
var redirectHttp = false;
if (!resetPassword)
{
    if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dataDirectory);
    else Directory.CreateDirectory(dataDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

    // 即使面板对外开放，本机就绪检查也要能用 127.0.0.1 校验证书。
    if (!builder.Environment.IsDevelopment() && (publicPanel || cfg["Urls"] == "https://127.0.0.1:5080") &&
        !cfg.GetSection("Kestrel:Certificates:Default").Exists() && !cfg.GetSection("Kestrel:Endpoints").Exists())
    {
        var fallback = PanelCertificate.Ensure(dataDirectory, panelIp);
        if (publicPanel)
        {
            redirectHttp = true;
            var tls = new PanelTls(dataDirectory, panelIp ?? IPAddress.Any, fallback);
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Any, 5080,
                endpoint => PanelHttp.ConfigureEndpoint(endpoint, tls)));
            builder.Services.AddSingleton(sp => new PanelHttpListener(new(IPAddress.Any, 80), panelIp,
                sp.GetRequiredService<ILogger<PanelHttpListener>>(), sp.GetRequiredService<BootstrapConfigWriter>().ReservesInboundPortAsync));
            builder.Services.AddSingleton<IXrayPortListener>(sp => sp.GetRequiredService<PanelHttpListener>());
            builder.Services.AddHostedService(sp => sp.GetRequiredService<PanelHttpListener>());
            if (cfg.GetValue<bool>("Panel:AutoCertificate"))
            {
                if (panelIp is not null && PanelTls.IsPublic(panelIp))
                {
                    builder.Services.AddSingleton(tls);
                    builder.Services.AddSingleton(sp => new AcmeChallengeValidator(sp.GetRequiredService<PanelHttpListener>(),
                        new(IPAddress.Any, 443), sp.GetRequiredService<BootstrapConfigWriter>().ReservesInboundPortAsync));
                    builder.Services.AddHostedService<PanelCertificateWorker>();
                }
                else PanelCertificateWorker.ReportSkipped();
            }
        }
        else cfg["Kestrel:Certificates:Default:Path"] = fallback;
    }
}
builder.Services.AddDataProtection().SetApplicationName("ExitLink")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "keys")));

// ---------- EF Core ----------
// 用 Factory 作为唯一注册源，Scoped DbContext 从 Factory 派生，避免 Scoped Options vs Singleton Factory 冲突。
var sqliteConnectionInterceptor = new ExitLinkSqliteConnectionInterceptor();
builder.Services.AddSingleton(sqliteConnectionInterceptor);
// EF Core 10 默认把集合参数展开成逐个 SQL 参数，节点数超过 SQLite 变量上限（32766）时整条查询直接失败；
// 改回单个 JSON 参数（json_each），流量采集等按全量节点 ID 过滤的查询才不受节点规模限制。
builder.Services.AddPooledDbContextFactory<AppDbContext>(
    o => o.UseSqlite(sqlite, sqliteOptions => sqliteOptions.UseParameterizedCollectionMode(ParameterTranslationMode.Parameter))
        .AddInterceptors(sqliteConnectionInterceptor),
    poolSize: 128);
builder.Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());

// ---------- Options ----------
builder.Services.AddOptions<XrayOptions>().Bind(cfg.GetSection(XrayOptions.SectionName))
    .Validate(o => Uri.TryCreate(o.GrpcEndpoint, UriKind.Absolute, out var api) && api.Scheme == "http" &&
        api.Host == "127.0.0.1" && api.Port > 0, "Xray:GrpcEndpoint 必须使用 http://127.0.0.1:端口")
    .ValidateOnStart();
// 端口写错时启动即失败，不让错误端口悄悄进链接。
builder.Services.AddOptions<ClientLinkOptions>()
    .Bind(cfg.GetSection(ClientLinkOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

// ---------- Singletons ----------
builder.Services.AddSingleton<XrayChannelFactory>();
builder.Services.AddSingleton<EntryChangeChannel>();
builder.Services.AddSingleton<IPasswordHasher<SystemUser>, PasswordHasher<SystemUser>>();
builder.Services.AddSingleton<IPasswordHasherService, PasswordHasherService>();
builder.Services.AddSingleton<IOnlineSnapshotService, OnlineSnapshotService>();
builder.Services.AddSingleton<NodeProbeService>();
builder.Services.AddSingleton<NodeSpeedTestService>();
builder.Services.AddSingleton<PacketCaptureService>();
builder.Services.AddScoped<BackupService>();
builder.Services.AddScoped<ApiTokenService>();
builder.Services.AddSingleton<TrafficHistory>();
builder.Services.AddHostedService<MetricsRollupWorker>();
builder.Services.AddHostedService<DailyHealthWorker>();
builder.Services.AddHostedService<CustomerLifecycleWorker>();
builder.Services.AddSingleton<MonitoringService>();
builder.Services.AddSingleton<XrayTrafficSnapshotProvider>();
builder.Services.AddSingleton<IXrayTrafficSnapshotProvider>(sp => sp.GetRequiredService<XrayTrafficSnapshotProvider>());

// 启动快照和 gRPC 运行态管理。
builder.Services.AddSingleton(OutboundMark.Disabled);
builder.Services.AddSingleton<BootstrapConfigWriter>();
builder.Services.AddSingleton<XrayProcessHost>();
builder.Services.AddSingleton<IXrayConfigManager>(sp => sp.GetRequiredService<XrayProcessHost>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<XrayProcessHost>());
builder.Services.AddSingleton<IRealityKeypairGenerator, RealityKeypairGenerator>();
builder.Services.AddSingleton<IXrayVersionProbe, XrayVersionProbe>();
builder.Services.AddSingleton<IPublicAddressResolver, PublicAddressResolver>();
builder.Services.AddSingleton<RuntimeDashboardStatsService>();

// ---------- Application services ----------
// XrayGrpcController 仅依赖 Singleton（IDbContextFactory / XrayChannelFactory / IOptions / ILogger），
// 注册成 Singleton 让 Workers 直接消费。
builder.Services.AddSingleton<XrayGrpcController>();
builder.Services.AddSingleton<IXrayController>(sp => sp.GetRequiredService<XrayGrpcController>());
builder.Services.AddScoped<IIpEntryService, IpEntryService>();
builder.Services.AddScoped<IIpStoreService, IpStoreService>();
builder.Services.AddScoped<IOpsService, OpsService>();
builder.Services.AddScoped<ExitLink.Application.Ops.ICustomerService, ExitLink.Application.Ops.CustomerService>();
builder.Services.AddScoped<ExitLink.Application.Ops.IForecastService, ExitLink.Application.Ops.ForecastService>();
builder.Services.AddScoped<TroubleshootReportService>();
builder.Services.AddScoped<LineQualityService>();
builder.Services.AddScoped<MetricsHistoryService>();
builder.Services.AddScoped<HealthCheckService>();
builder.Services.AddScoped<TroubleshootBundleService>();
builder.Services.AddScoped<ExitLink.Application.Ops.IRenewalService, ExitLink.Application.Ops.RenewalService>();
builder.Services.AddScoped<ExitLink.Application.Ops.IPlanService, ExitLink.Application.Ops.PlanService>();
builder.Services.AddScoped<ExitLink.Application.Ops.IRollbackService, ExitLink.Application.Ops.RollbackService>();
builder.Services.AddScoped<ExitLink.Application.Proxy.IProxyLogService, ExitLink.Application.Proxy.ProxyLogService>();
builder.Services.AddScoped<ExitLink.Application.Ops.IAuditActor, ExitLink.Web.Services.HttpAuditActor>();
builder.Services.AddScoped<ExitLink.Application.Ops.IPanelNotificationService, ExitLink.Application.Ops.PanelNotificationService>();
builder.Services.AddScoped<SelfCheckService>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddSingleton<ExitLink.Web.Services.MailNotifier>();
builder.Services.AddScoped<ExitLink.Application.Security.IRoleService, ExitLink.Application.Security.RoleService>();
builder.Services.AddScoped<ExitLink.Application.Security.IUserAdminService, ExitLink.Application.Security.UserAdminService>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IGatewayConfigService, GatewayConfigService>();

// Link builders（每协议一个 ILinkBuilder 实现，注册顺序无关；LinkBuilderRegistry 内部按 Code 路由）
builder.Services.AddScoped<LinkBuilderRegistry>();
builder.Services.AddScoped<ILinkBuilder, VlessLinkBuilder>();
builder.Services.AddScoped<ILinkBuilder, VmessLinkBuilder>();
builder.Services.AddScoped<ILinkBuilder, SocksLinkBuilder>();
builder.Services.AddScoped<ILinkBuilder, HttpLinkBuilder>();
builder.Services.AddScoped<ILinkBuilder, HttpsLinkBuilder>();

// Seed
// 默认 Bootstrap 模板是程序目录里的 xray-bootstrap-template.json，Xray:BootstrapTemplatePath 可以换位置。
builder.Services.AddSingleton(DefaultBootstrapTemplateFile.FromConfiguration(cfg));
builder.Services.AddTransient<SeedRunner>();
builder.Services.AddSingleton<SetupState>();
var minimumLength = cfg.GetValue("Auth:PasswordMinLength", AdminPasswordPolicy.DefaultMinimumLength);
builder.Services.AddSingleton(new AdminPasswordPolicy(minimumLength));
builder.Services.AddSingleton<WriteInitialSnapshot>(sp => sp.GetRequiredService<BootstrapConfigWriter>().RegenerateAsync);
builder.Services.AddScoped<SetupService>();

// ---------- Hosted services ----------
builder.Services.AddHttpClient("panel-releases", client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<PanelUpdates>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PanelUpdates>());
builder.Services.AddHostedService<ReconcileWorker>();
builder.Services.AddHttpClient("alert-webhook", client => client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<IWebhookNotifier, WebhookNotifier>();
builder.Services.AddHostedService<TrafficDailyWorker>();
builder.Services.AddHostedService<GuardianWorker>();
builder.Services.AddHostedService<BackupWorker>();
builder.Services.AddHostedService<DigestWorker>();
builder.Services.AddHostedService<UsageWebhookWorker>();
builder.Services.AddHttpClient("usage-webhook");
builder.Services.AddSingleton<ProxyLogWorker>();
builder.Services.AddHttpClient<AiDiagnoseService>(c => c.Timeout = TimeSpan.FromSeconds(100));
builder.Services.AddHttpClient<IAiAssistantService, AiAssistantService>(c => c.Timeout = TimeSpan.FromSeconds(100));
builder.Services.AddScoped<ExitLink.Web.State.AiPanelState>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ProxyLogWorker>());
// 限速下发：把节点/客户限速用 tc 落到网卡；非 root 或没有 tc 时自动降级成只读状态。
builder.Services.AddSingleton<RateLimitShaper>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RateLimitShaper>());
builder.Services.AddScoped<ProxyCertificateService>();
builder.Services.AddHostedService<ProxyCertificateWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<XrayTrafficSnapshotProvider>());

// ---------- AuthN / AuthZ ----------
builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Events.OnValidatePrincipal = AuthEndpoints.ValidatePrincipalAsync;
        o.LoginPath = "/login";
        o.AccessDeniedPath = "/login";
        o.ExpireTimeSpan = TimeSpan.FromHours(cfg.GetValue("Auth:CookieExpireHours", 8));
        o.SlidingExpiration = true;
        o.Cookie.Name = "exitlink.auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    })
    // 售卖门户的客户身份：独立 Cookie，和面板员工账号互不相通。
    .AddCookie(StoreAuth.Scheme, o =>
    {
        o.Events.OnValidatePrincipal = StoreAuth.ValidatePrincipalAsync;
        o.LoginPath = "/store/login";
        o.AccessDeniedPath = "/store/login";
        o.ExpireTimeSpan = TimeSpan.FromDays(14);
        o.SlidingExpiration = true;
        o.Cookie.Name = "exitlink.store";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    });

// 仅信任连接来源，不使用客户端可伪造的转发头。
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress ?? IPAddress.None,
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});

builder.Services.AddAuthorization(o =>
{
    o.AddPolicy("Authenticated", p => p.RequireAuthenticatedUser());
    // 只有门户客户账号能过的策略，必须显式指定 store 方案，避免面板员工 Cookie 混进来。
    o.AddPolicy(StoreAuth.Policy, p => p.AddAuthenticationSchemes(StoreAuth.Scheme).RequireAuthenticatedUser());
});

builder.Services.AddHttpContextAccessor();

// ---------- Blazor + MudBlazor ----------
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents(o => o.DetailedErrors = builder.Environment.IsDevelopment())
    .AddHubOptions(o => o.MaximumReceiveMessageSize = 20 * 1024 * 1024);
builder.Services.AddMudServices();
builder.Services.AddCascadingAuthenticationState();
// 已打开的页面每分钟复核一次密码指纹，命令行重置密码后也会退出登录。
builder.Services.AddScoped<AuthenticationStateProvider, PasswordStampRevalidator>();

// Razor Pages 注册以便表单端点 / Antiforgery 协同工作。
builder.Services.AddRazorPages();

var app = builder.Build();
if (resetPassword)
{
    using var scope = app.Services.CreateScope();
    Environment.ExitCode = await ResetPasswordCommand.RunAsync(databasePath, scope.ServiceProvider);
    return;
}
var setup = app.Services.GetRequiredService<SetupState>();

// ---------- DB migrate + seed ----------
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await db.Database.OpenConnectionAsync();
    try
    {
        await db.EnsureCompatibleDatabaseAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL;";
        var journalMode = (await command.ExecuteScalarAsync())?.ToString();
        if (!string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Unable to enable SQLite WAL mode. Current mode: {journalMode ?? "unknown"}.");

        await db.Database.MigrateAsync();
        var initialized = await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync();

        // 售卖门户：首次启动补齐四类默认商品，价格和上架状态都能在「商品价格」页改。
        if (!await db.IpProducts.AnyAsync())
        {
            var now = DateTime.UtcNow;
            db.IpProducts.AddRange(
                new ExitLink.Domain.Entities.IpProduct { Code = "native-us", Name = "美国原生 · 洛杉矶", IpType = "native", Region = "美国·洛杉矶", Billing = "month", PriceCents = 3900, MinQty = 1, MaxQty = 50, Months = 1, BandwidthMbps = 20, Concurrency = 50, InstantDelivery = true, Enabled = true, Sort = 10, Description = "本地运营商直采，ISP 与 IP 归属一致，注册、登录场景首选。", CreatedAt = now },
                new ExitLink.Domain.Entities.IpProduct { Code = "broadcast-hk", Name = "香港广播 · HKT", IpType = "broadcast", Region = "中国香港", Billing = "month", PriceCents = 4200, MinQty = 1, MaxQty = 30, Months = 1, BandwidthMbps = 30, Concurrency = 80, InstantDelivery = true, Enabled = true, Sort = 20, Description = "广播落地，延迟低，适合店铺、直播与跨境业务。", CreatedAt = now },
                new ExitLink.Domain.Entities.IpProduct { Code = "dynamic-jp", Name = "日本动态 · 东京", IpType = "dynamic", Region = "日本·东京", Billing = "month", PriceCents = 5200, MinQty = 1, MaxQty = 20, Months = 1, BandwidthMbps = 50, Concurrency = 100, InstantDelivery = false, Enabled = true, Sort = 30, Description = "按时段自动换 IP，适合批量采集与多账号矩阵。", CreatedAt = now },
                new ExitLink.Domain.Entities.IpProduct { Code = "idc-sg", Name = "全球机房 · IDC", IpType = "idc", Region = "", Billing = "month", PriceCents = 2400, MinQty = 10, MaxQty = 200, Months = 1, BandwidthMbps = 100, Concurrency = 200, InstantDelivery = true, Enabled = true, Sort = 40, Description = "机房独享段，带宽与并发高，适合爬虫与资源分发。", CreatedAt = now });
            await db.SaveChangesAsync();
            app.Logger.LogInformation("已写入 4 个默认售卖商品");
        }

        // v1.5 之前建的库：ALTER TABLE 补出来的列全是 CLR 默认值（开关 false、保留 0 天、级别空），
        // 看起来像「代理日志怎么都不出」，这里补一次默认值。
        if (initialized)
        {
            var gateway = await db.GatewayConfigs.FirstOrDefaultAsync();
            if (gateway is not null)
            {
                var legacy = gateway.ProxyLogRetentionDays < 1 && string.IsNullOrWhiteSpace(gateway.ProxyLogLevel);
                var changed = false;
                if (gateway.ProxyLogRetentionDays < 1) { gateway.ProxyLogRetentionDays = 7; changed = true; }
                if (string.IsNullOrWhiteSpace(gateway.ProxyLogLevel)) { gateway.ProxyLogLevel = "info"; changed = true; }
                if (gateway.ProxyProbeMinutes <= 0) { gateway.ProxyProbeMinutes = 10; changed = true; }
                // 三个都是默认值说明从来没配过，直接按默认开启采集，省得用户以为日志坏了。
                if (legacy && !gateway.ProxyLogEnabled) { gateway.ProxyLogEnabled = true; changed = true; }
                if (changed)
                {
                    await db.SaveChangesAsync();
                    app.Logger.LogInformation("代理日志配置已补默认值：{Enabled} / {Level} / 保留 {Days} 天",
                        gateway.ProxyLogEnabled, gateway.ProxyLogLevel, gateway.ProxyLogRetentionDays);
                }
            }
        }

        setup.Prepare(dataDirectory, initialized, app.Logger);
        if (!initialized)
        {
            app.Lifetime.ApplicationStarted.Register(() =>
            {
                var local = app.Urls.Select(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null)
                    .Where(uri => uri is { IsLoopback: true, Scheme: "http" or "https" })
                    .OrderByDescending(uri => uri!.Scheme == "https").FirstOrDefault();
                Console.WriteLine(local is null
                    ? "ExitLink 首次初始化：访问 /setup"
                    : $"ExitLink 首次初始化：{local.GetLeftPart(UriPartial.Authority)}/setup");
                Console.WriteLine("首次完成向导的用户将成为管理员，请限制面板访问并立即完成设置。");
            });
        }
    }
    finally
    {
        await db.Database.CloseConnectionAsync();
    }
}

// ---------- Pipeline ----------
if (redirectHttp) PanelHttp.RequireHttps(app, panelIp);
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseSerilogRequestLogging();
app.UseStaticFiles();
app.Use(async (http, next) =>
{
    var path = http.Request.Path;
    if (path.StartsWithSegments("/setup"))
    {
        http.Response.Headers.CacheControl = "no-cache, no-store";
        http.Response.Headers.Pragma = "no-cache";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; form-action 'self'; base-uri 'none'";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (setup.IsInitialized || (path != "/setup" && path != "/setup/"))
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
    }
    else if (!setup.IsInitialized)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Redirect("/setup");
        return;
    }
    await next();
});
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
app.UseRateLimiter();
app.UseWhen(ctx => AdminIpGuard.ShouldGuard(ctx), branch => branch.Use(AdminIpGuard.InvokeAsync));
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapRazorPages();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.MapAuthEndpoints();
app.MapSubEndpoints();
app.MapApiV1Endpoints();
app.MapOpsEndpoints();
app.MapGatewayEndpoints();
app.MapIpEntryEndpoints();

app.Run();

/// <summary>Program 类型显式声明，便于 Routes.razor 通过 typeof(Program).Assembly 解析当前程序集。</summary>
public partial class Program;
