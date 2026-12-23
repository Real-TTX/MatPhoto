using System.Globalization;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>
/// An album a done import made or filled: where its files lie, how many photos and videos went into it (a Live Photo once), a file of it to show
/// (<paramref name="CoverItemId"/>), and its record (<paramref name="AlbumId"/>, null until the scan after the import has read it).
/// </summary>
public sealed record ImportAlbumView(long StorageId, string Path, string Name, int Count, long CoverItemId, long? AlbumId);

/// <summary>What a review needs besides its groups: which files are one Live Photo, whether it is still what the person looked at, the albums used last, what came of it.</summary>
public static partial class ImportService
{
    /// <summary>How many of the albums a person used last are offered whatever their dates.</summary>
    private const int RecentAlbums = 10;

    /// <summary>
    /// The Live Photos among the files of an import: the video of each and its photo, by the records of the phone, else by their name – where they went once they
    /// are imported (there both have one name). Not before the analysis is done: until then every short video may be one.
    /// </summary>
    internal static async Task<Dictionary<ImportItem, ImportItem>> LivePhotosAsync(AppDbContext db, ImportSession session, IReadOnlyList<ImportItem> items, CancellationToken ct)
    {
        if (session.State is ImportState.Collecting or ImportState.Analyzing)
        {
            return [];
        }

        return AlbumSuggestions.Pairs(items, ImportAnalysis.AssetsOf(items, await ImportAnalysis.BackupsAsync(db, session, ct)),
            i => i is { State: ImportItemState.Imported, TargetPath: { } path } ? $"{i.TargetStorageId}:{Path.ChangeExtension(path, null)}" : ImportAnalysis.NameOf(session, i));
    }

    /// <summary>How many photos and videos these files are: a Live Photo with both halves among them is one.</summary>
    internal static int PhotosOf(IEnumerable<ImportItem> items, IReadOnlyDictionary<ImportItem, ImportItem> videos)
    {
        var among = items.ToHashSet();
        return among.Count - videos.Count(p => among.Contains(p.Key) && among.Contains(p.Value));
    }

    /// <summary>
    /// The numbers of a run that is over as people read them: photos, a Live Photo is one – like the review, the albums it filled and what still waits. (While it
    /// runs they count files, for the progress.)
    /// </summary>
    internal static async Task CountPhotosAsync(AppDbContext db, ImportSession session, CancellationToken ct)
    {
        var items = await db.ImportItems.AsNoTracking().Where(i => i.ImportSessionId == session.Id).ToListAsync(ct);
        var groups = await db.ImportGroups.AsNoTracking().Where(g => g.ImportSessionId == session.Id).ToDictionaryAsync(g => g.Id, ct);
        var videos = await LivePhotosAsync(db, session, items, ct);
        int Count(Func<ImportItem, bool> which) => PhotosOf(items.Where(which), videos);

        session.ImportedCount = Count(i => i.State == ImportItemState.Imported);
        session.SkippedCount = Count(i => i.DuplicateOfMediaId != null || i.DuplicateOfItemId != null);
        session.FailedCount = Count(i => i.State == ImportItemState.Failed);
        session.DiscardedCount = Count(i => i.State == ImportItemState.Discarded);
        session.RejectedCount = Math.Min(session.RejectedCount, Count(i => i.State == ImportItemState.Imported && i.ImportGroupId is { } id
            && groups.TryGetValue(id, out var group) && FateOf(i, group) == ImportFate.Reject));
        session.DoneCount = Count(i => i.State is ImportItemState.Imported or ImportItemState.Discarded || i is { State: ImportItemState.Failed, ImportGroupId: not null });
        session.TotalCount = Count(_ => true);
    }

    /// <summary>
    /// Puts the video of every Live Photo into the group of its photo, with its fate (a review of before may have them apart; an app of before may have named only
    /// one of the two). Answers the groups that changed.
    /// </summary>
    private static HashSet<long> KeepTogether(IReadOnlyDictionary<ImportItem, ImportItem> videos)
    {
        var touched = new HashSet<long>();
        foreach (var (video, photo) in videos)
        {
            if (video.ImportGroupId is { } from && photo.ImportGroupId is { } to && from != to)
            {
                touched.UnionWith([from, to]);
                video.ImportGroupId = to;
            }
        }

        ImportAnalysis.Follow(videos);
        return touched;
    }

    // ---- two devices ----------------------------------------------------------------------------------------------------------------------------

