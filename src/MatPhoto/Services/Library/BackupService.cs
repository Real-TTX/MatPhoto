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
public sealed record BackupUpload(string Asset, string Resource, string FileName, DateTimeOffset? TakenDate, DateTimeOffset? Modified);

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
/// rule: what the person's libraries or the waiting files of their devices have already is not written (<see cref="BackupState.There"/>). Sorting the files into
/// albums is the smart import of the web (<see cref="ImportService"/>; by hand, or automatically). Every function works only on the devices of the person who
/// asks; backing up and sorting need the role Editor on the library.
/// </summary>
public static class BackupService
{
    public const int KeyMax = 100;
    public const int NameMax = 120;
    public const int AppMax = 40;
    public const int AssetMax = 200;

    /// <summary>How long a device uploads nothing before its files are sorted by themselves (<see cref="Device.AutoSort"/>).</summary>
    public static readonly TimeSpan AutoSortQuiet = TimeSpan.FromMinutes(30);

    /// <summary>How often the automatic sorting starts an import of a device at most.</summary>
    public static readonly TimeSpan AutoSortEvery = TimeSpan.FromHours(1);

    /// <summary>The resources of an asset a device sends: the photo, a video, the video of a Live Photo.</summary>
    public static readonly IReadOnlyList<string> Resources = ["photo", "video", "pairedVideo"];

    /// <summary>Whether a text is the id of a device (the header <c>X-Mat-Device</c>): 1 to 100 visible ASCII characters.</summary>
    public static bool IsKey(string? key) => key is { Length: > 0 and <= KeyMax } && key.All(c => c is > ' ' and <= '~');

    // ---- the device --------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The device of a person by its id (made at its first call: named as its connection named itself, without a library). Connecting it again keeps it: it
    /// takes the connection it calls with (<paramref name="tokenId"/>).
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
            device.AutoSort = auto;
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
        var counts = await db.BackupItems.Where(b => ids.Contains(b.DeviceId)).GroupBy(b => new { b.DeviceId, b.State })
            .Select(g => new { g.Key.DeviceId, g.Key.State, Count = g.Count(), Bytes = g.Sum(b => b.Size) }).ToListAsync(ct);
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
    /// second app on the same phone), else by the content hash (and the size when it is given) among the photos the person sees and the waiting files of their
    /// devices. A file discarded answers <see cref="BackupState.There"/>: the device never sends it again.
    /// </summary>
    public static async Task<IReadOnlyList<KnownAnswer>> KnownAsync(AppDbContext db, long userId, Device device, IReadOnlyList<KnownQuestion> questions, CancellationToken ct = default)
    {
        var assets = questions.Select(q => q.Asset).Distinct().ToList();
        var mine = await db.BackupItems.Where(b => b.Device!.UserId == userId && assets.Contains(b.Asset)).ToListAsync(ct);
        var hashes = questions.Where(q => q.Hash is not null).Select(q => q.Hash!).Distinct().ToList();
        var visible = await StorageAccess.VisibleIdsAsync(db, userId, ct);
        var media = hashes.Count == 0 ? [] : await db.Media.Where(m => hashes.Contains(m.ContentHash) && visible.Contains(m.StorageId))
            .Select(m => new { m.Id, m.StorageId, m.ContentHash, m.Size, m.Traits }).ToListAsync(ct);
        var twins = hashes.Count == 0 ? [] : await db.BackupItems.Where(b => b.Device!.UserId == userId && hashes.Contains(b.ContentHash)).ToListAsync(ct);
        await ResolveAsync(db, userId, mine.Concat(twins), ct);

        var answers = new List<KnownAnswer>();
        foreach (var q in questions)
        {
            var own = mine.FirstOrDefault(b => b.DeviceId == device.Id && b.Asset == q.Asset && b.Resource == q.Resource)
                ?? mine.Where(b => b.Asset == q.Asset && b.Resource == q.Resource).OrderBy(b => b.Id).FirstOrDefault();
            if (own is null && q.Hash is { } hash)
            {
                if (media.Where(m => m.ContentHash == hash && (q.Size is null || m.Size == q.Size)).OrderBy(m => m.Id).FirstOrDefault() is { } found)
                {
                    answers.Add(new KnownAnswer(q.Asset, q.Resource, BackupState.There, await ShownIdAsync(db, found.Id, found.Traits, ct), found.StorageId));
                    continue;
                }

                own = twins.Where(b => b.ContentHash == hash && (q.Size is null || b.Size == q.Size)).OrderBy(b => b.State).ThenBy(b => b.Id).FirstOrDefault();
            }

            answers.Add(own is null ? new KnownAnswer(q.Asset, q.Resource, null, null, null) : AnswerOf(q, own));
        }

        return answers;
    }

