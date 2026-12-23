using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>
/// A file of an import. <paramref name="TargetStorageId"/>: the library it went to (with <paramref name="TargetPath"/>; null before it was imported, or for an
/// import of before 15.12.2026: then the target of the import). A Live Photo is two files: the photo names its video (<paramref name="LiveVideoId"/>) and the
/// video its photo (<paramref name="LivePhotoId"/>) when both are in the same list; the pages and the apps show the photo alone.
/// </summary>
public sealed record ImportItemView(long Id, string FileName, string SourcePath, long Size, MediaType Type, MediaTraits Traits, DateTime? TakenDate, DateSource DateSource, string? City,
    string? Country, string? CameraModel, string Hash, bool HasThumb, long? DuplicateOfMediaId, long? DuplicateOfItemId, ImportItemState State, string? Error, string? TargetPath, int Width, int Height,
    ImportFate? Fate = null, string? Rule = null, InboxRuleAction? RuleAction = null, bool RuleDismissed = false, long? TargetStorageId = null,
    long? LiveVideoId = null, long? LivePhotoId = null);

public sealed record ImportGroupView(long Id, int Position, string Name, DateTime? StartDate, DateTime? EndDate, string? Place, string Reason, bool Include, long? ExistingAlbumId,
    IReadOnlyList<ImportItemView> Items, ImportFate Fate = ImportFate.Import);

/// <summary>
/// An import as its pages show it. <paramref name="Waiting"/>: the files of a done import of an import folder that still wait there (skipped, switched off, not
/// readable); <paramref name="CanSkip"/>: a file not imported stays where it is (false only for an upload into the data volume: it is gone once the import is done);
/// <paramref name="YearFolders"/>: new albums go into a folder per year below <paramref name="TargetFolder"/>; <paramref name="Version"/>: another one after every
/// change of the review; <paramref name="Albums"/>: those a done import made or filled.
/// </summary>
public sealed record ImportView(long Id, Guid Token, ImportSource Source, string? SourceName, string? SourcePath, bool MoveFiles, ImportState State, long? TargetStorageId, string TargetFolder,
    int TotalCount, int DoneCount, int ImportedCount, int SkippedCount, int FailedCount, string? Message, DateTime CreateDate, DateTime? FinishedDate, IReadOnlyList<ImportGroupView> Groups,
    IReadOnlyList<ImportItemView> Duplicates, IReadOnlyList<ImportItemView> Unreadable, bool InPlace, int Stayed, long? SourceStorageId = null, bool Inbox = false, bool Automatic = false,
    IReadOnlyList<ImportItemView>? Cleanup = null, int RejectedCount = 0, int DiscardedCount = 0, int Waiting = 0, bool CanSkip = true,
    bool YearFolders = false, string Version = "", IReadOnlyList<ImportAlbumView>? Albums = null);

/// <summary>An import started, or – <paramref name="Reopened"/> – the open review of the same files the person goes on with (no second import of one folder).</summary>
public sealed record ImportStart(Guid Token, bool Reopened = false);

/// <summary>A button of "Aufräumen?" (Alle verwerfen / ablehnen / behalten): every file there after the decisions of the same request.</summary>
public enum ImportCleanup
{
    Discard,
    Reject,
    Keep,
}

/// <summary>An import of the history: where its files came from (a storage and its folder; neither for an upload into the data volume) and the library they went into.</summary>
public sealed record ImportRow(Guid Token, ImportSource Source, string? SourceName, ImportState State, int TotalCount, int ImportedCount, int SkippedCount, int FailedCount, DateTime CreateDate,
    DateTime? FinishedDate, bool Automatic = false, string? SourcePath = null, long? SourceStorageId = null, long? TargetStorageId = null);

/// <summary>An import the person is not done with (analysing or in review): where its files come from and which library they go into.</summary>
public sealed record OpenImport(Guid Token, ImportState State, ImportSource Source, string? SourceName, string? SourcePath, string? TargetName, int TotalCount, DateTime CreateDate,
    bool Inbox);

/// <summary>
/// What the person decided on the review page: the target and, per group, its name, whether it is imported, into which album and its fate; per file a fate of
/// its own (<see cref="Items"/>: only the files named change); <see cref="Cleanup"/>: a button of "Aufräumen?", applied after the files;
/// <see cref="YearFolders"/>: new albums go into a folder per year (null: as it is); <see cref="Version"/>: the review they decided about
/// (<see cref="ImportView.Version"/>, null: not said) – refused when it changed since.
/// </summary>
public sealed record ImportDecision(long? TargetStorageId, string? TargetFolder, IReadOnlyList<ImportGroupDecision> Groups, IReadOnlyList<ImportItemDecision>? Items = null,
    ImportCleanup? Cleanup = null, bool? YearFolders = null, string? Version = null);

/// <summary>A group as decided: <see cref="ImportFate.Skip"/> as its fate switches it off (<see cref="Include"/> false) and keeps the fate it has.</summary>
public sealed record ImportGroupDecision(long Id, string? Name, bool Include, long? ExistingAlbumId, ImportFate Fate = ImportFate.Import);

/// <summary>
/// The fate of one file (null: as its group); <paramref name="Dismissed"/> true takes it out of "Aufräumen?" (it is imported as its group says), false puts it
/// back, null leaves it.
/// </summary>
public sealed record ImportItemDecision(long Id, ImportFate? Fate, bool? Dismissed = null);

/// <summary>A file of an import to look at: in a storage (<see cref="Storage"/> + <see cref="Path"/>) or in the staging folder (<see cref="LocalFile"/>).</summary>
public sealed record ImportFile(string FileName, string MimeType, long Size, DateTime Modified, Storage? Storage, string? Path, string? LocalFile);

