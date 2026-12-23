using System.Globalization;
using MatPhoto.Data;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>
/// The automatic sorting of a device (<see cref="Device.AutoSort"/>): what waits goes into albums by itself, in portions of whole months – the newest first, one
/// after the other, also while the phone still uploads older ones. A phone's first backup of years is sorted this way without anybody at the screen, and after
/// that the photos of a day are in their album the next morning.
/// </summary>
public static class AutoSorting
{
    /// <summary>How long nothing came for a month before it is sorted (the phone sends a month in one go, the videos of its Live Photos last).</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromMinutes(30);

    /// <summary>When a device whose import could not start (no right, a read-only library) is tried again.</summary>
    public static readonly TimeSpan Refused = TimeSpan.FromHours(1);

    /// <summary>How long a portion waits at most for the scan that shows the albums of the one before it.</summary>
    public static readonly TimeSpan ScanPatience = TimeSpan.FromMinutes(30);

    /// <summary>A portion takes whole months up to this many files (a larger month goes alone).</summary>
    public const int PortionFiles = 1500;

    /// <summary>The hour a day ends: a party goes on after midnight.</summary>
    public const int DayEnds = 4;

    /// <summary>
    /// Starts the next portion of the devices whose files are sorted by themselves: one import at a time per library, so the photos two phones took on one trip find
    /// each other's album; the device that waits longest first. Left out are the files of a day that is not over, of a month still being uploaded, those an import
    /// holds or left waiting on purpose (<see cref="BackupItem.SkippedDate"/>) – with the other half of their Live Photo –, those a portion failed on a while ago
    /// (<see cref="Patience"/>), and a library whose storage is known to be unreachable (<paramref name="connections"/>). Answers the imports started.
    /// </summary>
    public static async Task<int> StartAsync(AppDbContext db, StorageConnections connections, DateTime now, CancellationToken ct = default)
    {
        var refused = now - Refused;
        var due = await db.Devices.Where(d => d.AutoSort && d.LibraryId != null && (d.AutoSortDate == null || d.AutoSortDate <= refused)
            && db.BackupItems.Any(b => b.DeviceId == d.Id && b.State == BackupState.Waiting && b.SkippedDate == null))
            .OrderBy(d => db.ImportSessions.Where(s => s.Automatic && db.ImportFolders.Any(f => f.DeviceId == d.Id && f.StorageId == s.SourceStorageId && f.Path == s.SourcePath))
                .Max(s => (DateTime?)s.CreateDate) ?? DateTime.UnixEpoch).ThenBy(d => d.Id).ToListAsync(ct);
        var started = 0;
        foreach (var device in due)
        {
            if (await NextAsync(db, connections, device, now, ct) is not { Count: > 0 } ids)
            {
                continue;
            }

            var sorted = await BackupService.SortAsync(db, device.UserId, device, ids, automatic: true, year: null, ct);
            device.AutoSortDate = sorted.Ok ? null : now;
            await db.SaveChangesAsync(ct);
            started += sorted.Ok ? 1 : 0;
        }

        return started;
    }

