using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Accounts;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>
/// A folder of an import folder with files that wait to be sorted (the top of the page Import, <c>import/waiting</c>): a web upload, the backup of a device, or – for
/// an administrator – a folder nobody owns (<paramref name="Owned"/> false, no <paramref name="Kind"/>). <paramref name="Count"/> leaves out the files an import
/// that has not ended holds (<paramref name="Held"/>); <paramref name="Review"/>: the import of the person that is not done with it (collecting, analysing, in
/// review) – the person goes on there (Weiter prüfen) –, <paramref name="ReviewState"/> how far it is. The backup of a device says its years besides
/// (<paramref name="Periods"/>, the newest first), counts a Live Photo once, and whether it is sorted by itself (<paramref name="AutoSort"/>).
/// </summary>
public sealed record WaitingFolder(long StorageId, string StorageName, string Path, string Name, ImportFolderKind? Kind, long? DeviceId, string? DeviceName, int Count, long Bytes,
    bool Owned, int Held = 0, Guid? Review = null, ImportState? ReviewState = null, IReadOnlyList<WaitingPeriod>? Periods = null, bool? AutoSort = null);

/// <summary>The import folder of a library as its tab Import shows it: the folder (null: none) and why there can be none.</summary>
public sealed record ImportFolderSetting(long StorageId, string Name, string? Path, bool IsLibrary, bool IsReadOnly);

/// <summary>
/// The import folder of a library (<see cref="Storage.ImportPath"/>, <c>Imports</c>): everything that is imported lies on the storage of its library from the first
/// moment, in a folder MatPhoto never scans and never shows as albums. Below it MatPhoto makes one folder per source and keeps whose it is (<see cref="ImportFolder"/>):
/// <c>Imports/2026.12.07 Anna Web</c> for the uploads of a person on a day, <c>Imports/Backup Anna iPhone</c> for the backup of a device. Sorting them is the smart
/// import of the web (<see cref="ImportService"/>, <see cref="ImportSession.Inbox"/>): the files are grouped by time and place and moved within the storage. A folder
/// somebody made there by hand belongs to nobody and is offered only to administrators. Every person sees only their own.
/// </summary>
public static class ImportFolders
{
    /// <summary>The states of an import that has not ended: the files it holds are not offered again.</summary>
    internal static readonly ImportState[] Active = [ImportState.Collecting, ImportState.Analyzing, ImportState.Review, ImportState.Importing];

    /// <summary>The states of an import the person is not done with: its review is where they go on (Weiter prüfen).</summary>
    internal static readonly ImportState[] Open = [ImportState.Collecting, ImportState.Analyzing, ImportState.Review];

    /// <summary>How many files of a folder are counted at most (a folder of a NAS somebody filled by hand).</summary>
    private const int MaxListed = 50000;

    /// <summary>The import folder of a storage (relative), or null: none set, no library, read-only.</summary>
    public static string? PathOf(Storage storage)
        => storage.IsLibrary && !storage.IsReadOnly && !string.IsNullOrWhiteSpace(storage.ImportPath) ? storage.ImportPath.Trim().Trim('/') : null;

    /// <summary>Whether a path of a storage is its import folder or lies in it (compared without the case: SMB and Windows ignore it).</summary>
    public static bool Holds(Storage storage, string? path) => PathOf(storage) is { } root && path is not null && Below(root, path.Trim('/'));

