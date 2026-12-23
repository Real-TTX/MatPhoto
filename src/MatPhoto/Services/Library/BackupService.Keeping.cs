using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>
/// "I have it" is said only for a file that is there: what a device relies on is looked at when the server is about to rely on it, and once a day with the scan;
/// the only copy another device relies on never goes into the trash with a device or a discarded file.
/// </summary>
public static partial class BackupService
{
    /// <summary>How often the scan of a library looks whether the files of the devices are still there.</summary>
    public static readonly TimeSpan CheckEvery = TimeSpan.FromDays(1);

    /// <summary>
    /// The hidden file in the import folder that says "this is the library" once every file known was there: a share that is not mounted, whose folder looks
    /// empty, has none.
    /// </summary>
    internal const string PlaceFile = ".matphoto-place";

    /// <summary>The files of the storages as they are now, a provider for each storage.</summary>
    internal sealed class StoredFiles(AppDbContext db, StorageConnections connections)
    {
        private readonly Dictionary<long, IStorageProvider?> _providers = [];

        /// <summary>Whether a file is there whole; null when its storage does not say (not reachable, no right): that proves nothing.</summary>
        public async Task<bool?> HasAsync(long storageId, string path, long size, CancellationToken ct)
        {
            if (!_providers.TryGetValue(storageId, out var provider))
            {
                var storage = await db.Storages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == storageId, ct);
                _providers[storageId] = provider = storage is null ? null : connections.Create(storage);
            }

            if (provider is null)
            {
                return false;
            }

