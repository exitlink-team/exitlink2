using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ExitLink.Application.Data;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Services;

/// <summary>
/// 日志页右下角浮窗用的 AI 诊断：走 OpenAI 兼容的 /chat/completions。
/// 只把「面板已经算好的日志摘要」发出去，不发送节点密码、订阅链接、密钥。
/// </summary>
internal sealed class AiDiagnoseService(HttpClient http, IDbContextFactory<AppDbContext> dbf, ILogger<AiDiagnoseService> log)
{
    private const string SystemPrompt =
        "你是 ExitLink 转发面板的排障助手。用户给你一段时间内某条线路的代理日志摘要（建连、路由、拨号、TLS、错误）。" +
        "请用中文回答，先给结论（问题在哪一段），再列 2~4 条依据（带时间），最后给 1~3 条可执行的下一步。" +
        "注意：VLESS/REALITY 隧道内容是加密的，日志只有元数据，不要臆测包体内容；也不要编造摘要里没有的数据。";

    public async Task<(string Text, string? Error)> DiagnoseAsync(string question, CancellationToken ct)
    {
        GatewayConfigSnapshot cfg;
        await using (var db = await dbf.CreateDbContextAsync(ct))
        {
            var g = await db.GatewayConfigs.AsNoTracking().FirstAsync(ct);
            cfg = new GatewayConfigSnapshot(g.AiBaseUrl, g.AiModel, g.AiApiKey);
        }

        if (string.IsNullOrWhiteSpace(cfg.BaseUrl) || string.IsNullOrWhiteSpace(cfg.Model))
            return (string.Empty, "还没配置 AI：运维中心 → AI 诊断，填接口地址和模型名后再试。");
        if (string.IsNullOrWhiteSpace(cfg.ApiKey))
            return (string.Empty, "还没填 API Key：运维中心 → AI 诊断。");

        var url = cfg.BaseUrl.TrimEnd('/') + "/chat/completions";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.ApiKey.Trim());
        var payload = new
        {
            model = cfg.Model.Trim(),
            temperature = 0.2,
            messages = new object[]
            {
                new { role = "system", content = SystemPrompt },
                new { role = "user", content = question }
            }
        };
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(90));
            using var response = await http.SendAsync(request, cts.Token);
            var body = await response.Content.ReadAsStringAsync(cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                log.LogWarning("AI 诊断失败 {Status}: {Body}", (int)response.StatusCode, body.Length > 400 ? body[..400] : body);
                return (string.Empty, $"接口返回 {(int)response.StatusCode}，检查地址 / 模型名 / Key（{Truncate(body, 160)}）");
            }

            using var doc = JsonDocument.Parse(body);
            var text = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
            return (string.IsNullOrWhiteSpace(text) ? string.Empty : text.Trim(), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (string.Empty, "AI 接口 90 秒没回，换更快的模型或检查网络。");
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "AI 诊断调用异常");
            return (string.Empty, $"调用失败：{ex.Message}");
        }
    }

    private static string Truncate(string? s, int max)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max]);

    private sealed record GatewayConfigSnapshot(string? BaseUrl, string? Model, string? ApiKey);
}
