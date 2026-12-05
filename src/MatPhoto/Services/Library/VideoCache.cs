using System.Security.Cryptography;
using System.Text;
using MatPhoto.Data;
using MatPhoto.Services.Storages;

namespace MatPhoto.Services.Library;

/// <summary>
/// The renditions of the videos (<see cref="VideoWorker"/>): MP4 files beside the thumbnails, in the data volume (<c>/data/cache/v/ab/&lt;key&gt;.mp4</c>) or in the
/// cache folder of the storage the administration chose. A rendition is keyed by the content hash, the size and the time of the file and the
/// <see cref="VideoPlayback.EncoderRevision"/> (<see cref="KeyOf(string, long, DateTime)"/>): the hash of a large video is only its size, start and end, so a file
/// changed in its middle gets another key all the same; two records of the same file share one rendition.
/// </summary>
public sealed class VideoCache(ThumbnailCache thumbnails, StorageConnections connections, LibrarySettings settings, IConfiguration configuration)
{
    private readonly string _data = configuration["DataDirectory"] ?? "/data";

    /// <summary>Where the worker copies and converts (deleted after each job and at every start).</summary>
    public string TempFolder => Path.Combine(_data, "tmp", "video");

    /// <summary>The folder of the cache in the data volume.</summary>
    private string LocalRoot => Path.Combine(thumbnails.LocalRoot, "v");

    public static string KeyOf(string contentHash, long size, DateTime fileModified)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"video-play-{VideoPlayback.EncoderRevision}|{contentHash}|{size}|{DateTime.SpecifyKind(fileModified, DateTimeKind.Utc).Ticks}")));

    public static string KeyOf(Media media) => KeyOf(media.ContentHash, media.Size, media.FileModified);

    /// <summary>Puts a finished rendition into the cache (the file is moved or copied there and is gone afterwards).</summary>
    public async Task StoreAsync(string key, string file, CancellationToken ct)
    {
        if (await thumbnails.StorageAsync(ct) is { } storage)
        {
            // written under another name and then renamed: a rendition being played is never overwritten while it is read
            var provider = connections.Create(storage);
            var target = RelativePath(key);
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

        var path = LocalPath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Move(file, path, overwrite: true);
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        if (await thumbnails.StorageAsync(ct) is { } storage)
        {
            return await connections.Create(storage).GetAsync(RelativePath(key), ct) is { IsFolder: false, Size: > 0 };
        }

        return File.Exists(LocalPath(key));
    }

    /// <summary>The rendition as the answer of a request, with ranges (a video is wound); null when it is not in the cache.</summary>
    public async Task<IResult?> ServeAsync(HttpContext http, string key, string fileName, CancellationToken ct)
    {
        var name = Path.GetFileNameWithoutExtension(fileName) + ".mp4";
        if (await thumbnails.StorageAsync(ct) is { } storage)
        {
            var entry = await connections.Create(storage).GetAsync(RelativePath(key), ct);
            return entry is { IsFolder: false, Size: > 0 }
                ? await LibraryEndpoints.OriginalAsync(http, connections, storage, entry.Path, name, "video/mp4", entry.Size, entry.Modified, download: false)
                : null;
        }

        var path = LocalPath(key);
        if (!File.Exists(path))
        {
            return null;
        }

        LibraryEndpoints.OriginalHeaders(http);
        return Results.File(path, "video/mp4", null, new DateTimeOffset(File.GetLastWriteTimeUtc(path)), enableRangeProcessing: true);
    }

    public async Task DeleteAsync(string key, CancellationToken ct)
    {
        if (await thumbnails.StorageAsync(ct) is { } storage)
        {
            try
            {
                await connections.Create(storage).DeleteAsync(RelativePath(key), ct);
            }
            catch (StorageException e) when (e.Code is StorageError.NotFound)
            {
                // gone already
            }

            return;
        }

        File.Delete(LocalPath(key));
    }

    /// <summary>The key and the time of every rendition in the cache (the housekeeping deletes those no record has).</summary>
    public async Task<IReadOnlyList<(string Key, DateTime Modified)>> KeysAsync(CancellationToken ct)
    {
        var keys = new List<(string, DateTime)>();
        if (await thumbnails.StorageAsync(ct) is { } storage)
        {
            var provider = connections.Create(storage);
            var root = $"{settings.Current.CacheFolder.Trim('/')}/v";
            if (await provider.GetAsync(root, ct) is not { IsFolder: true })
            {
                return [];
            }

            foreach (var folder in (await provider.ListAsync(root, ct)).Where(e => e.IsFolder))
            {
                foreach (var file in (await provider.ListAsync(folder.Path, ct)).Where(e => !e.IsFolder))
                {
                    if (KeyOfFile(file.Name) is { } key)
                    {
                        keys.Add((key, file.Modified));
                    }
                }
            }

            return keys;
        }

        if (Directory.Exists(LocalRoot))
        {
            foreach (var file in new DirectoryInfo(LocalRoot).EnumerateFiles("*.mp4", SearchOption.AllDirectories))
            {
                if (KeyOfFile(file.Name) is { } key)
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
            if (Directory.Exists(LocalRoot))
            {
                Directory.Delete(LocalRoot, recursive: true);
            }

            return;
        }

        var provider = connections.Create(storage);
        var root = $"{folder.Trim('/')}/v";
        if (await provider.GetAsync(root, ct) is { IsFolder: true })
        {
            await provider.DeleteAsync(root, ct);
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

    private static string? KeyOfFile(string name)
        => name.EndsWith(".mp4", StringComparison.Ordinal) && ThumbnailCache.IsHash(name[..^4]) ? name[..^4] : null;

    private string RelativePath(string key) => $"{settings.Current.CacheFolder.Trim('/')}/v/{key[..2]}/{key}.mp4";

    private string LocalPath(string key) => Path.Combine(LocalRoot, key[..2], key + ".mp4");
}
