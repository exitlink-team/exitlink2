using ExitLink.Application.Data;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Workers;

/// <summary>
/// 每天定时生成一份加密备份包（.elbk），只留最近 N 份，盘满不炸。
/// 备份口令取「运行设置 → 备份」；没设口令就不自动跑，免得生成一个解不开的包。
/// </summary>
internal sealed class BackupWorker(
    IServiceScopeFactory scopes,
    IDbContextFactory<AppDbContext> dbf,
    IConfiguration cfg,
    ILogger<BackupWorker> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(3), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning(ex, "自动备份这一轮失败"); }
            await Task.Delay(Interval, stoppingToken);
        }
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var gateway = await db.GatewayConfigs.AsNoTracking().FirstOrDefaultAsync(ct);
        if (gateway is null || !gateway.BackupEnabled) return;
        if (string.IsNullOrWhiteSpace(gateway.BackupPassword) || gateway.BackupPassword.Length < 8) return;

        var panelNow = DateTime.UtcNow.AddHours(8);
        if (panelNow.Hour != Math.Clamp(gateway.BackupHour, 0, 23)) return;

        var dir = Path.Combine(DataDir(), "backups");
        Directory.CreateDirectory(dir);
        var stamp = panelNow.ToString("yyyyMMdd-HH");
        var file = Path.Combine(dir, $"exitlink-{stamp}.elbk");
        if (File.Exists(file)) return; // 这一小时已经备过

        using var scope = scopes.CreateScope();
        var backup = scope.ServiceProvider.GetRequiredService<Services.BackupService>();
        var bytes = await backup.ExportAsync(gateway.BackupPassword, ct);
        await File.WriteAllBytesAsync(file, bytes, ct);
        log.LogInformation("自动备份完成：{File}（{Size} KB）", file, bytes.Length / 1024);

        // 只留最近 N 份
        var keep = Math.Clamp(gateway.BackupKeep, 1, 60);
        foreach (var old in Directory.GetFiles(dir, "exitlink-*.elbk").OrderByDescending(f => f).Skip(keep))
        {
            try { File.Delete(old); log.LogInformation("删掉旧备份 {File}", old); } catch { }
        }
    }

    private string DataDir()
    {
        var configured = cfg["Data:Directory"];
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        return Path.Combine(AppContext.BaseDirectory, "data");
    }
}
