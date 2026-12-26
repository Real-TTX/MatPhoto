using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Apps;

// The shapes of the API for apps (ThixPhoto's docs/MATPHOTO-API.md, version 1), camelCase on the wire.

/// <summary>
/// A library of the account; <paramref name="RejectedTrashDays"/>: after how many days its rejected photos go into the trash by themselves (0 = never);
/// <paramref name="CanDevelop"/>: the page "Verbessern" works on its photos (<c>GET …/develop</c> and <c>…/draft</c>; an Editor – an older MatPhoto sends none).
/// </summary>
public sealed record ApiLibrary(string Id, string Name, int PhotoCount, bool CanWrite, string AlbumDateFormat, int RejectedTrashDays = 0, bool CanDevelop = false);

/// <summary>
/// The marks of a photo. <paramref name="Faces"/>: the face regions its sidecar names (MWG; <see cref="FaceRegion"/>: x, y, width, height from the top left of the
/// photo upright and undeveloped, name, notNames) – read only: <c>PUT …/marks</c> keeps them, the names are given in MatPhoto (or in ThixPhoto in a folder library).
/// <paramref name="RejectedAt"/>: the moment of the rejection (ISO 8601 UTC, <c>thixphoto:RejectedAt</c>) while the flag is reject; null otherwise and for a reject
/// without it (Lightroom's, or of before) – read only: the server alone sets it (<c>PUT …/marks</c> ignores what an app sends).
/// </summary>
public sealed record ApiMarks(int Rating, string Flag, string Label, IReadOnlyList<string> Keywords, string Title, string Caption, string Creator, string Copyright,
    IReadOnlyList<FaceRegion>? Faces = null, string? RejectedAt = null);

public record ApiMedia(
    string Id,
    string AlbumPath,
    string FileName,
    string Kind,
    bool IsRaw,
    long Size,
    DateTimeOffset Modified,
    DateTime TakenDate,
    int Width,
    int Height,
    string? CameraMake,
    string? CameraModel,
    string? LensModel,
    double? FNumber,
    double? ExposureTime,
    int? Iso,
    double? FocalLength,
    double? Latitude,
    double? Longitude,
    ApiMarks Marks,
    DevelopSettings? Develop,
    string Version,
    string PictureVersion,
    bool DevelopRead,
    string ContentHash,
    int? DurationMs = null,
    ApiVideo? Video = null,
    bool Favorite = false);

/// <summary>
/// A video of the API (ThixPhoto's docs/MATPHOTO-API.md): its facts – <see cref="Width"/> and <see cref="Height"/> upright (the shape of its pixels and its own
/// turn applied), before the turn a person set –, what is set on it (the range, the cover picture, the sound, the turn and the mirror: for a video
/// <c>develop</c> is null) and how it plays (<c>direct</c>, <c>browser</c>, <c>ready</c>, <c>pending</c>, <c>failed</c>, <c>none</c>).
/// </summary>
public sealed record ApiVideo(int? DurationMs, int Width, int Height, double? FrameRate, string? VideoCodec, string? AudioCodec, int TrimStartMs, int? TrimEndMs,
    int? PosterTimeMs, bool Mute, int Rotation, bool FlipHorizontal, string Play);

/// <summary>What an upload of an app made: the new photo, or the photo of the library with the same content (<paramref name="Duplicate"/>: nothing was written).</summary>
public sealed record AppUpload(Media Media, bool Duplicate);

public record ApiMediaPage(IReadOnlyList<ApiMedia> Items, string? Next, long Revision);

/// <summary>A page of one album (<c>media?album=</c>): the album it is of (its path as the records have it) and how many photos lie in it.</summary>
public sealed record ApiAlbumPage(IReadOnlyList<ApiMedia> Items, string? Next, long Revision, string Album, int Total) : ApiMediaPage(Items, Next, Revision);

public sealed record ApiChanges(IReadOnlyList<ApiMedia> Items, IReadOnlyList<string> Deleted, IReadOnlyList<string> Albums, long Revision, bool CollectionsChanged,
    bool AlbumsChanged);

public sealed record ApiAlbum(string Path, int PhotoCount);

public sealed record ApiTrashItem(string Id, string OriginalPath, string FileName, long Size, DateTimeOffset DeletedDate, string Kind);

public sealed record ApiCollection(string Id, string Name, string Description, IReadOnlyList<string> MediaIds, MarkFilter? SmartFilter, DateTimeOffset UpdateDate);

