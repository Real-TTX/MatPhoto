using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>
/// Where the other half of a Live Photo lies in the library already: a phone sent the photo in one night and its video in the next. The half that came late
/// goes beside it, under its name.
/// </summary>
internal sealed record OtherHalf(long StorageId, string Folder, string Stem, long? AlbumId);

/// <summary>
/// What the analysis and the run of an import look up in the database for the albums they make: what the phone said of its files, which belong together, and
/// what the library has around them (<see cref="AlbumSuggestions"/> decides).
/// </summary>
internal static class ImportAnalysis
{
    /// <summary>The records of the files of a backup among those of an import, by where the files wait.</summary>
    public static async Task<Dictionary<string, BackupItem>> BackupsAsync(AppDbContext db, ImportSession session, CancellationToken ct)
        => !session.Inbox || session.SourceStorageId is not { } storageId ? []
            : (await db.BackupItems.AsNoTracking().Where(b => b.StorageId == storageId && b.State == BackupState.Waiting && b.Path != null
                && db.ImportItems.Any(i => i.ImportSessionId == session.Id && i.SourcePath == b.Path)).ToListAsync(ct))
                .GroupBy(b => b.Path!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    /// <summary>The Live Photos of a phone among the files (<see cref="AlbumSuggestions.Pairs"/>).</summary>
    public static Dictionary<ImportItem, (string Asset, bool Video)> AssetsOf(IEnumerable<ImportItem> items, IReadOnlyDictionary<string, BackupItem> backups)
        => items.Where(i => backups.ContainsKey(i.SourcePath)).ToDictionary(i => i, i => backups[i.SourcePath])
            .ToDictionary(x => x.Key, x => ($"{x.Value.DeviceId}/{x.Value.Asset}", x.Value.Resource == "pairedVideo"));

    /// <summary>
    /// What files that belong together share: their folder and their name without the extension. An upload says it as the person's computer had it – where it
    /// wrote the files, one of two may have got a <c>(2)</c>.
    /// </summary>
    public static string NameOf(ImportSession session, ImportItem item)
        => session.Source == ImportSource.Upload ? $"{item.SourceFolder}/{Path.GetFileNameWithoutExtension(item.FileName)}" : Path.ChangeExtension(item.SourcePath, null);

    /// <summary>A file without a date of its own was taken when the phone says: the time of the file is only the time it was copied.</summary>
    public static void TakeDate(ImportItem item, IReadOnlyDictionary<string, BackupItem> backups)
    {
        if (item is { State: ImportItemState.Ready, DateSource: DateSource.FileDate or DateSource.None }
            && backups.GetValueOrDefault(item.SourcePath)?.TakenDate is { } taken)
        {
            item.TakenDate = MetadataReader.ToLocal(taken);
            item.DateSource = DateSource.Device;
        }
    }

    /// <summary>
    /// What a former analysis read of the same bytes under the same name (a review cancelled, an automatic import that failed), while their thumbnail is still
    /// there: reading 7,000 photos of a NAS again takes an hour. Only files of a backup: their content is known without reading them.
    /// </summary>
    public static async Task RecallAsync(AppDbContext db, ThumbnailCache? cache, IReadOnlyList<ImportItem> items, IReadOnlyDictionary<string, BackupItem> backups, CancellationToken ct)
    {
        string? HashOf(ImportItem item) => backups.GetValueOrDefault(item.SourcePath) is { ContentHash.Length: > 0 } backup && backup.Size == item.Size ? backup.ContentHash : null;
        var hashes = items.Select(HashOf).OfType<string>().Distinct().ToList();
        if (cache is null || hashes.Count == 0)
        {
            return;
        }

        // one look for all of them: nothing indexes the hashes of the imports
        var session = items[0].ImportSessionId;
        var read = await db.ImportItems.AsNoTracking().Where(i => hashes.Contains(i.ContentHash) && i.HasThumb && i.Width > 0 && i.ImportSessionId != session)
            .OrderByDescending(i => i.Id).ToListAsync(ct);
        foreach (var item in items)
        {
            if (HashOf(item) is not { } hash || read.FirstOrDefault(i => i.ContentHash == hash && i.Size == item.Size && i.FileName == item.FileName) is not { } known
                || !await cache.ExistsAsync(hash, ThumbKind.Thumb, ct) || !await cache.ExistsAsync(hash, ThumbKind.Preview, ct))
            {
                continue;
            }

            (item.Type, item.Traits, item.ContentHash, item.Width, item.Height, item.TakenDate, item.DateSource) =
                (known.Type, known.Traits, known.ContentHash, known.Width, known.Height, known.TakenDate, known.DateSource);
            (item.Latitude, item.Longitude, item.City, item.Country, item.CameraModel, item.HasThumb, item.ImageEmbedding) =
                (known.Latitude, known.Longitude, known.City, known.Country, known.CameraModel, true, known.ImageEmbedding);
            item.State = ImportItemState.Ready;
        }
    }

    /// <summary>
    /// The two halves of a Live Photo share what the look for duplicates says: only when the library has both is it there. Else both are new – a photo without its
    /// video would be the worse copy – but one: the library has the photo alone, then the video goes to it (<see cref="OtherHalvesAsync"/>).
    /// </summary>
    public static async Task KeepPairsAsync(AppDbContext db, long userId, IReadOnlyDictionary<ImportItem, ImportItem> pairs, CancellationToken ct)
    {
        var writable = await StorageAccess.WritableIdsAsync(db, userId, ct);
        static bool Twice(ImportItem item) => item.DuplicateOfMediaId is not null || item.DuplicateOfItemId is not null;
        static bool Fits(ImportItem item) => item.State == ImportItemState.Ready;
        foreach (var (video, photo) in pairs.Where(p => Fits(p.Key) && Fits(p.Value) && Twice(p.Key) != Twice(p.Value)))
        {
            var twice = Twice(video) ? video : photo;
            if (twice == photo && photo.DuplicateOfMediaId is { } id && await db.Media.AnyAsync(m => m.Id == id && m.LiveVideoId == null && writable.Contains(m.StorageId), ct))
            {
                continue;
            }

            (twice.DuplicateOfMediaId, twice.DuplicateOfItemId) = (null, null);
        }
    }

    /// <summary>
    /// The files whose other half of the Live Photo is in a library already, alone, with where it lies there: known by the backup of the phone, or because that
    /// half came again with this import.
    /// </summary>
    public static async Task<Dictionary<ImportItem, OtherHalf>> OtherHalvesAsync(AppDbContext db, ImportSession session, IReadOnlyList<ImportItem> items,
        IReadOnlyDictionary<ImportItem, ImportItem> videos, IReadOnlyDictionary<string, BackupItem> backups, CancellationToken ct)
    {
        var result = new Dictionary<ImportItem, OtherHalf>();
        static bool New(ImportItem item) => item.State == ImportItemState.Ready && item.DuplicateOfMediaId is null && item.DuplicateOfItemId is null;
        var paired = videos.Keys.Concat(videos.Values).ToHashSet();
        var alone = videos.Where(p => New(p.Key) != New(p.Value)).Select(p => New(p.Key) ? (Item: p.Key, Twin: (ImportItem?)p.Value) : (Item: p.Value, Twin: p.Key))
            .Concat(items.Where(i => New(i) && !paired.Contains(i) && backups.GetValueOrDefault(i.SourcePath)?.Resource is "photo" or "pairedVideo")
                .Select(i => (Item: i, Twin: (ImportItem?)null))).ToList();
        if (alone.Count == 0)
        {
            return result;
        }

        var writable = await StorageAccess.WritableIdsAsync(db, session.UserId, ct);
        foreach (var (item, twin) in alone)
        {
            if (twin is { State: ImportItemState.Imported, TargetPath: { } moved } && (twin.TargetStorageId ?? session.TargetStorageId) is { } into)
            {
                // a run that goes on after a restart: the other half went before it
                result[item] = new OtherHalf(into, AlbumNames.ParentOf(moved), Path.GetFileNameWithoutExtension(moved), null);
                continue;
            }

            var own = backups.GetValueOrDefault(item.SourcePath);
            var isVideo = item.Type == MediaType.Video;
            var other = isVideo ? "photo" : "pairedVideo";
            var media = db.Media.AsNoTracking().Where(m => writable.Contains(m.StorageId)
                && (isVideo ? m.Type == MediaType.Photo && m.LiveVideoId == null : m.Type == MediaType.Video && !db.Media.Any(p => p.LiveVideoId == m.Id)));
            IQueryable<Media>? found = null;
            BackupItem? record = null;
            if (twin?.DuplicateOfMediaId is { } id)
            {
                found = media.Where(m => m.Id == id);
            }
            else if (twin is null && own is not null && await db.BackupItems.AsNoTracking().FirstOrDefaultAsync(b => b.DeviceId == own.DeviceId && b.Asset == own.Asset && b.Resource == other
                && (b.State == BackupState.Imported || b.State == BackupState.There), ct) is { } sent)
            {
                record = sent;
                found = sent.MediaId is { } mediaId ? media.Where(m => m.Id == mediaId)
                    : media.Where(m => (m.StorageId == sent.StorageId && m.Path == sent.Path) || (m.ContentHash == sent.ContentHash && m.Size == sent.Size));
            }

            if (found is null)
            {
                continue;
            }

            if (await found.OrderBy(m => m.Id).Select(m => new { m.StorageId, m.Path, m.AlbumId, AlbumPath = m.Album!.Path }).FirstOrDefaultAsync(ct) is { } there)
            {
                result[item] = new OtherHalf(there.StorageId, AlbumNames.ParentOf(there.Path), Path.GetFileNameWithoutExtension(there.Path),
                    there.AlbumPath.Length > 0 ? there.AlbumId : null);
            }
            else if (record is { State: BackupState.Imported, MediaId: null, StorageId: { } storageId, Path: { } path } && writable.Contains(storageId)
                && !await db.Media.AnyAsync(m => m.StorageId == storageId && m.Path == path, ct))
            {
                // imported a moment ago, no scan has recorded it yet
                result[item] = new OtherHalf(storageId, AlbumNames.ParentOf(path), Path.GetFileNameWithoutExtension(path), null);
            }
        }

        return result;
    }

    /// <summary>
    /// The suggestion of an import (<see cref="AlbumSuggestions.Suggest"/>) with what the library has around its files, and whether its new albums go into a
    /// folder per year (kept in <see cref="ImportSession.TargetFolder"/>).
    /// </summary>
    public static async Task<List<(ImportGroup Group, List<ImportItem> Items)>> SuggestAsync(AppDbContext db, ImportSession session, List<ImportItem> items,
        IReadOnlyDictionary<ImportItem, ImportItem> videos, IReadOnlyDictionary<string, BackupItem> backups, LibraryOptions options, CancellationToken ct)
    {
        var late = await OtherHalvesAsync(db, session, items, videos, backups, ct);
        var rest = items.Where(i => !late.ContainsKey(i)).ToList();
        var dates = rest.Where(i => i.TakenDate is not null && i.DateSource != DateSource.FileDate).Select(i => i.TakenDate!.Value).ToList();
        var from = DateTime.SpecifyKind((dates.Count == 0 ? DateTime.Now : dates.Min()).AddMonths(-AlbumSuggestions.HomeMonths), DateTimeKind.Unspecified);
        var to = DateTime.SpecifyKind((dates.Count == 0 ? DateTime.Now : dates.Max()).AddMonths(AlbumSuggestions.HomeMonths), DateTimeKind.Unspecified);
        var (folder, _) = AlbumSuggestions.SplitYears(session.TargetFolder);
        var albums = session.TargetStorageId is { } target ? await AlbumsAsync(db, target, from, to, ct) : [];
        if (ImportService.IsInPlace(session))
        {
            // sorted in place: a folder without a date (DCIM/100CANON) is where the files lie, not the album they go into
            albums.RemoveAll(a => a.Date is null);
        }

        var paths = session.TargetStorageId is { } library ? await db.Albums.Where(a => a.StorageId == library && a.Path != string.Empty).Select(a => a.Path).ToListAsync(ct) : [];
        var known = AlbumSuggestions.UseYears(paths, folder, 0);
        var result = AlbumSuggestions.Suggest(rest, videos, backups.Count > 0, options, DateOnly.FromDateTime(DateTime.Now), await AroundAsync(db, session, from, to, ct), albums,
            AlbumSuggestions.WithYears(folder, known));

        foreach (var (group, files) in result)
        {
            if (group is { ExistingAlbumId: null, Reason: "trip" or "day" or "time" or "place" } && SharedAlbum(files, videos, backups) is { } shared)
            {
                // the phone's album may say its date itself ("2025 Ostsee")
                group.Name = AlbumNames.Parse(shared).Date is not null || AlbumNames.StartsWithYear(shared) ? AlbumNames.Clean(shared)
                    : AlbumNames.Compose(group.StartDate is { } start ? DateOnly.FromDateTime(start) : null, shared, options.AlbumDateFormat);
            }
        }

        // a half that came late: into the album of its other half
        foreach (var album in late.GroupBy(l => (l.Value.StorageId, l.Value.Folder)))
        {
            var files = album.Select(l => l.Key).OrderBy(i => i.TakenDate).ToList();
            var group = ImportService.Describe(files, "time", options);
            group.Name = AlbumNames.FolderName(album.Key.Folder) is { Length: > 0 } name ? name : group.Name;
            group.ExistingAlbumId = album.Select(l => l.Value.AlbumId).FirstOrDefault(id => id is not null);
            group.Position = result.Count + 1;
            result.Add((group, files));
        }

        // a backup of years is sorted month by month: its first portion must not begin what its last one would do otherwise
        var months = !session.Automatic ? 0 : await MonthsWaitingAsync(db, session, ct);
        var made = result.Where(r => r.Group.ExistingAlbumId is null).Select(r => r.Group.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        session.TargetFolder = AlbumSuggestions.WithYears(folder, known || await BeganYearsAsync(db, session, paths, folder, ct)
            || AlbumSuggestions.UseYears(paths, folder, Math.Max(months, made)));
        return result;
    }

    /// <summary>The album of the phone that more than half of the photos of a group are in (a Live Photo counted once).</summary>
    private static string? SharedAlbum(List<ImportItem> files, IReadOnlyDictionary<ImportItem, ImportItem> videos, IReadOnlyDictionary<string, BackupItem> backups)
    {
        var photos = files.Where(f => !videos.ContainsKey(f)).ToList();
        return photos.SelectMany(f => backups.GetValueOrDefault(f.SourcePath)?.Albums is { } albums ? System.Text.Json.JsonSerializer.Deserialize<List<string>>(albums)! : [])
            .GroupBy(name => name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() * 2 > photos.Count && AlbumNames.Clean(g.Key).Length > 0)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).FirstOrDefault();
    }

    /// <summary>
    /// Whether the last portion of the automatic sorting put its albums into years, and they are still there: a library with many albums beside them must not get
    /// the last months of a backup beside them again.
    /// </summary>
    private static async Task<bool> BeganYearsAsync(AppDbContext db, ImportSession session, List<string> paths, string folder, CancellationToken ct)
        => session.Automatic && AlbumSuggestions.HasYears(paths, folder)
            && await db.ImportSessions.Where(s => s.Automatic && s.Id != session.Id && s.State == ImportState.Done && s.SourceStorageId == session.SourceStorageId
                && s.SourcePath == session.SourcePath).OrderByDescending(s => s.Id).Select(s => s.TargetFolder).FirstOrDefaultAsync(ct) is { } last
            && AlbumSuggestions.SplitYears(last).Years;

    private static async Task<int> MonthsWaitingAsync(AppDbContext db, ImportSession session, CancellationToken ct)
        => (await db.BackupItems.Where(b => b.StorageId == session.SourceStorageId && b.State == BackupState.Waiting && b.TakenDate != null && b.Device!.UserId == session.UserId)
            .Select(b => new { b.TakenDate!.Value.Year, b.TakenDate.Value.Month }).Distinct().ToListAsync(ct)).Count;

    private sealed record Spot(DateTime Day, double? Latitude, double? Longitude, int Count);

    private static Sight ToSight(Spot s) => new(DateOnly.FromDateTime(s.Day), s.Latitude, s.Longitude, s.Count);

    /// <summary>
    /// The photos around the files: those of the libraries the person sees (counted per day and about a kilometre), and where the files were taken an earlier
    /// import of theirs read (a phone's first backup waits as a whole: the library knows nothing of its owner yet). Not the photos of the folder that is imported:
    /// they are the files.
    /// </summary>
    private static async Task<List<Sight>> AroundAsync(AppDbContext db, ImportSession session, DateTime from, DateTime to, CancellationToken ct)
    {
        var visible = await StorageAccess.VisibleIdsAsync(db, session.UserId, ct);
        var source = session.Source == ImportSource.Storage && !session.Inbox ? session.SourceStorageId ?? 0 : 0;
        var below = string.IsNullOrEmpty(session.SourcePath) ? string.Empty : session.SourcePath + "/";
        var media = await db.Media.Where(m => visible.Contains(m.StorageId) && !(m.StorageId == source && m.Path.StartsWith(below)) && m.TakenDate != null && m.TakenDate >= from && m.TakenDate <= to && m.DateSource != DateSource.FileDate
                && (m.Traits & (MediaTraits.LiveVideo | MediaTraits.Screenshot)) == 0)
            .GroupBy(m => new { m.TakenDate!.Value.Date, Lat = Math.Round((m.Latitude ?? 0) * 100), Lon = Math.Round((m.Longitude ?? 0) * 100), Placed = m.Latitude != null && m.Longitude != null })
            .Select(g => new Spot(g.Key.Date, g.Key.Placed ? g.Key.Lat / 100 : null, g.Key.Placed ? g.Key.Lon / 100 : null, g.Count())).ToListAsync(ct);

        // one point per day and place, not counted as photos: they may be in the library by now
        var read = await db.ImportItems.Where(i => i.ImportSession!.UserId == session.UserId && i.ImportSessionId != session.Id && i.Latitude != null && i.Longitude != null
                && i.TakenDate != null && i.TakenDate >= from && i.TakenDate <= to)
            .Select(i => new { i.TakenDate!.Value.Date, Lat = Math.Round(i.Latitude!.Value * 100), Lon = Math.Round(i.Longitude!.Value * 100) }).Distinct().ToListAsync(ct);
        return [.. media.Select(ToSight), .. read.Select(r => new Sight(DateOnly.FromDateTime(r.Date), r.Lat / 100, r.Lon / 100, 0))];
    }

    /// <summary>The albums of a library with photos in a time (with the days and places of all their photos), and those a name dates into it.</summary>
    private static async Task<List<KnownAlbum>> AlbumsAsync(AppDbContext db, long storageId, DateTime from, DateTime to, CancellationToken ct)
    {
        var rows = await db.Albums.AsNoTracking().Where(a => a.StorageId == storageId && a.Path != string.Empty).Select(a => new { a.Id, a.Path, a.Name, a.AlbumDate, a.StartDate, a.EndDate })
            .ToListAsync(ct);
        var near = db.Albums.Where(a => a.StorageId == storageId && a.StartDate <= to && a.EndDate >= from).Select(a => a.Id);
        var sights = (await db.Media.Where(m => m.StorageId == storageId && near.Contains(m.AlbumId) && m.TakenDate != null && m.DateSource != DateSource.FileDate
                    && (m.Traits & (MediaTraits.LiveVideo | MediaTraits.Screenshot)) == 0)
                .GroupBy(m => new { m.AlbumId, m.TakenDate!.Value.Date, Lat = Math.Round((m.Latitude ?? 0) * 100), Lon = Math.Round((m.Longitude ?? 0) * 100), Placed = m.Latitude != null && m.Longitude != null })
                .Select(g => new { g.Key.AlbumId, Spot = new Spot(g.Key.Date, g.Key.Placed ? g.Key.Lat / 100 : null, g.Key.Placed ? g.Key.Lon / 100 : null, g.Count()) }).ToListAsync(ct))
            .ToLookup(x => x.AlbumId, x => ToSight(x.Spot));
        return [.. rows.Select(a => new KnownAlbum(a.Id, a.Path, a.Name, a.AlbumDate, [.. sights[a.Id]]))];
    }

    /// <summary>The video of a Live Photo has the rule and the fate of its photo: a rule for videos must not take the moving half away.</summary>
    public static void Follow(IReadOnlyDictionary<ImportItem, ImportItem> videos)
    {
        foreach (var (video, photo) in videos.Where(p => p.Key.ImportGroupId is not null && p.Key.ImportGroupId == p.Value.ImportGroupId))
        {
            (video.RuleIndex, video.Fate, video.RuleDismissed) = (photo.RuleIndex, photo.Fate, photo.RuleDismissed);
        }
    }
}
