using System.Collections.Concurrent;
using System.Threading.Channels;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>How far the scan of one storage is (in memory; the page Status of the administration shows it).</summary>
public sealed class ScanProgress
{
    public long StorageId { get; init; }

    public string StorageName { get; init; } = string.Empty;

    /// <summary>queued, listing, indexing, done, failed.</summary>
    public string Phase { get; set; } = "queued";

    public int Folders { get; set; }

    public int Files { get; set; }

    public int ToIndex { get; set; }

    public int Indexed;

    public int Failed;

    public int Added;

    public int Removed { get; set; }

    public string? Current { get; set; }

    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;

    public DateTime? FinishedUtc { get; set; }

    public string? Result { get; set; }

    public bool Running => Phase is "listing" or "indexing";
}

/// <summary>
/// Keeps the library in step with its storages ("sync"): every library storage is scanned when its interval has passed (and whenever somebody asks). A scan lists the
/// folders (without the NAS's own), adds new files at once (so a restart goes on where it stopped), then reads every new or changed file (<see cref="MediaIndexer"/>,
/// newest first, three at a time). A file that moved inside the storage is found by its content and keeps its record (favourites and lists stay). Files that are gone
/// are removed from the library, folders that are gone lose their album. Live Photos (a photo and a short video of the same name) become one item.
/// </summary>
public sealed class LibraryScanner(IServiceScopeFactory scopes, StorageConnections connections, MediaIndexer indexer, ILogger<LibraryScanner> log, VideoWorker? video = null)
    : BackgroundService
{
    private const int Parallelism = 3;

    /// <summary>How long after the app started the scanner looks for the first time (the tests do not wait for it).</summary>
    internal TimeSpan FirstLook { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>A video of a Live Photo is at most this long.</summary>
    internal const int LiveVideoMs = 5000;

    /// <summary>
    /// A library whose sidecars wait to be read again is scanned once more so long after a scan of it that failed or left some unread: 5, 15, 60 minutes, then
    /// every hour (and only when it is not known to be unreachable) – at most <see cref="MaxRereadTries"/> scans in all.
    /// </summary>
    private static readonly TimeSpan[] RereadRetry = [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(60)];

    /// <summary>
    /// After so many scans that failed or left sidecars unread, the re-read of a library ends for this run of the app: it is left to its interval, a scan somebody
    /// starts and the next start. A sidecar that cannot be read is counted by each scan and counts as read after <see cref="MarkService.MaxSidecarFailures"/>
    /// (that ends the re-read before this), so only a scan that fails every time (a folder whose listing always fails, an answer that never comes) gets here.
    /// </summary>
    internal const int MaxRereadTries = 5;

    private readonly Channel<long> _requests = Channel.CreateUnbounded<long>();
    private readonly ConcurrentDictionary<long, ScanProgress> _progress = new();
    private readonly ConcurrentDictionary<long, byte> _queued = new();

    /// <summary>The new files an import put into a library, by its storage: its next scan reads them first.</summary>
    private readonly ConcurrentDictionary<long, ConcurrentDictionary<string, byte>> _arrived = new();

    /// <summary>
    /// The libraries with a sidecar an older reader read, found at the start (<see cref="MarkService.OutdatedAsync"/>), with the number of their scans since that
    /// failed or left some unread: each stays until none is left in it (<see cref="MarkService.HasOutdatedAsync"/>), or <see cref="MaxRereadTries"/> scans did not
    /// get there.
    /// </summary>
    private readonly ConcurrentDictionary<long, int> _reread = new();

    /// <summary>When the backups of the devices in a library were last looked at (<see cref="BackupService.CheckAsync"/>), in this run of the app.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, DateTime> _backupChecks = new();

    /// <summary>The next scan looks at the backups again (the tests: a day later).</summary>
    internal void ForgetBackupChecks() => _backupChecks.Clear();

    /// <summary>After a scan that went well, at most once a day: whether the files the devices rely on are there. A look that fails proves nothing; the next scan tries again.</summary>
    private async Task CheckBackupsAsync(AppDbContext db, Storage storage, CancellationToken ct)
    {
        if (_backupChecks.TryGetValue(storage.Id, out var last) && last + BackupService.CheckEvery > DateTime.UtcNow)
        {
            return;
        }

        try
        {
            var gone = await BackupService.CheckAsync(db, connections, storage, ct);
            _backupChecks[storage.Id] = DateTime.UtcNow;
            if (gone > 0)
            {
                log.LogWarning("{Count} files of the backups of devices are gone from {Storage}: the devices send them again.", gone, storage.Name);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogInformation("The backups in {Storage} could not be checked: {Message}", storage.Name, StorageErrors.Message(ex));
        }
    }

    /// <summary>The scans of this run of the app (running, queued, finished).</summary>
    public IReadOnlyList<ScanProgress> Progress => _progress.Values.OrderByDescending(p => p.Running).ThenByDescending(p => p.StartedUtc).ToList();

    public ScanProgress? ProgressOf(long storageId) => _progress.GetValueOrDefault(storageId);

    /// <summary>Asks for a scan of a storage soon (a second request while it waits changes nothing).</summary>
    public void Request(long storageId)
    {
        if (_queued.TryAdd(storageId, 0))
        {
            if (!_progress.TryGetValue(storageId, out var current) || !current.Running)
            {
                _progress[storageId] = new ScanProgress { StorageId = storageId, StorageName = current?.StorageName ?? string.Empty };
            }

            _requests.Writer.TryWrite(storageId);
        }
    }

    /// <summary>
    /// Asks for a scan of a storage that got new files (<paramref name="arrived"/>, their paths): it reads these before it lists the whole library, which takes its
    /// time on a large NAS – the person looks at the albums now. Only of files no record knows: one moved inside the library is found by the listing of all.
    /// </summary>
    public void Request(long storageId, IEnumerable<string> arrived)
    {
        var paths = _arrived.GetOrAdd(storageId, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        foreach (var path in arrived)
        {
            paths.TryAdd(path, 0);
        }

        Request(storageId);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstLook, stoppingToken);
            var start = true;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    foreach (var id in await DueAsync(start, stoppingToken))
                    {
                        Request(id);
                    }

                    start = false;
                }
                catch (Exception ex) when (!ex.IsEndOf(stoppingToken))
                {
                    // the database is away for a moment: what leaves this loop ends the whole server
                    log.LogWarning(ex, "The libraries due for a scan could not be looked up for a moment; it tries again.");
                }

                // wait for a request, at most a minute (then look at the intervals again)
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                wait.CancelAfter(TimeSpan.FromMinutes(1));
                try
                {
                    await _requests.Reader.WaitToReadAsync(wait.Token);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    continue;
                }

                while (_requests.Reader.TryRead(out var storageId))
                {
                    _queued.TryRemove(storageId, out _);
                    try
                    {
                        await ScanAsync(storageId, stoppingToken);
                    }
                    catch (Exception ex) when (!ex.IsEndOf(stoppingToken))
                    {
                        log.LogWarning(ex, "The scan of storage {Storage} failed.", storageId);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the app stops
        }
    }

    /// <summary>
    /// The library storages whose interval has passed or that have pictures to make, and those with a sidecar an older reader read, whatever their interval says:
    /// the update reads them again at once, not only at the next scan (which a storage scanned by hand never has), so the apps get the development the files
    /// have. <paramref name="atStart"/> (the first look after the app started) finds them (<see cref="MarkService.OutdatedAsync"/>); each stays due until no such
    /// sidecar is left in it – after a scan that failed (the NAS not mounted yet, gone during the scan) or could not read them all (a lock of another program),
    /// it is tried again <see cref="RereadWait"/> later, when the storage is not known to be unreachable (<see cref="StorageMonitor"/>), at most
    /// <see cref="MaxRereadTries"/> times.
    /// </summary>
    internal async Task<List<long>> DueAsync(bool atStart, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var storages = await db.Storages.AsNoTracking().Where(s => s.IsActive && s.IsLibrary).Select(s => new { s.Id, s.ScanIntervalMinutes, s.LastScanDate }).ToListAsync(ct);
        var pending = await db.Media.Where(m => m.ThumbState == ThumbState.Pending).Select(m => m.StorageId).Distinct().ToListAsync(ct);
        if (atStart)
        {
            foreach (var id in await MarkService.OutdatedAsync(db, ct))
            {
                _reread.TryAdd(id, 0);
            }
        }

        bool Reread(long id, DateTime? lastScan) => _reread.TryGetValue(id, out var tries) && (lastScan is null || lastScan.Value + RereadWait(tries) <= now)
            && connections.StatusOf(id) is not { Reachable: false };

        return storages
            .Where(s => s.LastScanDate is null || (s.ScanIntervalMinutes > 0 && s.LastScanDate.Value.AddMinutes(s.ScanIntervalMinutes) <= now) || pending.Contains(s.Id)
                || Reread(s.Id, s.LastScanDate))
            .Select(s => s.Id)
            .ToList();
    }

    /// <summary>How long the re-read of a library waits after its last scan: at once before the first, then 5, 15, 60 minutes and every hour after that.</summary>
    internal static TimeSpan RereadWait(int tries) => tries <= 0 ? TimeSpan.Zero : RereadRetry[Math.Min(tries, RereadRetry.Length) - 1];

    /// <summary>The scans since the start of a library whose sidecars wait to be read again that failed or left some unread (null: none wait).</summary>
    internal int? RereadTries(long storageId) => _reread.TryGetValue(storageId, out var tries) ? tries : null;

    /// <summary>Scans one storage now (the background calls it; the tests too).</summary>
    public async Task<ScanProgress> ScanAsync(long storageId, CancellationToken ct)
    {
        Storage? storage;
        using (var scope = scopes.CreateScope())
        {
            storage = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Storages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == storageId, ct);
        }

        var progress = new ScanProgress { StorageId = storageId, StorageName = storage?.Name ?? string.Empty, Phase = "listing" };
        _progress[storageId] = progress;
        if (storage is null || !storage.IsActive || !storage.IsLibrary)
        {
            progress.Phase = "done";
            progress.FinishedUtc = DateTime.UtcNow;
            return progress;
        }

        try
        {
            if (_arrived.TryRemove(storageId, out var arrived) && !arrived.IsEmpty)
            {
                await RunAsync(storage, progress, ct, arrived.Keys.ToHashSet(StringComparer.Ordinal));
                progress.Phase = "listing";
            }

            await RunAsync(storage, progress, ct);
            progress.Phase = "done";
            progress.Result = Text.T("Scan.Result", progress.Files, progress.Added, progress.Removed, progress.Indexed, progress.Failed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            progress.Phase = "failed";
            progress.Result = StorageErrors.Message(ex);
            log.LogWarning("The scan of {Storage} failed: {Message}", storage.Name, progress.Result);
        }

        progress.FinishedUtc = DateTime.UtcNow;

        // the videos it found are prepared for the browser in the background
        video?.Wake();
        progress.Current = null;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Storages.Where(s => s.Id == storageId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.LastScanDate, DateTime.UtcNow)
                .SetProperty(s => s.LastScanResult, progress.Result), ct);
            if (progress.Added > 0 || progress.Removed > 0 || progress.Phase == "failed")
            {
                ActivityLog.Add(db, null, "scan", storage.Name, progress.Result, storageId: storageId);
                await db.SaveChangesAsync(ct);
            }

            // the re-read after an update: done once no sidecar an older reader read is left (also by a scan somebody asked for), else tried again later – a few
            // times: a sidecar that cannot be read counts as read after a few scans (MarkService.MaxSidecarFailures), a scan that always fails ends it too
            if (_reread.ContainsKey(storageId))
            {
                if (!await MarkService.HasOutdatedAsync(db, storageId, ct))
                {
                    _reread.TryRemove(storageId, out _);
                }
                else if (_reread.AddOrUpdate(storageId, 1, (_, tries) => tries + 1) >= MaxRereadTries)
                {
                    _reread.TryRemove(storageId, out _);
                    log.LogInformation("The sidecars of {Storage} were not all read again after {Tries} scans: they wait for its next scan.", storage.Name, MaxRereadTries);
                }
            }

            if (progress.Phase == "done")
            {
                await CheckBackupsAsync(db, storage, ct);
            }
        }

        return progress;
    }

    /// <summary>One scan of the library – or, with <paramref name="only"/>, of these files alone: their folders are listed, nothing else is looked at or taken for gone.</summary>
    private async Task RunAsync(Storage storage, ScanProgress progress, CancellationToken ct, IReadOnlySet<string>? only = null)
    {
        var provider = connections.Create(storage);
        await provider.CheckAsync(ct);
        connections.Seen(storage.Id, true);
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // what MatPhoto itself changes while the scan lists and reads (an album moved, photos trashed) is left out of this scan (LibraryChanges)
        using var watch = LibraryChanges.Watch(db, storage.Id);

        // ---- 1. list every folder ------------------------------------------------------------------------------------------------
        var excluded = MediaFormats.ParseExcluded(storage.ExcludeFolders);

        // the import folder of the library is never scanned: what lies there waits to be sorted (ImportFolders)
        var inbox = ImportFolders.PathOf(storage);
        var files = new Dictionary<string, StorageEntry>(StringComparer.Ordinal);
        var sidecars = new Dictionary<string, StorageEntry>(StringComparer.Ordinal);
        var folders = new HashSet<string>(StringComparer.Ordinal) { string.Empty };
        var open = new Stack<string>();
        foreach (var first in only?.Select(AlbumNames.ParentOf).Distinct(StringComparer.Ordinal) ?? [string.Empty])
        {
            open.Push(first);
        }

        while (open.TryPop(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            progress.Current = folder;
            IReadOnlyList<StorageEntry> entries;
            try
            {
                entries = await provider.ListAsync(folder, ct);
            }
            catch (StorageException ex) when (folder.Length > 0 && ex.Code is StorageError.AccessDenied or StorageError.NotFound)
            {
                continue; // a folder without the right to read it is left out, the rest is scanned (a lock of another program passes: the scan fails instead)
            }

            if (!storage.IsReadOnly)
            {
                await ImportFolders.RemovePartsAsync(provider, entries, ct);
            }

            foreach (var entry in entries)
            {
                if (entry.IsFolder)
                {
                    if (only is null && MediaFormats.IsScanned(entry.Name, excluded) && (inbox is null || !string.Equals(entry.Path, inbox, StringComparison.OrdinalIgnoreCase)))
                    {
                        folders.Add(entry.Path);
                        open.Push(entry.Path);
                    }
                }
                else if (MediaFormats.IsMedia(entry.Name))
                {
                    if (only is null || only.Contains(entry.Path))
                    {
                        files[entry.Path] = entry;
                    }
                }
                else if (XmpSidecar.IsSidecar(entry.Name))
                {
                    sidecars[entry.Path] = entry;
                }
            }

            progress.Folders = folders.Count;
            progress.Files = files.Count;
        }

        // ---- 2. and 3. the listing against the records, while no change of MatPhoto runs -----------------------------------------
        // a place a change touched while the scan listed is left as the records say: the listing may show it before the change (an album moved meanwhile would
        // look gone with every photo in it); the next scan sees it as it is
        using var comparison = await watch.CompareAsync(ct);
        var covered = new Dictionary<string, StorageEntry>(StringComparer.Ordinal);
        if (comparison.Any)
        {
            foreach (var path in files.Keys.Where(comparison.Covers).ToList())
            {
                covered[path] = files[path];
                files.Remove(path);
            }

            foreach (var path in sidecars.Keys.Where(comparison.Covers).ToList())
            {
                sidecars.Remove(path);
            }
        }

        // ---- 2. the albums: every folder with photos, and those known that still exist ----------------------------------------
        var albums = await db.Albums.Where(a => a.StorageId == storage.Id).ToListAsync(ct);
        var albumByPath = albums.ToDictionary(a => a.Path, StringComparer.Ordinal);
        foreach (var folder in files.Keys.Select(AlbumNames.ParentOf).Distinct(StringComparer.Ordinal))
        {
            if (!albumByPath.ContainsKey(folder))
            {
                var name = folder.Length == 0 ? storage.Name : AlbumNames.FolderName(folder);
                var (date, title) = AlbumNames.Parse(name);
                var album = new Album { StorageId = storage.Id, Path = folder, Name = name, Title = title, AlbumDate = date };
                db.Albums.Add(album);
                albumByPath[folder] = album;
            }
        }

        // an album made or brought back meanwhile (an upload, a photo moved or put back into a new folder) keeps its record, the files beside it are this scan's
        foreach (var gone in albums.Where(a => only is null && !folders.Contains(a.Path) && !comparison.CoversAlbum(a.Path)))
        {
            gone.UpdateState = SoftEntity.Deleted;
            gone.TrashedInId = null; // no trash took it: no move of an album takes it along
        }

        await db.SaveChangesAsync(ct);

        // ---- 3. what is new, changed, gone ----------------------------------------------------------------------------------------
        var known = await db.Media.AsNoTracking().Where(m => m.StorageId == storage.Id)
            .Select(m => new Known(m.Id, m.Path, m.Size, m.FileModified, m.ContentHash, m.ThumbState)).ToListAsync(ct);
        var knownByPath = known.ToDictionary(k => k.Path, StringComparer.Ordinal);
        var missing = known.Where(k => only is null && !files.ContainsKey(k.Path) && !comparison.Covers(k.Path)).ToList();
        var missingSizes = missing.Select(m => m.Size).ToHashSet();

        // a file moved outside MatPhoto (the NAS, since the last scan) is matched by its content with the record it leaves – unless a change touched its old or
        // its new place while the scan listed: then one of the two is left out above, and the other must wait for the next scan too, which sees both as they are.
        // Its new place touched (the album it lies in moved, renamed or trashed, or a photo MatPhoto moved, uploaded or put back there under its name): the file
        // is left out, so the records that look gone and have the size of such a file no record knows are not deleted now (deleted, the photo would come back as
        // a new record without its favourites, lists and people). A photo MatPhoto put into its folder beside it leaves it to this scan, which matches the two.
        var leftSizes = covered.Values.Where(e => !knownByPath.ContainsKey(e.Path)).Select(e => e.Size).ToHashSet();
        var spared = missing.Where(k => leftSizes.Contains(k.Size)).Select(k => k.Id).ToHashSet();

        // its old place touched (its album moved or renamed, a photo moved there under its name): the record is left out, so a file of its size that no record knows is read
        // first and is not made a second record of that photo when its content is that record's
        var away = known.Where(k => comparison.Covers(k.Path) && !covered.ContainsKey(k.Path)).ToList();
        var awaySizes = away.Select(k => k.Size).ToHashSet();
        var awayFacts = away.Select(k => (k.ContentHash, k.Size)).ToHashSet();
        var candidates = new List<StorageEntry>();
        var fresh = new List<Media>();

        // new files read before the library is listed: one of the size of a photo that is known may be that photo, moved here by hand or out of another folder of
        // the library. The listing of all finds its record; a second one made now would leave the favourites, lists and people with the one that goes
        HashSet<long> sizes = only is null ? [] : known.Select(k => k.Size).ToHashSet();
        foreach (var (path, entry) in files)
        {
            if (knownByPath.ContainsKey(path) || sizes.Contains(entry.Size))
            {
                continue;
            }

            if (missingSizes.Contains(entry.Size) || awaySizes.Contains(entry.Size))
            {
                candidates.Add(entry); // perhaps a file that moved: read it first and compare
                continue;
            }

            var format = MediaFormats.Of(entry.Name)!;
            fresh.Add(new Media
            {
                StorageId = storage.Id,
                AlbumId = albumByPath[AlbumNames.ParentOf(path)].Id,
                Path = path,
                FileName = entry.Name,
                Type = format.Type,
                MimeType = format.MimeType,
                Size = entry.Size,
                FileModified = DateTime.SpecifyKind(entry.Modified, DateTimeKind.Utc),
                SortDate = MetadataReader.ToLocal(entry.Modified),
                ThumbState = ThumbState.Pending,
            });
        }

        // the changes go on; each record written from here – the new ones a part at a time, then each one the reading writes – is written while the storage is
        // held, and not for a file a change touched from now on (an album moved meanwhile: its photo at the old path would become a second record there, of a
        // file that is not there)
        watch.Advance();
        comparison.Dispose();
        progress.Added += await AddAsync(db, watch, fresh, ct);

        // ---- 4. read what is new or changed (newest first) -------------------------------------------------------------------------
        var changed = known.Where(k => files.TryGetValue(k.Path, out var e) && (e.Size != k.Size || Math.Abs((e.Modified - k.FileModified).TotalSeconds) > 2)).Select(k => k.Path);
        var pending = await db.Media.AsNoTracking().Where(m => m.StorageId == storage.Id && m.ThumbState == ThumbState.Pending).OrderByDescending(m => m.SortDate).Select(m => m.Path).ToListAsync(ct);
        var work = pending.Concat(changed).Distinct(StringComparer.Ordinal).Where(files.ContainsKey).Select(p => files[p]).Concat(candidates).ToList();
        progress.ToIndex = work.Count;
        progress.Phase = "indexing";
        var moved = new ConcurrentDictionary<long, Known>(missing.ToDictionary(m => m.Id));
        var dates = albumByPath.Values.ToDictionary(a => a.Path, a => a.AlbumDate, StringComparer.Ordinal);
        var ids = albumByPath.Values.ToDictionary(a => a.Path, a => a.Id, StringComparer.Ordinal);
        var moving = candidates.Select(c => c.Path).ToHashSet(StringComparer.Ordinal);

        await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = ct }, async (entry, token) =>
        {
            progress.Current = entry.Path;
            var folder = AlbumNames.ParentOf(entry.Path);
            var candidate = moving.Contains(entry.Path);
            try
            {
                var facts = await indexer.IndexAsync(provider, entry.Path, entry.Size, entry.Modified, dates.GetValueOrDefault(folder), token);
                await SaveAsync(storage.Id, ids[folder], entry, facts, candidate, moved, awayFacts, watch, progress, token);
                Interlocked.Increment(ref progress.Indexed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                Interlocked.Increment(ref progress.Failed);
                log.LogInformation("{Path} of {Storage} could not be read: {Message}", entry.Path, storage.Name, ex.Message);
                if (candidate)
                {
                    // a file that may have moved here, gone or changed under a change of MatPhoto while it was read (its album moved on): which of the records that
                    // look gone it is cannot be told now, so those of its size wait for the next scan, which reads it where it is
                    using var held = await watch.CompareAsync(token);
                    if (held.Covers(entry.Path))
                    {
                        foreach (var k in moved.Values.Where(k => k.Size == entry.Size).ToList())
                        {
                            moved.TryRemove(k.Id, out _);
                        }
                    }
                }

                await MarkFailedAsync(storage.Id, entry.Path, StorageErrors.Message(ex), token);
            }
        });

        // ---- 5. what is gone, the Live Photos, the numbers of the albums -------------------------------------------------------------
        var vanished = moved.Keys.Where(id => !spared.Contains(id)).ToList();
        foreach (var chunk in vanished.Chunk(500))
        {
            await db.Media.Where(m => chunk.Contains(m.Id)).ExecuteUpdateAsync(u => u.SetProperty(m => m.UpdateState, SoftEntity.Deleted).SetProperty(m => m.UpdateDate, DateTime.UtcNow), ct);
        }

        progress.Removed = vanished.Count;
        progress.Current = null;
        await PairLivePhotosAsync(db, storage.Id, ct);
        await RecountAlbumsAsync(db, storage.Id, ct);
        await BackupService.FavoritesAsync(db, storage.Id, ct);

        // ---- 6. the marks and the development of the sidecars that are new, changed or gone (ThixPhoto, Lightroom, another MatPhoto) --------------------------------
        // only of the photos listed where their records say: one MatPhoto moved meanwhile has its sidecar beside it, not where the listing saw it
        db.ChangeTracker.Clear();
        await MarkService.SyncAsync(db, provider, storage.Id, sidecars, ct, files);
    }

    private sealed record Known(long Id, string Path, long Size, DateTime FileModified, string ContentHash, ThumbState ThumbState);

    /// <summary>
    /// Writes the records of the new files a part at a time, each part while the storage is held, and none of a file a change touched since the comparison
    /// (<see cref="LibraryChanges.Watcher.Advance"/>: an album moved or trashed meanwhile, its file is not where the listing saw it; the next scan finds it where
    /// it is – an upload into its album touched only its own file). A first scan of a large NAS writes hundreds of thousands: another change waits for one part,
    /// never for all of them (an upload of an app would give up meanwhile). Answers how many it wrote.
    /// </summary>
    private static async Task<int> AddAsync(AppDbContext db, LibraryChanges.Watcher watch, IReadOnlyList<Media> fresh, CancellationToken ct)
    {
        var added = 0;
        foreach (var chunk in fresh.Chunk(500))
        {
            using var held = await watch.CompareAsync(ct);
            var still = held.Any ? chunk.Where(m => !held.Covers(m.Path)).ToArray() : chunk;
            db.Media.AddRange(still);
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            added += still.Length;
        }

        return added;
    }

    /// <summary>
    /// Writes the facts of one file: into its record, into the record of a file that moved here (a <paramref name="candidate"/>: no record has its path), or as
    /// a new record – while the storage is held, and not at all when a change of MatPhoto touched the file since the comparison (<paramref name="watch"/>,
    /// <see cref="LibraryChanges.Watcher.Advance"/>): it moved, was trashed or put back while it was read, itself or with the album it lies in, and the next scan
    /// reads it where it is. A photo MatPhoto moved, uploaded or put back into its folder meanwhile touches only its own file and the album's record
    /// (<see cref="LibraryChanges.Change.TouchAlbum"/>): the files of the NAS beside it are written as read – a first scan reads for days, and one upload must
    /// not leave out every photo of an album. The record of a file that moved here outside MatPhoto then waits for that scan too: it stays out of <paramref name="moved"/>, which
    /// the scan deletes at its end – deleted, the file would come back as a new record, without its favourites, lists and people. A candidate with the content
    /// of a record the comparison left out (<paramref name="away"/>: a change touched its place while the scan listed) is no new photo either: it is that
    /// record's file, moved outside MatPhoto, and waits for the next scan, which finds the record gone from its place and moves it here.
    /// </summary>
    private async Task SaveAsync(long storageId, long albumId, StorageEntry entry, MediaFacts facts, bool candidate, ConcurrentDictionary<long, Known> moved,
        IReadOnlySet<(string ContentHash, long Size)> away, LibraryChanges.Watcher watch, ScanProgress progress, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var held = await watch.CompareAsync(ct);
        Known? Origin() => moved.Values.FirstOrDefault(k => k.ContentHash == facts.ContentHash && k.Size == facts.Size);
        if (held.Covers(entry.Path))
        {
            if (candidate && Origin() is { } waiting)
            {
                moved.TryRemove(waiting.Id, out _);
            }

            return;
        }

        var media = await db.Media.FirstOrDefaultAsync(m => m.StorageId == storageId && m.Path == entry.Path, ct);
        if (media is null)
        {
            var origin = Origin();
            if (origin is not null && moved.TryRemove(origin.Id, out _))
            {
                media = await db.Media.FirstOrDefaultAsync(m => m.Id == origin.Id, ct);
            }
            else if (candidate && away.Contains((facts.ContentHash, facts.Size)))
            {
                return;
            }

            if (media is null)
            {
                media = db.Media.Add(new Media { StorageId = storageId }).Entity;
                Interlocked.Increment(ref progress.Added);
            }
        }

        media.AlbumId = albumId;
        media.Path = entry.Path;
        media.FileName = entry.Name;
        await TakeDeviceDateAsync(db, storageId, entry.Path, facts, ct);
        facts.ApplyTo(media);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// A file without a date of its own that a phone backed up (saved by a messenger) was taken when the phone said: its backup knows it by where the import put
    /// it, or – moved since – by its content.
    /// </summary>
    private static async Task TakeDeviceDateAsync(AppDbContext db, long storageId, string path, MediaFacts facts, CancellationToken ct)
    {
        if (facts.DateSource is DateSource.Exif or DateSource.FileName || facts.ContentHash.Length == 0)
        {
            return;
        }

        if (await db.BackupItems.Where(b => b.StorageId == storageId && b.ContentHash == facts.ContentHash && b.Size == facts.Size && b.TakenDate != null
                && (b.State == BackupState.Imported || b.State == BackupState.There))
            .OrderByDescending(b => b.Path == path).ThenBy(b => b.TakenDate).Select(b => b.TakenDate).FirstOrDefaultAsync(ct) is { } taken)
        {
            facts.TakenDate = MetadataReader.ToLocal(taken);
            facts.DateSource = DateSource.Device;
        }
    }

    private async Task MarkFailedAsync(long storageId, string path, string message, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var error = message.Length > 500 ? message[..500] : message;
        await db.Media.Where(m => m.StorageId == storageId && m.Path == path && m.ThumbState == ThumbState.Pending)
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.ThumbState, ThumbState.Failed).SetProperty(m => m.ThumbError, error), ct);
    }

    /// <summary>A photo and a video of at most five seconds with the same name in the same folder (<c>IMG_0001.HEIC</c> + <c>IMG_0001.MOV</c>) are a Live Photo.</summary>
    internal static async Task PairLivePhotosAsync(AppDbContext db, long storageId, CancellationToken ct)
    {
        var rows = await db.Media.Where(m => m.StorageId == storageId)
            .Select(m => new { m.Id, m.Path, m.Type, m.DurationMs, m.Traits, m.LiveVideoId }).ToListAsync(ct);
        var pairs = rows
            .GroupBy(r => Path.ChangeExtension(r.Path, null), StringComparer.OrdinalIgnoreCase)
            .Select(g => (Photo: g.FirstOrDefault(r => r.Type == MediaType.Photo), Video: g.FirstOrDefault(r => r.Type == MediaType.Video && r.DurationMs is null or <= LiveVideoMs)))
            .Where(p => p.Photo is not null && p.Video is not null)
            .ToDictionary(p => p.Photo!.Id, p => p.Video!.Id);
        var videos = pairs.Values.ToHashSet();
        foreach (var r in rows)
        {
            var traits = r.Traits & ~(MediaTraits.LivePhoto | MediaTraits.LiveVideo);
            long? live = null;
            if (pairs.TryGetValue(r.Id, out var video))
            {
                traits |= MediaTraits.LivePhoto;
                live = video;
            }
            else if (videos.Contains(r.Id))
            {
                traits |= MediaTraits.LiveVideo;
            }

            if (traits != r.Traits || live != r.LiveVideoId)
            {
                await db.Media.Where(m => m.Id == r.Id).ExecuteUpdateAsync(u => u.SetProperty(m => m.Traits, traits).SetProperty(m => m.LiveVideoId, live), ct);
            }
        }
    }

    /// <summary>
    /// The numbers of every album of a storage: how many photos, how many bytes, from when to when (the video part of a Live Photo does not count). Only the
    /// numbers are written, and only where they changed: it runs while other changes of the library go on (a scan reads, a batch lets go of the storage), and an
    /// album moved or trashed meanwhile keeps what that change wrote – its path, its state, and the moment of its trash, by which a photo put back finds it.
    /// </summary>
    internal static async Task RecountAlbumsAsync(AppDbContext db, long storageId, CancellationToken ct)
    {
        var stats = await db.Media.Where(m => m.StorageId == storageId && (m.Traits & MediaTraits.LiveVideo) == 0)
            .GroupBy(m => m.AlbumId)
            .Select(g => new { AlbumId = g.Key, Count = g.Count(), Bytes = g.Sum(m => m.Size), Start = g.Min(m => m.SortDate), End = g.Max(m => m.SortDate) })
            .ToDictionaryAsync(x => x.AlbumId, ct);
        var albums = await db.Albums.AsNoTracking().Where(a => a.StorageId == storageId)
            .Select(a => new { a.Id, a.MediaCount, a.Bytes, a.StartDate, a.EndDate }).ToListAsync(ct);
        foreach (var album in albums)
        {
            var (count, bytes, start, end) = stats.TryGetValue(album.Id, out var s) ? (s.Count, s.Bytes, (DateTime?)s.Start, (DateTime?)s.End) : (0, 0L, null, null);
            if ((count, bytes, start, end) != (album.MediaCount, album.Bytes, album.StartDate, album.EndDate))
            {
                await db.Albums.Where(a => a.Id == album.Id).ExecuteUpdateAsync(u => u
                    .SetProperty(a => a.MediaCount, count).SetProperty(a => a.Bytes, bytes).SetProperty(a => a.StartDate, start).SetProperty(a => a.EndDate, end), ct);
            }
        }

        // the albums this context holds (the caller's) say the new numbers too, as written
        foreach (var entry in db.ChangeTracker.Entries<Album>().Where(e => e.State == EntityState.Unchanged && e.Entity.StorageId == storageId).ToList())
        {
            var (count, bytes, start, end) = stats.TryGetValue(entry.Entity.Id, out var s) ? (s.Count, s.Bytes, (DateTime?)s.Start, (DateTime?)s.End) : (0, 0L, null, null);
            Written(entry.Property(a => a.MediaCount), count);
            Written(entry.Property(a => a.Bytes), bytes);
            Written(entry.Property(a => a.StartDate), start);
            Written(entry.Property(a => a.EndDate), end);
        }

        static void Written<T>(Microsoft.EntityFrameworkCore.ChangeTracking.PropertyEntry<Album, T> property, T value)
        {
            property.CurrentValue = value;
            property.OriginalValue = value;
            property.IsModified = false;
        }
    }
}
