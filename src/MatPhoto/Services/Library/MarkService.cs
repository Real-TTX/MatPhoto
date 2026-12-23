using System.Text;
using MatPhoto.Data;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>How a change of the library ended (the app API turns it into 200, 400, 403, 404, 409, 500, 507).</summary>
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

    /// <summary>The storage has no room for it (507, the field <c>space</c>).</summary>
    Full,
}

/// <summary>The answer of a change of the library: the value, or why not (a message for people, the field it is about).</summary>
public sealed record LibraryChange<T>(ChangeStatus Status, T? Value = default, string? Message = null, string? Field = null)
{
    public bool Ok => Status == ChangeStatus.Ok;

    public static LibraryChange<T> Success(T value) => new(ChangeStatus.Ok, value);

    public static LibraryChange<T> Fail(ChangeStatus status, string? message = null, string? field = null) => new(status, default, message, field);

    /// <summary>A storage that failed in the words for people; a full one says so (<see cref="ChangeStatus.Full"/>).</summary>
    public static LibraryChange<T> Failed(Exception ex, string? field = null)
        => StorageErrors.Classify(ex).Code == StorageError.Full
            ? Fail(ChangeStatus.Full, StorageErrors.Message(ex), "space")
            : Fail(ChangeStatus.Failed, StorageErrors.Message(ex), field);
}

/// <summary>
/// The marks and the development of photos. The XMP sidecar beside the file (<c>IMG_0001.JPG.xmp</c>) is the truth: a change is written there first (atomically: a
/// temporary file, then renamed; every property of other programs stays), then into the record of the photo; a scan reads the sidecars that changed (written by
/// ThixPhoto on the NAS, by Lightroom …), and every one once more after the reader learnt more properties. Setting marks needs the role Editor on the storage
/// (they are written into it); seeing them needs Viewer.
/// </summary>
public static class MarkService
{
    /// <summary>The writers of each sidecar now (storage and path, without the case: SMB and Windows ignore it) and how many wait for it.</summary>
    private static readonly Dictionary<string, (SemaphoreSlim Gate, int Users)> SidecarGates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// One read-modify-write of a sidecar at a time: a star landing while a video's edit is saved would else write the sidecar it read before – without the
    /// trim. Held from the read to the write (the record is saved after it; each save changes only what it changed).
    /// </summary>
    internal static async Task<IDisposable> HoldSidecarAsync(long storageId, string sidecar, CancellationToken ct)
    {
        var key = storageId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + sidecar;
        SemaphoreSlim gate;
        lock (SidecarGates)
        {
            var (known, users) = SidecarGates.TryGetValue(key, out var entry) ? entry : (new SemaphoreSlim(1, 1), 0);
            gate = known;
            SidecarGates[key] = (gate, users + 1);
        }

        try
        {
            await gate.WaitAsync(ct);
        }
        catch
        {
            LetGo(key, gate, entered: false);
            throw;
        }

        return new SidecarHold(() => LetGo(key, gate, entered: true));
    }

    private static void LetGo(string key, SemaphoreSlim gate, bool entered)
    {
        if (entered)
        {
            gate.Release();
        }

        lock (SidecarGates)
        {
            var (_, users) = SidecarGates[key];
            if (users <= 1)
            {
                SidecarGates.Remove(key);
            }
            else
            {
                SidecarGates[key] = (gate, users - 1);
            }
        }
    }

