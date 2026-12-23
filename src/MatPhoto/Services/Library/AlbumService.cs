using System.Data;
using System.Text;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>
/// A card of an album (the album list, the albums inside an album, the search). <see cref="StartDate"/>, <see cref="EndDate"/> and <see cref="TotalCount"/> are those
/// of its photos and of every album below it (what the card shows and the list sorts by); <see cref="MediaCount"/> and <see cref="Bytes"/> are its own photos;
/// <see cref="Albums"/> is the number of albums directly inside it, <see cref="Parent"/> the name of the album it lies in (null when it lies in none).
/// </summary>
public sealed record AlbumCard(long Id, string Name, string Title, DateOnly? AlbumDate, DateTime? StartDate, DateTime? EndDate, int MediaCount, int TotalCount, long Bytes, long StorageId,
    string StorageName, string Path, long? CoverId, string? CoverHash, int Albums = 0, string? Parent = null);

public sealed record AlbumCriteria(string? Search, long? StorageId, int? Year, string Sort, bool Descending, int Page, int PageSize);

public sealed record AlbumList(IReadOnlyList<AlbumCard> Items, int Total, int Matching, IReadOnlyList<(long Id, string Name)> Storages, IReadOnlyList<int> Years);

/// <summary>An album for its page and its edit page.</summary>
public sealed record AlbumDetail(long Id, string Name, string Title, DateOnly? AlbumDate, string? Description, string Path, long StorageId, string StorageName, int MediaCount, long Bytes,
    DateTime? StartDate, DateTime? EndDate, long? CoverId, bool CanEdit, bool StorageReadOnly);

/// <summary>An album on the way to another one (the crumbs of the page of an album): its id and the name it is shown with.</summary>
public sealed record AlbumLink(long Id, string Name);

/// <summary>
/// The page of an album: the album, the albums it lies in (the outermost first), the albums directly inside it and whether it has photos of its own to show (also
/// before a scan counted them).
/// </summary>
public sealed record AlbumPage(AlbumDetail Album, IReadOnlyList<AlbumLink> Parents, IReadOnlyList<AlbumCard> Children, bool OwnPhotos = true);

/// <summary>
/// The form of an album (new or changed). <see cref="ParentFolder"/> is the folder it lies in (empty or <c>/</c>: the top of the storage); on a change null keeps
/// the folder it lies in. <see cref="ParentShown"/> is the folder the edit page showed it in (null: not known): another folder chosen on a page that showed it
/// elsewhere than it lies now – an album it lies in moved since the page was made – is refused, the person chooses again. <see cref="ParentOffered"/>: the
/// folder is one the page offered (one of its suggestions, there when the page was made) – not there now, it is refused rather than made again at the old place
/// of a folder a move or a trash took away since.
/// </summary>
public sealed record AlbumInput(long StorageId, string? ParentFolder, DateOnly? Date, string? Title, string? Description, long? CoverId, string? ParentShown = null,
    bool ParentOffered = false);

/// <summary>
/// The albums: the folders of the library storages. Creating an album makes its folder, renaming or moving it moves the folder on the storage (and the paths of
/// everything in it) – into another folder or another album of the same storage, the web and the apps through the one <see cref="MoveAsync"/> –, deleting it moves
/// the folder into the trash folder of the storage (<see cref="MediaFormats.TrashFolder"/>) – nothing is ever deleted for good by MatPhoto. Albums lie in albums
/// by their paths alone (<c>Urlaube/2023 Italien</c> lies in <c>Urlaube</c>); the top of a storage (the album with the path "") is nobody's parent. Seeing needs the
/// role Viewer on the storage, every change Editor.
/// </summary>
public static partial class AlbumService
{
    /// <summary>The field of a failed <see cref="MoveAsync"/>: the folder the album should go into.</summary>
    private const string ParentPart = "parent";

    /// <summary>The field of a failed <see cref="MoveAsync"/>: the name of the album.</summary>
    private const string NamePart = "name";

    /// <summary>The collation of the paths in byte order (see <see cref="Dated"/>).</summary>
    private const string Bytes = "C";

    /// <summary>
    /// The album list. Without a search only the albums that lie in no other album (each card says how many albums are inside it); with one every album that matches,
    /// wherever it lies (a card says which album it lies in). An album without photos is there too (a new one waits for its photos, an emptied one can be filled or
    /// deleted), only the top of a storage without photos of its own is left out. An empty album stands at its own date. The dates and the number of
    /// photos – the card, the order – are those of the album with everything below it; a year matches an album when it or an album below it has a photo of that
    /// year, and the years offered are the years of the photos of the albums with photos (each one lies in an album shown). All in the query: the totals, the years
    /// and the pages count what is shown.
    /// </summary>
    public static async Task<AlbumList> ListAsync(AppDbContext db, long userId, AlbumCriteria criteria, CancellationToken ct = default)
    {
        var grants = (await StorageAccess.ListForPersonAsync(db, userId, ct)).Where(g => g.IsLibrary).ToList();
        var visible = grants.Select(g => g.Id).ToArray();
        var albums = db.Albums.AsNoTracking();

        var shown = albums.Where(a => visible.Contains(a.StorageId) && (a.MediaCount > 0 || a.Path != string.Empty));
        var searching = !string.IsNullOrWhiteSpace(criteria.Search);
        if (!searching)
        {
            // not inside another album: the albums below an album (not below the top of a storage) are found range by range, once, and left out
            var nested = albums.Where(p => visible.Contains(p.StorageId) && p.Path != string.Empty)
                .SelectMany(p => albums.Where(c => c.StorageId == p.StorageId
                    && string.Compare(EF.Functions.Collate(c.Path, Bytes), p.Path + "/") > 0 && string.Compare(EF.Functions.Collate(c.Path, Bytes), p.Path + "0") < 0), (p, c) => (long?)c.Id)
                .Distinct();
            shown = from a in shown
                    join n in nested on (long?)a.Id equals n into inside
                    from n in inside.DefaultIfEmpty()
                    where n == null
                    select a;
        }

        var all = Dated(albums, shown);
        var total = await all.CountAsync(ct);
        var query = all;
        if (searching)
        {
            var like = "%" + criteria.Search!.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(r => EF.Functions.ILike(r.Album.Name, like) || EF.Functions.ILike(r.Album.Path, like) || EF.Functions.ILike(r.Album.Description ?? string.Empty, like));
        }

        if (criteria.StorageId is { } storage)
        {
            query = query.Where(r => r.Album.StorageId == storage);
        }

        var photos = LibraryService.Shown(db, visible);
        if (criteria.Year is { } year)
        {
            // a photo of that year in the album or in one below it (see Dated): "Urlaube" with Rom 2019 and Gardasee 2024 is found under both years, an album of
            // scans from 1962 and photos up to 2024 not under 1975; the first and the last day of an album only narrow down where to look (a year no date has: none)
            var (from, until) = year is >= 1 and <= 9998 ? (new DateTime(year, 1, 1), new DateTime(year + 1, 1, 1)) : (DateTime.MinValue, DateTime.MinValue);
            query = query.Where(r => (r.Count == 0 && r.Album.AlbumDate != null && r.Album.AlbumDate.Value.Year == year) || albums.Any(c => c.StorageId == r.Album.StorageId && c.StartDate != null && c.EndDate != null
                && c.StartDate < until && c.EndDate >= from
                && string.Compare(EF.Functions.Collate(c.Path, Bytes), r.Album.Path) >= 0 && string.Compare(EF.Functions.Collate(c.Path, Bytes), r.Album.Path + "0") < 0
                && (c.Id == r.Album.Id || string.Compare(EF.Functions.Collate(c.Path, Bytes), r.Album.Path + "/") > 0)
                && photos.Any(m => m.AlbumId == c.Id && m.SortDate >= from && m.SortDate < until)));
        }

        query = (criteria.Sort, criteria.Descending) switch
        {
            ("name", false) => query.OrderBy(r => r.Album.Name).ThenBy(r => r.Album.Id),
            ("name", true) => query.OrderByDescending(r => r.Album.Name).ThenBy(r => r.Album.Id),
            ("count", false) => query.OrderBy(r => r.Count).ThenBy(r => r.Album.Name).ThenBy(r => r.Album.Id),
            ("count", true) => query.OrderByDescending(r => r.Count).ThenBy(r => r.Album.Name).ThenBy(r => r.Album.Id),
            ("date", false) => query.OrderBy(r => r.Start ?? (r.Album.AlbumDate == null ? null : r.Album.AlbumDate.Value.ToDateTime(TimeOnly.MinValue))).ThenBy(r => r.Album.Name).ThenBy(r => r.Album.Id),
            _ => query.OrderByDescending(r => r.Start ?? (r.Album.AlbumDate == null ? null : r.Album.AlbumDate.Value.ToDateTime(TimeOnly.MinValue))).ThenByDescending(r => r.Album.Name).ThenBy(r => r.Album.Id),
        };

        var matching = await query.CountAsync(ct);
        var names = grants.ToDictionary(g => g.Id, g => g.Name);
        var page = await CardsAsync(db, query.Skip(Math.Max(0, criteria.Page - 1) * criteria.PageSize).Take(criteria.PageSize), names, searching, ct);

        // every year of a photo of an album with photos: each such album is shown or lies in one shown, so every year offered finds something. Its first and its
        // last day are years of its photos; the years between them only where it has photos (an album of scans from 1962 to 2024 offers neither 1975 nor 1999),
        // looked up only for the albums that span more than two years
        var dated = albums.Where(a => visible.Contains(a.StorageId) && a.MediaCount > 0 && a.StartDate != null && a.EndDate != null);
        var spans = await dated.Select(a => new { From = a.StartDate!.Value.Year, To = a.EndDate!.Value.Year }).Distinct().ToListAsync(ct);
        var between = spans.Any(s => s.To - s.From > 1)
            ? await photos.Where(m => dated.Any(a => a.Id == m.AlbumId && a.EndDate!.Value.Year - a.StartDate!.Value.Year > 1)).Select(m => m.SortDate.Year).Distinct().ToListAsync(ct)
            : [];
        var years = spans.SelectMany(s => new[] { s.From, s.To }).Concat(between).Distinct().OrderDescending().ToList();
        return new AlbumList(page, total, matching, grants.Select(g => (g.Id, g.Name)).ToList(), years);
    }

