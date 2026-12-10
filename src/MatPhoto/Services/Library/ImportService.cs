using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

public sealed record ImportItemView(long Id, string FileName, string SourcePath, long Size, MediaType Type, MediaTraits Traits, DateTime? TakenDate, DateSource DateSource, string? City,
    string? Country, string? CameraModel, string Hash, bool HasThumb, long? DuplicateOfMediaId, long? DuplicateOfItemId, ImportItemState State, string? Error, string? TargetPath, int Width, int Height,
    ImportFate? Fate = null, string? Rule = null, InboxRuleAction? RuleAction = null, bool RuleDismissed = false);

public sealed record ImportGroupView(long Id, int Position, string Name, DateTime? StartDate, DateTime? EndDate, string? Place, string Reason, bool Include, long? ExistingAlbumId,
    IReadOnlyList<ImportItemView> Items, ImportFate Fate = ImportFate.Import);

public sealed record ImportView(long Id, Guid Token, ImportSource Source, string? SourceName, string? SourcePath, bool MoveFiles, ImportState State, long? TargetStorageId, string TargetFolder,
    int TotalCount, int DoneCount, int ImportedCount, int SkippedCount, int FailedCount, string? Message, DateTime CreateDate, DateTime? FinishedDate, IReadOnlyList<ImportGroupView> Groups,
    IReadOnlyList<ImportItemView> Duplicates, IReadOnlyList<ImportItemView> Unreadable, bool InPlace, int Stayed, long? SourceStorageId = null, bool Inbox = false, bool Automatic = false,
    IReadOnlyList<ImportItemView>? Cleanup = null, int RejectedCount = 0, int DiscardedCount = 0);

public sealed record ImportRow(Guid Token, ImportSource Source, string? SourceName, ImportState State, int TotalCount, int ImportedCount, int SkippedCount, int FailedCount, DateTime CreateDate,
    DateTime? FinishedDate, bool Automatic = false, string? SourcePath = null);

/// <summary>
/// What the person decided on the review page: the target and, per group, its name, whether it is imported, into which album and its fate; per file a fate of
/// its own (<see cref="Items"/>: only the files named change).
/// </summary>
public sealed record ImportDecision(long? TargetStorageId, string? TargetFolder, IReadOnlyList<ImportGroupDecision> Groups, IReadOnlyList<ImportItemDecision>? Items = null);

public sealed record ImportGroupDecision(long Id, string? Name, bool Include, long? ExistingAlbumId, ImportFate Fate = ImportFate.Import);

/// <summary>
/// The fate of one file (null: as its group); <paramref name="Dismissed"/> true takes it out of "Aufräumen?" (it is imported as its group says), false puts it
/// back, null leaves it.
/// </summary>
public sealed record ImportItemDecision(long Id, ImportFate? Fate, bool? Dismissed = null);

/// <summary>A file of an import to look at: in a storage (<see cref="Storage"/> + <see cref="Path"/>) or in the staging folder (<see cref="LocalFile"/>).</summary>
public sealed record ImportFile(string FileName, string MimeType, long Size, DateTime Modified, Storage? Storage, string? Path, string? LocalFile);

/// <summary>An album that exists and might be the right one for a group (the select on the review page).</summary>
public sealed record AlbumChoice(long Id, string Name, long StorageId, DateTime? StartDate, string Path = "");

/// <summary>What a person may import from (every storage they may read; <paramref name="CanMove"/>: they may move files out of it) and into (the libraries they may change).</summary>
public sealed record ImportSources(IReadOnlyList<(StorageGrant Storage, bool CanMove)> Sources, IReadOnlyList<StorageGrant> Targets);

/// <summary>A folder below a folder of a storage (the pickers of the import), with its path relative to the storage.</summary>
public sealed record StorageFolder(string Name, string Path);

/// <summary>The folders of a folder of a storage and how many photos and videos lie in it.</summary>
public sealed record StorageFolderList(string Path, IReadOnlyList<StorageFolder> Folders, int Files);

/// <summary>
/// The smart import. The person brings files (uploads them, or names a folder of a storage: the inbox the phone syncs to, a card), MatPhoto reads every file (date,
/// place, camera, type, its thumbnail), recognises what is in the library already and what came twice, and suggests albums: photos taken close together in time and
/// place are one album, named in the pattern of the installation (<c>2023.11.09 Hamburg</c>, or the name of the folder they came from), screenshots and files without a
/// date apart. The person checks the names and MatPhoto copies (or moves) the files into the folders of the target storage, then scans them. The work runs in the
/// background (<see cref="ImportWorker"/>); these functions check that the import belongs to the person (else null = 404).
/// </summary>
public static class ImportService
{
    /// <summary>The folder of the uploads of an import in the data volume.</summary>
    public static string StagingFolder(string dataDirectory, Guid token) => Path.Combine(dataDirectory, "import", token.ToString("n"));

