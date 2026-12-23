using MatPhoto.Data;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>What happened to photos that were to be moved into the trash.</summary>
public sealed record TrashResult(int Moved, int Refused, IReadOnlyList<string> Errors);

/// <summary>A photo that moved: the album it lay in before and the name it had there (what "Rückgängig" needs).</summary>
public sealed record MovedPhoto(long Id, long AlbumId, string Name);

/// <summary>What a move of photos did (<see cref="MediaActions.MoveSomeAsync"/>): the photos where they are now, those that moved with their place before, and why some did not.</summary>
public sealed record MoveResult(long AlbumId, IReadOnlyList<Media> Media, IReadOnlyList<MovedPhoto> Moved, IReadOnlyList<string> Errors);

/// <summary>
/// Changes of photos on their storage. MatPhoto never deletes a file for good: "Delete" moves it into the trash folder of its storage
/// (<c>.matphoto-trash/&lt;date&gt;/&lt;the path it had&gt;</c>, never scanned), from where it can be put back (<see cref="TrashService"/>). It needs the role Editor on the storage.
/// </summary>
public static class MediaActions
{
    public static async Task<TrashResult> TrashAsync(AppDbContext db, StorageConnections connections, long userId, IReadOnlyCollection<long> mediaIds, CancellationToken ct = default)
    {
        var writable = await StorageAccess.WritableIdsAsync(db, userId, ct);
        var found = await db.Media.AsNoTracking().Where(m => mediaIds.Contains(m.Id)).Select(m => new { m.Id, m.StorageId }).ToListAsync(ct);
        var refused = mediaIds.Count - found.Count(m => writable.Contains(m.StorageId));
        return await TrashOfLibrariesAsync(db, connections, userId, found.Where(m => writable.Contains(m.StorageId)).Select(m => (m.Id, m.StorageId)).ToList(), refused, null, ct);
    }

