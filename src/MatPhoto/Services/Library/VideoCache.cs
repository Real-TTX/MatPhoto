using System.Security.Cryptography;
using System.Text;
using MatPhoto.Data;
using MatPhoto.Services.Storages;

namespace MatPhoto.Services.Library;

/// <summary>What a file of the video cache is: the rendition that plays (<c>v</c>), an edited render to download (<c>r</c>), the pictures of a timeline (<c>b</c>).</summary>
public enum CacheKind
{
    Play,
    Render,
    Strip,
}

/// <summary>
/// The renditions of the videos (<see cref="VideoWorker"/>): MP4 files beside the thumbnails, in the data volume (<c>/data/cache/v/ab/&lt;key&gt;.mp4</c>) or in the
/// cache folder of the storage the administration chose; beside them the edited renders (<c>r</c>) and the pictures of the timelines (<c>b</c>). A rendition is
/// keyed by the content hash, the size and the time of the file and the <see cref="VideoPlayback.EncoderRevision"/> (<see cref="KeyOf(string, long, DateTime)"/>):
/// the hash of a large video is only its size, start and end, so a file changed in its middle gets another key all the same; two records of the same file share
/// one rendition.
/// </summary>
public sealed class VideoCache(ThumbnailCache thumbnails, StorageConnections connections, LibrarySettings settings, IConfiguration configuration)
{
    private readonly string _data = configuration["DataDirectory"] ?? "/data";

    /// <summary>Where the worker copies and converts (deleted after each job and at every start).</summary>
    public string TempFolder => Path.Combine(_data, "tmp", "video");

    /// <summary>The folder of the cache in the data volume.</summary>
    private string LocalFolder(CacheKind kind) => Path.Combine(thumbnails.LocalRoot, Folder(kind));