    /// <summary>
    /// Where an uploaded sidecar is kept in the staging folder: by the folder it came from and the name before <c>.xmp</c> (<c>IMG.JPG</c> or <c>IMG</c>),
    /// hashed – no name of the person's device becomes a path of the server.
    /// </summary>
    public static string UploadedSidecarFile(string staging, string? folder, string name) =>
        Path.Combine(staging, "sidecars", Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{folder}\n{name}"))) + ".xmp");

    /// <summary>An upload of the web into the default library (see the other overload; without the storages it waits in the data volume, as before).</summary>
    public static Task<Guid> CreateUploadAsync(AppDbContext db, long userId, CancellationToken ct = default) => CreateUploadAsync(db, null, userId, null, ct);

    /// <summary>
    /// An upload of the web. The library is the one chosen (<paramref name="libraryId"/>, one the person may import into), else the default of the installation,
    /// else the one library the person may import into. When it has an import folder the files go there, into <c>Imports/&lt;date&gt; &lt;person&gt; Web</c>
    /// (<see cref="ImportFolders.WebFolderAsync"/>: the folder of that day until it was imported) and wait there until they are imported, also when the import is
    /// cancelled; else – no import folder, no library chosen, the storage fails now – into the data volume as before (gone with a cancel).
    /// </summary>
    public static async Task<Guid> CreateUploadAsync(AppDbContext db, StorageConnections? connections, long userId, long? libraryId, CancellationToken ct = default)
    {
        var settings = await SettingsStore.LoadAsync(db, ct);
        var targets = await AlbumService.TargetsAsync(db, userId, ct);
        long? chosen = libraryId is { } asked && targets.Any(t => t.Id == asked) ? asked
            : settings.ImportStorageId is { } fixedId && targets.Any(t => t.Id == fixedId) ? fixedId
            : targets.Count == 1 ? targets[0].Id : null;
        ImportSession? session = null;
        if (connections is not null && chosen is { } id && await db.Storages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct) is { } library
            && ImportFolders.PathOf(library) is not null && await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct) is { } user)
        {
            try
            {
                var folder = await ImportFolders.WebFolderAsync(db, connections.Create(library), library, user, Dates.Today(user.TimeZone),
                    LibraryOptions.From(settings).AlbumDateFormat, ct);
                session = new ImportSession
                {
                    UserId = userId, Source = ImportSource.Upload, SourceStorageId = id, SourcePath = folder.Path, MoveFiles = true, Inbox = true, State = ImportState.Collecting,
                    TargetStorageId = id, TargetFolder = ImportFolders.TargetFolderFor(settings, library),
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                StorageErrors.Log?.LogInformation("The uploads wait in the data volume: the import folder of {Storage} could not be looked at ({Message}).", library.Name,
                    StorageErrors.Message(ex));
            }
        }

        session ??= new ImportSession
        {
            UserId = userId, Source = ImportSource.Upload, State = ImportState.Collecting, TargetStorageId = chosen ?? settings.ImportStorageId,
            TargetFolder = chosen is null || chosen == settings.ImportStorageId ? settings.ImportFolder : string.Empty,
        };
        db.ImportSessions.Add(session);
        await db.SaveChangesAsync(ct);
        return session.Token;
    }

    /// <summary>
    /// An import of files of an import folder of a library (<see cref="ImportSession.Inbox"/>): those the worker lists below <paramref name="path"/> (no
    /// <paramref name="items"/>), or exactly the files given (the waiting files of a device). Always moved, into the library itself.
    /// </summary>
    internal static async Task<ImportSession> CreateInboxAsync(AppDbContext db, long userId, Storage library, string path, IReadOnlyList<ImportItem>? items, bool automatic,
        CancellationToken ct)
    {
        var settings = await SettingsStore.LoadAsync(db, ct);
        var session = db.ImportSessions.Add(new ImportSession
        {
            UserId = userId, Source = ImportSource.Storage, SourceStorageId = library.Id, SourcePath = path, MoveFiles = true, Inbox = true, Automatic = automatic,
            State = ImportState.Analyzing, TargetStorageId = library.Id, TargetFolder = ImportFolders.TargetFolderFor(settings, library), TotalCount = items?.Count ?? 0,
        }).Entity;
        foreach (var item in items ?? [])
        {
            session.Items.Add(item);
        }

        await db.SaveChangesAsync(ct);
        return session;
    }

    /// <summary>An import of a folder of a storage (moving the files needs the role Editor on it).</summary>
    public static async Task<Outcome<Guid>> CreateFromStorageAsync(AppDbContext db, long userId, long storageId, string? path, bool move, CancellationToken ct = default)
    {
        var found = await StorageAccess.FindAsync(db, userId, storageId, move ? AccessRole.Editor : AccessRole.Viewer, ct);
        if (found is null)
        {
            // a storage the person may read but not change: they may copy out of it, not move
            return move && await StorageAccess.FindAsync(db, userId, storageId, AccessRole.Viewer, ct) is not null
                ? Outcome<Guid>.Fail(Text.T("Import.Error.SourceMove"), "move")
                : Outcome<Guid>.Fail(Text.T("Import.Error.Source"), "storage");
        }

        string folder;
        try
        {
            folder = PathGuard.Check(path ?? string.Empty);
        }
        catch (StorageException)
        {
            return Outcome<Guid>.Fail(Text.T("Import.Error.Folder"), "path");
        }

        // the import folder of a library: a folder in it is the person's own (or, for an administrator, one nobody owns) and is always moved, as new files
        if (ImportFolders.Holds(found.Value.Storage, folder))
        {
            if (ImportFolders.TopOf(found.Value.Storage, folder) is not { } top)
            {
                return Outcome<Guid>.Fail(Text.T("Import.Error.InboxRoot"), "path");
            }

            if (!await ImportFolders.MayImportAsync(db, userId, storageId, top, ct))
            {
                return Outcome<Guid>.Fail(Text.T("Import.Error.InboxOther"), "path");
            }

            if (found.Value.Role < AccessRole.Editor)
            {
                return Outcome<Guid>.Fail(Text.T("Import.Error.SourceMove"), "move");
            }

            return Outcome<Guid>.Success((await CreateInboxAsync(db, userId, found.Value.Storage, folder, null, automatic: false, ct)).Token);
        }

        // a library sorted in place: the albums go to its top, not into the import folder of the settings
        var settings = await SettingsStore.LoadAsync(db, ct);
        var target = settings.ImportStorageId ?? (found.Value.Storage.IsLibrary && found.Value.Role >= AccessRole.Editor ? storageId : null);
        var session = db.ImportSessions.Add(new ImportSession
        {
            UserId = userId, Source = ImportSource.Storage, SourceStorageId = storageId, SourcePath = folder, MoveFiles = move && !found.Value.Storage.IsReadOnly,
            State = ImportState.Analyzing, TargetStorageId = target, TargetFolder = target == storageId ? string.Empty : settings.ImportFolder,
        }).Entity;
        await db.SaveChangesAsync(ct);
        return Outcome<Guid>.Success(session.Token);
    }