    /// <summary>The folder directly below the import folder that holds <paramref name="path"/> (<c>Imports/Backup Anna iPhone</c>); null for the import folder itself or a path outside.</summary>
    public static string? TopOf(Storage storage, string path)
    {
        if (PathOf(storage) is not { } root || !path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = path[(root.Length + 1)..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        return path[..(root.Length + 1 + (slash < 0 ? rest.Length : slash))];
    }

    /// <summary>
    /// Where the albums of an import of a library go: the default folder of the imports when it is the default library of the installation (as an upload always
    /// did), else its top – never into the import folder.
    /// </summary>
    public static string TargetFolderFor(SystemSetting settings, Storage library)
    {
        var folder = (settings.ImportFolder ?? string.Empty).Trim().Trim('/');
        return settings.ImportStorageId == library.Id && !Holds(library, folder) ? folder : string.Empty;
    }

    /// <summary>How a folder names a person: the first word of their name (<c>Anna</c>), else the part of their address before the @.</summary>
    public static string ShortName(User user)
    {
        var first = (user.DisplayName ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        var name = AlbumNames.Clean(first ?? user.Email.Split('@')[0], 40);
        return name.Length > 0 ? name : "?";
    }

    /// <summary>
    /// The folder of the uploads of a person in the web on a day (its record; the folder comes with the first file): the one of that day until it was imported,
    /// then a new one (<c>2026.12.07 Anna Web (2)</c>).
    /// </summary>
    public static async Task<ImportFolder> WebFolderAsync(AppDbContext db, IStorageProvider provider, Storage library, User user, DateOnly day, string dateFormat, CancellationToken ct)
    {
        var open = await db.ImportFolders.FirstOrDefaultAsync(f => f.StorageId == library.Id && f.UserId == user.Id && f.Kind == ImportFolderKind.Web && f.Day == day && !f.Imported, ct);
        return open ?? await NewAsync(db, provider, library, user.Id, AlbumNames.Compose(day, $"{ShortName(user)} Web", dateFormat), ImportFolderKind.Web, null, day, ct);
    }

    /// <summary>The folder of the backup of a device in a library (<c>Backup Anna iPhone</c>; its record, made the first time).</summary>
    public static async Task<ImportFolder> DeviceFolderAsync(AppDbContext db, IStorageProvider provider, Storage library, User user, Device device, CancellationToken ct)
    {
        var own = await db.ImportFolders.FirstOrDefaultAsync(f => f.StorageId == library.Id && f.DeviceId == device.Id, ct);
        return own ?? await NewAsync(db, provider, library, user.Id, AlbumNames.Clean($"Backup {ShortName(user)} {device.Name}"), ImportFolderKind.Device, device.Id, null, ct);
    }

    /// <summary>A new folder of a source below the import folder: its name, else the name with <c>(2)</c> … when a record or a folder of the storage has it.</summary>
    private static async Task<ImportFolder> NewAsync(AppDbContext db, IStorageProvider provider, Storage library, long userId, string name, ImportFolderKind kind, long? deviceId,
        DateOnly? day, CancellationToken ct)
    {
        var root = PathOf(library) ?? throw new StorageException(StorageError.Worded, Text.T("Import.Error.NoInbox"));
        var taken = (await db.ImportFolders.Where(f => f.StorageId == library.Id).Select(f => f.Path).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        name = name.Length == 0 ? "Import" : name;
        for (var n = 1; n < 1000; n++)
        {
            var candidate = $"{root}/{(n == 1 ? name : $"{name} ({n})")}";
            if (taken.Contains(candidate) || await provider.GetAsync(candidate, ct) is not null)
            {
                continue;
            }

            var folder = db.ImportFolders.Add(new ImportFolder { StorageId = library.Id, Path = candidate, UserId = userId, Kind = kind, DeviceId = deviceId, Day = day }).Entity;
            try
            {
                await db.SaveChangesAsync(ct);
                return folder;
            }
            catch (DbUpdateException)
            {
                // another request took that name a moment ago
                db.Entry(folder).State = EntityState.Detached;
                taken.Add(candidate);
            }
        }

        throw new StorageException(StorageError.Conflict);
    }

    /// <summary>The files of import folders of a library that an import which has not ended holds (by their path; <paramref name="except"/>: not this one).</summary>
    internal static async Task<HashSet<string>> HeldAsync(AppDbContext db, long storageId, long? except, CancellationToken ct)
    {
        var other = except ?? 0;
        var paths = await db.ImportItems.Where(i => i.ImportSession!.SourceStorageId == storageId && i.ImportSession.Inbox && Active.Contains(i.ImportSession.State)
            && i.ImportSessionId != other).Select(i => i.SourcePath).ToListAsync(ct);
        return paths.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// The newest import of a person that is not done with a folder of an import folder of a library (collecting, analysing or in review; its source is the
    /// folder, a folder in it or a folder it lies in), or null: the review where the person goes on (Weiter prüfen) instead of a second import of the same files.
    /// <paramref name="files"/>: only when it holds one of them (the review of the whole folder has nothing of a year that came later). A portion of the automatic
    /// sorting being analysed is nobody's review – unless <paramref name="allHeld"/>: then it is what became of the files.
    /// </summary>
    public static async Task<Guid?> OpenReviewAsync(AppDbContext db, long userId, long storageId, string folder, CancellationToken ct = default, IReadOnlyCollection<string>? files = null,
        bool allHeld = false)
    {
        foreach (var review in (await OpenReviewsAsync(db, userId, storageId, ct, allHeld)).Where(r => Covers(r, folder)))
        {
            if (files is null || await db.ImportItems.AnyAsync(i => i.ImportSession!.Token == review.Token && files.Contains(i.SourcePath), ct))
            {
                return review.Token;
            }
        }

        return null;
    }

    /// <summary>The imports of a person that are not done with folders of the import folder of a library, newest first.</summary>
    private static async Task<List<OpenReview>> OpenReviewsAsync(AppDbContext db, long userId, long storageId, CancellationToken ct, bool automatic = false)
        => (await db.ImportSessions.AsNoTracking().Where(s => s.UserId == userId && s.SourceStorageId == storageId && s.Inbox && Open.Contains(s.State)
                && (automatic || !s.Automatic || s.State == ImportState.Review))
            .OrderByDescending(s => s.CreateDate).ThenByDescending(s => s.Id).Select(s => new { s.Token, s.SourcePath, s.State }).ToListAsync(ct))
            .Select(s => new OpenReview(s.Token, (s.SourcePath ?? string.Empty).Trim('/'), s.State)).ToList();

    private sealed record OpenReview(Guid Token, string Path, ImportState State);

    private static OpenReview? ReviewOf(List<OpenReview> reviews, string folder) => reviews.FirstOrDefault(r => Covers(r, folder));

    private static bool Covers(OpenReview review, string folder)
        => folder.Trim('/') is var path && review.Path.Length > 0 && (Below(path, review.Path) || Below(review.Path, path));

    /// <summary>Whether a person may import a folder below the import folder: their own (by its record), or one nobody owns when they are an administrator.</summary>
    public static async Task<bool> MayImportAsync(AppDbContext db, long userId, long storageId, string top, CancellationToken ct = default)
    {
        var lower = top.ToLowerInvariant();
        var owner = await db.ImportFolders.Where(f => f.StorageId == storageId && f.Path.ToLower() == lower).Select(f => (long?)f.UserId).FirstOrDefaultAsync(ct);
        return owner is { } id ? id == userId : await UserAdmin.IsAdminAsync(db, userId, ct);
    }

    /// <summary>
    /// What waits for a person in the import folders of the libraries they may import into (Editor): their web uploads and the backups of their devices with the
    /// files no import holds, and – for an administrator – the folders nobody owns. A device's files are counted from its records, the others by a look at the
    /// storage (a storage known to be unreachable is left out). Folders with files, and a folder whose files the person's open review holds (count 0, with that
    /// review).
    /// </summary>
    public static async Task<IReadOnlyList<WaitingFolder>> WaitingAsync(AppDbContext db, StorageConnections connections, long userId, CancellationToken ct = default)
    {
        var admin = await UserAdmin.IsAdminAsync(db, userId, ct);
        var ids = (await AlbumService.TargetsAsync(db, userId, ct)).Select(t => t.Id).ToList();
        var storages = (await db.Storages.AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(ct)).Where(s => PathOf(s) is not null)
            .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var result = new List<WaitingFolder>();
        foreach (var storage in storages)
        {
            var root = PathOf(storage)!;
            var records = await db.ImportFolders.AsNoTracking().Include(f => f.Device).Where(f => f.StorageId == storage.Id).ToListAsync(ct);
            var held = await HeldAsync(db, storage.Id, null, ct);
            var reviews = await OpenReviewsAsync(db, userId, storage.Id, ct);

            // the backups of the person's devices, by their records
            foreach (var folder in records.Where(f => f.UserId == userId && f.DeviceId is not null).OrderBy(f => f.Path, StringComparer.CurrentCultureIgnoreCase))
            {
                var files = await db.BackupItems.Where(b => b.DeviceId == folder.DeviceId && b.StorageId == storage.Id && b.State == BackupState.Waiting && b.Path != null)
                    .Select(b => new BackupItem { Path = b.Path, Size = b.Size, Asset = b.Asset, TakenDate = b.TakenDate, CreateDate = b.CreateDate }).ToListAsync(ct);
                var photos = files.GroupBy(f => f.Asset, StringComparer.Ordinal).Select(g => (Year: BackupPeriods.YearOf(g.First()), Free: g.Any(f => !held.Contains(f.Path!)))).ToList();
                var review = ReviewOf(reviews, folder.Path);
                if (photos.Any(p => p.Free) || review is not null)
                {
                    var years = photos.GroupBy(p => p.Year).OrderByDescending(g => g.Key).Select(g =>
                    {
                        var own = reviews.FirstOrDefault(r => string.Equals(r.Path, $"{folder.Path}/{g.Key}", StringComparison.OrdinalIgnoreCase));
                        return new WaitingPeriod(g.Key, g.Count(p => p.Free), own?.Token, g.Count(p => !p.Free), own?.State);
                    }).ToList();
                    result.Add(new WaitingFolder(storage.Id, storage.Name, folder.Path, AlbumNames.FolderName(folder.Path), ImportFolderKind.Device, folder.DeviceId,
                        folder.Device?.Name, photos.Count(p => p.Free), files.Where(f => !held.Contains(f.Path!)).Sum(f => f.Size), true, photos.Count(p => !p.Free), review?.Token, review?.State,
                        years, folder.Device?.AutoSort));
                }
            }

            // the rest by a look at the storage: web uploads, the folder of a device removed and kept, and the folders nobody owns
            if (connections.StatusOf(storage.Id) is { Reachable: false })
            {
                continue;
            }

            var provider = connections.Create(storage);
            IReadOnlyList<StorageEntry> tops;
            try
            {
                tops = await provider.ListAsync(root, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // no import folder yet (nothing came), or the storage fails: nothing waits there for now
                continue;
            }

            foreach (var entry in tops.Where(e => e.IsFolder && MediaFormats.IsScanned(e.Name)).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var record = records.FirstOrDefault(f => string.Equals(f.Path, entry.Path, StringComparison.OrdinalIgnoreCase));
                if (record is { DeviceId: not null } || (record is not null ? record.UserId != userId : !admin))
                {
                    continue; // a device's (counted above), or somebody else's
                }

                var files = await FilesAsync(provider, entry.Path, ct);
                var free = files.Where(f => !held.Contains(f.Path)).ToList();
                var review = ReviewOf(reviews, entry.Path);
                if (free.Count > 0 || review is not null)
                {
                    result.Add(new WaitingFolder(storage.Id, storage.Name, entry.Path, entry.Name, record?.Kind, null, null, free.Count, free.Sum(f => f.Size), record is not null,
                        files.Count - free.Count, review?.Token, review?.State));
                }
            }
        }

        return result;
    }

    /// <summary>The folders below the import folders of every library that belong to nobody (Administration → Geräte), with their files; null for anybody but an administrator.</summary>
    public static async Task<IReadOnlyList<WaitingFolder>?> UnownedAsync(AppDbContext db, StorageConnections connections, long adminId, CancellationToken ct = default)
    {
        if (!await UserAdmin.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        var result = new List<WaitingFolder>();
        var storages = (await db.Storages.AsNoTracking().Where(s => s.IsActive).ToListAsync(ct)).Where(s => PathOf(s) is not null).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase);
        foreach (var storage in storages)
        {
            if (connections.StatusOf(storage.Id) is { Reachable: false })
            {
                continue;
            }

            var records = (await db.ImportFolders.Where(f => f.StorageId == storage.Id).Select(f => f.Path).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var provider = connections.Create(storage);
            IReadOnlyList<StorageEntry> tops;
            try
            {
                tops = await provider.ListAsync(PathOf(storage)!, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                continue;
            }

            foreach (var entry in tops.Where(e => e.IsFolder && MediaFormats.IsScanned(e.Name) && !records.Contains(e.Path)).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var files = await FilesAsync(provider, entry.Path, ct);
                result.Add(new WaitingFolder(storage.Id, storage.Name, entry.Path, entry.Name, null, null, null, files.Count, files.Sum(f => f.Size), false));
            }
        }

        return result;
    }

    /// <summary>
    /// After an import of an import folder ran: its web folder counts as imported (a later upload of that day goes into a new one), and the record of a folder
    /// that went (left empty, into the trash) goes too – never the folder of a device.
    /// </summary>
    internal static async Task ClosedAsync(AppDbContext db, Storage storage, IStorageProvider provider, string path, CancellationToken ct)
    {
        var top = TopOf(storage, path);
        if (top is null)
        {
            return;
        }

        var lower = top.ToLowerInvariant();
        var record = await db.ImportFolders.FirstOrDefaultAsync(f => f.StorageId == storage.Id && f.Path.ToLower() == lower, ct);
        if (record is null)
        {
            return;
        }

        record.Imported = true;
        try
        {
            if (record.DeviceId is null && await provider.GetAsync(record.Path, ct) is null)
            {
                db.ImportFolders.Remove(record);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StorageErrors.Log?.LogInformation("The import folder {Path} could not be looked at: {Message}", record.Path, StorageErrors.Message(ex));
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>The photos and videos in a folder and the folders below it (without those a scan skips), at most <see cref="MaxListed"/>.</summary>
    internal static async Task<List<StorageEntry>> FilesAsync(IStorageProvider provider, string folder, CancellationToken ct)
    {
        var files = new List<StorageEntry>();
        var open = new Stack<string>();
        open.Push(folder);
        while (open.TryPop(out var path) && files.Count < MaxListed)
        {
            IReadOnlyList<StorageEntry> entries;
            try
            {
                entries = await provider.ListAsync(path, ct);
            }
            catch (StorageException ex) when (ex.Code is StorageError.NotFound or StorageError.AccessDenied && path != folder)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (entry.IsFolder)
                {
                    if (MediaFormats.IsScanned(entry.Name))
                    {
                        open.Push(entry.Path);
                    }
                }
                else if (MediaFormats.IsMedia(entry.Name))
                {
                    files.Add(entry);
                }
            }
        }

        return files;
    }

    /// <summary>Moves a file (and its sidecar) of an import folder into the trash folder of the storage (<c>.matphoto-trash/&lt;stamp&gt;/&lt;path&gt;</c>); a file gone already is fine.</summary>
    internal static async Task TrashFileAsync(IStorageProvider provider, string path, string stamp, CancellationToken ct)
    {
        foreach (var file in new[] { path, XmpSidecar.SidecarOf(path) })
        {
            if (await provider.GetAsync(file, ct) is not { IsFolder: false })
            {
                continue;
            }

            var target = await TrashTargetAsync(provider, stamp, file, ct);
            await StorageFolders.EnsureAsync(provider, AlbumNames.ParentOf(target), ct);
            await provider.MoveAsync(file, target, overwrite: false, ct);
        }
    }

    /// <summary>
    /// Where a file or folder goes in the trash folder of its storage: <c>.matphoto-trash/&lt;stamp&gt;/&lt;path&gt;</c>, else – something of that path went
    /// there in the same second – <c>&lt;stamp&gt;-2/&lt;path&gt;</c> …
    /// </summary>
    internal static async Task<string> TrashTargetAsync(IStorageProvider provider, string stamp, string path, CancellationToken ct)
    {
        for (var n = 1; n < 100; n++)
        {
            var target = $"{MediaFormats.TrashFolder}/{(n == 1 ? stamp : $"{stamp}-{n}")}/{path}";
            if (await provider.GetAsync(target, ct) is null)
            {
                return target;
            }
        }

        throw new StorageException(StorageError.Conflict);
    }

    /// <summary>
    /// Writes a file of the data volume into a folder of a storage under its name, or – when that is taken – <c>name (2).ext</c> …, never over a file there, whole
    /// or not at all (<see cref="WriteWholeAsync"/>), with the time <paramref name="modified"/>. Answers the path written. <paramref name="taken"/>: a name
    /// something else still goes by, though no file has it any more.
    /// </summary>
    internal static async Task<string> WriteFreeAsync(IStorageProvider provider, string folder, string fileName, string localFile, DateTime modified, CancellationToken ct,
        Func<string, Task<bool>>? taken = null)
    {
        await using var content = File.OpenRead(localFile);
        return await WritePartAsync(provider, folder, content, content.Length, modified,
            part => MoveFreeAsync(provider, part, folder, AlbumNames.Clean(fileName, AlbumNames.MaxFileName), ct, taken), ct);
    }

    /// <summary>
    /// Writes a file under a hidden temporary name beside its place and gives it its name when every byte is there: a copy that breaks off never lies there under
    /// the name of a photo, and leaves nothing behind. Never over a file there.
    /// </summary>
    internal static Task WriteWholeAsync(IStorageProvider provider, string path, Stream content, long length, DateTime? modified, CancellationToken ct)
        => WritePartAsync(provider, AlbumNames.ParentOf(path), content, length, modified, async part =>
        {
            await provider.MoveAsync(part, path, overwrite: false, ct);
            return path;
        }, ct);

    /// <summary>
    /// Puts a file in the place of the one at <paramref name="path"/>, whole or not at all as <see cref="WriteWholeAsync"/>: whoever reads it has the one before or the new
    /// one. A protocol that does not rename onto a file writes in place.
    /// </summary>
    internal static async Task ReplaceWholeAsync(IStorageProvider provider, string path, Func<Stream> open, CancellationToken ct)
    {
        try
        {
            await using var content = open();
            await WritePartAsync(provider, AlbumNames.ParentOf(path), content, content.Length, null, async part =>
            {
                await provider.MoveAsync(part, path, overwrite: true, ct);
                return path;
            }, ct);
        }
        catch (StorageException ex) when (ex.Code is StorageError.Conflict or StorageError.NotSupported)
        {
            await using var content = open();
            await provider.WriteAsync(path, content, content.Length, overwrite: true, ct);
        }
    }

    private static async Task<string> WritePartAsync(IStorageProvider provider, string folder, Stream content, long length, DateTime? modified, Func<string, Task<string>> place,
        CancellationToken ct)
    {
        var name = $"{PartStart}{Guid.NewGuid():n}{PartEnd}";
        var part = folder.Length == 0 ? name : $"{folder}/{name}";
        string path;
        try
        {
            await provider.WriteAsync(part, content, length, overwrite: false, ct);
            if (!BackupService.IsWhole(provider, await provider.GetAsync(part, ct), length))
            {
                throw new StorageException(StorageError.Remote);
            }

            path = await place(part);
        }
        catch (Exception ex)
        {
            try
            {
                if (await provider.GetAsync(part, CancellationToken.None) is not null)
                {
                    await provider.DeleteAsync(part, CancellationToken.None);
                }
            }
            catch (Exception)
            {
                // the storage is gone: the part goes with a later scan (RemovePartsAsync)
            }

            var error = await StorageErrors.OfWriteAsync(provider, ex, length);
            if (ReferenceEquals(error, ex))
            {
                throw;
            }

            throw error;
        }

        try
        {
            if (modified is { } time && provider.LocalPathOf(path) is { } local)
            {
                File.SetLastWriteTimeUtc(local, DateTime.SpecifyKind(time, DateTimeKind.Utc));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // a mount that takes no times: the file is there all the same
        }

        return path;
    }

    private const string PartStart = ".matphoto-";
    private const string PartEnd = ".tmp"; // not .part: Nextcloud and ownCloud refuse such a name

    /// <summary>Deletes what a server stopped in the middle of a copy left among the files listed (<see cref="WriteWholeAsync"/>): not touched for a day.</summary>
    internal static async Task RemovePartsAsync(IStorageProvider provider, IEnumerable<StorageEntry> entries, CancellationToken ct)
    {
        foreach (var entry in entries.Where(IsOldPart))
        {
            try
            {
                await provider.DeleteAsync(entry.Path, ct);
            }
            catch (StorageException ex)
            {
                StorageErrors.Write(log => log.LogInformation("The unfinished copy {Path} stays: {Message}", entry.Path, StorageErrors.Message(ex)));
            }
        }
    }

    internal static bool IsOldPart(StorageEntry entry)
        => !entry.IsFolder && entry.Name.StartsWith(PartStart, StringComparison.Ordinal) && entry.Name.EndsWith(PartEnd, StringComparison.Ordinal)
            && entry.Modified > DateTime.UnixEpoch && entry.Modified < DateTime.UtcNow.AddDays(-1); // a server that names no time: perhaps written just now

    /// <summary>Moves a file of a storage into a folder under a name, or – when that is taken – <c>name (2).ext</c> …, never over a file there. Answers its new path.</summary>
    internal static async Task<string> MoveFreeAsync(IStorageProvider provider, string from, string folder, string name, CancellationToken ct,
        Func<string, Task<bool>>? taken = null)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var n = 1; n < 1000; n++)
        {
            var candidate = n == 1 ? name : $"{stem} ({n}){extension}";
            var path = folder.Length == 0 ? candidate : $"{folder}/{candidate}";
            if (await provider.GetAsync(path, ct) is not null || (taken is not null && await taken(path)))
            {
                continue;
            }

            try
            {
                await provider.MoveAsync(from, path, overwrite: false, ct);
                return path;
            }
            catch (StorageException ex) when (ex.Code == StorageError.Conflict)
            {
                // written by another request a moment ago: the next name
            }
            catch (StorageException) when (!ct.IsCancellationRequested)
            {
                // the answer of a remote server got lost: moved all the same?
                if (await provider.GetAsync(from, ct) is null && await provider.GetAsync(path, ct) is not null)
                {
                    return path;
                }

                throw;
            }
        }

        throw new StorageException(StorageError.Conflict);
    }

    /// <summary>The stamp of a folder in the trash for what goes there now.</summary>
    internal static string Stamp() => DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);

    // ---- the setting of a library (the tab Import of a storage) --------------------------------------------------------------------------------------

    /// <summary>The import folder of a storage for its tab Import; null for anybody but an administrator or a storage that is not there.</summary>
    public static async Task<ImportFolderSetting?> SettingAsync(AppDbContext db, long adminId, long storageId, CancellationToken ct = default)
    {
        if (!await UserAdmin.IsAdminAsync(db, adminId, ct))
        {
            return null;
        }

        var storage = await db.Storages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == storageId, ct);
        return storage is null ? null : new ImportFolderSetting(storage.Id, storage.Name, string.IsNullOrWhiteSpace(storage.ImportPath) ? null : storage.ImportPath, storage.IsLibrary,
            storage.IsReadOnly);
    }

    /// <summary>
    /// Names the import folder of a library anew, or switches it off (empty). A folder a file system takes, not one a scan skips, and none where albums of the
    /// library lie (they would be gone after the next scan). Renamed while its old folder is there, the folder moves on the storage (a new name that is a folder
    /// already is refused) and the records of its folders, of the waiting files of the devices and of the imports that have not ended follow. Switched off, the
    /// folder stays on the storage and the next scan shows what lies in it as albums; devices cannot back up into that library until it has one again.
    /// </summary>
    public static async Task<Outcome<string?>> SetPathAsync(AppDbContext db, StorageConnections connections, long adminId, long storageId, string? path, CancellationToken ct = default)
    {
        if (!await UserAdmin.IsAdminAsync(db, adminId, ct))
        {
            return Outcome<string?>.Denied();
        }

        var storage = await db.Storages.FirstOrDefaultAsync(s => s.Id == storageId, ct);
        if (storage is null)
        {
            return Outcome<string?>.Denied();
        }

        string? folder = null;
        if (!string.IsNullOrWhiteSpace(path))
        {
            var excluded = MediaFormats.ParseExcluded(storage.ExcludeFolders);
            var parts = PathGuard.Normalize(path.Trim().Replace('\\', '/')).Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0 || parts.Any(p => p is "." or ".." || AlbumNames.Clean(p) != p || !MediaFormats.IsScanned(p, excluded)) || string.Join('/', parts).Length > 500)
            {
                return Outcome<string?>.Fail(Text.T("Storages.Import.Invalid"), "ImportPath");
            }

            folder = string.Join('/', parts);
            var lower = folder.ToLowerInvariant();
            var albums = await db.Albums.Where(a => a.StorageId == storageId && (a.Path.ToLower() == lower || a.Path.ToLower().StartsWith(lower + "/")))
                .OrderBy(a => a.Path).Select(a => a.Path).Take(3).ToListAsync(ct);
            if (albums.Count > 0)
            {
                return Outcome<string?>.Fail(Text.T("Storages.Import.Albums", string.Join(", ", albums)), "ImportPath");
            }
        }

        var old = PathOf(storage);
        if (string.Equals(folder ?? string.Empty, (storage.ImportPath ?? string.Empty).Trim().Trim('/'), StringComparison.Ordinal))
        {
            return Outcome<string?>.Success(folder);
        }

        // another name: the folder moves along (when there is one), and so do the records of what lies in it
        if (old is not null && folder is not null && !string.Equals(old, folder, StringComparison.Ordinal))
        {
            var provider = connections.Create(storage);

            // the folder and the records of its files together: the daily look at the backups would let go of files whose folder has another name already
            using var change = await LibraryChanges.BeginAsync(db, storageId, ct);
            try
            {
                if (await provider.GetAsync(old, ct) is { IsFolder: true })
                {
                    if (!string.Equals(old, folder, StringComparison.OrdinalIgnoreCase) && await provider.GetAsync(folder, ct) is not null)
                    {
                        return Outcome<string?>.Fail(Text.T("Storages.Import.Exists", folder), "ImportPath");
                    }

                    await StorageFolders.EnsureAsync(provider, AlbumNames.ParentOf(folder), ct);
                    await provider.MoveAsync(old, folder, overwrite: false, CancellationToken.None);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Outcome<string?>.Fail(StorageErrors.Message(ex), "ImportPath");
            }

            await MovePathsAsync(db, storageId, old, folder, CancellationToken.None);
        }

        storage.ImportPath = folder ?? string.Empty;
        storage.UpdateState = SoftEntity.Updated;
        ActivityLog.Add(db, adminId, "storage", storage.Name, "import folder: " + (folder ?? "-"), storageId: storageId);
        await db.SaveChangesAsync(CancellationToken.None);
        return Outcome<string?>.Success(folder);
    }

    /// <summary>The records below an import folder that moved: its folders, the waiting files of the devices, the imports that have not ended.</summary>
    private static async Task MovePathsAsync(AppDbContext db, long storageId, string old, string folder, CancellationToken ct)
    {
        var below = old + "/";
        var cut = old.Length;
        await db.ImportFolders.Where(f => f.StorageId == storageId && f.Path.StartsWith(below))
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.Path, f => folder + f.Path.Substring(cut)), ct);
        await db.BackupItems.Where(b => b.StorageId == storageId && (b.State == BackupState.Waiting || b.State == BackupState.There) && b.Path!.StartsWith(below))
            .ExecuteUpdateAsync(u => u.SetProperty(b => b.Path, b => folder + b.Path!.Substring(cut)), ct);
        await db.ImportItems.Where(i => i.ImportSession!.SourceStorageId == storageId && i.ImportSession.Inbox && Active.Contains(i.ImportSession.State) && i.SourcePath.StartsWith(below))
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.SourcePath, i => folder + i.SourcePath.Substring(cut)), ct);
        await db.ImportSessions.Where(s => s.SourceStorageId == storageId && s.Inbox && Active.Contains(s.State) && (s.SourcePath == old || s.SourcePath!.StartsWith(below)))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.SourcePath, s => folder + s.SourcePath!.Substring(cut)), ct);
    }

    private static bool Below(string root, string path)
        => path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
}
