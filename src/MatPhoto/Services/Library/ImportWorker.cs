using System.Globalization;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>
/// Does the work of the imports in the background: it looks every few seconds for an import that waits for its analysis or its run (so an import goes on after a
/// restart of the app), one at a time. The analysis reads every file (<see cref="MediaIndexer"/>, thumbnails included), marks the duplicates and suggests the albums
/// (<see cref="ImportService.Suggest"/>); the run copies or moves the files of every chosen group into its folder, never over a file that is there (<c>name (2).jpg</c>),
/// and scans the target storages afterwards.
/// </summary>
public sealed class ImportWorker(IServiceScopeFactory scopes, StorageConnections connections, MediaIndexer indexer, LibraryScanner scanner, LibrarySettings settings,
    IConfiguration configuration, ILogger<ImportWorker> log, ThumbnailCache? cache = null, Images.ImageModel? model = null) : BackgroundService
{
    private readonly string _data = configuration["DataDirectory"] ?? "/data";
    private readonly SemaphoreSlim _wake = new(0);

    /// <summary>Something waits (a new analysis or run): look now instead of in a few seconds.</summary>
    public void Wake() => _wake.Release();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            var autoSort = DateTime.UtcNow;
            var rejected = DateTime.UtcNow.AddMinutes(2);
            while (!stoppingToken.IsCancellationRequested)
            {
                // the timer of the libraries for the rejected photos, once an hour (docs/INBOX-RULES.md)
                if (DateTime.UtcNow >= rejected)
                {
                    rejected = DateTime.UtcNow.Add(RejectedService.TimerInterval);
                    try
                    {
                        using var scope = scopes.CreateScope();
                        var moved = await RejectedService.TrashExpiredAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), connections, DateTime.UtcNow, stoppingToken);
                        if (moved > 0)
                        {
                            log.LogInformation("{Count} rejected photos went into the trash by the timer of their library.", moved);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log.LogWarning(ex, "The timer of the rejected photos failed; it tries again in an hour.");
                    }
                }

                // the devices whose files are sorted by themselves, once a minute
                if (DateTime.UtcNow >= autoSort)
                {
                    autoSort = DateTime.UtcNow.AddMinutes(1);
                    try
                    {
                        await AutoSortAsync(DateTime.UtcNow, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log.LogWarning(ex, "The automatic sorting of the devices failed.");
                    }

                    try
                    {
                        await StartAbandonedUploadsAsync(DateTime.UtcNow, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log.LogWarning(ex, "The uploads left unfinished could not be analysed.");
                    }
                }

                long? next;
                using (var scope = scopes.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    next = await db.ImportSessions.Where(s => s.State == ImportState.Analyzing || s.State == ImportState.Importing)
                        .OrderBy(s => s.UpdateDate).Select(s => (long?)s.Id).FirstOrDefaultAsync(stoppingToken);
                }

                if (next is { } id)
                {
                    try
                    {
                        await RunAsync(id, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log.LogWarning(ex, "Import {Id} failed.", id);
                        await FailAsync(id, ex, stoppingToken);
                    }

                    continue;
                }

                await _wake.WaitAsync(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // the app stops
        }
    }

    /// <summary>
    /// Starts an import of each device whose files are sorted by themselves and that is due (<see cref="BackupService.AutoSortAsync"/>: 30 minutes after its last
    /// upload, at most hourly); the background calls it every minute, the tests with the time they mean. Answers the imports started.
    /// </summary>
    public async Task<int> AutoSortAsync(DateTime now, CancellationToken ct)
    {
        int started;
        using (var scope = scopes.CreateScope())
        {
            started = await BackupService.AutoSortAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), now, ct);
        }

        if (started > 0)
        {
            Wake();
        }

        return started;
    }

    /// <summary>
    /// Analyses the uploads into an import folder left unfinished (<see cref="ImportService.StartAbandonedUploadsAsync"/>: no file for 30 minutes); the background
    /// calls it every minute, the tests with the time they mean. Answers how many started.
    /// </summary>
    public async Task<int> StartAbandonedUploadsAsync(DateTime now, CancellationToken ct)
    {
        int started;
        using (var scope = scopes.CreateScope())
        {
            started = await ImportService.StartAbandonedUploadsAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), now, ct);
        }

        if (started > 0)
        {
            log.LogInformation("{Count} uploads left unfinished are analysed.", started);
            Wake();
        }

        return started;
    }

    /// <summary>
    /// The analysis or the run of an import, in the language of the person it is for (<see cref="ImportService.LanguageAsync"/>): the names of the albums it
    /// suggests ("Ohne Datum", "Bildschirmfotos"), the errors of its files – also of the automatic sorting of a device. The server's own language comes back after.
    /// </summary>
    public async Task RunAsync(long id, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var session = await db.ImportSessions.FirstAsync(s => s.Id == id, ct);
        var culture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = Languages.UiCulture(await ImportService.LanguageAsync(db, session, ct));
        try
        {
            if (session.State == ImportState.Analyzing)
            {
                await AnalyzeAsync(db, session, ct);
            }
            else if (session.State == ImportState.Importing)
            {
                await ImportAsync(db, session, ct);
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = culture;
        }
    }

    // ---- the analysis -------------------------------------------------------------------------------------------------------------------

    private async Task AnalyzeAsync(AppDbContext db, ImportSession session, CancellationToken ct)
    {
        // a folder of a storage, or the uploads that lie in the import folder of a library (an upload into the data volume has no storage)
        IStorageProvider? source = null;
        if (session.SourceStorageId is { } sourceId)
        {
            var storage = await db.Storages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sourceId, ct)
                ?? throw new StorageException(StorageError.Worded, Text.T("Import.Error.Source"));
            source = connections.Create(storage);
            if (session.Source == ImportSource.Storage && !await db.ImportItems.AnyAsync(i => i.ImportSessionId == session.Id, ct))
            {
                await ListSourceAsync(db, session, storage, source, ct);
            }
        }

        var folder = ImportService.StagingFolder(_data, session.Token);
        var pending = await db.ImportItems.Where(i => i.ImportSessionId == session.Id && i.State == ImportItemState.Pending).ToListAsync(ct);
        var read = 0;
        foreach (var item in pending)
        {
            ct.ThrowIfCancellationRequested();

            // cancelled meanwhile: the reading stops (the cancel wins)
            if (++read % CancelLook == 0 && !await StillAnalysingAsync(db, session, ct))
            {
                log.LogInformation("Import {Token} was cancelled while it was analysed.", session.Token);
                return;
            }

            try
            {
                var facts = source is null
                    ? await indexer.IndexLocalAsync(Path.Combine(folder, item.SourcePath), item.FileName, null, ct)
                    : await indexer.IndexAsync(source, item.SourcePath, item.Size, item.FileModified, AlbumNames.Parse(item.SourceFolder is null ? string.Empty : AlbumNames.FolderName(item.SourceFolder)).Date, ct);
                item.Type = facts.Type;
                item.Traits = facts.Traits;
                item.ContentHash = facts.ContentHash;
                item.Width = facts.Width;
                item.Height = facts.Height;
                item.TakenDate = facts.TakenDate;
                item.DateSource = facts.DateSource;
                item.Latitude = facts.Latitude;
                item.Longitude = facts.Longitude;
                item.City = facts.Place?.City;
                item.Country = facts.Place?.Country;
                item.CameraModel = facts.CameraModel;
                item.HasThumb = facts.ThumbReady;
                item.State = ImportItemState.Ready;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                item.State = ImportItemState.Failed;
                item.Error = Short(StorageErrors.Message(ex));
            }

            session.DoneCount++;
            await db.SaveChangesAsync(ct);
        }

        // the duplicates: in the library already (among the photos the person sees), or twice in this import
        var items = await db.ImportItems.Where(i => i.ImportSessionId == session.Id).OrderBy(i => i.Id).ToListAsync(ct);
        var visible = await StorageAccess.VisibleIdsAsync(db, session.UserId, ct);
        var hashes = items.Where(i => i.ContentHash.Length > 0).Select(i => i.ContentHash).Distinct().ToList();
        var known = new Dictionary<(string, long), List<(long Id, long StorageId, string Path)>>();
        foreach (var chunk in hashes.Chunk(500))
        {
            var rows = await db.Media.Where(m => chunk.Contains(m.ContentHash) && visible.Contains(m.StorageId))
                .Select(m => new { m.ContentHash, m.Size, m.Id, m.StorageId, m.Path }).ToListAsync(ct);
            foreach (var r in rows)
            {
                if (!known.TryGetValue((r.ContentHash, r.Size), out var list))
                {
                    known[(r.ContentHash, r.Size)] = list = [];
                }

                list.Add((r.Id, r.StorageId, r.Path));
            }
        }

        var own = session.Source == ImportSource.Storage ? items.Select(i => i.SourcePath).ToHashSet(StringComparer.Ordinal) : [];
        bool InSource(long storageId, string path) => storageId == session.SourceStorageId && own.Contains(path);
        var first = new Dictionary<(string, long), long>();
        foreach (var item in items.Where(i => i.State == ImportItemState.Ready))
        {
            var key = (item.ContentHash, item.Size);

            // a file of an inbox inside a library is in the library already – as itself and as the other files of this import: those are no duplicates of the
            // library (sorting the inbox into albums moves them); twice in this import is found below
            var other = known.TryGetValue(key, out var copies) ? copies.FirstOrDefault(c => !InSource(c.StorageId, c.Path)) : default;
            item.DuplicateOfMediaId = other.Id > 0 ? other.Id : null;
            item.DuplicateOfItemId = item.DuplicateOfMediaId is null && first.TryGetValue(key, out var itemId) ? itemId : null;
            first.TryAdd(key, item.Id);
        }

        // the suggestion
        await db.ImportItems.Where(i => i.ImportSessionId == session.Id).ExecuteUpdateAsync(u => u.SetProperty(i => i.ImportGroupId, (long?)null), ct);
        await db.ImportGroups.Where(g => g.ImportSessionId == session.Id).ExecuteDeleteAsync(ct);
        var options = settings.Current;
        var suggestion = ImportService.Suggest(items, options, DateOnly.FromDateTime(DateTime.Now));
        foreach (var (group, members) in suggestion)
        {
            group.ImportSessionId = session.Id;
            db.ImportGroups.Add(group);
            await db.SaveChangesAsync(ct);
            foreach (var member in members)
            {
                member.ImportGroupId = group.Id;
            }

            group.ExistingAlbumId = await MatchingAlbumAsync(db, session, group, members, ct);
        }

        // the rules of the inbox of the library the files go into (docs/INBOX-RULES.md): a copy of them stays with the import, so its reasons stay what they were
        var rules = session.TargetStorageId is { } library && await db.Storages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == library, ct) is { IsLibrary: true } into
            ? InboxRules.Of(into)
            : [];
        session.InboxRules = rules.Count == 0 ? null : InboxRules.ToJson(rules);
        foreach (var item in items)
        {
            item.Fate = null;
        }

        // step 4: the image model of the library looks at the files (their previews of the analysis) and the rules compare them with its examples
        InboxContext? context = null;
        if (model is { IsAvailable: true } && cache is not null && session.TargetStorageId is { } modelled
            && await db.Storages.AsNoTracking().AnyAsync(s => s.Id == modelled && s.ImageModel, ct))
        {
            foreach (var item in items.Where(i => i.State == ImportItemState.Ready && i.Type == MediaType.Photo && i.HasThumb && i.ImageEmbedding is null))
            {
                try
                {
                    if (await cache.ReadAsync(item.ContentHash, ThumbKind.Preview, ct) is { } preview)
                    {
                        item.ImageEmbedding = await Task.Run(() => model.Embed(preview), ct);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogInformation("The image model could not look at {File}: {Message}", item.FileName, ex.Message);
                }
            }

            context = await Images.ImageEmbeddings.ContextAsync(db, model, modelled, ct);
        }

        var fitting = ImportService.ApplyRules(items, rules, context);

        session.TotalCount = items.Count;
        session.SkippedCount = items.Count(i => i.DuplicateOfMediaId != null || i.DuplicateOfItemId != null);
        session.FailedCount = items.Count(i => i.State == ImportItemState.Failed);
        session.Message = null;
        await db.SaveChangesAsync(ct);

        // into the review – unless the person cancelled it meanwhile: the cancel wins (its files are free again, nothing is decided)
        if (await db.ImportSessions.Where(s => s.Id == session.Id && s.State == ImportState.Analyzing)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Review).SetProperty(s => s.UpdateDate, DateTime.UtcNow), ct) == 0)
        {
            log.LogInformation("Import {Token} was cancelled while it was analysed.", session.Token);
            return;
        }

        var state = db.Entry(session).Property(s => s.State);
        state.CurrentValue = ImportState.Review;
        state.OriginalValue = ImportState.Review;
        log.LogInformation("Import {Token}: {Count} files analysed, {Groups} albums suggested, {Rules} fit a rule of the inbox.", session.Token, items.Count, suggestion.Count,
            fitting);

        // the automatic sorting of a device: its suggestions as they are (refused, it waits for the person in its review); a rule that rejects or discards acts,
        // one that suggests does not (its files are imported as usual)
        if (session.Automatic)
        {
            var decision = new ImportDecision(session.TargetStorageId, session.TargetFolder,
                await db.ImportGroups.Where(g => g.ImportSessionId == session.Id).Select(g => new ImportGroupDecision(g.Id, g.Name, g.Include, g.ExistingAlbumId, g.Fate))
                    .ToListAsync(ct));
            var (_, errors) = await ImportService.DecideAsync(db, session.UserId, session.Token, decision, start: true, ct);
            if (errors.FirstOrDefault() is { } error)
            {
                log.LogInformation("The automatic import {Token} waits for its review: {Message}", session.Token, error.Message);
            }
        }
    }

    /// <summary>How many files the analysis reads before it looks whether the import was cancelled meanwhile.</summary>
    private const int CancelLook = 20;

    /// <summary>Whether an import is still being analysed (not cancelled meanwhile).</summary>
    private static async Task<bool> StillAnalysingAsync(AppDbContext db, ImportSession session, CancellationToken ct)
        => await db.ImportSessions.AsNoTracking().Where(s => s.Id == session.Id).Select(s => s.State).FirstOrDefaultAsync(ct) == ImportState.Analyzing;

    /// <summary>
    /// The files of the source folder and its subfolders (the NAS's own folders left out). From a folder of a library, never its import folder (its files are
    /// somebody's, sorted from there); from the import folder itself, every folder names no album (grouped by time and place) and the files an import that has
    /// not ended holds stay out.
    /// </summary>
    private static async Task ListSourceAsync(AppDbContext db, ImportSession session, Storage storage, IStorageProvider source, CancellationToken ct)
    {
        var inbox = ImportFolders.PathOf(storage);
        var held = session.Inbox ? await ImportFolders.HeldAsync(db, storage.Id, session.Id, ct) : [];
        var open = new Stack<string>();
        open.Push(session.SourcePath ?? string.Empty);
        var count = 0;
        while (open.TryPop(out var folder) && count < 50000)
        {
            foreach (var entry in await source.ListAsync(folder, ct))
            {
                if (entry.IsFolder)
                {
                    if (MediaFormats.IsScanned(entry.Name) && (session.Inbox || inbox is null || !string.Equals(entry.Path, inbox, StringComparison.OrdinalIgnoreCase)))
                    {
                        open.Push(entry.Path);
                    }
                }
                else if (MediaFormats.IsMedia(entry.Name) && !held.Contains(entry.Path))
                {
                    var parent = AlbumNames.ParentOf(entry.Path);
                    db.ImportItems.Add(new ImportItem
                    {
                        ImportSessionId = session.Id, SourcePath = entry.Path, FileName = entry.Name, Size = entry.Size,
                        FileModified = DateTime.SpecifyKind(entry.Modified, DateTimeKind.Utc),
                        SourceFolder = session.Inbox || parent == (session.SourcePath ?? string.Empty) ? null : parent,
                    });
                    count++;
                }
            }
        }

        session.TotalCount = count;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// An album of the target storage for the group: of a folder the album of the same name, else the album with the same date (only when exactly one has it).
    /// A storage sorted in place keeps the folders that are albums already: the group of such a folder goes into it, nothing of it moves.
    /// </summary>
    private static async Task<long?> MatchingAlbumAsync(AppDbContext db, ImportSession session, ImportGroup group, IReadOnlyList<ImportItem> members, CancellationToken ct)
    {
        if (session.TargetStorageId is not { } target || group.Reason is "screenshots" or "nodate")
        {
            return null;
        }

        if (group.Reason == "folder")
        {
            if (ImportService.IsInPlace(session) && members.Select(m => AlbumNames.AlbumFolderOf(m.SourceFolder)).Distinct(StringComparer.Ordinal).ToList() is [{ } path]
                && await db.Albums.Where(a => a.StorageId == target && a.Path == path).Select(a => new { a.Id, a.Name }).FirstOrDefaultAsync(ct) is { } own)
            {
                group.Name = own.Name;
                return own.Id;
            }

            var name = group.Name.ToLower();
            var named = await db.Albums.Where(a => a.StorageId == target && a.Path != string.Empty && a.Name.ToLower() == name).Select(a => a.Id).Take(2).ToListAsync(ct);
            return named.Count == 1 ? named[0] : null;
        }

        if (group.StartDate is not { } start)
        {
            return null;
        }

        var day = DateOnly.FromDateTime(start);
        var albums = await db.Albums.Where(a => a.StorageId == target && a.AlbumDate == day && a.Path != string.Empty).Select(a => a.Id).Take(2).ToListAsync(ct);
        return albums.Count == 1 ? albums[0] : null;
    }

    // ---- the run ---------------------------------------------------------------------------------------------------------------------------

    private async Task ImportAsync(AppDbContext db, ImportSession session, CancellationToken ct)
    {
        var writable = await StorageAccess.WritableIdsAsync(db, session.UserId, ct);
        IStorageProvider? source = null;
        Storage? sourceStorage = null;
        if (session.SourceStorageId is { } sourceId)
        {
            sourceStorage = await db.Storages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sourceId, ct)
                ?? throw new StorageException(StorageError.Worded, Text.T("Import.Error.Source"));
            source = connections.Create(sourceStorage);
        }

        var staging = ImportService.StagingFolder(_data, session.Token);
        var groups = await db.ImportGroups.Where(g => g.ImportSessionId == session.Id).OrderBy(g => g.Position).ToListAsync(ct);
        var targets = new HashSet<long>();
        var left = new HashSet<string>(StringComparer.Ordinal);
        var listings = new Dictionary<string, IReadOnlyList<StorageEntry>>(StringComparer.Ordinal);
        var adobe = new HashSet<string>(StringComparer.Ordinal);
        var options = settings.Current;
        var stamp = ImportFolders.Stamp();
        try
        {
            await ImportGroupsAsync(db, session, groups, source, sourceStorage, writable, staging, targets, left, listings, adobe, options, stamp, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // a run that fails halfway: the devices learn what became of the files it moved or discarded before (they would wait at their old place for ever)
            if (session.Inbox && sourceStorage is not null)
            {
                try
                {
                    var items = await db.ImportItems.Where(i => i.ImportSessionId == session.Id).ToListAsync(CancellationToken.None);
                    await BackupService.ImportedAsync(db, session, items, groups.ToDictionary(g => g.Id), CancellationToken.None);
                }
                catch (Exception settle) when (settle is not OperationCanceledException)
                {
                    log.LogWarning(settle, "Import {Token} failed and the files of its devices could not be settled.", session.Token);
                }
            }

            // the albums that took files before it failed show them
            foreach (var storageId in targets)
            {
                scanner.Request(storageId);
            }

            throw;
        }

        // the files of an import folder: those the library had already go into the trash, the records of the devices learn what became of theirs
        string? keep = null;
        if (session.Inbox && source is not null && sourceStorage is not null)
        {
            keep = await FinishInboxAsync(db, session, sourceStorage, source, left, groups, ct);
        }

        // the folders the files left and nothing else is in go into the trash (DCIM/100CANON after sorting a storage; the folder of a web upload, never the
        // folder of a device)
        if (source is not null && sourceStorage is not null && left.Count > 0)
        {
            await RemoveAdobeSidecarsAsync(source, adobe, ct);
            var trashed = await TrashEmptyFoldersAsync(source, left, keep ?? session.SourcePath ?? string.Empty, ct);
            if (trashed.Count > 0)
            {
                ActivityLog.Add(db, session.UserId, "import", Text.N("Import.EmptyFolders", trashed.Count), string.Join("; ", trashed.Take(20)), storageId: sourceStorage.Id);
            }

            if (sourceStorage.IsLibrary)
            {
                targets.Add(sourceStorage.Id); // the files left it
            }
        }

        if (session.Inbox && source is not null && sourceStorage is not null)
        {
            await ImportFolders.ClosedAsync(db, sourceStorage, source, session.SourcePath ?? string.Empty, ct);
        }

        session.State = ImportState.Done;
        session.FinishedDate = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (session.Source == ImportSource.Upload)
        {
            ImportService.DeleteStaging(_data, session.Token);
        }

        foreach (var storageId in targets)
        {
            scanner.Request(storageId);
        }

        log.LogInformation("Import {Token} done: {Imported} imported, {Failed} failed.", session.Token, session.ImportedCount, session.FailedCount);
    }

    /// <summary>
    /// The groups of a run, by position: the files discarded first (whether the group is switched on or not), then the files it imports into its album (a file
    /// skipped stays where it is, and so does every file of a group switched off but one the person chose to import).
    /// </summary>
    private async Task ImportGroupsAsync(AppDbContext db, ImportSession session, List<ImportGroup> groups, IStorageProvider? source, Storage? sourceStorage, long[] writable,
        string staging, HashSet<long> targets, HashSet<string> left, Dictionary<string, IReadOnlyList<StorageEntry>> listings, HashSet<string> adobe, LibraryOptions options,
        string stamp, CancellationToken ct)
    {
        var rules = ImportService.RulesOf(session);
        foreach (var group in groups)
        {
            // the files discarded first (docs/INBOX-RULES.md): a file discarded acts whether its group is switched on or not, and needs no album
            var ready = await db.ImportItems.Where(i => i.ImportGroupId == group.Id && i.State == ImportItemState.Ready).OrderBy(i => i.TakenDate).ToListAsync(ct);
            foreach (var item in ready.Where(i => ImportService.Discards(i, group)))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await DiscardAsync(session, source, item, stamp, left, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    item.State = ImportItemState.Failed;
                    item.Error = Short(StorageErrors.Message(ex));
                    session.FailedCount++;
                }

                session.DoneCount++;
                await db.SaveChangesAsync(ct);
            }

            // what goes into the album: no file skipped, nothing of a group switched off but a file the person chose to import (the others stay where they are)
            var items = ready.Where(i => i.State == ImportItemState.Ready && ImportService.Imports(i, group, rules)).ToList();
            if (items.Count == 0)
            {
                continue;
            }

            // where the group goes: an album that exists, or a new folder in the target storage
            Storage? storage;
            string folder;
            if (group.ExistingAlbumId is { } albumId && await db.Albums.AsNoTracking().Include(a => a.Storage).FirstOrDefaultAsync(a => a.Id == albumId, ct) is { Storage: not null } album
                && writable.Contains(album.StorageId))
            {
                storage = album.Storage;
                folder = album.Path;
            }
            else
            {
                storage = session.TargetStorageId is { } t && writable.Contains(t) ? await db.Storages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == t, ct) : null;
                var name = AlbumNames.Clean(group.Name);
                if (name.Length == 0)
                {
                    name = AlbumNames.Compose(group.StartDate is { } d ? DateOnly.FromDateTime(d) : DateOnly.FromDateTime(DateTime.Now), Text.T("Import.Title"), options.AlbumDateFormat);
                }

                folder = session.TargetFolder.Length == 0 ? name : $"{session.TargetFolder}/{name}";
            }

            if (storage is null || storage.IsReadOnly)
            {
                throw new StorageException(StorageError.Worded, Text.T("Import.Error.Target"));
            }

            var target = connections.Create(storage);
            await StorageFolders.EnsureAsync(target, folder, ct);
            targets.Add(storage.Id);

            // into the storage the files come from: they are sorted there (moved, a copy would put every photo twice into the library)
            var sameStorage = sourceStorage is not null && sourceStorage.Id == storage.Id;
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // the library it goes to: the target, or the library of the album the group goes into
                    item.TargetStorageId = storage.Id;
                    if (sameStorage && string.Equals(AlbumNames.ParentOf(item.SourcePath), folder, StringComparison.Ordinal))
                    {
                        // in its album already: it stays as it is (not "IMG_1 (2).jpg" beside itself)
                        item.TargetPath = item.SourcePath;
                    }
                    else if (sameStorage && source is not null)
                    {
                        var path = await FreeNameAsync(target, folder, item.FileName, ct);
                        await source.MoveAsync(item.SourcePath, path, overwrite: false, ct);
                        item.TargetPath = path;
                        left.Add(AlbumNames.ParentOf(item.SourcePath));
                        await CarrySidecarAsync(source, item.SourcePath, target, path, move: true, sameStorage: true, listings, adobe, ct);
                    }
                    else
                    {
                        var path = await FreeNameAsync(target, folder, item.FileName, ct);
                        await using (var input = source is null
                            ? new FileStream(Path.Combine(staging, item.SourcePath), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true)
                            : await source.OpenReadAsync(item.SourcePath, 0, ct))
                        {
                            await target.WriteAsync(path, input, item.Size, overwrite: false, ct);
                        }

                        item.TargetPath = path;

                        // the time of the file as the source had it (a provider without local paths keeps the time of the copy)
                        if (target.LocalPathOf(path) is { } local)
                        {
                            File.SetLastWriteTimeUtc(local, DateTime.SpecifyKind(item.FileModified, DateTimeKind.Utc));
                        }

                        if (source is null)
                        {
                            await CarryUploadedSidecarAsync(staging, item, target, path, ct);
                        }
                        else
                        {
                            await CarrySidecarAsync(source, item.SourcePath, target, path, session.MoveFiles, sameStorage: false, listings, adobe, ct);
                        }

                        if (session.MoveFiles && source is not null)
                        {
                            await source.DeleteAsync(item.SourcePath, ct);
                            left.Add(AlbumNames.ParentOf(item.SourcePath));
                        }
                    }

                    item.State = ImportItemState.Imported;
                    session.ImportedCount++;

                    // the fate Ablehnen: in its album, rejected (the sidecar says so; the scan after the import reads it)
                    if (ImportService.FateOf(item, group) == ImportFate.Reject && item.TargetPath is { } placed)
                    {
                        try
                        {
                            await MarkService.RejectFileAsync(target, storage.Id, placed, item.Type, DateTime.UtcNow, ct);
                            session.RejectedCount++;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            log.LogInformation("{Path} is imported, but could not be rejected: {Message}", placed, StorageErrors.Message(ex));
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    item.State = ImportItemState.Failed;
                    item.Error = Short(StorageErrors.Message(ex));
                    item.TargetStorageId = null;
                    session.FailedCount++;
                }

                session.DoneCount++;
                await db.SaveChangesAsync(ct);
            }

            ActivityLog.Add(db, session.UserId, "import", group.Name, $"{items.Count(i => i.State == ImportItemState.Imported)} files", storageId: storage.Id);
        }
    }

    /// <summary>
    /// The fate Verwerfen of a file: a file the import would move (an import folder, a folder moved or sorted in place) goes into the trash of its storage
    /// (<c>.matphoto-trash/&lt;stamp&gt;/…</c>, with its sidecar), a device never uploads it again (<see cref="BackupService.ImportedAsync"/>); a file copied or
    /// uploaded into the data volume is just left out.
    /// </summary>
    private static async Task DiscardAsync(ImportSession session, IStorageProvider? source, ImportItem item, string stamp, HashSet<string> left, CancellationToken ct)
    {
        if (source is not null && (session.MoveFiles || session.Inbox || ImportService.IsInPlace(session)))
        {
            await ImportFolders.TrashFileAsync(source, item.SourcePath, stamp, ct);
            left.Add(AlbumNames.ParentOf(item.SourcePath));
        }

        item.State = ImportItemState.Discarded;
        session.DiscardedCount++;
    }

    /// <summary>
    /// After the run of an import of an import folder: a file the library had already (or that came twice and its twin was imported) goes into the trash of the
    /// storage – there is nothing to choose about it, and it would wait for ever –, and the records of the devices learn what became of their files
    /// (<see cref="BackupService.ImportedAsync"/>). Answers where the folders left empty stop going: at the folder of a device (it stays), else at the import
    /// folder (the folder of a web upload goes once it is empty).
    /// </summary>
    private async Task<string> FinishInboxAsync(AppDbContext db, ImportSession session, Storage storage, IStorageProvider source, HashSet<string> left, List<ImportGroup> groups,
        CancellationToken ct)
    {
        var items = await db.ImportItems.Where(i => i.ImportSessionId == session.Id).ToListAsync(ct);
        var imported = items.Where(i => i.State == ImportItemState.Imported).Select(i => i.Id).ToHashSet();
        var stamp = ImportFolders.Stamp();
        foreach (var item in items.Where(i => i.State == ImportItemState.Ready && (i.DuplicateOfMediaId is not null || (i.DuplicateOfItemId is { } twin && imported.Contains(twin)))))
        {
            try
            {
                await ImportFolders.TrashFileAsync(source, item.SourcePath, stamp, ct);
                item.State = ImportItemState.Skipped;
                left.Add(AlbumNames.ParentOf(item.SourcePath));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogInformation("The copy {Path} of a photo of the library stays: {Message}", item.SourcePath, StorageErrors.Message(ex));
            }
        }

        await db.SaveChangesAsync(ct);
        await BackupService.ImportedAsync(db, session, items, groups.ToDictionary(g => g.Id), ct);
        var top = ImportFolders.TopOf(storage, session.SourcePath ?? string.Empty);
        var lower = top?.ToLowerInvariant();
        return top is not null && await db.ImportFolders.AnyAsync(f => f.StorageId == storage.Id && f.Path.ToLower() == lower && f.DeviceId != null, ct)
            ? top
            : ImportFolders.PathOf(storage) ?? session.SourcePath ?? string.Empty;
    }

    /// <summary>
    /// Moves the folders below the source of the import that the files left and that hold nothing else now (only what a system leaves: <c>@eaDir</c>,
    /// <c>.DS_Store</c>, <c>Thumbs.db</c>) into the trash of the storage (<c>.matphoto-trash/&lt;date&gt;/&lt;path&gt;</c>), the deepest first, so their parents
    /// can follow. The source folder itself stays (an inbox is used again). Answers the folders moved.
    /// </summary>
    private async Task<List<string>> TrashEmptyFoldersAsync(IStorageProvider source, IEnumerable<string> left, string root, CancellationToken ct)
    {
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in left)
        {
            for (var path = folder; path.Length > 0 && path != root && (root.Length == 0 || path.StartsWith(root + "/", StringComparison.Ordinal)); path = AlbumNames.ParentOf(path))
            {
                candidates.Add(path);
            }
        }

        // empty: nothing but leftovers and folders that are empty themselves (the deepest are looked at first); only the topmost of them moves
        var empty = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in candidates.OrderByDescending(p => p.Count(c => c == '/')).ThenBy(p => p, StringComparer.Ordinal))
        {
            try
            {
                if ((await source.ListAsync(folder, ct)).All(e => MediaFormats.IsLeftover(e) || (e.IsFolder && empty.Contains(e.Path))))
                {
                    empty.Add(folder);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogInformation("The folder {Folder} could not be read: {Message}", folder, StorageErrors.Message(ex));
            }
        }

        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var trashed = new List<string>();
        foreach (var folder in empty.Where(f => !empty.Contains(AlbumNames.ParentOf(f))).Order(StringComparer.Ordinal))
        {
            try
            {
                var target = await ImportFolders.TrashTargetAsync(source, stamp, folder, ct);
                await StorageFolders.EnsureAsync(source, AlbumNames.ParentOf(target), ct);
                await source.MoveAsync(folder, target, overwrite: false, ct);
                trashed.Add(folder);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogInformation("The empty folder {Folder} stays: {Message}", folder, StorageErrors.Message(ex));
            }
        }

        return trashed;
    }

    /// <summary>
    /// The XMP sidecar of a file of the source goes along to the file imported (<paramref name="to"/>) under MatPhoto's name (<see cref="XmpSidecar.SidecarOf"/>),
    /// never over a sidecar there: its own one (<c>IMG.JPG.xmp</c>) – moved when the import moves the files – else Lightroom's (<c>IMG.xmp</c>, any case of
    /// <c>.xmp</c>), copied, and when the import moves taken out of the source once nothing of its name is left there (<see cref="RemoveAdobeSidecarsAsync"/>:
    /// a RAW and its JPEG share it). A sidecar that cannot go along stays where it is; the file is imported all the same. The scan after the import reads it.
    /// </summary>
    private async Task CarrySidecarAsync(IStorageProvider source, string from, IStorageProvider target, string to, bool move, bool sameStorage,
        Dictionary<string, IReadOnlyList<StorageEntry>> listings, HashSet<string> adobe, CancellationToken ct)
    {
        try
        {
            var folder = AlbumNames.ParentOf(from);
            if (!listings.TryGetValue(folder, out var entries))
            {
                listings[folder] = entries = await source.ListAsync(folder, ct);
            }

            var name = AlbumNames.FolderName(from);
            var stem = Path.GetFileNameWithoutExtension(name);
            // Adobe's IMG_0001.xmp of a Live Photo belongs to the photo, never to the video of its name
            var sidecar = SidecarIn(entries, name)
                ?? (stem.Length < name.Length && !XmpSidecar.PhotoBeside(from, entries.Where(e => !e.IsFolder).Select(e => e.Name)) ? SidecarIn(entries, stem) : null);
            var path = XmpSidecar.SidecarOf(to);
            if (sidecar is null || sidecar.Size > XmpSidecar.MaxBytes || await target.GetAsync(path, ct) is not null)
            {
                return;
            }

            var own = sidecar.Name.Length == name.Length + 4;
            if (own && move && sameStorage)
            {
                await source.MoveAsync(sidecar.Path, path, overwrite: false, ct);
                return;
            }

            await using (var input = await source.OpenReadAsync(sidecar.Path, 0, ct))
            {
                await target.WriteAsync(path, input, sidecar.Size, overwrite: false, ct);
            }

            if (move && own)
            {
                await source.DeleteAsync(sidecar.Path, ct);
            }
            else if (move)
            {
                adobe.Add(sidecar.Path);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogInformation("The sidecar of {Path} could not go along: {Message}", from, StorageErrors.Message(ex));
        }
    }

    /// <summary>The sidecar <c>&lt;name&gt;.xmp</c> (any case of <c>.xmp</c>) among the entries of a folder.</summary>
    private static StorageEntry? SidecarIn(IReadOnlyList<StorageEntry> entries, string name) =>
        entries.FirstOrDefault(e => !e.IsFolder && e.Name.Length == name.Length + 4 && e.Name.StartsWith(name, StringComparison.Ordinal)
            && e.Name.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase));

    /// <summary>The sidecar uploaded with a file of an upload (same folder, <c>IMG.JPG.xmp</c> or <c>IMG.xmp</c>) goes beside the file imported, never over one there.</summary>
    private async Task CarryUploadedSidecarAsync(string staging, ImportItem item, IStorageProvider target, string to, CancellationToken ct)
    {
        try
        {
            var file = new[] { item.FileName, Path.GetFileNameWithoutExtension(item.FileName) }
                .Select(name => ImportService.UploadedSidecarFile(staging, item.SourceFolder, name)).FirstOrDefault(File.Exists);
            var path = XmpSidecar.SidecarOf(to);
            if (file is null || await target.GetAsync(path, ct) is not null)
            {
                return;
            }

            await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            await target.WriteAsync(path, input, input.Length, overwrite: false, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogInformation("The sidecar of {Name} could not go along: {Message}", item.FileName, StorageErrors.Message(ex));
        }
    }

    /// <summary>
    /// Lightroom's sidecars copied along by an import that moves: each is taken out of the source once no file of its name is left beside it (a RAW that stayed
    /// keeps it).
    /// </summary>
    private async Task RemoveAdobeSidecarsAsync(IStorageProvider source, IEnumerable<string> sidecars, CancellationToken ct)
    {
        foreach (var path in sidecars)
        {
            try
            {
                var name = AlbumNames.FolderName(path);
                var stem = name[..^4];
                var entries = await source.ListAsync(AlbumNames.ParentOf(path), ct);
                if (!entries.Any(e => !e.IsFolder && MediaFormats.IsMedia(e.Name) && string.Equals(Path.GetFileNameWithoutExtension(e.Name), stem, StringComparison.Ordinal)))
                {
                    await source.DeleteAsync(path, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogInformation("The sidecar {Path} stays: {Message}", path, StorageErrors.Message(ex));
            }
        }
    }

    /// <summary>A name that is free in the folder: <c>IMG_0001.jpg</c>, else <c>IMG_0001 (2).jpg</c> …</summary>
    private static async Task<string> FreeNameAsync(IStorageProvider target, string folder, string fileName, CancellationToken ct)
    {
        var name = AlbumNames.Clean(fileName);
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var n = 1; n < 1000; n++)
        {
            var candidate = n == 1 ? name : $"{stem} ({n}){extension}";
            var path = folder.Length == 0 ? candidate : $"{folder}/{candidate}";
            if (await target.GetAsync(path, ct) is null)
            {
                return path;
            }
        }

        throw new StorageException(StorageError.Conflict);
    }

    private async Task FailAsync(long id, Exception error, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var session = await db.ImportSessions.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (session is null)
        {
            return;
        }

        // an analysis that failed can be looked at (what was read is there); a run that failed stops – why, in the words of the person it is for
        var message = Languages.In(await ImportService.LanguageAsync(db, session, ct), () => StorageErrors.Message(error));
        session.State = ImportState.Failed;
        session.Message = Short(message);
        session.FinishedDate = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private static string Short(string text) => text.Length > 500 ? text[..500] : text;
}
