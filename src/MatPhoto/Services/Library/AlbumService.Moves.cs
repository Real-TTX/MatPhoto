using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>
/// What a move into an album did: how many photos moved, how many were in it already or lie in another library (an album takes only photos of its own), why others
/// could not, and what puts them back (<see cref="AlbumService.UndoMoveAsync"/>).
/// </summary>
public sealed record AlbumStep(long AlbumId, string Album, bool Made, IReadOnlyList<MovedPhoto> Moved, int There, int Elsewhere, IReadOnlyList<string> Errors);

/// <summary>
/// One step of a merge: how many photos moved in it, and where the next one goes on (<see cref="After"/>); <see cref="Done"/>: it was the last one, and the album is
/// gone unless something <see cref="Stays"/> in it.
/// </summary>
public sealed record MergeStep(long IntoId, string Into, int Moved, long After, bool Done, bool Stays, IReadOnlyList<string> Errors);

/// <summary>Photos into albums on the web: a move, a new album of the photos chosen, both taken back, and two albums into one.</summary>
public static partial class AlbumService
{
    /// <summary>How many photos one step of a merge moves: the page shows how far it is, and no request runs for minutes.</summary>
    private const int MergeBatch = 50;

    /// <summary>Moves photos into an album of their library (<see cref="MediaActions.MoveSomeAsync"/>); what cannot move stays and is named, the others move.</summary>
    public static async Task<LibraryChange<AlbumStep>> MoveToAsync(AppDbContext db, StorageConnections connections, long userId, IReadOnlyCollection<long> ids, long albumId,
        CancellationToken ct = default)
    {
        if (await GetAsync(db, userId, albumId, ct) is not { } album)
        {
            return LibraryChange<AlbumStep>.Fail(ChangeStatus.NotFound, Text.T("Albums.Error.Gone"));
        }

        // only photos the person sees: any other id is none; one trashed meanwhile is just not there any more
        var visible = await StorageAccess.VisibleIdsAsync(db, userId, ct);
        var photos = await db.Media.AsNoTracking().Where(m => ids.Contains(m.Id) && visible.Contains(m.StorageId)).Select(m => new { m.Id, m.StorageId, m.AlbumId }).ToListAsync(ct);
        var here = photos.Where(p => p.StorageId == album.StorageId).ToList();
        var moved = await MediaActions.MoveSomeAsync(db, connections, userId, album.StorageId, here.Where(p => p.AlbumId != albumId).Select(p => p.Id).ToList(), null, albumId, null, ct);
        await MediaActions.CountAsync(db, album.StorageId, moved);
        return moved.Ok
            ? LibraryChange<AlbumStep>.Success(new AlbumStep(albumId, album.Title.Length > 0 ? album.Title : album.Name, false, moved.Value!.Moved,
                here.Count(p => p.AlbumId == albumId), photos.Count - here.Count, moved.Value.Errors))
            : LibraryChange<AlbumStep>.Fail(moved.Status, moved.Message, moved.Field);
    }

    /// <summary>Makes an album (<see cref="CreateAsync"/>) and moves the photos into it; when none could move, the album goes again.</summary>
    public static async Task<LibraryChange<AlbumStep>> MoveToNewAsync(AppDbContext db, StorageConnections connections, LibraryOptions options, long userId, IReadOnlyCollection<long> ids,
        AlbumInput input, CancellationToken ct = default)
    {
        if (!await db.Media.AnyAsync(m => ids.Contains(m.Id) && m.StorageId == input.StorageId, ct))
        {
            return LibraryChange<AlbumStep>.Fail(ChangeStatus.NotFound, Text.T("Albums.Error.NoPhotos"));
        }

        var (id, errors) = await CreateAsync(db, connections, options, userId, input, ct);
        if (id is not { } album)
        {
            return LibraryChange<AlbumStep>.Fail(ChangeStatus.Invalid, errors[0].Message, errors[0].Field);
        }

        // the album is there: its photos follow, whoever stops waiting
        var step = await MoveToAsync(db, connections, userId, ids, album, CancellationToken.None);
        if (step is not { Ok: true, Value.Moved.Count: > 0 })
        {
            await RemoveIfEmptyAsync(db, connections, album);
            return step.Ok ? LibraryChange<AlbumStep>.Fail(ChangeStatus.Failed, string.Join(" ", step.Value!.Errors)) : step;
        }

        return LibraryChange<AlbumStep>.Success(step.Value! with { Made = true });
    }

