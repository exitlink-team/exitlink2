using ExitLink.Application.IpStore;
using ExitLink.Domain.Entities;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace ExitLink.Web.Pages.Store;

public class IndexModel : StorePageModel
{
    public sealed record TypeCard(string Key, string Label, string Description, string UnitHint, int MinPrice, int Stock, int CidrCount);

    public List<TypeCard> Types { get; private set; } = [];
    public int TotalAvailable => Types.Sum(t => t.Stock);
    public int TypeCount => Types.Count(t => t.Stock > 0);
    public int CidrCount => Types.Sum(t => t.CidrCount);

    private static readonly Dictionary<string, (string Desc, string Unit)> Copy = new()
    {
        [IpStockTypes.Native] = ("运营商直采、未经二次标记，适合长期养号与固定登录环境。", "每个 IP / 月"),
        [IpStockTypes.Broadcast] = ("上游广播段，覆盖城市随上游调整，适合覆盖多地区的账号矩阵。", "每个 IP / 月"),
        [IpStockTypes.Dynamic] = ("池内可轮换，按会话或按请求换 IP，适合采集与批量验证。", "每个 IP / 月"),
        [IpStockTypes.Idc] = ("机房出口，延迟低、带宽足，适合直播、推流与高并发业务。", "每个 IP / 月")
    };

    public async Task OnGetAsync()
    {
        await LoadAccountAsync();
        var catalog = await Store.CatalogAsync(HttpContext.RequestAborted);
        var cidrs = await Store.CidrStockAsync(null, null, HttpContext.RequestAborted);
        Types = IpStockTypes.All.Select(t =>
        {
            var items = catalog.Where(c => c.IpType == t.Key).ToList();
            var (desc, unit) = Copy[t.Key];
            return new TypeCard(t.Key, t.Label, desc, unit,
                items.Count == 0 ? 0 : items.Min(i => i.PriceCents),
                cidrs.Where(c => c.IpType == t.Key).Sum(c => c.Available),
                cidrs.Count(c => c.IpType == t.Key && c.Available > 0));
        }).ToList();
    }
}