    private sealed class SidecarHold(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    /// <summary>
    /// So many scans in a row that cannot read a sidecar an older reader read (<see cref="Media.SidecarFailures"/>) make it count as read by the reader of now:
    /// no start and no re-read waits for it any more, but its development stays unconfirmed (<see cref="IsRead"/>) until a read of it succeeds.
    /// </summary>
    public const int MaxSidecarFailures = 3;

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

    /// <summary>
    /// Changes what is set on a video (<see cref="VideoChanges.Merge"/>: the range, the cover picture, the sound, the turn and the mirror; what <paramref name="change"/>
    /// leaves out keeps the value its sidecar has): the sidecar first – the four video properties and the turn and mirror of its development, every other value
    /// kept –, then the record (<see cref="Media.VideoEdit"/>, <see cref="Media.Develop"/>, the key of its tile). Needs an Editor; the video of a Live Photo is not
    /// edited here (404); a photo is refused on the field <c>video</c>.
    /// </summary>
    public static async Task<LibraryChange<Media>> SetVideoAsync(AppDbContext db, StorageConnections connections, long userId, long mediaId, long? storageId,
        System.Text.Json.JsonElement change, CancellationToken ct = default)
    {
        var grants = await StorageAccess.ListForPersonAsync(db, userId, ct);
        var media = await db.Media.Include(m => m.Storage).FirstOrDefaultAsync(m => m.Id == mediaId, ct);
        var grant = media is null ? null : grants.FirstOrDefault(g => g.Id == media.StorageId && g.IsLibrary);
        if (media?.Storage is null || grant is null || (storageId is { } only && only != media.StorageId) || (media.Traits & MediaTraits.LiveVideo) != 0)
        {
            return LibraryChange<Media>.Fail(ChangeStatus.NotFound);
        }

        if (media.Type != MediaType.Video)
        {
            return LibraryChange<Media>.Fail(ChangeStatus.Invalid, Localization.Text.T("Api.Error.NotVideo"), "video");
        }

        if (grant.Role < AccessRole.Editor)
        {
            return LibraryChange<Media>.Fail(ChangeStatus.Forbidden, Localization.Text.T("Marks.Error.ReadOnly"));
        }

        try
        {
            var provider = connections.Create(media.Storage);
            var own = XmpSidecar.SidecarOf(media.Path);
            using var hold = await HoldSidecarAsync(media.StorageId, own, ct);
            var adobe = await AdobeSidecarAsync(provider, media.Path, media.Type, ct);
            var existing = await ReadTextAsync(provider, own, ct) ?? (adobe is null ? null : await ReadTextAsync(provider, adobe, ct));
            var current = existing is null ? null : XmpSidecar.Read(existing);
            var marks = (current?.Marks ?? PhotoMarks.Of(media)).Normalized();
            var develop = current?.Develop ?? DevelopSettings.FromJson(media.Develop);
            var edit = current?.Video ?? VideoEdit.FromJson(media.VideoEdit);
            VideoChange merged;
            try
            {
                merged = VideoChanges.Merge(new VideoChange(edit, develop.Rotation, develop.FlipHorizontal), change);
            }
            catch (VideoChangeException ex)
            {
                return LibraryChange<Media>.Fail(ChangeStatus.Invalid, ex.Message, ex.Field);
            }

            var newDevelop = Stored(develop with { Rotation = merged.Rotation, FlipHorizontal = merged.FlipHorizontal });
            if (current is null || merged.Edit != edit || Stored(develop) != newDevelop)
            {
                await WriteTextAsync(provider, own, XmpSidecar.Write(existing, marks, newDevelop, media.Width > 0 && media.Height > 0 ? (media.Width, media.Height) : null, merged.Edit), ct);
            }

            Apply(media, marks, newDevelop, await provider.GetAsync(own, ct), merged.Edit);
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

    /// <summary>Writes the face regions of a photo into its sidecar (<see cref="Faces.PeopleSidecars"/>) and copies what it says into the record (not saved yet).</summary>
    internal static Task WriteFacesAsync(IStorageProvider provider, Media media, IReadOnlyList<FaceRegion> faces, CancellationToken ct) =>
        WriteAsync(provider, media, null, null, ct, faces);

    /// <summary>
    /// Writes the sidecar of a photo and copies what it says into the record (not saved yet). The face regions stay as the sidecar has them – marks a person or an
    /// app sends never take them away – unless <paramref name="faces"/> are given.
    /// </summary>
    private static async Task WriteAsync(IStorageProvider provider, Media media, PhotoMarks? marks, Func<DevelopSettings, DevelopSettings>? changeDevelop, CancellationToken ct,
        IReadOnlyList<FaceRegion>? faces = null)
    {
        var own = XmpSidecar.SidecarOf(media.Path);
        using var hold = await HoldSidecarAsync(media.StorageId, own, ct);
        var adobe = await AdobeSidecarAsync(provider, media.Path, media.Type, ct);
        var existing = await ReadTextAsync(provider, own, ct) ?? (adobe is null ? null : await ReadTextAsync(provider, adobe, ct));
        var current = existing is null ? null : XmpSidecar.Read(existing);
        // the moment of a rejection follows the flag the sidecar has now: set when it becomes reject, kept while it stays, gone when it leaves (docs/INBOX-RULES.md)
        var before = (current?.Marks ?? PhotoMarks.Of(media)).Normalized();
        var newMarks = (marks is null ? before : PhotoMarks.Stamped(before, marks.Normalized(), DateTime.UtcNow))
            with { Faces = faces ?? current?.Marks.Faces ?? PhotoMarks.Of(media).Faces };
        var currentDevelop = current?.Develop ?? DevelopSettings.FromJson(media.Develop);
        var newDevelop = Stored(changeDevelop is null ? currentDevelop : changeDevelop(currentDevelop));
        var unchanged = current is not null && current.Marks == newMarks && Stored(current.Develop) == newDevelop;
        if (!unchanged)
        {
            await WriteTextAsync(provider, own, XmpSidecar.Write(existing, newMarks, newDevelop, media.Width > 0 && media.Height > 0 ? (media.Width, media.Height) : null), ct);
        }

        var entry = await provider.GetAsync(own, ct) ?? (adobe is null ? null : await provider.GetAsync(adobe, ct));
        Apply(media, newMarks, newDevelop, entry, current?.Video);
    }

    /// <summary>
    /// A photo put back from the trash that is still rejected (its sidecar says so, with the moment of its rejection): the moment becomes <paramref name="now"/> in
    /// the sidecar and the record (not saved yet), so the timer of its library (<see cref="RejectedService.TrashExpiredAsync"/>) does not trash it again at its
    /// next pass – ThixPhoto does the same. A reject without a moment (Lightroom's, or of before) stays without one: the timer never takes it.
    /// </summary>
    internal static async Task RestampRejectedAsync(IStorageProvider provider, Media media, DateTime now, CancellationToken ct)
    {
        var own = XmpSidecar.SidecarOf(media.Path);
        using var hold = await HoldSidecarAsync(media.StorageId, own, ct);
        var adobe = await AdobeSidecarAsync(provider, media.Path, media.Type, ct);
        var existing = await ReadTextAsync(provider, own, ct) ?? (adobe is null ? null : await ReadTextAsync(provider, adobe, ct));
        var current = existing is null ? null : XmpSidecar.Read(existing);
        var marks = (current?.Marks ?? PhotoMarks.Of(media)).Normalized();
        if (marks.Flag != PhotoFlag.Reject || marks.RejectedAt is null)
        {
            return;
        }

        var stamped = marks with { RejectedAt = PhotoMarks.Second(now) };
        var develop = Stored(current?.Develop ?? DevelopSettings.FromJson(media.Develop));
        await WriteTextAsync(provider, own, XmpSidecar.Write(existing, stamped, develop, media.Width > 0 && media.Height > 0 ? (media.Width, media.Height) : null), ct);
        Apply(media, stamped, develop, await provider.GetAsync(own, ct), current?.Video ?? VideoEdit.FromJson(media.VideoEdit));
    }

    /// <summary>
    /// A file an import puts into its album with the fate Ablehnen (docs/INBOX-RULES.md): its sidecar (the one that came along, else Adobe's beside it, else a new
    /// one) gets the flag reject with the moment <paramref name="now"/> – kept when it was rejected before –, every other mark and the development as they are. The
    /// scan after the import reads it into the record.
    /// </summary>
    internal static async Task RejectFileAsync(IStorageProvider provider, long storageId, string path, MediaType type, DateTime now, CancellationToken ct)
    {
        var own = XmpSidecar.SidecarOf(path);
        using var hold = await HoldSidecarAsync(storageId, own, ct);
        var adobe = await AdobeSidecarAsync(provider, path, type, ct);
        var existing = await ReadTextAsync(provider, own, ct) ?? (adobe is null ? null : await ReadTextAsync(provider, adobe, ct));
        var current = existing is null ? null : XmpSidecar.Read(existing);
        var before = (current?.Marks ?? new PhotoMarks()).Normalized();
        var marks = PhotoMarks.Stamped(before, before with { Flag = PhotoFlag.Reject }, now);
        await WriteTextAsync(provider, own, XmpSidecar.Write(existing, marks, Stored(current?.Develop ?? new DevelopSettings())), ct);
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

    /// <summary>Copies marks and development into a record (with the key of its developed thumbnails and the state of the sidecar: read by the reader of now).</summary>
    internal static void Apply(Media media, PhotoMarks marks, DevelopSettings develop, StorageEntry? sidecar, VideoEdit? video = null)
    {
        marks.ApplyTo(media);
        media.Develop = develop.ToJson();
        media.VideoEdit = media.Type == MediaType.Video ? (video ?? VideoEdit.Empty).ToJson() : null;
        media.DevelopHash = KeyOf(media);
        media.SidecarSize = sidecar?.Size;
        media.SidecarModified = sidecar is null ? null : DateTime.SpecifyKind(sidecar.Modified, DateTimeKind.Utc);
        media.SidecarReader = sidecar is null ? 0 : XmpSidecar.ReaderVersion;
        media.SidecarFailures = 0;
    }

    /// <summary>Whether an older reader read the sidecar of a record (<see cref="XmpSidecar.ReaderVersion"/>: one that knew fewer properties).</summary>
    public static bool IsOutdated(Media media) => media.SidecarSize is not null && media.SidecarReader < XmpSidecar.ReaderVersion;

    /// <summary>
    /// Whether the development of a record is what its sidecar says, read by the reader of now (<c>developRead</c> of the API): not while an older reader's
    /// reading could not be read again yet (<see cref="IsOutdated"/>), nor while scans could not read the sidecar (<see cref="Media.SidecarFailures"/>, also once
    /// it counts as read). A copy of such a development, pasted onto another photo, would erase there what the reader learnt.
    /// </summary>
    public static bool IsRead(Media media) => !IsOutdated(media) && media.SidecarFailures == 0;

    /// <summary>
    /// The storages with a photo whose sidecar an older reader read (<see cref="XmpSidecar.ReaderVersion"/>: one that knew fewer properties) – their next scan
    /// reads those sidecars again (<see cref="SyncAsync"/>).
    /// </summary>
    public static Task<List<long>> OutdatedAsync(AppDbContext db, CancellationToken ct) =>
        db.Media.Where(m => m.SidecarSize != null && m.SidecarReader < XmpSidecar.ReaderVersion).Select(m => m.StorageId).Distinct().ToListAsync(ct);

    /// <summary>Whether a storage still has a photo whose sidecar an older reader read (a scan could not read it yet: a lock, an error of the file, the storage gone).</summary>
    public static Task<bool> HasOutdatedAsync(AppDbContext db, long storageId, CancellationToken ct) =>
        db.Media.AnyAsync(m => m.StorageId == storageId && m.SidecarSize != null && m.SidecarReader < XmpSidecar.ReaderVersion, ct);

    /// <summary>
    /// The part of a scan for the sidecars: every photo whose sidecar is new, changed or gone – or was read by an older reader (<see cref="XmpSidecar.ReaderVersion"/>:
    /// one that knew fewer properties) – gets the marks and the development it says. <paramref name="sidecars"/> are the <c>.xmp</c> files the scan listed, by
    /// path. A sidecar that cannot be read leaves its record as it is, to be read by the next scan (a lock of another program, a file gone since the listing, an
    /// error of the file, no permission); for one an older reader read the failure is counted (<see cref="Media.SidecarFailures"/>), and after
    /// <see cref="MaxSidecarFailures"/> scans in a row it counts as read – unconfirmed (<see cref="IsRead"/>) until a read succeeds, tried by every scan that runs
    /// anyway. When the storage itself fails (not reachable, no answer in time) the step stops and throws, so the scan fails. A record somebody changed while its
    /// sidecar was read keeps that change. <paramref name="listed"/> (the scan's media files): only the records of those – a photo MatPhoto moved since the listing
    /// keeps its sidecar beside it, and the listing has it where it was. Answers how many records changed.
    /// </summary>
    public static async Task<int> SyncAsync(AppDbContext db, IStorageProvider provider, long storageId, IReadOnlyDictionary<string, StorageEntry> sidecars, CancellationToken ct,
        IReadOnlyDictionary<string, StorageEntry>? listed = null)
    {
        var rows = await db.Media.AsNoTracking().Where(m => m.StorageId == storageId)
            .Select(m => new { m.Id, m.Path, m.SidecarSize, m.SidecarModified, m.SidecarReader, m.Revision }).ToListAsync(ct);
        var changed = 0;

        // the names of the files of each folder: a video does not read the Adobe sidecar of a photo of its name (a Live Photo)
        var folders = rows.GroupBy(r => r.Path.LastIndexOf('/') is var slash && slash >= 0 ? r.Path[..slash] : string.Empty)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Path[(r.Path.LastIndexOf('/') + 1)..]).ToList(), StringComparer.Ordinal);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (listed is not null && !listed.ContainsKey(row.Path))
            {
                continue;
            }

            var folder = row.Path.LastIndexOf('/') is var at && at >= 0 ? row.Path[..at] : string.Empty;
            var entry = sidecars.GetValueOrDefault(XmpSidecar.SidecarOf(row.Path))
                ?? (XmpSidecar.PhotoBeside(row.Path, folders.GetValueOrDefault(folder) ?? []) ? null : sidecars.GetValueOrDefault(XmpSidecar.AdobeSidecarOf(row.Path)));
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
                catch (StorageException ex) when (ex.Code is StorageError.Unreachable or StorageError.Timeout)
                {
                    throw; // the storage is gone: the scan fails (and a re-read after an update is tried again)
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or TimeoutException))
                {
                    // a lock, no permission, gone since the listing, an error of the file: read again by the next scan; an outdated record counts the failure
                    StorageErrors.Log?.LogInformation("The sidecar {Path} could not be read: {Message}", entry.Path, ex.Message);
                    if (row.SidecarSize is not null && row.SidecarReader < XmpSidecar.ReaderVersion)
                    {
                        await CountFailureAsync(db, row.Id, ct);
                    }

                    continue;
                }
            }

            if (await SaveReadingAsync(db, row.Id, row.Revision, row.SidecarReader, entry, content, ct) is { Changed: true })
            {
                changed++;
            }
        }

