using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>
/// An album in the picker: its id (null: a folder that is no album of its own, only albums lie in it), its folder, how it is called, the line under it, its cover,
/// and the group it stands in (<see cref="AlbumPicks"/>).
/// </summary>
public sealed record AlbumPick(long? Id, string Path, string Name, string Line, string Group, long? CoverId = null, string? CoverHash = null);

/// <summary>What a new album of the photos chosen gets: the library, the folder it goes into (its year, where the library has folders of the years), the date and a name;
/// <see cref="Photo"/>: one of the photos that lies in it, the page sends it with the first ones (an album none of the first can go into would not be made).</summary>
public sealed record AlbumSuggestion(long StorageId, string Storage, string Parent, DateOnly? Date, string Title, long Photo);

/// <summary>The albums of the picker, each once, in the order shown: <c>recent</c>, <c>days</c>, <c>holds</c>, <c>all</c>; and the new album, where one can be made.</summary>
public sealed record AlbumPicks(IReadOnlyList<AlbumPick> Albums, AlbumSuggestion? New = null);

/// <summary>Which album photos probably go into: those used last, those of the same days, the name of a new one (the desktop suggests by the same rules).</summary>
public static partial class AlbumService
{
    /// <summary>How many albums "Zuletzt verwendet" shows.</summary>
    private const int RecentCount = 3;

    /// <summary>How many of the last moves of a person say which albums they used last.</summary>
    private const int RecentMoves = 5000;

    /// <summary>How many albums of the same days are suggested.</summary>
    private const int SameDaysCount = 5;

    /// <summary>An album over more days than this says nothing about a day ("Verschiedenes").</summary>
    private const int SameDaysSpan = 14;

    /// <summary>What the picker knows of an album.</summary>
    private sealed record Candidate(long Id, long StorageId, string Path, string Name, string Title, DateOnly? AlbumDate, DateTime? Start, DateTime? End, DateTime Created, int Count,
        long? CoverId, string? CoverHash)
    {
        public string Shown => Title.Length > 0 ? Title : Name;

        /// <summary>Newest first; a new album without photos and without a date stands with those of today.</summary>
        public DateTime Newest => Start ?? AlbumDate?.ToDateTime(TimeOnly.MinValue) ?? Created;
    }

