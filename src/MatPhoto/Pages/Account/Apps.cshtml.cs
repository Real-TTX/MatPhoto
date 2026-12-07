using Microsoft.AspNetCore.Mvc;

namespace MatPhoto.Pages.Account;

/// <summary>"Connected apps" became the page Devices (a device is shown with its connection): the old address leads there.</summary>
public sealed class AppsModel : AppPageModel
{
    public IActionResult OnGet() => RedirectPermanent("/Account/Devices");
}
