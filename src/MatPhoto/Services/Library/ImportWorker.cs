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
/// and scans the target storages afterwards (the new files first: <see cref="LibraryScanner.Request(long, IEnumerable{string})"/>).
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
                    catch (Exception ex) when (!ex.IsEndOf(stoppingToken))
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
                    catch (Exception ex) when (!ex.IsEndOf(stoppingToken))
                    {
                        log.LogWarning(ex, "The automatic sorting of the devices failed.");
                    }

                    try
                    {
                        await StartAbandonedUploadsAsync(DateTime.UtcNow, stoppingToken);
                    }
                    catch (Exception ex) when (!ex.IsEndOf(stoppingToken))
                    {
                        log.LogWarning(ex, "The uploads left unfinished could not be analysed.");
                    }
                }

                // the database may be away for a moment (it starts again, its disk hangs): what leaves this loop ends the whole server, with every upload on its way
                long? next = null;
                try
                {
                    using var scope = scopes.CreateScope();
                    next = await NextAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), stoppingToken);
                }
                catch (Exception ex) when (!ex.IsEndOf(stoppingToken))
                {
                    log.LogWarning(ex, "The next import could not be looked up for a moment; it tries again.");
                }

                if (next is { } id)
                {
                    try
                    {
                        await RunAsync(id, stoppingToken);
                    }
                    catch (Exception ex) when (!ex.IsEndOf(stoppingToken))
                    {
                        log.LogWarning(ex, "Import {Id} failed.", id);
                        try
                        {
                            await FailAsync(id, ex, stoppingToken);
                        }
                        catch (Exception away) when (!away.IsEndOf(stoppingToken))
                        {
                            // not even that could be kept: the import stays as it is and goes on once the database is back
                            log.LogWarning(away, "Import {Id} could not be marked as failed; it goes on later.", id);
                            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                        }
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

    /// <summary>The import to go on with: the one that waits longest for its analysis or its run.</summary>
    private static Task<long?> NextAsync(AppDbContext db, CancellationToken ct)
        => db.ImportSessions.Where(s => s.State == ImportState.Analyzing || s.State == ImportState.Importing).OrderBy(s => s.UpdateDate).Select(s => (long?)s.Id).FirstOrDefaultAsync(ct);

    /// <summary>
    /// Starts the next portion of each device whose files are sorted by themselves (<see cref="AutoSorting"/>); the background calls it every minute, the tests
    /// with the time they mean. An automatic import the app was stopped at just before it decided goes on first – never one a person touched. Answers the imports
    /// started.
    /// </summary>
    public async Task<int> AutoSortAsync(DateTime now, CancellationToken ct)
    {
        int started;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var id in await db.ImportSessions.Where(s => s.Automatic && s.State == ImportState.Review && s.Message == null && s.UpdateUserId == null).Select(s => s.Id).ToListAsync(ct))
            {
                try
                {
                    await RunAsync(id, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // one that cannot be decided ends (its files are tried again later): it must not keep all others from being sorted, every minute anew
                    log.LogWarning(ex, "The automatic import {Id} could not be decided.", id);
                    await FailAsync(id, ex, ct);
                }
            }

            started = await AutoSorting.StartAsync(db, connections, now, ct);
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
            else if (session is { State: ImportState.Review, Automatic: true, Message: null, UpdateUserId: null })
            {
                await DecideAutomaticAsync(db, session, ct);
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
        Storage? storage = null;
        if (session.SourceStorageId is { } sourceId)
        {
            storage = await db.Storages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sourceId, ct)
                ?? throw new StorageException(StorageError.Worded, Text.T("Import.Error.Source"));
            source = connections.Create(storage);
            if (session.Source == ImportSource.Storage && !await db.ImportItems.AnyAsync(i => i.ImportSessionId == session.Id, ct))
            {
                await ListSourceAsync(db, session, storage, source, ct);
            }
        }

        var folder = ImportService.StagingFolder(_data, session.Token);
        var pending = await db.ImportItems.Where(i => i.ImportSessionId == session.Id && i.State == ImportItemState.Pending).ToListAsync(ct);
        var backups = await ImportAnalysis.BackupsAsync(db, session, ct);
        foreach (var portion in pending.Chunk(Portion))
        {
            ct.ThrowIfCancellationRequested();

            // cancelled meanwhile: the reading stops (the cancel wins)
            if (!await StillAnalysingAsync(db, session, ct))
            {
                log.LogInformation("Import {Token} was cancelled while it was analysed.", session.Token);
                return;
            }

            await ImportAnalysis.RecallAsync(db, cache, portion, backups, ct);

            // most of the time goes into waiting for the storage and into one picture after the other on one core: a few at a time, as the scan does
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = ct };
            await Parallel.ForEachAsync(portion.Where(i => i.State == ImportItemState.Pending), parallel, async (item, token) => await ReadAsync(item, source, folder, token));

            // a file that cannot be read waits for the person from now on: not one whose storage is gone (all of them, the import ends) or stumbled once
            if (source is not null && storage is not null && portion.Where(i => i.State == ImportItemState.Failed).ToList() is { Count: > 0 } unread)
            {
                await StillThereAsync(session, storage, source, ct);
                await Parallel.ForEachAsync(unread, parallel, async (item, token) => await ReadAsync(item, source, folder, token));
            }

            foreach (var item in portion)
            {
                ImportAnalysis.TakeDate(item, backups);
            }

            session.DoneCount += portion.Length;
            await db.SaveChangesAsync(ct);
        }

        // the duplicates: in a library the person may change already, or twice in this import (a photo they may only see is no copy of theirs: somebody else may
        // take it away, and the file of the import would lie in the trash)
        var items = await db.ImportItems.Where(i => i.ImportSessionId == session.Id).OrderBy(i => i.Id).ToListAsync(ct);
        var writable = await StorageAccess.WritableIdsAsync(db, session.UserId, ct);
        var hashes = items.Where(i => i.ContentHash.Length > 0).Select(i => i.ContentHash).Distinct().ToList();
        var known = new Dictionary<(string, long), List<(long Id, long StorageId, string Path)>>();
        foreach (var chunk in hashes.Chunk(500))
        {
            var rows = await db.Media.Where(m => chunk.Contains(m.ContentHash) && writable.Contains(m.StorageId))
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

        // a Live Photo is one thing: marked, and never half new
        var videos = AlbumSuggestions.Mark(items, ImportAnalysis.AssetsOf(items, backups), i => ImportAnalysis.NameOf(session, i));
        await ImportAnalysis.KeepPairsAsync(db, session.UserId, videos, ct);

        // the suggestion
        await db.ImportItems.Where(i => i.ImportSessionId == session.Id).ExecuteUpdateAsync(u => u.SetProperty(i => i.ImportGroupId, (long?)null), ct);
        await db.ImportGroups.Where(g => g.ImportSessionId == session.Id).ExecuteDeleteAsync(ct);
        var options = settings.Current;
        var suggestion = await ImportAnalysis.SuggestAsync(db, session, items, videos, backups, options, ct);
        foreach (var (group, members) in suggestion)
        {
            group.ImportSessionId = session.Id;
            db.ImportGroups.Add(group);
            await db.SaveChangesAsync(ct);
            foreach (var member in members)
            {
                member.ImportGroupId = group.Id;
            }

            if (group.Reason == "folder")
            {
                group.ExistingAlbumId = await FolderAlbumAsync(db, session, group, members, ct);
            }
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
        ImportAnalysis.Follow(videos);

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

        if (session.Automatic)
        {
            await DecideAutomaticAsync(db, session, ct);
        }
    }

    /// <summary>
    /// The automatic sorting of a device takes its suggestions as they are; a rule that rejects or discards acts, one that suggests does not (its files are
    /// imported as usual). Refused, the import waits for the person in its review, which says why.
    /// </summary>
    private async Task DecideAutomaticAsync(AppDbContext db, ImportSession session, CancellationToken ct)
    {
        var decision = new ImportDecision(session.TargetStorageId, session.TargetFolder,
            await db.ImportGroups.Where(g => g.ImportSessionId == session.Id).Select(g => new ImportGroupDecision(g.Id, g.Name, g.Include, g.ExistingAlbumId, g.Fate)).ToListAsync(ct));
        var (_, errors) = await ImportService.DecideAsync(db, session.UserId, session.Token, decision, start: true, ct);
        if (errors.FirstOrDefault() is { } error)
        {
            log.LogInformation("The automatic import {Token} waits for its review: {Message}", session.Token, error.Message);
            var message = Short(error.Message);
            await db.ImportSessions.Where(s => s.Id == session.Id && s.State == ImportState.Review).ExecuteUpdateAsync(u => u.SetProperty(s => s.Message, message), ct);
        }
    }

    /// <summary>How many files the analysis reads before it saves them and looks whether the import was cancelled meanwhile.</summary>
    private const int Portion = 12;

    /// <summary>How many files the analysis reads at the same time.</summary>
    private const int Parallelism = 3;

    /// <summary>Reads one file of an import: its facts, or why it cannot be read. Touches nothing but the item (several run at the same time).</summary>
    private async Task ReadAsync(ImportItem item, IStorageProvider? source, string folder, CancellationToken ct)
    {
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
            item.Error = null;

            // short enough to be the video of a Live Photo: whether there is a photo to it, all files say together (AlbumSuggestions.Mark)
            if (facts is { Type: MediaType.Video, DurationMs: null or <= LibraryScanner.LiveVideoMs })
            {
                item.Traits |= MediaTraits.LiveVideo;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            item.State = ImportItemState.Failed;
            item.Error = Short(StorageErrors.Message(ex));
        }
    }

    /// <summary>
    /// Fails when the storage of an import is gone: not reachable, or – the folder of a NAS that is not mounted – there without the import folder it had. Then no
    /// file is to blame, the import ends and its files are tried again.
    /// </summary>
    private static async Task StillThereAsync(ImportSession session, Storage storage, IStorageProvider source, CancellationToken ct)
    {
        await source.CheckAsync(ct);
        if (session.Inbox && ImportFolders.PathOf(storage) is { } inbox && await source.GetAsync(inbox, ct) is null)
        {
            throw new StorageException(StorageError.Unreachable);
        }
    }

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
    /// An album of the target storage for the group of a folder: the album of the same name (the other groups: <see cref="AlbumSuggestions"/>). A storage sorted
    /// in place keeps the folders that are albums already: the group of such a folder goes into it, nothing of it moves.
    /// </summary>
    private static async Task<long?> FolderAlbumAsync(AppDbContext db, ImportSession session, ImportGroup group, IReadOnlyList<ImportItem> members, CancellationToken ct)
    {
        if (session.TargetStorageId is not { } target)
        {
            return null;
        }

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

            // the folder of a device, or the whole import folder with those of the devices in it: not that of a web upload, which has ended – while no second
            // upload of that day sends into it
            var filling = keep is not null && (keep == session.SourcePath || keep != ImportFolders.PathOf(sourceStorage)
                || await db.ImportSessions.AnyAsync(s => s.Id != session.Id && s.SourceStorageId == sourceStorage.Id && s.SourcePath == session.SourcePath && s.State == ImportState.Collecting, ct));
            var trashed = await TrashEmptyFoldersAsync(source, left, keep ?? session.SourcePath ?? string.Empty, filling, ct);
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

        await ImportService.CountPhotosAsync(db, session, ct);
        session.State = ImportState.Done;
        session.FinishedDate = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (session.Source == ImportSource.Upload)
        {
            ImportService.DeleteStaging(_data, session.Token);
        }

        // the new files are read at once, the whole library after them; of files moved inside their library the listing of all tells which record moved
        var inPlace = ImportService.IsInPlace(session);
        var arrived = (await db.ImportItems.AsNoTracking()
            .Where(i => !inPlace && i.ImportSessionId == session.Id && i.State == ImportItemState.Imported && i.TargetPath != null)
            .Select(i => new { i.TargetStorageId, Path = i.TargetPath! }).ToListAsync(ct)).ToLookup(i => i.TargetStorageId ?? session.TargetStorageId ?? 0, i => i.Path);
        foreach (var storageId in targets)
        {
            scanner.Request(storageId, arrived[storageId]);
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
        var names = new ImportNames(db);
        var all = await db.ImportItems.Where(i => i.ImportSessionId == session.Id).ToListAsync(ct);
        var backups = await ImportAnalysis.BackupsAsync(db, session, ct);
        var assets = ImportAnalysis.AssetsOf(all, backups);
        var videos = AlbumSuggestions.Pairs(all, assets, i => ImportAnalysis.NameOf(session, i));
        var halves = await ImportAnalysis.OtherHalvesAsync(db, session, all, videos, backups, ct);

        // a run that goes on after a restart: the folders its files left before are looked at in the end, too
        if (session.MoveFiles || session.Inbox || ImportService.IsInPlace(session))
        {
            left.UnionWith(all.Where(i => i.State is ImportItemState.Imported or ImportItemState.Discarded && i.TargetPath != i.SourcePath).Select(i => AlbumNames.ParentOf(i.SourcePath)));
        }

        foreach (var group in groups)
        {
            // the files discarded first (docs/INBOX-RULES.md): a file discarded acts whether its group is switched on or not, and needs no album
            var ready = all.Where(i => i.ImportGroupId == group.Id && i.State == ImportItemState.Ready).OrderBy(i => i.TakenDate).ToList();
            foreach (var item in ready.Where(i => ImportService.Discards(i, group)))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await DiscardAsync(db, session, source, sourceStorage, item, stamp, left);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    item.State = ImportItemState.Failed;
                    item.Error = Short(StorageErrors.Message(ex));
                    session.FailedCount++;
                }

                session.DoneCount++;
                await SaveAsync(db, session, [item], CancellationToken.None);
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
            long? existing = null;
            if (group.ExistingAlbumId is { } albumId && await db.Albums.AsNoTracking().Include(a => a.Storage).FirstOrDefaultAsync(a => a.Id == albumId, ct) is { Storage: not null } album
                && writable.Contains(album.StorageId))
            {
                storage = album.Storage;
                existing = album.Id;
                using var own = scopes.CreateScope(); // a rename saves for itself
                folder = await AutoSorting.BeganEarlierAsync(own.ServiceProvider.GetRequiredService<AppDbContext>(), connections, session, group, album, options.AlbumDateFormat, ct);
            }
            else
            {
                storage = session.TargetStorageId is { } t && writable.Contains(t) ? await db.Storages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == t, ct) : null;
                var name = AlbumNames.Clean(group.Name);
                if (name.Length == 0)
                {
                    name = AlbumNames.Compose(group.StartDate is { } d ? DateOnly.FromDateTime(d) : DateOnly.FromDateTime(DateTime.Now), Text.T("Import.Title"), options.AlbumDateFormat);
                }

                folder = AlbumSuggestions.FolderFor(session.TargetFolder, name, group.StartDate);
            }

            if (storage is null || storage.IsReadOnly)
            {
                throw new StorageException(StorageError.Worded, Text.T("Import.Error.Target"));
            }

            // what belongs together goes together: the photo and the video of a Live Photo, a RAW and its JPEG; the late half of a Live Photo goes beside the
            // half that is in the library, whatever its group says
            var units = items.GroupBy(i => assets.TryGetValue(i, out var asset) ? asset.Asset : ImportAnalysis.NameOf(session, i), StringComparer.OrdinalIgnoreCase)
                .Select(unit => new ImportUnit(unit.ToList(), assets.ContainsKey(unit.First()), halves.GetValueOrDefault(unit.First()))).ToList();
            if (units.Any(u => u.Half is null))
            {
                try
                {
                    // while the storage is held: an album renamed since keeps its new name, one trashed is not made again
                    using var change = await LibraryChanges.BeginAsync(db, storage.Id, ct);
                    folder = await FolderOfAsync(db, existing, folder, ct);
                    await StorageFolders.EnsureAsync(connections.Create(storage), folder, ct);
                }
                catch (StorageException ex) when (ex.Code is not (StorageError.Unreachable or StorageError.Timeout))
                {
                    // a folder that cannot be made (a file of its name, no right to) is the trouble of this album alone; a storage that is gone is that of all
                    foreach (var item in units.Where(u => u.Half is null).SelectMany(u => u.Files))
                    {
                        Failed(session, item, ex);
                        session.DoneCount++;
                    }

                    await db.SaveChangesAsync(ct);
                    units.RemoveAll(u => u.Half is null);
                }
            }

            foreach (var unit in units)
            {
                ct.ThrowIfCancellationRequested();
                var into = unit.Half is { } half && half.StorageId != storage.Id ? await db.Storages.AsNoTracking().FirstAsync(s => s.Id == half.StorageId, ct) : storage;
                targets.Add(into.Id);
                await PlaceAsync(db, session, group, unit, source, sourceStorage, into, unit.Half is { } late ? late.AlbumId : existing, unit.Half?.Folder ?? folder, names,
                    staging, left, listings, adobe, ct);

                // a storage that is gone fails every file after this one, too, each after its time: the run stops, what it did not reach is tried again
                if (unit.Files.Any(i => i.State == ImportItemState.Failed))
                {
                    await connections.Create(into).CheckAsync(ct);
                    if (source is not null && sourceStorage is not null)
                    {
                        await StillThereAsync(session, sourceStorage, source, ct);
                    }
                }
            }

            ActivityLog.Add(db, session.UserId, "import", group.Name, $"{items.Count(i => i.State == ImportItemState.Imported)} files", storageId: storage.Id);
        }
    }

    /// <summary>Files that go into one folder under one name; of a phone (<paramref name="Phone"/>), or the late half of a Live Photo (<paramref name="Half"/>: the other one).</summary>
    private sealed record ImportUnit(List<ImportItem> Files, bool Phone, OtherHalf? Half);

    /// <summary>The folder of an album as it is called now (a rename while the import runs); the one planned for an album that is not there yet. Refused for an album trashed meanwhile.</summary>
    private static async Task<string> FolderOfAsync(AppDbContext db, long? album, string planned, CancellationToken ct)
        => album is not { } id ? planned
            : await db.Albums.AsNoTracking().Where(a => a.Id == id).Select(a => a.Path).FirstOrDefaultAsync(ct) ?? throw new StorageException(StorageError.Worded, Text.T("Import.Error.AlbumGone"));

    /// <summary>
    /// Puts the files of a unit into a folder (that of <paramref name="album"/>, or a new one). One unit at a time holds the storage: an album renamed or trashed
    /// meanwhile is done before or after it, never under it, and a scan leaves its files alone. Where they go is saved before the first one moves: a run that is
    /// killed in between finds them there and goes on, instead of looking for a file that has moved or copying it a second time. A file moved gets its record,
    /// also when the server stops (no token from there on); a copy may be stopped, it is whole or not there.
    /// </summary>
    private async Task PlaceAsync(AppDbContext db, ImportSession session, ImportGroup group, ImportUnit unit, IStorageProvider? source, Storage? sourceStorage, Storage storage,
        long? album, string folder, ImportNames names, string staging, HashSet<string> left, Dictionary<string, IReadOnlyList<StorageEntry>> listings, HashSet<string> adobe,
        CancellationToken ct)
    {
        var target = connections.Create(storage);

        // into the storage the files come from: they are sorted there (moved, a copy would put every photo twice into the library)
        var sameStorage = sourceStorage is not null && sourceStorage.Id == storage.Id;
        var stays = false;
        var there = new HashSet<ImportItem>();
        using var change = await LibraryChanges.BeginAsync(db, storage.Id, ct);
        try
        {
            folder = await FolderOfAsync(db, album, folder, ct);
            stays = sameStorage && unit.Files.All(i => string.Equals(AlbumNames.ParentOf(i.SourcePath), folder, StringComparison.Ordinal));
            if (!stays)
            {
                foreach (var item in unit.Files.Where(i => i.TargetPath is not null))
                {
                    if (await target.GetAsync(item.TargetPath!, ct) is not { IsFolder: false } entry || (sameStorage && await source!.GetAsync(item.SourcePath, ct) is not null))
                    {
                        continue;
                    }

                    // a copy gets its name when it is whole: a file of another size there is somebody else's and stays. The source of a copy goes for good, so its
                    // size must be named and right
                    if (sameStorage ? BackupService.IsWhole(target, entry, item.Size) : entry.Size > 0 && entry.Size == item.Size)
                    {
                        change.Touch(item.TargetPath!);
                        there.Add(item);
                    }
                }

                var stem = unit.Half?.Stem ?? there.Select(i => Path.GetFileNameWithoutExtension(i.TargetPath)).FirstOrDefault();
                var open = unit.Files.Where(i => !there.Contains(i)).ToList();
                if (open.Count > 0)
                {
                    await StorageFolders.EnsureAsync(target, folder, ct);
                    var paths = await names.FreeAsync(target, storage.Id, folder, open, unit.Phone, stem, ct);
                    for (var i = 0; i < open.Count; i++)
                    {
                        (open[i].TargetPath, open[i].TargetStorageId) = (paths[i], storage.Id);
                    }

                    await SaveAsync(db, session, unit.Files, ct);
                }

                if (sameStorage && source is not null)
                {
                    // both places: a scan that lists now may see a file at its old and at its new one, and would make a second record of it
                    open.ForEach(i => change.Touch(i.SourcePath));
                    open.ForEach(i => change.Touch(i.TargetPath!));
                    await MoveTogetherAsync(source, open, there);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var item in unit.Files.Where(i => !there.Contains(i)))
            {
                Failed(session, item, ex);
                session.DoneCount++;
            }

            await SaveAsync(db, session, unit.Files, CancellationToken.None);
        }

        foreach (var item in unit.Files.Where(i => i.State == ImportItemState.Ready))
        {
            if (!there.Contains(item))
            {
                ct.ThrowIfCancellationRequested();
            }

            try
            {
                // the library it goes to: the target, or the library of the album the group goes into
                item.TargetStorageId = storage.Id;
                if (stays)
                {
                    // in its album already: it stays as it is (not "IMG_1 (2).jpg" beside itself)
                    item.TargetPath = item.SourcePath;
                }
                else if (sameStorage && source is not null)
                {
                    // moved with the files it belongs to
                    left.Add(AlbumNames.ParentOf(item.SourcePath));
                    await CarrySidecarAsync(source, item.SourcePath, target, item.TargetPath!, move: true, sameStorage: true, listings, adobe, CancellationToken.None);
                }
                else
                {
                    var path = item.TargetPath!;
                    var whole = there.Contains(item); // its size was looked at above
                    if (!whole)
                    {
                        var size = source is null ? item.Size : (await source.GetAsync(item.SourcePath, ct) ?? throw new StorageException(StorageError.NotFound)).Size;
                        await using var input = source is null
                            ? new FileStream(Path.Combine(staging, item.SourcePath), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true)
                            : await source.OpenReadAsync(item.SourcePath, 0, ct);

                        // whole or not at all, with the time the source had (a provider without local paths keeps the time of the copy)
                        await ImportFolders.WriteWholeAsync(target, path, input, size, item.FileModified, ct);
                        whole = session.MoveFiles && size > 0 && (await target.GetAsync(path, CancellationToken.None))?.Size == size;
                    }

                    if (source is null)
                    {
                        await CarryUploadedSidecarAsync(staging, item, target, path, CancellationToken.None);
                    }
                    else
                    {
                        await CarrySidecarAsync(source, item.SourcePath, target, path, session.MoveFiles, sameStorage: false, listings, adobe, CancellationToken.None);
                    }

                    if (session.MoveFiles && source is not null)
                    {
                        if (!whole)
                        {
                            // the storage names no size: nobody knows whether it kept every byte, so the file does not go for good
                            await ImportFolders.TrashFileAsync(source, item.SourcePath, ImportFolders.Stamp(), CancellationToken.None);
                        }
                        else if (!there.Contains(item) || await source.GetAsync(item.SourcePath, CancellationToken.None) is not null)
                        {
                            await source.DeleteAsync(item.SourcePath, CancellationToken.None);
                        }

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
                        await MarkService.RejectFileAsync(target, storage.Id, placed, item.Type, DateTime.UtcNow, CancellationToken.None);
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
                Failed(session, item, ex);
            }

            session.DoneCount++;
            await SaveAsync(db, session, unit.Files, CancellationToken.None);
        }
    }

    /// <summary>
    /// Saves these files and the numbers of the session, twice per file: only they are looked at. A save looks at everything tracked else, and with 7,000 files
    /// in an import that took longer than moving them.
    /// </summary>
    private static async Task SaveAsync(AppDbContext db, ImportSession session, IReadOnlyList<ImportItem> files, CancellationToken ct)
    {
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            db.Entry(session).DetectChanges();
            foreach (var file in files)
            {
                db.Entry(file).DetectChanges();
            }

            await db.SaveChangesAsync(ct);
        }
        finally
        {
            db.ChangeTracker.AutoDetectChangesEnabled = true;
        }
    }

    /// <summary>
    /// Moves the files of a unit within their storage: all or none – when the video of a Live Photo is locked, its photo goes back and both wait for the next try.
    /// <paramref name="there"/> gets those that lie at their new place.
    /// </summary>
    private async Task MoveTogetherAsync(IStorageProvider source, List<ImportItem> files, HashSet<ImportItem> there)
    {
        var moved = new Stack<ImportItem>();
        try
        {
            foreach (var item in files)
            {
                try
                {
                    await source.MoveAsync(item.SourcePath, item.TargetPath!, overwrite: false, CancellationToken.None);
                }
                catch (StorageException)
                {
                    // the storage may have done it, only its answer got lost
                    if (!await MovedAsync(source, item.SourcePath, item.TargetPath!, item.Size))
                    {
                        throw;
                    }
                }

                there.Add(item);
                moved.Push(item);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            while (moved.TryPop(out var item))
            {
                try
                {
                    await source.MoveAsync(item.TargetPath!, item.SourcePath, overwrite: false, CancellationToken.None);
                    there.Remove(item);
                }
                catch (Exception back) when (back is not OperationCanceledException)
                {
                    if (await MovedAsync(source, item.TargetPath!, item.SourcePath, item.Size))
                    {
                        there.Remove(item);
                        continue;
                    }

                    log.LogInformation("{Path} is imported without the file it belongs to: {Message}", item.TargetPath, StorageErrors.Message(back));
                }
            }

            throw;
        }
    }

    /// <summary>Whether a file lies at its new place and no longer at its old one, whatever the storage said of its move.</summary>
    private static async Task<bool> MovedAsync(IStorageProvider source, string from, string to, long size)
    {
        try
        {
            return BackupService.IsWhole(source, await source.GetAsync(to, CancellationToken.None), size) && await source.GetAsync(from, CancellationToken.None) is null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static void Failed(ImportSession session, ImportItem item, Exception ex)
    {
        item.State = ImportItemState.Failed;
        item.Error = Short(StorageErrors.Message(ex));
        (item.TargetStorageId, item.TargetPath) = (null, null);
        session.FailedCount++;
    }

    /// <summary>
    /// The fate Verwerfen of a file: a file the import would move (an import folder, a folder moved or sorted in place) goes into the trash of its storage
    /// (<c>.matphoto-trash/&lt;stamp&gt;/…</c>, with its sidecar), a device never uploads it again (<see cref="BackupService.ImportedAsync"/>); a file copied or
    /// uploaded into the data volume is just left out. The only copy another device of the person relies on goes to that one (<see cref="BackupService.HandOverAsync"/>).
    /// </summary>
    private async Task DiscardAsync(AppDbContext db, ImportSession session, IStorageProvider? source, Storage? sourceStorage, ImportItem item, string stamp, HashSet<string> left)
    {
        if (source is not null && (session.MoveFiles || session.Inbox || ImportService.IsInPlace(session)))
        {
            var backup = session.Inbox && sourceStorage is not null
                ? await db.BackupItems.AsNoTracking().FirstOrDefaultAsync(b => b.StorageId == sourceStorage.Id && b.Path == item.SourcePath && b.State == BackupState.Waiting)
                : null;
            if (backup is null || await BackupService.HandOverAsync(db, connections, sourceStorage!, backup, CancellationToken.None) is null)
            {
                await ImportFolders.TrashFileAsync(source, item.SourcePath, stamp, CancellationToken.None);
            }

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
        var imported = items.Where(i => i.State == ImportItemState.Imported && i.TargetPath is not null).ToDictionary(i => i.Id);
        var stamp = ImportFolders.Stamp();

        // the library may have lost the photo since the analysis (a review waits for days) – its record, or its file, which no scan has seen yet –: then this file is
        // no copy but the last one, it waits for the next sorting. A storage that does not answer proves nothing
        var known = items.Where(i => i.State == ImportItemState.Ready && i.DuplicateOfMediaId is not null).Select(i => i.DuplicateOfMediaId!.Value).Distinct().ToList();
        var photos = await db.Media.Where(m => known.Contains(m.Id)).Select(m => new { m.Id, m.StorageId, m.Path }).ToDictionaryAsync(m => m.Id, ct);
        var files = new BackupService.StoredFiles(db, connections);
        var waited = new Dictionary<long, TimeSpan>(); // for a storage that hangs: a minute in all, not with every file
        async Task<bool> IsThereAsync(long storageId, string path, long size)
        {
            if (waited.GetValueOrDefault(storageId) > TimeSpan.FromMinutes(1))
            {
                return false;
            }

            var began = System.Diagnostics.Stopwatch.GetTimestamp();
            var answer = await files.HasAsync(storageId, path, size, ct);
            if (answer is null)
            {
                waited[storageId] = waited.GetValueOrDefault(storageId) + System.Diagnostics.Stopwatch.GetElapsedTime(began);
            }

            return answer == true;
        }

        foreach (var item in items.Where(i => i.State == ImportItemState.Ready))
        {
            var there = item.DuplicateOfMediaId is { } photo
                ? photos.TryGetValue(photo, out var copy) && await IsThereAsync(copy.StorageId, copy.Path, item.Size)
                : item.DuplicateOfItemId is { } twin && imported.TryGetValue(twin, out var other)
                    && await IsThereAsync(other.TargetStorageId ?? storage.Id, other.TargetPath!, item.Size);
            if (!there)
            {
                continue;
            }

            try
            {
                await ImportFolders.TrashFileAsync(source, item.SourcePath, stamp, CancellationToken.None);
                item.State = ImportItemState.Skipped;
                left.Add(AlbumNames.ParentOf(item.SourcePath));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogInformation("The copy {Path} of a photo of the library stays: {Message}", item.SourcePath, StorageErrors.Message(ex));
            }
        }

        await db.SaveChangesAsync(CancellationToken.None);
        await BackupService.ImportedAsync(db, session, items, groups.ToDictionary(g => g.Id), CancellationToken.None);
        var top = ImportFolders.TopOf(storage, session.SourcePath ?? string.Empty);
        var lower = top?.ToLowerInvariant();
        return top is not null && await db.ImportFolders.AnyAsync(f => f.StorageId == storage.Id && f.Path.ToLower() == lower && f.DeviceId != null, ct)
            ? top
            : ImportFolders.PathOf(storage) ?? session.SourcePath ?? string.Empty;
    }

    /// <summary>
    /// Moves the folders below the source of the import that the files left and that hold nothing else now (only what a system leaves: <c>@eaDir</c>,
    /// <c>.DS_Store</c>, <c>Thumbs.db</c>) into the trash of the storage (<c>.matphoto-trash/&lt;date&gt;/&lt;path&gt;</c>), the deepest first, so their parents
    /// can follow. The source folder itself stays (an inbox is used again). Answers the folders moved. <paramref name="filling"/>: a phone may be sending a photo into
    /// one of them at this moment, and it would go into the trash with it – so what a system left goes there alone, and the storage removes the folder only when
    /// it is empty (one that cannot – WebDAV – keeps it).
    /// </summary>
    private async Task<List<string>> TrashEmptyFoldersAsync(IStorageProvider source, IEnumerable<string> left, string root, bool filling, CancellationToken ct)
    {
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in left)
        {
            for (var path = folder; path.Length > 0 && path != root && (root.Length == 0 || path.StartsWith(root + "/", StringComparison.Ordinal)); path = AlbumNames.ParentOf(path))
            {
                candidates.Add(path);
            }
        }

        var stamp = ImportFolders.Stamp();
        if (filling)
        {
            foreach (var folder in candidates.OrderByDescending(p => p.Count(c => c == '/')).ThenBy(p => p, StringComparer.Ordinal))
            {
                try
                {
                    var entries = await source.ListAsync(folder, ct);
                    if (entries.All(MediaFormats.IsLeftover))
                    {
                        foreach (var entry in entries)
                        {
                            var target = await ImportFolders.TrashTargetAsync(source, stamp, entry.Path, ct);
                            await StorageFolders.EnsureAsync(source, AlbumNames.ParentOf(target), ct);
                            await source.MoveAsync(entry.Path, target, overwrite: false, ct);
                        }

                        await source.RemoveEmptyFolderAsync(folder, ct);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogInformation("The empty folder {Folder} stays: {Message}", folder, StorageErrors.Message(ex));
                }
            }

            return [];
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
