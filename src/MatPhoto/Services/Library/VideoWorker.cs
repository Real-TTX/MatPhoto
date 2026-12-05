using System.Collections.Concurrent;
using System.Globalization;
using MatPhoto.Data;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>How far the rendition of a video is: <c>queued</c> (<see cref="Queue"/> videos before it), <c>copy</c> (fetched from the storage) or <c>convert</c>.</summary>
public sealed record VideoProgress(string Phase, int Percent, int Queue);

/// <summary>
/// Makes the renditions of the videos (<see cref="VideoPlayback"/>) and probes the videos of before (<see cref="PlayMode.Unknown"/>), in two lanes with one ffmpeg
/// each: the <b>interactive</b> lane for a video somebody plays now (all threads), the <b>background</b> lane for what a scan or an import found (two threads, below
/// normal priority: newest first, those no browser plays – or all, <see cref="LibraryOptions.VideoPrepare"/> – and a video of more than ten minutes somebody plays,
/// so it never holds the others up). A file is made once however many ask for it (by its key, <see cref="VideoCache.KeyOf(Media)"/>); a shared link or a person
/// has at most two jobs waiting. A remote video is probed from a copy of its start and end and copied whole only to be converted (when the data volume has room
/// for the copy, twice its size and a gigabyte more). A storage that fails is tried again 5, 15, 60 minutes later; ffmpeg failing marks the video failed until its
/// file changes or an administrator retries it. Progress lives in memory.
/// </summary>
public sealed class VideoWorker(IServiceScopeFactory scopes, VideoTools tools, VideoCache cache, StorageConnections connections, LibrarySettings settings,
    ILogger<VideoWorker> log) : BackgroundService
{
    /// <summary>A video longer than this is converted in the background lane, also when somebody plays it.</summary>
    public const int LongMs = 10 * 60 * 1000;

    /// <summary>The jobs a person or a shared link may have waiting at once.</summary>
    public const int PerOrigin = 2;

    private const long Gb = 1024L * 1024 * 1024;

    private static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(60)];

    private readonly Lock _lock = new();
    private readonly LinkedList<Job> _interactive = new();
    private readonly LinkedList<Job> _long = new();
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (int Tries, DateTime Until)> _retry = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _signal = new(0);
    private readonly SemaphoreSlim _wake = new(0);
    private Job? _running;
    private long _reserved;

    private sealed class Job(long mediaId, string key, bool forced, string origin)
    {
        public long MediaId { get; } = mediaId;

        public string Key { get; } = key;

        /// <summary>A rendition although the original should play (the browser could not play it).</summary>
        public bool Forced { get; } = forced;

        public string Origin { get; } = origin;

        /// <summary>False: only probed (the background while nothing is prepared, or the cache is full).</summary>
        public bool Convert { get; init; } = true;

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

    /// <summary>
    /// A video somebody plays now: its rendition is made at once (a long one in the background lane). <paramref name="forced"/>: also for a video whose original
    /// should play. Answers how far it is.
    /// </summary>
    public VideoProgress Request(Media media, bool forced, string origin)
    {
        var key = VideoCache.KeyOf(media);
        lock (_lock)
        {
            if (_jobs.TryGetValue(key, out var known))
            {
                return ProgressOf(known);
            }

            if (_jobs.Values.Count(j => j.Origin == origin && !j.Running) >= PerOrigin)
            {
                return new VideoProgress("queued", 0, _interactive.Count + (_running is null ? 0 : 1));
            }

            var job = new Job(media.Id, key, forced, origin);
            _jobs[key] = job;
            _retry.TryRemove(key, out _);
            if (media.DurationMs > LongMs)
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

        var place = 0;
        for (var node = _interactive.First; node is not null && node.Value != job; node = node.Next)
        {
            place++;
        }

        return new VideoProgress("queued", 0, place + (_running is null ? 0 : 1));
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

    /// <summary>The next job of the background lane (marked running), or null: a long video somebody plays, else the newest video that waits for its rendition.</summary>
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
        var prepare = options.VideoPrepare;
        var full = await VideoService.CacheBytesAsync(db, ct) + Interlocked.Read(ref _reserved) >= VideoService.LimitBytes(options)
            && await VideoService.EvictAsync(db, cache, VideoService.LimitBytes(options), ct) == 0;
        var convert = prepare != VideoPrepare.None && !full;
        var candidates = await db.Media.Where(m => m.Type == MediaType.Video && (
                (m.PlayState == PlayState.Pending && m.PlayMode == PlayMode.Unknown)
                || (convert && m.PlayState == PlayState.Pending && (m.PlayMode == PlayMode.Remux || m.PlayMode == PlayMode.Transcode))
                || (convert && prepare == VideoPrepare.All && m.PlayState == PlayState.None && m.PlayMode == PlayMode.Browser)))
            .OrderBy(m => m.PlayMode == PlayMode.Unknown ? 1 : 0).ThenByDescending(m => m.SortDate).Take(100)
            .Select(m => new { m.Id, m.ContentHash, m.Size, m.FileModified, m.PlayMode }).ToListAsync(ct);
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            foreach (var c in candidates)
            {
                var key = VideoCache.KeyOf(c.ContentHash, c.Size, c.FileModified);
                if (_jobs.ContainsKey(key) || (_retry.TryGetValue(key, out var retry) && retry.Until > now))
                {
                    continue;
                }

                var job = new Job(c.Id, key, c.PlayMode == PlayMode.Browser, "background") { Convert = convert, Running = true };
                _jobs[key] = job;
                return job;
            }
        }

        return null;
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
            log.LogWarning(ex, "The video {Id} could not be prepared.", job.MediaId);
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
    internal Task MakeAsync(long mediaId, bool forced, CancellationToken ct, bool background = false)
    {
        using var scope = scopes.CreateScope();
        var media = scope.ServiceProvider.GetRequiredService<AppDbContext>().Media.AsNoTracking().First(m => m.Id == mediaId);
        return ProcessAsync(new Job(mediaId, VideoCache.KeyOf(media), forced, "test") { Running = true }, background, ct);
    }

    /// <summary>Does one job of the background lane now (the tests); false when there is none.</summary>
    internal async Task<bool> BackgroundStepAsync(CancellationToken ct)
    {
        var job = await NextAsync(ct);
        if (job is null)
        {
            return false;
        }

        await RunAsync(job, background: true, ct);
        return true;
    }

    private async Task ProcessAsync(Job job, bool background, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var media = await db.Media.AsNoTracking().Include(m => m.Storage).FirstOrDefaultAsync(m => m.Id == job.MediaId, ct);
        if (media?.Storage is null || media.Type != MediaType.Video || VideoCache.KeyOf(media) != job.Key || !tools.IsAvailable)
        {
            return;
        }

        var provider = connections.Create(media.Storage);
        var local = provider.LocalPathOf(media.Path);
        string? copy = null;
        string? output = null;
        var wholeCopy = false;
        var reserved = 0L;
        try
        {
            VideoInfo? info = null;
            if (media.PlayMode == PlayMode.Unknown)
            {
                // the facts of a video of before: of a remote one from its start and end, as the indexer reads it
                job.Phase = "copy";
                if (local is null)
                {
                    copy = await MediaIndexer.CopyAsync(provider, media.Path, media.Size, cache.TempFolder, whole: false, b => job.Percent = Percent(b, media.Size), ct);
                    wholeCopy = new FileInfo(copy).Length == media.Size && media.Size <= 64L * 1024 * 1024;
                }

                info = await tools.InfoAsync(local ?? copy!, ct);
                var decision = VideoPlayback.Decide(info, media.FileName);
                await SaveFactsAsync(db, media, info, decision, ct);
                media.PlayMode = decision.Mode;
                if (decision.Mode == PlayMode.None)
                {
                    return;
                }

                if (!wholeCopy)
                {
                    info = null;
                    if (copy is not null)
                    {
                        File.Delete(copy);
                        copy = null;
                    }
                }
            }

            var mode = media.PlayMode;
            if (!job.Convert || (!job.Forced && !VideoPlayback.NeedsRendition(mode)) || mode == PlayMode.None)
            {
                return;
            }

            if (mode != PlayMode.Remux && tools.Encoder is null)
            {
                await FailAsync(db, media, "This ffmpeg has no H.264 encoder (libx264).", ct);
                return;
            }

            reserved = 3 * media.Size;
            Interlocked.Add(ref _reserved, reserved);
            var free = cache.FreeTempBytes();
            if (free >= 0 && free < (local is null && copy is null ? media.Size : 0) + 2 * media.Size + Gb)
            {
                await FailAsync(db, media, "Not enough space to convert the video.", ct);
                return;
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

            job.Phase = "convert";
            job.Percent = 0;
            output = Path.Combine(cache.TempFolder, $"{Guid.NewGuid():n}.part");
            Directory.CreateDirectory(cache.TempFolder);
            var duration = info.DurationMs ?? media.DurationMs ?? 0;
            var arguments = VideoPlayback.Arguments(info, mode == PlayMode.Remux ? PlayMode.Remux : PlayMode.Transcode, input, output, background ? 2 : 0, tools.Encoder ?? "libx264");
            var timeout = TimeSpan.FromMilliseconds(Math.Max(15 * 60 * 1000.0, 4.0 * duration));
            var run = await tools.RunAsync("ffmpeg", arguments, ct, timeout, background, line =>
            {
                if (duration > 0 && (line.StartsWith("out_time_us=", StringComparison.Ordinal) || line.StartsWith("out_time_ms=", StringComparison.Ordinal))
                    && long.TryParse(line.AsSpan(12), NumberStyles.None, CultureInfo.InvariantCulture, out var us))
                {
                    job.Percent = Math.Clamp((int)(us / 10.0 / duration), 0, 99);
                }
            });
            if (run.Code != 0)
            {
                await FailAsync(db, media, run.LastError ?? $"ffmpeg ended with {run.Code}.", ct);
                return;
            }

            if (await CheckAsync(output, info, ct) is { } problem)
            {
                await FailAsync(db, media, problem, ct);
                return;
            }

            var bytes = new FileInfo(output).Length;
            await cache.StoreAsync(job.Key, output, ct);
            output = null;
            var now = DateTime.UtcNow;
            await VideoService.SameFile(db, media).ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayState, PlayState.Ready).SetProperty(m => m.PlayBytes, bytes)
                .SetProperty(m => m.PlayError, (string?)null).SetProperty(m => m.PlayUsedDate, background ? null : now), ct);
            _retry.TryRemove(job.Key, out _);
            log.LogInformation("Video {Path} prepared for the browser ({Mode}, {Bytes} bytes).", media.Path, mode, bytes);
            var limit = VideoService.LimitBytes(settings.Current);
            if (await VideoService.CacheBytesAsync(db, ct) > limit)
            {
                await VideoService.EvictAsync(db, cache, limit, ct);
            }
        }
        catch (TimeoutException ex)
        {
            await FailAsync(db, media, ex.Message, CancellationToken.None);
        }
        catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException && !ct.IsCancellationRequested)
        {
            // the storage (or the data volume) failed for a moment: the video waits and is tried again later
            var tries = _retry.TryGetValue(job.Key, out var before) ? before.Tries + 1 : 1;
            _retry[job.Key] = (tries, DateTime.UtcNow + Backoff[Math.Min(tries, Backoff.Length) - 1]);
            log.LogInformation("Video {Path} could not be read for now ({Message}); it is tried again later.", media.Path, StorageErrors.Message(ex));
        }
        finally
        {
            Interlocked.Add(ref _reserved, -reserved);
            Delete(copy);
            Delete(output);
        }
    }

    /// <summary>The facts ffprobe gave of a video of before, on every record of its file; the size as shown may change (pixels not square): its tile is made again.</summary>
    private static async Task SaveFactsAsync(AppDbContext db, Media media, VideoInfo? info, PlayDecision decision, CancellationToken ct)
    {
        var state = decision.Mode == PlayMode.None ? PlayState.Failed : VideoPlayback.NeedsRendition(decision.Mode) ? PlayState.Pending : PlayState.None;
        var error = decision.Mode == PlayMode.None ? decision.Reason : null;
        var audio = info?.AudioCodec;
        var rate = info?.FrameRate is { } r ? (float?)r : null;
        await VideoService.SameFile(db, media).ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayMode, decision.Mode).SetProperty(m => m.PlayCodecs, decision.Codecs)
            .SetProperty(m => m.PlayState, state).SetProperty(m => m.PlayError, error).SetProperty(m => m.AudioCodec, audio).SetProperty(m => m.FrameRate, rate), ct);
        if (info is { Width: > 0, Height: > 0 } && (info.Width != media.Width || info.Height != media.Height))
        {
            var (width, height) = (info.Width, info.Height);
            await VideoService.SameFile(db, media).ExecuteUpdateAsync(u => u.SetProperty(m => m.Width, width).SetProperty(m => m.Height, height)
                .SetProperty(m => m.ThumbState, ThumbState.Pending), ct);
        }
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
