using ExitLink.Application.IpStore;
using ExitLink.Domain.Entities;
using ExitLink.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace ExitLink.Web.Pages.Store;

/// <summary>门户页基类：统一拿服务、判断登录、拼回跳地址。</summary>
public abstract class StorePageModel : PageModel
{
    protected IIpStoreService Store => HttpContext.RequestServices.GetRequiredService<IIpStoreService>();

    /// <summary>当前登录的门户账号，未登录为 null。</summary>
    public PortalAccount? Account { get; private set; }

    protected async Task<bool> LoadAccountAsync()
    {
        Account = await StoreAuth.CurrentAsync(HttpContext, Store);
        return Account is not null;
    }

    protected IActionResult RequireLogin()
    {
        var back = Request.Path + Request.QueryString;
        return Redirect("/store/login?returnUrl=" + Uri.EscapeDataString(back));
    }
}
