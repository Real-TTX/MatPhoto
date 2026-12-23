using System.Globalization;
using MatPhoto.Data;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Apps;

/// <summary>What an app sends to merge two albums of a library: every photo of <c>from</c> goes into <c>into</c> (both by their path).</summary>
public sealed record ApiAlbumMergeInput(string? From, string? Into);

/// <summary>A photo that moved, with the album it came from (<c>from</c>, "" the top of the library): a move of it back into that album is the undo.</summary>
public sealed record ApiMovedMedia : ApiMedia
{
    public ApiMovedMedia(ApiMedia media, string from)
        : base(media) => From = from;

    public string From { get; }
}

public static partial class AppLibrary
{
    /// <summary>
    /// Moves photos into an album of their library (<see cref="MediaActions.MoveAsync"/>; "" is its top, for photos that go back there) and says of each which
    /// album it came from.
    /// </summary>
    public static async Task<LibraryChange<IReadOnlyList<ApiMovedMedia>>> MoveMediaAsync(AppDbContext db, StorageConnections connections, long userId, long storageId,
        IReadOnlyCollection<long> ids, string? albumPath, CancellationToken ct = default)
    {
        var before = (await db.Media.AsNoTracking().Where(m => m.StorageId == storageId && ids.Contains(m.Id)).Select(m => new { m.Id, m.Path }).ToListAsync(ct))
            .ToDictionary(m => m.Id.ToString(CultureInfo.InvariantCulture), m => AlbumNames.ParentOf(m.Path));
        var moved = await MediaActions.MoveAsync(db, connections, userId, storageId, ids, albumPath, ct);
        return moved.Ok
            ? LibraryChange<IReadOnlyList<ApiMovedMedia>>.Success((await ToApiAsync(db, userId, moved.Value!.ToList(), CancellationToken.None))
                .Select(m => new ApiMovedMedia(m, before.GetValueOrDefault(m.Id, m.AlbumPath))).ToList())
            : LibraryChange<IReadOnlyList<ApiMovedMedia>>.Fail(moved.Status, moved.Message, moved.Field);
    }
}
