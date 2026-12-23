using MatPhoto.Data;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>A photo in the trash as the page shows it: where it comes from (the name of its folder), when it went, and whether the person may put it back.</summary>
public sealed record TrashRow(long Id, string FileName, string Album, string Storage, DateTime TrashedDate, long Size, MediaType Type, string? Hash, bool CanRestore);

/// <summary>A page of the trash: of all libraries the person sees, newest first. <see cref="CanEmpty"/>: how many of them "Papierkorb leeren" deletes, <see cref="Newest"/>: up to which one.</summary>
public sealed record TrashPage(IReadOnlyList<TrashRow> Items, int Total, int CanEmpty, long Newest);

/// <summary>
/// The trash of a library: what MatPhoto moved into the trash folder of a storage (<c>.matphoto-trash/&lt;time&gt;/&lt;the path it had&gt;</c>, never scanned) is
/// recorded (<see cref="TrashItem"/>), so it can be listed and put back where it was – its record comes back with it, with its id, favourites and lists, and so do
/// the albums the trash of an album took with it (<see cref="ReviveAlbumsAsync"/>); where it was follows a move of its album meanwhile. Emptying the
/// trash is the one place where MatPhoto deletes files for good, and only those it moved there itself, when an Editor asks for it.
/// </summary>
public static class TrashService
{
    /// <summary>The name of one moment of the trash (<c>20261202-101500</c>).</summary>
    public static string Stamp() => Stamp(DateTime.UtcNow);

    /// <summary>Moves a file and its sidecar into the trash folder and records it; the record of the photo is deleted softly (not saved yet).</summary>
    internal static async Task MoveInAsync(AppDbContext db, IStorageProvider provider, Media media, string stamp, CancellationToken ct)
    {
        var target = $"{MediaFormats.TrashFolder}/{stamp}/{media.Path}";
        await StorageFolders.EnsureAsync(provider, AlbumNames.ParentOf(target), ct);
        await provider.MoveAsync(media.Path, target, overwrite: false, ct);
        var sidecar = await MarkService.MoveSidecarAsync(provider, media.Path, target, ct, media.Type);
        Record(db, media, target, sidecar);
        media.UpdateState = SoftEntity.Deleted;
    }

    /// <summary>Records a file that went into the trash with its folder (an album): <paramref name="trashPath"/> is where it lies now.</summary>
    internal static void Record(AppDbContext db, Media media, string trashPath, bool sidecar) => db.TrashItems.Add(new TrashItem
    {
        StorageId = media.StorageId,
        MediaId = media.Id,
        OriginalPath = media.Path,
        TrashPath = trashPath,
        FileName = media.FileName,
        Size = media.Size,
        Type = media.Type,
        HasSidecar = sidecar,
    });

    /// <summary>What lies in the trash of a library the person may see (newest first); null when they may not see it.</summary>
    public static async Task<IReadOnlyList<TrashItem>?> ListAsync(AppDbContext db, long userId, long storageId, CancellationToken ct = default)
    {
        if (await StorageAccess.FindAsync(db, userId, storageId, ct: ct) is not { Storage.IsLibrary: true })
        {
            return null;
        }

        // the video of a Live Photo goes and comes with its photo: it is not listed on its own
        return await Listed(db, [storageId]).OrderByDescending(t => t.CreateDate).ThenBy(t => t.OriginalPath).ToListAsync(ct);
    }

