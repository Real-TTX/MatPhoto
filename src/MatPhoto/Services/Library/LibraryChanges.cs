using System.Collections.Concurrent;
using MatPhoto.Data;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>
/// The changes MatPhoto makes to the folders and files of a library storage together with their records – an album made, moved or trashed, photos moved, trashed,
/// put back or uploaded – kept apart from the scan of that storage. A scan lists a storage for minutes; a change made meanwhile leaves the listing with the old
/// paths and the records with the new ones, and the scan would take the records for gone (an album moved while the scan listed: the album, the albums in it and
/// every photo record deleted, favourites, lists and people with them). So a change holds the storage while it changes the files and the records
/// (<see cref="BeginAsync"/>) and names the places it touched – the files and folders it moved, wrote, trashed or put back, and apart from them the folders
/// whose album records it made or brought back without moving anything in them (<see cref="Change.TouchAlbum"/>: the files there stay the scan's, only the
/// record is kept) –; a scan watches the changes from before it lists (<see cref="Watch"/>), holds the storage only
/// while it compares its listing with the records (<see cref="Watcher.CompareAsync"/>) and leaves out every place a change touched since it began to list – the
/// next scan sees them as they are; it then writes the records of the new files a part at a time and what it reads of each file, each while it holds the
/// storage, and none of a file a change touched since the comparison. The places are kept while a scan that may ask for them runs, however long it reads (a
/// first scan of a large NAS: days), and not a moment longer. A change waits for that comparison (seconds), for one part of the new records or for one record
/// a scan writes, never for a listing, a reading or all the new records. Kept in memory per database and storage: MatPhoto runs as one process.
/// </summary>
internal static class LibraryChanges
{
    private static readonly ConcurrentDictionary<(string Database, long StorageId), Gate> Gates = new();

    /// <summary>The changes of one storage: the lock, how many ended, the places each touched and the scans that watch them.</summary>
    internal sealed class Gate
    {
        public SemaphoreSlim Lock { get; } = new(1, 1);

        public long Ended;

        /// <summary>
        /// The places changes touched, by the number of the change: a file or a folder with everything in it, or only the record of the album of a folder
        /// (<see cref="Change.TouchAlbum"/>).
        /// </summary>
        public List<(long Number, string Path, bool Album)> Touched { get; } = [];

        public List<Watcher> Watchers { get; } = [];

        /// <summary>Forgets the places no scan running asks for any more (those of the changes that ended before every watching scan's mark). Under the lock of <see cref="Touched"/>.</summary>
        public void Forget()
        {
            var needed = Watchers.Count == 0 ? long.MaxValue : Watchers.Min(w => w.Since);
            Touched.RemoveAll(t => t.Number <= needed);
        }
    }

    private static Gate GateOf(AppDbContext db, long storageId) => Gates.GetOrAdd((db.Database.GetDbConnection().Database, storageId), _ => new Gate());

    /// <summary>
    /// Holds the storage for a change of its files and records: the moves on the storage and the writes of the records happen while it is held; disposing it
    /// releases it with the places the change named (<see cref="Change.Touch"/>), which every scan that listed meanwhile leaves out. A change of many photos
    /// holds it for one photo at a time, and what reads the whole library (pairs, numbers) runs once it let go: every other change and the scan wait for one
    /// photo, never for a batch (an upload of an app would give up meanwhile).
    /// </summary>
    public static async Task<Change> BeginAsync(AppDbContext db, long storageId, CancellationToken ct)
    {
        var gate = GateOf(db, storageId);
        await gate.Lock.WaitAsync(ct);
        return new Change(gate);
    }

    /// <summary>
    /// A scan watches the changes of a storage from now on (before it lists): the places they touch are kept for it until it ends (disposing the watcher) or
    /// moves its mark on (<see cref="Watcher.Advance"/>).
    /// </summary>
    public static Watcher Watch(AppDbContext db, long storageId)
    {
        var gate = GateOf(db, storageId);
        lock (gate.Touched)
        {
            var watcher = new Watcher(gate, Interlocked.Read(ref gate.Ended));
            gate.Watchers.Add(watcher);
            return watcher;
        }
    }

    /// <summary>A scan watching the changes of a storage (see <see cref="Watch"/>).</summary>
    public sealed class Watcher : IDisposable
    {
        private readonly Gate _gate;
        private bool _done;

        internal Watcher(Gate gate, long since) => (_gate, Since) = (gate, since);

        /// <summary>The number of the changes that had ended at its mark: the places of the later ones are those it leaves out.</summary>
        public long Since { get; private set; }