/// <summary>
/// An album that exists and might be the right one for a group (the select on the review page), with the name of its library; <paramref name="Recent"/>: one the
/// person used last.
/// </summary>
public sealed record AlbumChoice(long Id, string Name, long StorageId, DateTime? StartDate, string Path = "", string StorageName = "", bool Recent = false);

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
public static partial class ImportService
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
                    TargetStorageId = id, TargetFolder = ImportFolders.TargetFolderFor(settings, library), Language = Languages.Current,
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
            TargetFolder = chosen is null || chosen == settings.ImportStorageId ? settings.ImportFolder : string.Empty, Language = Languages.Current,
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
            Language = automatic ? string.Empty : Languages.Current,
        }).Entity;
        foreach (var item in items ?? [])
        {
            session.Items.Add(item);
        }

        await db.SaveChangesAsync(ct);
        return session;
    }

    /// <summary>An import of a folder of a storage (moving the files needs the role Editor on it); see <see cref="StartFromStorageAsync"/>.</summary>
    public static async Task<Outcome<Guid>> CreateFromStorageAsync(AppDbContext db, long userId, long storageId, string? path, bool move, CancellationToken ct = default)
    {
        var started = await StartFromStorageAsync(db, userId, storageId, path, move, ct);
        return started.Ok ? Outcome<Guid>.Success(started.Value!.Token) : new Outcome<Guid>(default, started.Error, started.NotAllowed, started.Field);
    }

    /// <summary>
    /// An import of a folder of a storage (moving the files needs the role Editor on it). A folder of an import folder (Wartet auf dich) is always moved; when
    /// an import of the person that is not done holds it (collecting, analysing, in review), that one is answered (<see cref="ImportStart.Reopened"/>) instead of
    /// a second import of the same folder.
    /// </summary>
    public static async Task<Outcome<ImportStart>> StartFromStorageAsync(AppDbContext db, long userId, long storageId, string? path, bool move, CancellationToken ct = default)
    {
        var found = await StorageAccess.FindAsync(db, userId, storageId, move ? AccessRole.Editor : AccessRole.Viewer, ct);
        if (found is null)
        {
            // a storage the person may read but not change: they may copy out of it, not move
            return move && await StorageAccess.FindAsync(db, userId, storageId, AccessRole.Viewer, ct) is not null
                ? Outcome<ImportStart>.Fail(Text.T("Import.Error.SourceMove"), "move")
                : Outcome<ImportStart>.Fail(Text.T("Import.Error.Source"), "storage");
        }

        string folder;
        try
        {
            folder = PathGuard.Check(path ?? string.Empty);
        }
        catch (StorageException)
        {
            return Outcome<ImportStart>.Fail(Text.T("Import.Error.Folder"), "path");
        }

        // the import folder of a library: a folder in it is the person's own (or, for an administrator, one nobody owns) and is always moved, as new files
        if (ImportFolders.Holds(found.Value.Storage, folder))
        {
            if (ImportFolders.TopOf(found.Value.Storage, folder) is not { } top)
            {
                return Outcome<ImportStart>.Fail(Text.T("Import.Error.InboxRoot"), "path");
            }

            if (!await ImportFolders.MayImportAsync(db, userId, storageId, top, ct))
            {
                return Outcome<ImportStart>.Fail(Text.T("Import.Error.InboxOther"), "path");
            }

            if (found.Value.Role < AccessRole.Editor)
            {
                return Outcome<ImportStart>.Fail(Text.T("Import.Error.SourceMove"), "move");
            }

            if (await ImportFolders.OpenReviewAsync(db, userId, storageId, folder, ct) is { } open)
            {
                return Outcome<ImportStart>.Success(new ImportStart(open, Reopened: true));
            }

            return Outcome<ImportStart>.Success(new ImportStart((await CreateInboxAsync(db, userId, found.Value.Storage, folder, null, automatic: false, ct)).Token));
        }

        // a library sorted in place: the albums go to its top, not into the import folder of the settings
        var settings = await SettingsStore.LoadAsync(db, ct);
        var target = settings.ImportStorageId ?? (found.Value.Storage.IsLibrary && found.Value.Role >= AccessRole.Editor ? storageId : null);
        var session = db.ImportSessions.Add(new ImportSession
        {
            UserId = userId, Source = ImportSource.Storage, SourceStorageId = storageId, SourcePath = folder, MoveFiles = move && !found.Value.Storage.IsReadOnly,
            State = ImportState.Analyzing, TargetStorageId = target, TargetFolder = target == storageId ? string.Empty : settings.ImportFolder, Language = Languages.Current,
        }).Entity;
        await db.SaveChangesAsync(ct);
        return Outcome<ImportStart>.Success(new ImportStart(session.Token));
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
                    await provider.WriteAsync($"{folder}/{AlbumNames.Clean(name, AlbumNames.MaxFileName)}", input, written, overwrite: false, CancellationToken.None);
                }
                catch (StorageException ex) when (ex.Code == StorageError.Conflict)
                {
                    // a sidecar of that name lies there: it stays
                }

                return null;
            }

            // every byte is here: from now on it is finished, also when the page that sent it is gone
            var time = modified is { } m && m.Year > 1970 && m < DateTimeOffset.UtcNow.AddDays(1) ? m.UtcDateTime : DateTime.UtcNow;
            var path = await ImportFolders.WriteFreeAsync(provider, folder, name, temp, time, CancellationToken.None);

            db.ImportItems.Add(new ImportItem
            {
                ImportSessionId = session.Id, SourcePath = path, FileName = name.Length > 255 ? name[..255] : name, Size = written, FileModified = time,
                SourceFolder = from.Length == 0 ? null : (from.Length > 2000 ? from[..2000] : from),
            });
            session.TotalCount++;
            await db.SaveChangesAsync(CancellationToken.None);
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

    /// <summary>How long an upload into an import folder waits for its next file before what came is analysed by itself.</summary>
    public static readonly TimeSpan UploadAbandoned = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The uploads into an import folder that got no file for <see cref="UploadAbandoned"/> – the page that sent them was closed or lost its network, and only
    /// that page would have started the analysis: what came is analysed, so it waits as a review (Weiter prüfen) instead of an upload that never ends. Answers
    /// how many started.
    /// </summary>
    public static Task<int> StartAbandonedUploadsAsync(AppDbContext db, DateTime now, CancellationToken ct = default)
    {
        var before = now - UploadAbandoned;
        return db.ImportSessions.Where(s => s.Inbox && s.Source == ImportSource.Upload && s.State == ImportState.Collecting && s.UpdateDate < before
                && db.ImportItems.Any(i => i.ImportSessionId == s.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Analyzing).SetProperty(s => s.Message, (string?)null).SetProperty(s => s.UpdateDate, now), ct);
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
        var videos = await LivePhotosAsync(db, s, items, ct);
        if (s.State == ImportState.Review)
        {
            // a review of before may have the two halves of a Live Photo in two groups: shown as they will be decided (nothing of it is saved here)
            KeepTogether(videos);
            var filled = items.Select(i => i.ImportGroupId).ToHashSet();
            groups.RemoveAll(g => !filled.Contains(g.Id));
        }

        // the two halves of a Live Photo know each other where both are in one list
        static bool Twice(ImportItem i) => i.DuplicateOfMediaId != null || i.DuplicateOfItemId != null;
        var together = videos.Where(p => p.Key.ImportGroupId == p.Value.ImportGroupId && Twice(p.Key) == Twice(p.Value)).ToList();
        var videoOf = together.ToDictionary(p => p.Value.Id, p => p.Key.Id);
        var photoOf = together.ToDictionary(p => p.Key.Id, p => p.Value.Id);
        var byGroup = items.Where(i => i.ImportGroupId != null).ToLookup(i => i.ImportGroupId!.Value);
        var inPlace = IsInPlace(s);
        var rules = s.InboxRules is { } json ? InboxRules.Parse(json).Rules ?? [] : [];
        ImportItemView ViewOf(ImportItem i) => View(i, rules) with
        {
            LiveVideoId = videoOf.TryGetValue(i.Id, out var video) ? video : null, LivePhotoId = photoOf.TryGetValue(i.Id, out var photo) ? photo : null,
        };

        // what a done import of an import folder left there: skipped, switched off, not readable (they wait again)
        var waiting = s.State == ImportState.Done && s.Inbox ? PhotosOf(items.Where(i => i.State is ImportItemState.Ready or ImportItemState.Failed), videos) : 0;
        var (targetFolder, years) = AlbumSuggestions.SplitYears(s.TargetFolder);
        return new ImportView(s.Id, s.Token, s.Source, sourceName, s.SourcePath, s.MoveFiles || inPlace, s.State, s.TargetStorageId, targetFolder, s.TotalCount, s.DoneCount, s.ImportedCount,
            s.SkippedCount, s.FailedCount, s.Message, s.CreateDate, s.FinishedDate,
            groups.Select(g => new ImportGroupView(g.Id, g.Position, g.Name, g.StartDate, g.EndDate, g.Place, g.Reason, g.Include, g.ExistingAlbumId, byGroup[g.Id].Select(ViewOf).ToList(), g.Fate)).ToList(),
            items.Where(i => i.DuplicateOfMediaId != null || i.DuplicateOfItemId != null).Select(ViewOf).ToList(),
            items.Where(i => i.ImportGroupId == null && i.DuplicateOfMediaId == null && i.DuplicateOfItemId == null && i.State is ImportItemState.Failed).Select(ViewOf).ToList(),
            inPlace, inPlace ? PhotosOf(items.Where(i => i.State == ImportItemState.Imported && i.TargetPath == i.SourcePath), videos) : 0, s.SourceStorageId, s.Inbox, s.Automatic,
            items.Where(i => i.ImportGroupId != null && i.RuleIndex is { } index && index < rules.Count && !i.RuleDismissed).Select(ViewOf).ToList(),
            s.RejectedCount, s.DiscardedCount, waiting, CanSkip(s), years, VersionOf(s), s.State == ImportState.Done ? await AlbumsOfAsync(db, s, items, videos, ct) : null);
    }

    /// <summary>
    /// Whether a file of an import may be skipped: a file not imported stays where it is – in an import folder it waits again. Not for an upload into the data
    /// volume (a library without an import folder): its files are gone once the import is done.
    /// </summary>
    public static bool CanSkip(ImportSession session) => !(session.Source == ImportSource.Upload && session.SourceStorageId is null);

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

        // imported: in the library it went to (an album of another library than the target too)
        var (storageId, path) = item.State == ImportItemState.Imported && item.TargetPath is { } target && (item.TargetStorageId ?? row.TargetStorageId) is { } into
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
            .Select(s => new
            {
                s.Token, s.Source, s.SourceStorageId, s.SourcePath, s.TargetStorageId, s.State, s.TotalCount, s.ImportedCount, s.SkippedCount, s.FailedCount, s.CreateDate,
                s.FinishedDate, s.Automatic,
            })
            .ToListAsync(ct);
        var ids = rows.Where(r => r.SourceStorageId != null).Select(r => r.SourceStorageId!.Value).Distinct().ToList();
        var names = await db.Storages.IgnoreQueryFilters().Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        return rows.Select(r => new ImportRow(r.Token, r.Source, r.SourceStorageId is { } id ? names.GetValueOrDefault(id) : null, r.State, r.TotalCount, r.ImportedCount, r.SkippedCount,
            r.FailedCount, r.CreateDate, r.FinishedDate, r.Automatic, r.SourcePath, r.SourceStorageId, r.TargetStorageId)).ToList();
    }

    /// <summary>
    /// The imports the person is not done with – analysing (not a portion of the automatic sorting), or waiting in their review – newest first, with the names of their source and target (the page
    /// Import lists them under Wartet auf dich).
    /// </summary>
    public static async Task<IReadOnlyList<OpenImport>> OpenAsync(AppDbContext db, long userId, CancellationToken ct = default)
    {
        var rows = await db.ImportSessions.AsNoTracking().Where(s => s.UserId == userId && ((s.State == ImportState.Analyzing && !s.Automatic) || s.State == ImportState.Review))
            .OrderByDescending(s => s.CreateDate)
            .Select(s => new { s.Token, s.State, s.Source, s.SourceStorageId, s.SourcePath, s.TargetStorageId, s.TotalCount, s.CreateDate, s.Inbox })
            .ToListAsync(ct);
        var ids = rows.SelectMany(r => new[] { r.SourceStorageId, r.TargetStorageId }).OfType<long>().Distinct().ToList();
        var names = await db.Storages.IgnoreQueryFilters().Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        return rows.Select(r => new OpenImport(r.Token, r.State, r.Source, r.SourceStorageId is { } source ? names.GetValueOrDefault(source) : null, r.SourcePath,
            r.TargetStorageId is { } target ? names.GetValueOrDefault(target) : null, r.TotalCount, r.CreateDate, r.Inbox)).ToList();
    }

    /// <summary>The most albums offered to the groups of an import (those nearest to a group first; the albums chosen always).</summary>
    public const int MaxAlbumChoices = 500;

    /// <summary>How many days before or after the photos of a group an album that is offered may start.</summary>
    private const int Near = 7;

    /// <summary>
    /// The albums an import could go into: those of the storages the person may write that start within a week of a group (a backup of years offers the albums
    /// near each of its groups, the nearest first when there are more than <see cref="MaxAlbumChoices"/>), every album a group is in now (also a matched one far
    /// from the dates), those of a form not saved yet (<paramref name="posted"/>) and those the person used last – by date.
    /// </summary>
    public static async Task<IReadOnlyList<AlbumChoice>> AlbumChoicesAsync(AppDbContext db, long userId, ImportView view, IReadOnlyCollection<long> posted, CancellationToken ct = default)
    {
        var writable = await StorageAccess.WritableIdsAsync(db, userId, ct);
        var days = view.Groups.Where(g => g.StartDate != null).Select(g => (From: g.StartDate!.Value.Date, To: (g.EndDate ?? g.StartDate.Value).Date.AddDays(1))).ToList();
        var chosen = view.Groups.Where(g => g.ExistingAlbumId != null).Select(g => g.ExistingAlbumId!.Value).Distinct().ToList();
        var recent = await RecentAlbumsAsync(db, userId, writable, ct);
        var always = chosen.Union(posted).Union(recent).ToList();
        var from = days.Count == 0 ? DateTime.MaxValue : days.Min(s => s.From).AddDays(-Near);
        var to = days.Count == 0 ? DateTime.MinValue : days.Max(s => s.To).AddDays(Near);
        var albums = await db.Albums.AsNoTracking().Where(a => writable.Contains(a.StorageId) && a.Path != string.Empty
                && ((a.StartDate != null && a.StartDate >= from && a.StartDate < to) || always.Contains(a.Id)))
            .Select(a => new AlbumChoice(a.Id, a.Name, a.StorageId, a.StartDate, a.Path, a.Storage!.Name, recent.Contains(a.Id))).ToListAsync(ct);

        // how many days an album starts from the days of the nearest group (0: on them); an album chosen or used last stays whatever its date
        double Distance(AlbumChoice album) => always.Contains(album.Id) ? -1
            : album.StartDate is not { } start || days.Count == 0 ? double.MaxValue
            : days.Min(d => start < d.From ? (d.From - start).TotalDays : start >= d.To ? (start - d.To).TotalDays : 0);
        return albums.Select(a => (Album: a, Distance: Distance(a))).Where(x => x.Distance <= Near).OrderBy(x => x.Distance).ThenBy(x => x.Album.StartDate)
            .Take(Math.Max(MaxAlbumChoices, always.Count)).Select(x => x.Album).OrderBy(a => a.StartDate ?? DateTime.MaxValue).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The words of each album choice: its name, and where two choices share a name, where it lies – its path, with its library when they lie in two.
    /// </summary>
    public static IReadOnlyDictionary<long, string> AlbumLabels(IReadOnlyList<AlbumChoice> choices)
    {
        var labels = new Dictionary<long, string>();
        foreach (var same in choices.GroupBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var libraries = same.Select(c => c.StorageId).Distinct().Count();
            foreach (var choice in same)
            {
                labels[choice.Id] = same.Count() == 1 ? choice.Name
                    : libraries > 1 ? $"{choice.StorageName} / {choice.Path}"
                    : choice.Path;
            }
        }

        return labels;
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

    /// <summary>
    /// Saves the decisions of the review page; with <paramref name="start"/> the import runs (in the background). Answers the errors in words; a refused request
    /// saves nothing. Every save keeps the review alive (the housekeeping cancels a review only a week after its last change). The import is held in review
    /// while the decision is saved, as a move or a merge holds it (<see cref="ChangeGroupsAsync"/>): a cancel, a move or a merge meanwhile waits for it, and one
    /// that came first wins (not found: the import waits for no decision any more). A review that changed since the person looked at it
    /// (<see cref="ImportDecision.Version"/>) answers an error on <c>Version</c>. What becomes of a Live Photo is decided for its photo; a fate sent for its video
    /// alone changes nothing.
    /// </summary>
    public static async Task<(bool Found, List<FieldError> Errors)> DecideAsync(AppDbContext db, long userId, Guid token, ImportDecision decision, bool start, CancellationToken ct = default)
    {
        var id = await db.ImportSessions.Where(s => s.Token == token && s.UserId == userId).Select(s => (long?)s.Id).FirstOrDefaultAsync(ct);
        if (id is null)
        {
            return (false, []);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await HoldAsync(db, userId, id.Value, decision.Version, ct) is { } conflict)
        {
            return conflict.Field is null ? (false, []) : (true, [new FieldError("Version", conflict.Message!)]);
        }

        var session = await db.ImportSessions.FirstAsync(s => s.Id == id, ct);
        var errors = new List<FieldError>();
        var writable = await StorageAccess.WritableIdsAsync(db, userId, ct);
        var groups = await db.ImportGroups.Where(g => g.ImportSessionId == session.Id).OrderBy(g => g.Position).ThenBy(g => g.Id).ToListAsync(ct);
        var files = await db.ImportItems.Where(i => i.ImportSessionId == session.Id && i.ImportGroupId != null).ToListAsync(ct);
        var videos = await LivePhotosAsync(db, session, files, ct);
        if (KeepTogether(videos) is { Count: > 0 } apart)
        {
            Settle(db, groups, files, apart);
        }

        var rules = RulesOf(session);
        var canSkip = CanSkip(session);
        var decided = new HashSet<long>();
        var fileOf = files.Where(f => !videos.ContainsKey(f)).ToDictionary(f => f.Id);
        foreach (var input in decision.Items ?? [])
        {
            if (!fileOf.TryGetValue(input.Id, out var file))
            {
                continue;
            }

            // a file not imported of an upload into the data volume would be gone
            if (input.Fate == ImportFate.Skip && !canSkip)
            {
                errors.Add(new FieldError(ItemField(file.Id), Text.T("Import.Error.Skip")));
                continue;
            }

            var before = (file.Fate, file.RuleDismissed);
            file.Fate = input.Fate;
            if (input.Dismissed is { } dismissed && file.RuleIndex is not null)
            {
                file.RuleDismissed = dismissed;
            }

            // what the person changed with this request (the web sends every fate of its own each time)
            if ((file.Fate, file.RuleDismissed) != before)
            {
                decided.Add(file.Id);
            }
        }

        // a button of "Aufräumen?": every file still there after the decisions above (a file the person just kept or gave a fate of its own is not)
        if (decision.Cleanup is { } cleanup)
        {
            foreach (var file in fileOf.Values.Where(f => f.RuleIndex is { } index && index < rules.Count && !f.RuleDismissed && !decided.Contains(f.Id)))
            {
                (file.Fate, file.RuleDismissed) = cleanup switch
                {
                    ImportCleanup.Discard => (ImportFate.Discard, false),
                    ImportCleanup.Reject => (ImportFate.Reject, false),
                    _ => ((ImportFate?)null, true),
                };
            }
        }

        // the video of a Live Photo goes the way of its photo
        ImportAnalysis.Follow(videos);
        var filesOf = files.ToLookup(f => f.ImportGroupId!.Value);
        var groupOf = groups.ToDictionary(g => g.Id);
        var chosen = decision.Groups.Where(g => g.ExistingAlbumId is not null).Select(g => g.ExistingAlbumId!.Value).Distinct().ToList();
        var albums = (await db.Albums.Where(a => chosen.Contains(a.Id) && writable.Contains(a.StorageId) && a.Path != string.Empty).Select(a => a.Id).ToListAsync(ct)).ToHashSet();
        string folder = string.Empty;
        try
        {
            folder = PathGuard.Check(AlbumSuggestions.SplitYears(decision.TargetFolder ?? string.Empty).Folder);
        }
        catch (StorageException)
        {
            errors.Add(new FieldError("TargetFolder", Text.T("Import.Error.Folder")));
        }

        // never into a folder a scan of the target skips (".name", "@eaDir", one its settings exclude): the photos would be in no album
        var excluded = MediaFormats.ParseExcluded(await db.Storages.Where(s => s.Id == decision.TargetStorageId).Select(s => s.ExcludeFolders).FirstOrDefaultAsync(ct));
        if (folder.Length > 0 && !folder.Split('/').All(part => MediaFormats.IsScanned(part, excluded)))
        {
            errors.Add(new FieldError("TargetFolder", Text.T("Import.Error.Folder")));
        }

        var needsTarget = false;
        foreach (var input in decision.Groups)
        {
            if (!groupOf.TryGetValue(input.Id, out var group))
            {
                continue;
            }

            // a group is skipped by switching it off; it keeps its fate for when it is switched on again
            group.Include = input.Include && input.Fate != ImportFate.Skip;
            group.Fate = input.Fate == ImportFate.Skip ? group.Fate : input.Fate;
            group.ExistingAlbumId = null;
            if (input.ExistingAlbumId is { } albumId)
            {
                if (albums.Contains(albumId))
                {
                    group.ExistingAlbumId = albumId;
                }
                else
                {
                    errors.Add(new FieldError($"Group{group.Id}", Text.T("Import.Error.Album")));
                }
            }

            // a name and a target only for a group that puts a file into a new album (not one whose files are all discarded or skipped)
            var name = AlbumNames.Clean(input.Name ?? string.Empty);
            if (group.ExistingAlbumId is null && filesOf[group.Id].Any(f => Imports(f, group, rules)))
            {
                needsTarget = true;
                if (name.Length == 0)
                {
                    errors.Add(new FieldError($"Group{group.Id}", Text.T("Import.Error.Name")));
                }
                else if (!MediaFormats.IsScanned(name, excluded))
                {
                    errors.Add(new FieldError($"Group{group.Id}", Text.T("Albums.Error.Folder")));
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

        if (errors.Count == 0 && start)
        {
            // nothing chosen is refused – unless there is no group at all (every file a duplicate or unreadable: the run cleans up) or the files lie in an import
            // folder: what is not imported waits there again – a run that imports nothing leaves the files skipped to the person (the automatic sorting of a device
            // leaves them too) and puts the duplicates into the trash; a file discarded acts whether its group is switched on or not
            var acts = files.Any(f => groupOf.TryGetValue(f.ImportGroupId!.Value, out var g) && (Imports(f, g, rules) || Discards(f, g)));
            if (!acts && groups.Count > 0 && !session.Inbox)
            {
                errors.Add(new FieldError("Groups", Text.T("Import.Error.Nothing")));
            }
        }

        if (errors.Count > 0)
        {
            Revert(db);
            return (true, errors);
        }

        session.TargetStorageId = decision.TargetStorageId;
        session.TargetFolder = AlbumSuggestions.WithYears(folder, decision.YearFolders ?? AlbumSuggestions.SplitYears(session.TargetFolder).Years);
        if (start)
        {
            session.State = ImportState.Importing;
            session.DoneCount = 0;
        }

        Touch(db, session);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (true, errors);
    }

    /// <summary>The field of a file of the review in an error: <c>Item&lt;id&gt;</c> (the API answers <c>item:&lt;id&gt;</c>).</summary>
    public static string ItemField(long itemId) => "Item" + itemId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether the run puts a file into an album, rejected or not: by its fate (its own, else the group's) while the group is switched on; in a group switched off
    /// (Überspringen) only by a fate the person gave the file itself – a photo imported out of an album skipped –, never by the one a rule gave it
    /// (<paramref name="rules"/>: those of the import, <see cref="RulesOf"/>).
    /// </summary>
    public static bool Imports(ImportItem item, ImportGroup group, IReadOnlyList<InboxRule> rules)
        => (group.Include ? FateOf(item, group) : RuleGave(item, rules) ? null : item.Fate) is ImportFate.Import or ImportFate.Reject;

    /// <summary>Whether the run discards a file: by its group's fate while the group is switched on, by its own fate whether the group is on or not.</summary>
    public static bool Discards(ImportItem item, ImportGroup group) => group.Include ? FateOf(item, group) == ImportFate.Discard : item.Fate == ImportFate.Discard;

    /// <summary>
    /// Whether a file has the fate its rule gave it (a rule that rejects or discards, the file not taken out of *Aussortieren*): the automatic sorting gives it the
    /// same, and in an album switched off it waits with the album.
    /// </summary>
    public static bool RuleGave(ImportItem item, IReadOnlyList<InboxRule> rules)
        => item.Fate is { } fate && !item.RuleDismissed && item.RuleIndex is { } index && index >= 0 && index < rules.Count
            && (rules[index].Then, fate) is (InboxRuleAction.Reject, ImportFate.Reject) or (InboxRuleAction.Discard, ImportFate.Discard);

    /// <summary>The rules of the inbox an import was analysed with (the copy it keeps), or none.</summary>
    public static IReadOnlyList<InboxRule> RulesOf(ImportSession session) => session.InboxRules is { } json ? InboxRules.Parse(json).Rules ?? [] : [];

    /// <summary>
    /// The language of the person an import is for, as the web speaks to them: the one of their account, else (the account follows the browser) the one they saw
    /// when they started it (<see cref="ImportSession.Language"/>), else – the automatic sorting is started by nobody – the one of the last import they started,
    /// else what the others of this installation speak (a phone backs up and is sorted before its person ever opened the web), else English. The worker writes the names it suggests ("Ohne Datum", "Bildschirmfotos") and the errors of the files in it, not in the server's.
    /// </summary>
    public static async Task<string> LanguageAsync(AppDbContext db, ImportSession session, CancellationToken ct = default)
    {
        var account = await db.Users.Where(u => u.Id == session.UserId).Select(u => u.Language).FirstOrDefaultAsync(ct);
        if (Languages.IsSupported(account))
        {
            return Languages.Normalize(account);
        }

        if (Languages.IsSupported(session.Language))
        {
            return Languages.Normalize(session.Language);
        }

        return Languages.Normalize(await db.ImportSessions.Where(s => s.Language != string.Empty).OrderByDescending(s => s.UserId == session.UserId).ThenByDescending(s => s.CreateDate)
                .Select(s => s.Language).FirstOrDefaultAsync(ct)
            ?? await db.Users.Where(u => u.Language != string.Empty).OrderBy(u => u.Id).Select(u => u.Language).FirstOrDefaultAsync(ct));
    }

    /// <summary>A change of the review keeps it alive: its <see cref="Entity.UpdateDate"/> becomes now (the housekeeping cancels a review a week after it).</summary>
    private static void Touch(AppDbContext db, ImportSession session) => db.Entry(session).Property(s => s.UpdateDate).IsModified = true;

    /// <summary>Takes back what a refused request changed on the records of the import it loaded: nothing of it is saved.</summary>
    private static void Revert(AppDbContext db)
    {
        db.ChangeTracker.DetectChanges();
        foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State is EntityState.Modified or EntityState.Deleted && e.Entity is ImportSession or ImportGroup or ImportItem).ToList())
        {
            entry.CurrentValues.SetValues(entry.OriginalValues);
            entry.State = EntityState.Unchanged;
        }
    }

    /// <summary>
    /// Stops an import that is not running and removes its uploads (an import that is done stays in the history). A decision that starts it meanwhile
    /// (<see cref="DecideAsync"/> holds it while it saves) wins: then the cancel is refused.
    /// </summary>
    public static async Task<bool> CancelAsync(AppDbContext db, long userId, Guid token, string dataDirectory, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        if (await db.ImportSessions.Where(s => s.Token == token && s.UserId == userId && s.State != ImportState.Importing && s.State != ImportState.Done)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Cancelled).SetProperty(s => s.FinishedDate, now)
                    .SetProperty(s => s.UpdateDate, now).SetProperty(s => s.UpdateUserId, userId), ct) == 0)
        {
            return false;
        }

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

        result.AddRange(Runs(dated, options).Select(run => (Describe(run, "time", options), run)));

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

    /// <summary>
    /// Files ordered by their date in runs: a new one starts when more than <see cref="LibraryOptions.ImportGapHours"/> lie between two photos on different days,
    /// or when two photos in a row were taken more than <see cref="LibraryOptions.ImportDistanceKm"/> apart.
    /// </summary>
    internal static List<List<ImportItem>> Runs(IReadOnlyList<ImportItem> dated, LibraryOptions options)
    {
        var runs = new List<List<ImportItem>>();
        var current = new List<ImportItem>();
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
                    current = [];
                }
            }

            if (current.Count == 0)
            {
                runs.Add(current);
            }

            current.Add(item);
        }

        return runs;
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

    /// <summary>
    /// The name of a group: the date of its first photo and the town most photos were taken in – named in the language the import works in ("2026.05.03
    /// München" for a person with German; <see cref="ImportGroup.Place"/> keeps the stored name).
    /// </summary>
    internal static ImportGroup Describe(List<ImportItem> items, string reason, LibraryOptions options)
    {
        var group = new ImportGroup { Reason = reason };
        Recount(group, items);
        group.Name = AlbumNames.Compose(group.StartDate is { } start ? DateOnly.FromDateTime(start) : null, PlaceName(group.Place, items.Select(i => (i.City, i.Country))),
            options.AlbumDateFormat);
        return group;
    }

    /// <summary>
    /// The place of a group (<see cref="ImportGroup.Place"/>: the stored name of the town most of its files were taken in, else of the country) in the UI
    /// language: the town in the country of its files, or the country (<see cref="GeoPlaces.Shown"/>).
    /// </summary>
    public static string? PlaceName(string? place, IEnumerable<(string? City, string? Country)> files)
    {
        if (place is null)
        {
            return null;
        }

        // a town of the files, else (no file has a town of that name) a country
        return files.FirstOrDefault(f => f.City == place) is { City: not null } town ? GeoPlaces.Shown(town.City, town.Country).City : GeoPlaces.Shown(null, place).Country;
    }

    /// <summary>How many photos and videos the files are: a Live Photo counts once.</summary>
    public static int PhotosOf(IEnumerable<ImportItemView> items) => items.Count(i => i.LivePhotoId is null);

    /// <summary>
    /// The dates and the place of a group from its files (its first and last photo, the town – else the country – most were taken in) and their number; a group
    /// by time is one by place once it has a place, and back. Its name stays.
    /// </summary>
    internal static void Recount(ImportGroup group, IReadOnlyCollection<ImportItem> items)
    {
        var start = items.Where(i => i.TakenDate != null).Select(i => i.TakenDate!.Value).DefaultIfEmpty().Min();
        var end = items.Where(i => i.TakenDate != null).Select(i => i.TakenDate!.Value).DefaultIfEmpty().Max();
        var place = items.Where(i => i.City != null).GroupBy(i => i.City).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault()
            ?? items.Where(i => i.Country != null).GroupBy(i => i.Country).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        group.StartDate = start == default ? null : start;
        group.EndDate = end == default ? null : end;
        group.Place = place;

        // a Live Photo is one thing: its video is not counted
        group.ItemCount = items.Count - Math.Min(items.Count(i => (i.Traits & MediaTraits.LiveVideo) != 0), items.Count(i => (i.Traits & MediaTraits.LivePhoto) != 0));
        if (group.Reason is "time" or "place")
        {
            group.Reason = place is null ? "time" : "place";
        }
    }

    // ---- moving files between the groups of a review --------------------------------------------------------------------------------------------

    /// <summary>
    /// Moves files of a review into another group of the import (<paramref name="groupId"/>), or – <paramref name="groupId"/> null – into a new group right
    /// after the group of the first file, named <paramref name="name"/> (else as the analysis names these files: the date of the first and the town most were
    /// taken in). Only files of the groups of this import (no duplicate, no unreadable file); a file keeps its own fate and rule, one without follows its new
    /// group; a Live Photo moves with its video, whichever of the two is named. The groups touched get their dates and place anew (their names stay), a group left empty goes, the positions are 1..n again – in one save.
    /// Answers the group the files are in now: not found for an import of somebody else, a conflict when it is not in review, invalid on <c>items</c> or
    /// <c>group</c>.
    /// </summary>
    public static async Task<LibraryChange<long>> MoveItemsAsync(AppDbContext db, long userId, Guid token, IReadOnlyCollection<long> itemIds, long? groupId, string? name,
        CancellationToken ct = default, string? version = null)
    {
        var options = LibraryOptions.From(await SettingsStore.LoadAsync(db, ct));
        return await ChangeGroupsAsync(db, userId, token, version, ct, async (session, groups, files, videos) =>
        {
            var byId = files.ToDictionary(f => f.Id);
            var ids = itemIds.Distinct().ToList();
            if (ids.Count == 0 || ids.Any(id => !byId.ContainsKey(id)))
            {
                return LibraryChange<long>.Fail(ChangeStatus.Invalid, Text.T("Import.Error.MoveItems"), "items");
            }

            var photos = videos.ToDictionary(p => p.Value, p => p.Key);
            var moving = new List<ImportItem>();
            foreach (var file in ids.Select(id => byId[id]))
            {
                moving.Add(file);
                if ((videos.GetValueOrDefault(file) ?? photos.GetValueOrDefault(file)) is { } half)
                {
                    moving.Add(half);
                }
            }

            moving = moving.Distinct().ToList();
            ImportGroup target;
            if (groupId is { } id)
            {
                if (groups.FirstOrDefault(g => g.Id == id) is not { } other)
                {
                    return LibraryChange<long>.Fail(ChangeStatus.Invalid, Text.T("Import.Error.MoveGroup"), "group");
                }

                target = other;
            }
            else
            {
                // a new group of these files, right after the group of the first one: named as the analysis names them, in the person's language (the API
                // for apps speaks German) – the town too ("München"); files without a date or a place "Ohne Datum"
                var language = await LanguageAsync(db, session, ct);
                var suggested = Languages.In(language, () => Describe(moving, "time", options));
                var cleaned = AlbumNames.Clean(name ?? string.Empty);
                var named = cleaned.Length > 0 ? cleaned
                    : suggested.Name.Length > 0 ? suggested.Name
                    : AlbumNames.Compose(DateOnly.FromDateTime(DateTime.Now), Languages.In(language, () => Text.T("Import.Undated")), options.AlbumDateFormat);
                target = new ImportGroup { ImportSessionId = session.Id, Name = named, Reason = suggested.Reason, Include = true, Fate = ImportFate.Import };
                db.ImportGroups.Add(target);
                await db.SaveChangesAsync(ct);
                groups.Insert(groups.FindIndex(g => g.Id == moving[0].ImportGroupId) + 1, target);
            }

            var touched = moving.Select(f => f.ImportGroupId!.Value).Append(target.Id).ToHashSet();
            foreach (var file in moving)
            {
                file.ImportGroupId = target.Id;
            }

            Settle(db, groups, files, touched);
            return LibraryChange<long>.Success(target.Id);
        });
    }

    /// <summary>
    /// Merges a group of a review into another one (<paramref name="intoId"/>): every file of it goes there (a file without a fate of its own follows that group),
    /// the group is gone; the dates and the place of the other one are made anew, its name, album and switch stay; the positions are 1..n again. Answers the group
    /// the files are in now: not found for an import of somebody else, a conflict when it is not in review, invalid on <c>group</c> (not of this import, or the
    /// same as <paramref name="intoId"/>) or <c>into</c>.
    /// </summary>
    public static Task<LibraryChange<long>> MergeGroupsAsync(AppDbContext db, long userId, Guid token, long groupId, long intoId, CancellationToken ct = default,
        string? version = null)
        => ChangeGroupsAsync(db, userId, token, version, ct, (_, groups, files, _) =>
        {
            if (groups.FirstOrDefault(g => g.Id == groupId) is not { } from)
            {
                return Task.FromResult(LibraryChange<long>.Fail(ChangeStatus.Invalid, Text.T("Import.Error.MoveGroup"), "group"));
            }

            if (groups.FirstOrDefault(g => g.Id == intoId) is not { } into)
            {
                return Task.FromResult(LibraryChange<long>.Fail(ChangeStatus.Invalid, Text.T("Import.Error.MoveGroup"), "into"));
            }

            if (from.Id == into.Id)
            {
                return Task.FromResult(LibraryChange<long>.Fail(ChangeStatus.Invalid, Text.T("Import.Error.MergeSelf"), "group"));
            }

            foreach (var file in files.Where(f => f.ImportGroupId == from.Id))
            {
                file.ImportGroupId = into.Id;
            }

            Settle(db, groups, files, new HashSet<long> { from.Id, into.Id });
            return Task.FromResult(LibraryChange<long>.Success(into.Id));
        });

    /// <summary>
    /// A change of the groups of a review in one transaction: the import of the person (else not found) is held in review while it changes (a start or a
    /// cancel meanwhile waits for it, one before it wins: conflict) and stays alive; its groups by position and the files in them are given to
    /// <paramref name="change"/> – with the Live Photos, the video of each and its photo –, whose answer decides whether it is saved. A
    /// <paramref name="version"/> that is not the one of now: conflict, nothing saved.
    /// </summary>
    private static async Task<LibraryChange<long>> ChangeGroupsAsync(AppDbContext db, long userId, Guid token, string? version, CancellationToken ct,
        Func<ImportSession, List<ImportGroup>, List<ImportItem>, Dictionary<ImportItem, ImportItem>, Task<LibraryChange<long>>> change)
    {
        var session = await db.ImportSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Token == token && s.UserId == userId, ct);
        if (session is null)
        {
            return LibraryChange<long>.Fail(ChangeStatus.NotFound);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await HoldAsync(db, userId, session.Id, version, ct) is { } conflict)
        {
            return conflict;
        }

        var groups = await db.ImportGroups.Where(g => g.ImportSessionId == session.Id).OrderBy(g => g.Position).ThenBy(g => g.Id).ToListAsync(ct);
        var ids = groups.Select(g => g.Id).ToList();
        var files = await db.ImportItems.Where(i => i.ImportSessionId == session.Id && i.ImportGroupId != null && ids.Contains(i.ImportGroupId.Value)).ToListAsync(ct);
        var videos = await LivePhotosAsync(db, session, files, ct);
        if (KeepTogether(videos) is { Count: > 0 } apart)
        {
            Settle(db, groups, files, apart);
        }

        var result = await change(session, groups, files, videos);
        if (!result.Ok)
        {
            return result;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    /// <summary>After files changed groups: the groups touched get their dates and place anew (their names stay), a group left empty goes, the positions are 1..n.</summary>
    private static void Settle(AppDbContext db, List<ImportGroup> groups, IReadOnlyList<ImportItem> files, IReadOnlySet<long> touched)
    {
        foreach (var group in groups.ToList())
        {
            var members = files.Where(f => f.ImportGroupId == group.Id).ToList();
            if (members.Count == 0)
            {
                db.ImportGroups.Remove(group);
                groups.Remove(group);
            }
            else if (touched.Contains(group.Id))
            {
                Recount(group, members);
            }
        }

        for (var i = 0; i < groups.Count; i++)
        {
            groups[i].Position = i + 1;
        }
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
