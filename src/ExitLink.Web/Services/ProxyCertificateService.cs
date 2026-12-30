using System.Security.Cryptography.X509Certificates;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Common;
using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using ExitLink.Web.Workers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Services;

/// <summary>
/// HTTPS 入站正式证书的签发 / 续期编排：读 GatewayConfig 的域名与 Cloudflare Token，
/// 签成功后让 Xray 重新生成快照（入站会换上新证书），失败则走告警通道。
/// </summary>
internal sealed class ProxyCertificateService(
    IDbContextFactory<AppDbContext> dbf,
    IConfiguration config,
    IHostEnvironment env,
    IXrayConfigManager configManager,
    IWebhookNotifier notifier,
    ILogger<ProxyCertificateService> logger)
{
    public sealed record Result(bool Issued, string Message);

    /// <summary>证书剩余有效期不到这个天数就考虑续期。</summary>
    public const int RenewBeforeDays = 20;

    public async Task<Result> RenewAsync(bool force, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var gateway = await db.GatewayConfigs.AsNoTracking().FirstOrDefaultAsync(ct);
        var domain = gateway?.ProxyCertDomain?.Trim().TrimEnd('.');
        var token = gateway?.CloudflareToken?.Trim();
        if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(token))
            return new Result(false, "还没填域名或 Cloudflare Token，跳过");

        var dataDirectory = DataDirectory();
        if (!force && DaysLeft(dataDirectory) >= RenewBeforeDays)
            return new Result(false, $"现有证书还有 {DaysLeft(dataDirectory)} 天，不需要续期");

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var dns = new CloudflareDns(http, token, logger);
            await ProxyCertificateIssuer.IssueAsync(dataDirectory, domain, dns, logger, ct);
            await configManager.ApplyAsync(db, ct);
            await notifier.SendAsync(Target(gateway!), new AlertEvent("cert", "HTTPS 入站证书已更新",
                $"{domain} 的正式证书已签发并下发到 Xray 入站，有效期 90 天。", AlertLevel.Info), ct);
            return new Result(true, $"{domain} 证书已签发并应用到 HTTPS 入站");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "签发 {Domain} 证书失败", domain);
            await notifier.SendAsync(Target(gateway!), new AlertEvent("cert", "HTTPS 入站证书签发失败",
                $"{domain}：{ex.Message}", AlertLevel.Warning), ct);
            return new Result(false, ex.Message);
        }
    }

    /// <summary>和 Program 里同一套解析：连接串里的 sqlite 路径所在目录就是数据目录。</summary>
    private string DataDirectory()
    {
        var connectionString = config.GetConnectionString("Sqlite")
            ?? throw new InvalidOperationException("ConnectionStrings:Sqlite is required.");
        var resolved = ExitLinkSqliteConnectionString.Resolve(connectionString, ExitLinkPathResolver.GetBasePath(env));
        var databasePath = new SqliteConnectionStringBuilder(resolved).DataSource;
        return Path.GetDirectoryName(Path.GetFullPath(databasePath))!;
    }

    public int DaysLeft(string dataDirectory)
    {
        var certPath = ProxyCertificateIssuer.CertPath(dataDirectory);
        if (!File.Exists(certPath)) return 0;
        try
        {
            using var cert = X509Certificate2.CreateFromPemFile(certPath);
            return (int)Math.Floor((cert.NotAfter.ToUniversalTime() - DateTime.UtcNow).TotalDays);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return 0;
        }
    }

    private static AlertTarget Target(GatewayConfig g)
        => new(g.AlertWebhookUrl, g.TelegramBotToken, g.TelegramChatId);
}
