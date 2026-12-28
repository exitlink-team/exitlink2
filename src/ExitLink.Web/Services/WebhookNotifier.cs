using System.Net.Http.Json;
using System.Text.Json;
using ExitLink.Web.Workers;

namespace ExitLink.Web.Services;

/// <summary>告警通道。Webhook 和 Telegram 可以同时开，哪个配了就走哪个。</summary>
public sealed record AlertTarget(string? WebhookUrl = null, string? TelegramBotToken = null, string? TelegramChatId = null)
{
    public bool Any => !string.IsNullOrWhiteSpace(WebhookUrl)
                       || (!string.IsNullOrWhiteSpace(TelegramBotToken) && !string.IsNullOrWhiteSpace(TelegramChatId));
}

public interface IWebhookNotifier
{
    Task SendAsync(AlertTarget target, AlertEvent alert, CancellationToken ct = default);
}

/// <summary>
/// 告警推送：webhook（企业微信 / 飞书机器人、自建网关）+ Telegram Bot API。
/// 推送失败只写日志，不影响面板本身。
/// </summary>
public sealed class WebhookNotifier(IHttpClientFactory httpFactory, ILogger<WebhookNotifier> log) : IWebhookNotifier
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task SendAsync(AlertTarget target, AlertEvent alert, CancellationToken ct = default)
    {
        if (target.Any) await Task.WhenAll(SendWebhookAsync(target.WebhookUrl, alert, ct), SendTelegramAsync(target, alert, ct));
    }

    private async Task SendWebhookAsync(string? webhookUrl, AlertEvent alert, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(webhookUrl)) return;
        if (!Uri.TryCreate(webhookUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            log.LogWarning("告警 webhook 地址不合法，已跳过推送：{Url}", webhookUrl);
            return;
        }

        var payload = new
        {
            source = "ExitLink",
            level = alert.Level,
            @event = alert.Kind,
            title = alert.Title,
            message = alert.Message,
            entry_id = alert.IpEntryId,
            at = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            text = FormatText(alert)
        };

        try
        {
            var client = httpFactory.CreateClient("alert-webhook");
            using var content = JsonContent.Create(payload, options: JsonOptions);
            using var response = await client.PostAsync(uri, content, ct);
            if (!response.IsSuccessStatusCode)
                log.LogWarning("告警 webhook 返回 {Status}：{Url}", (int)response.StatusCode, uri);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "告警 webhook 推送失败");
        }
    }

    private async Task SendTelegramAsync(AlertTarget target, AlertEvent alert, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(target.TelegramBotToken) || string.IsNullOrWhiteSpace(target.TelegramChatId)) return;
        var url = $"https://api.telegram.org/bot{target.TelegramBotToken.Trim()}/sendMessage";
        try
        {
            var client = httpFactory.CreateClient("alert-webhook");
            using var content = JsonContent.Create(new
            {
                chat_id = target.TelegramChatId.Trim(),
                text = FormatText(alert),
                disable_web_page_preview = true
            }, options: JsonOptions);
            using var response = await client.PostAsync(url, content, ct);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                // token 带在 URL 里，日志只打返回体，不打地址。
                log.LogWarning("Telegram 推送返回 {Status}：{Body}", (int)response.StatusCode, body.Length > 300 ? body[..300] : body);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Telegram 告警推送失败");
        }
    }

    internal static string FormatText(AlertEvent alert)
    {
        var level = alert.Level switch
        {
            AlertLevel.Critical => "严重",
            AlertLevel.Warning => "警告",
            _ => "恢复/信息"
        };
        return $"【ExitLink·{level}】{alert.Title}\n{alert.Message}";
    }
}
