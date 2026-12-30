using ExitLink.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace ExitLink.Web.Pages.Store;

public class LoginModel : StorePageModel
{
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    public string? Email { get; private set; }
    public string? Error { get; private set; }

    public IActionResult OnGet()
    {
        if (ReturnUrl is not null) return Page();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(string? email, string? password, string? returnUrl)
    {
        Email = email;
        ReturnUrl = returnUrl;
        var (id, error) = await Store.AuthenticateAsync(email ?? "", password ?? "", HttpContext.RequestAborted);
        if (id is null)
        {
            Error = error;
            return Page();
        }
        var account = await Store.FindAccountAsync(id.Value, HttpContext.RequestAborted);
        if (account is null) { Error = "账号状态异常，请联系客服"; return Page(); }
        await StoreAuth.SignInAsync(HttpContext, account);
        return Redirect(StoreAuth.SafeReturn(returnUrl));
    }
}
