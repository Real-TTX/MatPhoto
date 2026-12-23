using MatPhoto.Data;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>
/// The names the files of a run get in the folders they go into. A Live Photo is a photo and a short video of one name in one folder, so a name says more than
/// whether it is free: the two halves get one together (<c>IMG_0001 (2).HEIC</c> with <c>IMG_0001 (2).MOV</c>), and never one that would make a Live Photo out
/// of the photo of one phone and the video of another. What lies in a folder is listed once.
/// </summary>
internal sealed class ImportNames(AppDbContext db)
{
    private readonly Dictionary<(long Storage, string Folder), Listing> _listings = [];

    private sealed class Listing
    {
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>What is there under a name without its extension.</summary>
        public Dictionary<string, (bool Photo, bool Video)> Stems { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void Add(string name)
        {
            Names.Add(name);
            if (MediaFormats.Of(name) is { } format)
            {
                var stem = Path.GetFileNameWithoutExtension(name);
                var there = Stems.GetValueOrDefault(stem);
                Stems[stem] = (there.Photo || format.Type == MediaType.Photo, there.Video || format.Type == MediaType.Video);
            }
        }
    }

    /// <summary>
    /// The paths of files that belong together (the halves of a Live Photo, a RAW and its JPEG) in a folder: under the names they have, else with <c>(2)</c> …
    /// <paramref name="strict"/>: files of a phone, which says itself what is a Live Photo – no other file may look like the half of one.
    /// <paramref name="stem"/>: the name of the half that is there already.
    /// </summary>
    public async Task<IReadOnlyList<string>> FreeAsync(IStorageProvider target, long storageId, string folder, IReadOnlyList<ImportItem> files, bool strict, string? stem,
        CancellationToken ct)
    {
        if (!_listings.TryGetValue((storageId, folder), out var there))
        {
            _listings[(storageId, folder)] = there = new Listing();
            foreach (var entry in await target.ListAsync(folder, ct))
            {
                there.Add(entry.Name);
            }

            // nor the name of a photo the library still knows there (as TrashService.IsTakenAsync): moved away by hand since the last scan, it would lose its record –
            // its favourites, lists and people – to the file that comes under its name
            foreach (var name in await db.Media.Where(m => m.StorageId == storageId && m.Album!.Path == folder).Select(m => m.FileName).ToListAsync(ct))
            {
                there.Add(name);
            }
        }

        string PathOf(string name) => folder.Length == 0 ? name : $"{folder}/{name}";
        var wanted = files.Select(f => AlbumNames.Clean(f.FileName, AlbumNames.MaxFileName)).ToList(); // cut shorter, a name would lose its extension
        bool photo = files.Any(f => f.Type == MediaType.Photo), video = files.Any(f => f.Type == MediaType.Video);
        var first = Path.GetFileNameWithoutExtension(wanted[0]);
        var alike = wanted.All(w => string.Equals(Path.GetFileNameWithoutExtension(w), first, StringComparison.OrdinalIgnoreCase));
        for (var n = stem is null ? 1 : 0; n < 1000; n++)
        {
            var names = wanted.Select(w => n switch
            {
                0 => stem + Path.GetExtension(w),
                1 => alike ? w : first + Path.GetExtension(w),
                _ => $"{(alike ? Path.GetFileNameWithoutExtension(w) : first)} ({n}){Path.GetExtension(w)}",
            }).ToList();
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() < names.Count)
            {
                // two files of one name and type (IMG_1.jpg and IMG_1.JPG): they cannot share it
                var single = new List<string>();
                foreach (var file in files)
                {
                    single.AddRange(await FreeAsync(target, storageId, folder, [file], strict, null, ct));
                }

                return single;
            }

            if (names.Any(there.Names.Contains))
            {
                continue;
            }

            if (n > 0 && there.Stems.TryGetValue(Path.GetFileNameWithoutExtension(names[0]), out var other)
                && ((other.Photo && other.Video) || (photo && video) || (strict && ((photo && other.Video) || (video && other.Photo)))))
            {
                continue;
            }

            // somebody else may have written there since the listing
            var taken = false;
            foreach (var name in names)
            {
                if (await target.GetAsync(PathOf(name), ct) is not null)
                {
                    there.Add(name);
                    taken = true;
                }
            }

            if (!taken)
            {
                names.ForEach(there.Add);
                return [.. names.Select(PathOf)];
            }
        }

        throw new StorageException(StorageError.Conflict);
    }
}
