using ExitLink.Application.Ops;

namespace ExitLink.Web.Services;

/// <summary>审计里的操作人：页面/端点用当前登录账号，后台任务没有 HttpContext 时记 system。</summary>
public sealed class HttpAuditActor(IHttpContextAccessor accessor) : IAuditActor
{
    public string Name => accessor.HttpContext?.User?.Identity?.Name is { Length: > 0 } name ? name : "system";
}
