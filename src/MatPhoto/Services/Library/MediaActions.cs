using MatPhoto.Data;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>What happened to photos that were to be moved into the trash.</summary>
public sealed record TrashResult(int Moved, int Refused, IReadOnlyList<string> Errors);

/// <summary>
/// Changes of photos on their storage. MatPhoto never deletes a file for good: "Delete" moves it into the trash folder of its storage
/// (<c>.matphoto-trash/&lt;date&gt;/&lt;the path it had&gt;</c>, never scanned), from where it can be put back by hand. It needs the role Editor on the storage.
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
        var found = await StorageAccess.FindAsync(db, userId, storageId, ct: ct);
        if (found is not { Storage.IsLibrary: true })
        {
            return LibraryChange<IReadOnlyList<Media>>.Fail(ChangeStatus.NotFound);
        }

        if (found.Value.Role < AccessRole.Editor)
        {
            return LibraryChange<IReadOnlyList<Media>>.Fail(ChangeStatus.Forbidden, Localization.Text.T("Marks.Error.ReadOnly"));
        }

        if (AlbumService.CleanPath(albumPath, MediaFormats.ParseExcluded(found.Value.Storage.ExcludeFolders)) is not { } folder || ImportFolders.Holds(found.Value.Storage, folder))
        {
            return LibraryChange<IReadOnlyList<Media>>.Fail(ChangeStatus.Invalid, Localization.Text.T("Albums.Error.Folder"), "albumPath");
        }

        var provider = connections.Create(found.Value.Storage);

        // the album first: its folder and its record, with no scan comparing meanwhile (LibraryChanges)
        Album album;
        using (var change = await LibraryChanges.BeginAsync(db, storageId, ct))
        {
            if (await db.Media.CountAsync(m => m.StorageId == storageId && mediaIds.Contains(m.Id), ct) != mediaIds.Distinct().Count())
            {
                return LibraryChange<IReadOnlyList<Media>>.Fail(ChangeStatus.NotFound);
            }

            if (folder.Length > 0)
            {
                change.TouchAlbum(folder); // its album may be new: only its record, the files in it are not moved
            }

            try
            {
                await StorageFolders.EnsureAsync(provider, folder, ct);
                album = await AlbumService.EnsureRecordAsync(db, storageId, folder, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return LibraryChange<IReadOnlyList<Media>>.Fail(ChangeStatus.Failed, StorageErrors.Message(ex));
            }
        }

        var media = new List<Media>();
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
                var target = await TrashService.FreePathAsync(db, provider, storageId, into.Length == 0 ? m.FileName : $"{into}/{m.FileName}", CancellationToken.None);
                change.Touch(target);
                await MoveFileAsync(provider, m, target, album.Id, CancellationToken.None);
                if (m.LiveVideoId is { } videoId && (video = await db.Media.FirstOrDefaultAsync(x => x.Id == videoId, CancellationToken.None)) is not null)
                {
                    // the video keeps the name of its photo, so the two stay a Live Photo
                    var name = Path.GetFileNameWithoutExtension(m.FileName) + Path.GetExtension(video.FileName);
                    var videoTarget = await TrashService.FreePathAsync(db, provider, storageId, into.Length == 0 ? name : $"{into}/{name}", CancellationToken.None);
                    change.Touch(video.Path);
                    change.Touch(videoTarget);
                    await MoveFileAsync(provider, video, videoTarget, album.Id, CancellationToken.None);
                }

                ActivityLog.Add(db, userId, "move", m.FileName, $"{m.Path}", storageId: storageId, albumId: album.Id, mediaId: m.Id);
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

        // the pairs and the numbers once the storage is free again: they read every photo of the library
        await LibraryScanner.PairLivePhotosAsync(db, storageId, CancellationToken.None);
        await LibraryScanner.RecountAlbumsAsync(db, storageId, CancellationToken.None);
        if (errors.Count > 0)
        {
            return LibraryChange<IReadOnlyList<Media>>.Fail(ChangeStatus.Failed, string.Join(" ", errors));
        }

        return LibraryChange<IReadOnlyList<Media>>.Success(media);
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
