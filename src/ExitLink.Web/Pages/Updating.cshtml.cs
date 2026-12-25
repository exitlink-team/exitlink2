using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ExitLink.Web.Services;

namespace ExitLink.Web.Pages;

// 独立页面不需要维持 Blazor 连接。POST 经过 Cookie 复核和 Razor Pages 防伪令牌验证。
[Authorize, RequestSizeLimit(8192), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class UpdatingModel(PanelUpdates updates) : PageModel
{
    public string? Target { get; private set; }

    public async Task<IActionResult> OnPostAsync([FromForm] string? target, CancellationToken ct)
    {
        if (updates.Installation.State == "running" || await updates.RequestInstallAsync(target, ct))
            return Redirect("/settings/updating");
        return Redirect("/settings/update?rejected=1");
    }

    public IActionResult OnGet()
    {
        var job = updates.Installation;
        Target = job.Tag;
        return job.State == "running" ? Page() : Redirect("/settings/update");
    }

    public JsonResult OnGetStatus() => new(new { running = updates.Installation.State == "running" });
}