    private static KnownAnswer AnswerOf(KnownQuestion q, BackupItem item) => item.State switch
    {
        BackupState.Discarded => new KnownAnswer(q.Asset, q.Resource, BackupState.There, null, null),
        BackupState.Waiting => new KnownAnswer(q.Asset, q.Resource, BackupState.Waiting, null, item.StorageId),
        _ => new KnownAnswer(q.Asset, q.Resource, item.State, item.MediaId, item.MediaId is null ? null : item.StorageId),
    };

    // ---- a file ------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Backs up one file of a device (<paramref name="localFile"/>: its bytes in the data volume). The same asset and resource sent again answers what became of it
    /// (nothing is written twice: a retry of the background upload). The file is hashed with MatPhoto's rule; what the person's libraries have
    /// (<see cref="BackupState.There"/> with the photo) or the waiting files of their devices have (<see cref="BackupState.There"/> with that file's path) is not
    /// written. Else it goes into the folder of the device in its library, <c>&lt;YYYY&gt;/&lt;YYYY.MM&gt;</c> of when it was taken (else changed; in the time
    /// zone of the person), under the name it came with (a name taken gets <c>(2)</c>), the photo and the video of a Live Photo under one base name, with the time
    /// it was taken as the time of the file (where the storage lets MatPhoto set it). Conflict (field <c>library</c>) when the device has no library or that has
    /// no import folder; forbidden without the role Editor there.
    /// </summary>
    public static async Task<LibraryChange<BackupItem>> StoreAsync(AppDbContext db, StorageConnections connections, long userId, Device device, BackupUpload upload, string localFile,
        CancellationToken ct = default)
    {
        if (await db.BackupItems.AsNoTracking().FirstOrDefaultAsync(b => b.DeviceId == device.Id && b.Asset == upload.Asset && b.Resource == upload.Resource, ct) is { } sent)
        {
            await ResolveAsync(db, userId, [sent], ct);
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
            TakenDate = upload.TakenDate?.UtcDateTime, CreateUserId = userId,
        };
        device.LastBackupDate = DateTime.UtcNow;
        IStorageProvider? provider = null;
        try
        {
            var visible = await StorageAccess.VisibleIdsAsync(db, userId, ct);
            var there = await db.Media.Where(m => m.ContentHash == hash && m.Size == size && visible.Contains(m.StorageId)).OrderBy(m => m.Id)
                .Select(m => new { m.Id, m.StorageId, m.Traits }).FirstOrDefaultAsync(ct);
            var twin = there is not null ? null : await db.BackupItems.AsNoTracking()
                .Where(b => b.Device!.UserId == userId && b.ContentHash == hash && b.Size == size && b.State == BackupState.Waiting).OrderBy(b => b.Id).FirstOrDefaultAsync(ct);
            if (there is not null)
            {
                (item.State, item.MediaId, item.StorageId) = (BackupState.There, await ShownIdAsync(db, there.Id, there.Traits, ct), there.StorageId);
            }
            else if (twin is not null)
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
                if (upload.Resource is "photo" or "pairedVideo"
                    && await db.BackupItems.AsNoTracking().Where(b => b.DeviceId == device.Id && b.Asset == upload.Asset && b.StorageId == library.Id && b.State == BackupState.Waiting
                        && b.Path != null && (b.Resource == "photo" || b.Resource == "pairedVideo") && b.Resource != upload.Resource).Select(b => b.Path).FirstOrDefaultAsync(ct) is { } partner)
                {
                    target = AlbumNames.ParentOf(partner);
                    name = Path.GetFileNameWithoutExtension(AlbumNames.FolderName(partner)) + Path.GetExtension(upload.FileName);
                }

                await StorageFolders.EnsureAsync(provider, target, ct);
                var path = await ImportFolders.WriteFreeAsync(provider, target, name, localFile, ct);
                if (provider.LocalPathOf(path) is { } local)
                {
                    File.SetLastWriteTimeUtc(local, time.UtcDateTime);
                }

                (item.State, item.StorageId, item.Path) = (BackupState.Waiting, library.Id, path);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return LibraryChange<BackupItem>.Fail(ChangeStatus.Failed, StorageErrors.Message(ex), "file");
        }

        db.BackupItems.Add(item);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException)
        {
            // the same file sent twice at one moment: the one saved first; the copy this wrote goes into the trash
            db.Entry(item).State = EntityState.Detached;
            if (provider is not null && item.Path is { } written)
            {
                try
                {
                    await ImportFolders.TrashFileAsync(provider, written, ImportFolders.Stamp(), CancellationToken.None);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    StorageErrors.Log?.LogInformation("The second copy {Path} stays: {Message}", written, StorageErrors.Message(ex));
                }
            }

            return LibraryChange<BackupItem>.Success(await db.BackupItems.AsNoTracking().FirstAsync(b => b.DeviceId == device.Id && b.Asset == upload.Asset && b.Resource == upload.Resource,
                CancellationToken.None));
        }