            try
            {
                return IsWhole(provider, await provider.GetAsync(path, ct), size);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// A file of that size (below 0: of any). An FTP or WebDAV server may name none: it is believed; on any other storage an empty file is one that lost its bytes
    /// (the power went before the disk had them).
    /// </summary>
    internal static bool IsWhole(IStorageProvider provider, StorageEntry? entry, long size)
        => entry is { IsFolder: false } && (entry.Size > 0 ? size < 0 || entry.Size == size : size == 0 || provider.Kind is StorageKind.Ftp or StorageKind.WebDav);

    /// <summary>Whether a file of a device rests on a file of its own or of a waiting twin, not on a photo of the library.</summary>
    private static bool RestsOnFile(BackupItem item) => item.Path is not null && (item.State == BackupState.Waiting || (item.State == BackupState.There && item.MediaId is null));

    /// <summary>
    /// Whether what the record of a file says still holds: its waiting file (or that of its twin) is there or an import moves it just now, its photo is in a library
    /// the person may change – or was trashed there on purpose –, or it lies where an import put it and no scan recorded it yet. A storage that does not answer
    /// proves nothing: the record stands.
    /// </summary>
    private static async Task<bool> StillThereAsync(AppDbContext db, StoredFiles files, long[] writable, BackupItem item, CancellationToken ct)
    {
        if (item.State == BackupState.Discarded)
        {
            return true;
        }

        if (item.StorageId is { } storageId && item.Path is { } path && writable.Contains(storageId)
            && (await files.HasAsync(storageId, path, item.Size, ct) != false || (item.State == BackupState.Waiting && await IsHeldAsync(db, storageId, path, ct))))
        {
            return true;
        }

        return item.State != BackupState.Waiting
            && (await LibraryCopyAsync(db, files, writable, item.ContentHash, item.Size, item.MediaId, sure: false, ct) is not null
                || await OnPurposeAsync(db, writable, [item], ct) is { Count: > 0 });
    }

    /// <summary>
    /// Whether an import that runs holds a file of an import folder: it may have moved it already, its record follows at its end. A review has moved nothing yet
    /// (and may stay open for ever): a file missing there is gone.
    /// </summary>
    private static Task<bool> IsHeldAsync(AppDbContext db, long storageId, string path, CancellationToken ct)
        => db.ImportItems.AnyAsync(i => i.SourcePath == path && i.ImportSession!.SourceStorageId == storageId && i.ImportSession.Inbox
            && i.ImportSession.State == ImportState.Importing, ct);

    /// <summary>
    /// Whether a name in an import folder stands for another file although none is there: one an import moved into its album a moment ago (recorded here until that
    /// import ends; not the record <paramref name="own"/>), or one of an import that has not ended which is gone from the storage. A new file of that name would be
    /// taken for it.
    /// </summary>
    private static async Task<bool> IsTakenAsync(AppDbContext db, long storageId, string path, string hash, long own, CancellationToken ct)
        => await db.BackupItems.AnyAsync(b => b.StorageId == storageId && b.State == BackupState.Waiting && b.Path == path && b.Id != own, ct)
            || await db.ImportItems.AnyAsync(i => i.SourcePath == path && i.ContentHash != hash && i.ImportSession!.SourceStorageId == storageId && i.ImportSession.Inbox
                && ImportFolders.Active.Contains(i.ImportSession.State), ct);

    /// <summary>
    /// A photo of a content in the libraries the person may change whose file is there (<paramref name="sure"/>: its storage said so; else one that does not
    /// answer is believed), or the photo <paramref name="mediaId"/> whatever it holds now; null when there is none.
    /// </summary>
    private static async Task<(long Id, long StorageId, MediaTraits Traits)?> LibraryCopyAsync(AppDbContext db, StoredFiles files, long[] writable, string hash, long size, long? mediaId,
        bool sure, CancellationToken ct)
    {
        var copies = await db.Media.Where(m => writable.Contains(m.StorageId) && ((m.ContentHash == hash && m.Size == size) || m.Id == mediaId)).OrderBy(m => m.Id)
            .Select(m => new { m.Id, m.StorageId, m.Path, m.Traits }).ToListAsync(ct);
        foreach (var copy in copies)
        {
            // one found by its content has its size, or another photo took its place since the last scan
            var there = await files.HasAsync(copy.StorageId, copy.Path, copy.Id == mediaId ? -1 : size, ct);
            if (there == true || (there is null && !sure))
            {
                return (copy.Id, copy.StorageId, copy.Traits);
            }
        }

        return null;
    }

    /// <summary>
    /// The files whose photo a person trashed: it lies in the trash of the library, or the trash was emptied since (the log names the photo – or an album it lay in – at
    /// the moment its record was deleted; a photo a scan missed was not trashed).
    /// </summary>
    private static async Task<HashSet<long>> OnPurposeAsync(AppDbContext db, long[] writable, IReadOnlyCollection<BackupItem> items, CancellationToken ct)
    {
        var hashes = items.Select(b => b.ContentHash).Where(h => h.Length > 0).Distinct().ToList();
        var ids = items.Where(b => b.MediaId is not null).Select(b => b.MediaId!.Value).Distinct().ToList();
        var trashed = await db.Media.IgnoreQueryFilters()
            .Where(m => m.UpdateState == SoftEntity.Deleted && writable.Contains(m.StorageId) && (hashes.Contains(m.ContentHash) || ids.Contains(m.Id))
                && (db.TrashItems.Any(t => t.MediaId == m.Id)
                    || db.Activities.Any(a => ((a.Action == "trash" && a.MediaId == m.Id) || (a.Action == "album" && a.Detail == "trash"
                            && db.Albums.IgnoreQueryFilters().Any(b => b.Id == a.AlbumId && m.Path.StartsWith(b.Path + "/"))))
                        && a.OccurredDate >= m.UpdateDate.AddMinutes(-1) && a.OccurredDate <= m.UpdateDate.AddMinutes(1))))
            .Select(m => new { m.Id, m.ContentHash, m.Size }).ToListAsync(ct);
        return items.Where(b => trashed.Any(t => t.Id == b.MediaId || (t.ContentHash == b.ContentHash && t.Size == b.Size))).Select(b => b.Id).ToHashSet();
    }

    // ---- the daily look ------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Looks whether what the devices have in a library is still there, and lets go of what is not, so they send it again (<c>known</c> answers unknown, the
    /// numbers go down): waiting files by their paths, sorted ones by a photo of their content in the library – also one trashed on purpose. A file somebody put
    /// into an album by hand becomes imported. <b>A place that looks empty proves nothing</b>: a file counts as missing only when the hidden file of this place
    /// is there (<see cref="PlaceFile"/>, written once everything known was found), or something the server knew before that file came. A storage that does not
    /// answer ends the look (the error is the caller's). Answers how many it let go.
    /// </summary>
    public static async Task<int> CheckAsync(AppDbContext db, StorageConnections connections, Storage storage, CancellationToken ct = default)
    {
        if (storage.IsReadOnly)
        {
            return 0;
        }

        var items = await db.BackupItems.AsNoTracking().Include(b => b.Device).Where(b => b.StorageId == storage.Id && b.State != BackupState.Discarded).OrderBy(b => b.Id).ToListAsync(ct);
        if (items.Count == 0)
        {
            return 0;
        }

        var provider = connections.Create(storage);
        var found = new Dictionary<string, StorageEntry>(StringComparer.Ordinal);
        foreach (var folder in items.Where(RestsOnFile).Select(b => AlbumNames.ParentOf(b.Path!)).Distinct(StringComparer.Ordinal))
        {
            try
            {
                foreach (var entry in await provider.ListAsync(folder, ct))
                {
                    found[entry.Path] = entry;
                }
            }
            catch (StorageException ex) when (ex.Code == StorageError.NotFound)
            {
                // the folder is not there: neither are its files
            }
        }

        await ImportFolders.RemovePartsAsync(provider, found.Values, ct);

        // what is not where its record says, and what no photo of the libraries of its person holds
        var missing = items.Where(b => RestsOnFile(b) && !IsWhole(provider, found.GetValueOrDefault(b.Path!), b.Size)).ToList();
        var writable = new Dictionary<long, long[]>();
        foreach (var userId in items.Select(b => b.Device!.UserId).Distinct())
        {
            writable[userId] = await StorageAccess.WritableIdsAsync(db, userId, ct);
            foreach (var chunk in items.Where(b => b.Device!.UserId == userId && !RestsOnFile(b)).Chunk(500))
            {
                var recorded = await RecordedAsync(db, writable[userId], chunk, ct);
                var rest = chunk.Where(b => !recorded.Contains(b.Id)).ToList();
                var onPurpose = rest.Count == 0 ? [] : await OnPurposeAsync(db, writable[userId], rest, ct);
                missing.AddRange(rest.Where(b => !onPurpose.Contains(b.Id)));
            }
        }

        // the proof that this is the library, not the empty folder of a share that is not mounted: its hidden file, or something known longer than the file missing
        var place = ImportFolders.PathOf(storage) is { } inbox ? $"{inbox}/{PlaceFile}" : null;
        var proved = place is not null && await provider.GetAsync(place, ct) is not null;
        var gone = missing.Select(b => b.Id).ToHashSet();
        var known = items.Where(b => RestsOnFile(b) && !gone.Contains(b.Id)).Select(b => (DateTime?)b.CreateDate).Min();
        var photo = await OldestThereAsync(db, provider, storage.Id, ct);
        var oldest = known is null || photo < known ? photo ?? known : known;
        var left = 0;
        var letGo = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in missing)
        {
            if (!proved && !(oldest < item.CreateDate))
            {
                left++;
                continue;
            }

            if (await LetGoAsync(db, connections, storage, writable[item.Device!.UserId], item, ct))
            {
                letGo[item.Device.Name] = letGo.GetValueOrDefault(item.Device.Name) + 1;
            }
        }

        foreach (var (name, count) in letGo)
        {
            ActivityLog.Add(db, null, "device", name, $"{count} files gone from the storage", storageId: storage.Id);
        }

        await db.SaveChangesAsync(ct);
        if (!proved && place is not null && left == 0 && oldest is not null)
        {
            await WritePlaceAsync(provider, place, ct);
        }

        return letGo.Values.Sum();
    }

