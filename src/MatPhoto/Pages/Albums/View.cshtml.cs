using MatPhoto.Data;
using MatPhoto.Services.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Pages.Albums;

/// <summary>
/// One album: the albums it lies in (the crumbs; on a phone, whose top bar has no room for them, a line on the page), its folder, its description, the albums
/// directly inside it (cards) and its own photos from the first to the last. Its head counts everything in it, as its card does; with albums inside, the heading
/// of its photos counts its own. An album with no photos of its own but with albums inside shows only those.
/// </summary>
public sealed class ViewModel(AppDbContext db) : AppPageModel
{
    public AlbumDetail Album { get; private set; } = null!;

    public IReadOnlyList<AlbumLink> Parents { get; private set; } = [];

    public IReadOnlyList<AlbumCard> Children { get; private set; } = [];

    /// <summary>Whether it has photos of its own to show (by the photos, not by the count a scan writes at its end).</summary>
    public bool OwnPhotos { get; private set; } = true;

    /// <summary>Whether a link to it was given away that still works: merging the album into another one ends it, so the question before says so.</summary>
    public bool IsShared { get; private set; }

    public async Task<IActionResult> OnGetAsync(long id)
    {
        if (await AlbumService.PageAsync(db, UserId, id, HttpContext.RequestAborted) is not { } page)
        {
            return NotFound();
        }

        (Album, Parents, Children, OwnPhotos) = (page.Album, page.Parents, page.Children, page.OwnPhotos);
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1); // still today somewhere
        IsShared = await db.Shares.AnyAsync(s => s.AlbumId == id && (s.ExpiresDate == null || s.ExpiresDate >= yesterday), HttpContext.RequestAborted);
        return Page();
    }
}
