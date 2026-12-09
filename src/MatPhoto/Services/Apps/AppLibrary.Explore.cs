using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Faces;
using MatPhoto.Services.Library;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Apps;

/// <summary>
/// A card of Explore: an automatic album named by its scope (<c>place:DE/Hamburg</c>, <c>camera:…</c>, <c>year:2023</c>, <c>videos</c> …), its words, how many photos
/// it holds and the photo on its cover (null while that photo has no thumbnail yet).
/// </summary>
public sealed record ApiExploreCard(string Scope, string Title, string? Subtitle, int Count, string Icon, ApiMediaRef? Cover);

/// <summary>Explore as the web shows it to the account: places, countries, types, cameras, years, and the people with the most photos (none while the recognition is off).</summary>
public sealed record ApiExplore(IReadOnlyList<ApiExploreCard> Places, IReadOnlyList<ApiExploreCard> Countries, IReadOnlyList<ApiExploreCard> Types,
    IReadOnlyList<ApiExploreCard> Cameras, IReadOnlyList<ApiExploreCard> Years, IReadOnlyList<ApiPerson> People);

public static partial class AppLibrary
{
    /// <summary>The people Explore shows (named first, then the most photos), as the web page does.</summary>
    public const int ExplorePeople = 12;

    /// <summary>
    /// The kinds of the scopes of <c>explore/media</c>: the automatic albums of Explore, the people, the favourites and the rejected photos (no albums, lists or
    /// searches). Every one but <c>rejected</c> leaves the rejected photos out.
    /// </summary>
    private static readonly string[] ExploreKinds = ["place", "camera", "year", "person", "favorites", "rejected", .. MediaScope.TypeKinds];

    /// <summary>
    /// Explore of the account (<see cref="LibraryService.ExploreAsync(AppDbContext, long, bool, CancellationToken)"/>, <see cref="PeopleService.TopAsync"/> while the
    /// recognition is on); <paramref name="all"/> gives every place, country and camera instead of those with the most photos (<c>explore?all=true</c>: the page "all" of an app).
    /// </summary>
    public static async Task<ApiExplore> ExploreAsync(AppDbContext db, long userId, LibraryOptions options, bool all = false, CancellationToken ct = default)
    {
        var explore = await LibraryService.ExploreAsync(db, userId, all, ct);
        var people = options.FacesEnabled ? await PeopleService.TopAsync(db, userId, ExplorePeople, ct) : [];
        var sections = new[] { explore.Places, explore.Countries, explore.Types, explore.Cameras, explore.Years };
        var covers = sections.SelectMany(cards => cards).Where(c => c.CoverHash is not null && c.CoverId is not null).Select(c => c.CoverId!.Value).Distinct().ToList();
        var libraries = await db.Media.AsNoTracking().Where(m => covers.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.StorageId, ct);
        IReadOnlyList<ApiExploreCard> Cards(IReadOnlyList<ExploreCard> cards) => cards.Select(c => new ApiExploreCard(c.Scope, c.Title, c.Subtitle, c.Count, c.Icon,
            c.CoverHash is not null && c.CoverId is { } cover && libraries.TryGetValue(cover, out var library) ? new ApiMediaRef(IdText(library), IdText(cover)) : null)).ToList();
        return new ApiExplore(Cards(explore.Places), Cards(explore.Countries), Cards(explore.Types), Cards(explore.Cameras), Cards(explore.Years), people.Select(ToApi).ToList());
    }

    /// <summary>
    /// The photos of an automatic album, newest first, as the view page of Explore shows them (<see cref="MediaScope.Parse"/>, <see cref="LibraryService.QueryAsync"/>):
    /// a place, a camera, a year, a type, a person or the favourites – without the rejected photos –, or <c>rejected</c>: every rejected photo of every library the
    /// account sees. Invalid (field <c>scope</c>) for a scope that cannot be read or is none of these; not found for
    /// a person the account sees no photo of.
    /// </summary>
    public static async Task<LibraryChange<IReadOnlyList<ApiMediaRef>>> ExploreMediaAsync(AppDbContext db, long userId, string? scope, CancellationToken ct = default)
    {
        var parsed = MediaScope.Parse(scope);
        var kind = (scope ?? string.Empty).Trim().Split(':', 2)[0].ToLowerInvariant();
        if (parsed.Kind != kind || !ExploreKinds.Contains(parsed.Kind))
        {
            return LibraryChange<IReadOnlyList<ApiMediaRef>>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.Scope"), "scope");
        }

        return await LibraryService.IdsAsync(db, userId, parsed, ct) is { } photos
            ? LibraryChange<IReadOnlyList<ApiMediaRef>>.Success(Refs(photos))
            : LibraryChange<IReadOnlyList<ApiMediaRef>>.Fail(ChangeStatus.NotFound);
    }
}
