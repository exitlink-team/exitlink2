using System.Net.Http.Json;
using System.Text.Json;
using ExitLink.Web.Workers;

namespace ExitLink.Web.Services;

/// <summary>
/// 告警推送：把事件按 JSON POST 到运维设置里的 webhook（企业微信/飞书机器人、自建网关都能收）。
/// 推送失败只写日志，不影响面板本身。
/// </summary>
public interface IWebhookNotifier
{
    Task SendAsync(string? webhookUrl, AlertEvent alert, CancellationToken ct = default);
}

public sealed class WebhookNotifier(IHttpClientFactory httpFactory, ILogger<WebhookNotifier> log) : IWebhookNotifier
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task SendAsync(string? webhookUrl, AlertEvent alert, CancellationToken ct = default)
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
            text = $"【ExitLink】{alert.Title}\n{alert.Message}"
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
}
