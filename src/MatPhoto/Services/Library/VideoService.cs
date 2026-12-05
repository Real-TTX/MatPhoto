using MatPhoto.Data;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>What a request to play a video gets.</summary>
public enum PlayChoice
{
    /// <summary>The original file (it plays as it is).</summary>
    Original,

    /// <summary>The rendition of the cache.</summary>
    Rendition,

    /// <summary>The rendition is not there yet: 202, and a GET asks the worker for it.</summary>
    Prepare,

    /// <summary>It cannot be made (422).</summary>
    Failed,
}

/// <summary>The renditions of the videos as a whole: the numbers of the administration, a retry of the failed ones, the space of the cache.</summary>
public sealed record VideoStatus(int Ready, int Waiting, int Failed, long Bytes);

/// <summary>
/// The business layer of the play of a video: what a request gets (<see cref="Choose"/>), the numbers and the retry of the administration, the use of a rendition
/// (<see cref="TouchAsync"/>) and the cache kept to its size (<see cref="EvictAsync"/>: the least played first, never one played within a day) and free of
/// renditions no record has (<see cref="CleanUpAsync"/>). The records of one file (the same content hash, size and time) share one rendition and one state.
/// </summary>
public static class VideoService
{
    /// <summary>A rendition played within this time is never taken out of the cache (it may be playing).</summary>
    public static readonly TimeSpan KeepUsed = TimeSpan.FromHours(24);

    /// <summary>Whether a link plays the edited render of a video instead of the whole file: it is trimmed or its sound is removed (the visitor gets nothing of what was cut).</summary>
    public static bool LinkPlaysRender(Media media)
    {
        var edit = VideoEdit.FromJson(media.VideoEdit);
        return media.Type == MediaType.Video && (edit.Mute || edit.Trims(media.DurationMs ?? 0));
    }

    private const long Gb = 1024L * 1024 * 1024;

    /// <summary>
    /// What a request to play the video gets: the original of a video every browser plays (<see cref="PlayMode.Direct"/>) or the browser may play
    /// (<see cref="PlayMode.Browser"/>) – unless it asks for a <paramref name="rendition"/> because it could not –, else the rendition when it is ready, the
    /// failure, or a wait while it is made. Without ffmpeg (a development machine) always the original, as before there were renditions.
    /// </summary>
    public static PlayChoice Choose(Media media, bool rendition, bool toolsAvailable)
    {
        if (!toolsAvailable)
        {
            return PlayChoice.Original;
        }

        if (media.PlayMode == PlayMode.None)
        {
            return PlayChoice.Failed;
        }

        if (!rendition && !VideoPlayback.NeedsRendition(media.PlayMode))
        {
            return PlayChoice.Original;
        }

        return media.PlayState switch
        {
            PlayState.Ready => PlayChoice.Rendition,
            PlayState.Failed => PlayChoice.Failed,
            _ => PlayChoice.Prepare,
        };
    }

    /// <summary>The records of the file of a video (they share its rendition).</summary>
    public static IQueryable<Media> SameFile(AppDbContext db, Media media)
    {
        var (hash, size, modified) = (media.ContentHash, media.Size, media.FileModified);
        return db.Media.IgnoreQueryFilters().Where(m => m.Type == MediaType.Video && m.ContentHash == hash && m.Size == size && m.FileModified == modified);
    }