    /// <summary>
    /// "Rückgängig" of a move: every photo still in the album it went into (<paramref name="albumId"/>) goes back into the album it came from, under its old name –
    /// wherever that album lies now, never into one that is gone –, and the album made for them (<paramref name="made"/>) goes when nothing else is in it. Answers
    /// how many went back and why others did not.
    /// </summary>
    public static async Task<LibraryChange<(int Moved, IReadOnlyList<string> Errors)>> UndoMoveAsync(AppDbContext db, StorageConnections connections, long userId, long albumId,
        IReadOnlyCollection<MovedPhoto> photos, bool made, CancellationToken ct = default)
    {
        if (await GetAsync(db, userId, albumId, ct) is not { } album)
        {
            return LibraryChange<(int, IReadOnlyList<string>)>.Fail(ChangeStatus.NotFound, Text.T("Albums.Error.Gone"));
        }

        if (!album.CanEdit)
        {
            return LibraryChange<(int, IReadOnlyList<string>)>.Fail(ChangeStatus.Forbidden, Text.T("Marks.Error.ReadOnly"));
        }

        var ids = photos.Select(p => p.Id).ToList();
        var there = (await db.Media.AsNoTracking().Where(m => ids.Contains(m.Id) && m.AlbumId == albumId).Select(m => m.Id).ToListAsync(ct)).ToHashSet();
        var back = 0;
        var errors = new List<string>();
        LibraryChange<MoveResult>? last = null;
        foreach (var group in photos.Where(p => there.Contains(p.Id)).DistinctBy(p => p.Id).GroupBy(p => p.AlbumId))
        {
            var moved = await MediaActions.MoveSomeAsync(db, connections, userId, album.StorageId, group.Select(p => p.Id).ToList(), null, group.Key,
                group.ToDictionary(p => p.Id, p => p.Name), last is null ? ct : CancellationToken.None);
            if (moved.Ok)
            {
                last = moved;
                back += moved.Value!.Moved.Count;
                errors.AddRange(moved.Value.Errors);
            }
            else
            {
                errors.Add(moved.Message ?? Text.T("Albums.Error.Gone"));
            }
        }

        if (last is not null)
        {
            await MediaActions.CountAsync(db, album.StorageId, last);
        }

        if (made)
        {
            await RemoveIfEmptyAsync(db, connections, albumId);
        }

        return LibraryChange<(int, IReadOnlyList<string>)>.Success((back, errors.Distinct().ToList()));
    }

