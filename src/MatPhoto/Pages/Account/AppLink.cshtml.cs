using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Apps;
using Microsoft.AspNetCore.Mvc;

namespace MatPhoto.Pages.Account;

/// <summary>
/// The confirm page of the sign-in of a device (the <c>verificationUrl</c> of <c>device/start</c>): behind the sign-in of MatPhoto (also through MatIdentity), it
/// shows the code the app shows and the name of the device and asks whether it may see and change the photos as the person may. Without a code (or an old one) the
/// person types the code.
/// </summary>
public sealed class AppLinkModel(AppDbContext db) : AppPageModel
{
    [BindProperty(SupportsGet = true)]
    public string? Code { get; set; }

    public DeviceRequest? Device { get; private set; }

    public async Task OnGetAsync()
    {
        Device = await AppAccess.FindAsync(db, Code, HttpContext.RequestAborted);
        if (Device is null && !string.IsNullOrWhiteSpace(Code))
        {
            ModelState.AddModelError(nameof(Code), Text.T("Apps.Link.Unknown"));
        }
    }

    public Task<IActionResult> OnPostAllowAsync() => DecideAsync(true);

    public Task<IActionResult> OnPostDenyAsync() => DecideAsync(false);

    private async Task<IActionResult> DecideAsync(bool allow)
    {
        var request = await AppAccess.FindAsync(db, Code, HttpContext.RequestAborted);
        if (request is null || !await AppAccess.ConfirmAsync(db, UserId, Code, allow, HttpContext.RequestAborted))
        {
            ModelState.AddModelError(nameof(Code), Text.T("Apps.Link.Unknown"));
            return Page();
        }

        if (!allow)
        {
            Flash(Text.T("Apps.Link.Denied", request.DeviceName));
            return LocalRedirect("/Account/Devices");
        }

        Flash(Text.T("Apps.Link.Allowed", request.DeviceName));
        return LocalRedirect("/Account/Devices");
    }
}
