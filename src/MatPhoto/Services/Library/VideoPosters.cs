using System.Collections.Concurrent;
using System.Globalization;
using ImageMagick;
using MatPhoto.Data;
using MatPhoto.Services.Storages;

namespace MatPhoto.Services.Library;

/// <summary>
/// The tile and the preview of an edited video (<see cref="Media.DevelopHash"/>: <see cref="VideoEdit.KeyOf"/>): its cover picture, turned and mirrored as set,
/// its pixels made square, made by ffmpeg when first asked for and kept in the cache under the key. One at a time (a grid of edited videos never starts one ffmpeg
/// per tile, nor copies a dozen videos of a NAS at once); the rendition is read when it is in the data volume (local, upright), else the original – local, or
/// a copy of it. A cover picture behind the last frame gives the last frame. One that cannot be made now is tried again 5, 15, 60 minutes later (meanwhile the
/// picture as it is answers, kept by nobody).
/// </summary>
public sealed class VideoPosters(VideoTools tools, VideoCache videos, ThumbnailCache cache, StorageConnections connections, LibrarySettings settings, ILogger<VideoPosters> log)
{
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(60)];

    private readonly SemaphoreSlim _gate = new(1);
    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> _running = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (int Tries, DateTime Until)> _failed = new(StringComparer.Ordinal);

    /// <summary>Makes the tile and the preview of an edited video unless the cache has them; false when they cannot be made now.</summary>
    public async Task<bool> EnsureAsync(Media media, CancellationToken ct)
    {
        if (media.DevelopHash is not { } key || media.Type != MediaType.Video || media.Storage is null || !tools.IsAvailable)
        {
            return false;
        }

        if (await cache.ExistsAsync(key, ThumbKind.Thumb, ct) && await cache.ExistsAsync(key, ThumbKind.Preview, ct))
        {
            return true;
        }

        if (_failed.TryGetValue(key, out var failed) && failed.Until > DateTime.UtcNow)
        {
            return false;
        }

        var task = _running.GetOrAdd(key, _ => new Lazy<Task<bool>>(async () =>
        {
            try
            {
                await _gate.WaitAsync(CancellationToken.None);
                try
                {
                    var made = await MakeAsync(media, key);
                    if (made == true)
                    {
                        _failed.TryRemove(key, out (int, DateTime) _);
                    }
                    else if (made == false)
                    {
                        var tries = _failed.TryGetValue(key, out var before) ? before.Tries + 1 : 1;
                        _failed[key] = (tries, DateTime.UtcNow + Backoff[Math.Min(tries, Backoff.Length) - 1]);
                    }

                    return made == true;
                }
                finally
                {
                    _gate.Release();
                }
            }
            finally
            {
                _running.TryRemove(key, out Lazy<Task<bool>>? _);
            }
        }));
        return await task.Value.WaitAsync(ct);
    }

    /// <summary>Makes the pictures; false when they cannot be made (tried again later), null when the cache refused them for the moment (tried again at once).</summary>
    private async Task<bool?> MakeAsync(Media media, string key)
    {
        var develop = DevelopSettings.FromJson(media.Develop);
        var edit = VideoEdit.FromJson(media.VideoEdit);
        var posterMs = edit.PosterMs(media.DurationMs ?? 0);
        string? copy = null;
        var output = Path.Combine(videos.TempFolder, $"{Guid.NewGuid():n}.jpg");
        try
        {
            Directory.CreateDirectory(videos.TempFolder);
            var input = media.PlayState == PlayState.Ready ? await videos.LocalFileAsync(VideoCache.KeyOf(media), CacheKind.Play, CancellationToken.None) : null;
            if (input is null)
            {
                var provider = connections.Create(media.Storage!);
                input = provider.LocalPathOf(media.Path)
                    ?? (copy = await MediaIndexer.CopyAsync(provider, media.Path, media.Size, videos.TempFolder, whole: true, null, CancellationToken.None));
            }

            var info = await tools.InfoAsync(input, CancellationToken.None);
            if (info is not { HasVideo: true })
            {
                return false;
            }

            var filter = Filter(info, develop.Rotation, develop.FlipHorizontal);
            var run = await tools.RunAsync("ffmpeg", Arguments(input, output, posterMs, filter), CancellationToken.None, TimeSpan.FromMinutes(5));
            if (run.Code != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
            {
                // a cover picture behind the last frame: the last frame
                var last = await tools.RunAsync("ffmpeg", LastFrameArguments(input, output, filter), CancellationToken.None, TimeSpan.FromMinutes(5));
                if (last.Code != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
                {
                    log.LogInformation("No cover picture of {Path}: {Error}", media.Path, last.LastError ?? run.LastError);
                    return false;
                }
            }

            var options = settings.Current;
            var rendered = await ImageRenderer.RenderAsync(await File.ReadAllBytesAsync(output), ".jpg", options.ThumbnailHeight, options.PreviewSize, options.ThumbnailQuality,
                CancellationToken.None);
            try
            {
                await cache.WriteAsync(key, ThumbKind.Thumb, rendered.Thumb, CancellationToken.None);
                await cache.WriteAsync(key, ThumbKind.Preview, rendered.Preview, CancellationToken.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // a file held a moment (a virus scanner …): no reason to wait, the next request makes it again
                log.LogWarning(ex, "The cover picture of {Path} could not be put into the cache.", media.Path);
                return null;
            }

            return true;
        }
        catch (Exception ex) when (ex is StorageException or IOException or MagickException or FfmpegTimeoutException or UnauthorizedAccessException)
        {
            log.LogInformation("No cover picture of {Path} for now: {Message}", media.Path, ex.Message);
            return false;
        }
        finally
        {
            File.Delete(output);
            if (copy is not null)
            {
                File.Delete(copy);
            }
        }
    }

    /// <summary>
    /// The filter of an edited picture of a video: its pixels made square, then turned clockwise by quarters on top of the file's own turn (ffmpeg applies that
    /// first) and mirrored after the turn – the order of the develop pipeline of the photos. Null when nothing is to do.
    /// </summary>
    public static string? Filter(VideoInfo info, int rotation, bool flip)
    {
        var parts = new List<string>();
        if (!info.SquarePixels)
        {
            parts.Add("scale=w='trunc(iw*sar/2)*2':h=ih,setsar=1");
        }

        parts.AddRange(Geometry(rotation, flip));
        return parts.Count == 0 ? null : string.Join(',', parts);
    }

    /// <summary>The turn (quarters clockwise) and the mirror after it as ffmpeg filters.</summary>
    public static IEnumerable<string> Geometry(int rotation, bool flip)
    {
        switch (((rotation % 4) + 4) % 4)
        {
            case 1:
                yield return "transpose=clock";
                break;
            case 2:
                yield return "hflip,vflip";
                break;
            case 3:
                yield return "transpose=cclock";
                break;
        }

        if (flip)
        {
            yield return "hflip";
        }
    }

    /// <summary>The frame at <paramref name="posterMs"/> (the first frame whose time is at least the value minus a millisecond, as ThixPhoto shows it).</summary>
    public static List<string> Arguments(string input, string output, int posterMs, string? filter)
    {
        List<string> args = ["-hide_banner", "-nostdin", "-loglevel", "error", "-ss", Seconds(Math.Max(0, posterMs - 1)), .. VideoTools.InputArguments(input), "-frames:v", "1"];
        if (filter is not null)
        {
            args.AddRange(["-vf", filter]);
        }

        args.AddRange(["-q:v", "2", "-f", "image2", "-y", output]);
        return args;
    }

    private static List<string> LastFrameArguments(string input, string output, string? filter)
    {
        List<string> args = ["-hide_banner", "-nostdin", "-loglevel", "error", "-sseof", "-1", .. VideoTools.InputArguments(input), "-update", "1"];
        if (filter is not null)
        {
            args.AddRange(["-vf", filter]);
        }

        args.AddRange(["-q:v", "2", "-f", "image2", "-y", output]);
        return args;
    }

    /// <summary>Milliseconds as ffmpeg's seconds (<c>1.234</c>).</summary>
    public static string Seconds(int ms) => (ms / 1000m).ToString("0.###", CultureInfo.InvariantCulture);
}
