using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>What the view Abgelehnt shows above its grid: how many rejected photos the person sees, and whether they may move some into the trash.</summary>
public sealed record RejectedSummary(int Count, bool CanTrash);

/// <summary>
/// The rejected photos (docs/INBOX-RULES.md, step 1): a rejected photo is no memory – it leaves the timeline, the favourites, Explore, the people, the covers and the
/// links (<see cref="RejectedPhotos"/>) and waits in the view Abgelehnt. From there "Alle in den Papierkorb" moves them into the recorded trash, and a library may
/// do so by itself after some days (<see cref="Storage.RejectedTrashDays"/>, counted from <see cref="Media.RejectedAt"/>).
/// </summary>
public static class RejectedService
{
    /// <summary>How often the background looks for rejected photos whose days are over (<see cref="ImportWorker"/>).</summary>
    public static readonly TimeSpan TimerInterval = TimeSpan.FromHours(1);

    /// <summary>The rejected photos the person sees, and whether they are an Editor of a library with some of them.</summary>
    public static async Task<RejectedSummary> SummaryAsync(AppDbContext db, long userId, CancellationToken ct = default)
    {
        var query = (await LibraryService.QueryAsync(db, userId, new MediaScope("rejected"), ct))!;
        var count = await query.CountAsync(ct);
        var writable = await StorageAccess.WritableIdsAsync(db, userId, ct);
        var canTrash = count > 0 && await query.AnyAsync(m => writable.Contains(m.StorageId), ct);
        return new RejectedSummary(count, canTrash);
    }

    /// <summary>
    /// "Alle in den Papierkorb": every rejected photo the person sees goes into the recorded trash (restorable) – of the libraries where they are an Editor; the
    /// others count as refused, and so does a photo taken back meanwhile (no longer rejected once its storage is held).
    /// </summary>
    public static async Task<TrashResult> TrashAllAsync(AppDbContext db, StorageConnections connections, long userId, CancellationToken ct = default)
    {
        var query = (await LibraryService.QueryAsync(db, userId, new MediaScope("rejected"), ct))!;
        var rows = await query.Select(m => new { m.Id, m.StorageId }).ToListAsync(ct);
        var writable = await StorageAccess.WritableIdsAsync(db, userId, ct);
        var mine = rows.Where(r => writable.Contains(r.StorageId)).Select(r => (r.Id, r.StorageId)).ToList();
        return await MediaActions.TrashOfLibrariesAsync(db, connections, userId, mine, rows.Count - mine.Count, m => m.Flag == PhotoFlag.Reject, ct);
    }

    /// <summary>The photos of a library whose days as rejected photos are over at <paramref name="now"/> (only those with the moment of their rejection).</summary>
    public static IQueryable<Media> ExpiredOf(AppDbContext db, long storageId, int days, DateTime now)
    {
        var before = DateTime.SpecifyKind(now, DateTimeKind.Utc).AddDays(-days);
        return db.Media.AsNoTracking().Where(m => m.StorageId == storageId && m.Flag == PhotoFlag.Reject && m.RejectedAt != null && m.RejectedAt < before
            && (m.Traits & MediaTraits.LiveVideo) == 0);
    }

    /// <summary>
    /// The timer of the libraries: every library with <see cref="Storage.RejectedTrashDays"/> moves its photos rejected longer ago into the recorded trash, as a
    /// person's trash does (restorable, each in the activity log), and says so once in the log. Never a reject without its moment, never a library that is
    /// read-only, switched off or no library; a photo taken back meanwhile stays. The background calls it hourly, the tests with the time they mean. Answers how
    /// many photos went.
    /// </summary>
    public static async Task<int> TrashExpiredAsync(AppDbContext db, StorageConnections connections, DateTime now, CancellationToken ct = default)
    {
        var libraries = await db.Storages.AsNoTracking().Where(s => s.IsLibrary && s.IsActive && !s.IsReadOnly && s.RejectedTrashDays > 0)
            .Select(s => new { s.Id, s.Name, s.RejectedTrashDays }).ToListAsync(ct);
        var moved = 0;
        foreach (var library in libraries)
        {
            if (connections.StatusOf(library.Id) is { Reachable: false })
            {
                continue; // the next pass tries again
            }

            var ids = await ExpiredOf(db, library.Id, library.RejectedTrashDays, now).OrderBy(m => m.RejectedAt).Select(m => m.Id).ToListAsync(ct);
            if (ids.Count == 0)
            {
                continue;
            }

            var before = DateTime.SpecifyKind(now, DateTimeKind.Utc).AddDays(-library.RejectedTrashDays);
            var result = await MediaActions.TrashOfLibrariesAsync(db, connections, null, ids.Select(id => (id, library.Id)).ToList(), 0,
                m => m.Flag == PhotoFlag.Reject && m.RejectedAt is { } at && at < before, ct);
            if (result.Moved > 0 || result.Errors.Count > 0)
            {
                ActivityLog.Add(db, null, "rejected", library.Name, Text.T("Rejected.Activity", result.Moved, library.RejectedTrashDays)
                    + (result.Errors.Count > 0 ? " " + string.Join("; ", result.Errors.Take(5)) : string.Empty), storageId: library.Id);
                await db.SaveChangesAsync(CancellationToken.None);
            }

            moved += result.Moved;
        }

        return moved;
    }
}
