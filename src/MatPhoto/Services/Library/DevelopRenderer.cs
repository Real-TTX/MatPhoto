using System.Collections.Concurrent;
using ImageMagick;
using MatPhoto.Data;
using MatPhoto.Services.Storages;

namespace MatPhoto.Services.Library;

/// <summary>
/// The developed pictures of a photo with a development (<see cref="Media.DevelopHash"/>): the tile and the preview are made from the original when they are first
/// asked for (or right after an app changed the development) and kept in the cache under the key of the development, so the photo as it was stays there too. A
/// developed download is made in full size each time. Two requests for the same photo wait for one rendering.
/// </summary>
public sealed class DevelopRenderer(ThumbnailCache cache, StorageConnections connections, LibrarySettings settings, ILogger<DevelopRenderer> log, VideoPosters? posters = null)
{
    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> _running = new(StringComparer.Ordinal);

    /// <summary>The developed tile or preview of a photo (made when it is missing); null when the photo has no development or cannot be read.</summary>
    public async Task<byte[]?> ReadAsync(Media media, ThumbKind kind, CancellationToken ct)
    {
        if (media.DevelopHash is not { } key)
        {
            return null;
        }

        var data = await cache.ReadAsync(key, kind, ct);
        if (data is not null || !await EnsureAsync(media, ct))
        {
            return data;
        }

        return await cache.ReadAsync(key, kind, ct);
    }

    /// <summary>Makes the developed tile and preview of a photo unless they are in the cache. False when it cannot (no development, not a photo, the file is unreadable).</summary>
    public async Task<bool> EnsureAsync(Media media, CancellationToken ct)
    {
        if (media.Type == MediaType.Video)
        {
            // the cover picture of an edited video: ffmpeg, never the photo pipeline (which would read the whole video into memory)
            return posters is not null && await posters.EnsureAsync(media, ct);
        }

        if (media.DevelopHash is not { } key || media.Type != MediaType.Photo || media.Storage is null)
        {
            return false;
        }

        if (await cache.ExistsAsync(key, ThumbKind.Thumb, ct) && await cache.ExistsAsync(key, ThumbKind.Preview, ct))
        {
            return true;
        }

        var storage = media.Storage;
        var path = media.Path;
        var develop = DevelopSettings.FromJson(media.Develop);
        var task = _running.GetOrAdd(key, _ => new Lazy<Task<bool>>(async () =>
        {
            try
            {
                return await RenderAsync(storage, path, key, develop);
            }
            finally
            {
                _running.TryRemove(key, out Lazy<Task<bool>>? _);
            }
        }));
        return await task.Value.WaitAsync(ct);
    }

    /// <summary>
    /// The photo developed in full size as a JPEG (the download of the developed photo); null when it cannot be read. <paramref name="whole"/>: for an editor – every
    /// pixel of a RAW (<see cref="ImageRenderer.Decode"/>).
    /// </summary>
    public async Task<byte[]?> FullAsync(Media media, CancellationToken ct, int quality = 92, bool whole = false)
    {
        if (media.Storage is null || media.Type != MediaType.Photo)
        {
            return null;
        }

        var bytes = await ReadOriginalAsync(media.Storage, media.Path, ct);
        var develop = DevelopSettings.FromJson(media.Develop);
        try
        {
            return await ImageRenderer.GatedAsync(() =>
            {
                var image = Load(bytes, media.Path, 0, whole);
                image = DevelopEngine.Develop(image, develop);
                using (image)
                {
                    return ImageRenderer.Jpeg(image, quality);
                }
            }, ct);
        }
        catch (MagickException ex)
        {
            log.LogInformation("{Path} could not be developed: {Message}", media.Path, ex.Message);
            return null;
        }
    }

    private async Task<bool> RenderAsync(Storage storage, string path, string key, DevelopSettings develop)
    {
        try
        {
            var bytes = await ReadOriginalAsync(storage, path, CancellationToken.None);
            var options = settings.Current;

            // a crop takes a part of the photo: decode so much more that the part still fills the preview
            var share = Math.Max(0.1, Math.Max(develop.CropRight - develop.CropLeft, develop.CropBottom - develop.CropTop));
            var decode = (int)Math.Min(16384, options.PreviewSize * 2 / share);
            var (thumb, preview) = await ImageRenderer.GatedAsync(() =>
            {
                var image = Load(bytes, path, decode);
                image = DevelopEngine.Develop(image, develop);
                using (image)
                {
                    return ImageRenderer.Renditions(image, options.ThumbnailHeight, options.PreviewSize, options.ThumbnailQuality);
                }
            }, CancellationToken.None);
            await cache.WriteAsync(key, ThumbKind.Thumb, thumb, CancellationToken.None);
            await cache.WriteAsync(key, ThumbKind.Preview, preview, CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is MagickException or StorageException or IOException or InvalidOperationException)
        {
            log.LogInformation("{Path} could not be developed: {Message}", path, ex.Message);
            return false;
        }
    }

    /// <summary>The picture of a file as it is shown (turned by the camera, sRGB, on white).</summary>
    private static MagickImage Load(byte[] bytes, string path, int decodeSize, bool whole = false)
    {
        var format = MediaFormats.Of(path);
        var orientation = 1;
        if (format is { IsRaw: true })
        {
            using var stream = new MemoryStream(bytes, writable: false);
            orientation = MetadataReader.Read(stream, format).Orientation;
        }

        var image = ImageRenderer.Decode(bytes, Path.GetExtension(path), decodeSize, orientation, out _, out _, whole);
        ImageRenderer.Normalize(image);
        return image;
    }

    private async Task<byte[]> ReadOriginalAsync(Storage storage, string path, CancellationToken ct)
    {
        var provider = connections.Create(storage);
        await using var stream = await provider.OpenReadAsync(path, 0, ct);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        if (buffer.Length > MediaIndexer.MaxPhotoBytes)
        {
            throw new StorageException(StorageError.TooLarge);
        }

        return buffer.ToArray();
    }
}
