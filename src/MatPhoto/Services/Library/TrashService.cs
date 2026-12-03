using MatPhoto.Data;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>
/// The trash of a library: what MatPhoto moved into the trash folder of a storage (<c>.matphoto-trash/&lt;time&gt;/&lt;the path it had&gt;</c>, never scanned) is
/// recorded (<see cref="TrashItem"/>), so it can be listed and put back where it was – its record comes back with it, with its id, favourites and lists. Emptying the
/// trash is the one place where MatPhoto deletes files for good, and only those it moved there itself, when an Editor asks for it.
/// </summary>
public static class TrashService
{
    /// <summary>The name of one moment of the trash (<c>20261202-101500</c>).</summary>
    public static string Stamp() => DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Moves a file and its sidecar into the trash folder and records it; the record of the photo is deleted softly (not saved yet).</summary>
    internal static async Task MoveInAsync(AppDbContext db, IStorageProvider provider, Media media, string stamp, CancellationToken ct)
    {
        var target = $"{MediaFormats.TrashFolder}/{stamp}/{media.Path}";
        await StorageFolders.EnsureAsync(provider, AlbumNames.ParentOf(target), ct);
        await provider.MoveAsync(media.Path, target, overwrite: false, ct);
        var sidecar = await MarkService.MoveSidecarAsync(provider, media.Path, target, ct);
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
        return await db.TrashItems.AsNoTracking()
            .Where(t => t.StorageId == storageId && !db.Media.IgnoreQueryFilters().Any(m => m.LiveVideoId == t.MediaId && db.TrashItems.Any(o => o.MediaId == m.Id)))
            .OrderByDescending(t => t.CreateDate).ThenBy(t => t.OriginalPath).ToListAsync(ct);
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
        var items = await db.TrashItems.Where(t => t.StorageId == storageId && ids.Contains(t.Id)).ToListAsync(ct);

        // the video of a Live Photo comes back with its photo
        var mediaIds = items.Where(t => t.MediaId != null).Select(t => t.MediaId!.Value).ToList();
        var videos = await db.Media.IgnoreQueryFilters().Where(m => mediaIds.Contains(m.Id) && m.LiveVideoId != null).Select(m => m.LiveVideoId!.Value).ToListAsync(ct);
        items.AddRange(await db.TrashItems.Where(t => t.StorageId == storageId && t.MediaId != null && videos.Contains(t.MediaId.Value) && !ids.Contains(t.Id)).ToListAsync(ct));

        var restored = new List<Media>();
        var errors = new List<string>();
        foreach (var item in items)
        {
            try
            {
                if (await RestoreOneAsync(db, provider, item, ct) is { } media)
                {
                    restored.Add(media);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{item.FileName}: {StorageErrors.Message(ex)}");
            }
        }

        await db.SaveChangesAsync(ct);
        await LibraryScanner.PairLivePhotosAsync(db, storageId, ct);
        await LibraryScanner.RecountAlbumsAsync(db, storageId, ct);
        if (errors.Count > 0 && restored.Count == 0)
        {
            return LibraryChange<IReadOnlyList<Media>>.Fail(ChangeStatus.Failed, string.Join(" ", errors));
        }

        var shown = restored.Where(m => (m.Traits & MediaTraits.LiveVideo) == 0).ToList();
        return LibraryChange<IReadOnlyList<Media>>.Success(shown);
    }

    private static async Task<Media?> RestoreOneAsync(AppDbContext db, IStorageProvider provider, TrashItem item, CancellationToken ct)
    {
        if (await provider.GetAsync(item.TrashPath, ct) is not { IsFolder: false })
        {
            db.TrashItems.Remove(item); // gone from the trash folder (deleted by hand)
            return null;
        }

        var target = await FreePathAsync(db, provider, item.StorageId, item.OriginalPath, ct);
        var folder = AlbumNames.ParentOf(target);
        await StorageFolders.EnsureAsync(provider, folder, ct);
        await provider.MoveAsync(item.TrashPath, target, overwrite: false, ct);
        if (await provider.GetAsync(XmpSidecar.SidecarOf(item.TrashPath), ct) is { IsFolder: false })
        {
            await provider.MoveAsync(XmpSidecar.SidecarOf(item.TrashPath), XmpSidecar.SidecarOf(target), overwrite: true, ct);
        }

        var album = await AlbumService.EnsureRecordAsync(db, item.StorageId, folder, ct);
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
        if (await provider.GetAsync(target, ct) is { } entry)
        {
            media.FileModified = DateTime.SpecifyKind(entry.Modified, DateTimeKind.Utc);
        }

        return media;
    }

    /// <summary>Deletes every file of the trash of a library for good (only what MatPhoto moved there). Answers how many files.</summary>
    public static async Task<LibraryChange<int>> EmptyAsync(AppDbContext db, StorageConnections connections, long userId, long storageId, CancellationToken ct = default)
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
        var items = await db.TrashItems.Where(t => t.StorageId == storageId).ToListAsync(ct);
        var roots = new HashSet<string>(StringComparer.Ordinal);
        var deleted = 0;
        foreach (var item in items)
        {
            try
            {
                await DeleteIfThereAsync(provider, item.TrashPath, ct);
                await DeleteIfThereAsync(provider, XmpSidecar.SidecarOf(item.TrashPath), ct);
                db.TrashItems.Remove(item);
                deleted++;
                var parts = item.TrashPath.Split('/');
                if (parts.Length > 2)
                {
                    roots.Add($"{parts[0]}/{parts[1]}");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                StorageErrors.Log?.LogWarning("{Path} could not be deleted from the trash: {Message}", item.TrashPath, StorageErrors.Message(ex));
            }
        }

        ActivityLog.Add(db, userId, "trash", found.Value.Storage.Name, $"emptied: {deleted}", storageId: storageId);
        await db.SaveChangesAsync(ct);

        // the folders of the trash that hold nothing any more
        foreach (var root in roots)
        {
            try
            {
                if (await HoldsNoFilesAsync(provider, root, 0, ct))
                {
                    await provider.DeleteAsync(root, ct);
                }
            }
            catch (StorageException)
            {
                // left for a person to look at
            }
        }

        return LibraryChange<int>.Success(deleted);
    }

    /// <summary>A path that is free in the storage and the library: <paramref name="path"/>, else <c>name (2).ext</c>, <c>name (3).ext</c> …</summary>
    internal static async Task<string> FreePathAsync(AppDbContext db, IStorageProvider provider, long storageId, string path, CancellationToken ct)
    {
        var folder = AlbumNames.ParentOf(path);
        var name = AlbumNames.FolderName(path);
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var candidate = path;
        for (var n = 2; n < 10000; n++)
        {
            var taken = await provider.GetAsync(candidate, ct) is not null || await db.Media.AnyAsync(m => m.StorageId == storageId && m.Path == candidate, ct);
            if (!taken)
            {
                return candidate;
            }

            var next = $"{stem} ({n}){extension}";
            candidate = folder.Length == 0 ? next : $"{folder}/{next}";
        }

        throw new StorageException(StorageError.Conflict);
    }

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