/// <summary>
/// What an app sends to set the marks of a photo (every part; what is left out is empty). A <c>rejectedAt</c> the app sends along is ignored: the moment of a
/// rejection follows the flag its sidecar has (<see cref="PhotoMarks.Stamped"/>).
/// </summary>
public sealed record ApiMarksInput(int? Rating, string? Flag, string? Label, string[]? Keywords, string? Title, string? Caption, string? Creator, string? Copyright);

public sealed record ApiCollectionInput(string? Id, string? Name, string? Description, string[]? MediaIds, MarkFilter? SmartFilter);

/// <summary>
/// The library as the API for apps sees it: a library is a library storage the person may see (its id is the id of the storage), an album is named by its folder,
/// a photo by the id of its record. Every query goes through <see cref="StorageAccess"/> like the pages; what a person may not see does not exist (404).
/// The change feed rests on the revision every change of a photo, an album or a list takes from one sequence of the database (triggers, migration AppApi; a
/// favourite set or taken away too, migration FavoriteRevision). Every photo carries the heart of the account that asks (<see cref="ApiMedia.Favorite"/>).
/// The people, the import and Explore of the apps are in the parts <c>AppLibrary.People.cs</c>, <c>AppLibrary.Import.cs</c>, <c>AppLibrary.Explore.cs</c>.
/// </summary>
public static partial class AppLibrary
{
    public const int DefaultPageSize = 500;
    public const int MaxPageSize = 1000;

    /// <summary>The libraries of the person with the number of their photos and whether they may change them.</summary>
    public static async Task<IReadOnlyList<ApiLibrary>> LibrariesAsync(AppDbContext db, long userId, LibraryOptions options, CancellationToken ct = default)
    {
        var grants = (await StorageAccess.ListForPersonAsync(db, userId, ct)).Where(g => g.IsLibrary).ToList();
        var ids = grants.Select(g => g.Id).ToArray();
        var counts = await LibraryService.Shown(db, ids).GroupBy(m => m.StorageId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var days = await db.Storages.AsNoTracking().Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.RejectedTrashDays, ct);
        return grants.Select(g => new ApiLibrary(g.Id.ToString(CultureInfo.InvariantCulture), g.Name, counts.GetValueOrDefault(g.Id), g.Role >= AccessRole.Editor, options.AlbumDateFormat,
            days.GetValueOrDefault(g.Id), g.Role >= AccessRole.Editor))
            .ToList();
    }

    /// <summary>The library of an address (<c>libraries/{lib}</c>) with the role of the person; null when it is none they may see.</summary>
    public static async Task<(Storage Storage, AccessRole Role)?> OpenAsync(AppDbContext db, long userId, string? library, CancellationToken ct = default)
    {
        if (!long.TryParse(library, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            return null;
        }

        return await StorageAccess.FindAsync(db, userId, id, ct: ct) is { Storage.IsLibrary: true } found ? found : null;
    }

    /// <summary>The revision of a library: the last change of a photo, an album or a list of it.</summary>
    public static async Task<long> RevisionAsync(AppDbContext db, long storageId, CancellationToken ct = default)
    {
        var media = await db.Media.IgnoreQueryFilters().Where(m => m.StorageId == storageId).MaxAsync(m => (long?)m.Revision, ct) ?? 0;
        var albums = await db.Albums.IgnoreQueryFilters().Where(a => a.StorageId == storageId).MaxAsync(a => (long?)a.Revision, ct) ?? 0;
        var lists = await db.Collections.IgnoreQueryFilters().Where(c => c.StorageId == storageId || c.StorageId == null).MaxAsync(c => (long?)c.Revision, ct) ?? 0;
        return Math.Max(media, Math.Max(albums, lists));
    }

    /// <summary>
    /// A page of the photos of a library in a stable order (by id); the cursor is the last id of the page before. The records as they are: no file is read (the
    /// scan reads the sidecars; one photo is read on demand by <see cref="PhotoAsync"/>).
    /// </summary>
    public static async Task<ApiMediaPage> MediaAsync(AppDbContext db, long userId, long storageId, string? cursor, int? limit, CancellationToken ct = default)
    {
        var revision = await RevisionAsync(db, storageId, ct);
        var take = Math.Clamp(limit ?? DefaultPageSize, 1, MaxPageSize);
        var after = long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var last) ? last : 0;
        var rows = await LibraryService.Shown(db, [storageId]).Where(m => m.Id > after).OrderBy(m => m.Id).Take(take).ToListAsync(ct);
        var next = rows.Count == take ? rows[^1].Id.ToString(CultureInfo.InvariantCulture) : null;
        return new ApiMediaPage(await ToApiAsync(db, userId, rows, ct), next, revision);
    }