    /// <summary>
    /// Since when MatPhoto knows the oldest photo of the library whose file is there now, looked for among the first ones; null when none of them is. The records
    /// alone prove nothing: a share that goes away after the scan listed it leaves them all.
    /// </summary>
    private static async Task<DateTime?> OldestThereAsync(AppDbContext db, IStorageProvider provider, long storageId, CancellationToken ct)
    {
        foreach (var photo in await db.Media.Where(m => m.StorageId == storageId).OrderBy(m => m.CreateDate).ThenBy(m => m.Id).Select(m => new { m.Path, m.CreateDate }).Take(20).ToListAsync(ct))
        {
            if (await provider.GetAsync(photo.Path, ct) is { IsFolder: false })
            {
                return photo.CreateDate;
            }
        }

        return null;
    }

    /// <summary>
    /// One file that was missing, looked at again while the storage is held (a rename of the import folder, a file discarded, an import that runs change the file
    /// and its record together): it becomes the photo or the waiting twin that has its content, else its record goes. False when it is there after all.
    /// </summary>
    private static async Task<bool> LetGoAsync(AppDbContext db, StorageConnections connections, Storage storage, long[] writable, BackupItem item, CancellationToken ct)
    {
        using var change = await LibraryChanges.BeginAsync(db, storage.Id, ct);
        var record = db.BackupItems.Where(b => b.Id == item.Id && b.State == item.State && b.Path == item.Path && b.StorageId == item.StorageId
            && b.CreateDate == item.CreateDate); // not one the device sent anew meanwhile
        var files = new StoredFiles(db, connections);
        if (item.Path is { } path && (await files.HasAsync(storage.Id, path, item.Size, ct) != false || await IsHeldAsync(db, storage.Id, path, ct)))
        {
            return false;
        }

        if (await LibraryCopyAsync(db, files, writable, item.ContentHash, item.Size, null, sure: true, ct) is { } copy)
        {
            var id = await ShownIdAsync(db, copy.Id, copy.Traits, ct);
            var state = item.State == BackupState.Waiting ? BackupState.Imported : item.State;
            await record.ExecuteUpdateAsync(u => u.SetProperty(b => b.State, state).SetProperty(b => b.StorageId, copy.StorageId).SetProperty(b => b.MediaId, id)
                .SetProperty(b => b.Path, (string?)null), ct);
            return false;
        }

        if (await TwinAsync(db, files, item.Device!.UserId, writable, item.ContentHash, item.Size, item.Id, leaving: 0, ct) is { } twin)
        {
            await record.ExecuteUpdateAsync(u => u.SetProperty(b => b.State, BackupState.There).SetProperty(b => b.StorageId, twin.StorageId).SetProperty(b => b.MediaId, (long?)null)
                .SetProperty(b => b.Path, twin.Path), ct);
            return false;
        }

        // it rested on the file of another device, whose photo a person trashed in the library since: gone on purpose for this device too
        if (item.State == BackupState.There && (await OnPurposeAsync(db, writable, [item], ct)).Count > 0)
        {
            return false;
        }

        return await record.ExecuteDeleteAsync(ct) > 0;
    }

