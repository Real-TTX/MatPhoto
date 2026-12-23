using System.Globalization;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Accounts;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>What a device changes of itself: a part left out (null, or <c>Set…</c> false) keeps what it has.</summary>
public sealed record DeviceChange(string? Name = null, string? App = null, bool SetLibrary = false, long? LibraryId = null, bool SetSelection = false, string? Selection = null,
    bool? AutoSort = null);

/// <summary>A device with what it has: its library and folder, its files by what became of them, its connection.</summary>
public sealed record DeviceView(long Id, long UserId, string Key, string Name, string App, long? LibraryId, string? LibraryName, string? Folder, string? Selection, bool AutoSort,
    DateTime? LastBackupDate, DateTime CreateDate, int BackedUp, int Waiting, int Imported, long WaitingBytes, long BackedUpBytes, long? AppTokenId, string UserName, string UserEmail);

/// <summary>What a device asks about one of its files: its ids, and its content hash and size when it has them.</summary>
public sealed record KnownQuestion(string Asset, string Resource, string? Hash, long? Size);

/// <summary>What MatPhoto knows of a file: nothing (<paramref name="State"/> null), or what became of it (a discarded file answers <see cref="BackupState.There"/>).</summary>
public sealed record KnownAnswer(string Asset, string Resource, BackupState? State, long? MediaId, long? StorageId);

/// <summary>A file a device backs up: its ids, the name it has, when it was taken and changed.</summary>
public sealed record BackupUpload(string Asset, string Resource, string FileName, DateTimeOffset? TakenDate, DateTimeOffset? Modified, bool Favorite = false,
    IReadOnlyList<string>? Albums = null);

/// <summary>A page of the waiting files of a device, newest first.</summary>
public sealed record BackupPage(IReadOnlyList<BackupItem> Items, string? Next, int Total);

/// <summary>What becomes of the folder of a device that is removed.</summary>
public enum DeviceFolderChoice
{
    /// <summary>Its waiting files are sorted first (the import starts; the folder stays the person's until it is empty).</summary>
    Sort,

    /// <summary>The folder stays the person's, with its files (Import → Wartet auf dich).</summary>
    Keep,

    /// <summary>The folder goes into the trash of the storage.</summary>
    Trash,
}

/// <summary>
/// The backup of phones and tablets (<c>docs/DEVICE-BACKUP.md</c>): a device of a person (<see cref="Device"/>, by the id it made for itself) backs up into the
/// import folder of a library, into its own folder (<c>Imports/Backup Anna iPhone/2026/2026.12/</c>), each file once. MatPhoto hashes every file with its own
/// rule: what the libraries the person may change or the waiting files of their devices have already is not written (<see cref="BackupState.There"/>). Sorting the files into
/// albums is the smart import of the web (<see cref="ImportService"/>; by hand, or automatically). Every function works only on the devices of the person who
/// asks; backing up and sorting need the role Editor on the library.
/// </summary>
public static partial class BackupService
{
    public const int KeyMax = 100;
    public const int NameMax = 120;
    public const int AppMax = 40;
    public const int AssetMax = 200;

    /// <summary>The resources of an asset a device sends: the photo, a video, the video of a Live Photo.</summary>
    public static readonly IReadOnlyList<string> Resources = ["photo", "video", "pairedVideo"];

    /// <summary>Whether a text is the id of a device (the header <c>X-Mat-Device</c>): 1 to 100 visible ASCII characters.</summary>
    public static bool IsKey(string? key) => key is { Length: > 0 and <= KeyMax } && key.All(c => c is > ' ' and <= '~');

    // ---- the device --------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The device of a person by its id (made at its first call: named as its connection named itself, without a library, its files sorted by themselves unless it
    /// says otherwise). Connecting it again keeps it: it takes the connection it calls with (<paramref name="tokenId"/>).
    /// </summary>
    public static async Task<Device> DeviceAsync(AppDbContext db, long userId, string key, long? tokenId, CancellationToken ct = default)
    {
        var device = await db.Devices.FirstOrDefaultAsync(d => d.UserId == userId && d.Key == key, ct);
        if (device is null)
        {
            var token = tokenId is { } id ? await db.AppTokens.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id && t.UserId == userId, ct) : null;
            device = db.Devices.Add(new Device
            {
                UserId = userId, Key = key, Name = Cut(token?.DeviceName, NameMax) is { Length: > 0 } name ? name : Text.T("Devices.Unnamed"),
                App = Cut(token?.Client, AppMax) is { Length: > 0 } app ? app : "app", AppTokenId = tokenId, CreateUserId = userId,
                AutoSort = true,
            }).Entity;
            try
            {
                await db.SaveChangesAsync(ct);
                ActivityLog.Add(db, userId, "device", device.Name, "connected: " + device.App);
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // the same device called twice at once: the one made first
                db.Entry(device).State = EntityState.Detached;
                device = await db.Devices.FirstAsync(d => d.UserId == userId && d.Key == key, ct);
            }
        }

        if (tokenId is { } current && device.AppTokenId != current)
        {
            device.AppTokenId = current;
            await db.SaveChangesAsync(ct);
        }

