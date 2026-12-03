using System.Text;
using MatPhoto.Data;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>How a change of the library ended (the app API turns it into 200, 400, 403, 404, 409).</summary>
public enum ChangeStatus
{
    Ok,

    /// <summary>The record does not exist for the person (404, like one that is not there).</summary>
    NotFound,

    /// <summary>The person may see it but not change it (403: a Viewer, a read-only storage).</summary>
    Forbidden,

    /// <summary>What was sent is wrong (400, with <see cref="LibraryChange{T}.Field"/>).</summary>
    Invalid,

    /// <summary>It exists already, or was changed meanwhile (409).</summary>
    Conflict,

    /// <summary>The storage refused or failed (the message says what it said).</summary>
    Failed,
}

/// <summary>The answer of a change of the library: the value, or why not (a message for people, the field it is about).</summary>
public sealed record LibraryChange<T>(ChangeStatus Status, T? Value = default, string? Message = null, string? Field = null)
{
    public bool Ok => Status == ChangeStatus.Ok;

    public static LibraryChange<T> Success(T value) => new(ChangeStatus.Ok, value);

    public static LibraryChange<T> Fail(ChangeStatus status, string? message = null, string? field = null) => new(status, default, message, field);
}

/// <summary>
/// The marks and the development of photos. The XMP sidecar beside the file (<c>IMG_0001.JPG.xmp</c>) is the truth: a change is written there first (atomically: a
/// temporary file, then renamed; every property of other programs stays), then into the record of the photo; a scan reads the sidecars that changed (written by
/// ThixPhoto on the NAS, by Lightroom …), and every one once more after the reader learnt more properties. Setting marks needs the role Editor on the storage
/// (they are written into it); seeing them needs Viewer.
/// </summary>
public static class MarkService
{
    /// <summary>
    /// Sets the marks and/or changes the development of a photo (null = keep that part as the sidecar has it). <paramref name="changeDevelop"/> gets the
    /// development the sidecar has (a photo without one: <see cref="DevelopSettings.Default"/>) and answers the new one, so what a client leaves out keeps its
    /// value. <paramref name="storageId"/> limits it to one library (the app API names the library in the address).
    /// </summary>
    public static async Task<LibraryChange<Media>> SetAsync(AppDbContext db, StorageConnections connections, long userId, long mediaId, long? storageId, PhotoMarks? marks,
        Func<DevelopSettings, DevelopSettings>? changeDevelop, CancellationToken ct = default)
    {
        var grants = await StorageAccess.ListForPersonAsync(db, userId, ct);
        var media = await db.Media.Include(m => m.Storage).FirstOrDefaultAsync(m => m.Id == mediaId, ct);
        var grant = media is null ? null : grants.FirstOrDefault(g => g.Id == media.StorageId && g.IsLibrary);
        if (media?.Storage is null || grant is null || (storageId is { } only && only != media.StorageId))
        {
            return LibraryChange<Media>.Fail(ChangeStatus.NotFound);
        }

        if (grant.Role < AccessRole.Editor)
        {
            return LibraryChange<Media>.Fail(ChangeStatus.Forbidden, Localization.Text.T("Marks.Error.ReadOnly"));
        }

        try
        {
            await WriteAsync(connections.Create(media.Storage), media, marks, changeDevelop, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return LibraryChange<Media>.Fail(ChangeStatus.Failed, StorageErrors.Message(ex));
        }

        await db.SaveChangesAsync(ct);
        return LibraryChange<Media>.Success(media);
    }

    /// <summary>Changes the marks of several photos the same way (the grid: stars, a flag, a colour for the selection). Answers how many changed; photos the person may not change are left.</summary>
    public static async Task<(int Changed, int Refused, IReadOnlyList<string> Errors)> ChangeManyAsync(AppDbContext db, StorageConnections connections, long userId,
        IReadOnlyCollection<long> mediaIds, Func<PhotoMarks, PhotoMarks> change, CancellationToken ct = default)
    {
        var writable = await StorageAccess.WritableIdsAsync(db, userId, ct);
        var media = await db.Media.Include(m => m.Storage).Where(m => mediaIds.Contains(m.Id)).ToListAsync(ct);
        var refused = mediaIds.Count - media.Count(m => writable.Contains(m.StorageId));
        var errors = new List<string>();
        var changed = 0;
        foreach (var group in media.Where(m => writable.Contains(m.StorageId)).GroupBy(m => m.StorageId))
        {
            var provider = connections.Create(group.First().Storage!);
            foreach (var m in group)
            {
                var marks = change(PhotoMarks.Of(m)).Normalized();
                if (marks == PhotoMarks.Of(m))
                {
                    continue;
                }

                try
                {
                    await WriteAsync(provider, m, marks, null, ct);
                    changed++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Add($"{m.FileName}: {StorageErrors.Message(ex)}");
                }
            }
        }

        await db.SaveChangesAsync(ct);
        return (changed, refused, errors);
    }

    /// <summary>Writes the sidecar of a photo and copies what it says into the record (not saved yet).</summary>
    private static async Task WriteAsync(IStorageProvider provider, Media media, PhotoMarks? marks, Func<DevelopSettings, DevelopSettings>? changeDevelop, CancellationToken ct)
    {
        var own = XmpSidecar.SidecarOf(media.Path);
        var existing = await ReadTextAsync(provider, own, ct) ?? await ReadTextAsync(provider, XmpSidecar.AdobeSidecarOf(media.Path), ct);
        var current = existing is null ? null : XmpSidecar.Read(existing);
        var newMarks = (marks ?? current?.Marks ?? PhotoMarks.Of(media)).Normalized();
        var currentDevelop = current?.Develop ?? DevelopSettings.FromJson(media.Develop);
        var newDevelop = Stored(changeDevelop is null ? currentDevelop : changeDevelop(currentDevelop));
        var unchanged = current is not null && current.Marks == newMarks && Stored(current.Develop) == newDevelop;
        if (!unchanged)
        {
            await WriteTextAsync(provider, own, XmpSidecar.Write(existing, newMarks, newDevelop), ct);
        }

        var entry = await provider.GetAsync(own, ct) ?? await provider.GetAsync(XmpSidecar.AdobeSidecarOf(media.Path), ct);
        Apply(media, newMarks, newDevelop, entry);
    }

    /// <summary>The development as the sidecar keeps it: in range, the sliders whole numbers, the exposure in hundredths (so the record says what the file says).</summary>
    public static DevelopSettings Stored(DevelopSettings settings)
    {
        var s = settings.Clamped();
        return s with
        {
            Exposure = Math.Round(s.Exposure, 2),
            Contrast = Math.Round(s.Contrast),
            Highlights = Math.Round(s.Highlights),
            Shadows = Math.Round(s.Shadows),
            Whites = Math.Round(s.Whites),
            Blacks = Math.Round(s.Blacks),
            Temperature = Math.Round(s.Temperature),
            Tint = Math.Round(s.Tint),
            Vibrance = Math.Round(s.Vibrance),
            Saturation = Math.Round(s.Saturation),
            Clarity = Math.Round(s.Clarity),
            Dehaze = Math.Round(s.Dehaze),
            Sharpness = Math.Round(s.Sharpness),
            Vignette = Math.Round(s.Vignette),
            Enhance = Math.Round(s.Enhance),
            Texture = Math.Round(s.Texture),
            Sky = Math.Round(s.Sky),
            GoldenHour = Math.Round(s.GoldenHour),
            Foliage = Math.Round(s.Foliage),
            Glow = Math.Round(s.Glow),
            ShadowHue = Math.Round(s.ShadowHue),
            ShadowSaturation = Math.Round(s.ShadowSaturation),
            HighlightHue = Math.Round(s.HighlightHue),
            HighlightSaturation = Math.Round(s.HighlightSaturation),
            ToningBalance = Math.Round(s.ToningBalance),
            Grain = Math.Round(s.Grain),
            NoiseReduction = Math.Round(s.NoiseReduction),
            ColorNoiseReduction = Math.Round(s.ColorNoiseReduction),
            Angle = Math.Round(s.Angle, 5),
            CropLeft = Math.Round(s.CropLeft, 5),
            CropTop = Math.Round(s.CropTop, 5),
            CropRight = Math.Round(s.CropRight, 5),
            CropBottom = Math.Round(s.CropBottom, 5),
        };
    }

    /// <summary>Copies marks and development into a record (with the key of its developed thumbnails and the state of the sidecar).</summary>
    internal static void Apply(Media media, PhotoMarks marks, DevelopSettings develop, StorageEntry? sidecar)
    {
        marks.ApplyTo(media);
        media.Develop = develop.ToJson();
        media.DevelopHash = media.Type == MediaType.Photo ? develop.CacheKey(media.ContentHash) : null;
        media.SidecarSize = sidecar?.Size;
        media.SidecarModified = sidecar is null ? null : DateTime.SpecifyKind(sidecar.Modified, DateTimeKind.Utc);
        media.SidecarReader = sidecar is null ? 0 : XmpSidecar.ReaderVersion;
    }

    /// <summary>
    /// The storages with a photo whose sidecar an older reader read (<see cref="XmpSidecar.ReaderVersion"/>: one that knew fewer properties) – their next scan
    /// reads those sidecars again (<see cref="SyncAsync"/>).
    /// </summary>
    public static Task<List<long>> OutdatedAsync(AppDbContext db, CancellationToken ct) =>
        db.Media.Where(m => m.SidecarSize != null && m.SidecarReader < XmpSidecar.ReaderVersion).Select(m => m.StorageId).Distinct().ToListAsync(ct);

    /// <summary>
    /// The part of a scan for the sidecars: every photo whose sidecar is new, changed or gone – or was read by an older reader (<see cref="XmpSidecar.ReaderVersion"/>:
    /// one that knew fewer properties) – gets the marks and the development it says (a sidecar that cannot be read leaves them). <paramref name="sidecars"/> are
    /// the <c>.xmp</c> files the scan listed, by path. Answers how many records changed.
    /// </summary>
    public static async Task<int> SyncAsync(AppDbContext db, IStorageProvider provider, long storageId, IReadOnlyDictionary<string, StorageEntry> sidecars, CancellationToken ct)
    {
        var rows = await db.Media.AsNoTracking().Where(m => m.StorageId == storageId)
            .Select(m => new { m.Id, m.Path, m.SidecarSize, m.SidecarModified, m.SidecarReader }).ToListAsync(ct);
        var changed = 0;
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var entry = sidecars.GetValueOrDefault(XmpSidecar.SidecarOf(row.Path)) ?? sidecars.GetValueOrDefault(XmpSidecar.AdobeSidecarOf(row.Path));
            if (entry is null)
            {
                if (row.SidecarSize is null)
                {
                    continue;
                }
            }
            else if (row.SidecarSize == entry.Size && row.SidecarModified is { } known && Math.Abs((entry.Modified - known).TotalSeconds) <= 2
                && row.SidecarReader >= XmpSidecar.ReaderVersion)
            {
                continue;
            }

            SidecarContent? content = null;
            if (entry is not null)
            {
                try
                {
                    content = await ReadSidecarAsync(provider, entry, ct);
                }
                catch (StorageException ex)
                {
                    if (ex.Code == StorageError.AccessDenied && row.SidecarSize is not null && row.SidecarReader < XmpSidecar.ReaderVersion)
                    {
                        await MarkUnreadableAsync(db, row.Id, ct);
                    }

                    continue; // read again by the next scan
                }
            }

            var media = await db.Media.FirstOrDefaultAsync(m => m.Id == row.Id, ct);
            if (media is null)
            {
                continue;
            }

            ApplySidecar(media, entry, content);
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            changed++;
        }

        return changed;
    }