    /// <summary>
    /// The files of a person a photo of their libraries stands for: the photo they became (also one changed since), one of their content, or one at the place an
    /// import put them. A photo no scan could read yet (no hash) of the same size may be theirs: it counts.
    /// </summary>
    private static async Task<HashSet<long>> RecordedAsync(AppDbContext db, long[] writable, IReadOnlyCollection<BackupItem> items, CancellationToken ct)
    {
        var hashes = items.Select(b => b.ContentHash).Distinct().ToList();
        var ids = items.Where(b => b.MediaId is not null).Select(b => b.MediaId!.Value).Distinct().ToList();
        var paths = items.Where(b => b.Path is not null).Select(b => b.Path!).Distinct().ToList();
        var sizes = items.Select(b => b.Size).Distinct().ToList();
        var media = await db.Media.Where(m => writable.Contains(m.StorageId) && (hashes.Contains(m.ContentHash) || ids.Contains(m.Id) || paths.Contains(m.Path)
            || (m.ContentHash == "" && sizes.Contains(m.Size)))).Select(m => new { m.Id, m.StorageId, m.Path, m.ContentHash, m.Size }).ToListAsync(ct);
        var photos = media.Select(m => m.Id).ToHashSet();
        var contents = media.Select(m => (m.ContentHash, m.Size)).ToHashSet();
        var places = media.Select(m => (m.StorageId, m.Path)).ToHashSet();
        return items.Where(b => (b.MediaId is { } id && photos.Contains(id)) || contents.Contains((b.ContentHash, b.Size)) || contents.Contains((string.Empty, b.Size))
            || (b.Path is not null && b.StorageId is { } storageId && places.Contains((storageId, b.Path)))).Select(b => b.Id).ToHashSet();
    }