        /// <summary>
        /// Holds the storage while the scan compares its listing with the records (or writes a part of the new records, or the record of one file it read): no
        /// change runs meanwhile, and <see cref="Comparison.Covers"/> names the places changes touched since the mark.
        /// </summary>
        public async Task<Comparison> CompareAsync(CancellationToken ct)
        {
            await _gate.Lock.WaitAsync(ct);
            List<string> touched;
            HashSet<string> albums;
            lock (_gate.Touched)
            {
                var since = Since;
                var later = _gate.Touched.Where(t => t.Number > since).ToList();
                touched = later.Where(t => !t.Album).Select(t => t.Path).Distinct(StringComparer.Ordinal).ToList();
                albums = later.Where(t => t.Album).Select(t => t.Path).ToHashSet(StringComparer.Ordinal);
            }

            return new Comparison(_gate, touched, albums);
        }

        /// <summary>The mark moves on to now – called while a comparison holds the storage: what the scan compared is what the records say from here on.</summary>
        public void Advance()
        {
            lock (_gate.Touched)
            {
                Since = Interlocked.Read(ref _gate.Ended);
                _gate.Forget();
            }
        }

        public void Dispose()
        {
            if (_done)
            {
                return;
            }

            _done = true;
            lock (_gate.Touched)
            {
                _gate.Watchers.Remove(this);
                _gate.Forget();
            }
        }
    }

    /// <summary>A change of a storage in progress (see <see cref="BeginAsync"/>).</summary>
    public sealed class Change : IDisposable
    {
        private readonly Gate _gate;
        private readonly List<string> _paths = [];
        private readonly List<string> _albums = [];
        private bool _done;

        internal Change(Gate gate) => _gate = gate;

        /// <summary>
        /// A file or folder the change moved, wrote, trashed or put back (a folder with everything in it), as before or as after: a scan leaves it and everything
        /// below it as the records say.
        /// </summary>
        public void Touch(string path) => _paths.Add(path);

        /// <summary>
        /// A folder whose album record the change made or brought back – the folder perhaps new – while nothing in it moved: a scan that listed before keeps that
        /// record (<see cref="Comparison.CoversAlbum"/>), and the files in the folder and below it stay the scan's (an upload, a photo moved or put back into an
        /// album leaves out none of the photos copied there on the NAS; the file it wrote is touched on its own).
        /// </summary>
        public void TouchAlbum(string folder) => _albums.Add(folder);

        public void Dispose()
        {
            if (_done)
            {
                return;
            }

            _done = true;
            lock (_gate.Touched)
            {
                var number = Interlocked.Increment(ref _gate.Ended);
                foreach (var path in _paths.Distinct(StringComparer.Ordinal))
                {
                    _gate.Touched.Add((number, path, false));
                }

                foreach (var folder in _albums.Distinct(StringComparer.Ordinal))
                {
                    _gate.Touched.Add((number, folder, true));
                }

                _gate.Forget();
            }

            _gate.Lock.Release();
        }
    }

    /// <summary>The comparison of a scan (see <see cref="Watcher.CompareAsync"/>): the places changes touched since its mark.</summary>
    public sealed class Comparison : IDisposable
    {
        private readonly Gate _gate;
        private readonly IReadOnlyList<string> _touched;
        private readonly IReadOnlySet<string> _albums;
        private bool _done;

        internal Comparison(Gate gate, IReadOnlyList<string> touched, IReadOnlySet<string> albums) => (_gate, _touched, _albums) = (gate, touched, albums);

        /// <summary>
        /// Whether a change touched the path since the mark of the scan (the path itself, or a folder it lies in, <see cref="Change.Touch"/>): the scan leaves it
        /// as it is. A folder only whose album record a change made or brought back (<see cref="Change.TouchAlbum"/>) covers nothing.
        /// </summary>
        public bool Covers(string path)
        {
            foreach (var touched in _touched)
            {
                if (touched.Length == 0 || path == touched || (path.Length > touched.Length && path[touched.Length] == '/' && path.StartsWith(touched, StringComparison.Ordinal)))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Whether the record of the album of a folder stays as it is: a change touched the folder or one it lies in (<see cref="Covers"/>), or made or brought
        /// back that album (<see cref="Change.TouchAlbum"/>: a scan that listed before it may not have seen the folder).
        /// </summary>
        public bool CoversAlbum(string folder) => _albums.Contains(folder) || Covers(folder);

        /// <summary>Whether a change touched any file or folder since the mark (<see cref="Covers"/>).</summary>
        public bool Any => _touched.Count > 0;

        public void Dispose()
        {
            if (!_done)
            {
                _done = true;
                _gate.Lock.Release();
            }
        }
    }
}