    /// <summary>The files of the next portion of a device; none: nothing is due now.</summary>
    private static async Task<List<long>> NextAsync(AppDbContext db, StorageConnections connections, Device device, DateTime now, CancellationToken ct)
    {
        var all = await db.BackupItems.AsNoTracking().Where(b => b.DeviceId == device.Id && b.State == BackupState.Waiting && b.StorageId != null && b.Path != null).ToListAsync(ct);
        var storageId = all.Any(b => b.StorageId == device.LibraryId) ? device.LibraryId!.Value : all.GroupBy(b => b.StorageId!.Value).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        var waiting = all.Where(b => b.StorageId == storageId).ToList();
        if (waiting.Count == 0 || connections.StatusOf(storageId) is { Reachable: false } || await BusyAsync(db, storageId, now, ct))
        {
            return [];
        }

        var held = await ImportFolders.HeldAsync(db, storageId, null, ct);
        var tried = await TriedAsync(db, device, storageId, ct);
        var over = DayOver(now);

        // a photo of a camera whose clock runs ahead is of the day it came at the latest: it must not wait for years
        static DateTime Day(BackupItem b) => b.TakenDate is { } taken && taken < b.CreateDate ? taken : b.CreateDate;
        bool Rests(BackupItem b) => b.SkippedDate is not null || held.Contains(b.Path!) || MetadataReader.ToLocal(Day(b)) >= over
            || (tried.TryGetValue(b.Path!, out var t) && t.Last + Patience(t.Times) > now);

        // both halves of a Live Photo, or none
        var files = waiting.GroupBy(b => b.Asset, StringComparer.Ordinal).Where(g => !g.Any(Rests)).SelectMany(g => g).ToList();
        var portion = new List<long>();
        foreach (var month in files.GroupBy(BackupPeriods.MonthOf).OrderByDescending(m => m.Key))
        {
            if (month.Max(b => b.CreateDate) > now - Quiet)
            {
                continue;
            }

            if (portion.Count > 0 && portion.Count + month.Count() > PortionFiles)
            {
                break;
            }

            portion.AddRange(month.Select(b => b.Id));
        }

        return portion;
    }

    /// <summary>
    /// Whether a portion of the library – of this phone or another – is still under way, or done, but the scan has not shown its albums yet: the next portion would
    /// not find the album of the trip it goes on with.
    /// </summary>
    private static async Task<bool> BusyAsync(AppDbContext db, long storageId, DateTime now, CancellationToken ct)
    {
        var portions = db.ImportSessions.Where(s => s.SourceStorageId == storageId && s.Automatic);
        if (await portions.AnyAsync(s => s.State == ImportState.Analyzing || s.State == ImportState.Importing, ct))
        {
            return true;
        }

        var last = await portions.Where(s => s.State == ImportState.Done && s.ImportedCount > 0 && s.FinishedDate != null).OrderByDescending(s => s.FinishedDate)
            .Select(s => new { s.Id, Finished = s.FinishedDate!.Value }).FirstOrDefaultAsync(ct);
        if (last is null || now - last.Finished >= ScanPatience)
        {
            return false;
        }

        // a scan that was under way when the portion ended may have listed the folders before its files were there; a file the library knows by its content only
        // was seen, and its album renamed or the photo moved since
        return await db.Storages.Where(s => s.Id == storageId).Select(s => s.LastScanDate).FirstOrDefaultAsync(ct) is not { } scanned || scanned < last.Finished
            || await db.ImportItems.AnyAsync(i => i.ImportSessionId == last.Id && i.State == ImportItemState.Imported && i.TargetPath != null
                && !db.Media.IgnoreQueryFilters().Any(m => m.StorageId == (i.TargetStorageId ?? storageId) && m.Path == i.TargetPath)
                && !db.Media.IgnoreQueryFilters().Any(m => m.StorageId == (i.TargetStorageId ?? storageId) && m.ContentHash == i.ContentHash && i.ContentHash != string.Empty), ct);
    }

    /// <summary>
    /// A trip that two portions share: the newer one made its album, named after the first day of its part (<c>2026/2026.01.01 Cuxhaven</c>), the older one brings
    /// the days before. The album then gets the day the trip began, in the folder of that year (<c>2025/2025.12.29 Cuxhaven</c>) – but only a name the sorting
    /// gave it, never one of a person. Answers the folder of the album: the one it had when it cannot be renamed, its photos go there all the same.
    /// </summary>
    public static async Task<string> BeganEarlierAsync(AppDbContext db, StorageConnections connections, ImportSession session, ImportGroup group, Album album, string dateFormat,
        CancellationToken ct = default)
    {
        var (named, title) = AlbumNames.Parse(album.Name);
        if (!session.Automatic || group.Reason != "trip" || group.StartDate is not { } start || named is not { } day || DateOnly.FromDateTime(start) >= day
            || !await db.ImportGroups.AnyAsync(g => g.Reason == "trip" && g.Name == album.Name && g.ExistingAlbumId == null && g.ImportSession!.Automatic
                && g.ImportSession.UserId == session.UserId && g.ImportSession.TargetStorageId == album.StorageId && g.ImportSession.State == ImportState.Done, ct))
        {
            return album.Path;
        }

        var first = DateOnly.FromDateTime(start);
        var folder = AlbumNames.ParentOf(album.Path);
        if (AlbumNames.FolderName(folder) == day.Year.ToString(CultureInfo.InvariantCulture))
        {
            folder = Under(AlbumNames.ParentOf(folder), first.Year.ToString(CultureInfo.InvariantCulture));
        }

        var renamed = await AlbumService.RenameAtAsync(db, connections, session.UserId, album.StorageId, album.Path, Under(folder, AlbumNames.Compose(first, title, dateFormat)), ct);
        return renamed is { Ok: true, Value: { } now } ? now.Path : album.Path;

        static string Under(string parent, string name) => parent.Length == 0 ? name : $"{parent}/{name}";
    }