        return LibraryChange<BackupItem>.Success(item);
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
    /// library (when none wait there, in the library where most wait) – never those an import that has not ended holds. A person who sorts while their review of
    /// the device's files is open goes on there (<see cref="ImportStart.Reopened"/>: all files, or files given that it holds all). Needs the role Editor on the
    /// library; invalid (field <c>items</c>) for a file that is not a waiting one of the device or files of two libraries, a conflict (<c>items</c>) when nothing
    /// is left to sort. <paramref name="automatic"/>: the automatic sorting (its suggestions are imported unchanged; it never takes a file an import left waiting
    /// on purpose, <see cref="BackupItem.SkippedDate"/>).
    /// </summary>
    public static async Task<LibraryChange<ImportStart>> SortAsync(AppDbContext db, long userId, Device device, IReadOnlyCollection<long>? ids, bool automatic,
        CancellationToken ct = default)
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
            items = all.Where(b => b.StorageId == library).ToList();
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

        // the person's review of these files is open: they go on there (never a second import of one folder, never a dead end)
        if (!automatic && (ids is null || free.Count == 0) && await ImportFolders.OpenReviewAsync(db, userId, storageId, folder, ct) is { } open)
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
    /// sends it again (<see cref="KnownAsync"/> answers <c>there</c>). Invalid (<c>items</c>) for a file that is not a waiting one of the device; a conflict when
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
            var (provider, _) = providers[item.StorageId!.Value];
            try
            {
                await ImportFolders.TrashFileAsync(provider, item.Path!, stamp, CancellationToken.None);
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
    /// The devices whose files are sorted by themselves and are due – they uploaded nothing for <see cref="AutoSortQuiet"/>, their last automatic import is at
    /// least <see cref="AutoSortEvery"/> ago, files wait that no import left waiting on purpose (<see cref="BackupItem.SkippedDate"/>) – each get an import of
    /// those files, marked automatic (the worker takes the suggestions as they are). A device whose import cannot start now (its files held, no right) is tried
    /// again an hour later. Answers the imports started.
    /// </summary>
    public static async Task<int> AutoSortAsync(AppDbContext db, DateTime now, CancellationToken ct = default)
    {
        var quiet = now - AutoSortQuiet;
        var every = now - AutoSortEvery;
        var due = await db.Devices.Where(d => d.AutoSort && d.LibraryId != null && d.LastBackupDate != null && d.LastBackupDate <= quiet
            && (d.AutoSortDate == null || d.AutoSortDate <= every) && db.BackupItems.Any(b => b.DeviceId == d.Id && b.State == BackupState.Waiting && b.SkippedDate == null))
            .ToListAsync(ct);
        var started = 0;
        foreach (var device in due)
        {
            var sorted = await SortAsync(db, device.UserId, device, null, automatic: true, ct);
            device.AutoSortDate = now;
            await db.SaveChangesAsync(ct);
            started += sorted.Ok ? 1 : 0;
        }

        return started;
    }

    /// <summary>
    /// After the run of an import of an import folder (also one that failed halfway): the waiting files of devices it imported are
    /// <see cref="BackupState.Imported"/> where it put them, in the library it put them in (the photo is looked up once a scan recorded it), those it discarded
    /// <see cref="BackupState.Discarded"/>, those the library had already <see cref="BackupState.There"/> (their copy went into the trash). A file it left
    /// waiting on purpose gets <see cref="BackupItem.SkippedDate"/>, so the automatic sorting does not take it again: a file the review decided not to import
    /// (skipped, its album switched off, discarded – also when the trash refused it –, but not as a rule of the inbox discarded it: the automatic sorting does
    /// the same), a file nobody could read and a copy of a file left on purpose. A file the run did not reach (it failed halfway) or could not move waits without
    /// it – an automatic run too: the automatic sorting tries it again an hour later.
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
                    (backup.State, backup.Path, backup.StorageId, backup.MediaId) = (BackupState.Imported, target, item.TargetStorageId ?? session.TargetStorageId ?? storageId, null);
                }
                else if (item.State == ImportItemState.Discarded)
                {
                    // discarded in the review or by a rule of the inbox: in the trash, never uploaded again
                    (backup.State, backup.Path) = (BackupState.Discarded, null);
                }
                else if (item.State == ImportItemState.Skipped && (item.DuplicateOfMediaId is not null || item.DuplicateOfItemId is not null))
                {
                    (backup.State, backup.Path, backup.MediaId) = (BackupState.There, null, item.DuplicateOfMediaId);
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
    /// the person's, under Wartet auf dich) or put into the trash of the storage. Denied for a device that is not theirs; the trash needs the role Editor.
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
            var sorted = await SortAsync(db, userId, device, null, automatic: false, ct);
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

    /// <summary>Switches the automatic sorting of a device of the person on or off; false when it is not theirs.</summary>
    public static async Task<bool> SetAutoSortAsync(AppDbContext db, long userId, long deviceId, bool on, CancellationToken ct = default)
    {
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && d.UserId == userId, ct);
        if (device is null)
        {
            return false;
        }

        device.AutoSort = on;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Starts the import of the waiting files of a device of the person (the button Einsortieren), or answers their open review of them; not found when it is not
    /// theirs.
    /// </summary>
    public static async Task<LibraryChange<ImportStart>> SortAsync(AppDbContext db, long userId, long deviceId, CancellationToken ct = default)
        => await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && d.UserId == userId, ct) is { } device
            ? await SortAsync(db, userId, device, null, automatic: false, ct)
            : LibraryChange<ImportStart>.Fail(ChangeStatus.NotFound);