    public static async Task<AlbumDetail?> GetAsync(AppDbContext db, long userId, long id, CancellationToken ct = default)
    {
        var album = await db.Albums.AsNoTracking().Include(a => a.Storage).FirstOrDefaultAsync(a => a.Id == id, ct);
        if (album?.Storage is null)
        {
            return null;
        }

        var role = await StorageAccess.RoleAsync(db, userId, album.Storage, ct);
        if (role == AccessRole.None || !album.Storage.IsLibrary)
        {
            return null;
        }

        return new AlbumDetail(album.Id, album.Name, album.Title, album.AlbumDate, album.Description, album.Path, album.StorageId, album.Storage.Name, album.MediaCount, album.Bytes,
            album.StartDate, album.EndDate, album.CoverMediaId, role >= AccessRole.Editor, album.Storage.IsReadOnly);
    }

    /// <summary>
    /// The page of an album: the albums of the same storage it lies in (the crumbs, the outermost first; never the top of the storage) and the albums directly
    /// inside it (below its folder with no album between; empty ones too, oldest first). The top of a storage has neither. Null when the person may not see it.
    /// </summary>
    public static async Task<AlbumPage?> PageAsync(AppDbContext db, long userId, long id, CancellationToken ct = default)
    {
        if (await GetAsync(db, userId, id, ct) is not { } album)
        {
            return null;
        }

        if (album.Path.Length == 0)
        {
            return new AlbumPage(album, [], []);
        }

        var above = Above(album.Path).ToList();
        var albums = db.Albums.AsNoTracking();
        var parents = above.Count == 0
            ? []
            : await albums.Where(a => a.StorageId == album.StorageId && above.Contains(a.Path)).OrderBy(a => a.Path.Length)
                .Select(a => new AlbumLink(a.Id, a.Title == string.Empty ? a.Name : a.Title)).ToListAsync(ct);

        // below it (see Dated), with no album between
        var (from, to) = (album.Path + "/", album.Path + "0");
        var children = albums.Where(c => c.StorageId == album.StorageId
            && string.Compare(EF.Functions.Collate(c.Path, Bytes), from) > 0 && string.Compare(EF.Functions.Collate(c.Path, Bytes), to) < 0
            && !albums.Any(b => b.StorageId == album.StorageId
                && string.Compare(EF.Functions.Collate(b.Path, Bytes), from) > 0 && string.Compare(EF.Functions.Collate(b.Path, Bytes), to) < 0
                && string.Compare(EF.Functions.Collate(c.Path, Bytes), b.Path + "/") > 0 && string.Compare(EF.Functions.Collate(c.Path, Bytes), b.Path + "0") < 0));
        var cards = await CardsAsync(db, Dated(albums, children).OrderBy(r => r.Start).ThenBy(r => r.Album.Name).ThenBy(r => r.Album.Id),
            new Dictionary<long, string> { [album.StorageId] = album.StorageName }, withParent: false, ct);

        // its own photos as the grid shows them, not by its count (a scan writes the counts at its end: photos copied into the folder show while it reads them)
        var own = cards.Count == 0 || await LibraryService.Shown(db, [album.StorageId]).AnyAsync(m => m.AlbumId == album.Id, ct);
        return new AlbumPage(album, parents, cards, own);
    }

    /// <summary>
    /// Whether albums lie in an album a person sees (a link to it shows its own photos only, not theirs: the page of a new link says so). False when the person
    /// may not see it.
    /// </summary>
    public static async Task<bool> HasAlbumsInsideAsync(AppDbContext db, long userId, long id, CancellationToken ct = default)
    {
        var visible = await StorageAccess.VisibleIdsAsync(db, userId, ct);
        var albums = db.Albums.AsNoTracking();
        return await albums.Where(a => a.Id == id && a.Path != string.Empty && visible.Contains(a.StorageId))
            .AnyAsync(a => albums.Any(c => c.StorageId == a.StorageId
                && string.Compare(EF.Functions.Collate(c.Path, Bytes), a.Path + "/") > 0 && string.Compare(EF.Functions.Collate(c.Path, Bytes), a.Path + "0") < 0), ct);
    }

    /// <summary>
    /// The folders of a library storage an album can be put into (the suggestions of the field "lies in"): every album and every folder above one, sorted, without
    /// <paramref name="except"/> (the album being changed) and everything below it. The top of the storage is the empty folder and not in the list. Empty when the
    /// person may not see the storage.
    /// </summary>
    public static async Task<IReadOnlyList<string>> FoldersAsync(AppDbContext db, long userId, long storageId, string? except = null, CancellationToken ct = default)
    {
        if (await StorageAccess.FindAsync(db, userId, storageId, ct: ct) is not { Storage.IsLibrary: true })
        {
            return [];
        }

        var paths = await db.Albums.AsNoTracking().Where(a => a.StorageId == storageId && a.Path != string.Empty).Select(a => a.Path).ToListAsync(ct);
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            for (var folder = path; folder.Length > 0 && folders.Add(folder); folder = AlbumNames.ParentOf(folder))
            {
            }
        }