    /// <summary>The trash of all libraries the person sees, newest first (the page Papierkorb).</summary>
    public static async Task<TrashPage> PageAsync(AppDbContext db, long userId, int page, int pageSize, CancellationToken ct = default)
    {
        var libraries = (await StorageAccess.ListForPersonAsync(db, userId, ct)).Where(s => s.IsLibrary).ToDictionary(s => s.Id);
        var writable = libraries.Values.Where(s => s.Role >= AccessRole.Editor).Select(s => s.Id).ToList();
        var newest = await db.TrashItems.Where(t => writable.Contains(t.StorageId)).MaxAsync(t => (long?)t.Id, ct) ?? 0; // first: none is deleted that is not counted
        var items = Listed(db, libraries.Keys.ToList());
        var total = await items.CountAsync(ct);
        var rows = await items.OrderByDescending(t => t.CreateDate).ThenBy(t => t.OriginalPath).ThenBy(t => t.Id).Skip(Math.Max(0, page - 1) * pageSize).Take(pageSize)
            .Select(t => new { Item = t, Hash = db.Media.IgnoreQueryFilters().Where(m => m.Id == t.MediaId).Select(m => m.ContentHash).FirstOrDefault() }).ToListAsync(ct);
        return new TrashPage(rows.Select(r => new TrashRow(r.Item.Id, r.Item.FileName, AlbumNames.FolderName(AlbumNames.ParentOf(r.Item.OriginalPath)), libraries[r.Item.StorageId].Name,
                r.Item.CreateDate, r.Item.Size, r.Item.Type, r.Hash, writable.Contains(r.Item.StorageId))).ToList(),
            total, await items.CountAsync(t => writable.Contains(t.StorageId), ct), newest);
    }

    /// <summary>The items of libraries, without the videos of Live Photos: each goes and comes with its photo.</summary>
    private static IQueryable<TrashItem> Listed(AppDbContext db, IReadOnlyCollection<long> libraries) => db.TrashItems.AsNoTracking()
        .Where(t => libraries.Contains(t.StorageId) && !db.Media.IgnoreQueryFilters().Any(m => m.LiveVideoId == t.MediaId && db.TrashItems.Any(o => o.MediaId == m.Id)));

    /// <summary>The key of the picture of a photo in the trash (<see cref="ThumbnailCache"/>); null when the person may not see it.</summary>
    public static async Task<string?> HashAsync(AppDbContext db, long userId, long id, CancellationToken ct = default)
    {
        var visible = await StorageAccess.VisibleIdsAsync(db, userId, ct);
        return await db.TrashItems.AsNoTracking().Where(t => t.Id == id && visible.Contains(t.StorageId))
            .Select(t => db.Media.IgnoreQueryFilters().Where(m => m.Id == t.MediaId).Select(m => m.ContentHash).FirstOrDefault()).FirstOrDefaultAsync(ct);
    }

    /// <summary>Puts items of any libraries back (<see cref="RestoreAsync"/>, per library); answers how many photos came back and why others did not.</summary>
    public static async Task<(int Restored, IReadOnlyList<string> Errors)> RestoreItemsAsync(AppDbContext db, StorageConnections connections, long userId, IReadOnlyCollection<long> ids,
        CancellationToken ct = default)
    {
        var writable = await StorageAccess.WritableIdsAsync(db, userId, ct);
        var items = await db.TrashItems.AsNoTracking().Where(t => ids.Contains(t.Id) && writable.Contains(t.StorageId)).Select(t => new { t.Id, t.StorageId }).ToListAsync(ct);
        var (restored, errors) = (0, new List<string>());
        foreach (var library in items.GroupBy(t => t.StorageId))
        {
            var back = await RestoreAsync(db, connections, userId, library.Key, library.Select(t => t.Id).ToList(), ct);
            restored += back.Value?.Count ?? 0;
            if (back.Message is { } message)
            {
                errors.Add(message);
            }
        }

        return (restored, errors);
    }

    /// <summary>"Rückgängig" of the trash: the photos of these ids come back, wherever the person may put them back.</summary>
    public static async Task<(int Restored, IReadOnlyList<string> Errors)> RestorePhotosAsync(AppDbContext db, StorageConnections connections, long userId, IReadOnlyCollection<long> mediaIds,
        CancellationToken ct = default)
        => await RestoreItemsAsync(db, connections, userId, await db.TrashItems.AsNoTracking().Where(t => t.MediaId != null && mediaIds.Contains(t.MediaId.Value)).Select(t => t.Id).ToListAsync(ct), ct);