        return device;
    }

    /// <summary>
    /// Changes a device (checked by the caller: a name of 1 to 120 characters, an app of up to 40, a selection of the device). Another library must be one the
    /// person may change (Editor; not found: 404, a Viewer or a read-only one: 403) and have an import folder (409): the folder of the device in it is made
    /// (<c>Backup Anna iPhone</c>); its files in the library before stay there and wait. Nothing is changed when the library is refused.
    /// </summary>
    public static async Task<LibraryChange<Device>> ChangeAsync(AppDbContext db, StorageConnections connections, long userId, Device device, DeviceChange change,
        CancellationToken ct = default)
    {
        Storage? library = null;
        if (change.SetLibrary && change.LibraryId is { } id && id != device.LibraryId)
        {
            var found = await StorageAccess.FindAsync(db, userId, id, ct: ct);
            if (found is not { Storage.IsLibrary: true })
            {
                return LibraryChange<Device>.Fail(ChangeStatus.NotFound, Text.T("Api.Error.BackupLibrary"), "library");
            }

            if (found.Value.Role < AccessRole.Editor)
            {
                return LibraryChange<Device>.Fail(ChangeStatus.Forbidden, Text.T("Marks.Error.ReadOnly"), "library");
            }

            if (ImportFolders.PathOf(found.Value.Storage) is null)
            {
                return LibraryChange<Device>.Fail(ChangeStatus.Conflict, Text.T("Api.Error.BackupNoInbox"), "library");
            }

            library = found.Value.Storage;
        }

        if (change.Name is { } name)
        {
            device.Name = name;
        }

        if (change.App is { } app)
        {
            device.App = app;
        }

        if (change.SetSelection)
        {
            device.Selection = change.Selection;
        }

        if (change.AutoSort is { } auto)
        {
            Switch(device, auto);
        }

        if (library is not null)
        {
            try
            {
                var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == userId, ct);
                await ImportFolders.DeviceFolderAsync(db, connections.Create(library), library, user, device, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return LibraryChange<Device>.Fail(ChangeStatus.Failed, StorageErrors.Message(ex), "library");
            }

            device.LibraryId = library.Id;
            ActivityLog.Add(db, userId, "device", device.Name, "library", storageId: library.Id);
        }
        else if (change.SetLibrary && change.LibraryId is null)
        {
            device.LibraryId = null;
        }

        await db.SaveChangesAsync(ct);
        return LibraryChange<Device>.Success(device);
    }

    /// <summary>The devices of a person with their libraries, folders and numbers (by name).</summary>
    public static Task<List<DeviceView>> ListAsync(AppDbContext db, long userId, CancellationToken ct = default) => ViewsAsync(db, db.Devices.Where(d => d.UserId == userId), ct);

    /// <summary>One device of a person; null when it is not theirs.</summary>
    public static async Task<DeviceView?> ViewAsync(AppDbContext db, long userId, long deviceId, CancellationToken ct = default)
        => (await ViewsAsync(db, db.Devices.Where(d => d.Id == deviceId && d.UserId == userId), ct)).FirstOrDefault();

    /// <summary>Every device of every person (Administration → Geräte); null for anybody but an administrator.</summary>
    public static async Task<List<DeviceView>?> AllAsync(AppDbContext db, long adminId, CancellationToken ct = default)
        => await UserAdmin.IsAdminAsync(db, adminId, ct) ? await ViewsAsync(db, db.Devices, ct) : null;

    private static async Task<List<DeviceView>> ViewsAsync(AppDbContext db, IQueryable<Device> query, CancellationToken ct)
    {
        var devices = await query.AsNoTracking()
            .Select(d => new { Device = d, LibraryName = d.Library != null ? d.Library.Name : null, UserName = d.User!.DisplayName, UserEmail = d.User.Email })
            .ToListAsync(ct);
        var ids = devices.Select(d => d.Device.Id).ToList();
        var counts = await db.BackupItems.Where(b => ids.Contains(b.DeviceId)).GroupBy(b => new { b.DeviceId, b.State, b.StorageId })
            .Select(g => new { g.Key.DeviceId, g.Key.State, g.Key.StorageId, Count = g.Count(), Bytes = g.Sum(b => b.Size) }).ToListAsync(ct);

        // only what lies in a library the person may change is a backup of theirs (not one that was removed, nor one they may only see)
        var writable = new Dictionary<long, long[]>();
        foreach (var userId in devices.Select(d => d.Device.UserId).Distinct())
        {
            writable[userId] = await StorageAccess.WritableIdsAsync(db, userId, ct);
        }

        var owners = devices.ToDictionary(d => d.Device.Id, d => d.Device.UserId);
        counts.RemoveAll(c => c.StorageId is not { } storageId || !writable[owners[c.DeviceId]].Contains(storageId));
        var folders = await db.ImportFolders.Where(f => f.DeviceId != null && ids.Contains(f.DeviceId.Value)).Select(f => new { f.DeviceId, f.StorageId, f.Path }).ToListAsync(ct);
        return devices.Select(x =>
        {
            var d = x.Device;
            int Count(params BackupState[] states) => counts.Where(c => c.DeviceId == d.Id && states.Contains(c.State)).Sum(c => c.Count);
            long Bytes(params BackupState[] states) => counts.Where(c => c.DeviceId == d.Id && states.Contains(c.State)).Sum(c => c.Bytes);
            var folder = folders.FirstOrDefault(f => f.DeviceId == d.Id && f.StorageId == d.LibraryId)?.Path;
            var kept = new[] { BackupState.Waiting, BackupState.Imported, BackupState.There };
            return new DeviceView(d.Id, d.UserId, d.Key, d.Name, d.App, d.LibraryId, x.LibraryName, folder, d.Selection, d.AutoSort, d.LastBackupDate, d.CreateDate,
                Count(kept), Count(BackupState.Waiting), Count(BackupState.Imported), Bytes(BackupState.Waiting), Bytes(kept), d.AppTokenId, x.UserName, x.UserEmail);
        }).OrderBy(v => v.UserName, StringComparer.CurrentCultureIgnoreCase).ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(v => v.Id).ToList();
    }

    // ---- what MatPhoto knows -----------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// What MatPhoto knows of files of a device, in the order asked: by the device's ids of them (this device first, then another device of the person – a
    /// second app on the same phone), else by the content hash (and the size when it is given) among the photos of the libraries the person may change and the waiting
    /// files of their devices – another device's only when it is there. What lies in a library they may not change (any more) is no backup of theirs. A file
    /// discarded answers <see cref="BackupState.There"/>: the device never sends it again.
    /// </summary>
    public static async Task<IReadOnlyList<KnownAnswer>> KnownAsync(AppDbContext db, StorageConnections connections, long userId, Device device, IReadOnlyList<KnownQuestion> questions, CancellationToken ct = default)
    {
        var assets = questions.Select(q => q.Asset).Distinct().ToList();
        var mine = await db.BackupItems.Where(b => b.Device!.UserId == userId && assets.Contains(b.Asset)).AsNoTracking().ToListAsync(ct);
        var hashes = questions.Where(q => q.Hash is not null).Select(q => q.Hash!).Distinct().ToList();
        var writable = await StorageAccess.WritableIdsAsync(db, userId, ct);
        var media = hashes.Count == 0 ? [] : await db.Media.Where(m => hashes.Contains(m.ContentHash) && writable.Contains(m.StorageId))
            .Select(m => new { m.Id, m.StorageId, m.ContentHash, m.Size, m.Traits, m.FileName }).ToListAsync(ct);
        var twins = hashes.Count == 0 ? [] : await db.BackupItems.Where(b => b.Device!.UserId == userId && hashes.Contains(b.ContentHash)).AsNoTracking().ToListAsync(ct);
        await ResolveAsync(db, writable, mine.Concat(twins), ct);
        var files = new StoredFiles(db, connections);

        // what the server relies on of another device is looked at: "there" must not rest on a file that is gone (the device's own ones the scan looks after)
        var relied = new List<BackupItem>();
        async Task<BackupItem?> FirstAsync(IEnumerable<BackupItem> items)
        {
            foreach (var item in items.Where(b => Counts(b, writable)))
            {
                if (item.DeviceId == device.Id || !RestsOnFile(item) || await files.HasAsync(item.StorageId!.Value, item.Path!, item.Size, ct) != false)
                {
                    return item;
                }
            }

            return null;
        }

        var answers = new List<KnownAnswer>();
        foreach (var q in questions)
        {
            var own = await FirstAsync(mine.Where(b => b.Asset == q.Asset && b.Resource == q.Resource).OrderBy(b => b.DeviceId != device.Id).ThenBy(b => b.Id));
            if (own is null && q.Hash is { } hash)
            {
                if (media.Where(m => m.ContentHash == hash && (q.Size is null || m.Size == q.Size)).OrderBy(m => m.Id).FirstOrDefault() is { } found)
                {
                    var shown = await ShownIdAsync(db, found.Id, found.Traits, ct);
                    answers.Add(new KnownAnswer(q.Asset, q.Resource, BackupState.There, shown, found.StorageId));
                    relied.Add(ReliesOn(device, q, found.ContentHash, found.Size, found.FileName, null, found.StorageId, null, shown));
                    continue;
                }

                own = await FirstAsync(twins.Where(b => b.ContentHash == hash && (q.Size is null || b.Size == q.Size)).OrderBy(b => b.State).ThenBy(b => b.Id));
            }

            answers.Add(own is null ? new KnownAnswer(q.Asset, q.Resource, null, null, null) : AnswerOf(q, own));
            if (own is not null && own.State != BackupState.Discarded && (own.DeviceId != device.Id || own.Asset != q.Asset || own.Resource != q.Resource))
            {
                relied.Add(ReliesOn(device, q, own.ContentHash, own.Size, own.FileName, own.TakenDate, own.StorageId, own.Path, own.MediaId));
            }
        }

        await RelyAsync(db, mine.Where(b => b.DeviceId == device.Id), relied, ct);
        return answers;
    }

    /// <summary>Whether a record counts: a file discarded on purpose, or one in a library the person may change.</summary>
    private static bool Counts(BackupItem item, long[] writable)
        => item.State == BackupState.Discarded || (item.StorageId is { } storageId && writable.Contains(storageId));

    private static KnownAnswer AnswerOf(KnownQuestion q, BackupItem item) => item.State switch
    {
        BackupState.Discarded => new KnownAnswer(q.Asset, q.Resource, BackupState.There, null, null),
        BackupState.Waiting => new KnownAnswer(q.Asset, q.Resource, BackupState.Waiting, null, item.StorageId),
        _ => new KnownAnswer(q.Asset, q.Resource, item.State, item.MediaId, item.MediaId is null ? null : item.StorageId),
    };

    // ---- a file ------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Backs up one file of a device (<paramref name="localFile"/>: its bytes in the data volume). The same asset and resource sent again answers what became of it
    /// (nothing is written twice: a retry of the background upload) – while its file is still there (<see cref="StillThereAsync"/>), else it is stored anew. The
    /// file is hashed with MatPhoto's rule; what the libraries the person may change have (<see cref="BackupState.There"/> with the photo) or the waiting files of
    /// their devices have (<see cref="BackupState.There"/> with that file's path) is not written, when that file is there. Else it goes into the folder of the
    /// device in its library, <c>&lt;YYYY&gt;/&lt;YYYY.MM&gt;</c> of when it was taken (else changed; in the time zone of the person), under the name it came with (a name taken gets <c>(2)</c>), the photo and the video of a Live Photo under one base name, with the time
    /// it was taken as the time of the file (where the storage lets MatPhoto set it). Conflict (field <c>library</c>) when the device has no library or that has
    /// no import folder; forbidden without the role Editor there; <see cref="ChangeStatus.Full"/> when the storage has no room.
    /// </summary>
    public static async Task<LibraryChange<BackupItem>> StoreAsync(AppDbContext db, StorageConnections connections, long userId, Device device, BackupUpload upload, string localFile,
        CancellationToken ct = default)
    {
        var writable = await StorageAccess.WritableIdsAsync(db, userId, ct);
        var files = new StoredFiles(db, connections);
        var sent = await db.BackupItems.AsNoTracking().FirstOrDefaultAsync(b => b.DeviceId == device.Id && b.Asset == upload.Asset && b.Resource == upload.Resource, ct);
        if (sent is not null && await StillThereAsync(db, files, writable, sent, ct))
        {
            await ResolveAsync(db, writable, [sent], ct);
            return LibraryChange<BackupItem>.Success(sent);
        }

        if (device.LibraryId is not { } libraryId || await StorageAccess.FindAsync(db, userId, libraryId, ct: ct) is not { Storage.IsLibrary: true } found)
        {
            return LibraryChange<BackupItem>.Fail(ChangeStatus.Conflict, Text.T("Api.Error.BackupNoLibrary"), "library");
        }

        if (found.Role < AccessRole.Editor)
        {
            return LibraryChange<BackupItem>.Fail(ChangeStatus.Forbidden, Text.T("Marks.Error.ReadOnly"));
        }

        var library = found.Storage;
        if (ImportFolders.PathOf(library) is null)
        {
            return LibraryChange<BackupItem>.Fail(ChangeStatus.Conflict, Text.T("Api.Error.BackupNoInbox"), "library");
        }

        var format = MediaFormats.Of(upload.FileName) ?? throw new StorageException(StorageError.NotSupported);
        var size = new FileInfo(localFile).Length;
        var hash = await MediaIndexer.HashFileAsync(localFile, format.Type, ct);
        var item = new BackupItem
        {
            DeviceId = device.Id, Asset = upload.Asset, Resource = upload.Resource, ContentHash = hash, Size = size, FileName = Cut(upload.FileName, 255)!,
            TakenDate = upload.TakenDate?.UtcDateTime, CreateUserId = userId, Favorite = upload.Favorite,
            Albums = upload.Albums is { Count: > 0 } albums ? System.Text.Json.JsonSerializer.Serialize(albums) : null,
        };
        device.LastBackupDate = DateTime.UtcNow;
        IStorageProvider? provider = null;
        try
        {
            // the other half of a Live Photo waits: this one goes beside it, even when the library has its bytes – there it belongs to another photo, and the one that
            // waits would lose its half
            var partner = await PartnerAsync(db, device.Id, upload.Asset, upload.Resource, library.Id, ct);
            if (partner is null && await LibraryCopyAsync(db, files, writable, hash, size, null, sure: true, ct) is { } there)
            {
                (item.State, item.MediaId, item.StorageId) = (BackupState.There, await ShownIdAsync(db, there.Id, there.Traits, ct), there.StorageId);
            }
            else if (partner is null && await TwinAsync(db, files, userId, writable, hash, size, sent?.Id ?? 0, leaving: 0, ct) is { } twin)
            {
                (item.State, item.StorageId, item.Path) = (BackupState.There, twin.StorageId, twin.Path);
            }
            else
            {
                var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == userId, ct);
                provider = connections.Create(library);
                var folder = await ImportFolders.DeviceFolderAsync(db, provider, library, user, device, ct);
                var time = upload.TakenDate ?? upload.Modified ?? DateTimeOffset.UtcNow;
                var clock = TimeZoneInfo.ConvertTime(time, Dates.Zone(user.TimeZone));
                var target = string.Create(CultureInfo.InvariantCulture, $"{folder.Path}/{clock:yyyy}/{clock:yyyy.MM}");
                var name = upload.FileName;

                // a Live Photo: the photo and its video under one base name, in one folder (the one that came first names them)
                if (partner is not null)
                {
                    target = AlbumNames.ParentOf(partner);
                    name = Path.GetFileNameWithoutExtension(AlbumNames.FolderName(partner)) + Path.GetExtension(upload.FileName);
                }

                await StorageFolders.EnsureAsync(provider, target, ct);
                var path = await ImportFolders.WriteFreeAsync(provider, target, name, localFile, time.UtcDateTime, ct,
                    p => IsTakenAsync(db, library.Id, p, hash, sent?.Id ?? 0, ct));
                (item.State, item.StorageId, item.Path) = (BackupState.Waiting, library.Id, path);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return LibraryChange<BackupItem>.Failed(ex, "file");
        }

        // the record of a file that was gone takes the new one (it is as new: the daily look goes by when a file came), else a new record
        BackupItem? saved = null;
        try
        {
            if (sent is null)
            {
                db.BackupItems.Add(item);
            }

            await db.SaveChangesAsync(CancellationToken.None);
            if (sent is null)
            {
                saved = item;
            }
            else if (await db.BackupItems.Where(b => b.Id == sent.Id && b.State == sent.State && b.Path == sent.Path && b.StorageId == sent.StorageId)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.State, item.State).SetProperty(b => b.Path, item.Path).SetProperty(b => b.StorageId, item.StorageId)
                    .SetProperty(b => b.MediaId, item.MediaId).SetProperty(b => b.ContentHash, hash).SetProperty(b => b.Size, size).SetProperty(b => b.FileName, item.FileName)
                    .SetProperty(b => b.TakenDate, item.TakenDate).SetProperty(b => b.Favorite, item.Favorite).SetProperty(b => b.Albums, item.Albums)
                    .SetProperty(b => b.SkippedDate, (DateTime?)null).SetProperty(b => b.CreateDate, DateTime.UtcNow)
                    .SetProperty(b => b.UpdateDate, DateTime.UtcNow), CancellationToken.None) > 0)
            {
                item.Id = sent.Id;
                saved = item;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            db.ChangeTracker.Clear();
            StorageErrors.Write(log => log.LogInformation("A file of a backup could not be recorded: {Message}", ex.Message));
        }

        if (saved is null)
        {
            // the same file sent twice at one moment: the one saved first stands; the copy this wrote goes into the trash. No record at all (the database failed):
            // the device hears that it is not stored and sends it again
            saved = await db.BackupItems.AsNoTracking().FirstOrDefaultAsync(b => b.DeviceId == device.Id && b.Asset == upload.Asset && b.Resource == upload.Resource,
                CancellationToken.None);
            if (provider is not null && item.Path is { } written && !(saved?.Path == written && saved.StorageId == library.Id))
            {
                try
                {
                    await ImportFolders.TrashFileAsync(provider, written, ImportFolders.Stamp(), CancellationToken.None);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    StorageErrors.Write(log => log.LogInformation("The second copy {Path} stays: {Message}", written, StorageErrors.Message(ex)));
                }
            }
        }

        return saved is null ? LibraryChange<BackupItem>.Fail(ChangeStatus.Failed, Text.T("Api.Error.Storage"), "file") : LibraryChange<BackupItem>.Success(saved);
    }

    // ---- the waiting files -------------------------------------------------------------------------------------------------------------------------

    /// <summary>The waiting files of a device, newest first (when taken, else when they came), a page at a time; the cursor is where the page before ended.</summary>
    public static async Task<BackupPage> WaitingAsync(AppDbContext db, Device device, string? cursor, int? limit, CancellationToken ct = default)
    {
        var take = Math.Clamp(limit ?? 200, 1, 1000);
        var query = db.BackupItems.AsNoTracking().Where(b => b.DeviceId == device.Id && b.State == BackupState.Waiting);
        var total = await query.CountAsync(ct);
        if (ParseCursor(cursor) is { } after)
        {
            var (time, id) = after;
            query = query.Where(b => (b.TakenDate ?? b.CreateDate) < time || ((b.TakenDate ?? b.CreateDate) == time && b.Id < id));
        }

        var rows = await query.OrderByDescending(b => b.TakenDate ?? b.CreateDate).ThenByDescending(b => b.Id).Take(take).ToListAsync(ct);
        var next = rows.Count == take
            ? string.Create(CultureInfo.InvariantCulture, $"{(rows[^1].TakenDate ?? rows[^1].CreateDate).Ticks}.{rows[^1].Id}")
            : null;
        return new BackupPage(rows, next, total);
    }

    private static (DateTime Time, long Id)? ParseCursor(string? cursor)
    {
        var parts = (cursor ?? string.Empty).Split('.');
        return parts.Length == 2 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks <= DateTime.MaxValue.Ticks
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? (new DateTime(ticks, DateTimeKind.Utc), id)
            : null;
    }

    /// <summary>A waiting file of a device with its library (to read it); null when it is none.</summary>
    public static async Task<(BackupItem Item, Storage Storage)?> WaitingFileAsync(AppDbContext db, long userId, Device device, long id, CancellationToken ct = default)
    {
        var item = await db.BackupItems.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id && b.DeviceId == device.Id && b.State == BackupState.Waiting && b.Path != null, ct);
        return item?.StorageId is { } storageId && await StorageAccess.FindAsync(db, userId, storageId, ct: ct) is { } found ? (item, found.Storage) : null;
    }

    // ---- sorting, discarding ------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Starts the import of waiting files of a device (the smart import: the analysis, then its review): the ones given (all of one library), else those in its
    /// library (when none wait there, in the library where most wait), of one <paramref name="year"/> alone when it is given – never those an import that has not
    /// ended holds. A person who sorts while their review of the device's files is open goes on there (<see cref="ImportStart.Reopened"/>: all files, those of the
    /// year, or files given that it holds all; the review of another year is in nobody's way). Needs the role Editor on the
    /// library; invalid (field <c>items</c>) for a file that is not a waiting one of the device or files of two libraries, a conflict (<c>items</c>) when nothing
    /// is left to sort. <paramref name="automatic"/>: the automatic sorting (its suggestions are imported unchanged; it never takes a file an import left waiting
    /// on purpose, <see cref="BackupItem.SkippedDate"/>).
    /// </summary>
    public static async Task<LibraryChange<ImportStart>> SortAsync(AppDbContext db, long userId, Device device, IReadOnlyCollection<long>? ids, bool automatic,
        int? year = null, CancellationToken ct = default)
    {
        List<BackupItem> items;
        if (ids is not null)
        {
            items = await db.BackupItems.AsNoTracking().Where(b => b.DeviceId == device.Id && ids.Contains(b.Id)).ToListAsync(ct);
            if (ids.Count == 0 || items.Count != ids.Count || items.Any(b => b.State != BackupState.Waiting || b.StorageId is null || b.Path is null))
            {
                return LibraryChange<ImportStart>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.BackupItems"), "items");
            }

            if (items.Select(b => b.StorageId).Distinct().Count() > 1)
            {
                return LibraryChange<ImportStart>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.BackupOneLibrary"), "items");
            }
        }
        else
        {
            var all = await db.BackupItems.AsNoTracking().Where(b => b.DeviceId == device.Id && b.State == BackupState.Waiting && b.StorageId != null && b.Path != null
                && (!automatic || b.SkippedDate == null)).ToListAsync(ct);
            var library = device.LibraryId is { } own && all.Any(b => b.StorageId == own) ? own : all.GroupBy(b => b.StorageId).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
            items = all.Where(b => b.StorageId == library && (year is null || BackupPeriods.YearOf(b) == year)).ToList();
        }

        if (items.Count == 0)
        {
            return LibraryChange<ImportStart>.Fail(ChangeStatus.Conflict, Text.T("Api.Error.BackupNothing"), "items");
        }

        var storageId = items[0].StorageId!.Value;
        var found = await StorageAccess.FindAsync(db, userId, storageId, ct: ct);
        if (found is not { Storage.IsLibrary: true } || found.Value.Role < AccessRole.Editor || found.Value.Storage.IsReadOnly)
        {
            return LibraryChange<ImportStart>.Fail(ChangeStatus.Forbidden, Text.T("Marks.Error.ReadOnly"));
        }

        var held = await ImportFolders.HeldAsync(db, storageId, null, ct);
        var free = items.Where(b => !held.Contains(b.Path!)).ToList();
        var folder = await db.ImportFolders.Where(f => f.DeviceId == device.Id && f.StorageId == storageId).Select(f => f.Path).FirstOrDefaultAsync(ct)
            ?? ImportFolders.TopOf(found.Value.Storage, items[0].Path!) ?? AlbumNames.ParentOf(items[0].Path!);
        folder = year is { } y ? string.Create(CultureInfo.InvariantCulture, $"{folder}/{y}") : folder;

        // the person's review of these files is open: they go on there (never a second import of one folder, never a dead end)
        if (!automatic && (ids is null || free.Count == 0)
            && await ImportFolders.OpenReviewAsync(db, userId, storageId, folder, ct, year is null ? null : items.Select(b => b.Path!).ToList(), free.Count == 0) is { } open)
        {
            return LibraryChange<ImportStart>.Success(new ImportStart(open, Reopened: true));
        }

        if (free.Count == 0)
        {
            return LibraryChange<ImportStart>.Fail(ChangeStatus.Conflict, Text.T("Api.Error.BackupHeld"), "items");
        }

        var session = await ImportService.CreateInboxAsync(db, userId, found.Value.Storage, folder,
            free.Select(b => new ImportItem
            {
                SourcePath = b.Path!, FileName = AlbumNames.FolderName(b.Path!), Size = b.Size, FileModified = DateTime.SpecifyKind(b.TakenDate ?? b.CreateDate, DateTimeKind.Utc),
            }).ToList(), automatic, ct);
        ActivityLog.Add(db, userId, "import", device.Name, $"{free.Count} files{(automatic ? ", automatic" : string.Empty)}", storageId: storageId);
        await db.SaveChangesAsync(ct);
        return LibraryChange<ImportStart>.Success(new ImportStart(session.Token));
    }

    /// <summary>
    /// Discards waiting files of a device: each goes into the trash of its storage (<c>.matphoto-trash/&lt;stamp&gt;/…</c>) and is marked, so the device never
    /// sends it again (<see cref="KnownAsync"/> answers <c>there</c>) – the only copy another device of the person relies on goes to that one instead
    /// (<see cref="HandOverAsync"/>). Invalid (<c>items</c>) for a file that is not a waiting one of the device; a conflict when
    /// an import that has not ended holds one; forbidden without the role Editor. Answers how many were discarded.
    /// </summary>
    public static async Task<LibraryChange<int>> DiscardAsync(AppDbContext db, StorageConnections connections, long userId, Device device, IReadOnlyCollection<long> ids,
        CancellationToken ct = default)
    {
        var items = await db.BackupItems.Where(b => b.DeviceId == device.Id && ids.Contains(b.Id)).ToListAsync(ct);
        if (ids.Count == 0 || items.Count != ids.Count || items.Any(b => b.State != BackupState.Waiting || b.StorageId is null || b.Path is null))
        {
            return LibraryChange<int>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.BackupItems"), "items");
        }

        var providers = new Dictionary<long, (IStorageProvider Provider, Storage Storage)>();
        foreach (var storageId in items.Select(b => b.StorageId!.Value).Distinct())
        {
            var found = await StorageAccess.FindAsync(db, userId, storageId, ct: ct);
            if (found is not { Storage.IsLibrary: true } || found.Value.Role < AccessRole.Editor || found.Value.Storage.IsReadOnly)
            {
                return LibraryChange<int>.Fail(ChangeStatus.Forbidden, Text.T("Marks.Error.ReadOnly"));
            }

            var held = await ImportFolders.HeldAsync(db, storageId, null, ct);
            if (items.Any(b => b.StorageId == storageId && held.Contains(b.Path!)))
            {
                return LibraryChange<int>.Fail(ChangeStatus.Conflict, Text.T("Api.Error.BackupHeld"), "items");
            }

            providers[storageId] = (connections.Create(found.Value.Storage), found.Value.Storage);
        }

        var stamp = ImportFolders.Stamp();
        var folders = new HashSet<(long, string)>();
        foreach (var item in items)
        {
            var (provider, storage) = providers[item.StorageId!.Value];

            // the file and its record together: the daily look would let go of a file that is just on its way into the trash
            using var change = await LibraryChanges.BeginAsync(db, storage.Id, CancellationToken.None);
            try
            {
                if (await HandOverAsync(db, connections, storage, item, CancellationToken.None) is null)
                {
                    await ImportFolders.TrashFileAsync(provider, item.Path!, stamp, CancellationToken.None);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return LibraryChange<int>.Fail(ChangeStatus.Failed, StorageErrors.Message(ex), "items");
            }

            folders.Add((item.StorageId.Value, AlbumNames.ParentOf(item.Path!)));
            item.State = BackupState.Discarded;
            item.Path = null;
            await db.SaveChangesAsync(CancellationToken.None);
        }

        // the month and year folders left empty go (the folder of the device stays)
        foreach (var (storageId, folder) in folders)
        {
            var (provider, storage) = providers[storageId];
            for (var path = folder; ImportFolders.TopOf(storage, path) is { } top && !string.Equals(top, path, StringComparison.OrdinalIgnoreCase); path = AlbumNames.ParentOf(path))
            {
                try
                {
                    if (!await provider.RemoveEmptyFolderAsync(path, CancellationToken.None))
                    {
                        break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    break; // not empty
                }
            }
        }

        ActivityLog.Add(db, userId, "trash", device.Name, $"{items.Count} files discarded");
        await db.SaveChangesAsync(CancellationToken.None);
        return LibraryChange<int>.Success(items.Count);
    }

    /// <summary>
    /// After the run of an import of an import folder (also one that failed halfway): the waiting files of devices it imported are
    /// <see cref="BackupState.Imported"/> where it put them, in the library it put them in (the photo is looked up once a scan recorded it), those it discarded
    /// <see cref="BackupState.Discarded"/>, those the library had already <see cref="BackupState.There"/> (their copy went into the trash). A file it left
    /// waiting on purpose gets <see cref="BackupItem.SkippedDate"/>, so the automatic sorting does not take it again: a file the review decided not to import
    /// (skipped, its album switched off, discarded – also when the trash refused it –, but not as a rule of the inbox discarded it: the automatic sorting does
    /// the same), a file nobody could read and a copy of a file left on purpose. A file the run did not reach (it failed halfway) or could not move waits without
    /// it – an automatic run too: the automatic sorting tries it again later (<see cref="AutoSorting.Patience"/>).
    /// </summary>
    internal static async Task ImportedAsync(AppDbContext db, ImportSession session, IReadOnlyList<ImportItem> items, IReadOnlyDictionary<long, ImportGroup> groups,
        CancellationToken ct)
    {
        var storageId = session.SourceStorageId!.Value;
        var now = DateTime.UtcNow;
        var rules = ImportService.RulesOf(session);
        var byId = items.ToDictionary(i => i.Id);
        bool Decided(ImportItem item) => item.ImportGroupId is { } groupId && groups.TryGetValue(groupId, out var group) && !ImportService.Imports(item, group, rules)
            && !(ImportService.Discards(item, group) && ImportService.RuleGave(item, rules));
        bool Left(ImportItem item) => (item.ImportGroupId is null && item.State == ImportItemState.Failed && item.DuplicateOfMediaId is null && item.DuplicateOfItemId is null)
            || Decided(item) || (item.DuplicateOfItemId is { } twin && byId.TryGetValue(twin, out var original) && Decided(original));
        var byPath = items.GroupBy(i => i.SourcePath, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var chunk in byPath.Keys.Chunk(1000))
        {
            var paths = chunk.ToList();
            var backups = await db.BackupItems.Where(b => b.StorageId == storageId && b.State == BackupState.Waiting && paths.Contains(b.Path!)).ToListAsync(ct);
            foreach (var backup in backups)
            {
                var item = byPath[backup.Path!];
                backup.SkippedDate = null;
                if (item.State == ImportItemState.Imported && item.TargetPath is { } target)
                {
                    var old = backup.Path;
                    (backup.State, backup.Path, backup.StorageId, backup.MediaId) = (BackupState.Imported, target, item.TargetStorageId ?? session.TargetStorageId ?? storageId, null);

                    // the other devices that rely on this file find it where it is now
                    await db.BackupItems.Where(b => b.State == BackupState.There && b.StorageId == storageId && b.Path == old && b.ContentHash == backup.ContentHash)
                        .ExecuteUpdateAsync(u => u.SetProperty(b => b.StorageId, backup.StorageId).SetProperty(b => b.Path, target), ct);
                }
                else if (item.State == ImportItemState.Discarded)
                {
                    // discarded in the review or by a rule of the inbox: in the trash, never uploaded again
                    (backup.State, backup.Path) = (BackupState.Discarded, null);
                }
                else if (item.State == ImportItemState.Skipped && (item.DuplicateOfMediaId is not null || item.DuplicateOfItemId is not null))
                {
                    // in the library that has it: the one of the photo, or the one its twin went to
                    (backup.State, backup.Path, backup.MediaId) = (BackupState.There, null, item.DuplicateOfMediaId);
                    backup.StorageId = item.DuplicateOfMediaId is { } known
                        ? await db.Media.IgnoreQueryFilters().Where(m => m.Id == known).Select(m => (long?)m.StorageId).FirstOrDefaultAsync(ct) ?? storageId
                        : byId.GetValueOrDefault(item.DuplicateOfItemId!.Value)?.TargetStorageId ?? session.TargetStorageId ?? storageId;
                }
                else if (Left(item))
                {
                    backup.SkippedDate = now;
                }
            }

            await db.SaveChangesAsync(ct);
        }
    }

    // ---- removing a device -------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Removes a device of a person: its connection is disconnected, its records go, and its folder is sorted first (the import starts; answered), kept (it stays
    /// the person's, under Wartet auf dich) or put into the trash of the storage – but for the files another device of the person relies on: they go into the
    /// folder of that one (<see cref="HandOverAsync"/>). Denied for a device that is not theirs; the trash needs the role Editor.
    /// </summary>
    public static async Task<Outcome<Guid?>> RemoveAsync(AppDbContext db, StorageConnections connections, long userId, long deviceId, DeviceFolderChoice choice, CancellationToken ct = default)
    {
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && d.UserId == userId, ct);
        if (device is null)
        {
            return Outcome<Guid?>.Denied();
        }

        Guid? token = null;
        var folders = await db.ImportFolders.Where(f => f.DeviceId == device.Id).ToListAsync(ct);
        if (choice == DeviceFolderChoice.Sort)
        {
            var sorted = await SortAsync(db, userId, device, null, automatic: false, ct: ct);
            if (sorted.Ok)
            {
                token = sorted.Value!.Token;
            }
            else if (sorted.Status != ChangeStatus.Conflict)
            {
                return Outcome<Guid?>.Fail(sorted.Message ?? Text.T("Api.Error.Forbidden"));
            }
        }
        else if (choice == DeviceFolderChoice.Trash)
        {
            var stamp = ImportFolders.Stamp();
            foreach (var folder in folders)
            {
                if (await StorageAccess.FindAsync(db, userId, folder.StorageId, AccessRole.Editor, ct) is not { } found || found.Storage.IsReadOnly)
                {
                    return Outcome<Guid?>.Fail(Text.T("Marks.Error.ReadOnly"));
                }

                var provider = connections.Create(found.Storage);
                try
                {
                    var below = folder.Path + "/";
                    foreach (var item in await db.BackupItems.AsNoTracking().Where(b => b.DeviceId == device.Id && b.StorageId == folder.StorageId && b.State == BackupState.Waiting
                        && b.Path!.StartsWith(below)).OrderBy(b => b.Id).ToListAsync(ct))
                    {
                        using var change = await LibraryChanges.BeginAsync(db, folder.StorageId, ct);
                        if (await HandOverAsync(db, connections, found.Storage, item, CancellationToken.None) is { } moved)
                        {
                            // should the folder stay after all, this device has the photo there now
                            await db.BackupItems.Where(b => b.Id == item.Id)
                                .ExecuteUpdateAsync(u => u.SetProperty(b => b.State, BackupState.There).SetProperty(b => b.Path, moved), CancellationToken.None);
                        }
                    }

                    if (await provider.GetAsync(folder.Path, ct) is { IsFolder: true })
                    {
                        var target = await ImportFolders.TrashTargetAsync(provider, stamp, folder.Path, ct);
                        await StorageFolders.EnsureAsync(provider, AlbumNames.ParentOf(target), ct);
                        await provider.MoveAsync(folder.Path, target, overwrite: false, ct);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return Outcome<Guid?>.Fail(StorageErrors.Message(ex));
                }

                db.ImportFolders.Remove(folder);
            }
        }

        // kept (also while it is sorted): the folders stay the person's; their files are found by a look at the storage
        foreach (var folder in folders.Where(f => db.Entry(f).State != EntityState.Deleted))
        {
            folder.DeviceId = null;
        }

        if (device.AppTokenId is { } tokenId && await db.AppTokens.FirstOrDefaultAsync(t => t.Id == tokenId && t.UserId == userId && !t.IsRevoked, ct) is { } connection)
        {
            connection.IsRevoked = true;
        }

        db.Devices.Remove(device);
        ActivityLog.Add(db, userId, "device", device.Name, "removed: " + choice.ToString().ToLowerInvariant());
        await db.SaveChangesAsync(CancellationToken.None);
        Apps.AppAccess.Invalidate();
        return Outcome<Guid?>.Success(token);
    }

    /// <summary>Switched on, the automatic sorting starts at once with what waits.</summary>
    private static void Switch(Device device, bool on)
    {
        device.AutoSortDate = on && !device.AutoSort ? null : device.AutoSortDate;
        device.AutoSort = on;
    }

    /// <summary>Switches the automatic sorting of a device of the person on or off; false when it is not theirs.</summary>
    public static async Task<bool> SetAutoSortAsync(AppDbContext db, long userId, long deviceId, bool on, CancellationToken ct = default)
    {
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && d.UserId == userId, ct);
        if (device is null)
        {
            return false;
        }

        Switch(device, on);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Starts the import of the waiting files of a device of the person, of one year or all (the button Einsortieren), or answers their open review of them; not found when it is not
    /// theirs.
    /// </summary>
    public static async Task<LibraryChange<ImportStart>> SortAsync(AppDbContext db, long userId, long deviceId, int? year = null, CancellationToken ct = default)
        => await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && d.UserId == userId, ct) is { } device
            ? await SortAsync(db, userId, device, null, automatic: false, year, ct)
            : LibraryChange<ImportStart>.Fail(ChangeStatus.NotFound);

    // ---- the pieces ---------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The photos imported files became, once a scan recorded them: by where the import put them, else by their content among the photos of the libraries the person
    /// may change (<paramref name="writable"/>; also of a file that was there already as a waiting file of another device, once that one is in the library). A file
    /// whose library counts no more (removed, or only seen now) becomes the photo of its content in one that does (the same NAS added again).
    /// </summary>
    private static async Task ResolveAsync(AppDbContext db, long[] writable, IEnumerable<BackupItem> items, CancellationToken ct)
    {
        var open = items.Where(b => b.ContentHash.Length > 0 && (!Counts(b, writable) || (b.State is BackupState.Imported or BackupState.There && b.MediaId is null)))
            .DistinctBy(b => b.Id).ToList();
        if (open.Count == 0)
        {
            return;
        }

        foreach (var item in open)
        {
            var counts = Counts(item, writable);
            var found = counts && item.State == BackupState.Imported && item.StorageId is { } storageId && item.Path is { } path
                ? await db.Media.Where(m => m.StorageId == storageId && m.Path == path).Select(m => new { m.Id, m.StorageId, m.Traits }).FirstOrDefaultAsync(ct)
                : null;
            found ??= await db.Media.Where(m => m.ContentHash == item.ContentHash && m.Size == item.Size && writable.Contains(m.StorageId)).OrderBy(m => m.Id)
                .Select(m => new { m.Id, m.StorageId, m.Traits }).FirstOrDefaultAsync(ct);
            if (found is null)
            {
                continue;
            }

            item.MediaId = await ShownIdAsync(db, found.Id, found.Traits, ct);
            if (!counts)
            {
                (item.State, item.StorageId, item.Path) = (BackupState.There, found.StorageId, null);
            }

            await db.BackupItems.Where(b => b.Id == item.Id).ExecuteUpdateAsync(u => u.SetProperty(b => b.MediaId, item.MediaId).SetProperty(b => b.State, item.State)
                .SetProperty(b => b.StorageId, item.StorageId).SetProperty(b => b.Path, item.Path), ct);
        }
    }

    /// <summary>
    /// The heart of a phone's favourites, at the end of a scan of the library they were imported into: once per file, so a heart the person takes away stays
    /// away. A photo that was there already keeps what it has.
    /// </summary>
    public static async Task FavoritesAsync(AppDbContext db, long storageId, CancellationToken ct = default)
    {
        var found = await (from b in db.BackupItems
                           where b.Favorite && b.State == BackupState.Imported && b.StorageId == storageId && b.Resource != "pairedVideo"
                           join m in db.Media on new { StorageId = storageId, Path = b.Path! } equals new { m.StorageId, m.Path }
                           select new { b.Id, b.Device!.UserId, MediaId = m.Id }).ToListAsync(ct);
        foreach (var person in found.GroupBy(f => f.UserId))
        {
            await LibraryService.SetFavoriteAsync(db, person.Key, person.Select(f => f.MediaId).Distinct().ToList(), true, ct);
            var done = person.Select(f => f.Id).ToList();
            await db.BackupItems.Where(b => done.Contains(b.Id)).ExecuteUpdateAsync(u => u.SetProperty(b => b.Favorite, false), ct);
        }
    }

    /// <summary>The photo a person sees of a record: the photo of a Live Photo for its video.</summary>
    private static async Task<long> ShownIdAsync(AppDbContext db, long id, MediaTraits traits, CancellationToken ct)
        => (traits & MediaTraits.LiveVideo) != 0 && await db.Media.Where(m => m.LiveVideoId == id).Select(m => (long?)m.Id).FirstOrDefaultAsync(ct) is { } photo ? photo : id;

    private static string? Cut(string? text, int max)
    {
        var value = new string((text ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        return value.Length > max ? value[..max] : value;
    }
}