    public static string KeyOf(string contentHash, long size, DateTime fileModified)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"video-play-{VideoPlayback.EncoderRevision}|{contentHash}|{size}|{DateTime.SpecifyKind(fileModified, DateTimeKind.Utc).Ticks}")));

    public static string KeyOf(Media media) => KeyOf(media.ContentHash, media.Size, media.FileModified);

    /// <summary>Puts a finished rendition into the cache (the file is moved or copied there and is gone afterwards).</summary>
    public async Task StoreAsync(string key, string file, CancellationToken ct, CacheKind kind = CacheKind.Play)
    {
        if (await thumbnails.StorageAsync(ct) is { } storage)
        {
            // written under another name and then renamed: a rendition being played is never overwritten while it is read
            var provider = connections.Create(storage);
            var target = RelativePath(key, kind);
            var part = $"{target}.{Guid.NewGuid():n}.part";
            await using (var content = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            {
                await provider.WriteAsync(part, content, content.Length, overwrite: true, ct);
            }

            try
            {
                await provider.MoveAsync(part, target, overwrite: true, ct);
            }
            catch
            {
                try
                {
                    await provider.DeleteAsync(part, CancellationToken.None);
                }
                catch (Exception ex) when (ex is StorageException or IOException)
                {
                    // the housekeeping cannot see it (no key), it stays – rare
                }

                throw;
            }

            File.Delete(file);
            return;
        }

        var path = LocalPath(key, kind);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await ThumbnailCache.MoveIntoAsync(file, path);
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct, CacheKind kind = CacheKind.Play)
    {
        if (await thumbnails.StorageAsync(ct) is { } storage)
        {
            return await connections.Create(storage).GetAsync(RelativePath(key, kind), ct) is { IsFolder: false, Size: > 0 };
        }

        return File.Exists(LocalPath(key, kind));
    }

    /// <summary>
    /// A file of the cache as the answer of a request, with ranges (a video is wound); null when it is not there. <paramref name="download"/> names the file of a
    /// download (an edited render), else a video is shown inline; a strip is a JPEG.
    /// </summary>
    public async Task<IResult?> ServeAsync(HttpContext http, string key, string fileName, CancellationToken ct, CacheKind kind = CacheKind.Play, string? download = null)
    {
        var mime = kind == CacheKind.Strip ? "image/jpeg" : "video/mp4";
        var name = download ?? Path.GetFileNameWithoutExtension(fileName) + Extension(kind);
        if (await thumbnails.StorageAsync(ct) is { } storage)
        {
            var entry = await connections.Create(storage).GetAsync(RelativePath(key, kind), ct);
            if (entry is not { IsFolder: false, Size: > 0 })
            {
                return null;
            }

            Used(key, kind);
            return await LibraryEndpoints.OriginalAsync(http, connections, storage, entry.Path, name, mime, entry.Size, entry.Modified, download: download is not null);
        }

        var path = LocalPath(key, kind);
        if (!File.Exists(path))
        {
            return null;
        }

        Used(key, kind);
        LibraryEndpoints.OriginalHeaders(http);
        return Results.File(path, mime, download, new DateTimeOffset(File.GetLastWriteTimeUtc(path)), enableRangeProcessing: true);
    }

    /// <summary>A file of the cache to read whole (the ZIP of a link puts a render in); null when it is not there.</summary>
    public async Task<(Stream Content, DateTime Modified)?> OpenReadAsync(string key, CacheKind kind, CancellationToken ct)
    {
        if (await thumbnails.StorageAsync(ct) is { } storage)
        {
            var provider = connections.Create(storage);
            if (await provider.GetAsync(RelativePath(key, kind), ct) is not { IsFolder: false, Size: > 0 } entry)
            {
                return null;
            }

            Used(key, kind);
            return (await provider.OpenReadAsync(entry.Path, 0, ct), entry.Modified);
        }

        try
        {
            var path = LocalPath(key, kind);
            var content = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
            Used(key, kind);
            return (content, File.GetLastWriteTimeUtc(path));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Notes that a render was downloaded now: an empty file in the data volume (<c>r-used/ab/&lt;key&gt;</c>) whose time is the last use, wherever the cache
    /// lies – a storage keeps the time a file was written, and a render goes a day after its last use, not after it was made (<see cref="KeysAsync"/>).
    /// </summary>
    private void Used(string key, CacheKind kind)
    {
        if (kind != CacheKind.Render)
        {
            return;
        }

        try
        {
            var path = UsedPath(key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the next use notes it (meanwhile the render counts from when it was made)
        }
    }

    private DateTime? LastUsed(string key) => File.Exists(UsedPath(key)) ? File.GetLastWriteTimeUtc(UsedPath(key)) : null;

    private string UsedPath(string key) => Path.Combine(thumbnails.LocalRoot, "r-used", key[..2], key);

    public async Task DeleteAsync(string key, CancellationToken ct, CacheKind kind = CacheKind.Play)
    {
        if (kind == CacheKind.Render && File.Exists(UsedPath(key)))
        {
            File.Delete(UsedPath(key));
        }

        if (await thumbnails.StorageAsync(ct) is { } storage)
        {
            try
            {
                await connections.Create(storage).DeleteAsync(RelativePath(key, kind), ct);
            }
            catch (StorageException e) when (e.Code is StorageError.NotFound)
            {
                // gone already
            }

            return;
        }

        File.Delete(LocalPath(key, kind));
    }

    /// <summary>
    /// The key and the time of every file of a kind in the cache (the housekeeping deletes those no record has); of a render the time of its last use when it
    /// was used since it was made.
    /// </summary>
    public async Task<IReadOnlyList<(string Key, DateTime Modified)>> KeysAsync(CancellationToken ct, CacheKind kind = CacheKind.Play)
    {
        var files = await FilesAsync(kind, ct);
        return kind != CacheKind.Render ? files
            : files.Select(f => (f.Key, LastUsed(f.Key) is { } used && used > f.Modified ? used : f.Modified)).ToList();
    }

    private async Task<IReadOnlyList<(string Key, DateTime Modified)>> FilesAsync(CacheKind kind, CancellationToken ct)
    {
        var keys = new List<(string, DateTime)>();
        if (await thumbnails.StorageAsync(ct) is { } storage)
        {
            var provider = connections.Create(storage);
            var root = $"{settings.Current.CacheFolder.Trim('/')}/{Folder(kind)}";
            if (await provider.GetAsync(root, ct) is not { IsFolder: true })
            {
                return [];
            }

            foreach (var folder in (await provider.ListAsync(root, ct)).Where(e => e.IsFolder))
            {
                foreach (var file in (await provider.ListAsync(folder.Path, ct)).Where(e => !e.IsFolder))
                {
                    if (KeyOfFile(file.Name, kind) is { } key)
                    {
                        keys.Add((key, file.Modified));
                    }
                }
            }

            return keys;
        }

        if (Directory.Exists(LocalFolder(kind)))
        {
            foreach (var file in new DirectoryInfo(LocalFolder(kind)).EnumerateFiles("*" + Extension(kind), SearchOption.AllDirectories))
            {
                if (KeyOfFile(file.Name, kind) is { } key)
                {
                    keys.Add((key, file.LastWriteTimeUtc));
                }
            }
        }

        return keys;
    }

    /// <summary>
    /// Deletes every rendition of a place the cache had (the administration chose another one): the folder <c>v</c> of the data volume, or of the cache folder of
    /// <paramref name="storage"/> – MatPhoto's own folder, nothing else is in it. The thumbnails stay there, as always.
    /// </summary>
    public async Task DropAsync(Storage? storage, string folder, CancellationToken ct)
    {
        if (storage is null)
        {
            foreach (var kind in Enum.GetValues<CacheKind>().Where(k => Directory.Exists(LocalFolder(k))))
            {
                Directory.Delete(LocalFolder(kind), recursive: true);
            }

            return;
        }

        var provider = connections.Create(storage);
        foreach (var kind in Enum.GetValues<CacheKind>())
        {
            var root = $"{folder.Trim('/')}/{Folder(kind)}";
            if (await provider.GetAsync(root, ct) is { IsFolder: true })
            {
                await provider.DeleteAsync(root, ct);
            }
        }
    }

    /// <summary>Deletes what a worker left in its folder (at the start: nothing runs yet).</summary>
    public void ClearTemp()
    {
        if (!Directory.Exists(TempFolder))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(TempFolder))
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // in use: the housekeeping takes it later
            }
        }
    }

    /// <summary>The free bytes where the worker copies and converts (-1 when unknown).</summary>
    public long FreeTempBytes()
    {
        try
        {
            Directory.CreateDirectory(TempFolder);
            return new DriveInfo(Path.GetFullPath(TempFolder)).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    private static string? KeyOfFile(string name, CacheKind kind)
        => name.EndsWith(Extension(kind), StringComparison.Ordinal) && ThumbnailCache.IsHash(name[..^4]) ? name[..^4] : null;

    private string RelativePath(string key, CacheKind kind) => $"{settings.Current.CacheFolder.Trim('/')}/{Folder(kind)}/{key[..2]}/{key}{Extension(kind)}";

    private static string Folder(CacheKind kind) => kind switch { CacheKind.Render => "r", CacheKind.Strip => "b", _ => "v" };

    private static string Extension(CacheKind kind) => kind == CacheKind.Strip ? ".jpg" : ".mp4";

    /// <summary>Whether the cache lies in the data volume (not on a storage).</summary>
    public async Task<bool> IsLocalAsync(CancellationToken ct) => await thumbnails.StorageAsync(ct) is null;

    /// <summary>The file of the cache in the data volume (ffmpeg reads a rendition there for a poster or the strip); null when the cache lies on a storage or has none.</summary>
    public async Task<string?> LocalFileAsync(string key, CacheKind kind, CancellationToken ct)
        => await thumbnails.StorageAsync(ct) is null && File.Exists(LocalPath(key, kind)) ? LocalPath(key, kind) : null;

    private string LocalPath(string key, CacheKind kind) => Path.Combine(LocalFolder(kind), key[..2], key + Extension(kind));
}