    /// <summary>
    /// The albums photos can move into – those used last, those of their days, then all, newest first – of the libraries they lie in (an album takes only photos of
    /// its library), without the album all of them lie in and without empty folders of the years. Null when the person may change none of them.
    /// </summary>
    public static async Task<AlbumPicks?> ForPhotosAsync(AppDbContext db, long userId, IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        var writable = await StorageAccess.WritableIdsAsync(db, userId, ct);
        var photos = await db.Media.AsNoTracking().Where(m => ids.Contains(m.Id) && writable.Contains(m.StorageId))
            .Select(m => new { m.Id, m.StorageId, m.AlbumId, m.SortDate, m.DateSource, m.City, m.CountryCode }).ToListAsync(ct);
        if (photos.Count == 0)
        {
            return null;
        }

        var storageIds = photos.Select(p => p.StorageId).Distinct().ToList();
        var storages = await db.Storages.AsNoTracking().Where(s => storageIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        var from = photos.Select(p => p.AlbumId).Distinct().ToList();
        var albums = (await CandidatesAsync(db, storageIds, ct))
            .Where(a => a.Path.Length > 0 && !(from.Count == 1 && a.Id == from[0]) && !(a.Count == 0 && IsYear(a.Name)) && !ImportFolders.Holds(storages[a.StorageId], a.Path)).ToList();

        var recent = await RecentOfAsync(db, userId, albums, ct);
        var dated = photos.Where(p => p.DateSource is not (DateSource.None or DateSource.FileDate)).ToList();
        var days = dated.Select(p => DateOnly.FromDateTime(p.SortDate)).ToHashSet();
        var sameDays = OfDays(albums.Except(recent), days);

        // the new one: the library most of them lie in, the day of the first one with a date, the town most of them were taken in
        var library = storages[photos.CountBy(p => p.StorageId).MaxBy(g => g.Value).Key];
        DateOnly? date = dated.Count > 0 ? days.Min() : null;
        var town = photos.Where(p => p.City is not null).CountBy(p => GeoPlaces.CityName(p.CountryCode, p.City) ?? string.Empty).OrderByDescending(g => g.Value).Select(g => g.Key).FirstOrDefault() ?? string.Empty;
        var known = albums.Any(a => a.StorageId == library.Id && a.AlbumDate == date && string.Equals(a.Title, town, StringComparison.OrdinalIgnoreCase));
        var parent = ParentFor(ImportFolders.TargetFolderFor(await SettingsStore.LoadAsync(db, ct), library), date ?? DateOnly.FromDateTime(DateTime.Today),
            albums.Where(a => a.StorageId == library.Id).Select(a => a.Path));

        AlbumPick Choice(Candidate a, string group) => Shown(a, group, storages.Count > 1 ? storages[a.StorageId].Name : null);
        return new AlbumPicks([.. recent.Select(a => Choice(a, "recent")), .. sameDays.Select(a => Choice(a, "days")), .. albums.Except(recent).Except(sameDays).Select(a => Choice(a, "all"))],
            new AlbumSuggestion(library.Id, library.Name, parent, date, known ? string.Empty : town, photos.First(p => p.StorageId == library.Id).Id));
    }

    /// <summary>
    /// The albums the photos of an import can go into: of every library the person may change – those used last, those of the days of the photos, then all, newest
    /// first –, without empty folders of the years and what lies in an import folder. Null when the person may change none.
    /// </summary>
    public static async Task<AlbumPicks?> ForImportAsync(AppDbContext db, long userId, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        var writable = await StorageAccess.WritableIdsAsync(db, userId, ct);
        var storages = await db.Storages.AsNoTracking().Where(s => writable.Contains(s.Id) && s.IsLibrary).ToDictionaryAsync(s => s.Id, ct);
        if (storages.Count == 0)
        {
            return null;
        }

        var albums = (await CandidatesAsync(db, [.. storages.Keys], ct))
            .Where(a => a.Path.Length > 0 && !(a.Count == 0 && IsYear(a.Name)) && !ImportFolders.Holds(storages[a.StorageId], a.Path)).ToList();
        var recent = await RecentOfAsync(db, userId, albums, ct);
        var days = from is { } first ? Enumerable.Range(0, Math.Clamp((to ?? first).DayNumber - first.DayNumber, 0, SameDaysSpan) + 1).Select(first.AddDays).ToHashSet() : [];
        var sameDays = OfDays(albums.Except(recent), days);
        AlbumPick Choice(Candidate a, string group) => Shown(a, group, storages.Count > 1 ? storages[a.StorageId].Name : null);
        return new AlbumPicks([.. recent.Select(a => Choice(a, "recent")), .. sameDays.Select(a => Choice(a, "days")), .. albums.Except(recent).Except(sameDays).Select(a => Choice(a, "all"))]);
    }

    /// <summary>The albums the person moved photos into last.</summary>
    private static async Task<List<Candidate>> RecentOfAsync(AppDbContext db, long userId, List<Candidate> albums, CancellationToken ct)
    {
        var moves = await db.Activities.AsNoTracking().Where(a => a.UserId == userId && a.Action == "move" && a.AlbumId != null).OrderByDescending(a => a.Id)
            .Select(a => a.AlbumId!.Value).Take(RecentMoves).ToListAsync(ct);
        return moves.Distinct().Select(id => albums.Find(a => a.Id == id)).OfType<Candidate>().Take(RecentCount).ToList();
    }

    /// <summary>The albums of these days, the one named after such a day first.</summary>
    private static List<Candidate> OfDays(IEnumerable<Candidate> albums, HashSet<DateOnly> days)
        => albums.Where(a => IsOfDays(a, days)).OrderByDescending(a => a.AlbumDate is { } d && days.Contains(d)).Take(SameDaysCount).ToList();

    /// <summary>The albums an album can be merged with: those of its library but itself and those inside it, newest first; null when the person may not change it.</summary>
    public static async Task<AlbumPicks?> ForMergeAsync(AppDbContext db, long userId, long id, CancellationToken ct = default)
    {
        if (await GetAsync(db, userId, id, ct) is not { CanEdit: true, Path.Length: > 0 } album)
        {
            return null;
        }

        var albums = (await CandidatesAsync(db, [album.StorageId], ct)).Where(a => a.Path.Length > 0 && !IsInside(a.Path, album.Path) && !(a.Count == 0 && IsYear(a.Name)));
        return new AlbumPicks(albums.Select(a => Shown(a, "all", null)).ToList());
    }

    /// <summary>
    /// The albums and folders of a library an album can go into (<see cref="FoldersAsync"/>): first those with albums in them, then all, newest first; without
    /// <paramref name="except"/> (the album that goes) and what lies in it. Null when the person may not change the library.
    /// </summary>
    public static async Task<AlbumPicks?> ForPlaceAsync(AppDbContext db, long userId, long storageId, long? except, CancellationToken ct = default)
    {
        if (await StorageAccess.FindAsync(db, userId, storageId, AccessRole.Editor, ct) is not { Storage.IsLibrary: true })
        {
            return null;
        }

        var own = except is { } id ? await db.Albums.AsNoTracking().Where(a => a.Id == id && a.StorageId == storageId).Select(a => a.Path).FirstOrDefaultAsync(ct) : null;
        var folders = await FoldersAsync(db, userId, storageId, own, ct);
        var holds = folders.Select(AlbumNames.ParentOf).ToHashSet(StringComparer.Ordinal);
        var albums = (await CandidatesAsync(db, [storageId], ct)).Where(a => a.Path.Length > 0 && (own is null || !IsInside(a.Path, own))).ToList();
        var known = albums.Select(a => a.Path).ToHashSet(StringComparer.Ordinal);
        var plain = folders.Where(f => !known.Contains(f)).OrderDescending(StringComparer.Ordinal)
            .Select(f => new AlbumPick(null, f, AlbumNames.FolderName(f), AlbumNames.ParentOf(f) is { Length: > 0 } above ? Text.T("Albums.In", above) : string.Empty, "holds"));
        return new AlbumPicks([.. plain, .. albums.Where(a => holds.Contains(a.Path)).Select(a => Shown(a, "holds", null)),
            .. albums.Where(a => !holds.Contains(a.Path)).Select(a => Shown(a, "all", null))]);
    }

    /// <summary>
    /// The folder a new album of a day goes into: <paramref name="target"/> (the folder of the imports, or the top), and in it the folder of its year when the
    /// library keeps its albums in such folders (<c>2024/2024.07.14 Gardasee</c>).
    /// </summary>
    internal static string ParentFor(string target, DateOnly day, IEnumerable<string> albums)
    {
        var start = target.Length == 0 ? 0 : target.Length + 1;
        var years = albums.Any(p => (start == 0 || p.StartsWith(target + "/", StringComparison.Ordinal)) && p.IndexOf('/', Math.Min(start, p.Length)) is var slash && slash > 0 && IsYear(p[start..slash]));
        var year = day.Year.ToString("0000", System.Globalization.CultureInfo.InvariantCulture);
        return !years ? target : start == 0 ? year : $"{target}/{year}";
    }

    private static bool IsYear(string name) => name.Length == 4 && name.All(char.IsAsciiDigit);

    private static bool IsInside(string path, string folder) => path == folder || path.StartsWith(folder + "/", StringComparison.Ordinal);

    private static bool IsOfDays(Candidate album, HashSet<DateOnly> days)
        => (album.AlbumDate is { } date && days.Contains(date))
            || (album is { Start: { } first, End: { } last } && (last - first).TotalDays <= SameDaysSpan
                && days.Any(d => d >= DateOnly.FromDateTime(first) && d <= DateOnly.FromDateTime(last)));

    /// <summary>The line of an album in the picker: how many photos, its dates, the album or folder it lies in, and its library when there are several.</summary>
    private static AlbumPick Shown(Candidate a, string group, string? storage)
    {
        var parts = new List<string> { Text.N("Albums.Photos", a.Count) };
        if (AlbumText.Dates(a.AlbumDate, a.Start, a.End) is { Length: > 0 } dates)
        {
            parts.Add(dates);
        }

        if (AlbumNames.ParentOf(a.Path) is { Length: > 0 } above && !IsYear(AlbumNames.FolderName(above)))
        {
            parts.Add(Text.T("Albums.In", AlbumNames.FolderName(above)));
        }

        if (storage is not null)
        {
            parts.Add(storage);
        }

        return new AlbumPick(a.Id, a.Path, a.Shown, string.Join(" · ", parts), group, a.CoverId, a.CoverHash);
    }

    /// <summary>Every album of these libraries with its cover, newest first.</summary>
    private static async Task<List<Candidate>> CandidatesAsync(AppDbContext db, IReadOnlyList<long> storageIds, CancellationToken ct)
    {
        var media = db.Media.AsNoTracking();
        var rows = await db.Albums.AsNoTracking().Where(a => storageIds.Contains(a.StorageId)).Select(a => new
        {
            Album = a,
            Cover = media.Where(m => m.Id == a.CoverMediaId && m.Flag != PhotoFlag.Reject).Select(m => (long?)m.Id).FirstOrDefault()
                ?? media.Where(m => m.AlbumId == a.Id && m.ThumbState == ThumbState.Ready && (m.Traits & MediaTraits.LiveVideo) == 0 && m.Flag != PhotoFlag.Reject)
                    .OrderBy(m => m.SortDate).Select(m => (long?)m.Id).FirstOrDefault(),
        }).ToListAsync(ct);
        var covers = rows.Where(r => r.Cover is not null).Select(r => r.Cover!.Value).ToList();
        var hashes = await media.Where(m => covers.Contains(m.Id)).Select(m => new { m.Id, Hash = m.DevelopHash ?? m.ContentHash }).ToDictionaryAsync(m => m.Id, m => m.Hash, ct);
        return rows.Select(r => new Candidate(r.Album.Id, r.Album.StorageId, r.Album.Path, r.Album.Name, r.Album.Title, r.Album.AlbumDate, r.Album.StartDate, r.Album.EndDate,
                r.Album.CreateDate, r.Album.MediaCount, r.Cover, r.Cover is { } c ? hashes.GetValueOrDefault(c) : null))
            .OrderByDescending(a => a.Newest).ThenByDescending(a => a.Name, StringComparer.Ordinal).ToList();
    }
}