    /// <summary>
    /// A waiting file of a person's devices of a content that is there (never <paramref name="except"/>, nor one of the device <paramref name="leaving"/>); null when
    /// there is none, or its storage does not say.
    /// </summary>
    private static async Task<BackupItem?> TwinAsync(AppDbContext db, StoredFiles files, long userId, long[] writable, string hash, long size, long except, long leaving,
        CancellationToken ct)
    {
        var twins = await db.BackupItems.AsNoTracking().Where(b => b.Device!.UserId == userId && b.Id != except && b.DeviceId != leaving && b.ContentHash == hash && b.Size == size && b.State == BackupState.Waiting
            && b.StorageId != null && b.Path != null).OrderBy(b => b.Id).ToListAsync(ct);
        foreach (var twin in twins.Where(t => writable.Contains(t.StorageId!.Value)))
        {
            if (await files.HasAsync(twin.StorageId!.Value, twin.Path!, size, ct) == true)
            {
                return twin;
            }
        }

        return null;
    }

    private static async Task WritePlaceAsync(IStorageProvider provider, string path, CancellationToken ct)
    {
        try
        {
            using var text = new MemoryStream("MatPhoto knows this folder by this file. Leave it here.\n"u8.ToArray());
            await StorageFolders.EnsureAsync(provider, AlbumNames.ParentOf(path), ct);
            await provider.WriteAsync(path, text, text.Length, overwrite: false, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StorageErrors.Write(log => log.LogInformation("The place of the backups could not be marked: {Message}", StorageErrors.Message(ex)));
        }
    }

    // ---- what a device was told -----------------------------------------------------------------------------------------------------------------------------

    private static BackupItem ReliesOn(Device device, KnownQuestion q, string hash, long size, string fileName, DateTime? taken, long? storageId, string? path, long? mediaId)
        => new()
        {
            DeviceId = device.Id, Asset = q.Asset, Resource = q.Resource, ContentHash = hash, Size = size, FileName = fileName, TakenDate = taken, State = BackupState.There,
            StorageId = storageId, Path = path, MediaId = mediaId,
        };

    /// <summary>
    /// A device that is told "I have it" of a file it never sent gets a record of it, as if it had sent it: without one nothing would keep the file for it (the
    /// device that has it is removed) nor tell it that the file is gone (<see cref="CheckAsync"/>).
    /// </summary>
    private static async Task RelyAsync(AppDbContext db, IEnumerable<BackupItem> own, IEnumerable<BackupItem> relied, CancellationToken ct)
    {
        var records = own.ToDictionary(b => (b.Asset, b.Resource), b => b.Id);
        var fresh = new List<BackupItem>();
        foreach (var item in relied.DistinctBy(b => (b.Asset, b.Resource)))
        {
            // a record of its own that counts no more (its library went) takes what holds now
            if (!records.TryGetValue((item.Asset, item.Resource), out var id))
            {
                fresh.Add(item);
                continue;
            }

            await db.BackupItems.Where(b => b.Id == id && b.State != BackupState.Discarded)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.State, item.State).SetProperty(b => b.StorageId, item.StorageId).SetProperty(b => b.Path, item.Path)
                    .SetProperty(b => b.MediaId, item.MediaId).SetProperty(b => b.ContentHash, item.ContentHash).SetProperty(b => b.Size, item.Size), ct);
        }

