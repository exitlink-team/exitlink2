using ExitLink.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace ExitLink.Web.Pages.Store;

public class RegisterModel : StorePageModel
{
    public string? Email { get; private set; }
    public string? Name { get; private set; }
    public string? Phone { get; private set; }
    public string? Error { get; private set; }

    public void OnGet() { }

    public async Task<IActionResult> OnPostAsync(string? email, string? name, string? phone, string? password, string? confirm)
    {
        Email = email; Name = name; Phone = phone;
        if (!string.Equals(password, confirm, StringComparison.Ordinal)) { Error = "两次输入的密码不一致"; return Page(); }
        var (id, error) = await Store.RegisterAsync(email ?? "", password ?? "", name, phone, HttpContext.RequestAborted);
        if (id is null) { Error = error; return Page(); }
        var account = await Store.FindAccountAsync(id.Value, HttpContext.RequestAborted);
        if (account is null) { Error = "注册成功但账号读取失败，请直接登录"; return Page(); }
        await StoreAuth.SignInAsync(HttpContext, account);
        return Redirect("/store/account");
    }
}