    // ---- the pieces ---------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The photos imported files became, once a scan recorded them: by where the import put them, else by their content among the photos the person sees (also of a
    /// file that was there already as a waiting file of another device, once that one is in the library).
    /// </summary>
    private static async Task ResolveAsync(AppDbContext db, long userId, IEnumerable<BackupItem> items, CancellationToken ct)
    {
        var open = items.Where(b => b.State is BackupState.Imported or BackupState.There && b.MediaId is null && b.ContentHash.Length > 0).DistinctBy(b => b.Id).ToList();
        if (open.Count == 0)
        {
            return;
        }

        var visible = await StorageAccess.VisibleIdsAsync(db, userId, ct);
        foreach (var item in open)
        {
            var found = item.State == BackupState.Imported && item.StorageId is { } storageId && item.Path is { } path
                ? await db.Media.Where(m => m.StorageId == storageId && m.Path == path).Select(m => new { m.Id, m.Traits }).FirstOrDefaultAsync(ct)
                : null;
            found ??= await db.Media.Where(m => m.ContentHash == item.ContentHash && m.Size == item.Size && visible.Contains(m.StorageId)).OrderBy(m => m.Id)
                .Select(m => new { m.Id, m.Traits }).FirstOrDefaultAsync(ct);
            if (found is not null)
            {
                var id = await ShownIdAsync(db, found.Id, found.Traits, ct);
                item.MediaId = id;
                await db.BackupItems.Where(b => b.Id == item.Id).ExecuteUpdateAsync(u => u.SetProperty(b => b.MediaId, id), ct);
            }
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