    /// <summary>
    /// The trash of photos somebody may change (<paramref name="userId"/>, null: the background, <see cref="RejectedService"/>): each photo is read again once its
    /// storage is held, and one that <paramref name="still"/> refuses then (a rejected photo taken back meanwhile) stays where it is and counts as refused.
    /// </summary>
    internal static async Task<TrashResult> TrashOfLibrariesAsync(AppDbContext db, StorageConnections connections, long? userId, IReadOnlyList<(long Id, long StorageId)> found,
        int refused, Func<Media, bool>? still, CancellationToken ct)
    {
        var errors = new List<string>();
        var moved = 0;
        var stamp = TrashService.Stamp();
        var touched = new HashSet<long>();
        var begun = false;
        foreach (var group in found.GroupBy(m => m.StorageId))
        {
            var storage = await db.Storages.AsNoTracking().FirstAsync(s => s.Id == group.Key, begun ? CancellationToken.None : ct); // once begun, every library
            var provider = connections.Create(storage);
            var ids = group.Select(m => m.Id).ToList();
            foreach (var id in ids)
            {
                // each photo – its file, its sidecar, the video of a Live Photo and their records – with no scan comparing meanwhile, the storage held for it
                // alone: another change or a scan of the storage waits for one photo, never for all of them. Once begun, it is finished, whoever stops waiting
                // (a file in the trash without its trash item could not be put back)
                using var change = await LibraryChanges.BeginAsync(db, group.Key, begun ? CancellationToken.None : ct);
                begun = true;

                // the record as it is now that the storage is held: a move of its album that held it before changed its path – read before, the trash would
                // look for the file where it was, find nothing and forget the record (the photo back as a new one at the next scan, its favourites, lists and
                // people lost); trashed meanwhile, it is gone already
                var photo = await db.Media.FirstOrDefaultAsync(m => m.Id == id, CancellationToken.None);
                if (photo is null)
                {
                    moved++;
                    continue;
                }

                if (still is not null && !still(photo))
                {
                    refused++;
                    continue;
                }

                // the video of a Live Photo goes with its photo
                var items = new List<Media> { photo };
                if (photo.LiveVideoId is { } videoId && !ids.Contains(videoId) && await db.Media.FirstOrDefaultAsync(m => m.Id == videoId, CancellationToken.None) is { } video)
                {
                    items.Add(video);
                }

                foreach (var m in items)
                {
                    change.Touch(m.Path);
                    try
                    {
                        await TrashService.MoveInAsync(db, provider, m, stamp, CancellationToken.None);
                        touched.Add(m.StorageId);
                        if (m == photo)
                        {
                            moved++;
                        }

                        ActivityLog.Add(db, userId, "trash", m.FileName, m.Path, storageId: m.StorageId, albumId: m.AlbumId, mediaId: m.Id);
                    }
                    catch (StorageException ex) when (ex.Code is StorageError.NotFound)
                    {
                        // not where its record says, read while nothing of MatPhoto moves it: gone already, the library forgets it
                        m.UpdateState = SoftEntity.Deleted;
                        if (m == photo)
                        {
                            moved++;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        errors.Add($"{m.FileName}: {StorageErrors.Message(ex)}");
                    }
                }

                await db.SaveChangesAsync(CancellationToken.None);

                // saved, the records of this photo, its trash items and log entries are let go: every save looks at everything tracked, and a trash of thousands of
                // photos would look at all those before it again and again (minutes, as MoveAsync and TrashService.RestoreAsync let go of theirs)
                foreach (var entry in db.ChangeTracker.Entries()
                    .Where(e => e.State == EntityState.Unchanged && (e.Entity is TrashItem or Activity || (e.Entity is Media x && items.Contains(x)))).ToList())
                {
                    entry.State = EntityState.Detached;
                }
            }
        }

        // the numbers of the albums follow what went, whoever stopped waiting: the photos of a trash the person left are in the trash all the same (an emptied
        // album would keep its count and its dates until the next scan)
        var finish = begun ? CancellationToken.None : ct;
        await db.SaveChangesAsync(finish);
        foreach (var storageId in touched)
        {
            await LibraryScanner.RecountAlbumsAsync(db, storageId, finish);
        }

        return new TrashResult(moved, refused, errors);
    }

    /// <summary>
    /// Moves photos of one library into an album of it (<paramref name="albumPath"/>, made when it is missing; never a folder a scan skips, the storage's excluded
    /// ones too – the photos would be gone after the next scan): the file, its sidecar and the video of a Live Photo
    /// move, the records keep their ids (favourites, lists and the marks stay). A name that is taken in the album gets " (2)". Answers the photos where they are now.
    /// </summary>
    public static async Task<LibraryChange<IReadOnlyList<Media>>> MoveAsync(AppDbContext db, StorageConnections connections, long userId, long storageId,
        IReadOnlyCollection<long> mediaIds, string? albumPath, CancellationToken ct = default)
    {
        var moved = await MoveSomeAsync(db, connections, userId, storageId, mediaIds, albumPath, null, null, ct);
        await CountAsync(db, storageId, moved);
        return !moved.Ok ? LibraryChange<IReadOnlyList<Media>>.Fail(moved.Status, moved.Message, moved.Field)
            : moved.Value!.Errors.Count > 0 ? LibraryChange<IReadOnlyList<Media>>.Fail(ChangeStatus.Failed, string.Join(" ", moved.Value.Errors))
            : LibraryChange<IReadOnlyList<Media>>.Success(moved.Value.Media);
    }

    /// <summary>The pairs and the numbers of a library after <see cref="MoveSomeAsync"/>, once its storage is free again: they read every photo of the library.</summary>
    internal static async Task CountAsync(AppDbContext db, long storageId, LibraryChange<MoveResult> moved)
    {
        if (moved.Ok)
        {
            await LibraryScanner.PairLivePhotosAsync(db, storageId, CancellationToken.None);
            await LibraryScanner.RecountAlbumsAsync(db, storageId, CancellationToken.None);
        }
    }

    /// <summary>
    /// THE move of photos (<see cref="MoveAsync"/> of the apps and the moves of the web, <see cref="AlbumService.MoveToAsync"/>): what moved, where each photo lay
    /// before, and what could not move. The album by its path, or by its id (<paramref name="albumId"/>: one that is there, never made again when it is gone).
    /// <paramref name="names"/>: the photos go back, each under the name it had. The caller counts afterwards (<see cref="CountAsync"/>), once for several moves.
    /// </summary>
    internal static async Task<LibraryChange<MoveResult>> MoveSomeAsync(AppDbContext db, StorageConnections connections, long userId, long storageId,
        IReadOnlyCollection<long> mediaIds, string? albumPath, long? albumId, IReadOnlyDictionary<long, string>? names, CancellationToken ct)
    {
        var found = await StorageAccess.FindAsync(db, userId, storageId, ct: ct);
        if (found is not { Storage.IsLibrary: true })
        {
            return LibraryChange<MoveResult>.Fail(ChangeStatus.NotFound);
        }

        if (found.Value.Role < AccessRole.Editor)
        {
            return LibraryChange<MoveResult>.Fail(ChangeStatus.Forbidden, Localization.Text.T("Marks.Error.ReadOnly"));
        }

        // an album by its id has its path as the scan recorded it, whatever its name; a path of an app is checked
        var named = albumId is { } known
            ? await db.Albums.AsNoTracking().Where(a => a.Id == known && a.StorageId == storageId).Select(a => a.Path).FirstOrDefaultAsync(ct)
            : await AlbumService.ResolvePathAsync(db, storageId, albumPath, MediaFormats.ParseExcluded(found.Value.Storage.ExcludeFolders), ct);
        if (named is null && albumId is not null)
        {
            return LibraryChange<MoveResult>.Fail(ChangeStatus.NotFound, Localization.Text.T("Albums.Error.Gone"));
        }

        if (named is not { } folder || ImportFolders.Holds(found.Value.Storage, folder))
        {
            return LibraryChange<MoveResult>.Fail(ChangeStatus.Invalid, Localization.Text.T("Albums.Error.Folder"), "albumPath");
        }

        var provider = connections.Create(found.Value.Storage);

        // the album first: its folder and its record, with no scan comparing meanwhile (LibraryChanges)
        Album album;
        using (var change = await LibraryChanges.BeginAsync(db, storageId, ct))
        {
            if (await db.Media.CountAsync(m => m.StorageId == storageId && mediaIds.Contains(m.Id), ct) != mediaIds.Distinct().Count())
            {
                return LibraryChange<MoveResult>.Fail(ChangeStatus.NotFound);
            }

            if (folder.Length > 0)
            {
                change.TouchAlbum(folder); // its album may be new: only its record, the files in it are not moved
            }

            try
            {
                if (albumId is { } id && !await db.Albums.AnyAsync(a => a.Id == id && a.Path == folder, ct))
                {
                    // renamed or trashed while this waited for the storage: not made again at its old place
                    return LibraryChange<MoveResult>.Fail(ChangeStatus.Conflict, Localization.Text.T("Api.Error.Conflict"));
                }

                await StorageFolders.EnsureAsync(provider, folder, ct);
                album = await AlbumService.EnsureRecordAsync(db, storageId, folder, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return LibraryChange<MoveResult>.Fail(ChangeStatus.Failed, StorageErrors.Message(ex));
            }
        }

        var media = new List<Media>();
        var moved = new List<MovedPhoto>();
        var errors = new List<string>();
        foreach (var id in mediaIds.Distinct())
        {
            // each photo – its file, its sidecar, the video of a Live Photo and their records – with no scan comparing meanwhile, the storage held for it alone:
            // another change or a scan of the storage waits for one photo, never for all of them. Once begun, it is finished: a file moved, its record follows
            using var change = await LibraryChanges.BeginAsync(db, storageId, CancellationToken.None);

            // the record and the album as they are now that the storage is held: a move of an album that held it before changed their paths – read before, the
            // file would be looked for where it was and fail "not found" (see TrashAsync); the photo goes into the album where it is now. Trashed meanwhile, the
            // photo or the album: that was changed meanwhile
            var m = await db.Media.FirstOrDefaultAsync(x => x.Id == id && x.StorageId == storageId, CancellationToken.None);
            if (m is null)
            {
                errors.Add(Localization.Text.T("Api.Error.Conflict"));
                continue;
            }

            media.Add(m);
            var into = await db.Albums.Where(a => a.Id == album.Id).Select(a => a.Path).FirstOrDefaultAsync(CancellationToken.None);
            if (into is null || AlbumNames.ParentOf(m.Path) == into)
            {
                if (into is null)
                {
                    errors.Add($"{m.FileName}: {Localization.Text.T("Api.Error.Conflict")}");
                }

                db.Entry(m).State = EntityState.Detached;
                continue;
            }

            change.Touch(m.Path);
            Media? video = null;
            try
            {
                var before = new MovedPhoto(m.Id, m.AlbumId, m.FileName);
                var file = names?.GetValueOrDefault(m.Id) is { } old && IsNameOf(old, m.FileName) ? old : m.FileName;

                // the video of a Live Photo keeps the name of its photo, so the two stay one: a name free for both. And never the name of a short video that is there
                // alone: the two would become a Live Photo, that video gone from the grid and into the trash with the photo
                video = m.LiveVideoId is { } videoId ? await db.Media.FirstOrDefaultAsync(x => x.Id == videoId, CancellationToken.None) : null;
                var target = await TrashService.FreePathAsync(db, provider, storageId, into.Length == 0 ? file : $"{into}/{file}",
                    async path => (video is not null && await TrashService.IsTakenAsync(db, provider, storageId, Beside(path, video), CancellationToken.None))
                        || (names is null && await PairsWithOtherAsync(db, album.Id, m, path)), CancellationToken.None);
                change.Touch(target);
                await MoveFileAsync(provider, m, target, album.Id, CancellationToken.None);
                moved.Add(before);

                // the log also says which albums a person used last (AlbumService.Choices): a photo that goes back uses none
                ActivityLog.Add(db, userId, "move", m.FileName, $"{m.Path}", storageId: storageId, albumId: names is null ? album.Id : null, mediaId: m.Id);
                if (video is not null)
                {
                    var videoTarget = Beside(target, video);
                    change.Touch(video.Path);
                    change.Touch(videoTarget);
                    await MoveFileAsync(provider, video, videoTarget, album.Id, CancellationToken.None);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{m.FileName}: {StorageErrors.Message(ex)}");
            }

            // what moved has its record follow, also a photo whose video then failed; the next photo reads its records anew (another change may come between)
            await db.SaveChangesAsync(CancellationToken.None);
            db.Entry(m).State = EntityState.Detached;
            if (video is not null)
            {
                db.Entry(video).State = EntityState.Detached;
            }
        }

        return LibraryChange<MoveResult>.Success(new MoveResult(album.Id, media, moved, errors));
    }

    /// <summary>
    /// Whether a photo may get the name <paramref name="old"/> back: the one a move made <paramref name="now"/> of (<c>IMG_1 (2).jpg</c> of <c>IMG_1.jpg</c>), or its own.
    /// </summary>
    internal static bool IsNameOf(string old, string now)
    {
        var (was, isNow) = (Path.GetFileNameWithoutExtension(old), Path.GetFileNameWithoutExtension(now));
        return was.Length > 0 && !old.AsSpan().ContainsAny('/', '\\') && string.Equals(Path.GetExtension(old), Path.GetExtension(now), StringComparison.Ordinal)
            && (was == isNow || (isNow.StartsWith(was + " (", StringComparison.Ordinal) && isNow.EndsWith(')') && isNow[(was.Length + 2)..^1] is { Length: > 0 } n && n.All(char.IsAsciiDigit)));
    }

    /// <summary>The path of the video of a Live Photo beside its photo: the same name with its own extension.</summary>
    private static string Beside(string photo, Media video) => photo[..^Path.GetExtension(photo).Length] + Path.GetExtension(video.FileName);

    /// <summary>Whether a photo under this name would become a Live Photo with a video of the album that is none (or a short video with a photo there).</summary>
    private static async Task<bool> PairsWithOtherAsync(AppDbContext db, long albumId, Media m, string path)
    {
        if (m.Type == MediaType.Video && m.DurationMs > LibraryScanner.LiveVideoMs)
        {
            return false;
        }

        var stem = Path.GetFileNameWithoutExtension(path);
        var start = stem.ToLowerInvariant() + ".";
        var there = db.Media.AsNoTracking().Where(x => x.AlbumId == albumId && x.FileName.ToLower().StartsWith(start));
        there = m.Type == MediaType.Video ? there.Where(x => x.Type == MediaType.Photo)
            : there.Where(x => x.Type == MediaType.Video && (x.Traits & MediaTraits.LiveVideo) == 0 && (x.DurationMs == null || x.DurationMs <= LibraryScanner.LiveVideoMs));
        return (await there.Select(x => x.FileName).ToListAsync()).Exists(n => string.Equals(Path.GetFileNameWithoutExtension(n), stem, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task MoveFileAsync(IStorageProvider provider, Media m, string target, long albumId, CancellationToken ct)
    {
        await provider.MoveAsync(m.Path, target, overwrite: false, ct);
        await MarkService.MoveSidecarAsync(provider, m.Path, target, ct, m.Type);
        m.Path = target;
        m.FileName = AlbumNames.FolderName(target);
        m.AlbumId = albumId;
        if (await provider.GetAsync(XmpSidecar.SidecarOf(target), ct) is { } sidecar)
        {
            m.SidecarSize = sidecar.Size;
            m.SidecarModified = DateTime.SpecifyKind(sidecar.Modified, DateTimeKind.Utc);
        }
    }
}
