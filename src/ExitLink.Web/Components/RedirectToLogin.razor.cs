using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace ExitLink.Web.Components;

public partial class RedirectToLogin : ComponentBase
{
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthenticationStateProvider { get; set; } = default!;

    protected override async Task OnInitializedAsync()
    {
        var state = await AuthenticationStateProvider.GetAuthenticationStateAsync();
        if (state.User.Identity?.IsAuthenticated == true)
        {
            Nav.NavigateTo("/ip-pool", forceLoad: true);
            return;
        }

        var returnUrl = Nav.ToBaseRelativePath(Nav.Uri);
        var target = "/login";
        if (!string.IsNullOrEmpty(returnUrl) && returnUrl != "login")
        {
            target += "?returnUrl=" + Uri.EscapeDataString("/" + returnUrl);
        }
        Nav.NavigateTo(target, forceLoad: true);
    }
}
