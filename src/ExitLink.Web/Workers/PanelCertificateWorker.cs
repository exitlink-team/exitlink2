using Certes;
using ExitLink.Web.Services;

namespace ExitLink.Web.Workers;

internal sealed class PanelCertificateWorker(PanelTls tls, IHostApplicationLifetime lifetime,
    AcmeChallengeValidator validator, ILogger<PanelCertificateWorker> logger) : BackgroundService
{
    private const string Status = "/run/exitlink/cert-status";
    private const string Retry = "/run/exitlink/cert-retry";

    public static void ReportSkipped()
    {
        try { PanelTls.WritePrivate(Status, "skipped self-signed -\n"); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        try { tls.Restore(); }
        catch (Exception ex)
        {
            logger.LogWarning("无法复用公网证书 ({Reason})，将重新申请。", ex.GetType().Name);
        }
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!lifetime.ApplicationStarted.IsCancellationRequested)
            await Task.Delay(200, stoppingToken);

        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromHours(1);
            var status = "ready";
            if (PanelTls.RenewalDue(tls.Expires, DateTime.UtcNow))
            {
                Report("requesting", null);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeout.CancelAfter(TimeSpan.FromMinutes(3));
                    tls.Activate(await IpCertificateIssuer.IssueAsync(tls, validator, logger, timeout.Token));
                    failures = 0;
                    logger.LogInformation("公网证书已生效：{Ip}，有效期至 {Expires:u}。", tls.Address, tls.Expires);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    status = "retry";
                    delay = TimeSpan.FromMinutes(30 << Math.Min(failures++, 3));
                    var reason = ex switch
                    {
                        AcmeRequestException request => request.Error?.Type?.ToString() ?? "ACME",
                        AcmeException => ex.Message,
                        _ => ex.GetType().Name
                    };
                    logger.LogWarning("公网证书申请失败 ({Reason})，请检查 TCP 80（被占用时改用 443）入站、端口占用、DNS 和 HTTPS 出站。{Delay} 后重试。", reason, delay);
                }
                catch (Exception) when (stoppingToken.IsCancellationRequested) { return; }
            }
            var next = DateTime.UtcNow + delay;
            Report(status, next);
            while (DateTime.UtcNow < next)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                if (!File.Exists(Retry)) continue;
                try { File.Delete(Retry); break; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    // Diagnostics are optional; a filesystem error must not stop the panel or Xray.
    private void Report(string status, DateTime? next)
    {
        var expires = tls.Expires is { } end && end > DateTime.UtcNow ? end.ToString("s") + "Z" : "self-signed";
        var check = next is { } time ? time.ToString("s") + "Z" : "-";
        try { PanelTls.WritePrivate(Status, $"{status} {expires} {check}\n"); }
        catch (Exception ex) { logger.LogWarning("无法写入证书状态：{Reason}", ex.GetType().Name); }
    }
}
