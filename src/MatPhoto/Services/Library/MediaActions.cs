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
        var media = await db.Media.Include(m => m.Storage).Where(m => mediaIds.Contains(m.Id)).ToListAsync(ct);
        var refused = mediaIds.Count - media.Count(m => writable.Contains(m.StorageId));
        var errors = new List<string>();
        var moved = 0;
        var stamp = TrashService.Stamp();
        var touched = new HashSet<long>();
        foreach (var group in media.Where(m => writable.Contains(m.StorageId)).GroupBy(m => m.StorageId))
        {
            var storage = group.First().Storage!;
            var provider = connections.Create(storage);
            var items = group.ToList();

            // the video of a Live Photo goes with its photo
            var liveIds = items.Where(m => m.LiveVideoId != null).Select(m => m.LiveVideoId!.Value).ToList();
            items.AddRange(await db.Media.Where(m => liveIds.Contains(m.Id) && !mediaIds.Contains(m.Id)).ToListAsync(ct));
            foreach (var m in items)
            {
                try
                {
                    await TrashService.MoveInAsync(db, provider, m, stamp, ct);
                    touched.Add(m.StorageId);
                    if (mediaIds.Contains(m.Id))
                    {
                        moved++;
                    }

                    ActivityLog.Add(db, userId, "trash", m.FileName, m.Path, storageId: m.StorageId, albumId: m.AlbumId, mediaId: m.Id);
                }
                catch (StorageException ex) when (ex.Code is StorageError.NotFound)
                {
                    m.UpdateState = SoftEntity.Deleted; // gone already: the library forgets it
                    moved++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Add($"{m.FileName}: {StorageErrors.Message(ex)}");
                }
            }
        }

        await db.SaveChangesAsync(ct);
        foreach (var storageId in touched)
        {
            await LibraryScanner.RecountAlbumsAsync(db, storageId, ct);
        }

        return new TrashResult(moved, refused, errors);
    }

    /// <summary>
    /// Moves photos of one library into an album of it (<paramref name="albumPath"/>, made when it is missing): the file, its sidecar and the video of a Live Photo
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

        if (AlbumService.CleanPath(albumPath) is not { } folder)
        {
            return LibraryChange<IReadOnlyList<Media>>.Fail(ChangeStatus.Invalid, Localization.Text.T("Albums.Error.Folder"), "albumPath");
        }

        var media = await db.Media.Where(m => m.StorageId == storageId && mediaIds.Contains(m.Id)).ToListAsync(ct);
        if (media.Count != mediaIds.Distinct().Count())
        {
            return LibraryChange<IReadOnlyList<Media>>.Fail(ChangeStatus.NotFound);
        }

        var provider = connections.Create(found.Value.Storage);
        Album album;
        try
        {
            await StorageFolders.EnsureAsync(provider, folder, ct);
            album = await AlbumService.EnsureRecordAsync(db, storageId, folder, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return LibraryChange<IReadOnlyList<Media>>.Fail(ChangeStatus.Failed, StorageErrors.Message(ex));
        }

        var videoIds = media.Where(m => m.LiveVideoId != null).Select(m => m.LiveVideoId!.Value).ToList();
        var videos = await db.Media.Where(m => videoIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
        var errors = new List<string>();
        foreach (var m in media)
        {
            if (AlbumNames.ParentOf(m.Path) == folder)
            {
                continue;
            }

            try
            {
                var target = await TrashService.FreePathAsync(db, provider, storageId, folder.Length == 0 ? m.FileName : $"{folder}/{m.FileName}", ct);
                await MoveFileAsync(provider, m, target, album.Id, ct);
                if (m.LiveVideoId is { } videoId && videos.TryGetValue(videoId, out var video))
                {
                    // the video keeps the name of its photo, so the two stay a Live Photo
                    var name = Path.GetFileNameWithoutExtension(m.FileName) + Path.GetExtension(video.FileName);
                    var videoTarget = await TrashService.FreePathAsync(db, provider, storageId, folder.Length == 0 ? name : $"{folder}/{name}", ct);
                    await MoveFileAsync(provider, video, videoTarget, album.Id, ct);
                }

                ActivityLog.Add(db, userId, "move", m.FileName, $"{m.Path}", storageId: storageId, albumId: album.Id, mediaId: m.Id);
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{m.FileName}: {StorageErrors.Message(ex)}");
            }
        }

        await LibraryScanner.PairLivePhotosAsync(db, storageId, ct);
        await LibraryScanner.RecountAlbumsAsync(db, storageId, ct);
        if (errors.Count > 0)
        {
            return LibraryChange<IReadOnlyList<Media>>.Fail(ChangeStatus.Failed, string.Join(" ", errors));
        }

        return LibraryChange<IReadOnlyList<Media>>.Success(media);
    }

    private static async Task MoveFileAsync(IStorageProvider provider, Media m, string target, long albumId, CancellationToken ct)
    {
        await provider.MoveAsync(m.Path, target, overwrite: false, ct);
        await MarkService.MoveSidecarAsync(provider, m.Path, target, ct);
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
