using ExitLink.Application.Ops;
using ExitLink.Web.Services;

namespace ExitLink.Web.Workers;

/// <summary>
/// 每日自动体检：每 24 小时跑一次，把「有问题」的项写进右上角铃铛。
/// 全部正常时不打扰（避免每天一条噪音）。
/// </summary>
public sealed class DailyHealthWorker(
    IServiceScopeFactory scopes,
    ILogger<DailyHealthWorker> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 启动后等 5 分钟再跑，避开启动时 Xray/DNS 还没起来的瞬间。
        try { await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var health = scope.ServiceProvider.GetRequiredService<HealthCheckService>();
                var notify = scope.ServiceProvider.GetRequiredService<IPanelNotificationService>();

                var report = await health.RunAsync(stoppingToken);
                var problems = report.Items.Where(i => i.Level != HealthLevel.Ok).ToList();
                log.LogInformation("每日体检完成：{Headline}（正常 {Ok} / 留意 {Warn} / 需处理 {Bad}）",
                    report.Headline, report.OkCount, report.WarnCount, report.BadCount);

                if (problems.Count > 0)
                {
                    var lines = string.Join("；", problems.Select(p => $"{p.Title}：{p.Summary}"));
                    await notify.AddAsync("health", report.Overall == HealthLevel.Bad ? "error" : "warning",
                        $"每日体检：{report.Headline}", lines, null, stoppingToken);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                log.LogWarning(ex, "每日体检失败");
            }

            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}
