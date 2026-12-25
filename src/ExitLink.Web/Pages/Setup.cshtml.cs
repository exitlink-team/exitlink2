using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Setup;
using ExitLink.Application.Users;
using ExitLink.Web.Endpoints;
using ExitLink.Web.Services;

namespace ExitLink.Web.Pages;

// 使用独立的 Razor Page，初始化前无需开放 Blazor 连接。所有 POST 均由 Razor Pages 验证防伪令牌。
[RequestSizeLimit(32 * 1024)]
public sealed class SetupModel(SetupState state, AdminPasswordPolicy passwords, ILogger<SetupModel> log,
    SetupAccess access) : PageModel
{
    public int PasswordMinLength => passwords.MinimumLength;

    public IActionResult OnPostVerify([FromBody] SetupRequest? input)
    {
        if (state.CanInitialize(input?.Token, access.Allows(HttpContext))) return new JsonResult(new { ok = true });
        if (string.IsNullOrEmpty(input?.Token)) return new JsonResult(new { ok = false });
        return InvalidToken();
    }

    public async Task<IActionResult> OnPostDetectAsync([FromBody] SetupRequest? input,
        [FromServices] IPublicAddressResolver stats, CancellationToken ct)
    {
        if (!state.CanInitialize(input?.Token, access.Allows(HttpContext))) return InvalidToken();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        IReadOnlyList<string> addresses;
        try
        {
            addresses = await stats.GetIpAddressesAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return BadRequest(new { error = "公网 IP 检测超时，请手动输入。" });
        }
        return addresses.Count == 0 ? BadRequest(new { error = "未检测到公网 IP，请手动输入。" })
            : new JsonResult(new { host = addresses[0] });
    }

    public async Task<IActionResult> OnPostDetectRealityAsync([FromBody] SetupRequest? input, CancellationToken ct)
    {
        if (!state.CanInitialize(input?.Token, access.Allows(HttpContext))) return InvalidToken();
        var match = await RealityTargets.DetectAsync(ct);
        return match is null ? BadRequest(new { error = RealityTargets.Unavailable }) : new JsonResult(match);
    }

    public async Task<IActionResult> OnPostFinishAsync([FromBody] SetupRequest? input,
        [FromServices] SetupService setup, CancellationToken ct)
    {
        if (!ModelState.IsValid || input is null) return BadRequest(new { error = "提交的字段格式不正确。" });
        try
        {
            var user = await setup.FinishAsync(input, HttpContext.Connection.LocalPort, access.Allows(HttpContext), ct);
            await AuthEndpoints.SignInAsync(HttpContext, user);
            return new JsonResult(new { ok = true });
        }
        catch (SetupValidationException ex)
        {
            return BadRequest(new { error = ex.Message, step = ex.Step });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "首次初始化失败");
            var message = state.IsInitialized ? "初始化已完成，请刷新页面并登录。" : "保存失败，请检查服务器日志、模板和目录写入权限后重试。";
            return new JsonResult(new { error = message }) { StatusCode = 500 };
        }
    }

    private BadRequestObjectResult InvalidToken() => BadRequest(new { error = "当前访问未获授权或链接已失效，请从服务器获取新的专属设置链接。", step = 1 });
}
