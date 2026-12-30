using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using ExitLink.Application.IpStore;
using ExitLink.Domain.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace ExitLink.Web.Services;

/// <summary>
/// 售卖门户（/store）的登录态。和面板员工账号是两套 Cookie，互不通用：
/// 客户拿到的 Cookie 只能进 /store，员工 Cookie 也不认门户页面。
/// </summary>
public static class StoreAuth
{
    public const string Scheme = "store";
    public const string Policy = "StoreUser";
    private const string StampClaim = "store:stamp";
    private const string CustomerClaim = "store:customer";

    public static string Stamp(string passwordHash)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(passwordHash)));

    public static ClaimsPrincipal Principal(PortalAccount account) => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, account.Id.ToString()),
        new Claim(ClaimTypes.Name, account.DisplayName ?? account.Email),
        new Claim(ClaimTypes.Email, account.Email),
        new Claim(CustomerClaim, account.CustomerId.ToString()),
        new Claim(StampClaim, Stamp(account.PasswordHash))
    ], Scheme));

    public static Task SignInAsync(HttpContext http, PortalAccount account)
        => http.SignInAsync(Scheme, Principal(account),
            new AuthenticationProperties { IsPersistent = true, ExpiresUtc = DateTimeOffset.UtcNow.AddDays(14) });

    public static Task SignOutAsync(HttpContext http) => http.SignOutAsync(Scheme);

    public static long? AccountId(ClaimsPrincipal? user)
        => long.TryParse(user?.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public static long? CustomerId(ClaimsPrincipal? user)
        => long.TryParse(user?.FindFirstValue(CustomerClaim), out var id) ? id : null;

    /// <summary>
    /// 当前登录的门户账号。这里显式用 store 方案认证，不读 HttpContext.User：
    /// 默认方案是面板员工的 Cookie，直接读 User 会拿到员工身份或空身份。
    /// 没登录、被停用、改过密码（指纹不符）都返回 null。
    /// </summary>
    public static async Task<PortalAccount?> CurrentAsync(HttpContext http, IIpStoreService store)
    {
        var result = await http.AuthenticateAsync(Scheme);
        if (!result.Succeeded || result.Principal is null) return null;
        return await ValidateAsync(result.Principal, store, http.RequestAborted);
    }

    private static async Task<PortalAccount?> ValidateAsync(ClaimsPrincipal principal, IIpStoreService store, CancellationToken ct)
    {
        if (AccountId(principal) is not { } id) return null;
        var account = await store.FindAccountAsync(id, ct);
        if (account is null || !account.Enabled) return null;
        return Stamp(account.PasswordHash) == principal.FindFirstValue(StampClaim) ? account : null;
    }

    internal static async Task ValidatePrincipalAsync(CookieValidatePrincipalContext context)
    {
        var http = context.HttpContext;
        var store = http.RequestServices.GetRequiredService<IIpStoreService>();
        if (context.Principal is { } principal && await ValidateAsync(principal, store, http.RequestAborted) is not null) return;
        context.RejectPrincipal();
        await http.SignOutAsync(Scheme);
    }

    /// <summary>登录后回跳只允许站内路径，防止开放重定向。</summary>
    public static string SafeReturn(string? url, string fallback = "/store/account")
        => !string.IsNullOrWhiteSpace(url) && url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal)
           && !url.StartsWith("/\\", StringComparison.Ordinal) ? url : fallback;
}