    /// <summary>How often an automatic import ended without a file that still waits, and when it did last.</summary>
    private static async Task<Dictionary<string, (int Times, DateTime Last)>> TriedAsync(AppDbContext db, Device device, long storageId, CancellationToken ct)
        => (await db.ImportItems.Where(i => i.ImportSession!.Automatic && i.ImportSession.UserId == device.UserId && i.ImportSession.SourceStorageId == storageId
                && i.State != ImportItemState.Imported // another file of this name, in its album since
                && (i.ImportSession.State == ImportState.Failed || i.ImportSession.State == ImportState.Done || i.ImportSession.State == ImportState.Cancelled)
                && db.BackupItems.Any(b => b.DeviceId == device.Id && b.StorageId == storageId && b.State == BackupState.Waiting && b.Path == i.SourcePath))
            .GroupBy(i => i.SourcePath).Select(g => new { Path = g.Key, Times = g.Count(), Last = g.Max(i => i.ImportSession!.FinishedDate ?? i.ImportSession.UpdateDate) }).ToListAsync(ct))
            .ToDictionary(x => x.Path, x => (x.Times, x.Last), StringComparer.Ordinal);

    /// <summary>How long files that a portion failed on rest: an hour, then twice as long each time, a day at most.</summary>
    public static TimeSpan Patience(int times) => TimeSpan.FromHours(Math.Min(24, Math.Pow(2, Math.Clamp(times, 1, 6) - 1)));

    /// <summary>The end of the last day that is over (local time of the installation): this morning at four, before that yesterday's.</summary>
    public static DateTime DayOver(DateTime now)
    {
        var local = MetadataReader.ToLocal(now);
        return local.Date.AddDays(local.Hour < DayEnds ? -1 : 0).AddHours(DayEnds);
    }
}

/// <summary>A year of the files of a device that wait: a Live Photo counts once; with the open review of that year alone.</summary>
public sealed record WaitingPeriod(int Year, int Count, Guid? Review = null, int Held = 0, ImportState? ReviewState = null);

/// <summary>The years and months of the waiting files of a device: those of the folders its backup writes (<c>2026/2026.12</c>), so both halves of a Live Photo have the same.</summary>
public static class BackupPeriods
{
    public static int YearOf(BackupItem item) => MonthOf(item) / 100;

    /// <summary>The month of a waiting file as a number (202612).</summary>
    public static int MonthOf(BackupItem item)
    {
        var parts = (item.Path ?? string.Empty).Split('/');
        if (parts.Length >= 3 && parts[^2] is { Length: 7 } month && month[4] == '.' && parts[^3] == month[..4]
            && int.TryParse(month[..4], NumberStyles.None, CultureInfo.InvariantCulture, out var y) && int.TryParse(month[5..], NumberStyles.None, CultureInfo.InvariantCulture, out var m))
        {
            return (y * 100) + m;
        }

        var taken = MetadataReader.ToLocal(item.TakenDate ?? item.CreateDate);
        return (taken.Year * 100) + taken.Month;
    }
}
