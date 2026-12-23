using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>What a merge of two albums did: the album that has the photos now, how many moved, and whether the other one is gone (false: something MatPhoto does not know lies in its folder).</summary>
public sealed record AlbumMerge(string Path, int PhotoCount, int Moved, bool Removed);

/// <summary>Two albums into one, by their paths and in one go (the apps).</summary>
public static partial class AlbumService
{
    /// <summary>
    /// The album <paramref name="from"/> goes into the album <paramref name="into"/> of the same library, step by step as the web does it (<see cref="MergeAsync"/>:
    /// every photo with the video of its Live Photo, the rejected ones too, the albums inside it, then the empty folder). Whoever stops waiting does not stop it
    /// half way. What cannot move stays in its album, and the merge says why.
    /// </summary>
    public static async Task<LibraryChange<AlbumMerge>> MergeAtAsync(AppDbContext db, StorageConnections connections, long userId, long storageId, string? from, string? into,
        CancellationToken ct = default)
    {
        if (await FindByPathAsync(db, userId, storageId, from, ct) is not { } source || await FindByPathAsync(db, userId, storageId, into, ct) is not { } target)
        {
            return LibraryChange<AlbumMerge>.Fail(ChangeStatus.NotFound);
        }

        if (source.Role < AccessRole.Editor)
        {
            return LibraryChange<AlbumMerge>.Fail(ChangeStatus.Forbidden, Text.T("Marks.Error.ReadOnly"));
        }

        if (source.Album.Path.Length == 0)
        {
            return LibraryChange<AlbumMerge>.Fail(ChangeStatus.Invalid, Text.T("Albums.Error.RootMove"), "from");
        }

        if (target.Album.Path.Length == 0 || IsInside(target.Album.Path, source.Album.Path))
        {
            return LibraryChange<AlbumMerge>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.MergeInto"), "into");
        }

        var none = CancellationToken.None;
        var errors = new List<string>();
        var (moved, after, gone) = (0, 0L, false);
        for (var done = false; !done;)
        {
            var step = await MergeAsync(db, connections, userId, source.Album.Id, target.Album.Id, after, none);
            if (!step.Ok)
            {
                return LibraryChange<AlbumMerge>.Fail(step.Status, step.Message, "from");
            }

            (moved, after, done, gone) = (moved + step.Value!.Moved, step.Value.After, step.Value.Done, step.Value is { Done: true, Stays: false });
            errors.AddRange(step.Value.Errors);
        }

        if (errors.Count > 0)
        {
            return LibraryChange<AlbumMerge>.Fail(ChangeStatus.Failed, string.Join(' ', errors.Distinct().Take(5)));
        }

        var now = await db.Albums.AsNoTracking().Where(a => a.Id == target.Album.Id).Select(a => new { a.Path, a.MediaCount }).FirstOrDefaultAsync(none);
        return LibraryChange<AlbumMerge>.Success(new AlbumMerge(now?.Path ?? target.Album.Path, now?.MediaCount ?? 0, moved, gone));
    }
}
