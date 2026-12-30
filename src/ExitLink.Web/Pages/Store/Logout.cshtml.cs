using ExitLink.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace ExitLink.Web.Pages.Store;

public class LogoutModel : PageModel
{
    public IActionResult OnGet() => Redirect("/store");

    public async Task<IActionResult> OnPostAsync()
    {
        await StoreAuth.SignOutAsync(HttpContext);
        return Redirect("/store");
    }
}