        return folders.Where(f => except is not { Length: > 0 } || (f != except && !f.StartsWith(except + "/", StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>The storages a person may make albums in (Editor of a library storage that is not read-only).</summary>
    public static async Task<IReadOnlyList<StorageGrant>> TargetsAsync(AppDbContext db, long userId, CancellationToken ct = default)
        => (await StorageAccess.ListForPersonAsync(db, userId, ct)).Where(g => g.IsLibrary && g.Role >= AccessRole.Editor && !g.IsReadOnly).ToList();

    /// <summary>
    /// Makes a new album: the folder <c>&lt;parent&gt;/&lt;date title&gt;</c> on the storage, and its record. The folder it lies in is one of the storage as it
    /// is spelt there, or a new one (<see cref="FolderAsync"/>); neither it nor the name is one a scan skips.
    /// </summary>
    public static async Task<(long? Id, List<FieldError> Errors)> CreateAsync(AppDbContext db, StorageConnections connections, LibraryOptions options, long userId, AlbumInput input, CancellationToken ct = default)
    {
        var found = await StorageAccess.FindAsync(db, userId, input.StorageId, AccessRole.Editor, ct);
        if (found is not { Storage.IsLibrary: true } || found.Value.Storage.IsReadOnly)
        {
            return (null, [new FieldError(nameof(AlbumInput.StorageId), Text.T("Albums.Error.Storage"))]);
        }

        var excluded = MediaFormats.ParseExcluded(found.Value.Storage.ExcludeFolders);
        var name = AlbumNames.Compose(input.Date, input.Title, options.AlbumDateFormat);
        var errors = Validate(name, input.Description);
        if (name.Length > 0 && !IsFolderName(name, excluded))
        {
            // a name a scan skips (".name", "@eaDir", one the storage excludes): the album would be gone after the next scan
            errors.Add(new FieldError(nameof(AlbumInput.Title), Text.T("Albums.Error.Folder")));
        }

        var provider = connections.Create(found.Value.Storage);
        string? parent = null;
        try
        {
            var named = await FolderAsync(provider, excluded, input.ParentFolder ?? string.Empty, ct);
            parent = named?.Path;
            if (named is null)
            {
                errors.Add(new FieldError(nameof(AlbumInput.ParentFolder), Text.T("Albums.Error.Folder")));
            }
            else if (named.GoneSince(input.ParentOffered) is { } gone)
            {
                // a folder the page offered that is not there now, or one the look saw go: a move or a trash took it away since – not made again at its old place
                errors.Add(new FieldError(nameof(AlbumInput.ParentFolder), Text.T("Albums.Error.FolderGone", gone)));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errors.Add(new FieldError(nameof(AlbumInput.ParentFolder), StorageErrors.Message(ex)));
        }

        if (errors.Count > 0)
        {
            return (null, errors);
        }

        var path = parent!.Length == 0 ? name : $"{parent}/{name}";
        if (ImportFolders.Holds(found.Value.Storage, path))
        {
            // the import folder of the library is never scanned: the album would never be seen
            return (null, [new FieldError(nameof(AlbumInput.ParentFolder), Text.T("Albums.Error.Inbox"))]);
        }

        if (await db.Albums.AnyAsync(a => a.StorageId == input.StorageId && a.Path == path, ct))
        {
            return (null, [new FieldError(nameof(AlbumInput.Title), Text.T("Albums.Error.Exists"))]);
        }

        using var change = await LibraryChanges.BeginAsync(db, input.StorageId, ct);
        try
        {
            // again now that the storage is held: a move to that path or a scan that recorded its folder may have ended while this waited – a second record of
            // one path would stop every scan of the storage, and trashing it would take the folder of the other
            if (await db.Albums.AnyAsync(a => a.StorageId == input.StorageId && a.Path == path, ct))
            {
                return (null, [new FieldError(nameof(AlbumInput.Title), Text.T("Albums.Error.Exists"))]);
            }

            // a folder of that name under another spelling ("Fest" for "fest" on an SMB share) IS that folder: a record of the new name would be a second album
            // of it, and trashing that empty one would take the folder with every photo in it
            if (await OtherSpellingAsync(provider, path, ct) is not null)
            {
                return (null, [new FieldError(nameof(AlbumInput.Title), Text.T("Albums.Error.Exists"))]);
            }

            // the folders above it too (a new folder it lies in): not every protocol makes them. Only its record is new – a folder that was there keeps its files
            // for the scan (an album made of a folder of the NAS)
            change.TouchAlbum(path);
            await StorageFolders.EnsureAsync(provider, path, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, [new FieldError(nameof(AlbumInput.Title), StorageErrors.Message(ex))]);
        }

        var (date, title) = AlbumNames.Parse(name);
        var album = db.Albums.Add(new Album
        {
            StorageId = input.StorageId, Path = path, Name = name, Title = title, AlbumDate = date, Description = Clean(input.Description),
        }).Entity;
        ActivityLog.Add(db, userId, "album", name, "create", storageId: input.StorageId);
        await db.SaveChangesAsync(CancellationToken.None);
        return (album.Id, []);
    }

    /// <summary>
    /// Changes an album: a new name and/or another folder it lies in (<see cref="AlbumInput.ParentFolder"/>: a folder or an album of the same storage, missing
    /// folders are made) move its folder in one step (<see cref="MoveAsync"/>); the description and the cover are only MatPhoto's. The folder it lies in now – null,
    /// or exactly as the edit page showed it, whatever its name (a scan takes names MatPhoto would not give: two spaces, a colon of a Linux share, a space at the
    /// end) – keeps it there unchecked; only another one is checked and moves it – not when the page showed the album elsewhere than it lies now
    /// (<see cref="AlbumInput.ParentShown"/>: an album it lies in moved since the page was made; the person chooses again), and never into a folder the page
    /// offered that is not there now (<see cref="AlbumInput.ParentOffered"/>: a move or a trash took it away since). The top of a storage keeps its name and its place.
    /// </summary>
    public static async Task<(bool Found, List<FieldError> Errors)> SaveAsync(AppDbContext db, StorageConnections connections, LibraryOptions options, long userId, long id, AlbumInput input,
        CancellationToken ct = default)
    {
        // with the albums it lies in, in one look: a move of one of them meanwhile takes a folder named in it along (MoveAsync)
        var (album, above) = await LookAsync(db, () => db.Albums.Include(a => a.Storage).FirstOrDefaultAsync(a => a.Id == id, ct), a => a, ct);
        if (album?.Storage is null || await StorageAccess.RoleAsync(db, userId, album.Storage, ct) < AccessRole.Editor)
        {
            return (false, []);
        }

        var root = album.Path.Length == 0;
        var name = root ? album.Name : AlbumNames.NameFor(AlbumNames.FolderName(album.Path), album.AlbumDate, album.Title, input.Date, input.Title, options.AlbumDateFormat);
        var errors = Validate(name, input.Description);
        if (input.CoverId is { } cover && !await db.Media.AnyAsync(m => m.Id == cover && m.AlbumId == id, ct))
        {
            errors.Add(new FieldError(nameof(AlbumInput.CoverId), Text.T("Albums.Error.Cover")));
        }

        if (root && input.ParentFolder is { } given && !given.Replace('\\', '/').Split('/').All(string.IsNullOrWhiteSpace))
        {
            errors.Add(new FieldError(nameof(AlbumInput.ParentFolder), Text.T("Albums.Error.RootMove")));
        }

        // another folder chosen on a page that showed the album elsewhere than it lies now: an album it lies in moved since the page was made, and the folder
        // chosen there may be one that move took along (Urlaube/Tag 4 beside Urlaube/Tag 3 is Reisen/Urlaube/Tag 4 now) – made again at its old place, the album
        // would leave the album it lay in for an empty copy of it. Not guessed: the person chooses again, on the page as it is now
        var lies = AlbumNames.ParentOf(album.Path);
        if (!root && input.ParentFolder is { } chosen && input.ParentShown is { } shown && !string.Equals(shown, lies, StringComparison.Ordinal)
            && !string.Equals(chosen, lies, StringComparison.Ordinal))
        {
            errors.Add(new FieldError(nameof(AlbumInput.ParentFolder), lies.Length == 0 ? Text.T("Albums.Error.MovedSinceTop") : Text.T("Albums.Error.MovedSince", lies)));
        }

        if (errors.Count > 0)
        {
            return (true, errors);
        }

        // saved with the move, if there is one (in one step with the paths: a person who leaves the page meanwhile loses nothing of it)
        album.Description = Clean(input.Description);
        album.CoverMediaId = input.CoverId;
        album.UpdateState = SoftEntity.Updated;
        if (!root)
        {
            // the folder it lies in now, as the page showed it, keeps it there unchecked (MoveAsync)
            var moved = await MoveAsync(db, connections, userId, album, above, album.Storage, input.ParentFolder, name, placeField: true,
                offered: input.ParentOffered, ct);
            if (!moved.Ok)
            {
                // nothing of the form stays to be saved by anything else later
                if (db.Entry(album) is { State: EntityState.Modified } entry)
                {
                    entry.CurrentValues.SetValues(entry.OriginalValues);
                    entry.State = EntityState.Unchanged;
                }

                if (moved.Status == ChangeStatus.NotFound)
                {
                    return (false, []); // trashed while the save waited for the storage
                }

                return (true, [new FieldError(moved.Field == ParentPart ? nameof(AlbumInput.ParentFolder) : nameof(AlbumInput.Title), moved.Message ?? Text.T("Albums.Error.Folder"))]);
            }
        }

        await db.SaveChangesAsync(ct);
        return (true, []);
    }

    /// <summary>
    /// Moves the folder of the album into the trash folder of its storage and removes the album (and the albums below it) from the library. Every record it
    /// deletes notes the album the album trashed lay in (<see cref="Album.TrashedInId"/>): a move of that album takes them along, a move of another one that
    /// comes to its place later leaves them where they were (<see cref="MovePathsAsync"/>).
    /// </summary>
    public static async Task<Outcome<string>> DeleteAsync(AppDbContext db, StorageConnections connections, long userId, long id, CancellationToken ct = default)
    {
        var album = await db.Albums.AsNoTracking().Include(a => a.Storage).FirstOrDefaultAsync(a => a.Id == id, ct);
        if (album?.Storage is null || await StorageAccess.RoleAsync(db, userId, album.Storage, ct) < AccessRole.Editor)
        {
            return Outcome<string>.Denied();
        }

        if (album.Path.Length == 0)
        {
            return Outcome<string>.Fail(Text.T("Albums.Error.Root"));
        }

        var provider = connections.Create(album.Storage);
        var storageId = album.StorageId;
        using var change = await LibraryChanges.BeginAsync(db, storageId, ct);

        // the album as it is now that the storage is held: a move of an album it lies in that held it before took its folder elsewhere – read before, the trash
        // would look for the folder where it was and fail "not found" while the album is there; trashed meanwhile, it is gone already
        if (await db.Albums.AsNoTracking().Where(a => a.Id == id).Select(a => new { a.Path, a.Name }).FirstOrDefaultAsync(ct) is not { } now)
        {
            return Outcome<string>.Denied();
        }

        var (path, name) = (now.Path, now.Name);

        // its moment names its folder in the trash folder and is the time of the records it deletes: a photo put back brings back these, no other (TrashService)
        var at = TrashService.Moment();
        var target = $"{MediaFormats.TrashFolder}/{TrashService.Stamp(at)} {AlbumNames.FolderName(path)}";
        try
        {
            // the folder as the record says: on an SMB share the record of a "fest" would trash the folder "Fest" – another album, whose photos no trash item records
            if (await OtherSpellingAsync(provider, path, ct) is { } spelt)
            {
                return Outcome<string>.Fail(Text.T("Albums.Error.Spelling", spelt));
            }

            change.Touch(path);
            await provider.MoveAsync(path, target, overwrite: false, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Outcome<string>.Fail(StorageErrors.Message(ex));
        }

        // the records follow in one step, whoever stops waiting (see MoveAsync)
        var below = path + "/";
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);

            // every photo of it can be put back on its own
            var inside = await db.Media.AsNoTracking().Where(m => m.StorageId == storageId && (m.AlbumId == id || m.Path.StartsWith(below))).ToListAsync(CancellationToken.None);
            foreach (var m in inside)
            {
                TrashService.Record(db, m, target + m.Path[path.Length..], m.SidecarSize is not null);
            }

            // the album it lies in: the nearest one above it (the top of the storage never moves)
            var above = new List<string>();
            for (var folder = AlbumNames.ParentOf(path); folder.Length > 0; folder = AlbumNames.ParentOf(folder))
            {
                above.Add(folder);
            }

            var trashedIn = (await db.Albums.AsNoTracking().Where(a => a.StorageId == storageId && above.Contains(a.Path))
                .Select(a => new { a.Id, a.Path }).ToListAsync(CancellationToken.None)).MaxBy(a => a.Path.Length)?.Id;
            await db.Media.Where(m => m.StorageId == storageId && (m.AlbumId == id || m.Path.StartsWith(below)))
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.UpdateState, SoftEntity.Deleted).SetProperty(m => m.UpdateDate, at), CancellationToken.None);
            await db.Albums.Where(a => a.StorageId == storageId && (a.Id == id || a.Path.StartsWith(below)))
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.UpdateState, SoftEntity.Deleted).SetProperty(a => a.UpdateDate, at).SetProperty(a => a.TrashedInId, trashedIn),
                    CancellationToken.None);
            ActivityLog.Add(db, userId, "album", name, "trash", storageId: storageId, albumId: id);
            await db.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            db.ChangeTracker.Clear();
            await MoveBackAsync(provider, target, path, []);
            StorageErrors.Write(log => log.LogWarning(ex, "The records of the album {Path} could not be trashed: its folder is put back.", path));
            return Outcome<string>.Fail(Text.T("Albums.Error.NotSaved"));
        }

