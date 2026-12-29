using ExitLink.Application.Ops;

namespace ExitLink.Web.Endpoints;

/// <summary>
/// 公开订阅端点：客户端只拿着 /sub/{token} 就能拿到链接，不用登录面板。
/// token 泄露等于链接泄露，面板里可以随时重置或停用。
/// </summary>
public static class SubEndpoints
{
    public static IEndpointRouteBuilder MapSubEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/sub/{token}", (string token, IOpsService ops, CancellationToken ct)
            => RenderAsync(token, SubscriptionFormat.Base64, ops, ct));
        endpoints.MapGet("/sub/{token}/plain", (string token, IOpsService ops, CancellationToken ct)
            => RenderAsync(token, SubscriptionFormat.Plain, ops, ct));
        endpoints.MapGet("/sub/{token}/rocket", (string token, IOpsService ops, CancellationToken ct)
            => RenderAsync(token, SubscriptionFormat.Rocket, ops, ct));
        endpoints.MapGet("/sub/{token}/clash", (string token, IOpsService ops, CancellationToken ct)
            => RenderAsync(token, SubscriptionFormat.Clash, ops, ct));
        return endpoints;
    }

    private static async Task<IResult> RenderAsync(string token, SubscriptionFormat format, IOpsService ops, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 64) return Results.NotFound();
        var payload = await ops.BuildPayloadAsync(token, format, ct);
        if (payload is null) return Results.NotFound();

        // 订阅客户端靠这个头显示已用/总量/到期（流量单位字节，到期是 Unix 秒）。
        var expiry = payload.ExpiresAt is { } e ? new DateTimeOffset(DateTime.SpecifyKind(e, DateTimeKind.Utc)).ToUnixTimeSeconds() : 0;
        var userinfo = $"upload={payload.UplinkBytes}; download={payload.DownlinkBytes}; total={payload.QuotaBytes ?? 0}; expire={expiry}";
        // Results.Text 不接受 headers 参数，靠自定义 IResult 写头。
        return new SubscriptionResult(payload.Content, payload.ContentType, userinfo, payload.FileName);
    }
}

internal sealed class SubscriptionResult(string content, string contentType, string userinfo, string fileName) : IResult
{
    public Task ExecuteAsync(HttpContext http)
    {
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = contentType;
        http.Response.Headers["Subscription-Userinfo"] = userinfo;
        http.Response.Headers["Profile-Update-Interval"] = "6";
        // 文件名可能带中文（客户名），HTTP 头只允许 ASCII，不然 Kestrel 直接 500。
        var safeName = new string(fileName.Select(ch => ch <= 0x7e && ch > 0x20 ? ch : '-').ToArray()).Trim('-');
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "exitlink.txt";
        http.Response.Headers["Content-Disposition"] = $"inline; filename=\"{safeName}\"";
        http.Response.Headers.CacheControl = "no-store";
        return http.Response.WriteAsync(content);
    }
}