        // all at once; when a file came itself a moment ago, one by one: its own record stands
        foreach (var part in new[] { fresh.ToArray() }.Concat(fresh.Chunk(1)))
        {
            db.BackupItems.AddRange(part);
            try
            {
                await db.SaveChangesAsync(ct);
                if (part.Length == fresh.Count)
                {
                    return;
                }
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    // ---- the only copy ---------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A waiting file is about to go into the trash: when another device of the person relies on it (<see cref="BackupState.There"/>) and no library has the photo,
    /// the file goes into the folder of that device instead and waits there. Answers where it is now, or null: nobody relies on it.
    /// </summary>
    internal static async Task<string?> HandOverAsync(AppDbContext db, StorageConnections connections, Storage storage, BackupItem item, CancellationToken ct)
    {
        var owner = await db.Devices.AsNoTracking().Where(d => d.Id == item.DeviceId).Select(d => new { d.UserId, d.User }).FirstOrDefaultAsync(ct);
        if (owner?.User is null || item.Path is not { } path)
        {
            return null;
        }

        // the same photo twice on this device is the same photo for the person; what rests on it on another one counts
        var others = await db.BackupItems.AsNoTracking().Include(b => b.Device).Where(b => b.DeviceId != item.DeviceId && b.Device!.UserId == owner.UserId && b.State == BackupState.There
            && b.ContentHash == item.ContentHash && b.Size == item.Size).OrderBy(b => b.Id).ToListAsync(ct);
        if (others.Count == 0)
        {
            return null;
        }

        var files = new StoredFiles(db, connections);
        var writable = await StorageAccess.WritableIdsAsync(db, owner.UserId, ct);
        if (await files.HasAsync(storage.Id, path, item.Size, ct) == false
            || await LibraryCopyAsync(db, files, writable, item.ContentHash, item.Size, null, sure: true, ct) is not null)
        {
            return null;
        }

        // a waiting file of another device has it: they rely on that one from now on (not a second one of this device: it goes with it)
        var ids = others.Select(b => b.Id).ToList();
        if (await TwinAsync(db, files, owner.UserId, writable, item.ContentHash, item.Size, item.Id, item.DeviceId, ct) is { } twin)
        {
            await db.BackupItems.Where(b => ids.Contains(b.Id) && b.State == BackupState.There)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.StorageId, twin.StorageId).SetProperty(b => b.Path, twin.Path).SetProperty(b => b.MediaId, (long?)null), ct);
            return null;
        }

        var heir = others[0];
        var provider = connections.Create(storage);
        var folder = await ImportFolders.DeviceFolderAsync(db, provider, storage, owner.User, heir.Device!, ct);
        var parent = AlbumNames.ParentOf(path);
        var target = ImportFolders.TopOf(storage, path) is { } top && parent.Length > top.Length ? folder.Path + parent[top.Length..] : folder.Path;
        var name = AlbumNames.FolderName(path);
        if (await PartnerAsync(db, heir.DeviceId, heir.Asset, heir.Resource, storage.Id, ct) is { } partner)
        {
            (target, name) = (AlbumNames.ParentOf(partner), Path.GetFileNameWithoutExtension(AlbumNames.FolderName(partner)) + Path.GetExtension(name));
        }

        await StorageFolders.EnsureAsync(provider, target, ct);

        var moved = await ImportFolders.MoveFreeAsync(provider, path, target, name, ct, p => IsTakenAsync(db, storage.Id, p, item.ContentHash, own: 0, ct));
        await db.BackupItems.Where(b => b.Id == heir.Id).ExecuteUpdateAsync(u => u.SetProperty(b => b.State, BackupState.Waiting).SetProperty(b => b.StorageId, storage.Id)
            .SetProperty(b => b.Path, moved).SetProperty(b => b.MediaId, (long?)null).SetProperty(b => b.SkippedDate, (DateTime?)null), ct);
        await db.BackupItems.Where(b => ids.Contains(b.Id) && b.Id != heir.Id && b.State == BackupState.There)
            .ExecuteUpdateAsync(u => u.SetProperty(b => b.StorageId, storage.Id).SetProperty(b => b.Path, moved).SetProperty(b => b.MediaId, (long?)null), ct);
        try
        {
            if (await provider.GetAsync(XmpSidecar.SidecarOf(path), ct) is { IsFolder: false } sidecar)
            {
                await provider.MoveAsync(sidecar.Path, XmpSidecar.SidecarOf(moved), overwrite: false, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StorageErrors.Write(log => log.LogInformation("The sidecar of {Path} could not go along: {Message}", path, StorageErrors.Message(ex)));
        }

        return moved;
    }

    /// <summary>Where the other half of a Live Photo of a device waits (the photo for its video and the other way round); null when there is none.</summary>
    private static async Task<string?> PartnerAsync(AppDbContext db, long deviceId, string asset, string resource, long storageId, CancellationToken ct)
        => resource is "photo" or "pairedVideo"
            ? await db.BackupItems.AsNoTracking().Where(b => b.DeviceId == deviceId && b.Asset == asset && b.StorageId == storageId && b.State == BackupState.Waiting && b.Path != null
                && (b.Resource == "photo" || b.Resource == "pairedVideo") && b.Resource != resource).Select(b => b.Path).FirstOrDefaultAsync(ct)
            : null;

    /// <summary>
    /// The trash of a library was emptied of photos: what the devices had of them is gone on purpose, unless another photo – or another trash – has the same content.
    /// It counts no more and is never asked for again (<see cref="BackupState.Discarded"/>).
    /// </summary>
    internal static async Task EmptiedAsync(AppDbContext db, long storageId, IReadOnlyCollection<long> mediaIds, CancellationToken ct)
    {
        var photos = await db.Media.IgnoreQueryFilters().Where(m => mediaIds.Contains(m.Id) && m.UpdateState == SoftEntity.Deleted && m.ContentHash != "")
            .Select(m => new { m.ContentHash, m.Size }).Distinct().ToListAsync(ct);
        // a file that rests on one still waiting in the import folder keeps it; one whose twin was sorted has the path the import gave it
        var inbox = await db.Storages.Where(s => s.Id == storageId).FirstOrDefaultAsync(ct) is { } storage && ImportFolders.PathOf(storage) is { } root ? root + "/" : null;
        foreach (var photo in photos)
        {
            var (hash, size) = (photo.ContentHash, photo.Size);
            if (await db.Media.IgnoreQueryFilters().AnyAsync(m => m.ContentHash == hash && m.Size == size
                && (m.UpdateState != SoftEntity.Deleted || db.TrashItems.Any(t => t.MediaId == m.Id)), ct))
            {
                continue;
            }

            await db.BackupItems.Where(b => b.StorageId == storageId && b.ContentHash == hash && b.Size == size && (b.State == BackupState.Imported
                    || (b.State == BackupState.There && (b.MediaId != null || b.Path == null || inbox == null || !b.Path.StartsWith(inbox)))))
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.State, BackupState.Discarded).SetProperty(b => b.Path, (string?)null), ct);
        }
    }
}