    /// <summary>What a review is now: every change of it is another version (the time of the change, to the microsecond the database keeps).</summary>
    public static string VersionOf(ImportSession session) => (session.UpdateDate.Ticks / TimeSpan.TicksPerMicrosecond).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Holds a review of the person while it changes: one that is started, cancelled or changed elsewhere meanwhile waits for it, and whichever came first wins.
    /// Null: held. Else why not – a conflict, on <c>version</c> when it is another one than <paramref name="version"/>, the one the person decided about
    /// (null: an app that sends none).
    /// </summary>
    private static async Task<LibraryChange<long>?> HoldAsync(AppDbContext db, long userId, long sessionId, string? version, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        DateTime? seen = version is null ? null
            : long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var time) && time < DateTime.MaxValue.Ticks / TimeSpan.TicksPerMicrosecond
                ? new DateTime(time * TimeSpan.TicksPerMicrosecond, DateTimeKind.Utc) : DateTime.UnixEpoch;
        if (await db.ImportSessions.Where(s => s.Id == sessionId && s.State == ImportState.Review && (seen == null || s.UpdateDate == seen))
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.UpdateDate, now).SetProperty(s => s.UpdateUserId, userId), ct) > 0)
        {
            return null;
        }

        return seen is not null && await db.ImportSessions.AnyAsync(s => s.Id == sessionId && s.State == ImportState.Review, ct)
            ? LibraryChange<long>.Fail(ChangeStatus.Conflict, Text.T("Import.Error.Changed"), "version")
            : LibraryChange<long>.Fail(ChangeStatus.Conflict, Text.T("Import.Error.NotReview"));
    }

    // ---- the albums used last -----------------------------------------------------------------------------------------------------------------------

    /// <summary>The albums the person moved photos into or imported into last (of the libraries they may change), the latest first.</summary>
    private static async Task<List<long>> RecentAlbumsAsync(AppDbContext db, long userId, long[] writable, CancellationToken ct)
    {
        var moves = await db.Activities.AsNoTracking().Where(a => a.UserId == userId && a.Action == "move" && a.AlbumId != null).OrderByDescending(a => a.Id)
            .Select(a => new { Id = a.AlbumId!.Value, When = a.OccurredDate }).Take(2000).ToListAsync(ct);

        // an import knows only where its files went; the automatic sorting is nobody's choice
        var imports = await db.ImportSessions.AsNoTracking().Where(s => s.UserId == userId && s.State == ImportState.Done && !s.Automatic).OrderByDescending(s => s.Id)
            .Select(s => new { s.Id, When = s.FinishedDate ?? s.UpdateDate }).Take(5).ToListAsync(ct);
        var ids = imports.Select(s => s.Id).ToList();
        var paths = await db.ImportItems.AsNoTracking().Where(i => ids.Contains(i.ImportSessionId) && i.State == ImportItemState.Imported && i.TargetPath != null && i.TargetStorageId != null)
            .Select(i => new { i.ImportSessionId, StorageId = i.TargetStorageId!.Value, Path = i.TargetPath! }).ToListAsync(ct);
        var folders = paths.Select(p => (p.ImportSessionId, p.StorageId, Path: AlbumNames.ParentOf(p.Path))).Distinct().ToList();
        var names = folders.Select(f => f.Path).Distinct().ToList();
        var albums = (await db.Albums.AsNoTracking().Where(a => names.Contains(a.Path)).Select(a => new { a.Id, a.StorageId, a.Path }).ToListAsync(ct)).ToDictionary(a => (a.StorageId, a.Path), a => a.Id);
        var used = moves.Select(m => (m.Id, m.When)).Concat(folders.Where(f => albums.ContainsKey((f.StorageId, f.Path)))
            .Select(f => (Id: albums[(f.StorageId, f.Path)], imports.First(s => s.Id == f.ImportSessionId).When))).OrderByDescending(x => x.When).Select(x => x.Id).Distinct().ToList();
        var there = await db.Albums.AsNoTracking().Where(a => used.Contains(a.Id) && writable.Contains(a.StorageId) && a.Path != string.Empty).Select(a => a.Id).ToListAsync(ct);
        return used.Where(there.Contains).Take(RecentAlbums).ToList();
    }

    // ---- what came of it --------------------------------------------------------------------------------------------------------------------------

    /// <summary>The files a done import could not import, each with its reason.</summary>
    public static IEnumerable<ImportItemView> FailuresOf(ImportView view)
        => view.State is ImportState.Done or ImportState.Failed
            ? view.Groups.SelectMany(g => g.Items).Concat(view.Duplicates).Concat(view.Unreadable).Where(i => i.State == ImportItemState.Failed) : [];

    /// <summary>The albums a done import made or filled, in the order of its files.</summary>
    private static async Task<List<ImportAlbumView>> AlbumsOfAsync(AppDbContext db, ImportSession session, IReadOnlyList<ImportItem> items,
        IReadOnlyDictionary<ImportItem, ImportItem> videos, CancellationToken ct)
    {
        var folders = items.Where(i => i is { State: ImportItemState.Imported, TargetPath: not null } && (i.TargetStorageId ?? session.TargetStorageId) is not null && !videos.ContainsKey(i))
            .GroupBy(i => (StorageId: (i.TargetStorageId ?? session.TargetStorageId)!.Value, Path: AlbumNames.ParentOf(i.TargetPath!))).Where(f => f.Key.Path.Length > 0).ToList();
        var paths = folders.Select(f => f.Key.Path).Distinct().ToList();
        var known = (await db.Albums.AsNoTracking().Where(a => paths.Contains(a.Path)).Select(a => new { a.Id, a.StorageId, a.Path }).ToListAsync(ct)).ToDictionary(a => (a.StorageId, a.Path), a => a.Id);
        return folders.Select(f => new ImportAlbumView(f.Key.StorageId, f.Key.Path, AlbumNames.FolderName(f.Key.Path), f.Count(), (f.FirstOrDefault(i => i.HasThumb) ?? f.First()).Id,
            known.TryGetValue(f.Key, out var id) ? id : null)).ToList();
    }

    /// <summary>How many of the albums of a done import the scan has read by now: the page of the import shows them as links then.</summary>
    public static async Task<int> AlbumsShownAsync(AppDbContext db, ImportSession session, CancellationToken ct = default)
    {
        var paths = await db.ImportItems.AsNoTracking().Where(i => i.ImportSessionId == session.Id && i.State == ImportItemState.Imported && i.TargetPath != null)
            .Select(i => new { StorageId = i.TargetStorageId ?? session.TargetStorageId, Path = i.TargetPath! }).ToListAsync(ct);
        var folders = paths.Select(p => (p.StorageId, Path: AlbumNames.ParentOf(p.Path))).Where(f => f.Path.Length > 0).ToHashSet();
        var names = folders.Select(f => f.Path).Distinct().ToList();
        return (await db.Albums.AsNoTracking().Where(a => names.Contains(a.Path)).Select(a => new { a.StorageId, a.Path }).ToListAsync(ct)).Count(a => folders.Contains((a.StorageId, a.Path)));
    }
}