    /// <summary>
    /// Reads the sidecars of the photos an app is about to get (a page of photos, the change feed) that an older reader read (<see cref="XmpSidecar.ReaderVersion"/>),
    /// and updates their records as a scan does (<see cref="SyncAsync"/>): the API never hands out an old reading, which lacks what the reader learnt – a copy of
    /// such a development pasted onto another photo would erase it there. Until the scan after an update has read them, that is the reading of the file; the
    /// other photos are not read. A sidecar that cannot be read keeps its record (the scan deals with it); when the storage fails (or is known to be unreachable)
    /// the rest keep theirs too. <paramref name="media"/> are records read without tracking; they get what their sidecars say.
    /// </summary>
    public static async Task ReadOutdatedAsync(AppDbContext db, StorageConnections connections, Storage storage, IReadOnlyList<Media> media, CancellationToken ct)
    {
        var outdated = media.Where(m => m.SidecarSize != null && m.SidecarReader < XmpSidecar.ReaderVersion).ToList();
        if (outdated.Count == 0 || connections.StatusOf(storage.Id) is { Reachable: false })
        {
            return;
        }

        var provider = connections.Create(storage);
        foreach (var m in outdated)
        {
            StorageEntry? entry;
            SidecarContent? content;
            try
            {
                entry = await provider.GetAsync(XmpSidecar.SidecarOf(m.Path), ct) is { IsFolder: false } own ? own
                    : await provider.GetAsync(XmpSidecar.AdobeSidecarOf(m.Path), ct) is { IsFolder: false } adobe ? adobe : null;
                content = entry is null ? null : await ReadSidecarAsync(provider, entry, ct);
            }
            catch (StorageException ex) when (ex.Code is StorageError.AccessDenied or StorageError.NotFound)
            {
                continue; // this file: the scan reads it (or marks it as one that cannot be read)
            }
            catch (StorageException)
            {
                break; // the storage fails: the rest wait for the scan
            }

            db.Media.Attach(m);
            ApplySidecar(m, entry, content);
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>What a sidecar says; null when it is broken (no XMP) or far too large for one.</summary>
    private static async Task<SidecarContent?> ReadSidecarAsync(IStorageProvider provider, StorageEntry entry, CancellationToken ct) =>
        await ReadTextAsync(provider, entry.Path, ct) is { } text ? XmpSidecar.Read(text) : null;

    /// <summary>
    /// Copies what the sidecar of a photo says into its record (not saved yet): <paramref name="entry"/> null – the sidecar was removed, so were the marks;
    /// <paramref name="content"/> null – broken: the marks stay, it is not read again until it changes (or the reader does), the key follows the engine of now.
    /// </summary>
    private static void ApplySidecar(Media media, StorageEntry? entry, SidecarContent? content)
    {
        if (entry is null)
        {
            Apply(media, PhotoMarks.Empty, DevelopSettings.Default, null);
        }
        else if (content is null)
        {
            media.SidecarSize = entry.Size;
            media.SidecarModified = DateTime.SpecifyKind(entry.Modified, DateTimeKind.Utc);
            media.SidecarReader = XmpSidecar.ReaderVersion;
            media.DevelopHash = media.Type == MediaType.Photo ? DevelopSettings.FromJson(media.Develop).CacheKey(media.ContentHash) : null;
        }
        else
        {
            Apply(media, content.Marks, Stored(content.Develop), entry);
        }
    }

    /// <summary>
    /// A sidecar an older reader read that may not be read now (no permission – that does not pass by itself): the record keeps what it has and counts as read
    /// by the reader of now, so it does not make every start scan its library (<see cref="OutdatedAsync"/>); without the time of its sidecar every scan that runs
    /// anyway tries it again, and reads it once it may.
    /// </summary>
    private static Task MarkUnreadableAsync(AppDbContext db, long mediaId, CancellationToken ct) =>
        db.Media.Where(m => m.Id == mediaId).ExecuteUpdateAsync(u => u
            .SetProperty(m => m.SidecarReader, XmpSidecar.ReaderVersion)
            .SetProperty(m => m.SidecarModified, (DateTime?)null), ct);

    /// <summary>
    /// The sidecar goes with a file that moves (into another album, into the trash and back): its own one is moved; one of Lightroom (<c>IMG_0001.xmp</c>, perhaps of a
    /// RAW and its JPEG both) stays and is copied as the own sidecar of the moved file.
    /// </summary>
    public static async Task<bool> MoveSidecarAsync(IStorageProvider provider, string from, string to, CancellationToken ct)
    {
        try
        {
            var own = XmpSidecar.SidecarOf(from);
            if (await provider.GetAsync(own, ct) is { IsFolder: false })
            {
                await provider.MoveAsync(own, XmpSidecar.SidecarOf(to), overwrite: true, ct);
                return true;
            }

            if (await ReadTextAsync(provider, XmpSidecar.AdobeSidecarOf(from), ct) is { } adobe)
            {
                await WriteTextAsync(provider, XmpSidecar.SidecarOf(to), adobe, ct);
                return true;
            }
        }
        catch (StorageException ex)
        {
            StorageErrors.Log?.LogInformation("The sidecar of {Path} could not go with it: {Message}", from, ex.Message);
        }

        return false;
    }

    /// <summary>The text of a sidecar; null when there is none (or it is far too large for one).</summary>
    public static async Task<string?> ReadTextAsync(IStorageProvider provider, string path, CancellationToken ct)
    {
        var entry = await provider.GetAsync(path, ct);
        if (entry is null || entry.IsFolder || entry.Size > XmpSidecar.MaxBytes)
        {
            return null;
        }

        await using var stream = await provider.OpenReadAsync(path, 0, ct);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(ct);
    }

    /// <summary>Writes a sidecar so that no reader ever sees half of it: into a hidden temporary file beside it, then renamed onto it.</summary>
    public static async Task WriteTextAsync(IStorageProvider provider, string path, string text, CancellationToken ct)
    {
        var bytes = new UTF8Encoding(false).GetBytes(text);
        var parent = AlbumNames.ParentOf(path);
        var name = AlbumNames.FolderName(path);
        var temp = (parent.Length == 0 ? string.Empty : parent + "/") + $".{(name.Length > 100 ? name[..100] : name)}.tmp-{Guid.NewGuid():N}";
        try
        {
            using (var content = new MemoryStream(bytes, writable: false))
            {
                await provider.WriteAsync(temp, content, bytes.Length, overwrite: true, ct);
            }

            await provider.MoveAsync(temp, path, overwrite: true, ct);
        }
        catch (StorageException ex) when (ex.Code is StorageError.Conflict or StorageError.NotSupported)
        {
            // a protocol that does not rename onto a file: written in place
            await TryDeleteAsync(provider, temp, ct);
            using var content = new MemoryStream(bytes, writable: false);
            await provider.WriteAsync(path, content, bytes.Length, overwrite: true, ct);
        }
    }

    private static async Task TryDeleteAsync(IStorageProvider provider, string path, CancellationToken ct)
    {
        try
        {
            await provider.DeleteAsync(path, ct);
        }
        catch (StorageException)
        {
            // it was never written
        }
    }
}