    /// <summary>
    /// "Papierkorb leeren": every library the person may change (<see cref="EmptyAsync"/>); what could not be deleted stays and is named. Only up to
    /// <paramref name="newest"/> (<see cref="TrashPage.Newest"/>): what somebody trashed after the page asked "delete 3 photos for good?" is none of the three.
    /// </summary>
    public static async Task<(int Deleted, IReadOnlyList<string> Errors)> EmptyAllAsync(AppDbContext db, StorageConnections connections, long userId, long newest,
        CancellationToken ct = default)
    {
        var writable = await StorageAccess.WritableIdsAsync(db, userId, ct);
        var (deleted, errors) = (0, new List<string>());
        foreach (var library in await db.TrashItems.Where(t => writable.Contains(t.StorageId) && t.Id <= newest).Select(t => t.StorageId).Distinct().ToListAsync(ct))
        {
            var emptied = await EmptyAsync(db, connections, userId, library, newest, ct);
            deleted += emptied.Value;
            if (emptied.Message is { } message)
            {
                errors.Add(message);
            }
        }

        return (deleted, errors);
    }

    /// <summary>Puts files of the trash back where they were (a name that is taken now gets " (2)"); answers the photos that came back.</summary>
    public static async Task<LibraryChange<IReadOnlyList<Media>>> RestoreAsync(AppDbContext db, StorageConnections connections, long userId, long storageId,
        IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        var found = await StorageAccess.FindAsync(db, userId, storageId, ct: ct);
        if (found is not { Storage.IsLibrary: true })
        {
            return LibraryChange<IReadOnlyList<Media>>.Fail(ChangeStatus.NotFound);
        }

        if (found.Value.Role < AccessRole.Editor)
        {
            return LibraryChange<IReadOnlyList<Media>>.Fail(ChangeStatus.Forbidden, Localization.Text.T("Marks.Error.ReadOnly"));
        }

        var provider = connections.Create(found.Value.Storage);

        // the items and, for the video of a Live Photo that comes back with its photo, the items of the videos
        var itemIds = await db.TrashItems.AsNoTracking().Where(t => t.StorageId == storageId && ids.Contains(t.Id)).Select(t => new { t.Id, t.MediaId }).ToListAsync(ct);
        var mediaIds = itemIds.Where(t => t.MediaId != null).Select(t => t.MediaId!.Value).ToList();
        var videos = await db.Media.IgnoreQueryFilters().Where(m => mediaIds.Contains(m.Id) && m.LiveVideoId != null).Select(m => m.LiveVideoId!.Value).ToListAsync(ct);
        var all = itemIds.Select(t => t.Id).Concat(await db.TrashItems.AsNoTracking()
            .Where(t => t.StorageId == storageId && t.MediaId != null && videos.Contains(t.MediaId.Value) && !ids.Contains(t.Id)).Select(t => t.Id).ToListAsync(ct)).ToList();

        var restored = new List<Media>();
        var errors = new List<string>();
        var left = new InTrash();
        var begun = false;
        foreach (var itemId in all)
        {
            // each item – its file, its sidecar, its record and the albums it brings back – with no scan comparing meanwhile, the storage held for it alone:
            // another change or a scan of the storage waits for one photo, never for all of them. Once begun, it is finished, whoever stops waiting
            using var change = await LibraryChanges.BeginAsync(db, storageId, begun ? CancellationToken.None : ct);
            begun = true;

            // the item and the records as they are now that the storage is held: a move of their album that held it before changed where it goes back
            // (MovePathsAsync) – read before, the photo would come back at the album's old place, in a new album of one photo; put back meanwhile, it is gone
            // already. What this read before another change came between is read again
            foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State == EntityState.Unchanged && e.Entity is Album or Media or TrashItem).ToList())
            {
                entry.State = EntityState.Detached;
            }

            if (await db.TrashItems.FirstOrDefaultAsync(t => t.Id == itemId && t.StorageId == storageId, CancellationToken.None) is not { } item)
            {
                continue;
            }

            try
            {
                if (await RestoreOneAsync(db, provider, item, change, left, CancellationToken.None) is { } media)
                {
                    restored.Add(media);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{item.FileName}: {StorageErrors.Message(ex)}");
            }

            await db.SaveChangesAsync(CancellationToken.None);
        }

