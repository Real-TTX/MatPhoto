using System.Collections.Concurrent;
using System.Globalization;
using MatPhoto.Data;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>
/// How far the rendition of a video is: <c>queued</c> (<see cref="Queue"/> videos before it; 0 = in the background lane, no place to tell), <c>copy</c> (fetched from
/// the storage), <c>convert</c>, or <c>unavailable</c> (the storage or the data volume failed a moment ago: tried again in <see cref="RetryAfter"/> seconds).
/// </summary>
public sealed record VideoProgress(string Phase, int Percent, int Queue, int RetryAfter = 0);

/// <summary>A moment that passes (no room in the data volume for a conversion): the video waits, it does not fail.</summary>
public sealed class VideoWaitException(string message) : Exception(message);

/// <summary>
/// Makes the renditions of the videos (<see cref="VideoPlayback"/>) and probes the videos of before (<see cref="PlayMode.Unknown"/>), in two lanes with one ffmpeg
/// each: the <b>interactive</b> lane for a video somebody plays now (all threads), the <b>background</b> lane (two threads, below normal priority) for a video of
/// more than ten minutes somebody plays – so it never holds the others up –, then the videos of before, probed only, until none is left, then the newest videos
/// that wait for a rendition: those no browser plays, or all (<see cref="LibraryOptions.VideoPrepare"/>), never more than the cache holds (the background never
/// takes a rendition out to make room for another, and never makes one again that was taken out: <see cref="PlayState.Evicted"/>). A file is made once however
/// many ask for it (by its key, <see cref="VideoCache.KeyOf(Media)"/>); a person or a link has at most two jobs waiting. A remote video is probed from a copy of
/// its start and end and copied whole only to be converted. What passes – a storage that does not answer (then every video of that storage waits), no room in the
/// data volume, any other error that is not ffmpeg's – is tried again 5, 15, 60 minutes later, also when somebody plays it meanwhile; only ffmpeg failing (or
/// running out of its time) marks the video failed, until its file changes or an administrator retries it. Progress lives in memory.
/// </summary>
public sealed class VideoWorker(IServiceScopeFactory scopes, VideoTools tools, VideoCache cache, StorageConnections connections, LibrarySettings settings,
    ILogger<VideoWorker> log) : BackgroundService
{
    /// <summary>A video longer than this is converted in the background lane, also when somebody plays it.</summary>
    public const int LongMs = 10 * 60 * 1000;

    /// <summary>The jobs a person or a shared link may have waiting at once.</summary>
    public const int PerOrigin = 2;

    /// <summary>The origin of the jobs the background lane takes itself (everything else is somebody who plays the video).</summary>
    public const string Background = "background";

    private const long Gb = 1024L * 1024 * 1024;

    /// <summary>The candidates the background lane reads at once (it reads on past those that wait).</summary>
    private const int Page = 200;

    private static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(60)];

    private readonly Lock _lock = new();
    private readonly LinkedList<Job> _interactive = new();
    private readonly LinkedList<Job> _long = new();
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (int Tries, DateTime Until)> _retry = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, (int Tries, DateTime Until)> _storageRetry = new();
    private readonly ConcurrentDictionary<string, (string Error, int Tries, DateTime Until)> _renderFailed = new(StringComparer.Ordinal);

    /// <summary>The strips the background lane leaves (no rendition in the data volume, no local file: they come with a conversion), until the next start.</summary>
    private readonly ConcurrentDictionary<string, byte> _stripLater = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _signal = new(0);
    private readonly SemaphoreSlim _wake = new(0);
    private Job? _running;

    /// <summary>The room of the data volume the running jobs may still take (their copies and renditions).</summary>
    private long _tempReserved;

    private sealed class Job(long mediaId, long storageId, string key, bool forced, string origin)
    {
        public long MediaId { get; } = mediaId;

        public long StorageId { get; } = storageId;

        public string Key { get; } = key;

        /// <summary>A rendition although the original should play (a browser could not play a <see cref="PlayMode.Browser"/> video).</summary>
        public bool Forced { get; } = forced;

        public string Origin { get; } = origin;

        /// <summary>False: only probed (a video of before, by the background lane).</summary>
        public bool Convert { get; init; } = true;

        /// <summary>Waits in the background lane (a long video somebody plays).</summary>
        public bool Long { get; init; }

        /// <summary>What the job makes: the rendition that plays, the edited render, the pictures of the timeline.</summary>
        public CacheKind Kind { get; init; } = CacheKind.Play;

        public bool Running { get; set; }

        public string Phase { get; set; } = "queued";

        public int Percent { get; set; }
    }

    /// <summary>Looks for work in the background at once (a scan or an import found videos, the administration changed something).</summary>
    public void Wake()
    {
        if (_wake.CurrentCount == 0)
        {
            _wake.Release();
        }
    }

    /// <summary>Forgets every wait after a failure (the administration retries the failed ones: the storage may be back).</summary>
    public void ForgetWaits()
    {
        _retry.Clear();
        _renderFailed.Clear();
        _storageRetry.Clear();
        Wake();
    }

    /// <summary>
    /// A video somebody plays now: its rendition is made at once (a long one in the background lane). <paramref name="forced"/>: also for a video whose original
    /// should play. Answers how far it is – <c>unavailable</c> while its storage or its file failed a moment ago (asking again does not hurry it).
    /// </summary>
    public VideoProgress Request(Media media, bool forced, string origin) => Enqueue(media, VideoCache.KeyOf(media), CacheKind.Play, forced, origin);

    /// <summary>
    /// The edited render of a video somebody downloads (or a link plays, trimmed or muted): made at once (a long one in the background lane), as the play is.
    /// </summary>
    public VideoProgress RequestRender(Media media, string origin) => Enqueue(media, VideoPlayback.RenderKeyOf(media), CacheKind.Render, forced: false, origin);

    /// <summary>
    /// Why the render of the edit a video has now failed (ffmpeg's last line); null when it did not, or when it is tried again: 5, 15, 60 minutes after a failure
    /// (and after the administration's retry, <see cref="ForgetWaits"/>).
    /// </summary>
    public string? RenderFailure(Media media)
        => _renderFailed.TryGetValue(VideoPlayback.RenderKeyOf(media), out var failed) && failed.Until > DateTime.UtcNow ? failed.Error : null;

    /// <summary>How far the render of the edit a video has now is; null when none is waiting or running.</summary>
    public VideoProgress? RenderProgressOf(Media media)
    {
        lock (_lock)
        {
            return _jobs.TryGetValue(VideoPlayback.RenderKeyOf(media), out var job) ? ProgressOf(job) : null;
        }
    }

    private VideoProgress Enqueue(Media media, string key, CacheKind kind, bool forced, string origin)
    {
        lock (_lock)
        {
            if (_jobs.TryGetValue(key, out var known))
            {
                return ProgressOf(known);
            }

            if (WaitsUntil(key, media.StorageId) is { } until)
            {
                return new VideoProgress("unavailable", 0, 0, Math.Max(1, (int)Math.Ceiling((until - DateTime.UtcNow).TotalSeconds)));
            }

            if (_jobs.Values.Count(j => j.Origin == origin && !j.Running) >= PerOrigin)
            {
                return new VideoProgress("queued", 0, _interactive.Count + (_running is null ? 0 : 1));
            }

            var isLong = media.DurationMs > LongMs;
            var job = new Job(media.Id, media.StorageId, key, forced, origin) { Long = isLong, Kind = kind };
            _jobs[key] = job;
            if (isLong)
            {
                _long.AddLast(job);
                Wake();
            }
            else
            {
                _interactive.AddLast(job);
                _signal.Release();
            }

            return ProgressOf(job);
        }
    }

    /// <summary>How far the rendition of a file is; null when no job of it is waiting or running.</summary>
    public VideoProgress? ProgressOf(Media media)
    {
        lock (_lock)
        {
            return _jobs.TryGetValue(VideoCache.KeyOf(media), out var job) ? ProgressOf(job) : null;
        }
    }

    private VideoProgress ProgressOf(Job job)
    {
        if (job.Running)
        {
            return new VideoProgress(job.Phase, job.Percent, 0);
        }

        if (job.Long)
        {
            // the background lane has no place to tell: it waits
            return new VideoProgress("queued", 0, 0);
        }

        var place = 0;
        for (var node = _interactive.First; node is not null && node.Value != job; node = node.Next)
        {
            place++;
        }

        return new VideoProgress("queued", 0, place + (_running is null ? 0 : 1));
    }

    /// <summary>The end of the wait of a file (or of its storage) after a failure; null when it may be tried now.</summary>
    private DateTime? WaitsUntil(string key, long storageId)
    {
        var now = DateTime.UtcNow;
        DateTime? until = null;
        if (_retry.TryGetValue(key, out var file) && file.Until > now)
        {
            until = file.Until;
        }

        if (_storageRetry.TryGetValue(storageId, out var storage) && storage.Until > now && (until is null || storage.Until > until))
        {
            until = storage.Until;
        }

        return until;
    }

    /// <summary>
    /// Probes a video of before at once, while somebody waits for it, when its file is local (ffprobe reads it in a moment): a video every browser plays then plays
    /// at once instead of waiting behind the conversions. The record (and every record of its file) gets the facts; false when it was not probed.
    /// </summary>
    public async Task<bool> ProbeNowAsync(Media media, CancellationToken ct)
    {
        if (!tools.IsAvailable || media.PlayMode != PlayMode.Unknown || media.Storage is null || connections.Create(media.Storage).LocalPathOf(media.Path) is not { } local)
        {
            return false;
        }

        var info = await tools.InfoAsync(local, ct);
        var decision = VideoPlayback.Decide(info, media.FileName);
        using var scope = scopes.CreateScope();
        var state = await SaveFactsAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), media, info, decision, ct);
        (media.PlayMode, media.PlayCodecs, media.PlayState) = (decision.Mode, decision.Codecs, state);
        media.PlayError = decision.Mode == PlayMode.None ? decision.Reason : null;
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        cache.ClearTemp();
        await Task.WhenAll(InteractiveAsync(stoppingToken), BackgroundAsync(stoppingToken));
    }

    private async Task InteractiveAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _signal.WaitAsync(ct);
                Job? job;
                lock (_lock)
                {
                    job = _interactive.First?.Value;
                    if (job is null)
                    {
                        continue;
                    }

                    _interactive.RemoveFirst();
                    job.Running = true;
                    _running = job;
                }

                await RunAsync(job, background: false, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // the app stops
        }
    }

    private async Task BackgroundAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            while (!ct.IsCancellationRequested)
            {
                if (!tools.IsAvailable)
                {
                    // without ffmpeg nothing is probed or made (the videos play as their originals)
                    await _wake.WaitAsync(TimeSpan.FromMinutes(10), ct);
                    continue;
                }

                Job? job = null;
                try
                {
                    job = await NextAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning(ex, "The videos to prepare could not be read for a moment.");
                }

                if (job is null)
                {
                    await _wake.WaitAsync(TimeSpan.FromMinutes(1), ct);
                    continue;
                }

                await RunAsync(job, background: true, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // the app stops
        }
    }

    /// <summary>
    /// The next job of the background lane (marked running), or null: a long video somebody plays; else a video of before to probe; else, unless nothing is
    /// prepared, the newest video that waits for its rendition and still fits into the cache (its size counted: a rendition is about as large as its original or
    /// smaller). Videos that wait after a failure, and every video of a storage that does not answer, are passed over – the next ones are read on.
    /// </summary>
    private async Task<Job?> NextAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            if (_long.First?.Value is { } waiting)
            {
                _long.RemoveFirst();
                waiting.Running = true;
                return waiting;
            }
        }

        var options = settings.Current;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var offline = _storageRetry.Where(s => s.Value.Until > now).Select(s => s.Key).ToArray();
        var videos = db.Media.Where(m => m.Type == MediaType.Video && !offline.Contains(m.StorageId));

        // the videos of before first: probed only, until none is left
        var unknown = await PickAsync(videos.Where(m => m.PlayState == PlayState.Pending && m.PlayMode == PlayMode.Unknown), _ => true, convert: false, ct);
        if (unknown is not null || options.VideoPrepare == VideoPrepare.None)
        {
            return unknown;
        }

        var all = options.VideoPrepare == VideoPrepare.All;
        var room = VideoService.LimitBytes(options) - await VideoService.CacheBytesAsync(db, ct);
        var conversion = room <= 0 ? null : await PickAsync(videos.Where(m => (m.PlayState == PlayState.Pending && (m.PlayMode == PlayMode.Remux || m.PlayMode == PlayMode.Transcode))
            || (all && m.PlayState == PlayState.None && m.PlayMode == PlayMode.Browser)), size => size <= room, convert: true, ct);
        if (conversion is not null)
        {
            return conversion;
        }

        // then the pictures of the timelines (small), from a rendition in the data volume or an original on a local storage – never a remote file copied whole
        // only for them (after the migration every video of a NAS would be copied once)
        var renditionsHere = await cache.IsLocalAsync(ct);
        return await PickAsync(videos.Where(m => m.StripState == StripState.None && m.DurationMs > 0 && m.PlayMode != PlayMode.Unknown && m.PlayMode != PlayMode.None
            && ((renditionsHere && m.PlayState == PlayState.Ready) || (m.Storage!.Kind == StorageKind.Local
                && (m.PlayState == PlayState.Ready || m.PlayMode == PlayMode.Direct || m.PlayMode == PlayMode.Browser)))), _ => true, convert: false, ct, CacheKind.Strip);
    }

    /// <summary>The newest record of <paramref name="query"/> that waits for nothing and whose size <paramref name="fits"/>, made a running job.</summary>
    private async Task<Job?> PickAsync(IQueryable<Media> query, Func<long, bool> fits, bool convert, CancellationToken ct, CacheKind kind = CacheKind.Play)
    {
        for (var offset = 0; ; offset += Page)
        {
            var rows = await query.OrderByDescending(m => m.SortDate).ThenBy(m => m.Id).Skip(offset).Take(Page)
                .Select(m => new { m.Id, m.StorageId, m.ContentHash, m.Size, m.FileModified, m.PlayMode }).ToListAsync(ct);
            if (rows.Count == 0)
            {
                return null;
            }

            lock (_lock)
            {
                foreach (var row in rows)
                {
                    var key = (kind == CacheKind.Strip ? "s:" : string.Empty) + VideoCache.KeyOf(row.ContentHash, row.Size, row.FileModified);
                    if (_jobs.ContainsKey(key) || WaitsUntil(key, row.StorageId) is not null || !fits(row.Size) || _stripLater.ContainsKey(key))
                    {
                        continue;
                    }

                    var job = new Job(row.Id, row.StorageId, key, row.PlayMode == PlayMode.Browser, Background) { Convert = convert, Running = true, Kind = kind };
                    _jobs[key] = job;
                    return job;
                }
            }
        }
    }

    private async Task RunAsync(Job job, bool background, CancellationToken ct)
    {
        try
        {
            await ProcessAsync(job, background, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // whatever it was (a protocol library's own error, a cancelled request of a WebDAV client …): the video waits, it is not taken again at once
            Wait(job, ex);
            log.LogWarning(ex, "The video {Id} could not be prepared; it is tried again later.", job.MediaId);
        }
        finally
        {
            lock (_lock)
            {
                _jobs.Remove(job.Key);
                if (_running == job)
                {
                    _running = null;
                }
            }
        }
    }

    /// <summary>Makes the rendition of one video now, outside the lanes (the tests; <paramref name="forced"/> also for a video whose original plays).</summary>
    internal Task MakeAsync(long mediaId, bool forced, CancellationToken ct, bool background = false, string origin = "test")
    {
        using var scope = scopes.CreateScope();
        var media = scope.ServiceProvider.GetRequiredService<AppDbContext>().Media.AsNoTracking().First(m => m.Id == mediaId);
        return RunAsync(new Job(mediaId, media.StorageId, VideoCache.KeyOf(media), forced, origin) { Running = true }, background, ct);
    }

    /// <summary>Makes the edited render (or the strip) of one video now, outside the lanes (the tests).</summary>
    internal Task MakeAsync(long mediaId, CacheKind kind, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var media = scope.ServiceProvider.GetRequiredService<AppDbContext>().Media.AsNoTracking().First(m => m.Id == mediaId);
        var key = kind == CacheKind.Render ? VideoPlayback.RenderKeyOf(media) : kind == CacheKind.Strip ? "s:" + VideoCache.KeyOf(media) : VideoCache.KeyOf(media);
        return RunAsync(new Job(mediaId, media.StorageId, key, false, "test") { Running = true, Kind = kind }, false, ct);
    }

    /// <summary>Does one job of the background lane now (the tests); answers what it made, null when there is none.</summary>
    internal async Task<CacheKind?> BackgroundStepAsync(CancellationToken ct)
    {
        var job = await NextAsync(ct);
        if (job is null)
        {
            return null;
        }

        await RunAsync(job, background: true, ct);
        return job.Kind;
    }

    private async Task ProcessAsync(Job job, bool background, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var media = await db.Media.AsNoTracking().Include(m => m.Storage).FirstOrDefaultAsync(m => m.Id == job.MediaId, ct);
        if (job.Kind != CacheKind.Play)
        {
            if (media?.Storage is not null && media.Type == MediaType.Video && tools.IsAvailable)
            {
                await (job.Kind == CacheKind.Render ? RenderAsync(db, media, job, background, ct) : StripAsync(db, media, job, background, ct));
            }

            return;
        }

        if (media?.Storage is null || media.Type != MediaType.Video || VideoCache.KeyOf(media) != job.Key || !tools.IsAvailable)
        {
            return;
        }

        // made meanwhile (another lane, an earlier job, another record of the file): never made again over a rendition somebody may be playing
        if (media.PlayMode != PlayMode.Unknown && await ReadyAsync(db, media, job.Key, ct))
        {
            return;
        }

        var provider = connections.Create(media.Storage);
        var local = provider.LocalPathOf(media.Path);
        string? copy = null;
        string? output = null;
        var reserved = 0L;
        try
        {
            VideoInfo? info = null;
            if (media.PlayMode == PlayMode.Unknown)
            {
                // the facts of a video of before: of a remote one from its start and end, as the indexer reads it
                job.Phase = "copy";
                var wholeCopy = false;
                if (local is null)
                {
                    copy = await MediaIndexer.CopyAsync(provider, media.Path, media.Size, cache.TempFolder, whole: false, b => job.Percent = Percent(b, media.Size), ct);
                    wholeCopy = media.Size <= 64L * 1024 * 1024 && new FileInfo(copy).Length == media.Size;
                }

                info = await tools.InfoAsync(local ?? copy!, ct);
                var decision = VideoPlayback.Decide(info, media.FileName);
                media.PlayState = await SaveFactsAsync(db, media, info, decision, ct);
                _storageRetry.TryRemove(job.StorageId, out _);
                media.PlayMode = decision.Mode;
                if (decision.Mode == PlayMode.None || !job.Convert || await ReadyAsync(db, media, job.Key, ct))
                {
                    return;
                }

                if (!wholeCopy)
                {
                    info = null;
                    Delete(copy);
                    copy = null;
                }
            }

            var mode = media.PlayMode;
            if ((!job.Forced && !VideoPlayback.NeedsRendition(mode)) || mode == PlayMode.None)
            {
                return;
            }

            if (mode != PlayMode.Remux && tools.Encoder is null)
            {
                await FailAsync(db, media, "This ffmpeg has no H.264 encoder (libx264).", ct);
                return;
            }

            // room in the data volume for the copy, the rendition (at most about twice the original) and a gigabyte more – the other lane's job counted
            var need = (local is null && copy is null ? media.Size : 0) + 2 * media.Size;
            lock (_lock)
            {
                var free = cache.FreeTempBytes();
                if (free >= 0 && free - _tempReserved < need + Gb)
                {
                    throw new VideoWaitException("Not enough space in the data volume to convert the video now.");
                }

                _tempReserved += need;
                reserved = need;
            }

            if (local is null && copy is null)
            {
                job.Phase = "copy";
                copy = await MediaIndexer.CopyAsync(provider, media.Path, media.Size, cache.TempFolder, whole: true, b => job.Percent = Percent(b, media.Size), ct);
            }

            var input = local ?? copy!;
            info ??= await tools.InfoAsync(input, ct);
            if (info is null)
            {
                await FailAsync(db, media, "ffprobe could not read the file.", ct);
                return;
            }

            // a copy into an MP4 that fails (a stream of a camera with broken times …) is converted once more
            PlayMode[] attempts = mode == PlayMode.Remux && tools.Encoder is not null ? [PlayMode.Remux, PlayMode.Transcode]
                : mode == PlayMode.Remux ? [PlayMode.Remux] : [PlayMode.Transcode];
            string? problem = null;
            foreach (var attempt in attempts)
            {
                job.Phase = "convert";
                job.Percent = 0;
                Delete(output);
                output = Path.Combine(cache.TempFolder, $"{Guid.NewGuid():n}.part");
                Directory.CreateDirectory(cache.TempFolder);
                problem = await ConvertAsync(job, info, attempt, input, output, media.DurationMs, background, ct);
                if (problem is null)
                {
                    break;
                }

                log.LogInformation("Video {Path}: the {Attempt} failed ({Problem}).", media.Path, attempt, problem);
            }

            if (problem is not null)
            {
                await FailAsync(db, media, problem, ct);
                return;
            }

            var bytes = new FileInfo(output!).Length;
            if (!await StoreAsync(job.Key, output!, CacheKind.Play, ct))
            {
                return;
            }

            output = null;

            // somebody plays it: it counts as played now (else a full cache would take it out first, as one made in the background and never played)
            DateTime? used = job.Origin == Background ? null : DateTime.UtcNow;
            await VideoService.SameFile(db, media).ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayState, PlayState.Ready).SetProperty(m => m.PlayBytes, bytes)
                .SetProperty(m => m.PlayError, (string?)null).SetProperty(m => m.PlayUsedDate, used), ct);
            _retry.TryRemove(job.Key, out _);
            _storageRetry.TryRemove(job.StorageId, out _);
            log.LogInformation("Video {Path} prepared for the browser ({Mode}, {Bytes} bytes).", media.Path, mode, bytes);

            // the pictures of its timeline from the rendition just made (key frames: one every 2 s), else from the file read for it (a copy of a remote one is
            // there now: never copied again only for them)
            if (media.StripState == StripState.None && media.DurationMs > 0)
            {
                var made = await cache.LocalFileAsync(job.Key, CacheKind.Play, ct);
                await MakeStripAsync(db, media, made ?? input, keyFrames: made is not null || media.DurationMs > 5 * 60 * 1000, background, ct);
            }

            // only for somebody who plays it the cache makes room (never the background for itself: it would make and take out in a circle)
            var limit = VideoService.LimitBytes(settings.Current);
            if (job.Origin != Background && await VideoService.CacheBytesAsync(db, ct) > limit)
            {
                await VideoService.EvictAsync(db, cache, limit, ct, keep: job.Key);
            }
        }
        catch (FfmpegTimeoutException ex)
        {
            await FailAsync(db, media, ex.Message, CancellationToken.None);
        }
        finally
        {
            lock (_lock)
            {
                _tempReserved -= reserved;
            }

            Delete(copy);
            Delete(output);
        }
    }

    /// <summary>
    /// The original of a video for ffmpeg: its local path, or a whole copy in the data volume (when it has room for the copy, <paramref name="factor"/> times its
    /// size for the output and a gigabyte more – the other lane's job counted; else <see cref="VideoWaitException"/>). Answers the file, the copy to delete and
    /// the room reserved (given back by <see cref="Release"/>).
    /// </summary>
    private async Task<(string Input, string? Copy, long Reserved)> OriginalAsync(Media media, Job job, int factor, CancellationToken ct)
    {
        var provider = connections.Create(media.Storage!);
        var local = provider.LocalPathOf(media.Path);
        var need = (local is null ? media.Size : 0) + factor * media.Size;
        lock (_lock)
        {
            var free = cache.FreeTempBytes();
            if (free >= 0 && free - _tempReserved < need + Gb)
            {
                throw new VideoWaitException("Not enough space in the data volume to convert the video now.");
            }

            _tempReserved += need;
        }

        if (local is not null)
        {
            return (local, null, need);
        }

        try
        {
            job.Phase = "copy";
            var copy = await MediaIndexer.CopyAsync(provider, media.Path, media.Size, cache.TempFolder, whole: true, b => job.Percent = Percent(b, media.Size), ct);
            return (copy, copy, need);
        }
        catch
        {
            Release(need);
            throw;
        }
    }

    private void Release(long reserved)
    {
        lock (_lock)
        {
            _tempReserved -= reserved;
        }
    }

    /// <summary>
    /// Makes the edited render of a video (<see cref="VideoPlayback.RenderArguments"/>, from the original) into the cache under its key; ffmpeg failing is noted
    /// (<see cref="RenderFailure"/>) for 5, 15, 60 minutes (<see cref="RenderFailed"/>), ffmpeg running out of its time waits like any job (<see cref="Wait"/>).
    /// </summary>
    private async Task RenderAsync(AppDbContext db, Media media, Job job, bool background, CancellationToken ct)
    {
        if (VideoPlayback.RenderKeyOf(media) != job.Key || await cache.ExistsAsync(job.Key, ct, CacheKind.Render))
        {
            return;
        }

        if (tools.Encoder is null)
        {
            RenderFailed(job.Key, "This ffmpeg has no H.264 encoder (libx264).");
            return;
        }

        var develop = DevelopSettings.FromJson(media.Develop);
        var edit = VideoEdit.FromJson(media.VideoEdit);
        var (start, end) = edit.Range(media.DurationMs ?? 0);
        var (input, copy, reserved) = await OriginalAsync(media, job, 2, ct);
        var output = Path.Combine(cache.TempFolder, $"{Guid.NewGuid():n}.part");
        try
        {
            var info = await tools.InfoAsync(input, ct);
            if (info is null)
            {
                RenderFailed(job.Key, "ffprobe could not read the file.");
                return;
            }

            end = Math.Min(end, info.DurationMs ?? end);
            job.Phase = "convert";
            job.Percent = 0;
            var length = Math.Max(1, end - start);
            var run = await tools.RunAsync("ffmpeg", VideoPlayback.RenderArguments(info, start, end, edit.Mute, develop.Rotation, develop.FlipHorizontal, input, output,
                background ? 2 : 0, tools.Encoder), ct, TimeSpan.FromMilliseconds(Math.Max(15 * 60 * 1000.0, 4.0 * length)), background, line =>
            {
                if ((line.StartsWith("out_time_us=", StringComparison.Ordinal) || line.StartsWith("out_time_ms=", StringComparison.Ordinal))
                    && long.TryParse(line.AsSpan(12), NumberStyles.None, CultureInfo.InvariantCulture, out var us))
                {
                    job.Percent = Math.Clamp((int)(us / 10.0 / length), 0, 99);
                }
            });
            var problem = run.Code != 0 ? run.LastError ?? $"ffmpeg ended with {run.Code}." : await CheckAsync(output, info with { DurationMs = length }, ct);
            if (problem is not null)
            {
                RenderFailed(job.Key, problem.Length > 500 ? problem[..500] : problem);
                log.LogInformation("The edited render of {Path} failed: {Problem}", media.Path, problem);
                return;
            }

            if (!await StoreAsync(job.Key, output, CacheKind.Render, ct))
            {
                return;
            }

            _renderFailed.TryRemove(job.Key, out _);
            _retry.TryRemove(job.Key, out _);
            log.LogInformation("Edited render of {Path} made ({Start}–{End} ms).", media.Path, start, end);
        }
        catch (FfmpegTimeoutException ex)
        {
            Wait(job, ex);
            log.LogInformation("The edited render of {Path} ran out of time; it is tried again later.", media.Path);
        }
        finally
        {
            Release(reserved);
            Delete(copy);
            Delete(output);
        }
    }

    /// <summary>
    /// Makes the pictures of the timeline of a video (<see cref="VideoPlayback.StripArguments"/>): from its rendition in the data volume (key frames only, one every
    /// 2 s) or its original on a local storage (all frames up to five minutes, key frames beyond) – never from a copy of a remote file, which would copy every
    /// video of a NAS whole once (those get theirs with a conversion, from its copy); every record of the file gets <see cref="StripState.Ready"/>, or Failed.
    /// </summary>
    private async Task StripAsync(AppDbContext db, Media media, Job job, bool background, CancellationToken ct)
    {
        var key = VideoCache.KeyOf(media);
        if ("s:" + key != job.Key || media.DurationMs is not > 0)
        {
            return;
        }

        var rendition = media.PlayState == PlayState.Ready ? await cache.LocalFileAsync(key, CacheKind.Play, ct) : null;
        var input = rendition ?? connections.Create(media.Storage!).LocalPathOf(media.Path);
        if (input is null)
        {
            _stripLater[job.Key] = 0;
            return;
        }

        await MakeStripAsync(db, media, input, keyFrames: rendition is not null || media.DurationMs > 5 * 60 * 1000, background, ct);
    }

    /// <summary>
    /// Puts what a job made into the cache; false when the data volume refused it for the moment (a file held by a scanner, a full disk …): nothing is noted, the
    /// next request makes it again – a result lost while it was stored is no reason to wait.
    /// </summary>
    private async Task<bool> StoreAsync(string key, string file, CacheKind kind, CancellationToken ct)
    {
        try
        {
            await cache.StoreAsync(key, file, ct, kind);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "What was made for {Key} could not be put into the cache.", key);
            return false;
        }
    }

    /// <summary>Notes that the render of a key failed: answered as failed for 5, 15, 60 minutes (then tried again on request).</summary>
    internal void RenderFailed(string key, string error)
    {
        var tries = _renderFailed.TryGetValue(key, out var before) ? before.Tries + 1 : 1;
        _renderFailed[key] = (error, tries, DateTime.UtcNow + Backoff[Math.Min(tries, Backoff.Length) - 1]);
    }

    private async Task MakeStripAsync(AppDbContext db, Media media, string input, bool keyFrames, bool background, CancellationToken ct)
    {
        var output = Path.Combine(cache.TempFolder, $"{Guid.NewGuid():n}.jpg");
        try
        {
            Directory.CreateDirectory(cache.TempFolder);
            var run = await tools.RunAsync("ffmpeg", VideoPlayback.StripArguments(input, output, media.DurationMs ?? 0, keyFrames), ct, TimeSpan.FromMinutes(15), background);
            var state = StripState.Failed;
            if (run.Code == 0 && File.Exists(output) && new FileInfo(output).Length > 0)
            {
                if (!await StoreAsync(VideoCache.KeyOf(media), output, CacheKind.Strip, ct))
                {
                    return;
                }

                state = StripState.Ready;
            }
            else
            {
                log.LogInformation("No timeline pictures of {Path}: {Error}", media.Path, run.LastError);
            }

            await VideoService.SameFile(db, media).ExecuteUpdateAsync(u => u.SetProperty(m => m.StripState, state), ct);
        }
        catch (FfmpegTimeoutException)
        {
            await VideoService.SameFile(db, media).ExecuteUpdateAsync(u => u.SetProperty(m => m.StripState, StripState.Failed), CancellationToken.None);
        }
        finally
        {
            Delete(output);
        }
    }

    /// <summary>
    /// Whether the rendition of the file is there already: a record of the file is ready and the cache has it. The records of the file that are not ready (one
    /// probed since, a copy in another album) take it over.
    /// </summary>
    private async Task<bool> ReadyAsync(AppDbContext db, Media media, string key, CancellationToken ct)
    {
        var bytes = await VideoService.SameFile(db, media).Where(m => m.PlayState == PlayState.Ready).Select(m => m.PlayBytes).FirstOrDefaultAsync(ct);
        if (bytes is null || !await cache.ExistsAsync(key, ct))
        {
            return false;
        }

        await VideoService.SameFile(db, media).Where(m => m.PlayState != PlayState.Ready && m.PlayMode != PlayMode.Unknown)
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayState, PlayState.Ready).SetProperty(m => m.PlayBytes, bytes).SetProperty(m => m.PlayError, (string?)null), ct);
        return true;
    }

    /// <summary>Runs ffmpeg for one rendition and checks it; answers what is wrong, or null.</summary>
    private async Task<string?> ConvertAsync(Job job, VideoInfo info, PlayMode mode, string input, string output, int? durationMs, bool background, CancellationToken ct)
    {
        var duration = info.DurationMs ?? durationMs ?? 0;
        var arguments = VideoPlayback.Arguments(info, mode, input, output, background ? 2 : 0, tools.Encoder ?? "libx264");
        var timeout = TimeSpan.FromMilliseconds(Math.Max(15 * 60 * 1000.0, 4.0 * duration));
        var run = await tools.RunAsync("ffmpeg", arguments, ct, timeout, background, line =>
        {
            if (duration > 0 && (line.StartsWith("out_time_us=", StringComparison.Ordinal) || line.StartsWith("out_time_ms=", StringComparison.Ordinal))
                && long.TryParse(line.AsSpan(12), NumberStyles.None, CultureInfo.InvariantCulture, out var us))
            {
                job.Percent = Math.Clamp((int)(us / 10.0 / duration), 0, 99);
            }
        });
        return run.Code != 0 ? run.LastError ?? $"ffmpeg ended with {run.Code}." : await CheckAsync(output, info, ct);
    }

    /// <summary>
    /// The wait after a failure that passes: the file 5, 15, 60 minutes; a storage that does not answer (unreachable, a timeout, a share gone) with every video in
    /// it, so the background lane goes on with the other storages.
    /// </summary>
    private void Wait(Job job, Exception error)
    {
        var tries = _retry.TryGetValue(job.Key, out var before) ? before.Tries + 1 : 1;
        var until = DateTime.UtcNow + Backoff[Math.Min(tries, Backoff.Length) - 1];
        _retry[job.Key] = (tries, until);
        if (error is StorageException { Code: StorageError.Unreachable or StorageError.Timeout or StorageError.ShareLevel } or TimeoutException)
        {
            var storageTries = _storageRetry.TryGetValue(job.StorageId, out var storage) ? storage.Tries + 1 : 1;
            _storageRetry[job.StorageId] = (storageTries, DateTime.UtcNow + Backoff[Math.Min(storageTries, Backoff.Length) - 1]);
        }
    }

    /// <summary>
    /// The facts ffprobe gave of a video of before, on every record of its file that is still unknown (one probed or made meanwhile keeps its state); the size as
    /// shown may change (pixels not square): its tile is made again. Answers the state it got.
    /// </summary>
    private static async Task<PlayState> SaveFactsAsync(AppDbContext db, Media media, VideoInfo? info, PlayDecision decision, CancellationToken ct)
    {
        var state = decision.Mode == PlayMode.None ? PlayState.Failed : VideoPlayback.NeedsRendition(decision.Mode) ? PlayState.Pending : PlayState.None;
        var error = decision.Mode == PlayMode.None ? decision.Reason : null;
        var audio = info?.AudioCodec;
        var rate = info?.FrameRate is { } r ? (float?)r : null;
        var unknown = VideoService.SameFile(db, media).Where(m => m.PlayMode == PlayMode.Unknown);
        if (info is { Width: > 0, Height: > 0 } && (info.Width != media.Width || info.Height != media.Height))
        {
            var (width, height) = (info.Width, info.Height);
            await unknown.ExecuteUpdateAsync(u => u.SetProperty(m => m.Width, width).SetProperty(m => m.Height, height).SetProperty(m => m.ThumbState, ThumbState.Pending), ct);
        }

        await unknown.ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayMode, decision.Mode).SetProperty(m => m.PlayCodecs, decision.Codecs)
            .SetProperty(m => m.PlayState, state).SetProperty(m => m.PlayError, error).SetProperty(m => m.AudioCodec, audio).SetProperty(m => m.FrameRate, rate), ct);
        return state;
    }

    private static async Task FailAsync(AppDbContext db, Media media, string error, CancellationToken ct)
    {
        var text = error.Length > 500 ? error[..500] : error;
        await VideoService.SameFile(db, media).ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayState, PlayState.Failed).SetProperty(m => m.PlayError, text)
            .SetProperty(m => m.PlayBytes, (long?)null), ct);
    }

    /// <summary>
    /// What is wrong with a rendition, or null: ffprobe reads it, it has H.264 (or AAC for sound alone), it is as long as the original (within 2 s or 2 %: the
    /// streams of a phone may end apart), and its index lies before its data (it plays while it loads).
    /// </summary>
    internal async Task<string?> CheckAsync(string file, VideoInfo source, CancellationToken ct)
    {
        var made = await tools.InfoAsync(file, ct);
        if (made is null)
        {
            return "ffprobe cannot read the rendition.";
        }

        if (source.HasVideo ? made.Codec != "h264" : made.AudioCodec != "aac")
        {
            return $"The rendition has {made.Codec ?? made.AudioCodec ?? "nothing"} instead of H.264.";
        }

        if (source.DurationMs is { } want && made.DurationMs is { } got && Math.Abs(want - got) > Math.Max(2000, want / 50))
        {
            return $"The rendition is {got} ms long instead of {want} ms.";
        }

        return IndexFirst(file) ? null : "The index of the rendition is not at its start.";
    }

    /// <summary>Whether the <c>moov</c> box of an MP4 comes before its <c>mdat</c> (the boxes of the top level).</summary>
    internal static bool IndexFirst(string file)
    {
        using var stream = File.OpenRead(file);
        Span<byte> header = stackalloc byte[16];
        while (stream.Position + 8 <= stream.Length)
        {
            var start = stream.Position;
            stream.ReadExactly(header[..8]);
            long size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = System.Text.Encoding.ASCII.GetString(header[4..8]);
            if (size == 1)
            {
                stream.ReadExactly(header[8..16]);
                size = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(header[8..16]);
            }

            if (type == "moov")
            {
                return true;
            }

            if (type == "mdat" || size < 8)
            {
                return false;
            }

            stream.Position = start + size;
        }

        return false;
    }

    private static int Percent(long done, long total) => total <= 0 ? 0 : (int)Math.Clamp(done * 100 / total, 0, 99);

    private static void Delete(string? file)
    {
        if (file is null)
        {
            return;
        }

        try
        {
            File.Delete(file);
        }
        catch (IOException)
        {
            // the housekeeping takes it later
        }
    }
}
