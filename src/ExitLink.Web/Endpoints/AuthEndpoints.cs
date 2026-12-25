using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using ExitLink.Application.Users;
using ExitLink.Application.Abstractions;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using ExitLink.Application.Data;
using ExitLink.Domain.Entities;

namespace ExitLink.Web.Endpoints;

/// <summary>
/// 表单 POST 登录/登出端点。配合 Blazor Server 的 Cookie 身份验证使用。
/// 登录页是 Razor Component，提交时由浏览器直接 POST 到这里（不经过 Blazor 交互式渲染管道）。
/// </summary>
public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/auth/login", LoginAsync)
            .RequireRateLimiting("login")
            .DisableAntiforgery(); // 不校验 Antiforgery：脚本按 IpEntryEndpoints 的说明直接 POST 表单登录

        endpoints.MapPost("/auth/account", ChangeAccountAsync).RequireAuthorization();
        endpoints.MapPost("/auth/logout", (Func<HttpContext, Task<IResult>>)LogoutAsync);

        return endpoints;
    }

    private static async Task<IResult> ChangeAccountAsync(HttpContext http, AppDbContext db,
        [FromForm] string? username, [FromForm] string? currentPassword,
        [FromForm] string? password, [FromForm] string? confirmPassword,
        IPasswordHasherService hasher, AdminPasswordPolicy policy, CancellationToken ct)
    {
        static IResult Back(string status) => Results.Redirect("/settings/gateway?account=" + status);
        var user = await db.Users.SingleAsync(ct);
        if (string.IsNullOrEmpty(currentPassword) || !hasher.Verify(user, user.PasswordHash, currentPassword))
            return Back("invalid");
        var name = username?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 64 || name.Any(char.IsControl)) return Back("name");
        var changePassword = !string.IsNullOrEmpty(password) || !string.IsNullOrEmpty(confirmPassword);
        if (changePassword && policy.Validate(password, confirmPassword) is not null) return Back("password");
        user.Username = name;
        // 用户名变更也重新加盐，使其他浏览器的旧 Cookie 失效。
        user.PasswordHash = hasher.Hash(user, changePassword ? password! : currentPassword);
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await SignInAsync(http, user);
        return Back("saved");
    }

    private static async Task<IResult> LoginAsync(
        HttpContext http,
        [FromForm] string? username,
        [FromForm] string? password,
        [FromForm(Name = "returnUrl")] string? returnUrl,
        IAuthService authService,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            return Results.Redirect(BuildLoginRedirect(returnUrl, "missing"));
        }

        var result = await authService.AuthenticateAsync(username, password, ct);
        if (result is null)
        {
            return Results.Redirect(BuildLoginRedirect(returnUrl, "invalid"));
        }

        await SignInAsync(http, result);
        var target = IsSafeLocalUrl(returnUrl) ? returnUrl! : "/";
        return Results.Redirect(target);
    }

    private const string PasswordStamp = "exitlink:password-stamp";
    private static string Stamp(string hash) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hash)));

    internal static ClaimsPrincipal CreatePrincipal(SystemUser user) => new(new ClaimsIdentity([
        new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
        new Claim(ClaimTypes.Name, user.Username),
        new Claim(PasswordStamp, Stamp(user.PasswordHash))
    ], CookieAuthenticationDefaults.AuthenticationScheme));

    internal static Task SignInAsync(HttpContext http, SystemUser user)
        => http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, CreatePrincipal(user),
            new AuthenticationProperties { IsPersistent = true });

    // CLI 重置密码后，旧 Cookie 即使尚未过期，也不能建立新的会话；同时让浏览器删掉它。
    internal static async Task ValidatePrincipalAsync(CookieValidatePrincipalContext context)
    {
        var http = context.HttpContext;
        var db = http.RequestServices.GetRequiredService<AppDbContext>();
        if (await HasCurrentPasswordStampAsync(context.Principal, db, http.RequestAborted)) return;
        context.RejectPrincipal();
        await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// 密码哈希变化（网页改密、改用户名或命令行重置）后，签发更早的登录全部失效。
    /// Cookie 校验和已打开页面的定期复核（<see cref="Services.PasswordStampRevalidator"/>）共用这一判断。
    /// </summary>
    internal static async Task<bool> HasCurrentPasswordStampAsync(ClaimsPrincipal? principal, AppDbContext db, CancellationToken ct)
    {
        if (!long.TryParse(principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return false;
        var hash = await db.Users.Where(u => u.Id == id).Select(u => u.PasswordHash).SingleOrDefaultAsync(ct);
        return hash is not null && principal!.FindFirstValue(PasswordStamp) == Stamp(hash);
    }

    private static async Task<IResult> LogoutAsync(HttpContext http)
    {
        await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.Redirect("/login");
    }

    private static string BuildLoginRedirect(string? returnUrl, string error)
    {
        var query = $"?error={error}";
        if (!string.IsNullOrWhiteSpace(returnUrl) && IsSafeLocalUrl(returnUrl))
        {
            query += $"&returnUrl={Uri.EscapeDataString(returnUrl)}";
        }
        return "/login" + query;
    }

    private static bool IsSafeLocalUrl(string? url)
        => !string.IsNullOrWhiteSpace(url)
           && url.StartsWith('/')
           && !url.StartsWith("//", StringComparison.Ordinal)
           && !url.StartsWith("/\\", StringComparison.Ordinal);
}