    /// <summary>
    /// A page of the photos that lie directly in one album (<c>media?album=&lt;path&gt;</c>), newest first, with the number of all of them; the cursor is the date and
    /// the id of the last photo of the page before (<c>638561234567890000-4711</c>: a photo that comes or goes meanwhile moves no page). An empty path is the top of
    /// the library. Null when the library has no such album.
    /// </summary>
    public static async Task<ApiAlbumPage?> AlbumMediaAsync(AppDbContext db, long userId, long storageId, string path, string? cursor, int? limit, CancellationToken ct = default)
    {
        if (await AlbumService.FindByPathAsync(db, userId, storageId, path, ct) is not { Album: var album })
        {
            return null;
        }

        var revision = await RevisionAsync(db, storageId, ct);
        var take = Math.Clamp(limit ?? DefaultPageSize, 1, MaxPageSize);
        var all = LibraryService.Shown(db, [storageId]).Where(m => m.AlbumId == album.Id);
        var total = await all.CountAsync(ct);
        if (AlbumCursor(cursor) is var (date, id))
        {
            all = all.Where(m => m.SortDate < date || (m.SortDate == date && m.Id < id));
        }

        var rows = await all.OrderByDescending(m => m.SortDate).ThenByDescending(m => m.Id).Take(take).ToListAsync(ct);
        var next = rows.Count == take ? string.Create(CultureInfo.InvariantCulture, $"{rows[^1].SortDate.Ticks}-{rows[^1].Id}") : null;
        return new ApiAlbumPage(await ToApiAsync(db, userId, rows, ct), next, revision, album.Path, total);
    }

    /// <summary>The place in an album a cursor names; null for none (and for one that cannot be read: from the start, as a page of the library).</summary>
    private static (DateTime Date, long Id)? AlbumCursor(string? cursor)
    {
        var parts = (cursor ?? string.Empty).Split('-');
        return parts.Length == 2 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks <= DateTime.MaxValue.Ticks
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? (new DateTime(ticks, DateTimeKind.Unspecified), id)
            : null;
    }

