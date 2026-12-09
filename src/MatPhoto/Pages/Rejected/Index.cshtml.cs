using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;

namespace MatPhoto.Pages.Rejected;

/// <summary>
/// The view Abgelehnt (docs/INBOX-RULES.md): every rejected photo the person sees, newest first (the scope <c>rejected</c>; the grid loads itself), with "Alle in
/// den Papierkorb" for an Editor (photos.js asks first, then <c>/live/rejected/trash</c>: the recorded trash, restorable).
/// </summary>
public sealed class IndexModel(AppDbContext db) : AppPageModel
{
    public string Sub { get; private set; } = string.Empty;

    public RejectedSummary Summary { get; private set; } = new(0, false);

    public async Task OnGetAsync()
    {
        Summary = await RejectedService.SummaryAsync(db, UserId, HttpContext.RequestAborted);
        Sub = Text.T("Rejected.Sub", Summary.Count.ToString("N0", System.Globalization.CultureInfo.CurrentUICulture));
    }
}