        return changed;
    }

    /// <summary>
    /// One photo as its sidecar says it, for an app about to work with it (ThixPhoto copies its development, opens it in the photo view): when its development is
    /// not confirmed (<see cref="IsRead"/>: an older reader read its sidecar, or scans could not read it), the sidecar is read now and the record saved at once,
    /// with the key of its developed pictures – the app never starts from an old reading, which lacks what the reader learnt (a copy of it pasted onto another
    /// photo would erase that there). Any error of that read answers the record as it is, still unconfirmed (the scan reads it later), and so does a storage known
    /// to be unreachable; a record somebody changed meanwhile is answered with that change. Null when the record is gone meanwhile. Pages of photos and the
    /// change feed never read a file: the scan reads every other sidecar.
    /// </summary>
    public static async Task<Media?> ReadIfUnreadAsync(AppDbContext db, StorageConnections connections, Storage storage, Media media, CancellationToken ct)
    {
        if (IsRead(media) || connections.StatusOf(storage.Id) is { Reachable: false })
        {
            return media;
        }

        IStorageProvider provider;
        try
        {
            provider = connections.Create(storage);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return media;
        }

        return await ReadIfUnreadAsync(db, provider, media, ct);
    }

    /// <inheritdoc cref="ReadIfUnreadAsync(AppDbContext, StorageConnections, Storage, Media, CancellationToken)"/>
    internal static async Task<Media?> ReadIfUnreadAsync(AppDbContext db, IStorageProvider provider, Media media, CancellationToken ct)
    {
        if (IsRead(media))
        {
            return media;
        }

        StorageEntry? entry;
        SidecarContent? content;
        try
        {
            entry = await provider.GetAsync(XmpSidecar.SidecarOf(media.Path), ct) is { IsFolder: false } own ? own
                : await AdobeSidecarAsync(provider, media.Path, media.Type, ct) is { } adobePath && await provider.GetAsync(adobePath, ct) is { IsFolder: false } adobe ? adobe : null;
            if (entry is null)
            {
                return media; // gone since the scan: the scan records it
            }

            content = await ReadSidecarAsync(provider, entry, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            StorageErrors.Log?.LogInformation("The sidecar of {Path} could not be read: {Message}", media.Path, ex.Message);
            return media;
        }

        return (await SaveReadingAsync(db, media.Id, media.Revision, media.SidecarReader, entry, content, ct))?.Media;
    }

    /// <summary>
    /// Saves what a sidecar says into its record (<see cref="ApplySidecar"/>), unless the record changed since it was looked at (<paramref name="revision"/>: a
    /// move, the marks of the web or an app, another read of the sidecar, <paramref name="reader"/>): that change wins, it was made from the file as it is now.
    /// The record is locked while it is compared and saved. Answers the record as it is then (null when it is gone) and whether it was written.
    /// </summary>
    private static async Task<(Media Media, bool Changed)?> SaveReadingAsync(AppDbContext db, long mediaId, long revision, int reader, StorageEntry? entry,
        SidecarContent? content, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Media" WHERE "Id" = {mediaId} FOR UPDATE""", ct);
        var media = await db.Media.IgnoreQueryFilters().FirstOrDefaultAsync(m => m.Id == mediaId, ct);
        var changed = media is not null && media.Revision == revision && media.SidecarReader == reader;
        if (changed)
        {
            ApplySidecar(media!, entry, content);
            await db.SaveChangesAsync(ct);
        }

        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return media is null ? null : (media, changed);
    }

    /// <summary>
    /// What a sidecar the scan found says; null when it is broken (no XMP) or far too large for one. A file gone since it was listed throws
    /// (<see cref="StorageError.NotFound"/>): it is not read, so it does not count as read.
    /// </summary>
    private static async Task<SidecarContent?> ReadSidecarAsync(IStorageProvider provider, StorageEntry entry, CancellationToken ct)
    {
        if (entry.Size > XmpSidecar.MaxBytes)
        {
            return null;
        }

        await using var stream = await provider.OpenReadAsync(entry.Path, 0, ct);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return XmpSidecar.Read(await reader.ReadToEndAsync(ct));
    }

    /// <summary>
    /// Copies what the sidecar of a photo says into its record (not saved yet): <paramref name="entry"/> null – the sidecar was removed, so were the marks;
    /// <paramref name="content"/> null – broken: the marks stay, it is not read again until it changes (or the reader does), the key follows the engine of now.
    /// </summary>
    internal static void ApplySidecar(Media media, StorageEntry? entry, SidecarContent? content)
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
            media.SidecarFailures = 0;
            media.DevelopHash = KeyOf(media);
        }
        else
        {
            Apply(media, content.Marks, Stored(content.Develop), entry, content.Video);
        }
    }

    /// <summary>
    /// The key of the developed pictures of a record (null: shown as it is) – of a photo its development as the engine of now draws it, of a video its turn,
    /// mirror and cover picture (<see cref="VideoEdit.KeyOf"/>). The one place every writer of <see cref="Media.DevelopHash"/> asks: the indexer, a sidecar read,
    /// a write, a restore and <see cref="RekeyAsync"/>.
    /// </summary>
    internal static string? KeyOf(Media media) => KeyOf(media.Type, media.Develop, media.ContentHash, media.VideoEdit, media.DurationMs);

    internal static string? KeyOf(MediaType type, string? develop, string contentHash, string? videoEdit, int? durationMs)
    {
        if (type != MediaType.Video)
        {
            return DevelopSettings.FromJson(develop).CacheKey(contentHash);
        }

        var settings = DevelopSettings.FromJson(develop);
        return VideoEdit.KeyOf(contentHash, settings.Rotation, settings.FlipHorizontal, VideoEdit.FromJson(videoEdit), durationMs ?? 0);
    }

    /// <summary>
    /// The Adobe sidecar (<c>IMG_0001.xmp</c>) a file may read when it has none of its own – none for a video with a photo of the same name beside it: in a Live
    /// Photo <c>IMG_0001.HEIC</c> + <c>IMG_0001.MOV</c> it belongs to the photo (the folder is listed only for a video).
    /// </summary>
    internal static async Task<string?> AdobeSidecarAsync(IStorageProvider provider, string path, MediaType type, CancellationToken ct)
    {
        var adobe = XmpSidecar.AdobeSidecarOf(path);
        if (type != MediaType.Video)
        {
            return adobe;
        }

        var slash = path.LastIndexOf('/');
        var entries = await provider.ListAsync(slash < 0 ? string.Empty : path[..slash], ct);
        return XmpSidecar.PhotoBeside(path, entries.Where(e => !e.IsFolder).Select(e => e.Name)) ? null : adobe;
    }

    /// <summary>
    /// A scan could not read the sidecar of a record an older reader read (a lock of another program, an error of the file, no permission, gone since the
    /// listing): the failure is counted (<see cref="Media.SidecarFailures"/>). After <see cref="MaxSidecarFailures"/> in a row the record counts as read by the
    /// reader of now, so it does not make every start scan its library, nor the re-read after an update try it for ever (<see cref="OutdatedAsync"/>); it keeps
    /// its marks and development, unconfirmed (<see cref="IsRead"/>) until a read succeeds. Without the time of its sidecar every scan that runs anyway tries it
    /// again, and so does one photo asked for by an app (<see cref="ReadIfUnreadAsync(AppDbContext, StorageConnections, Storage, Media, CancellationToken)"/>).
    /// Each statement looks at the record as it is then: one read meanwhile is not counted.
    /// </summary>
    private static async Task CountFailureAsync(AppDbContext db, long mediaId, CancellationToken ct)
    {
        var outdated = db.Media.IgnoreQueryFilters().Where(m => m.Id == mediaId && m.SidecarSize != null && m.SidecarReader < XmpSidecar.ReaderVersion);
        await outdated.ExecuteUpdateAsync(u => u.SetProperty(m => m.SidecarFailures, m => m.SidecarFailures + 1), ct);
        await outdated.Where(m => m.SidecarFailures >= MaxSidecarFailures)
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.SidecarReader, XmpSidecar.ReaderVersion).SetProperty(m => m.SidecarModified, (DateTime?)null), ct);
    }

    /// <summary>
    /// Makes the key of the developed pictures of every photo again from the development its record has, as the engine of now draws it
    /// (<see cref="DevelopSettings.CacheKey"/>), once for each <see cref="DevelopSettings.KeyRevision"/> (kept in <see cref="SystemSetting.DevelopKeys"/>): at the
    /// start, before the scanner and the endpoints run. Every record gets it – also one in the trash, one whose sidecar is not read again yet or cannot be read –,
    /// so no picture of the engine of before is shown; the sidecars read again only bring what an older reader did not know. Answers how many keys changed.
    /// </summary>
    public static async Task<int> RekeyAsync(AppDbContext db, CancellationToken ct = default)
    {
        var settings = await SettingsStore.LoadAsync(db, ct);
        if (settings.DevelopKeys == DevelopSettings.KeyRevision)
        {
            return 0;
        }

        var changed = 0;
        long after = 0;
        while (true)
        {
            var rows = await db.Media.IgnoreQueryFilters().AsNoTracking()
                .Where(m => m.Id > after && (m.Develop != null || m.DevelopHash != null || m.VideoEdit != null)).OrderBy(m => m.Id).Take(1000)
                .Select(m => new { m.Id, m.Type, m.Develop, m.ContentHash, m.DevelopHash, m.VideoEdit, m.DurationMs }).ToListAsync(ct);
            if (rows.Count == 0)
            {
                break;
            }

            after = rows[^1].Id;
            foreach (var row in rows)
            {
                var key = KeyOf(row.Type, row.Develop, row.ContentHash, row.VideoEdit, row.DurationMs);
                if (key != row.DevelopHash)
                {
                    changed += await db.Media.IgnoreQueryFilters().Where(m => m.Id == row.Id).ExecuteUpdateAsync(u => u.SetProperty(m => m.DevelopHash, key), ct);
                }
            }
        }

        settings.DevelopKeys = DevelopSettings.KeyRevision;
        await db.SaveChangesAsync(ct);
        return changed;
    }

    /// <summary>
    /// The sidecar goes with a file that moves (into another album, into the trash and back): its own one is moved; one of Lightroom (<c>IMG_0001.xmp</c>, perhaps of a
    /// RAW and its JPEG both) stays and is copied as the own sidecar of the moved file.
    /// </summary>
    public static async Task<bool> MoveSidecarAsync(IStorageProvider provider, string from, string to, CancellationToken ct, MediaType type = MediaType.Photo)
    {
        try
        {
            var own = XmpSidecar.SidecarOf(from);
            if (await provider.GetAsync(own, ct) is { IsFolder: false })
            {
                await provider.MoveAsync(own, XmpSidecar.SidecarOf(to), overwrite: true, ct);
                return true;
            }

            if (await AdobeSidecarAsync(provider, from, type, ct) is { } adobePath && await ReadTextAsync(provider, adobePath, ct) is { } adobe)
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