        return Outcome<string>.Success(name);
    }

    /// <summary>
    /// An album path as an app sends it (<c>2024/2024.07.14 Sommer am See</c>), checked: relative, every part a name a file system takes and not too long for one
    /// (<see cref="ShortEnough"/>: a date and a title of 110 characters make 121, and the apps list such an album), no folder a scan skips (hidden, the
    /// trash, the NAS's own and – for a path something goes into – <paramref name="excluded"/>, those the storage excludes, <see cref="MediaFormats.ParseExcluded"/>).
    /// Null when it is none of that: the request is wrong (400), the storage is never asked.
    /// </summary>
    public static string? CleanPath(string? path, IReadOnlySet<string>? excluded = null)
    {
        var normalized = PathGuard.Normalize((path ?? string.Empty).Trim());
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.All(p => AlbumNames.Clean(p, AlbumNames.MaxFileName) == p && ShortEnough(p) && MediaFormats.IsScanned(p, excluded)) && normalized.Length <= 1000
            ? string.Join('/', parts)
            : null;
    }

    /// <summary>
    /// The folder an app names, where it may be one that is there: as <see cref="CleanPath"/> takes it, else as it stands when the library has it. A scan makes an
    /// album of every folder with photos, also of one MatPhoto would never name so (<c>Urlaub 24.12.</c> with its dot, two spaces, a colon on a Linux share); the
    /// apps list it and send that very name back. The part of the path that is there – an album, or a folder albums lie in – is taken as the records spell it, what
    /// comes after it is new and must be a name every file system takes. Never a folder a scan skips. Null when it is none of that.
    /// </summary>
    public static async Task<string?> ResolvePathAsync(AppDbContext db, long storageId, string? path, IReadOnlySet<string>? excluded = null, CancellationToken ct = default)
    {
        var clean = CleanPath(path, excluded);
        var given = PathGuard.Normalize(path);
        if (given == clean || given.Length is 0 or > 1000 || !PathGuard.IsSafe(given))
        {
            return clean;
        }

        var parts = given.Split('/');
        if (!parts.All(p => MediaFormats.IsScanned(p, excluded)))
        {
            return clean;
        }

        for (var there = parts.Length; there > 0; there--)
        {
            var folder = string.Join('/', parts[..there]);
            var below = folder + "/";
            if (await db.Albums.AnyAsync(a => a.StorageId == storageId && (a.Path == folder || a.Path.StartsWith(below)), ct))
            {
                return parts[there..].All(p => AlbumNames.Clean(p, AlbumNames.MaxFileName) == p && ShortEnough(p)) ? given : clean;
            }
        }

        return clean;
    }

    /// <summary>
    /// Whether a part of a path of the apps is short enough: at most 255 bytes in UTF-8 – what every file system takes (ext4, ZFS and Btrfs count bytes, NTFS,
    /// SMB and APFS 255 characters), as a date and a title of 110 characters make it –, or at most 120 characters of any letters, as the apps' paths have always
    /// been taken (a storage that counts characters takes them; the album of such a name stays reachable by its path). Longer, it is refused (400) as it always
    /// was – never handed to a storage, which would answer with an error of its own (500).
    /// </summary>
    private static bool ShortEnough(string part) => part.Length <= 120 || Encoding.UTF8.GetByteCount(part) <= AlbumNames.MaxFileName;

    /// <summary>
    /// Whether a new name of an album (a date and a title, <see cref="AlbumNames.Compose"/>) is a folder a scan enters: a name a file system takes – of any length a
    /// date and a title make, up to <see cref="AlbumNames.MaxFileName"/> characters, the most any file system takes (a name of more than 255 bytes, which ext4
    /// refuses and NTFS takes, is the storage's to refuse, as before; the apps' paths are held to <see cref="CleanPath"/> first) –, not hidden, not the NAS's
    /// own, not one the storage excludes (<paramref name="excluded"/>): else the album would be gone after the next scan.
    /// </summary>
    private static bool IsFolderName(string name, IReadOnlySet<string> excluded) => AlbumNames.Clean(name, AlbumNames.MaxFileName) == name && MediaFormats.IsScanned(name, excluded);

    /// <summary>
    /// The folder an album goes into as a person named it (the field "Liegt in", the folder of a new album; empty or <c>/</c>: the top), part by part: the folder
    /// of the storage that is there – by its exact name, else by its name whatever the case and the Unicode form (on an SMB share or a Windows folder
    /// <c>urlaube</c> IS <c>Urlaube</c>; a Mac writes <c>ü</c> as <c>u</c> and a dot above, a keyboard as one letter; and the records must say what a scan lists,
    /// <see cref="SameName"/>) – as it is spelt there, also with a name MatPhoto would not give (a scan made it), or a new folder with a name every file system
    /// takes (<see cref="AlbumNames.Clean"/>; spaces around a typed part go). Never one a scan skips – hidden, the NAS's own, the trash, <paramref name="excluded"/>
    /// (the storage's): the album and its photos would be gone after the next scan. A folder the look one level above found and that is gone when it is looked
    /// into is not there, and the rest is as named (a move that holds the storage took it away meanwhile: the move follows where it went, or refuses it,
    /// <see cref="MoveOnceAsync"/>; <see cref="FolderNamed.Gone"/>). Null when it is none of that; the storage failing throws.
    /// </summary>
    private static async Task<FolderNamed?> FolderAsync(IStorageProvider provider, IReadOnlySet<string> excluded, string given, CancellationToken ct)
    {
        var folder = string.Empty;
        var there = 0;
        var looking = true;
        string? gone = null;
        foreach (var typed in given.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = typed.Trim();
            string? part = null;
            if (looking)
            {
                if (await FoldersInAsync(provider, folder, ct) is { } names)
                {
                    part = names.FirstOrDefault(n => n == typed) ?? names.FirstOrDefault(n => n == trimmed)
                        ?? names.Where(n => SameName(n, trimmed)).Order(StringComparer.Ordinal).FirstOrDefault();
                }
                else
                {
                    (looking, gone) = (false, folder);
                }
            }

            if (part is not null)
            {
                there++;
            }
            else
            {
                if (trimmed.Length == 0)
                {
                    continue; // "a/ /b" is a/b
                }

                looking = false;
                part = AlbumNames.Clean(trimmed) == trimmed ? trimmed : null;
            }

            if (part is null || !MediaFormats.IsScanned(part, excluded))
            {
                return null;
            }

            folder = folder.Length == 0 ? part : $"{folder}/{part}";
        }

        return folder.Length <= 1000 ? new FolderNamed(folder, there, gone) : null;
    }

    /// <summary>
    /// The names of the folders in <paramref name="folder"/> as <see cref="FolderAsync"/> looks for a part in it; null when a folder below the top is gone – the look
    /// one level above found it a moment ago, and on a remote storage every level is a round trip in which a move that holds the storage takes it away. The top
    /// of the storage gone, the storage fails.
    /// </summary>
    private static async Task<List<string>?> FoldersInAsync(IStorageProvider provider, string folder, CancellationToken ct)
    {
        try
        {
            return (await provider.ListAsync(folder, ct)).Where(e => e.IsFolder).Select(e => e.Name).ToList();
        }
        catch (StorageException ex) when (ex.Code == StorageError.NotFound && folder.Length > 0)
        {
            return null;
        }
    }

    /// <summary>
    /// A folder an album goes into as <see cref="FolderAsync"/> found it: its path, whose first <see cref="There"/> parts are on the storage as it spells them
    /// and whose other parts are as they were named – new folders, or folders a move took away while the request looked them up. <see cref="Gone"/>: the folder
    /// the look found one level above and that was gone when it looked into it (a move or a trash took it away meanwhile); never made again at its old place.
    /// </summary>
    private sealed record FolderNamed(string Path, int There, string? Gone = null)
    {
        /// <summary>The first folder of the path that is not on the storage; null when all of it is there.</summary>
        public string? Missing => There < Depth(Path) ? string.Join('/', Path.Split('/').Take(There + 1)) : null;

        /// <summary>
        /// The folder that is gone since it was seen, so the path is refused rather than made: the one the look saw go, or – when the page offered the folder
        /// (<paramref name="offered"/>: it was there when the page was made) – the first one that is not there.
        /// </summary>
        public string? GoneSince(bool offered) => Gone ?? (offered ? Missing : null);
    }

    /// <summary>The number of parts of a path of a storage ("" – the top – has none).</summary>
    private static int Depth(string path) => path.Length == 0 ? 0 : path.Count(c => c == '/') + 1;

    /// <summary>
    /// Two names a storage may take for one folder: the same but for the case (SMB, Windows) or the Unicode form (<c>ü</c> as one letter or as <c>u</c> with the
    /// dots above it, as a Mac writes it: one look on the screen, two names on a disk that keeps the bytes).
    /// </summary>
    private static bool SameName(string a, string b) => string.Equals(Composed(a), Composed(b), StringComparison.OrdinalIgnoreCase);

    private static string Composed(string name)
    {
        try
        {
            return name.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return name; // not valid UTF-16: compared as it is
        }
    }

    /// <summary>
    /// The path as the storage spells it when the storage has it, or a folder above it, under another spelling and not as the path says (<see cref="SameName"/>:
    /// on an SMB share or a Windows folder <c>2023/fest</c> IS the folder <c>2023/Fest</c>, so a record of the one would make, move or trash the other – the
    /// records must say what a scan lists): looked up part by part in the folder above it, up to the first part that is not there. Null when it is spelt so or not there.
    /// </summary>
    private static async Task<string?> OtherSpellingAsync(IStorageProvider provider, string path, CancellationToken ct)
    {
        var folder = string.Empty;
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var names = (await provider.ListAsync(folder, ct)).Select(e => e.Name).ToList();
            var name = names.Contains(part, StringComparer.Ordinal) ? part : names.Where(n => SameName(n, part)).Order(StringComparer.Ordinal).FirstOrDefault();
            if (name is null)
            {
                return null;
            }

            folder = folder.Length == 0 ? name : $"{folder}/{name}";
            if (!string.Equals(name, part, StringComparison.Ordinal))
            {
                return folder;
            }
        }

        return null;
    }

    /// <summary>The record of the album of a folder: the one there is, one deleted before (it comes back), or a new one.</summary>
    internal static async Task<Album> EnsureRecordAsync(AppDbContext db, long storageId, string folder, CancellationToken ct)
    {
        var album = await db.Albums.IgnoreQueryFilters().Where(a => a.StorageId == storageId && a.Path == folder)
            .OrderBy(a => a.UpdateState == SoftEntity.Deleted).ThenByDescending(a => a.Id).FirstOrDefaultAsync(ct);
        if (album is null)
        {
            var name = folder.Length == 0
                ? await db.Storages.Where(s => s.Id == storageId).Select(s => s.Name).FirstAsync(ct)
                : AlbumNames.FolderName(folder);
            var (date, title) = AlbumNames.Parse(name);
            album = db.Albums.Add(new Album { StorageId = storageId, Path = folder, Name = name, Title = title, AlbumDate = date }).Entity;
        }
        else if (album.UpdateState == SoftEntity.Deleted)
        {
            album.UpdateState = SoftEntity.Updated;
        }

        await db.SaveChangesAsync(ct);
        return album;
    }

    /// <summary>The album of a folder of a library (for the app API, which names albums by their path); null when there is none or the person may not see it.</summary>
    public static async Task<(Album Album, AccessRole Role)?> FindByPathAsync(AppDbContext db, long userId, long storageId, string? path, CancellationToken ct = default)
    {
        if (await StorageAccess.FindAsync(db, userId, storageId, ct: ct) is not { Storage.IsLibrary: true } found
            || await ResolvePathAsync(db, storageId, path, ct: ct) is not { } folder)
        {
            return null;
        }

        var album = await db.Albums.FirstOrDefaultAsync(a => a.StorageId == storageId && a.Path == folder, ct);
        return album is null ? null : (album, found.Role);
    }

    /// <summary>Makes an album by its path (its folder and the folders above it); Conflict when it exists.</summary>
    public static async Task<LibraryChange<Album>> CreateAtAsync(AppDbContext db, StorageConnections connections, long userId, long storageId, string? path, CancellationToken ct = default)
    {
        var found = await StorageAccess.FindAsync(db, userId, storageId, ct: ct);
        if (found is not { Storage.IsLibrary: true })
        {
            return LibraryChange<Album>.Fail(ChangeStatus.NotFound);
        }

        if (found.Value.Role < AccessRole.Editor)
        {
            return LibraryChange<Album>.Fail(ChangeStatus.Forbidden, Text.T("Marks.Error.ReadOnly"));
        }

        if (await ResolvePathAsync(db, storageId, path, MediaFormats.ParseExcluded(found.Value.Storage.ExcludeFolders), ct) is not { Length: > 0 } folder || ImportFolders.Holds(found.Value.Storage, folder))
        {
            return LibraryChange<Album>.Fail(ChangeStatus.Invalid, Text.T("Albums.Error.Folder"), "path");
        }

        if (await db.Albums.AnyAsync(a => a.StorageId == storageId && a.Path == folder, ct))
        {
            return LibraryChange<Album>.Fail(ChangeStatus.Conflict, Text.T("Albums.Error.Exists"), "path");
        }

        var provider = connections.Create(found.Value.Storage);
        using var change = await LibraryChanges.BeginAsync(db, storageId, ct);
        try
        {
            // again now that the storage is held: a rename to that path or a scan that recorded its folder may have ended while this waited – the album there is
            // another one, not one this made (see CreateAsync)
            if (await db.Albums.AnyAsync(a => a.StorageId == storageId && a.Path == folder, ct))
            {
                return LibraryChange<Album>.Fail(ChangeStatus.Conflict, Text.T("Albums.Error.Exists"), "path");
            }

            // a folder of that path under another spelling IS that folder on an SMB share (see CreateAsync)
            if (await OtherSpellingAsync(provider, folder, ct) is not null)
            {
                return LibraryChange<Album>.Fail(ChangeStatus.Conflict, Text.T("Albums.Error.Exists"), "path");
            }

            change.TouchAlbum(folder); // only its record is new (see CreateAsync)
            await StorageFolders.EnsureAsync(provider, folder, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return LibraryChange<Album>.Fail(ChangeStatus.Failed, StorageErrors.Message(ex), "path");
        }

        var album = await EnsureRecordAsync(db, storageId, folder, CancellationToken.None);
        ActivityLog.Add(db, userId, "album", album.Name, "create", storageId: storageId, albumId: album.Id);
        await db.SaveChangesAsync(CancellationToken.None);
        return LibraryChange<Album>.Success(album);
    }

    /// <summary>Renames an album or moves it to another place of the library (its folder with everything in it, <see cref="MoveAsync"/>); its photos keep their ids.</summary>
    public static async Task<LibraryChange<Album>> RenameAtAsync(AppDbContext db, StorageConnections connections, long userId, long storageId, string? path, string? newPath,
        CancellationToken ct = default)
    {
        // with the albums it lies in, in one look: a move of one of them meanwhile takes a folder named in it along (MoveAsync)
        if (await LookAsync(db, () => FindByPathAsync(db, userId, storageId, path, ct), f => f?.Album, ct) is not ({ } found, var above))
        {
            return LibraryChange<Album>.Fail(ChangeStatus.NotFound);
        }

        if (found.Role < AccessRole.Editor)
        {
            return LibraryChange<Album>.Fail(ChangeStatus.Forbidden, Text.T("Marks.Error.ReadOnly"));
        }

        if (found.Album.Path.Length == 0)
        {
            return LibraryChange<Album>.Fail(ChangeStatus.Invalid, Text.T("Albums.Error.RootMove"), "path");
        }

        if (await ResolvePathAsync(db, storageId, newPath, ct: ct) is not { Length: > 0 } target)
        {
            return LibraryChange<Album>.Fail(ChangeStatus.Invalid, Text.T("Albums.Error.Folder"), "newPath");
        }

        var storage = await db.Storages.AsNoTracking().FirstAsync(s => s.Id == storageId, ct);
        var moved = await MoveAsync(db, connections, userId, found.Album, above, storage, AlbumNames.ParentOf(target), AlbumNames.FolderName(target), placeField: false,
            offered: false, ct);
        return moved.Ok ? moved : moved with { Field = "newPath" };
    }

    /// <summary>Moves an album with its photos into the trash of its storage (each photo can be put back).</summary>
    public static async Task<LibraryChange<string>> TrashAtAsync(AppDbContext db, StorageConnections connections, long userId, long storageId, string? path, CancellationToken ct = default)
    {
        if (await FindByPathAsync(db, userId, storageId, path, ct) is not { } found)
        {
            return LibraryChange<string>.Fail(ChangeStatus.NotFound);
        }

        if (found.Role < AccessRole.Editor)
        {
            return LibraryChange<string>.Fail(ChangeStatus.Forbidden, Text.T("Marks.Error.ReadOnly"));
        }

        var outcome = await DeleteAsync(db, connections, userId, found.Album.Id, ct);
        return outcome.Ok ? LibraryChange<string>.Success(outcome.Value!)
            : outcome.NotAllowed ? LibraryChange<string>.Fail(ChangeStatus.NotFound)
            : LibraryChange<string>.Fail(found.Album.Path.Length == 0 ? ChangeStatus.Invalid : ChangeStatus.Failed, outcome.Error, "path");
    }

    /// <summary>
    /// The paths of everything below the folder of the album <paramref name="albumId"/> that moved (<c>old/…</c> becomes <c>new/…</c>): the albums and the
    /// photos, and what the trash holds of this album – the places its trash items go back to and the records of the albums trashed in it –, so a photo put back
    /// from the trash comes back into its album where it is now, an album trashed in it with its record (<see cref="TrashService"/>), not into a new album at
    /// the old place. Only what the trash took from this album and the albums in it: a trash item goes with the album its photo lay in (the record of the photo
    /// keeps it), a deleted record of an album below only when the album it lay in when its trash took it (<see cref="Album.TrashedInId"/>) is this one or
    /// one that goes along – what it trashed while it lay elsewhere came with it and goes on with it; what lay there before it came (the trash of an old album
    /// of this place, also an album trashed on its own in that one before) and every record deleted otherwise stay where they were, and put back they bring
    /// back the old records there. Dates cannot tell the two apart: an album trashed in this one while it lay elsewhere and one trashed in the old album of
    /// this place before it came may carry the same. PostgreSQL cuts the old folder off by characters (code points), .NET counts a <c>🎉</c> twice (two UTF-16
    /// units): the cut is counted as PostgreSQL counts.
    /// </summary>
    internal static async Task MovePathsAsync(AppDbContext db, long storageId, long albumId, string from, string to, CancellationToken ct)
    {
        var below = from + "/";
        var cut = from.EnumerateRunes().Count();
        await db.Media.Where(m => m.StorageId == storageId && m.Path.StartsWith(below))
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.Path, m => to + m.Path.Substring(cut)), ct);

        // the albums below: every one there now, and of the deleted ones those trashed while they lay in this album or in one that goes along – a deleted
        // album its trash took along goes when that one goes, in any order of their paths
        var records = await db.Albums.IgnoreQueryFilters().Where(a => a.StorageId == storageId && a.Path.StartsWith(below))
            .Select(a => new { a.Id, a.UpdateState, a.TrashedInId }).ToListAsync(ct);
        var follow = records.Where(a => a.UpdateState != SoftEntity.Deleted).Select(a => a.Id).Append(albumId).ToHashSet();
        var waiting = records.Where(a => a.UpdateState == SoftEntity.Deleted).ToList();
        for (var more = true; more;)
        {
            more = false;
            foreach (var a in waiting.Where(a => a.TrashedInId is { } inside && follow.Contains(inside)).ToList())
            {
                follow.Add(a.Id);
                waiting.Remove(a);
                more = true;
            }
        }

        var moving = follow.Where(a => a != albumId).ToList();
        await db.Albums.IgnoreQueryFilters().Where(a => moving.Contains(a.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.Path, a => to + a.Path.Substring(cut)), ct);

        // the trash items of the photos of this album and of those albums
        var albums = follow.ToList();
        await db.TrashItems.Where(t => t.StorageId == storageId && t.OriginalPath.StartsWith(below)
                && db.Media.IgnoreQueryFilters().Any(m => m.Id == t.MediaId && albums.Contains(m.AlbumId)))
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.OriginalPath, t => to + t.OriginalPath.Substring(cut)), ct);
    }

    /// <summary>
    /// THE move of an album – the save of the web and the rename of the apps: its folder with everything in it gets the name <paramref name="name"/> in the folder
    /// <paramref name="parent"/> (null or the folder it lies in now: it stays there; another one as the person named it, found or made by <see cref="FolderAsync"/>
    /// – spelt as on the storage, never one a scan skips), another name, another folder or album, or both in one step; the missing folders above the target are
    /// made. Never the top of a storage, never into itself or below itself, never a new name a scan skips (hidden, the NAS's own, one the storage excludes), never
    /// onto another album (also one whose path differs only in the case: on a storage that tells the case apart it is another folder) or a folder that is there
    /// (a change of the case only of its own path is itself), never where the library still knows albums or photos below the target (<see cref="KnownBelowAsync"/>),
    /// never a folder the storage spells otherwise than the record (<see cref="OtherSpellingAsync"/>). The photos and the albums below keep their records and ids,
    /// their paths follow; the activity log says "move from &lt;old path&gt;" (another folder) or "rename from &lt;old name&gt;". The move on the storage and the
    /// records are one change (<see cref="LibraryChanges"/>: no scan compares meanwhile): once the folder moved, the records follow in one transaction that no
    /// person leaving the page stops – and when the database fails, the folder goes back. The folders made for a move that did not happen go again, the folders
    /// the album left that hold nothing now and are no album go (<see cref="RemoveEmptyFoldersAsync"/>). A failure names <see cref="ParentPart"/> (the folder not
    /// valid, into itself, a folder of that name in another folder, a storage error of a move) or <see cref="NamePart"/> (the name not valid or taken where it
    /// lies); with <paramref name="placeField"/> (the web, whose place is a field of its own) a folder of that name in another folder is named with the folder
    /// and the name ("In „Urlaube“ gibt es schon einen Ordner „Fest“"), else (the apps' one path) "a folder of this name". The caller checked the person (Editor
    /// on the storage) and the album (tracked; what else of it changed is saved with the move). The album and the album it is to go into are read again once
    /// the storage is held, and a move that held it before may have taken either elsewhere: the move is looked at again from the start, from where the album is
    /// now and into where that album is now. The folder the album lay in when the request read it stays the folder it lies in – a rename of the apps (which
    /// always sends that folder) whose album went along with the album it lies in is renamed there; read as another folder, it would pull the album out of that
    /// one into the old place made again. Another folder follows the nearest album it lies in or is (<see cref="Anchor"/>: <c>Urlaube/Sommer</c> becomes
    /// <c>Reisen/Urlaube/Sommer</c> when Urlaube went into Reisen); that album trashed meanwhile, the move is refused (409) rather than made into a plain folder at
    /// its old place. The album itself trashed meanwhile, it is not found. The caller read the album with the albums it lies in, in one look
    /// (<paramref name="above"/>, <see cref="LookAsync{T}"/>): a move of one of them that commits after that read and before the move looks at the records of
    /// the folder named took the album along – <c>Urlaube/Tag 4</c> beside <c>Urlaube/Tag 3</c> then follows Urlaube by the album both lie in, which the records
    /// of now no longer show at its old place. A folder named is the folder <see cref="FolderAsync"/> takes, whatever the case and the Unicode form it was typed
    /// in, also when it is gone from the storage (<see cref="Below"/>, <see cref="RecordSpellingAsync"/>): <c>urlaube/Tag 4</c> follows Urlaube as
    /// <c>Urlaube/Tag 4</c> does. A folder the edit page offered (<paramref name="offered"/>) that is not there, or one the look found and saw go before it
    /// looked into it (<see cref="FolderNamed.Gone"/>), and that no album it lies in took elsewhere is refused, not made again: a move or a trash took it away
    /// after the page was made or while the request looked.
    /// </summary>
    private static async Task<LibraryChange<Album>> MoveAsync(AppDbContext db, StorageConnections connections, long userId, Album album, IReadOnlyList<Anchor> above,
        Storage storage, string? parent, string name, bool placeField, bool offered, CancellationToken ct)
    {
        // the folder it lies in, as read, is where it lies: wherever a move of an album it lies in takes it meanwhile
        var place = new MovePlace(string.Equals(parent, AlbumNames.ParentOf(album.Path), StringComparison.Ordinal) ? null : parent, above, offered);
        for (var tries = 0; tries < 3; tries++)
        {
            if (await MoveOnceAsync(db, connections, userId, album, storage, place, name, placeField, ct) is { } moved)
            {
                return moved;
            }
        }

        return LibraryChange<Album>.Fail(ChangeStatus.Conflict, Text.T("Api.Error.Conflict"), ParentPart);
    }

    /// <summary>
    /// Where a move goes (<see cref="MoveAsync"/>): null where the album lies, else the folder as named – a try that finds it moved leaves it where it is now –,
    /// and the albums the album lay in when it was read (<see cref="Above"/>, read with it in one look: <see cref="LookAsync{T}"/>, or while the storage is held);
    /// <see cref="Offered"/>: the folder is one the edit page offered (there when the page was made).
    /// </summary>
    private sealed class MovePlace(string? parent, IReadOnlyList<Anchor> above, bool offered)
    {
        public string? Parent { get; set; } = parent;

        public IReadOnlyList<Anchor> Above { get; set; } = above;

        public bool Offered { get; } = offered;
    }

    /// <summary>An album by its id and its path: the nearest album a folder an album goes into lies in or is, or one an album lies in (<see cref="MoveAsync"/>).</summary>
    private sealed record Anchor(long Id, string Path);

    /// <summary>The albums the folder <paramref name="path"/> lies in (not the top of the storage, which never moves).</summary>
    private static async Task<IReadOnlyList<Anchor>> AboveAsync(AppDbContext db, long storageId, string path, CancellationToken ct)
    {
        var folders = new List<string>();
        for (var at = AlbumNames.ParentOf(path); at.Length > 0; at = AlbumNames.ParentOf(at))
        {
            folders.Add(at);
        }

        return folders.Count == 0 ? []
            : await db.Albums.AsNoTracking().Where(a => a.StorageId == storageId && folders.Contains(a.Path)).Select(a => new Anchor(a.Id, a.Path)).ToListAsync(ct);
    }

    /// <summary>
    /// An album read for a move (<paramref name="read"/>, <paramref name="albumOf"/>) and the albums it lies in, in one look: one snapshot of the database
    /// (repeatable read), so a move of an album it lies in that commits meanwhile is in both or in neither – <see cref="MoveOnceAsync"/> tells by them where a
    /// folder the request named went when that move took the album along before the move looked.
    /// </summary>
    private static async Task<(T Found, IReadOnlyList<Anchor> Above)> LookAsync<T>(AppDbContext db, Func<Task<T>> read, Func<T, Album?> albumOf, CancellationToken ct)
    {
        await using var look = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var found = await read();
        var above = albumOf(found) is { Path.Length: > 0 } album ? await AboveAsync(db, album.StorageId, album.Path, ct) : [];
        await look.CommitAsync(ct);
        return (found, above);
    }

    /// <summary>
    /// What of the folder named (<paramref name="folder"/>) lies below the album at <paramref name="album"/>: "" for the album itself, <c>/Tag 4</c> for a folder in
    /// it; null when it does not lie in it. Its first <paramref name="there"/> parts, found on the storage, are compared as they are spelt (the records say what a
    /// scan lists); a part that was not there is compared as <see cref="FolderAsync"/> takes a folder, whatever the case and the Unicode form
    /// (<see cref="SameName"/>): <c>urlaube/Tag 4</c>, typed after Urlaube went elsewhere, lies in the album <c>Urlaube</c> as <c>Urlaube/Tag 4</c> does.
    /// </summary>
    private static string? Below(string folder, int there, string album)
    {
        var parts = folder.Split('/');
        var own = album.Split('/');
        if (folder.Length == 0 || album.Length == 0 || own.Length > parts.Length)
        {
            return null;
        }

        for (var i = 0; i < own.Length; i++)
        {
            if (i < there ? !string.Equals(parts[i], own[i], StringComparison.Ordinal) : !SameName(parts[i], own[i]))
            {
                return null;
            }
        }

        return string.Concat(parts.Skip(own.Length).Select(p => "/" + p));
    }

    /// <summary>
    /// The folder named (<paramref name="folder"/>) with its parts that are not on the storage – all after the first <paramref name="there"/> – spelt as the album
    /// records of the storage spell a folder of that name there (<see cref="SameName"/>), as long as they know one: a folder a move took away while the request
    /// looked it up, whose records that move has not moved yet, is found by them however it was typed (<c>urlaube/Tag 4</c> for the records of
    /// <c>Urlaube/Tag 4</c>), as <see cref="FolderAsync"/> finds a folder that is there – and the move follows the album it lies in. A new folder stays as named.
    /// </summary>
    private static async Task<string> RecordSpellingAsync(AppDbContext db, long storageId, string folder, int there, CancellationToken ct)
    {
        var parts = folder.Split('/');
        var known = string.Join('/', parts.Take(there));
        for (var i = there; i < parts.Length; i++)
        {
            var names = await KnownNamesAsync(db, storageId, known, ct);
            var typed = parts[i];
            if ((names.Contains(typed, StringComparer.Ordinal) ? typed : names.Where(n => SameName(n, typed)).Order(StringComparer.Ordinal).FirstOrDefault()) is not { } spelt)
            {
                break; // nothing deeper is known either
            }

            parts[i] = spelt;
            known = known.Length == 0 ? spelt : $"{known}/{spelt}";
        }

        return string.Join('/', parts);
    }

    /// <summary>
    /// The names of the folders directly in <paramref name="folder"/> that the paths of the album records of the storage name (albums and the folders above them),
    /// in one query: the part of each path below it (PostgreSQL cuts by code points, so the cut is counted in runes – an emoji is two UTF-16 units) up to the next
    /// "/", each once.
    /// </summary>
    private static async Task<List<string>> KnownNamesAsync(AppDbContext db, long storageId, string folder, CancellationToken ct)
    {
        var albums = db.Albums.AsNoTracking().Where(a => a.StorageId == storageId);
        IQueryable<string> rests;
        if (folder.Length == 0)
        {
            rests = albums.Where(a => a.Path != string.Empty).Select(a => a.Path);
        }
        else
        {
            // below it (see Dated)
            var (from, to, cut) = (folder + "/", folder + "0", folder.EnumerateRunes().Count() + 1);
            rests = albums.Where(a => string.Compare(EF.Functions.Collate(a.Path, Bytes), from) > 0 && string.Compare(EF.Functions.Collate(a.Path, Bytes), to) < 0)
                .Select(a => a.Path.Substring(cut));
        }

        return await rests.Select(r => r.Contains("/") ? r.Substring(0, r.IndexOf("/")) : r).Distinct().ToListAsync(ct);
    }

    /// <summary>
    /// One try of <see cref="MoveAsync"/>: null when the album or the album it is to go into moved while it waited for the storage (the album read again into
    /// <paramref name="album"/>, the folder it goes into into <paramref name="place"/>).
    /// </summary>
    private static async Task<LibraryChange<Album>?> MoveOnceAsync(AppDbContext db, StorageConnections connections, long userId, Album album, Storage storage,
        MovePlace place, string name, bool placeField, CancellationToken ct)
    {
        var parent = place.Parent;
        var old = album.Path;
        if (old.Length == 0)
        {
            return LibraryChange<Album>.Fail(ChangeStatus.Invalid, Text.T("Albums.Error.RootMove"), ParentPart);
        }

        var excluded = MediaFormats.ParseExcluded(storage.ExcludeFolders);
        if (!string.Equals(name, AlbumNames.FolderName(old), StringComparison.Ordinal) && !IsFolderName(name, excluded))
        {
            // a name a scan skips (".name", "@eaDir", "Backup" the storage excludes): the album would be gone after the next scan
            return LibraryChange<Album>.Fail(ChangeStatus.Invalid, Text.T("Albums.Error.Folder"), NamePart);
        }

        // the folder it lies in, compared before anything is cleaned: "Urlaub  Italien" (two spaces) or "2023 " stays what and where it is, the storage unasked
        var provider = connections.Create(storage);
        var folder = AlbumNames.ParentOf(old);
        var there = Depth(folder);
        string? vanished = null;
        if (parent is not null && !string.Equals(parent, folder, StringComparison.Ordinal))
        {
            FolderNamed? found;
            try
            {
                found = await FolderAsync(provider, excluded, parent, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return LibraryChange<Album>.Fail(ChangeStatus.Failed, StorageErrors.Message(ex), ParentPart);
            }

            if (found is null)
            {
                return LibraryChange<Album>.Fail(ChangeStatus.Invalid, Text.T("Albums.Error.Folder"), ParentPart);
            }

            // the parts not on the storage as the records spell them, where they know them: a folder a move took away meanwhile is found by its records below
            (folder, there) = (found.There < Depth(found.Path) ? await RecordSpellingAsync(db, album.StorageId, found.Path, found.There, ct) : found.Path, found.There);
            vanished = found.Gone;
        }

        var target = folder.Length == 0 ? name : $"{folder}/{name}";
        if (target == old)
        {
            return LibraryChange<Album>.Success(album);
        }

        if (target.StartsWith(old + "/", StringComparison.Ordinal))
        {
            return LibraryChange<Album>.Fail(ChangeStatus.Invalid, Text.T("Albums.Error.IntoItself"), ParentPart);
        }

        var moving = !string.Equals(folder, AlbumNames.ParentOf(old), StringComparison.Ordinal);
        var part = moving ? ParentPart : NamePart;
        if (ImportFolders.Holds(storage, target))
        {
            // the import folder of the library is never scanned: the album and its photos would be gone after the next scan
            return LibraryChange<Album>.Fail(ChangeStatus.Invalid, Text.T("Albums.Error.Inbox"), part);
        }

        // the nearest album the folder named lies in or is, as the records say now: a move of it that holds the storage meanwhile may have moved its folder
        // already (the folder above is not found and would be made anew) – read again once the storage is held, it says where that folder went. Read in one look
        // with the album itself and the albums it lay in when the request read it (place.Above): a move of one of those that committed after that read took the
        // album along, and the records of now no longer say where the folder named was – the album it and the folder named both lie in says where it went
        Anchor? anchor = null;
        var stale = false;
        if (parent is not null)
        {
            var above = new List<string>();
            for (var at = folder; at.Length > 0; at = AlbumNames.ParentOf(at))
            {
                above.Add(at);
            }

            var ids = place.Above.Select(a => a.Id).Append(album.Id).ToList();
            var look = await db.Albums.AsNoTracking().Where(a => ids.Contains(a.Id) || (a.StorageId == album.StorageId && above.Contains(a.Path)))
                .Select(a => new Anchor(a.Id, a.Path)).ToListAsync(ct);
            if (look.FirstOrDefault(a => a.Id == album.Id) is { } self && !string.Equals(self.Path, old, StringComparison.Ordinal))
            {
                // moved since the request read it: the folder named goes where the nearest album went that it lies in or is and the album lay in then (Urlaube
                // for Urlaube/Tag 4 beside Urlaube/Tag 3 – Reisen/Urlaube/Tag 4 when Urlaube went into Reisen); that album trashed meanwhile, refused. Looked
                // at again from where the album is now. The folder named lies in that album however it was typed, as FolderAsync takes a folder (urlaube/Tag 4
                // for Urlaube/Tag 4: its folder is gone, so the name typed is all there is)
                stale = true;
                if (place.Above.Where(a => Below(folder, there, a.Path) is not null).MaxBy(a => a.Path.Length) is { } shared
                    && Below(folder, there, shared.Path) is { } rest)
                {
                    if (look.FirstOrDefault(a => a.Id == shared.Id) is not { } went)
                    {
                        return LibraryChange<Album>.Fail(ChangeStatus.Conflict, Text.T("Albums.Error.ParentGone", AlbumNames.FolderName(shared.Path)), ParentPart);
                    }

                    place.Parent = went.Path + rest;
                }
            }
            else
            {
                anchor = look.Where(a => a.Id != album.Id && above.Contains(a.Path)).MaxBy(a => a.Path.Length);
            }
        }

        // a folder of that name where it is to go: under the name "a folder of this name"; under the place (the web's "Liegt in", which holds a folder that is
        // there) the place and the name, or it reads as if the folder chosen were the fault
        string Taken() => !placeField || part != ParentPart ? Text.T("Albums.Error.Exists")
            : folder.Length == 0 ? Text.T("Albums.Error.ExistsAtTop", name) : Text.T("Albums.Error.ExistsIn", folder, name);

        StoragesInside? others = null;
        if (!stale)
        {
            // the path differs from its own, so an album there is another one, whatever the case (two of one path would stop every scan of the storage)
            if (await db.Albums.AnyAsync(a => a.StorageId == album.StorageId && a.Path == target && a.Id != album.Id, ct))
            {
                return LibraryChange<Album>.Fail(ChangeStatus.Conflict, Taken(), part);
            }

            // where other storages may begin, for the folders the album leaves: looked up before the storage is held – the real path of every other local storage
            // is asked of its file system, which on a dead network mount may not answer for long, and the library must not wait for that
            others = moving ? await OtherRootsAsync(db, storage, ct) : null;
        }

        // from here the storage and the records change together: no scan compares its listing meanwhile, and once the folder moved nothing stops before the
        // records follow – a folder moved with its records left behind loses its albums, their descriptions and links at the next scan
        using var change = await LibraryChanges.BeginAsync(db, album.StorageId, ct);

        // the album as it is now that the storage is held: a move of an album it lies in that held it before took it elsewhere – read before, the move would
        // look for its folder where it was and fail "not found"; it moves from where it is now, looked at again. Trashed meanwhile, it is gone
        if (await db.Albums.AsNoTracking().Where(a => a.Id == album.Id).Select(a => new { a.Path, a.Name, a.AlbumDate, a.Title }).FirstOrDefaultAsync(ct) is not { } now)
        {
            return LibraryChange<Album>.Fail(ChangeStatus.NotFound);
        }

        // and the album it is to go into: moved meanwhile, the folder named follows it; trashed meanwhile, the album would go into a plain folder made again at
        // its old place – refused
        var followed = false;
        if (anchor is not null)
        {
            if (await db.Albums.AsNoTracking().Where(a => a.Id == anchor.Id).Select(a => a.Path).FirstOrDefaultAsync(ct) is not { } into)
            {
                return LibraryChange<Album>.Fail(ChangeStatus.Conflict, Text.T("Albums.Error.ParentGone", AlbumNames.FolderName(anchor.Path)), ParentPart);
            }

            if (!string.Equals(into, anchor.Path, StringComparison.Ordinal))
            {
                place.Parent = into + folder[anchor.Path.Length..];
                followed = true;
            }
        }

        if (!string.Equals(now.Path, old, StringComparison.Ordinal))
        {
            var entry = db.Entry(album);
            foreach (var (property, value) in new (string, object?)[]
                { (nameof(Album.Path), now.Path), (nameof(Album.Name), now.Name), (nameof(Album.AlbumDate), now.AlbumDate), (nameof(Album.Title), now.Title) })
            {
                entry.Property(property).OriginalValue = value;
                entry.Property(property).CurrentValue = value;
                entry.Property(property).IsModified = false;
            }

            // and the albums it lies in there, as the storage is held: no move commits between the two reads
            place.Above = await AboveAsync(db, album.StorageId, now.Path, ct);
            return null;
        }

        if (followed || stale)
        {
            return null;
        }

        // a folder that is gone since it was seen – one the look saw go, or one the edit page offered that is not there – and that no album it lies in took
        // elsewhere: a move or a trash took it away (after the page was made, or while the request looked) – made again, the album would go into an empty copy
        // of the old place
        if (new FolderNamed(folder, there, vanished).GoneSince(place.Offered) is { } gone)
        {
            return LibraryChange<Album>.Fail(ChangeStatus.Conflict, Text.T("Albums.Error.FolderGone", gone), ParentPart);
        }

        var caseOnly = string.Equals(target, old, StringComparison.OrdinalIgnoreCase);
        var made = new List<string>();
        var moved = false;
        try
        {
            // a storage that does not tell the case apart finds the album itself under a change of the case only
            if (!caseOnly && await provider.GetAsync(target, ct) is not null)
            {
                return LibraryChange<Album>.Fail(ChangeStatus.Conflict, Taken(), part);
            }

            // records of something else there (a folder moved or deleted outside MatPhoto, not scanned since): the records that move would get their paths
            if (await KnownBelowAsync(db, album.StorageId, target, old, ct))
            {
                return LibraryChange<Album>.Fail(ChangeStatus.Conflict, Text.T("Albums.Error.Known"), part);
            }

            // the folder as the record says: on an SMB share the record of a "fest" would move the folder "Fest" – another album, whose records stay behind
            if (await OtherSpellingAsync(provider, old, ct) is { } spelt)
            {
                return LibraryChange<Album>.Fail(ChangeStatus.Conflict, Text.T("Albums.Error.Spelling", spelt), NamePart);
            }

            await StorageFolders.EnsureAsync(provider, AlbumNames.ParentOf(target), ct, made);
            change.Touch(old);
            change.Touch(target);
            await provider.MoveAsync(old, target, overwrite: false, CancellationToken.None);
            moved = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return LibraryChange<Album>.Fail(ChangeStatus.Failed, StorageErrors.Message(ex), part);
        }
        finally
        {
            if (!moved)
            {
                // the folders made for a move the storage refused (an open file below it, no right): nothing holds them
                await StorageFolders.RemoveMadeAsync(provider, made);
            }
        }

        // the records follow in one step: all of them, or none and the folder goes back
        var before = (album.Path, album.Name, album.AlbumDate, album.Title);
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
            await MovePathsAsync(db, album.StorageId, album.Id, old, target, CancellationToken.None);
            album.Path = target;
            album.Name = AlbumNames.FolderName(target);
            (album.AlbumDate, album.Title) = AlbumNames.Parse(album.Name);
            ActivityLog.Add(db, userId, "album", album.Name, moving ? $"move from {old}" : $"rename from {AlbumNames.FolderName(old)}", storageId: album.StorageId, albumId: album.Id);
            await db.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            (album.Path, album.Name, album.AlbumDate, album.Title) = before;
            db.ChangeTracker.Clear();
            await MoveBackAsync(provider, target, old, made);
            StorageErrors.Write(log => log.LogWarning(ex, "The records of the album {Old} could not follow its folder to {Target}: the folder is put back.", old, target));
            return LibraryChange<Album>.Fail(ChangeStatus.Failed, Text.T("Albums.Error.NotSaved"), part);
        }

        if (others is not null)
        {
            await RemoveEmptyFoldersAsync(db, provider, storage.Id, others, AlbumNames.ParentOf(old), target, CancellationToken.None);
        }

        return LibraryChange<Album>.Success(album);
    }

    /// <summary>How long a move waits for the places of the other storages (<see cref="OtherRootsAsync"/>) before it keeps every folder it leaves.</summary>
    private static readonly TimeSpan RootsTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Where other storages may begin inside <paramref name="storage"/> (<see cref="StorageFolders.RootsInside"/>), looked up beside the request: the real path
    /// of a local storage is asked of its file system, which on a dead network mount (an NFS hard mount, a CIFS server switched off) may not answer for a long
    /// time. Not answered within <see cref="RootsTimeout"/>, another storage may begin anywhere – every folder the album leaves stays (a folder too many is
    /// kept, never one too few).
    /// </summary>
    private static async Task<StoragesInside> OtherRootsAsync(AppDbContext db, Storage storage, CancellationToken ct)
    {
        var others = await db.Storages.AsNoTracking().Where(s => s.Id != storage.Id).ToListAsync(ct);
        var looking = Task.Run(() => StorageFolders.RootsInside(storage, others), CancellationToken.None);
        try
        {
            return await looking.WaitAsync(RootsTimeout, ct);
        }
        catch (TimeoutException)
        {
            StorageErrors.Write(log => log.LogWarning("The places of the other storages did not answer within {Seconds} s: the folders the album left stay.", RootsTimeout.TotalSeconds));
            return new StoragesInside([], Anywhere: true);
        }
    }

    /// <summary>
    /// Whether the library knows albums or photos below a folder an album is to move to (<paramref name="target"/>; not those of the album itself, below
    /// <paramref name="old"/>): a folder moved or deleted outside MatPhoto leaves its records until the next scan, and the records that move there would get the
    /// same paths – two records of one path stop every scan of the storage.
    /// </summary>
    private static async Task<bool> KnownBelowAsync(AppDbContext db, long storageId, string target, string old, CancellationToken ct)
    {
        var (from, to, own) = (target + "/", target + "0", old + "/");
        return await db.Albums.AnyAsync(a => a.StorageId == storageId
                && string.Compare(EF.Functions.Collate(a.Path, Bytes), from) > 0 && string.Compare(EF.Functions.Collate(a.Path, Bytes), to) < 0 && !a.Path.StartsWith(own) && a.Path != old, ct)
            || await db.Media.AnyAsync(m => m.StorageId == storageId && m.Path.StartsWith(from) && !m.Path.StartsWith(own), ct);
    }

    /// <summary>The folder of a move whose records could not follow goes back where it was, and the folders made for it go: the storage says again what the records say.</summary>
    private static async Task MoveBackAsync(IStorageProvider provider, string from, string to, IReadOnlyList<string> made)
    {
        try
        {
            await provider.MoveAsync(from, to, overwrite: false, CancellationToken.None);
        }
        catch (Exception ex)
        {
            StorageErrors.Write(log => log.LogError(ex, "The folder {From} could not go back to {To}: the next scan takes it for a new album there.", from, to));
            return;
        }

        await StorageFolders.RemoveMadeAsync(provider, made);
    }

    /// <summary>
    /// The folders an album left (<paramref name="folder"/> and upwards) while each holds nothing now and is no album (an emptied year folder): removed only by the
    /// step of the protocol that refuses a folder with anything in it (<see cref="IStorageProvider.RemoveEmptyFolderAsync"/>). Where the protocol has none (WebDAV),
    /// or a folder holds anything at all, or the album now lies in it, or another storage begins there or below it (a source of imports inside the library: its
    /// folder is its top, <paramref name="others"/>: <see cref="OtherRootsAsync"/>), it stays – and so does everything above it. Never fails the move.
    /// </summary>
    private static async Task RemoveEmptyFoldersAsync(AppDbContext db, IStorageProvider provider, long storageId, StoragesInside others, string folder, string target,
        CancellationToken ct)
    {
        for (; folder.Length > 0 && !target.StartsWith(folder + "/", StringComparison.Ordinal); folder = AlbumNames.ParentOf(folder))
        {
            var at = folder;
            if (others.Holds(at) || await db.Albums.AnyAsync(a => a.StorageId == storageId && a.Path == at, ct))
            {
                return;
            }

            try
            {
                if (!await provider.RemoveEmptyFolderAsync(folder, ct))
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // not empty, gone or refused: it stays
                return;
            }
        }
    }

    /// <summary>An album with the dates and the number of everything in it: its own photos and those of every album below it (the top of a storage counts only its own).</summary>
    private sealed class DatedAlbum
    {
        public required Album Album { get; init; }

        public DateTime? Start { get; init; }

        public DateTime? End { get; init; }

        public int Count { get; init; }
    }

    /// <summary>
    /// The album with the dates and the number of photos of everything in it. The albums below an album are a range of its paths in byte order (the collation "C", the index
    /// <c>IX_Album_StorageId_PathBytes</c>): every path below <c>a</c> lies between <c>a/</c> and <c>a0</c> ('0' follows '/'), so each album is found with a few
    /// steps of the index instead of a look at every album of the storage. The range from <c>a</c> itself to <c>a0</c> also holds neighbours that only start like
    /// it (<c>2023/Fest 2</c> beside <c>2023/Fest</c>): they are left out. The top of a storage (<c>""</c>) has nothing below it.
    /// </summary>
    private static IQueryable<DatedAlbum> Dated(IQueryable<Album> albums, IQueryable<Album> source)
        => source.Select(a => new DatedAlbum
        {
            Album = a,
            Start = albums.Where(c => c.StorageId == a.StorageId
                    && string.Compare(EF.Functions.Collate(c.Path, Bytes), a.Path) >= 0 && string.Compare(EF.Functions.Collate(c.Path, Bytes), a.Path + "0") < 0
                    && (c.Id == a.Id || string.Compare(EF.Functions.Collate(c.Path, Bytes), a.Path + "/") > 0))
                .Min(c => c.StartDate),
            End = albums.Where(c => c.StorageId == a.StorageId
                    && string.Compare(EF.Functions.Collate(c.Path, Bytes), a.Path) >= 0 && string.Compare(EF.Functions.Collate(c.Path, Bytes), a.Path + "0") < 0
                    && (c.Id == a.Id || string.Compare(EF.Functions.Collate(c.Path, Bytes), a.Path + "/") > 0))
                .Max(c => c.EndDate),
            Count = albums.Where(c => c.StorageId == a.StorageId
                    && string.Compare(EF.Functions.Collate(c.Path, Bytes), a.Path) >= 0 && string.Compare(EF.Functions.Collate(c.Path, Bytes), a.Path + "0") < 0
                    && (c.Id == a.Id || string.Compare(EF.Functions.Collate(c.Path, Bytes), a.Path + "/") > 0))
                .Sum(c => c.MediaCount),
        });

    /// <summary>
    /// The cards of a page of albums (sorted and cut by the caller): the cover (the chosen one, else the first photo of the album, else the first photo of the first
    /// album below it with photos), the albums directly inside it and – <paramref name="withParent"/> – the album it lies in.
    /// </summary>
    private static async Task<List<AlbumCard>> CardsAsync(AppDbContext db, IQueryable<DatedAlbum> rows, IReadOnlyDictionary<long, string> storages, bool withParent, CancellationToken ct)
    {
        var albums = db.Albums.AsNoTracking();
        var media = db.Media.AsNoTracking();
        var page = await rows.Select(r => new
            {
                r.Album,
                r.Start,
                r.End,
                r.Count,
                // a rejected photo is on no cover, also not as the chosen one (docs/INBOX-RULES.md)
                Cover = media.Where(m => m.Id == r.Album.CoverMediaId && m.Flag != PhotoFlag.Reject).Select(m => (long?)m.Id).FirstOrDefault()
                    ?? media.Where(m => m.AlbumId == r.Album.Id && m.ThumbState == ThumbState.Ready && (m.Traits & MediaTraits.LiveVideo) == 0 && m.Flag != PhotoFlag.Reject)
                        .OrderBy(m => m.SortDate).Select(m => (long?)m.Id).FirstOrDefault()
                    ?? media.Where(m => m.AlbumId == albums
                                .Where(c => c.StorageId == r.Album.StorageId && c.MediaCount > 0
                                    && string.Compare(EF.Functions.Collate(c.Path, Bytes), r.Album.Path + "/") > 0 && string.Compare(EF.Functions.Collate(c.Path, Bytes), r.Album.Path + "0") < 0)
                                .OrderBy(c => c.StartDate).ThenBy(c => c.Id).Select(c => (long?)c.Id).FirstOrDefault()
                            && m.ThumbState == ThumbState.Ready && (m.Traits & MediaTraits.LiveVideo) == 0 && m.Flag != PhotoFlag.Reject)
                        .OrderBy(m => m.SortDate).Select(m => (long?)m.Id).FirstOrDefault(),

                // below it, with no album between
                Albums = albums.Count(c => c.StorageId == r.Album.StorageId
                    && string.Compare(EF.Functions.Collate(c.Path, Bytes), r.Album.Path + "/") > 0 && string.Compare(EF.Functions.Collate(c.Path, Bytes), r.Album.Path + "0") < 0
                    && !albums.Any(b => b.StorageId == r.Album.StorageId
                        && string.Compare(EF.Functions.Collate(b.Path, Bytes), r.Album.Path + "/") > 0 && string.Compare(EF.Functions.Collate(b.Path, Bytes), r.Album.Path + "0") < 0
                        && string.Compare(EF.Functions.Collate(c.Path, Bytes), b.Path + "/") > 0 && string.Compare(EF.Functions.Collate(c.Path, Bytes), b.Path + "0") < 0)),
            })
            .ToListAsync(ct);
        var coverIds = page.Where(p => p.Cover != null).Select(p => p.Cover!.Value).ToList();
        var hashes = await db.Media.Where(m => coverIds.Contains(m.Id)).Select(m => new { m.Id, Hash = m.DevelopHash ?? m.ContentHash }).ToDictionaryAsync(m => m.Id, m => m.Hash, ct);
        var parents = withParent ? await ParentNamesAsync(db, page.Select(p => (p.Album.StorageId, p.Album.Path)).ToList(), ct) : [];
        return page.Select(p => new AlbumCard(p.Album.Id, p.Album.Name, p.Album.Title, p.Album.AlbumDate, p.Start, p.End, p.Album.MediaCount, p.Count, p.Album.Bytes, p.Album.StorageId,
                storages.GetValueOrDefault(p.Album.StorageId, string.Empty), p.Album.Path, p.Cover, p.Cover is { } c ? hashes.GetValueOrDefault(c) : null, p.Albums,
                parents.GetValueOrDefault((p.Album.StorageId, p.Album.Path))))
            .ToList();
    }

    /// <summary>The name of the album each folder lies in (the nearest album above it; never the top of a storage): only the folders above them are looked up.</summary>
    private static async Task<Dictionary<(long StorageId, string Path), string>> ParentNamesAsync(AppDbContext db, IReadOnlyList<(long StorageId, string Path)> folders, CancellationToken ct)
    {
        var above = folders.SelectMany(f => Above(f.Path)).Distinct(StringComparer.Ordinal).ToList();
        var storageIds = folders.Select(f => f.StorageId).Distinct().ToList();
        var found = above.Count == 0
            ? []
            : await db.Albums.AsNoTracking().Where(a => storageIds.Contains(a.StorageId) && above.Contains(a.Path))
                .Select(a => new { a.StorageId, a.Path, Shown = a.Title == string.Empty ? a.Name : a.Title }).ToListAsync(ct);
        var byPath = found.GroupBy(a => (a.StorageId, a.Path)).ToDictionary(g => g.Key, g => g.First().Shown);
        var names = new Dictionary<(long, string), string>();
        foreach (var (storageId, path) in folders)
        {
            if (Above(path).Reverse().Select(p => byPath.GetValueOrDefault((storageId, p))).FirstOrDefault(n => n is not null) is { } name)
            {
                names[(storageId, path)] = name;
            }
        }

        return names;
    }

    /// <summary>The folders above a path, the outermost first (<c>a/b/c</c>: <c>a</c>, <c>a/b</c>); none for the top of a storage.</summary>
    private static IEnumerable<string> Above(string path)
    {
        for (var slash = path.IndexOf('/'); slash > 0; slash = path.IndexOf('/', slash + 1))
        {
            yield return path[..slash];
        }
    }

    private static List<FieldError> Validate(string name, string? description)
    {
        var errors = new List<FieldError>();
        if (name.Length == 0)
        {
            errors.Add(new FieldError(nameof(AlbumInput.Title), Text.T("Common.NameRequired")));
        }

        if ((description ?? string.Empty).Length > 2000)
        {
            errors.Add(new FieldError(nameof(AlbumInput.Description), Text.T("Albums.Error.TooLong")));
        }

        return errors;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
