using MatPhoto.Data;

namespace MatPhoto.Services.Storages;

/// <summary>
/// Where other storages of the same place begin inside a storage (<see cref="StorageFolders.RootsInside"/>): <paramref name="Roots"/> relative to its top, or
/// <paramref name="Anywhere"/> – one may begin at any folder of it (the home of another SFTP or FTP account: where it lies is not known here).
/// </summary>
public sealed record StoragesInside(IReadOnlyList<string> Roots, bool Anywhere)
{
    /// <summary>Whether another storage may begin at <paramref name="folder"/> or below it: the folder must stay (compared without the case).</summary>
    public bool Holds(string folder) => Anywhere
        || Roots.Any(r => string.Equals(r, folder, StringComparison.OrdinalIgnoreCase) || r.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase));
}

/// <summary>Folders of a storage that must exist before a file is written or moved into them.</summary>
public static class StorageFolders
{
    /// <summary>
    /// The folders of <paramref name="storage"/> where another storage of the same place may begin, relative to its top: a source of imports at
    /// <c>/storage/nas/Fotos/Eingang</c> inside the library <c>/storage/nas/Fotos</c> is <c>Eingang</c> – removing that folder because it looks empty would take
    /// the other storage its top. A folder too many is kept, never one too few: a local folder by the path it was given and by its real path (a link resolved,
    /// as the provider resolves it), an SMB share by its name and its folder there whatever name or address the server is given (<c>nas.fritz.box</c> and
    /// <c>192.168.178.20</c> are one server; a storage of the whole server holds every share), an SFTP or FTP folder by its path on any server; compared without
    /// the case (Windows, SMB). An SFTP or FTP storage without a folder is the home of its account (<c>/home/max</c>), and where that lies is not known here:
    /// in such a library another storage at <c>/home/max/Eingang</c> may begin at <c>Eingang</c>, <c>max/Eingang</c> or <c>home/max/Eingang</c> – all three
    /// stay –, and a storage at the home of another account may begin at any folder of the library (<see cref="StoragesInside.Anywhere"/>). Two mounts of one
    /// folder of a NAS are two places to MatPhoto and cannot be told. WebDAV removes no folder and is not looked at.
    /// </summary>
    public static StoragesInside RootsInside(Storage storage, IEnumerable<Storage> others)
    {
        var tops = PlacesOf(storage);
        var inside = new List<string>();
        var anywhere = false;
        if (tops.Count == 0)
        {
            return new StoragesInside(inside, anywhere);
        }

        foreach (var other in others.Where(o => o.Id != storage.Id))
        {
            foreach (var at in PlacesOf(other))
            {
                foreach (var (_, top) in tops.Where(t => t.Kind == at.Kind))
                {
                    if (at.Root is null)
                    {
                        // the home of an account, somewhere on its server – the same place only as the home of the same account of the same server
                        anywhere |= top is not null || !SameAccount(storage, other);
                    }
                    else if (top is null)
                    {
                        // this storage is a home, somewhere on its server: the other may begin at any end of its path
                        var parts = at.Root.Split('/', StringSplitOptions.RemoveEmptyEntries);
                        inside.AddRange(Enumerable.Range(0, parts.Length).Select(i => string.Join('/', parts[i..])));
                    }
                    else if (top.Length == 0 ? at.Root.Length > 0 : at.Root.StartsWith(top + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        inside.Add(top.Length == 0 ? at.Root : at.Root[(top.Length + 1)..]);
                    }
                }
            }
        }

        return new StoragesInside(inside.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), anywhere);
    }

    /// <summary>The same account of the same server (as it was given: two names of one server are two accounts here, which keeps a folder too many).</summary>
    private static bool SameAccount(Storage a, Storage b)
        => string.Equals(a.Host?.Trim(), b.Host?.Trim(), StringComparison.OrdinalIgnoreCase) && a.Port == b.Port
            && string.Equals(a.Username?.Trim(), b.Username?.Trim(), StringComparison.Ordinal);

    /// <summary>
    /// The kind of a storage and its top folder, with slashes and without them at its ends – of a local folder also its real path (none: WebDAV); null for the
    /// home of an SFTP or FTP account (no folder given: where it lies on the server is not known here).
    /// </summary>
    private static List<(string Kind, string? Root)> PlacesOf(Storage s)
    {
        static string Clean(string? path) => string.Join('/', (path ?? string.Empty).Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries));
        switch (s.Kind)
        {
            case StorageKind.Local:
                var places = new List<(string, string?)> { ("local", Clean(s.RootPath)) };
                if (!string.IsNullOrWhiteSpace(s.RootPath) && PathGuard.RealPath(s.RootPath) is { } real && !string.Equals(Clean(real), places[0].Item2, StringComparison.OrdinalIgnoreCase))
                {
                    places.Add(("local", Clean(real)));
                }

                return places;
            case StorageKind.Smb:
                return [("smb", string.IsNullOrWhiteSpace(s.Share) ? string.Empty : Clean($"{s.Share.Trim()}/{s.RootPath}"))];
            case StorageKind.Sftp:
                return [("sftp", string.IsNullOrWhiteSpace(s.RootPath) ? null : Clean(s.RootPath))];
            case StorageKind.Ftp:
                return [("ftp", string.IsNullOrWhiteSpace(s.RootPath) ? null : Clean(s.RootPath))];
            default:
                return [];
        }
    }

    /// <summary>
    /// Makes every missing folder of <paramref name="path"/> (relative, with slashes), one level after the other (not every protocol makes the ones above);
    /// <paramref name="made"/> gets each folder it made, the outermost first (to take them away again when what they were made for fails: <see cref="RemoveMadeAsync"/>).
    /// </summary>
    public static async Task EnsureAsync(IStorageProvider provider, string path, CancellationToken ct, List<string>? made = null)
    {
        var current = string.Empty;
        foreach (var part in PathGuard.Normalize(path).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current.Length == 0 ? part : $"{current}/{part}";
            var entry = await provider.GetAsync(current, ct);
            if (entry is null)
            {
                try
                {
                    await provider.CreateFolderAsync(current, ct);
                    made?.Add(current);
                }
                catch (StorageException ex) when (ex.Code == StorageError.Conflict)
                {
                    // made at the same moment by another request
                }
                catch (StorageException ex) when (ex.Code is not (StorageError.Unreachable or StorageError.Timeout))
                {
                    // the same in the words of another server: SFTP knows only "Failure", FTP says 550, WebDAV 405 – fine once the folder is there, else it is the error
                    if (await provider.GetAsync(current, ct) is not { IsFolder: true })
                    {
                        throw;
                    }
                }
            }
            else if (!entry.IsFolder)
            {
                throw new StorageException(StorageError.Conflict);
            }
        }
    }

    /// <summary>
    /// Takes the folders <see cref="EnsureAsync"/> made away again, the innermost first, each only while it holds nothing (<see cref="IStorageProvider.RemoveEmptyFolderAsync"/>:
    /// one step the server refuses for a folder with anything in it; where the protocol has none they stay). Never fails: what cannot go stays.
    /// </summary>
    public static async Task RemoveMadeAsync(IStorageProvider provider, IReadOnlyList<string> made)
    {
        for (var i = made.Count - 1; i >= 0; i--)
        {
            try
            {
                if (!await provider.RemoveEmptyFolderAsync(made[i], CancellationToken.None))
                {
                    return;
                }
            }
            catch (Exception)
            {
                return; // not empty (somebody put something into it meanwhile), gone or refused: it stays, and so do the folders above it
            }
        }
    }
}