        // the pairs and the numbers once the storage is free again: they read every photo of the library
        await LibraryScanner.PairLivePhotosAsync(db, storageId, CancellationToken.None);
        await LibraryScanner.RecountAlbumsAsync(db, storageId, CancellationToken.None);
        if (errors.Count > 0 && restored.Count == 0)
        {
            return LibraryChange<IReadOnlyList<Media>>.Fail(ChangeStatus.Failed, string.Join(" ", errors));
        }

        var shown = restored.Where(m => (m.Traits & MediaTraits.LiveVideo) == 0).ToList();
        return new LibraryChange<IReadOnlyList<Media>>(ChangeStatus.Ok, shown, errors.Count > 0 ? string.Join(" ", errors) : null); // some came back: why the others did not
    }

    private static async Task<Media?> RestoreOneAsync(AppDbContext db, IStorageProvider provider, TrashItem item, LibraryChanges.Change change, InTrash left, CancellationToken ct)
    {
        if (await provider.GetAsync(item.TrashPath, ct) is not { IsFolder: false })
        {
            db.TrashItems.Remove(item); // gone from the trash folder (deleted by hand)
            left.Gone(item);
            return null;
        }

        var target = await FreePathAsync(db, provider, item.StorageId, item.OriginalPath, ct);
        var folder = AlbumNames.ParentOf(target);
        change.Touch(target);
        change.TouchAlbum(folder); // its album may come back – only its record: the files of the NAS beside it stay the scan's
        await StorageFolders.EnsureAsync(provider, folder, ct);

        // the sidecar first: when it fails, the photo waits in the trash for the next try. The other way round the photo would be back without its record, a new
        // one at the next scan – its favourites, lists and people lost
        if (await provider.GetAsync(XmpSidecar.SidecarOf(item.TrashPath), ct) is { IsFolder: false })
        {
            await provider.MoveAsync(XmpSidecar.SidecarOf(item.TrashPath), XmpSidecar.SidecarOf(target), overwrite: true, ct);
        }

        await provider.MoveAsync(item.TrashPath, target, overwrite: false, ct);
        left.Gone(item);

        var album = await AlbumService.EnsureRecordAsync(db, item.StorageId, folder, ct);
        await ReviveAlbumsAsync(db, provider, item, folder, change, left, ct);
        var media = item.MediaId is { } id ? await db.Media.IgnoreQueryFilters().FirstOrDefaultAsync(m => m.Id == id, ct) : null;
        db.TrashItems.Remove(item);
        if (media is null)
        {
            return null; // the scan reads it again
        }

        media.UpdateState = SoftEntity.Updated;
        media.Path = target;
        media.FileName = AlbumNames.FolderName(target);
        media.AlbumId = album.Id;

        // the pictures as the engine of now draws its development (it may have changed while the photo lay in the trash); its sidecar, if an older reader read
        // it, is read by the next scan or when an app asks for the photo
        media.DevelopHash = MarkService.KeyOf(media);
        try
        {
            if (await provider.GetAsync(target, ct) is { } entry)
            {
                media.FileModified = DateTime.SpecifyKind(entry.Modified, DateTimeKind.Utc);
            }
        }
        catch (StorageException ex)
        {
            StorageErrors.Log?.LogInformation("The time of {Path} is read by the next scan: {Message}", target, ex.Message); // the photo is back: its record too
        }

        // still rejected: its days count from now, else the timer of the library would trash it again at its next pass (docs/INBOX-RULES.md)
        if ((media.Traits & MediaTraits.LiveVideo) == 0)
        {
            try
            {
                await MarkService.RestampRejectedAsync(provider, media, DateTime.UtcNow, ct);
            }
            catch (StorageException ex)
            {
                StorageErrors.Log?.LogInformation("The moment of the rejection of {Path} could not be renewed: {Message}", target, ex.Message);
            }
        }

        return media;
    }

    /// <summary>
    /// The albums the trash of an album took (<see cref="AlbumService.DeleteAsync"/>: the album, the albums in it) come back with a photo of it: the album trashed
    /// and every album between it and the folder of the photo, their records with their descriptions, covers and links (a folder between that was no album stays
    /// none); and once the album trashed is back, the albums in it that hold no photo of the trash any more – an empty one has no trash item of its own – come back
    /// too, their folders out of the trash folder with whatever else lies in them (only a folder spelt exactly as the record, and only where its place is free).
    /// Only the records that trash took: deleted in its moment (<see cref="TrashedAlbumOf"/>) – never one deleted before or after it (an album trashed on its own
    /// earlier, whose folder is a plain folder now; the record of a folder a scan found renamed, <c>rom</c> now <c>Rom</c>: on an SMB share or a Windows folder
    /// its place in the trash folder IS the folder of the other, with photos of the trash in it). A photo trashed on its own brings back only the album of its
    /// folder (<see cref="AlbumService.EnsureRecordAsync"/>). Saved at once: the next photo of the same trash finds them back.
    /// </summary>
    private static async Task ReviveAlbumsAsync(AppDbContext db, IStorageProvider provider, TrashItem item, string folder, LibraryChanges.Change change, InTrash left,
        CancellationToken ct)
    {
        if (TrashedAlbumOf(item) is not { } trashed)
        {
            return;
        }

        var (root, inTrash, at) = trashed;
        var below = root + "/";
        var records = await db.Albums.IgnoreQueryFilters().Where(a => a.StorageId == item.StorageId && (a.Path == root || a.Path.StartsWith(below))).ToListAsync(ct);
        var live = records.Where(a => a.UpdateState != SoftEntity.Deleted).Select(a => a.Path).ToHashSet(StringComparer.Ordinal);

        // the records the trash took – deleted in its moment –, of each place one, the outermost first
        var deleted = records.Where(a => a.UpdateState == SoftEntity.Deleted && a.UpdateDate == at && !live.Contains(a.Path)).GroupBy(a => a.Path, StringComparer.Ordinal)
            .Select(g => g.MaxBy(a => a.Id)!).OrderBy(a => a.Path, StringComparer.Ordinal).ToList();
        if (deleted.Count == 0)
        {
            return;
        }

        // a scan that listed before its folder was back keeps the record (the folder of a photo comes back with it; one out of the trash folder is touched itself)
        void Revive(Album album)
        {
            album.UpdateState = SoftEntity.Updated;
            live.Add(album.Path);
            change.TouchAlbum(album.Path);
        }

        foreach (var album in deleted.Where(a => a.Path == root || folder.StartsWith(a.Path + "/", StringComparison.Ordinal)))
        {
            Revive(album);
        }

        if (live.Contains(root))
        {
            foreach (var album in deleted.Where(a => a.Path != root))
            {
                // its album and every album between back already, no photo of the trash below it – whatever the case: a storage that ignores it finds that
                // folder under this name too; a photo of it brings its album back itself –, its folder in the trash spelt exactly so, its place free
                var there = inTrash + album.Path[root.Length..];
                if (live.Contains(album.Path) || deleted.Any(d => album.Path.StartsWith(d.Path + "/", StringComparison.Ordinal) && !live.Contains(d.Path))
                    || await left.HoldsAsync(db, item, inTrash, there, ct))
                {
                    continue;
                }

                try
                {
                    var name = AlbumNames.FolderName(there);
                    if (!(await provider.ListAsync(AlbumNames.ParentOf(there), ct)).Any(e => e.IsFolder && string.Equals(e.Name, name, StringComparison.Ordinal))
                        || await provider.GetAsync(album.Path, ct) is not null)
                    {
                        continue;
                    }

                    change.Touch(album.Path);
                    await StorageFolders.EnsureAsync(provider, AlbumNames.ParentOf(album.Path), ct);
                    await provider.MoveAsync(there, album.Path, overwrite: false, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    StorageErrors.Log?.LogWarning("The album {Path} could not come back out of the trash: {Message}", album.Path, StorageErrors.Message(ex));
                    continue;
                }

                // the albums in its folder came with it
                foreach (var inside in deleted.Where(d => d == album || d.Path.StartsWith(album.Path + "/", StringComparison.Ordinal)))
                {
                    Revive(inside);
                }
            }
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// What one restore leaves in the trash folders of the album trashes it puts photos back from (<see cref="ReviveAlbumsAsync"/>): the paths of the items of
    /// such a trash folder read once and counted down as the items leave it – for each folder in it, how many items lie below it, compared without the case (a
    /// storage that ignores it finds the folder under either name). Asked for every photo of an album with albums inside until the last of them is back: read
    /// anew for each photo, a trash of 10,000 photos would read its paths 10,000 times. Items only ever leave a trash folder, so one another restore put back
    /// meanwhile is only counted too long – and that photo brought the albums above it back itself.
    /// </summary>
    private sealed class InTrash
    {
        private readonly Dictionary<string, Dictionary<string, int>> _folders = new(StringComparer.Ordinal);

        /// <summary>An item that left the trash folder (put back, or gone from it).</summary>
        public void Gone(TrashItem item)
        {
            if (TrashedAlbumOf(item) is not { InTrash: var inTrash } || !_folders.TryGetValue(inTrash, out var folders))
            {
                return;
            }

            foreach (var folder in FoldersOf(item.TrashPath, inTrash))
            {
                if (folders.TryGetValue(folder, out var count))
                {
                    if (count > 1)
                    {
                        folders[folder] = count - 1;
                    }
                    else
                    {
                        folders.Remove(folder);
                    }
                }
            }
        }

        /// <summary>Whether an item of the trash folder <paramref name="inTrash"/> other than <paramref name="item"/> (which has left it) lies below <paramref name="folder"/>.</summary>
        public async Task<bool> HoldsAsync(AppDbContext db, TrashItem item, string inTrash, string folder, CancellationToken ct)
        {
            if (!_folders.TryGetValue(inTrash, out var folders))
            {
                var paths = await db.TrashItems.AsNoTracking().Where(t => t.StorageId == item.StorageId && t.Id != item.Id && t.TrashPath.StartsWith(inTrash + "/"))
                    .Select(t => t.TrashPath).ToListAsync(ct);
                folders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var each in paths.SelectMany(p => FoldersOf(p, inTrash)))
                {
                    folders[each] = folders.GetValueOrDefault(each) + 1;
                }

                _folders[inTrash] = folders;
            }

            return folders.ContainsKey(folder);
        }

        /// <summary>The folders of a path in a trash folder, below the trash folder itself: <c>T/a/b/IMG.jpg</c> in <c>T</c> lies in <c>T/a</c> and <c>T/a/b</c>.</summary>
        private static IEnumerable<string> FoldersOf(string path, string inTrash)
        {
            for (var i = path.IndexOf('/', inTrash.Length + 1); i > 0; i = path.IndexOf('/', i + 1))
            {
                yield return path[..i];
            }
        }
    }

    /// <summary>The length of <see cref="Stamp"/>.</summary>
    private const int StampLength = 15;

    private const string StampFormat = "yyyyMMdd-HHmmss";

    /// <summary>The moment of a trash of an album, to the second: the name of its folder in the trash folder and the time of the records it deletes (<see cref="Stamp(DateTime)"/>).</summary>
    internal static DateTime Moment()
    {
        var now = DateTime.UtcNow;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
    }

    /// <summary>The name of a moment of the trash (<c>20261202-101500</c>).</summary>
    internal static string Stamp(DateTime moment) => moment.ToString(StampFormat, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The album whose trash took a file, as its path is now, its folder in the trash folder and the moment of that trash: <c>.matphoto-trash/20261202-101500
    /// Urlaube/Rom/IMG_1.jpg</c> that lay in <c>Urlaube/Rom/IMG_1.jpg</c> went with the album <c>Urlaube</c> into <c>.matphoto-trash/20261202-101500 Urlaube</c> on
    /// 2 December 2026 at 10:15:00 UTC – the time the records of the albums it took carry (<see cref="AlbumService.DeleteAsync"/>). Null for a photo trashed on
    /// its own (<c>.matphoto-trash/20261202-101500/Urlaube/Rom/IMG_1.jpg</c>, <see cref="MoveInAsync"/>). The place it goes back to follows a move of the albums
    /// above it (<see cref="AlbumService.MovePathsAsync"/>); what lies below the album trashed never moves.
    /// </summary>
    internal static (string Album, string InTrash, DateTime At)? TrashedAlbumOf(TrashItem item)
    {
        var parts = item.TrashPath.Split('/', 3);
        if (parts.Length < 3 || parts[0] != MediaFormats.TrashFolder || parts[1].Length <= StampLength + 1 || parts[1][StampLength] != ' '
            || !DateTime.TryParseExact(parts[1][..StampLength], StampFormat, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var at))
        {
            return null;
        }

        var inside = "/" + parts[2];
        return item.OriginalPath.Length > inside.Length && item.OriginalPath.EndsWith(inside, StringComparison.Ordinal)
            ? (item.OriginalPath[..^inside.Length], $"{parts[0]}/{parts[1]}", DateTime.SpecifyKind(at, DateTimeKind.Utc))
            : null;
    }

    /// <summary>So many files are deleted before the trash forgets them (<see cref="EmptyAsync"/>).</summary>
    private const int EmptyBatch = 25;

    /// <summary>
    /// Deletes every file of the trash of a library for good (only what MatPhoto moved there). Answers how many files. Once begun, it is finished, whoever still
    /// waits for the answer: a large trash on a NAS takes minutes, and a phone locked meanwhile must not leave photos listed whose files are gone.
    /// </summary>
    public static Task<LibraryChange<int>> EmptyAsync(AppDbContext db, StorageConnections connections, long userId, long storageId, CancellationToken ct = default)
        => EmptyAsync(db, connections, userId, storageId, long.MaxValue, ct);

    /// <summary>The same up to one item (<paramref name="newest"/>); the message of the answer names a file that could not be deleted.</summary>
    private static async Task<LibraryChange<int>> EmptyAsync(AppDbContext db, StorageConnections connections, long userId, long storageId, long newest, CancellationToken ct)
    {
        var found = await StorageAccess.FindAsync(db, userId, storageId, ct: ct);
        if (found is not { Storage.IsLibrary: true })
        {
            return LibraryChange<int>.Fail(ChangeStatus.NotFound);
        }

        if (found.Value.Role < AccessRole.Editor)
        {
            return LibraryChange<int>.Fail(ChangeStatus.Forbidden, Localization.Text.T("Marks.Error.ReadOnly"));
        }

        var provider = connections.Create(found.Value.Storage);
        var items = await db.TrashItems.AsNoTracking().Where(t => t.StorageId == storageId && t.Id <= newest).Select(t => new { t.Id, t.TrashPath, t.MediaId, t.FileName }).ToListAsync(ct);
        var finish = CancellationToken.None;
        var roots = new HashSet<string>(StringComparer.Ordinal);
        var deleted = 0;
        Exception? silent = null;
        string? failed = null;
        foreach (var batch in items.Chunk(EmptyBatch).TakeWhile(_ => silent is null))
        {
            var gone = new List<long>(batch.Length);
            foreach (var item in batch)
            {
                try
                {
                    // the storage held for this one file: "Wiederherstellen" puts a photo back or finds it gone, never half of both. Put back meanwhile, it is
                    // not in the trash any more
                    using var change = await LibraryChanges.BeginAsync(db, storageId, finish);
                    if (!await db.TrashItems.AnyAsync(t => t.Id == item.Id, finish))
                    {
                        continue;
                    }

                    await DeleteIfThereAsync(provider, item.TrashPath, finish);
                    await DeleteIfThereAsync(provider, XmpSidecar.SidecarOf(item.TrashPath), finish);
                    gone.Add(item.Id);
                    var parts = item.TrashPath.Split('/');
                    if (parts.Length > 2)
                    {
                        roots.Add($"{parts[0]}/{parts[1]}");
                    }
                }
                catch (Exception ex)
                {
                    StorageErrors.Write(log => log.LogWarning("{Path} could not be deleted from the trash: {Message}", item.TrashPath, StorageErrors.Message(ex)));
                    if (StorageErrors.Classify(ex).Code is StorageError.Unreachable or StorageError.Timeout)
                    {
                        silent = ex; // the storage is gone: thousands of files would each wait for their timeout
                        break;
                    }

                    failed ??= $"{item.FileName}: {StorageErrors.Message(ex)}";
                }
            }

            // written down as it goes, by ids: another emptying of the same trash meanwhile (an app that asked again) may have taken the rows already
            deleted += await db.TrashItems.Where(t => gone.Contains(t.Id)).ExecuteDeleteAsync(finish);

            // gone on purpose: the devices that backed them up never send them again
            await BackupService.EmptiedAsync(db, storageId, batch.Where(t => gone.Contains(t.Id)).Select(t => t.MediaId).OfType<long>().ToList(), finish);
        }

        ActivityLog.Add(db, userId, "trash", found.Value.Storage.Name, $"emptied: {deleted}", storageId: storageId);
        await db.SaveChangesAsync(finish);
        if (silent is not null)
        {
            return LibraryChange<int>.Failed(silent);
        }

        // the folders of the trash that hold nothing any more
        foreach (var root in roots)
        {
            try
            {
                if (await HoldsNoFilesAsync(provider, root, 0, finish))
                {
                    await provider.DeleteAsync(root, finish);
                }
            }
            catch (StorageException)
            {
                // left for a person to look at
            }
        }

        return new LibraryChange<int>(ChangeStatus.Ok, deleted, failed);
    }

    /// <summary>A path that is free in the storage and the library: <paramref name="path"/>, else <c>name (2).ext</c>, <c>name (3).ext</c> …</summary>
    internal static Task<string> FreePathAsync(AppDbContext db, IStorageProvider provider, long storageId, string path, CancellationToken ct)
        => FreePathAsync(db, provider, storageId, path, null, ct);

    /// <summary>The same, passing over a path <paramref name="refuse"/> does not want (<see cref="MediaActions.MoveSomeAsync"/>).</summary>
    internal static async Task<string> FreePathAsync(AppDbContext db, IStorageProvider provider, long storageId, string path, Func<string, Task<bool>>? refuse, CancellationToken ct)
    {
        var folder = AlbumNames.ParentOf(path);
        var name = AlbumNames.FolderName(path);
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var candidate = path;
        for (var n = 2; n < 10000; n++)
        {
            if (!await IsTakenAsync(db, provider, storageId, candidate, ct) && (refuse is null || !await refuse(candidate)))
            {
                return candidate;
            }

            var next = $"{stem} ({n}){extension}";
            candidate = folder.Length == 0 ? next : $"{folder}/{next}";
        }

        throw new StorageException(StorageError.Conflict);
    }

    /// <summary>Whether the storage has something under this path or the library knows a photo there.</summary>
    internal static async Task<bool> IsTakenAsync(AppDbContext db, IStorageProvider provider, long storageId, string path, CancellationToken ct)
        => await provider.GetAsync(path, ct) is not null || await db.Media.AnyAsync(m => m.StorageId == storageId && m.Path == path, ct);

    private static async Task DeleteIfThereAsync(IStorageProvider provider, string path, CancellationToken ct)
    {
        try
        {
            await provider.DeleteAsync(path, ct);
        }
        catch (StorageException ex) when (ex.Code == StorageError.NotFound)
        {
            // gone already
        }
    }

    private static async Task<bool> HoldsNoFilesAsync(IStorageProvider provider, string folder, int depth, CancellationToken ct)
    {
        if (depth > 32)
        {
            return false;
        }

        foreach (var entry in await provider.ListAsync(folder, ct))
        {
            if (!entry.IsFolder || !await HoldsNoFilesAsync(provider, entry.Path, depth + 1, ct))
            {
                return false;
            }
        }

        return true;
    }
}
