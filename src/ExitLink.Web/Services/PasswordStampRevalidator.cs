using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.EntityFrameworkCore;
using ExitLink.Application.Data;
using ExitLink.Web.Endpoints;

namespace ExitLink.Web.Services;

/// <summary>
/// 已打开的页面通过 Blazor 长连接交互，不再经过 Cookie 校验。这里定期复核密码指纹，
/// 命令行重置密码或在其他浏览器改密后，这些页面最迟一个周期后退出登录。
/// </summary>
internal sealed class PasswordStampRevalidator(ILoggerFactory loggerFactory, IDbContextFactory<AppDbContext> dbFactory)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);

    protected override Task<bool> ValidateAuthenticationStateAsync(AuthenticationState authenticationState,
        CancellationToken cancellationToken) => IsCurrentAsync(authenticationState.User);

    // 不传入取消令牌：基类只把 TaskCanceledException 当作正常结束，EF 抛出的其他取消异常会被记成错误。
    internal async Task<bool> IsCurrentAsync(ClaimsPrincipal user)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        return await AuthEndpoints.HasCurrentPasswordStampAsync(user, db, CancellationToken.None);
    }
}