    /// <summary>
    /// Takes one uploaded file into the import (only while it collects files). Answers an error in words, or null. An upload into an import folder
    /// (<see cref="CreateUploadAsync(AppDbContext, StorageConnections?, long, long?, CancellationToken)"/>) writes the file there at once – in the folder it came
    /// from below the web folder (<c>Imports/2026.12.07 Anna Web/Sommer/IMG.JPG</c>), a name taken gets <c>(2)</c>, with the time the device had – and a sidecar
    /// beside it under the name it came with; else into the data volume.
    /// </summary>
    public static async Task<string?> AddUploadAsync(AppDbContext db, long userId, Guid token, string dataDirectory, string? fileName, string? relativePath, Stream content, long? length,
        LibraryOptions options, DateTimeOffset? modified = null, StorageConnections? connections = null, CancellationToken ct = default)
    {
        var session = await db.ImportSessions.FirstOrDefaultAsync(s => s.Token == token && s.UserId == userId && s.State == ImportState.Collecting, ct);
        if (session is null)
        {
            return Text.T("Import.Error.NotCollecting");
        }

        var name = Path.GetFileName((fileName ?? string.Empty).Replace('\\', '/'));
        var relative = (relativePath ?? string.Empty).Replace('\\', '/').Trim('/');
        var from = AlbumNames.ParentOf(relative);
        if (session.SourceStorageId is { } storageId && session.SourcePath is { } root)
        {
            return await AddToInboxAsync(db, connections, userId, session, storageId, root, dataDirectory, name, from, content, length, options, modified, ct);
        }

        if (name.Length > 4 && XmpSidecar.IsSidecar(name))
        {
            // a sidecar: kept by its folder and name, no item; the run puts it beside the file of that name (ImportWorker)
            var sidecar = UploadedSidecarFile(StagingFolder(dataDirectory, token), from.Length == 0 ? null : from, name[..^4]);
            Directory.CreateDirectory(Path.GetDirectoryName(sidecar)!);
            using var bytes = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await content.ReadAsync(buffer, ct)) > 0)
            {
                if (bytes.Length + read > XmpSidecar.MaxBytes)
                {
                    return Text.T("Import.Error.TooLarge", name, Ui.Bytes(XmpSidecar.MaxBytes));
                }

                bytes.Write(buffer, 0, read);
            }