    /// <summary>
    /// One photo of a library (<c>libraries/{lib}/media/{id}</c>), for an app about to work with it (copy its development, open it): when its development is not
    /// confirmed (an older reader read its sidecar, scans could not read it), the sidecar is read first and the record saved
    /// (<see cref="MarkService.ReadIfUnreadAsync(AppDbContext, StorageConnections, Storage, Media, CancellationToken)"/>), so the app never starts from an old
    /// reading; any error of that read answers the record as it is, with <c>developRead</c> false. Null when the library has no such photo – also when it went
    /// into the trash or became the video of a Live Photo while its sidecar was read (what a page does not show).
    /// </summary>
    public static async Task<ApiMedia?> PhotoAsync(AppDbContext db, StorageConnections connections, long userId, Storage storage, string? id, CancellationToken ct = default)
    {
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var mediaId))
        {
            return null;
        }

        var media = await LibraryService.Shown(db, [storage.Id]).FirstOrDefaultAsync(m => m.Id == mediaId, ct);
        var read = media is null ? null : await MarkService.ReadIfUnreadAsync(db, connections, storage, media, ct);
        return read is null || read.UpdateState == SoftEntity.Deleted || (read.Traits & MediaTraits.LiveVideo) != 0 || read.StorageId != storage.Id
            ? null
            : await ToApiAsync(db, userId, read, ct);
    }

    /// <summary>
    /// What changed in a library since a revision: photos changed or moved, photos gone, albums new or renamed, whether the lists changed and whether any
    /// album did – also one that is gone, which no name tells: the app reads its albums again. The records as they are (no file is read): what the scan reads from a sidecar comes with a revision of its own.
    /// </summary>
    public static async Task<ApiChanges> ChangesAsync(AppDbContext db, long userId, long storageId, long since, CancellationToken ct = default)
    {
        var revision = await RevisionAsync(db, storageId, ct);
        var items = await LibraryService.Shown(db, [storageId]).Where(m => m.Revision > since).OrderBy(m => m.Id).ToListAsync(ct);
        var deleted = await db.Media.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.StorageId == storageId && m.Revision > since && (m.UpdateState == SoftEntity.Deleted || (m.Traits & MediaTraits.LiveVideo) != 0))
            .OrderBy(m => m.Id).Select(m => m.Id).ToListAsync(ct);
        var albums = await db.Albums.AsNoTracking().Where(a => a.StorageId == storageId && a.Revision > since).OrderBy(a => a.Path).Select(a => a.Path).ToListAsync(ct);
        var lists = await db.Collections.IgnoreQueryFilters()
            .AnyAsync(c => (c.StorageId == storageId || c.StorageId == null) && c.Revision > since, ct); // whoever's: one no longer shared must go, too
        var albumsChanged = albums.Count > 0 || await db.Albums.IgnoreQueryFilters().AnyAsync(a => a.StorageId == storageId && a.Revision > since, ct);
        return new ApiChanges(await ToApiAsync(db, userId, items, ct), deleted.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList(), albums, revision, lists,
            albumsChanged);
    }

    // ---- favourites (the heart of the web, per account) ------------------------------------------------------------------------------------

    /// <summary>
    /// Sets or takes away the heart of the account on a photo of a library (<see cref="LibraryService.SetFavoriteAsync"/>: personal, a Viewer may) and answers the
    /// photo; null when the library has no such photo the account sees. The photo comes through the change feed with its new heart (migration FavoriteRevision).
    /// </summary>
    public static async Task<ApiMedia?> SetFavoriteAsync(AppDbContext db, long userId, long storageId, string? id, bool favorite, CancellationToken ct = default)
    {
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var mediaId)
            || await LibraryService.Shown(db, [storageId]).FirstOrDefaultAsync(m => m.Id == mediaId, ct) is not { } media)
        {
            return null;
        }

        await LibraryService.SetFavoriteAsync(db, userId, [mediaId], favorite, ct);
        return await ToApiAsync(db, userId, media, ct);
    }

    /// <summary>A flag of a body (<c>{ "favorite": true }</c>, the name in any case); null when the body is no object or the flag is no <c>true</c>/<c>false</c>.</summary>
    public static bool? FlagOf(System.Text.Json.JsonElement body, string name)
    {
        if (body.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return null;
        }

        bool? flag = null;
        foreach (var property in body.EnumerateObject().Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            if (flag is not null || property.Value.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
            {
                return null; // named twice, or no flag
            }

            flag = property.Value.GetBoolean();
        }

        return flag;
    }

    /// <summary>The photos as the API answers them, each with the heart of the account (one query for all of them).</summary>
    public static async Task<List<ApiMedia>> ToApiAsync(AppDbContext db, long userId, IReadOnlyCollection<Media> media, CancellationToken ct = default)
    {
        var ids = media.Select(m => m.Id).Distinct().ToList();
        var hearts = ids.Count == 0 ? [] : (await db.Favorites.Where(f => f.UserId == userId && ids.Contains(f.MediaId)).Select(f => f.MediaId).ToListAsync(ct)).ToHashSet();
        return media.Select(m => ToApi(m, hearts.Contains(m.Id))).ToList();
    }

    /// <summary>A photo as the API answers it, with the heart of the account.</summary>
    public static async Task<ApiMedia> ToApiAsync(AppDbContext db, long userId, Media media, CancellationToken ct = default)
        => (await ToApiAsync(db, userId, [media], ct))[0];

    /// <summary>Every album of a library, also the empty ones (made by an app and not filled yet).</summary>
    public static async Task<IReadOnlyList<ApiAlbum>> AlbumsAsync(AppDbContext db, long storageId, CancellationToken ct = default)
        => await db.Albums.AsNoTracking().Where(a => a.StorageId == storageId).OrderBy(a => a.Path).Select(a => new ApiAlbum(a.Path, a.MediaCount)).ToListAsync(ct);

    /// <summary>A photo of a library the person may see (with its storage, to read its file); null otherwise.</summary>
    public static Task<Media?> FindAsync(AppDbContext db, long storageId, string? id, CancellationToken ct = default)
        => long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var mediaId)
            ? db.Media.AsNoTracking().Include(m => m.Storage).FirstOrDefaultAsync(m => m.Id == mediaId && m.StorageId == storageId && (m.Traits & MediaTraits.LiveVideo) == 0, ct)
            : Task.FromResult<Media?>(null);

    /// <summary>The marks as an app sent them; null and a field when a value is none of those allowed.</summary>
    public static (PhotoMarks? Marks, string? Field) ReadMarks(ApiMarksInput? input)
    {
        if (input is null)
        {
            return (null, "marks");
        }

        if (input.Rating is < -1 or > 5)
        {
            return (null, "rating");
        }

        if (PhotoMarks.FlagOf(input.Flag) is not { } flag)
        {
            return (null, "flag");
        }

        if (PhotoMarks.LabelOf(input.Label) is not { } label)
        {
            return (null, "label");
        }

        var marks = new PhotoMarks
        {
            Rating = input.Rating ?? 0,
            Flag = flag,
            Label = label,
            Keywords = input.Keywords ?? [],
            Title = input.Title ?? string.Empty,
            Caption = input.Caption ?? string.Empty,
            Creator = input.Creator ?? string.Empty,
            Copyright = input.Copyright ?? string.Empty,
        };
        return (marks.Normalized(), null);
    }

    // ---- trash --------------------------------------------------------------------------------------------------------------------------

    public static ApiTrashItem ToApi(TrashItem t) => new(t.Id.ToString(CultureInfo.InvariantCulture), t.OriginalPath, t.FileName, t.Size,
        new DateTimeOffset(DateTime.SpecifyKind(t.CreateDate, DateTimeKind.Utc)), t.Type == MediaType.Video ? "video" : "photo");

    // ---- collections ------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The lists of a library the person sees (theirs and the shared ones), with the photos of that library on them. A list made in the web belongs to no library
    /// (<see cref="Collection.StorageId"/> null) and may hold photos of several: it is there with those of this one, or while it is empty.
    /// </summary>
    public static async Task<IReadOnlyList<ApiCollection>> CollectionsAsync(AppDbContext db, long userId, long storageId, CancellationToken ct = default)
    {
        var rows = await db.Collections.AsNoTracking().Where(c => c.OwnerId == userId || c.IsShared)
            .Where(c => c.StorageId == storageId
                || (c.StorageId == null && (!c.Items.Any() || c.Items.Any(i => i.Media!.StorageId == storageId && i.Media.UpdateState != SoftEntity.Deleted))))
            .OrderBy(c => c.Name)
            .Select(c => new
            {
                c.Uid, c.Name, c.Description, c.SmartFilter, c.UpdateDate,
                Items = c.Items.Where(i => i.Media!.StorageId == storageId && i.Media.UpdateState != SoftEntity.Deleted).OrderBy(i => i.Position).Select(i => i.MediaId).ToList(),
            })
            .ToListAsync(ct);
        return rows.Select(r => new ApiCollection(r.Uid.ToString("D"), r.Name, r.Description ?? string.Empty, r.Items.Select(i => i.ToString(CultureInfo.InvariantCulture)).ToList(),
            MarkFilter.FromJson(r.SmartFilter), new DateTimeOffset(DateTime.SpecifyKind(r.UpdateDate, DateTimeKind.Utc)))).ToList();
    }

    /// <summary>
    /// Makes or replaces a list of a library by the id the device gave it. The owner replaces everything; on a shared list of someone else only the photos change.
    /// </summary>
    public static async Task<LibraryChange<Guid>> SaveCollectionAsync(AppDbContext db, long userId, long storageId, string? id, ApiCollectionInput? input, CancellationToken ct = default)
    {
        if (!Guid.TryParse(id, out var uid) || uid == Guid.Empty)
        {
            return LibraryChange<Guid>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.CollectionId"), "id");
        }

        if (input is null)
        {
            return LibraryChange<Guid>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.Body"));
        }

        var name = (input.Name ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return LibraryChange<Guid>.Fail(ChangeStatus.Invalid, Text.T("Common.NameRequired"), "name");
        }

        if (name.Length > CollectionService.NameMax)
        {
            return LibraryChange<Guid>.Fail(ChangeStatus.Invalid, Text.T("Lists.Error.NameTooLong", CollectionService.NameMax), "name");
        }

        var description = (input.Description ?? string.Empty).Trim();
        if (description.Length > 2000)
        {
            return LibraryChange<Guid>.Fail(ChangeStatus.Invalid, Text.T("Lists.Error.TooLong"), "description");
        }

        var collection = await db.Collections.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.Uid == uid, ct);
        var owner = collection is null || collection.OwnerId == userId;
        if (collection is not null && ((collection.StorageId is not null && collection.StorageId != storageId) || (!owner && (!collection.IsShared || collection.UpdateState == SoftEntity.Deleted))))
        {
            return LibraryChange<Guid>.Fail(ChangeStatus.Conflict, Text.T("Api.Error.CollectionTaken"), "id");
        }

        if (collection is null)
        {
            collection = db.Collections.Add(new Collection { Uid = uid, OwnerId = userId, StorageId = storageId }).Entity;
        }
        else if (collection.UpdateState == SoftEntity.Deleted)
        {
            collection.UpdateState = SoftEntity.Updated;
        }

        if (owner)
        {
            collection.Name = name;
            collection.Description = description.Length == 0 ? null : description;
            collection.SmartFilter = input.SmartFilter?.Normalized().ToJson();
        }

        collection.UpdateDate = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        // the photos of this library on it: as the device sent them, in its order (only photos of the library the person sees)
        var wanted = (input.MediaIds ?? []).Select(s => long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var mediaId) ? mediaId : 0).Where(m => m > 0).Distinct().ToList();
        var allowed = (await db.Media.Where(m => m.StorageId == storageId && wanted.Contains(m.Id)).Select(m => m.Id).ToListAsync(ct)).ToHashSet();
        await db.CollectionItems.Where(i => i.CollectionId == collection.Id && i.Media!.StorageId == storageId).ExecuteDeleteAsync(ct);
        var position = await db.CollectionItems.Where(i => i.CollectionId == collection.Id).MaxAsync(i => (int?)i.Position, ct) ?? 0;
        foreach (var mediaId in wanted.Where(allowed.Contains))
        {
            db.CollectionItems.Add(new CollectionItem { CollectionId = collection.Id, MediaId = mediaId, Position = ++position });
        }

        await db.SaveChangesAsync(ct);
        return LibraryChange<Guid>.Success(uid);
    }

    /// <summary>Deletes a list of a library (only its owner; the photos stay where they are).</summary>
    public static async Task<LibraryChange<string>> DeleteCollectionAsync(AppDbContext db, long userId, long storageId, string? id, CancellationToken ct = default)
    {
        if (!Guid.TryParse(id, out var uid))
        {
            return LibraryChange<string>.Fail(ChangeStatus.NotFound);
        }

        var collection = await db.Collections.FirstOrDefaultAsync(c => c.Uid == uid && (c.StorageId == storageId || c.StorageId == null) && (c.OwnerId == userId || c.IsShared), ct);
        if (collection is null)
        {
            return LibraryChange<string>.Fail(ChangeStatus.NotFound);
        }

        if (collection.OwnerId != userId)
        {
            return LibraryChange<string>.Fail(ChangeStatus.Forbidden, Text.T("Api.Error.NotOwner"));
        }

        var name = await CollectionService.DeleteAsync(db, userId, collection.Id, ct);
        return LibraryChange<string>.Success(name ?? collection.Name);
    }

    // ---- upload --------------------------------------------------------------------------------------------------------------------------

    /// <summary>The largest XMP sidecar an upload may carry (field <c>sidecar</c>).</summary>
    public const long MaxSidecarBytes = 2L * 1024 * 1024;

    /// <summary>
    /// Imports one file into an album of a library (made when it is missing; never a folder a scan skips, the storage's excluded ones too): read and indexed like a
    /// scan does, written into the folder (a name that is taken gets
    /// " (2)"), recorded. <paramref name="localFile"/> holds the bytes the app sent. A local storage keeps the time of the file the app had. A photo of the same
    /// content (SHA-256 and size) in the library – not in the trash – is answered instead and nothing is written (<see cref="AppUpload.Duplicate"/>), unless
    /// <paramref name="keepDuplicate"/>. <paramref name="sidecar"/> (the text of an XMP sidecar the app sent, read by <see cref="XmpSidecar.Read"/> already) is
    /// written beside the new file under MatPhoto's name (<see cref="XmpSidecar.SidecarOf"/>) and its marks and development go into the record, as a scan reads them.
    /// </summary>
    public static async Task<LibraryChange<AppUpload>> ImportAsync(AppDbContext db, StorageConnections connections, MediaIndexer indexer, long userId, long storageId,
        string? albumPath, string? fileName, DateTimeOffset? modified, string localFile, string? sidecar = null, bool keepDuplicate = false, CancellationToken ct = default)
    {
        var found = await StorageAccess.FindAsync(db, userId, storageId, ct: ct);
        if (found is not { Storage.IsLibrary: true })
        {
            return LibraryChange<AppUpload>.Fail(ChangeStatus.NotFound);
        }

        if (found.Value.Role < AccessRole.Editor)
        {
            return LibraryChange<AppUpload>.Fail(ChangeStatus.Forbidden, Text.T("Marks.Error.ReadOnly"));
        }

        if (await AlbumService.ResolvePathAsync(db, storageId, albumPath, MediaFormats.ParseExcluded(found.Value.Storage.ExcludeFolders), ct) is not { } folder || ImportFolders.Holds(found.Value.Storage, folder))
        {
            return LibraryChange<AppUpload>.Fail(ChangeStatus.Invalid, Text.T("Albums.Error.Folder"), "albumPath");
        }

        var name = AlbumNames.Clean(Path.GetFileName((fileName ?? string.Empty).Replace('\\', '/')));
        if (name.Length == 0 || !MediaFormats.IsMedia(name))
        {
            return LibraryChange<AppUpload>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.FileType"), "file");
        }

        var reading = sidecar is null ? null : XmpSidecar.Read(sidecar);
        if (sidecar is not null && reading is null)
        {
            return LibraryChange<AppUpload>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.Sidecar", Ui.Bytes(MaxSidecarBytes)), "sidecar");
        }

        var provider = connections.Create(found.Value.Storage);
        try
        {
            var (date, _) = AlbumNames.Parse(AlbumNames.FolderName(folder));
            var facts = await indexer.IndexLocalAsync(localFile, name, date, ct);

            // the file and its record together, with no scan comparing meanwhile (LibraryChanges): a scan that listed before the file came would drop the record
            var media = new Media { StorageId = storageId };
            using (var change = await LibraryChanges.BeginAsync(db, storageId, ct))
            {
                // the same content in the library already (looked for while the storage is held: two uploads of one file make one photo): nothing is written
                if (!keepDuplicate && facts.ContentHash.Length > 0
                    && await db.Media.Where(m => m.StorageId == storageId && m.ContentHash == facts.ContentHash && m.Size == facts.Size
                        && (m.Traits & MediaTraits.LiveVideo) == 0).OrderBy(m => m.Id).FirstOrDefaultAsync(ct) is { } known)
                {
                    return LibraryChange<AppUpload>.Success(new AppUpload(known, Duplicate: true));
                }

                if (folder.Length > 0)
                {
                    change.TouchAlbum(folder); // its album may be new: only its record, the files in it are not moved
                }

                await StorageFolders.EnsureAsync(provider, folder, ct);
                var album = await AlbumService.EnsureRecordAsync(db, storageId, folder, ct);
                var target = await TrashService.FreePathAsync(db, provider, storageId, folder.Length == 0 ? name : $"{folder}/{name}", ct);
                change.Touch(target);
                await using (var content = File.OpenRead(localFile))
                {
                    await ImportFolders.WriteWholeAsync(provider, target, content, content.Length, modified?.UtcDateTime, ct);
                }

                // written: from here it is finished, whoever stops waiting (a file without its record would be read again by the next scan, as a stranger)

                var entry = await provider.GetAsync(target, CancellationToken.None) ?? throw new StorageException(StorageError.NotFound);
                (media.AlbumId, media.Path, media.FileName) = (album.Id, target, AlbumNames.FolderName(target));
                facts.ApplyTo(media);
                media.FileModified = DateTime.SpecifyKind(entry.Modified, DateTimeKind.Utc);
                if (facts.TakenDate is null)
                {
                    media.SortDate = DateTime.SpecifyKind(MetadataReader.ToLocal(modified?.UtcDateTime ?? entry.Modified), DateTimeKind.Unspecified);
                }

                // the sidecar the app sent beside it, then its marks into the record – as a scan reads them, so the next scan finds it read
                if (sidecar is not null)
                {
                    var path = XmpSidecar.SidecarOf(target);
                    try
                    {
                        await MarkService.WriteTextAsync(provider, path, sidecar, CancellationToken.None);
                        MarkService.ApplySidecar(media, await provider.GetAsync(path, CancellationToken.None), reading);
                    }
                    catch (StorageException ex)
                    {
                        StorageErrors.Log?.LogInformation("The sidecar of {Path} could not be written: {Message}", target, ex.Message);
                    }
                }

                db.Media.Add(media);
                ActivityLog.Add(db, userId, "import", media.FileName, "app", storageId: storageId, albumId: album.Id);
                await db.SaveChangesAsync(CancellationToken.None);
            }

            // the pairs and the numbers once the storage is free again: they read every photo of the library
            await LibraryScanner.PairLivePhotosAsync(db, storageId, CancellationToken.None);
            await LibraryScanner.RecountAlbumsAsync(db, storageId, CancellationToken.None);
            return LibraryChange<AppUpload>.Success(new AppUpload(media, Duplicate: false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return LibraryChange<AppUpload>.Failed(ex, "file");
        }
    }

    // ---- the shape of a photo -------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A photo as the API answers it; <paramref name="favorite"/>: the heart of the account that asks (<see cref="ToApiAsync(AppDbContext, long, Media, CancellationToken)"/>
    /// looks it up). It is no part of <see cref="VersionOf"/>: the version is the same for every account.
    /// </summary>
    public static ApiMedia ToApi(Media m, bool favorite)
    {
        var develop = DevelopSettings.FromJson(m.Develop);
        return new ApiMedia(
            m.Id.ToString(CultureInfo.InvariantCulture),
            AlbumNames.ParentOf(m.Path),
            m.FileName,
            m.Type == MediaType.Video ? "video" : "photo",
            (m.Traits & MediaTraits.Raw) != 0,
            m.Size,
            new DateTimeOffset(DateTime.SpecifyKind(m.FileModified, DateTimeKind.Utc)),
            DateTime.SpecifyKind(m.TakenDate ?? m.SortDate, DateTimeKind.Unspecified),
            m.Width,
            m.Height,
            m.CameraMake,
            m.CameraModel,
            m.LensModel,
            m.FNumber,
            m.ExposureTime,
            m.Iso,
            m.FocalLength,
            m.Latitude,
            m.Longitude,
            new ApiMarks(m.Rating, PhotoMarks.FlagName(m.Flag), PhotoMarks.LabelName(m.Label), m.Keywords ?? [], m.Title ?? string.Empty, m.Caption ?? string.Empty,
                m.Creator ?? string.Empty, m.Copyright ?? string.Empty, FaceRegion.Parse(m.FaceRegions), m.Flag == PhotoFlag.Reject ? PhotoMarks.RejectedText(m.RejectedAt) : null),
            m.Type == MediaType.Video || develop.IsDefault ? null : develop,
            VersionOf(m),
            PictureVersionOf(m),
            MarkService.IsRead(m),
            m.ContentHash,
            m.DurationMs,
            m.Type == MediaType.Video ? VideoOf(m, develop) : null,
            favorite);
    }

    /// <summary>
    /// A short fingerprint of the pictures the server draws of a photo (thumbnail, preview): the key of its developed pictures (<see cref="Media.DevelopHash"/>),
    /// or the content of the file when it has no development. It changes when the pictures change – a new file, another development, the engine draws it otherwise –
    /// never with the marks (<see cref="VersionOf"/> does): an app keeps the pictures it has by it.
    /// </summary>
    public static string PictureVersionOf(Media m) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(m.DevelopHash ?? m.ContentHash)))[..16];

    /// <summary>The video of a record for the API: its facts, its edit as its sidecar has it, and how it plays.</summary>
    public static ApiVideo VideoOf(Media m, DevelopSettings develop)
    {
        var edit = VideoEdit.FromJson(m.VideoEdit);
        var play = m.PlayMode switch
        {
            PlayMode.Direct => "direct",
            PlayMode.Browser => "browser",
            PlayMode.None => "none",
            _ => m.PlayState switch { PlayState.Ready => "ready", PlayState.Failed => "failed", _ => "pending" },
        };
        return new ApiVideo(m.DurationMs, m.Width, m.Height, m.FrameRate, m.VideoCodec, m.AudioCodec, edit.TrimStartMs, edit.TrimEndMs, edit.PosterTimeMs, edit.Mute,
            develop.Rotation, develop.FlipHorizontal, play);
    }

    /// <summary>
    /// A short fingerprint of what an app shows of a photo: the file, the marks, the development and its developed pictures (<see cref="Media.DevelopHash"/>: the
    /// engine draws a tool otherwise, so the pictures are made again – an app fetches them again); a move does not change it. A photo without a development keeps
    /// the fingerprint it had before the key was part of it.
    /// </summary>
    public static string VersionOf(Media m)
    {
        var text = string.Join('\n', m.ContentHash, m.Size.ToString(CultureInfo.InvariantCulture), m.FileModified.Ticks.ToString(CultureInfo.InvariantCulture),
            m.Rating.ToString(CultureInfo.InvariantCulture), ((int)m.Flag).ToString(CultureInfo.InvariantCulture), ((int)m.Label).ToString(CultureInfo.InvariantCulture),
            string.Join('\u001f', m.Keywords ?? []), m.Title, m.Caption, m.Creator, m.Copyright, m.Develop, m.Width.ToString(CultureInfo.InvariantCulture),
            m.Height.ToString(CultureInfo.InvariantCulture));
        if (m.DevelopHash is { } developed)
        {
            text += "\n" + developed;
        }

        // what is set on a video (one without an edit keeps the fingerprint it had before)
        if (m.VideoEdit is { } video)
        {
            text += "\nvideo " + video;
        }

        // the moment of a rejection (a photo without one keeps the fingerprint it had before it was part of it)
        if (m.Flag == PhotoFlag.Reject && PhotoMarks.RejectedText(m.RejectedAt) is { } rejected)
        {
            text += "\nrejected " + rejected;
        }

        // the names of the faces (a photo without any keeps the fingerprint it had before they were part of it)
        if (m.FaceRegions is { } faces)
        {
            text += "\nfaces " + faces;
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }
}
