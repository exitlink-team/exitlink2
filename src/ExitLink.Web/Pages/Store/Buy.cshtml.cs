using ExitLink.Application.IpStore;
using ExitLink.Domain.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace ExitLink.Web.Pages.Store;

public class BuyModel : StorePageModel
{
    public CatalogItem? Product { get; private set; }
    public List<CidrStock> Cidrs { get; private set; } = [];
    public IpOrder? CreatedOrder { get; private set; }
    public string? Message { get; private set; }
    public bool Success { get; private set; }

    private async Task<bool> LoadAsync(long id)
    {
        var all = await Store.CatalogAsync(HttpContext.RequestAborted);
        Product = all.FirstOrDefault(p => p.ProductId == id);
        if (Product is null) return false;
        var cidrs = await Store.CidrStockAsync(Product.IpType, Product.Region, HttpContext.RequestAborted);
        Cidrs = cidrs;
        return true;
    }

    public async Task<IActionResult> OnGetAsync(long id)
    {
        await LoadAccountAsync();
        if (!await LoadAsync(id)) Message = "这个商品不存在或已下架";
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(long id, int qty, int months, string? mode, string? cidr)
    {
        if (!await LoadAccountAsync() || Account is null) return RequireLogin();
        if (!await LoadAsync(id)) { Message = "商品不存在"; return Page(); }

        var (ok, error, order) = await Store.CreateOrderAsync(Account.Id, Account.CustomerId, id, qty, months,
            mode ?? "auto", cidr, HttpContext.RequestAborted);
        if (!ok || order is null)
        {
            Message = error ?? "下单失败，请稍后重试";
            return Page();
        }
        CreatedOrder = order;
        Success = order.Status == IpOrderStatus.Active;
        Message = Success ? "开通成功，IP 已分配到你的账号。" : "下单成功，库存已为你锁定。";
        return Page();
    }
}