            await File.WriteAllBytesAsync(sidecar, bytes.ToArray(), ct);
            return null;
        }

        if (name.Length == 0 || !MediaFormats.IsMedia(name))
        {
            return Text.T("Import.Error.Type", name);
        }

        if (options.MaxUploadBytes > 0 && length > options.MaxUploadBytes)
        {
            return Text.T("Import.Error.TooLarge", name, Ui.Bytes(options.MaxUploadBytes));
        }

        var folder = StagingFolder(dataDirectory, token);
        Directory.CreateDirectory(folder);
        var stored = $"{Guid.NewGuid():n}{Path.GetExtension(name).ToLowerInvariant()}";
        var file = Path.Combine(folder, stored);
        long written;
        await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            await content.CopyToAsync(output, ct);
            written = output.Length;
        }

        if (options.MaxUploadBytes > 0 && written > options.MaxUploadBytes)
        {
            File.Delete(file);
            return Text.T("Import.Error.TooLarge", name, Ui.Bytes(options.MaxUploadBytes));
        }

        // the folder the file came from (an upload of a folder) helps to name its album
        db.ImportItems.Add(new ImportItem
        {
            ImportSessionId = session.Id, SourcePath = stored, FileName = name.Length > 255 ? name[..255] : name, Size = written,
            FileModified = modified is { } time && time.Year > 1970 && time < DateTimeOffset.UtcNow.AddDays(1) ? time.UtcDateTime : DateTime.UtcNow,
            SourceFolder = from.Length == 0 ? null : (from.Length > 2000 ? from[..2000] : from),
        });
        session.TotalCount++;
        await db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>An uploaded file (or its sidecar) written into the web folder of an import folder; its item points at it there.</summary>
    private static async Task<string?> AddToInboxAsync(AppDbContext db, StorageConnections? connections, long userId, ImportSession session, long storageId, string root,
        string dataDirectory, string name, string from, Stream content, long? length, LibraryOptions options, DateTimeOffset? modified, CancellationToken ct)
    {
        var sidecar = name.Length > 4 && XmpSidecar.IsSidecar(name);
        if (!sidecar && (name.Length == 0 || !MediaFormats.IsMedia(name)))
        {
            return Text.T("Import.Error.Type", name);
        }

        var max = sidecar ? XmpSidecar.MaxBytes : options.MaxUploadBytes;
        if (max > 0 && length > max)
        {
            return Text.T("Import.Error.TooLarge", name, Ui.Bytes(max));
        }

        if (connections is null || await StorageAccess.FindAsync(db, userId, storageId, AccessRole.Editor, ct) is not { } found || ImportFolders.PathOf(found.Storage) is null)
        {
            return Text.T("Import.Error.Target");
        }

        // the folder it came from below the web folder (its parts as a file system takes them, none a scan skips)
        var parts = from.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(p => AlbumNames.Clean(p, AlbumNames.MaxFileName))
            .Where(p => p.Length > 0 && MediaFormats.IsScanned(p)).ToList();
        var folder = parts.Count == 0 ? root : $"{root}/{string.Join('/', parts)}";
        var temp = Path.Combine(dataDirectory, "tmp", $"{Guid.NewGuid():n}{Path.GetExtension(name).ToLowerInvariant()}");
        Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
        try
        {
            long written;
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, ct)) > 0)
                {
                    if (max > 0 && output.Length + read > max)
                    {
                        return Text.T("Import.Error.TooLarge", name, Ui.Bytes(max));
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }

                written = output.Length;
            }

            var provider = connections.Create(found.Storage);
            if (sidecar)
            {
                // beside its file under the name it came with (IMG.JPG.xmp or Adobe's IMG.xmp): the run takes it along; one there already stays
                try
                {
                    await using var input = File.OpenRead(temp);
                    await provider.WriteAsync($"{folder}/{AlbumNames.Clean(name, AlbumNames.MaxFileName)}", input, written, overwrite: false, ct);
                }
                catch (StorageException ex) when (ex.Code == StorageError.Conflict)
                {
                    // a sidecar of that name lies there: it stays
                }

                return null;
            }

            var path = await ImportFolders.WriteFreeAsync(provider, folder, name, temp, ct);
            var time = modified is { } m && m.Year > 1970 && m < DateTimeOffset.UtcNow.AddDays(1) ? m.UtcDateTime : DateTime.UtcNow;
            if (provider.LocalPathOf(path) is { } local)
            {
                File.SetLastWriteTimeUtc(local, time);
            }

            db.ImportItems.Add(new ImportItem
            {
                ImportSessionId = session.Id, SourcePath = path, FileName = name.Length > 255 ? name[..255] : name, Size = written, FileModified = time,
                SourceFolder = from.Length == 0 ? null : (from.Length > 2000 ? from[..2000] : from),
            });
            session.TotalCount++;
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return StorageErrors.Message(ex);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>The uploads are complete: the analysis starts (in the background).</summary>
    public static async Task<bool> StartAnalysisAsync(AppDbContext db, long userId, Guid token, CancellationToken ct = default)
    {
        var session = await db.ImportSessions.FirstOrDefaultAsync(s => s.Token == token && s.UserId == userId && s.State == ImportState.Collecting, ct);
        if (session is null)
        {
            return false;
        }

        session.State = ImportState.Analyzing;
        session.Message = null;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public static async Task<ImportView?> GetAsync(AppDbContext db, long userId, Guid token, CancellationToken ct = default)
    {
        var s = await db.ImportSessions.AsNoTracking().FirstOrDefaultAsync(x => x.Token == token && x.UserId == userId, ct);
        if (s is null)
        {
            return null;
        }

        var sourceName = s.SourceStorageId is { } source ? await db.Storages.Where(x => x.Id == source).Select(x => x.Name).FirstOrDefaultAsync(ct) : null;
        var items = await db.ImportItems.AsNoTracking().Where(i => i.ImportSessionId == s.Id).OrderBy(i => i.TakenDate).ThenBy(i => i.FileName).ToListAsync(ct);
        var groups = await db.ImportGroups.AsNoTracking().Where(g => g.ImportSessionId == s.Id).OrderBy(g => g.Position).ToListAsync(ct);
        var byGroup = items.Where(i => i.ImportGroupId != null).ToLookup(i => i.ImportGroupId!.Value);
        var inPlace = IsInPlace(s);
        var rules = s.InboxRules is { } json ? InboxRules.Parse(json).Rules ?? [] : [];
        ImportItemView ViewOf(ImportItem i) => View(i, rules);
        return new ImportView(s.Id, s.Token, s.Source, sourceName, s.SourcePath, s.MoveFiles || inPlace, s.State, s.TargetStorageId, s.TargetFolder, s.TotalCount, s.DoneCount, s.ImportedCount,
            s.SkippedCount, s.FailedCount, s.Message, s.CreateDate, s.FinishedDate,
            groups.Select(g => new ImportGroupView(g.Id, g.Position, g.Name, g.StartDate, g.EndDate, g.Place, g.Reason, g.Include, g.ExistingAlbumId, byGroup[g.Id].Select(ViewOf).ToList(), g.Fate)).ToList(),
            items.Where(i => i.DuplicateOfMediaId != null || i.DuplicateOfItemId != null).Select(ViewOf).ToList(),
            items.Where(i => i.ImportGroupId == null && i.DuplicateOfMediaId == null && i.DuplicateOfItemId == null && i.State is ImportItemState.Failed).Select(ViewOf).ToList(),
            inPlace, inPlace ? items.Count(i => i.State == ImportItemState.Imported && i.TargetPath == i.SourcePath) : 0, s.SourceStorageId, s.Inbox, s.Automatic,
            items.Where(i => i.ImportGroupId != null && i.RuleIndex is { } index && index < rules.Count && !i.RuleDismissed).Select(ViewOf).ToList(),
            s.RejectedCount, s.DiscardedCount);
    }

    /// <summary>
    /// Whether an import sorts a storage in place: a folder of a library imported into the same library (a NAS connected anew). The files are moved there, never
    /// copied (that would put every photo twice into the library); a file in its album already stays, the folders left empty go into the trash. Not the files of
    /// an import folder (<see cref="ImportSession.Inbox"/>): they are new, moved into the albums like an upload.
    /// </summary>
    public static bool IsInPlace(ImportSession session)
        => session.Source == ImportSource.Storage && !session.Inbox && session.SourceStorageId is { } source && session.TargetStorageId == source;

    /// <summary>The content hash of a file of an import of the person (its thumbnail and preview in the cache), or null.</summary>
    public static async Task<string?> ItemHashAsync(AppDbContext db, long userId, Guid token, long itemId, CancellationToken ct = default)
    {
        var hash = await db.ImportItems.Where(i => i.Id == itemId && i.ImportSession!.Token == token && i.ImportSession.UserId == userId)
            .Select(i => i.ContentHash).FirstOrDefaultAsync(ct);
        return hash is { Length: > 0 } ? hash : null;
    }

    /// <summary>
    /// Where a file of an import of the person lies now, to be looked at on the review page: the staging folder of an upload, the folder of the source storage, or
    /// (once imported) its album. Null when it is not the person's or they may no longer read the storage.
    /// </summary>
    public static async Task<ImportFile?> FileAsync(AppDbContext db, long userId, Guid token, long itemId, string dataDirectory, CancellationToken ct = default)
    {
        var row = await db.ImportItems.AsNoTracking().Where(i => i.Id == itemId && i.ImportSession!.Token == token && i.ImportSession.UserId == userId)
            .Select(i => new { Item = i, i.ImportSession!.Source, i.ImportSession.SourceStorageId, i.ImportSession.TargetStorageId }).FirstOrDefaultAsync(ct);
        if (row is null)
        {
            return null;
        }

        var item = row.Item;
        var mime = MediaFormats.Of(item.FileName)?.MimeType ?? "application/octet-stream";
        var (storageId, path) = item.State == ImportItemState.Imported && item.TargetPath is { } target && row.TargetStorageId is { } into
            ? (into, target)
            : (row.SourceStorageId, item.SourcePath);
        if (row.Source == ImportSource.Upload && row.SourceStorageId is null && item.State != ImportItemState.Imported)
        {
            var file = Path.Combine(StagingFolder(dataDirectory, token), item.SourcePath);
            return File.Exists(file) ? new ImportFile(item.FileName, mime, item.Size, item.FileModified, null, null, file) : null;
        }

        if (storageId is not { } id || await StorageAccess.FindAsync(db, userId, id, AccessRole.Viewer, ct) is not { } found)
        {
            return null;
        }

        return new ImportFile(item.FileName, mime, item.Size, item.FileModified, found.Storage, path, null);
    }

    /// <summary>The imports of a person, newest first (the page History).</summary>
    public static async Task<IReadOnlyList<ImportRow>> HistoryAsync(AppDbContext db, long userId, int take, CancellationToken ct = default)
    {
        var rows = await db.ImportSessions.AsNoTracking().Where(s => s.UserId == userId).OrderByDescending(s => s.CreateDate).Take(take)
            .Select(s => new { s.Token, s.Source, s.SourceStorageId, s.SourcePath, s.State, s.TotalCount, s.ImportedCount, s.SkippedCount, s.FailedCount, s.CreateDate, s.FinishedDate, s.Automatic })
            .ToListAsync(ct);
        var ids = rows.Where(r => r.SourceStorageId != null).Select(r => r.SourceStorageId!.Value).Distinct().ToList();
        var names = await db.Storages.IgnoreQueryFilters().Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        return rows.Select(r => new ImportRow(r.Token, r.Source, r.SourceStorageId is { } id ? names.GetValueOrDefault(id) : null, r.State, r.TotalCount, r.ImportedCount, r.SkippedCount,
            r.FailedCount, r.CreateDate, r.FinishedDate, r.Automatic, r.SourcePath)).ToList();
    }

    /// <summary>The albums an import could go into: those of the storages the person may write, with the dates near the import first.</summary>
    public static async Task<IReadOnlyList<AlbumChoice>> AlbumChoicesAsync(AppDbContext db, long userId, ImportView view, CancellationToken ct = default)
    {
        var writable = await StorageAccess.WritableIdsAsync(db, userId, ct);
        var dates = view.Groups.Where(g => g.StartDate != null).Select(g => g.StartDate!.Value.Date).ToList();
        var from = dates.Count == 0 ? DateTime.MinValue : dates.Min().AddDays(-7);
        var to = dates.Count == 0 ? DateTime.MaxValue : dates.Max().AddDays(8);
        var near = await db.Albums.AsNoTracking().Where(a => writable.Contains(a.StorageId) && a.Path != string.Empty
                && ((a.StartDate != null && a.StartDate >= from && a.StartDate < to) || view.Groups.Select(g => g.ExistingAlbumId).Contains(a.Id)))
            .OrderBy(a => a.StartDate).Take(200).Select(a => new AlbumChoice(a.Id, a.Name, a.StorageId, a.StartDate, a.Path)).ToListAsync(ct);
        return near;
    }

    /// <summary>
    /// What the start of an import offers the person: every storage they may read as a source (moving out of it needs the role Editor on a storage that is not
    /// read-only) and the libraries they may import into (<see cref="AlbumService.TargetsAsync"/>; none: they may not import at all).
    /// </summary>
    public static async Task<ImportSources> SourcesAsync(AppDbContext db, long userId, CancellationToken ct = default)
    {
        var grants = await StorageAccess.ListForPersonAsync(db, userId, ct);
        return new ImportSources(grants.Select(g => (g, g.Role >= AccessRole.Editor && !g.IsReadOnly)).ToList(), await AlbumService.TargetsAsync(db, userId, ct));
    }

    /// <summary>
    /// The folders in a folder of a storage the person may read (the pickers of the import: its source and its target), by their names, without those a scan
    /// skips, and how many photos and videos lie in it. Not found when they may not read the storage; a path that is no folder of a storage is invalid, an error
    /// of the storage failed with its words (both on the field <c>path</c>).
    /// </summary>
    public static async Task<LibraryChange<StorageFolderList>> FoldersAsync(AppDbContext db, StorageConnections connections, long userId, long storageId, string? path,
        CancellationToken ct = default)
    {
        var found = await StorageAccess.FindAsync(db, userId, storageId, ct: ct);
        if (found is null)
        {
            return LibraryChange<StorageFolderList>.Fail(ChangeStatus.NotFound);
        }

        string folder;
        try
        {
            folder = PathGuard.Check(path ?? string.Empty);
        }
        catch (StorageException)
        {
            return LibraryChange<StorageFolderList>.Fail(ChangeStatus.Invalid, Text.T("Import.Error.Folder"), "path");
        }

        try
        {
            // never the import folder of a library: its folders are offered to their people on top of the page (ImportFolders.WaitingAsync)
            var entries = await connections.Create(found.Value.Storage).ListAsync(folder, ct);
            var folders = entries.Where(e => e.IsFolder && MediaFormats.IsScanned(e.Name) && !ImportFolders.Holds(found.Value.Storage, e.Path))
                .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(e => new StorageFolder(e.Name, e.Path)).ToList();
            return LibraryChange<StorageFolderList>.Success(new StorageFolderList(folder, folders, entries.Count(e => !e.IsFolder && MediaFormats.IsMedia(e.Name))));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return LibraryChange<StorageFolderList>.Fail(ChangeStatus.Failed, StorageErrors.Message(ex), "path");
        }
    }

    /// <summary>Saves the decisions of the review page; with <paramref name="start"/> the import runs (in the background). Answers the errors in words.</summary>
    public static async Task<(bool Found, List<FieldError> Errors)> DecideAsync(AppDbContext db, long userId, Guid token, ImportDecision decision, bool start, CancellationToken ct = default)
    {
        var session = await db.ImportSessions.FirstOrDefaultAsync(s => s.Token == token && s.UserId == userId && s.State == ImportState.Review, ct);
        if (session is null)
        {
            return (false, []);
        }

        var errors = new List<FieldError>();
        var writable = await StorageAccess.WritableIdsAsync(db, userId, ct);
        var groups = await db.ImportGroups.Where(g => g.ImportSessionId == session.Id).ToListAsync(ct);
        var files = await db.ImportItems.Where(i => i.ImportSessionId == session.Id && i.ImportGroupId != null).ToListAsync(ct);
        foreach (var input in decision.Items ?? [])
        {
            if (files.FirstOrDefault(i => i.Id == input.Id) is not { } file)
            {
                continue;
            }

            file.Fate = input.Fate;
            if (input.Dismissed is { } dismissed && file.RuleIndex is not null)
            {
                file.RuleDismissed = dismissed;
            }
        }

        string folder = string.Empty;
        try
        {
            folder = PathGuard.Check(decision.TargetFolder ?? string.Empty);
        }
        catch (StorageException)
        {
            errors.Add(new FieldError("TargetFolder", Text.T("Import.Error.Folder")));
        }

        var needsTarget = false;
        foreach (var input in decision.Groups)
        {
            var group = groups.FirstOrDefault(g => g.Id == input.Id);
            if (group is null)
            {
                continue;
            }

            group.Include = input.Include;
            group.Fate = input.Fate;
            group.ExistingAlbumId = null;
            if (input.ExistingAlbumId is { } albumId)
            {
                if (await db.Albums.AnyAsync(a => a.Id == albumId && writable.Contains(a.StorageId) && a.Path != string.Empty, ct))
                {
                    group.ExistingAlbumId = albumId;
                }
                else
                {
                    errors.Add(new FieldError($"Group{group.Id}", Text.T("Import.Error.Album")));
                }
            }

            var name = AlbumNames.Clean(input.Name ?? string.Empty);
            if (group.Include && group.ExistingAlbumId is null && files.Any(f => f.ImportGroupId == group.Id && FateOf(f, group) != ImportFate.Discard))
            {
                needsTarget = true;
                if (name.Length == 0)
                {
                    errors.Add(new FieldError($"Group{group.Id}", Text.T("Import.Error.Name")));
                }
            }

            group.Name = name.Length == 0 ? group.Name : name;
        }

        if (needsTarget && (decision.TargetStorageId is not { } target || !writable.Contains(target) || !(await db.Storages.AnyAsync(s => s.Id == target && !s.IsReadOnly, ct))))
        {
            errors.Add(new FieldError("TargetStorageId", Text.T("Import.Error.Target")));
        }

        // never into the import folder of the target: the albums would never be scanned
        if (decision.TargetStorageId is { } into && folder.Length > 0 && await db.Storages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == into, ct) is { } library
            && ImportFolders.Holds(library, folder))
        {
            errors.Add(new FieldError("TargetFolder", Text.T("Import.Error.IntoInbox")));
        }

        session.TargetStorageId = decision.TargetStorageId;
        session.TargetFolder = folder;
        if (errors.Count == 0 && start)
        {
            // the files of an import folder that are all in the library already: the run takes them out of it (nothing to choose)
            // a file discarded acts whether its group is switched on or not
            if (!groups.Any(g => g.Include) && !files.Any(f => f.Fate == ImportFate.Discard) && !(session.Inbox && groups.Count == 0))
            {
                errors.Add(new FieldError("Groups", Text.T("Import.Error.Nothing")));
            }
            else
            {
                session.State = ImportState.Importing;
                session.DoneCount = 0;
            }
        }

        await db.SaveChangesAsync(ct);
        return (true, errors);
    }

    /// <summary>Stops an import that is not running and removes its uploads (an import that is done stays in the history).</summary>
    public static async Task<bool> CancelAsync(AppDbContext db, long userId, Guid token, string dataDirectory, CancellationToken ct = default)
    {
        var session = await db.ImportSessions.FirstOrDefaultAsync(s => s.Token == token && s.UserId == userId, ct);
        if (session is null || session.State is ImportState.Importing or ImportState.Done)
        {
            return false;
        }

        session.State = ImportState.Cancelled;
        session.FinishedDate = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        DeleteStaging(dataDirectory, token);
        return true;
    }

    public static void DeleteStaging(string dataDirectory, Guid token)
    {
        var folder = StagingFolder(dataDirectory, token);
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (IOException)
        {
            // the housekeeping takes it later
        }
    }

    /// <summary>
    /// The suggestion for the files that are no duplicates. A folder a person made and named is one album, whatever the dates of its photos say (cameras with a
    /// clock that was never set): <c>2010 Urlaub Berlin</c> with its day folders <c>20100127</c> … is one album. The other files (no folder, the folders of a phone
    /// or a camera), ordered by their date, become groups: a new group starts when more than <see cref="LibraryOptions.ImportGapHours"/> lie between two photos on
    /// different days, or when two photos in a row were taken more than <see cref="LibraryOptions.ImportDistanceKm"/> apart. Of those, screenshots become a group
    /// per month, files without a date one group of their own.
    /// </summary>
    public static List<(ImportGroup Group, List<ImportItem> Items)> Suggest(IReadOnlyList<ImportItem> items, LibraryOptions options, DateOnly today)
    {
        var result = new List<(ImportGroup Group, List<ImportItem> Items)>();
        var usable = items.Where(i => i.State == ImportItemState.Ready && i.DuplicateOfMediaId is null && i.DuplicateOfItemId is null).ToList();

        var foldered = usable.Select(i => (Item: i, Folder: AlbumNames.AlbumFolderOf(i.SourceFolder))).Where(x => x.Folder is not null).ToList();
        foreach (var folder in foldered.GroupBy(x => x.Folder!, StringComparer.OrdinalIgnoreCase))
        {
            var list = folder.Select(x => x.Item).OrderBy(i => i.TakenDate ?? DateTime.MaxValue).ThenBy(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList();
            result.Add((DescribeFolder(list, folder.Key, options), list));
        }

        var rest = usable.Except(foldered.Select(x => x.Item)).ToList();
        var screenshots = rest.Where(i => (i.Traits & MediaTraits.Screenshot) != 0 && i.TakenDate is not null).ToList();
        var undated = rest.Where(i => i.TakenDate is null || i.DateSource == DateSource.FileDate).Except(screenshots).ToList();
        var dated = rest.Except(screenshots).Except(undated).OrderBy(i => i.TakenDate).ToList();

        var current = new List<ImportItem>();
        void Close()
        {
            if (current.Count > 0)
            {
                result.Add((Describe(current, "time", options), current));
                current = [];
            }
        }

        foreach (var item in dated)
        {
            if (current.Count > 0)
            {
                var last = current[^1];
                var gap = item.TakenDate!.Value - last.TakenDate!.Value;
                var otherDay = item.TakenDate.Value.Date != last.TakenDate.Value.Date;
                var far = item.Latitude is { } la && item.Longitude is { } lo && LastPosition(current) is { } p
                    && GeoPlaces.DistanceKm(p.Lat, p.Lon, la, lo) > options.ImportDistanceKm && gap > TimeSpan.FromHours(1);
                if ((gap > TimeSpan.FromHours(options.ImportGapHours) && otherDay) || far)
                {
                    Close();
                }
            }

            current.Add(item);
        }

        Close();

        // the folders and the times side by side, by their first photo (a folder without any date at the end)
        result = [.. result.OrderBy(r => r.Group.StartDate ?? DateTime.MaxValue).ThenBy(r => r.Group.Name, StringComparer.OrdinalIgnoreCase)];
        foreach (var month in screenshots.GroupBy(i => (i.TakenDate!.Value.Year, i.TakenDate.Value.Month)).OrderBy(g => g.Key))
        {
            var list = month.OrderBy(i => i.TakenDate).ToList();
            var group = Describe(list, "screenshots", options);
            group.Name = AlbumNames.Compose(new DateOnly(month.Key.Year, month.Key.Month, 1), Text.T("Import.Screenshots"), options.AlbumDateFormat);
            result.Add((group, list));
        }

        if (undated.Count > 0)
        {
            var group = Describe(undated, "nodate", options);
            group.Name = AlbumNames.Compose(today, Text.T("Import.Undated"), options.AlbumDateFormat);
            result.Add((group, undated));
        }

        for (var i = 0; i < result.Count; i++)
        {
            result[i].Group.Position = i + 1;
        }

        return result;
    }

    private static (double Lat, double Lon)? LastPosition(List<ImportItem> items)
    {
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (items[i].Latitude is { } lat && items[i].Longitude is { } lon)
            {
                return (lat, lon);
            }
        }

        return null;
    }

    /// <summary>
    /// The name of a folder's album. A date in the folder name stays; a year (<c>2010 Ausflug Hamburg</c>) becomes the first day of the folder in that year
    /// (<c>2010.12.17 Ausflug Hamburg</c>), and when no photo of the folder is of that year the camera clock was wrong and the name stays as it is
    /// (<c>2008 Familie Olleck</c>); a name without a date gets the date of the first photo.
    /// </summary>
    private static ImportGroup DescribeFolder(List<ImportItem> items, string folder, LibraryOptions options)
    {
        var group = Describe(items, "folder", options);
        var name = AlbumNames.FolderName(folder);
        var dates = items.Where(i => i.TakenDate != null && i.DateSource != DateSource.FileDate).Select(i => i.TakenDate!.Value).Order().ToList();
        var (date, title) = AlbumNames.Parse(name);
        if (date is not null)
        {
            group.Name = AlbumNames.Compose(date, title, options.AlbumDateFormat);
        }
        else if (AlbumNames.ParseYear(name) is { Year: { } year } named)
        {
            var first = dates.Where(d => d.Year == year).Select(d => (DateTime?)d).FirstOrDefault();
            group.Name = first is { } day ? AlbumNames.Compose(DateOnly.FromDateTime(day), named.Title, options.AlbumDateFormat) : AlbumNames.Clean(name);
        }
        else
        {
            group.Name = AlbumNames.Compose(dates.Count > 0 ? DateOnly.FromDateTime(dates[0]) : null, name, options.AlbumDateFormat);
        }

        if (group.Name.Length == 0)
        {
            group.Name = AlbumNames.Clean(name);
        }

        return group;
    }

    /// <summary>The name of a group: the date of its first photo and the town most photos were taken in.</summary>
    private static ImportGroup Describe(List<ImportItem> items, string reason, LibraryOptions options)
    {
        var start = items.Where(i => i.TakenDate != null).Select(i => i.TakenDate!.Value).DefaultIfEmpty().Min();
        var end = items.Where(i => i.TakenDate != null).Select(i => i.TakenDate!.Value).DefaultIfEmpty().Max();
        var place = items.Where(i => i.City != null).GroupBy(i => i.City).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault()
            ?? items.Where(i => i.Country != null).GroupBy(i => i.Country).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        var date = start == default ? (DateOnly?)null : DateOnly.FromDateTime(start);
        return new ImportGroup
        {
            Name = AlbumNames.Compose(date, place, options.AlbumDateFormat),
            StartDate = start == default ? null : start,
            EndDate = end == default ? null : end,
            Place = place,
            Reason = place is not null && reason == "time" ? "place" : reason,
            ItemCount = items.Count,
        };
    }

    internal static ImportItemView View(ImportItem i, IReadOnlyList<InboxRule> rules)
    {
        var rule = i.RuleIndex is { } index && index >= 0 && index < rules.Count ? rules[index] : null;
        return new(i.Id, i.FileName, i.SourcePath, i.Size, i.Type, i.Traits, i.TakenDate, i.DateSource, i.City, i.Country, i.CameraModel, i.ContentHash, i.HasThumb,
            i.DuplicateOfMediaId, i.DuplicateOfItemId, i.State, i.Error, i.TargetPath, i.Width, i.Height, i.Fate, rule is null ? null : InboxRules.Reason(rule), rule?.Then,
            i.RuleDismissed);
    }

    /// <summary>What becomes of a file of a group: its own fate, else the group's.</summary>
    public static ImportFate FateOf(ImportItem item, ImportGroup group) => item.Fate ?? group.Fate;

    /// <summary>
    /// Applies the rules of the library to the files of the suggestion (after <see cref="Suggest"/>): the first rule that fits a file names it
    /// (<see cref="ImportItem.RuleIndex"/>, the file is in "Aufräumen?"), and a rule that rejects or discards gives it that fate. Duplicates and unreadable files
    /// are left alone. Answers how many files a rule fits.
    /// </summary>
    public static int ApplyRules(IReadOnlyList<ImportItem> items, IReadOnlyList<InboxRule> rules, InboxContext? context = null)
    {
        var count = 0;
        foreach (var item in items)
        {
            item.RuleIndex = null;
            item.RuleDismissed = false;
            if (item.ImportGroupId is null || item.State != ImportItemState.Ready || item.DuplicateOfMediaId is not null || item.DuplicateOfItemId is not null
                || InboxRules.Match(rules, InboxFacts.Of(item), context) is not { } match)
            {
                continue;
            }

            item.RuleIndex = match.Index;
            item.Fate = match.Rule.Then switch
            {
                InboxRuleAction.Reject => ImportFate.Reject,
                InboxRuleAction.Discard => ImportFate.Discard,
                _ => item.Fate,
            };
            count++;
        }

        return count;
    }
}
