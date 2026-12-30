using ExitLink.Application.IpStore;
using ExitLink.Domain.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace ExitLink.Web.Pages.Store;

public class ShopModel : StorePageModel
{
    [BindProperty(SupportsGet = true)] public string? Type { get; set; }
    public List<CatalogItem> Items { get; private set; } = [];

    public async Task OnGetAsync()
    {
        await LoadAccountAsync();
        var all = await Store.CatalogAsync(HttpContext.RequestAborted);
        Items = string.IsNullOrEmpty(Type) ? all : all.Where(x => x.IpType == Type).ToList();
    }
}