    /// <summary>
    /// One step of "Zusammenführen mit …" (the page asks for the next one until it is done): first the photos of the album go into <paramref name="intoId"/>,
    /// <see cref="MergeBatch"/> at a time (all of them, the rejected ones too, a Live Photo with its video), then the albums inside it – one of a name that is
    /// there already is merged with that one –, and the empty album goes (<see cref="RemoveIfEmptyAsync"/>). What cannot move stays in the album and is named.
    /// The other album keeps its name, its description and its cover; it gets the description of this one when it has none.
    /// </summary>
    public static async Task<LibraryChange<MergeStep>> MergeAsync(AppDbContext db, StorageConnections connections, long userId, long id, long intoId, long after,
        CancellationToken ct = default)
    {
        if (await GetAsync(db, userId, id, ct) is not { } album || await GetAsync(db, userId, intoId, ct) is not { } into)
        {
            return LibraryChange<MergeStep>.Fail(ChangeStatus.NotFound, Text.T("Albums.Error.Gone"));
        }

        if (!album.CanEdit || !into.CanEdit)
        {
            return LibraryChange<MergeStep>.Fail(ChangeStatus.Forbidden, Text.T("Marks.Error.ReadOnly"));
        }

        if (album.Path.Length == 0 || into.Path.Length == 0 || album.StorageId != into.StorageId || IsInside(into.Path, album.Path))
        {
            return LibraryChange<MergeStep>.Fail(ChangeStatus.Invalid, Text.T("Albums.Error.Merge"));
        }

        var name = into.Title.Length > 0 ? into.Title : into.Name;
        var errors = new List<string>();
        var moved = 0;

        // by their ids, so a photo that could not move is not tried again in every step
        var photos = await db.Media.AsNoTracking().Where(m => m.AlbumId == id && m.Id > after && !db.Media.Any(p => p.LiveVideoId == m.Id && p.AlbumId == id))
            .OrderBy(m => m.Id).Select(m => m.Id).Take(MergeBatch).ToListAsync(ct);
        if (photos.Count > 0)
        {
            var step = await MediaActions.MoveSomeAsync(db, connections, userId, album.StorageId, photos, null, intoId, null, ct);
            if (!step.Ok)
            {
                return LibraryChange<MergeStep>.Fail(step.Status, step.Message);
            }

            await MediaActions.CountAsync(db, album.StorageId, step);
            return LibraryChange<MergeStep>.Success(new MergeStep(intoId, name, step.Value!.Moved.Count, photos[^1], false, true, step.Value.Errors));
        }

        // the albums directly inside it, each with everything in it; one that lies in a plain folder of it keeps that folder
        var below = album.Path + "/";
        var inside = await db.Albums.AsNoTracking().Where(a => a.StorageId == album.StorageId && a.Path.StartsWith(below)).Select(a => new { a.Id, a.Path }).ToListAsync(ct);
        foreach (var inner in inside.Where(a => !inside.Any(b => b.Id != a.Id && a.Path.StartsWith(b.Path + "/", StringComparison.Ordinal))).OrderBy(a => a.Path, StringComparer.Ordinal))
        {
            // the album merged into the one it lies in, with an album inside of its own name: its place there is this very album, so its photos go on into it
            var target = $"{into.Path}/{inner.Path[below.Length..]}";
            var same = target == album.Path ? intoId
                : await db.Albums.AsNoTracking().Where(a => a.StorageId == album.StorageId && a.Path == target).Select(a => (long?)a.Id).FirstOrDefaultAsync(CancellationToken.None);
            if (same is { } other)
            {
                for (var (at, more) = (0L, true); more;)
                {
                    var step = await MergeAsync(db, connections, userId, inner.Id, other, at, CancellationToken.None);
                    errors.AddRange(step.Ok ? step.Value!.Errors : [$"{AlbumNames.FolderName(inner.Path)}: {step.Message}"]);
                    (moved, at, more) = step.Ok ? (moved + step.Value!.Moved, step.Value.After, !step.Value.Done) : (moved, at, false);
                }

                continue;
            }

            // under the name it has, also one MatPhoto would never give ("Urlaub 24.12.", two spaces): the check of a new name would keep it here for ever
            var (found, above) = await LookAsync(db, () => db.Albums.FirstOrDefaultAsync(a => a.Id == inner.Id), a => a, CancellationToken.None);
            var went = found is null ? null : await MoveAsync(db, connections, userId, found, above, await db.Storages.AsNoTracking().FirstAsync(s => s.Id == album.StorageId, CancellationToken.None),
                AlbumNames.ParentOf(target), AlbumNames.FolderName(target), placeField: false, offered: false, CancellationToken.None);
            if (went is { Ok: false })
            {
                errors.Add($"{AlbumNames.FolderName(inner.Path)}: {went.Message ?? Text.T("Albums.Error.Gone")}");
            }

            db.ChangeTracker.Clear();
        }

        var gone = await RemoveIfEmptyAsync(db, connections, id);
        if (gone)
        {
            if (string.IsNullOrWhiteSpace(into.Description) && !string.IsNullOrWhiteSpace(album.Description))
            {
                await db.Albums.Where(a => a.Id == intoId && a.Description == into.Description).ExecuteUpdateAsync(u => u.SetProperty(a => a.Description, album.Description), CancellationToken.None);
            }

            ActivityLog.Add(db, userId, "album", album.Name, $"merge into {into.Path}", storageId: album.StorageId, albumId: intoId);
            await db.SaveChangesAsync(CancellationToken.None);
        }

        return LibraryChange<MergeStep>.Success(new MergeStep(intoId, name, moved, after, true, !gone, errors));
    }

