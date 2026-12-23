using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.AspNetCore.Mvc;

namespace MatPhoto.Pages.Trash;

/// <summary>
/// The Papierkorb of every library the person sees (<see cref="TrashService"/>), newest first: an Editor puts photos back into their albums, one or a selection, and
/// empties it – the one thing that deletes for good, asked once more with the number.
/// </summary>
public sealed class IndexModel(AppDbContext db, StorageConnections connections) : AppPageModel
{
    private const int PageSize = 48;

    [BindProperty] public long[] Ids { get; set; } = [];

    /// <summary>The button of one row: this photo alone, whatever is ticked.</summary>
    [BindProperty] public long? Only { get; set; }

    /// <summary>The newest photo of the trash as the page asked: what came later is not emptied with it.</summary>
    [BindProperty] public long Newest { get; set; }

    /// <summary>The page of the list the person is on: putting photos back stays there.</summary>
    [BindProperty] public int At { get; set; }

    public TrashPage Trash { get; private set; } = new([], 0, 0, 0);

    public string Zone => Me.TimeZone;

    public PagerModel Pager { get; private set; } = null!;

    public bool SeveralLibraries { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var page = ListQuery.Page(Request);
        Trash = await TrashService.PageAsync(db, UserId, page, PageSize, HttpContext.RequestAborted);
        Pager = new PagerModel { Page = page, PageSize = PageSize, Total = Trash.Total, Url = p => p <= 1 ? "/Trash" : $"/Trash?page={p}" };
        SeveralLibraries = Trash.Items.Select(i => i.Storage).Distinct().Skip(1).Any();

        // the last photos of the last page went back: the page before it
        return page > Pager.Pages ? LocalRedirect(Pager.Url(Pager.Pages)) : Page();
    }

    public async Task<IActionResult> OnPostRestoreAsync()
    {
        var (restored, errors) = await TrashService.RestoreItemsAsync(db, connections, UserId, Only is { } one ? [one] : Ids, HttpContext.RequestAborted);
        return Tell(Text.N("Trash.Restored", restored), restored, errors);
    }

    public async Task<IActionResult> OnPostEmptyAsync()
    {
        var (deleted, errors) = await TrashService.EmptyAllAsync(db, connections, UserId, Newest, HttpContext.RequestAborted);
        return Tell(Text.T("Trash.Emptied"), errors.Count > 0 ? 0 : deleted, errors);
    }

    private LocalRedirectResult Tell(string message, int count, IReadOnlyList<string> errors)
    {
        if (count > 0)
        {
            Flash(message);
        }

        if (errors.Count > 0)
        {
            FlashError(string.Join(' ', errors.Distinct()));
        }

        return LocalRedirect(At > 1 ? $"/Trash?page={At}" : "/Trash");
    }
}
