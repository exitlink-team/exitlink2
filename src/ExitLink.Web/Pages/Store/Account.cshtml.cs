using ExitLink.Application.IpStore;
using ExitLink.Domain.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace ExitLink.Web.Pages.Store;

public class AccountModel : StorePageModel
{
    public List<MyIpView> Ips { get; private set; } = [];
    public List<OrderView> Orders { get; private set; } = [];
    public DateTime? NextExpiry { get; private set; }
    public string? Notice { get; private set; }

    private async Task LoadAsync(long customerId)
    {
        Ips = await Store.MyIpsAsync(customerId, HttpContext.RequestAborted);
        Orders = await Store.MyOrdersAsync(customerId, HttpContext.RequestAborted);
        NextExpiry = Ips.Select(i => i.ExpiresAt).DefaultIfEmpty().Min();
    }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadAccountAsync() || Account is null) return RequireLogin();
        await LoadAsync(Account.CustomerId);
        if (Request.Query["msg"].Count > 0) Notice = Request.Query["msg"].ToString();
        else if (Request.Query["ok"].Count > 0) Notice = "操作已提交。";
        return Page();
    }

    public async Task<IActionResult> OnPostRenewAsync(long orderId, int months)
    {
        if (!await LoadAccountAsync() || Account is null) return RequireLogin();
        var (ok, error) = await Store.RenewAsync(orderId, Account.CustomerId, months, HttpContext.RequestAborted);
        return Redirect("/store/account?ok=1&msg=" + Uri.EscapeDataString(ok ? "已续费，到期时间已顺延。" : error ?? "续费失败"));
    }
}