    /// <summary>Notes that the rendition was played (at most once an hour: a video asks for many ranges).</summary>
    public static async Task TouchAsync(AppDbContext db, Media media, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (media.PlayUsedDate is { } used && used > now.AddHours(-1))
        {
            return;
        }

        await SameFile(db, media).ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayUsedDate, now), ct);
    }

    /// <summary>The renditions ready, waiting and failed (videos shown in the library, a Live Photo's video too), and the bytes of the ready ones.</summary>
    public static async Task<VideoStatus> StatusAsync(AppDbContext db, CancellationToken ct = default)
    {
        var videos = db.Media.Where(m => m.Type == MediaType.Video);
        var counts = await videos.GroupBy(m => m.PlayState).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        return new VideoStatus(
            counts.Where(c => c.Key == PlayState.Ready).Sum(c => c.Count),
            counts.Where(c => c.Key == PlayState.Pending).Sum(c => c.Count),
            counts.Where(c => c.Key == PlayState.Failed).Sum(c => c.Count),
            await CacheBytesAsync(db, ct));
    }

    /// <summary>The bytes the renditions take (each file once).</summary>
    public static async Task<long> CacheBytesAsync(AppDbContext db, CancellationToken ct = default)
        => await db.Media.IgnoreQueryFilters().Where(m => m.Type == MediaType.Video && m.PlayState == PlayState.Ready)
            .GroupBy(m => new { m.ContentHash, m.Size, m.FileModified }).Select(g => g.Max(m => m.PlayBytes) ?? 0).SumAsync(ct);

    /// <summary>The failed renditions are made again (in the background, or when they are played); answers how many.</summary>
    public static async Task<int> RetryFailedAsync(AppDbContext db, CancellationToken ct = default)
    {
        var failed = db.Media.IgnoreQueryFilters().Where(m => m.Type == MediaType.Video && m.PlayState == PlayState.Failed);
        var count = await failed.Where(m => m.PlayMode == PlayMode.Unknown || m.PlayMode == PlayMode.Remux || m.PlayMode == PlayMode.Transcode || m.PlayMode == PlayMode.None)
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayState, PlayState.Pending).SetProperty(m => m.PlayMode, m => m.PlayMode == PlayMode.None ? PlayMode.Unknown : m.PlayMode)
                .SetProperty(m => m.PlayError, (string?)null), ct);

        // a rendition a browser asked for although the original should play: made again when it asks again
        count += await failed.ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayState, PlayState.None).SetProperty(m => m.PlayError, (string?)null), ct);
        return count;
    }

    /// <summary>The cache moved (another storage or folder): the renditions are made again where it is now (those that need one at once, the others when asked).</summary>
    public static async Task CacheMovedAsync(AppDbContext db, CancellationToken ct = default)
    {
        var ready = db.Media.IgnoreQueryFilters().Where(m => m.Type == MediaType.Video && m.PlayState == PlayState.Ready);
        await ready.Where(m => m.PlayMode == PlayMode.Unknown || m.PlayMode == PlayMode.Remux || m.PlayMode == PlayMode.Transcode)
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayState, PlayState.Pending).SetProperty(m => m.PlayBytes, (long?)null), ct);
        await ready.ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayState, PlayState.None).SetProperty(m => m.PlayBytes, (long?)null), ct);
    }

    /// <summary>
    /// Keeps the cache within <paramref name="limitBytes"/>: the renditions played least recently go first – those never played (made in the background) before
    /// all –, their records become <see cref="PlayState.Evicted"/> (made again only when they are played, never by the background, which would make and evict them
    /// in a circle), never one played within <see cref="KeepUsed"/> (the limit is soft then) and never <paramref name="keep"/> (the rendition just made for somebody
    /// who plays it). Answers the bytes taken out.
    /// </summary>
    public static async Task<long> EvictAsync(AppDbContext db, VideoCache cache, long limitBytes, CancellationToken ct = default, string? keep = null)
    {
        var files = await db.Media.IgnoreQueryFilters().Where(m => m.Type == MediaType.Video && m.PlayState == PlayState.Ready)
            .GroupBy(m => new { m.ContentHash, m.Size, m.FileModified })
            .Select(g => new { g.Key.ContentHash, g.Key.Size, g.Key.FileModified, Bytes = g.Max(m => m.PlayBytes) ?? 0, Used = g.Max(m => m.PlayUsedDate) })
            .ToListAsync(ct);
        var total = files.Sum(f => f.Bytes);
        var recent = DateTime.UtcNow - KeepUsed;
        var freed = 0L;
        foreach (var file in files.Where(f => (f.Used is null || f.Used < recent) && VideoCache.KeyOf(f.ContentHash, f.Size, f.FileModified) != keep).OrderBy(f => f.Used ?? DateTime.MinValue))
        {
            if (total - freed <= limitBytes)
            {
                break;
            }

            await cache.DeleteAsync(VideoCache.KeyOf(file.ContentHash, file.Size, file.FileModified), ct);
            await db.Media.IgnoreQueryFilters()
                .Where(m => m.Type == MediaType.Video && m.ContentHash == file.ContentHash && m.Size == file.Size && m.FileModified == file.FileModified && m.PlayState == PlayState.Ready)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayState, PlayState.Evicted).SetProperty(m => m.PlayBytes, (long?)null), ct);
            freed += file.Bytes;
        }

        return freed;
    }

    /// <summary>The limit of the cache of the settings in bytes.</summary>
    public static long LimitBytes(LibraryOptions options) => options.VideoCacheGb * Gb;

    /// <summary>
    /// The housekeeping of the renditions: the cache kept to its size (<see cref="EvictAsync"/>), and the renditions no ready record has any more (a file changed,
    /// deleted, evicted) deleted – not one written within the last hour (the worker may be about to save its record). Answers how many files went.
    /// </summary>
    public static async Task<int> CleanUpAsync(AppDbContext db, VideoCache cache, long limitBytes, CancellationToken ct = default)
    {
        await EvictAsync(db, cache, limitBytes, ct);
        var ready = (await db.Media.IgnoreQueryFilters().Where(m => m.Type == MediaType.Video && m.PlayState == PlayState.Ready)
                .Select(m => new { m.ContentHash, m.Size, m.FileModified }).Distinct().ToListAsync(ct))
            .Select(f => VideoCache.KeyOf(f.ContentHash, f.Size, f.FileModified)).ToHashSet(StringComparer.Ordinal);
        var removed = 0;
        var recent = DateTime.UtcNow.AddHours(-1);
        foreach (var (key, modified) in await cache.KeysAsync(ct))
        {
            if (!ready.Contains(key) && modified < recent)
            {
                await cache.DeleteAsync(key, ct);
                removed++;
            }
        }

        // the edited renders a day after their last download; the timeline pictures of files no record has
        foreach (var (key, modified) in await cache.KeysAsync(ct, CacheKind.Render))
        {
            if (modified < DateTime.UtcNow - KeepUsed)
            {
                await cache.DeleteAsync(key, ct, CacheKind.Render);
                removed++;
            }
        }

        var files = (await db.Media.IgnoreQueryFilters().Where(m => m.Type == MediaType.Video).Select(m => new { m.ContentHash, m.Size, m.FileModified }).Distinct()
            .ToListAsync(ct)).Select(f => VideoCache.KeyOf(f.ContentHash, f.Size, f.FileModified)).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, modified) in await cache.KeysAsync(ct, CacheKind.Strip))
        {
            if (!files.Contains(key) && modified < recent)
            {
                await cache.DeleteAsync(key, ct, CacheKind.Strip);
                removed++;
            }
        }

        return removed;
    }
}
