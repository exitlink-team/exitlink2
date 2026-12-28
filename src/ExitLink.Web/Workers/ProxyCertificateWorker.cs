namespace ExitLink.Web.Workers;

/// <summary>
/// HTTPS 入站正式证书的自动续期：每 6 小时看一次，剩不到 20 天就重签（DNS-01，走 Cloudflare）。
/// 没配域名 / Token 时什么都不做，入站继续用自签证书。
/// </summary>
internal sealed class ProxyCertificateWorker(
    IServiceScopeFactory scopes,
    ILogger<ProxyCertificateWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(90), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<Services.ProxyCertificateService>();
                var result = await service.RenewAsync(force: false, stoppingToken);
                if (result.Issued) logger.LogInformation("HTTPS 入站证书：{Message}", result.Message);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "HTTPS 入站证书续期检查失败，下一轮再试");
            }

            await Task.Delay(Interval, stoppingToken);
        }
    }
}
