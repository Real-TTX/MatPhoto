using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Apps;
using Microsoft.AspNetCore.Mvc;

namespace MatPhoto.Pages.Account;

/// <summary>
/// The apps the person connected (ThixPhoto on a computer): which device, since when, when it was last seen. "Disconnect" stops its token at once; the app has to
/// be signed in again.
/// </summary>
public sealed class AppsModel(AppDbContext db) : AppPageModel
{
    public IReadOnlyList<ConnectedApp> Items { get; private set; } = [];

    public string Zone => Me.TimeZone;

    public async Task OnGetAsync() => Items = await AppAccess.ListAsync(db, UserId, HttpContext.RequestAborted);

    public async Task<IActionResult> OnPostRevokeAsync(long id)
    {
        var name = await AppAccess.RevokeAsync(db, UserId, id, HttpContext.RequestAborted);
        if (name is null)
        {
            return NotFound();
        }

        Flash(Text.T("Apps.Revoked", name));
        return RedirectToPage();
    }
}
