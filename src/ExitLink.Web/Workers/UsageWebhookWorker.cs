using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExitLink.Application.Data;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Workers;

/// <summary>
/// 用量 webhook：每天到点把每个客户的用量推给配置的地址（给客户自己的系统对接）。
/// 一条一个客户，JSON 里只有客户名、ID、已用、配额、到期、节点数，
/// 请求头带 HMAC-SHA256 签名，对方验签就能确认不是伪造的。
/// </summary>
internal sealed class UsageWebhookWorker(
    IDbContextFactory<AppDbContext> dbf,
    IHttpClientFactory http,
    IConfiguration cfg,
    ILogger<UsageWebhookWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(3), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await TickAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { log.LogWarning(ex, "用量 webhook 本轮失败"); }
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var cfgRow = await db.GatewayConfigs.AsNoTracking().FirstOrDefaultAsync(ct);
        if (cfgRow is null || string.IsNullOrWhiteSpace(cfgRow.UsageWebhookUrl)) return;

        var panelNow = DateTime.UtcNow.AddHours(8);
        if (cfgRow.UsageWebhookHour is < 0 or > 23) return;
        if (panelNow.Hour < cfgRow.UsageWebhookHour) return;
        if (cfgRow.UsageWebhookLastAt is { } last && last.Date == DateTime.UtcNow.Date) return;

        var customers = await db.Customers.AsNoTracking().Where(c => c.Enabled).ToListAsync(ct);
        var usage = await db.EntryTrafficDailies.AsNoTracking()
            .Join(db.IpEntries.AsNoTracking().Where(e => e.CustomerId != null), d => d.IpEntryId, e => e.Id,
                (d, e) => new { e.CustomerId, Bytes = d.UplinkBytes + d.DownlinkBytes })
            .GroupBy(x => x.CustomerId)
            .Select(g => new { Id = g.Key, Total = g.Sum(x => x.Bytes) })
            .ToDictionaryAsync(x => x.Id!.Value, x => x.Total, ct);
        var nodes = await db.IpEntries.AsNoTracking().Where(e => e.CustomerId != null)
            .GroupBy(e => e.CustomerId)
            .Select(g => new { Id = g.Key, N = g.Count(), On = g.Count(x => x.Status == ExitLink.Domain.Enums.EntryStatus.Enabled) })
            .ToDictionaryAsync(x => x.Id!.Value, x => (x.N, x.On), ct);

        var client = http.CreateClient("usage-webhook");
        client.Timeout = TimeSpan.FromSeconds(15);

        foreach (var c in customers)
        {
            var payload = JsonSerializer.Serialize(new
            {
                @event = "customer.usage",
                at = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                customer = new
                {
                    id = c.Id,
                    name = c.Name,
                    group = c.GroupName,
                    used_bytes = usage.GetValueOrDefault(c.Id),
                    quota_bytes = c.QuotaBytes,
                    percent = c.QuotaBytes is { } q && q > 0 ? Math.Round(usage.GetValueOrDefault(c.Id) * 100d / q, 2) : (double?)null,
                    expires_at = c.ExpiresAt?.ToString("O", CultureInfo.InvariantCulture),
                    nodes = nodes.TryGetValue(c.Id, out var n) ? n.N : 0,
                    nodes_enabled = nodes.TryGetValue(c.Id, out var n2) ? n2.On : 0,
                    plan = c.PlanName
                }
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, cfgRow.UsageWebhookUrl)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(cfgRow.UsageWebhookSecret))
            {
                using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(cfgRow.UsageWebhookSecret));
                req.Headers.Add("X-ExitLink-Signature", Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant());
            }
            try { await client.SendAsync(req, ct); }
            catch (Exception ex) { log.LogWarning(ex, "用量 webhook 推送客户 {Id} 失败", c.Id); }
        }

        cfgRow.UsageWebhookLastAt = DateTime.UtcNow;
        await db.GatewayConfigs.Where(x => x.Id == cfgRow.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.UsageWebhookLastAt, DateTime.UtcNow), ct);
        log.LogInformation("用量 webhook 已推 {Count} 个客户", customers.Count);
    }
}