    /// <summary>
    /// Takes an album away that holds nothing any more: no photo and no album in the library, and nothing in its folder but what a system leaves there
    /// (<see cref="MediaFormats.IsLeftover"/>) or Lightroom's sidecars of photos that went (each photo took its copy along, <see cref="MarkService.MoveSidecarAsync"/>):
    /// then the folder goes into the trash folder, as after an import. Anything else in it – a file MatPhoto does not know, a photo no scan saw yet, another
    /// storage that begins there – keeps it. The empty folders above it go too. False when it stays.
    /// </summary>
    private static async Task<bool> RemoveIfEmptyAsync(AppDbContext db, StorageConnections connections, long id)
    {
        var none = CancellationToken.None;
        if (await db.Albums.AsNoTracking().Include(a => a.Storage).FirstOrDefaultAsync(a => a.Id == id, none) is not { Path.Length: > 0, Storage: { } storage })
        {
            return false;
        }

        var others = await OtherRootsAsync(db, storage, none); // before the storage is held (see MoveOnceAsync)
        var provider = connections.Create(storage);
        using var change = await LibraryChanges.BeginAsync(db, storage.Id, none);

        // as it is now that the storage is held
        if (await db.Albums.AsNoTracking().Where(a => a.Id == id).Select(a => a.Path).FirstOrDefaultAsync(none) is not { Length: > 0 } path)
        {
            return false;
        }

        var below = path + "/";
        if (others.Holds(path) || await db.Media.AnyAsync(m => m.StorageId == storage.Id && (m.AlbumId == id || m.Path.StartsWith(below)), none)
            || await db.Albums.AnyAsync(a => a.StorageId == storage.Id && a.Path.StartsWith(below), none))
        {
            return false;
        }

        try
        {
            if (await OtherSpellingAsync(provider, path, none) is not null)
            {
                return false; // the folder of another album (see DeleteAsync)
            }

            var left = await provider.ListAsync(path, none);
            if (!left.All(e => MediaFormats.IsLeftover(e) || (!e.IsFolder && e.Name.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase))))
            {
                return false;
            }

            change.Touch(path);
            if (left.Count > 0 || !await provider.RemoveEmptyFolderAsync(path, none))
            {
                var target = await ImportFolders.TrashTargetAsync(provider, TrashService.Stamp(), path, none);
                await StorageFolders.EnsureAsync(provider, AlbumNames.ParentOf(target), none);
                await provider.MoveAsync(path, target, overwrite: false, none);
            }
        }
        catch (Exception ex)
        {
            StorageErrors.Write(log => log.LogInformation("The empty album {Path} stays: {Message}", path, StorageErrors.Message(ex)));
            return false;
        }

        await db.Albums.Where(a => a.Id == id)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.UpdateState, SoftEntity.Deleted).SetProperty(a => a.UpdateDate, DateTime.UtcNow).SetProperty(a => a.TrashedInId, (long?)null), none);
        await RemoveEmptyFoldersAsync(db, provider, storage.Id, others, AlbumNames.ParentOf(path), string.Empty, none);
        return true;
    }
}
