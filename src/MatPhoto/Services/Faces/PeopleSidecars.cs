using MatPhoto.Data;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Faces;

/// <summary>
/// The people in the sidecars – what MatPhoto and ThixPhoto share (ThixPhoto's FORMAT.md, "Gesichter"): a named face is an MWG face region in the XMP sidecar
/// (<see cref="FaceRegion"/>, <see cref="PhotoMarks.Faces"/>), so a library on a NAS that ThixPhoto opens too, Lightroom and digiKam see the same names.
/// <list type="bullet">
/// <item><see cref="ApplyAsync"/>: the regions a scan read (<see cref="Media.FaceRegions"/>) come onto the faces – a region on the face found there (overlapping by
/// <see cref="SameFace"/>), else a face of its own without features; its name is its person (made when nobody has it), confirmed; its <c>NotNames</c> are
/// rejections. A region that left the file takes its name from its face.</item>
/// <item><see cref="WriteAsync"/>: the photos whose names changed in MatPhoto (<see cref="Media.FaceRegionsWanted"/>, set by <see cref="PeopleService"/> and the
/// grouping) get the regions of their named faces and of the names their faces are not written into their sidecars – by the server, like the scan reads them.</item>
/// </list>
/// The features of the faces and the people without a name stay in the database. Both run in <see cref="FaceWorker"/>, also while the recognition is off.
/// </summary>
public static class PeopleSidecars
{
    /// <summary>How much a region of the sidecar and a face found must overlap to be the same face (the same as ThixPhoto).</summary>
    public const double SameFace = 0.3;

    private const int Batch = 200;

    /// <summary>The photos whose names changed: their sidecars are written in the background.</summary>
    public static Task MarkAsync(AppDbContext db, IReadOnlyCollection<long> mediaIds, CancellationToken ct) => mediaIds.Count == 0
        ? Task.CompletedTask
        : db.Media.IgnoreQueryFilters().Where(m => mediaIds.Contains(m.Id)).ExecuteUpdateAsync(u => u.SetProperty(m => m.FaceRegionsWanted, true), ct);

    /// <summary>The photos the faces are on.</summary>
    public static async Task<List<long>> MediaOfFacesAsync(AppDbContext db, IReadOnlyCollection<long> faceIds, CancellationToken ct) =>
        await db.Faces.Where(f => faceIds.Contains(f.Id)).Select(f => f.MediaId).Distinct().ToListAsync(ct);

    /// <summary>The photos a person is on.</summary>
    public static async Task<List<long>> MediaOfPersonAsync(AppDbContext db, long personId, CancellationToken ct) =>
        await db.Faces.Where(f => f.PersonId == personId).Select(f => f.MediaId).Distinct().ToListAsync(ct);

    /// <summary>Brings the faces in line with the regions of the sidecars that changed; answers how many photos.</summary>
    public static async Task<int> ApplyAsync(AppDbContext db, CancellationToken ct = default)
    {
        var media = await db.Media.Where(m => m.FaceRegions != m.FaceRegionsApplied && !m.FaceRegionsWanted).OrderBy(m => m.Id).Take(Batch).ToListAsync(ct);
        foreach (var m in media)
        {
            await ApplyOneAsync(db, m, ct);
        }

        return media.Count;
    }

    private static async Task ApplyOneAsync(AppDbContext db, Media media, CancellationToken ct)
    {
        var regions = FaceRegion.Parse(media.FaceRegions);
        var before = FaceRegion.Parse(media.FaceRegionsApplied);
        var faces = await db.Faces.Include(f => f.Person).Where(f => f.MediaId == media.Id).ToListAsync(ct);
        var taken = new HashSet<Face>();
        var left = new HashSet<long>();
        foreach (var region in regions)
        {
            var match = faces.Where(f => !taken.Contains(f))
                .Select(f => (Face: f, Overlap: FaceRegion.Overlap(f.X, f.Y, f.Width, f.Height, region.X, region.Y, region.Width, region.Height)))
                .Where(item => item.Overlap >= SameFace).OrderByDescending(item => item.Overlap).Select(item => item.Face).FirstOrDefault();
            var person = region.Name.Length > 0 ? await PersonOfNameAsync(db, region.Name, create: true, ct) : null;
            if (match is null)
            {
                match = new Face { MediaId = media.Id, Embedding = [], Clustered = true };
                db.Faces.Add(match);
                faces.Add(match);
            }
            else if (match.PersonId is { } from && person is not null && from != person.Id)
            {
                left.Add(from);
            }

            match.X = (float)region.X;
            match.Y = (float)region.Y;
            match.Width = (float)region.Width;
            match.Height = (float)region.Height;
            match.Clustered = true;
            if (person is not null)
            {
                match.Person = person;
                match.IsConfirmed = true;
                match.IsIgnored = false;
            }
            else if (match.Person?.Name is not null)
            {
                // a region without a name: never a named person, an unnamed one of the grouping may stay
                left.Add(match.Person.Id);
                match.Person = null;
                match.PersonId = null;
                match.IsConfirmed = false;
            }

            taken.Add(match);
            await db.SaveChangesAsync(ct);
            foreach (var name in region.NotNames)
            {
                if (await PersonOfNameAsync(db, name, create: false, ct) is { } not
                    && !await db.FaceRejections.AnyAsync(r => r.FaceId == match.Id && r.PersonId == not.Id, ct))
                {
                    db.FaceRejections.Add(new FaceRejection { FaceId = match.Id, PersonId = not.Id });
                }
            }
        }

        // a region that left the file (another app took the name away): its face keeps its features but loses the name; a face only the file knew goes
        foreach (var face in faces.Where(f => !taken.Contains(f) && before.Any(r => FaceRegion.Overlap(f.X, f.Y, f.Width, f.Height, r.X, r.Y, r.Width, r.Height) >= SameFace)))
        {
            if (face.PersonId is { } from)
            {
                left.Add(from);
            }

            if (face.Embedding.Length == 0)
            {
                db.Faces.Remove(face);
            }
            else if (face.Person?.Name is not null)
            {
                face.PersonId = null;
                face.Person = null;
                face.IsConfirmed = false;
            }
        }

        media.FaceRegionsApplied = media.FaceRegions;
        await db.SaveChangesAsync(ct);
        await TidyAsync(db, left, ct);
    }

    /// <summary>Writes the regions of the photos whose names changed into their sidecars; answers how many photos were looked at.</summary>
    public static async Task<int> WriteAsync(AppDbContext db, StorageConnections connections, ILogger log, CancellationToken ct = default)
    {
        var media = await db.Media.Include(m => m.Storage).Where(m => m.FaceRegionsWanted).OrderBy(m => m.Id).Take(Batch).ToListAsync(ct);
        foreach (var group in media.GroupBy(m => m.StorageId))
        {
            var storage = group.First().Storage;
            var provider = storage is { IsReadOnly: false } ? connections.Create(storage) : null;
            foreach (var m in group)
            {
                var wanted = await WantedAsync(db, m.Id, ct);
                if (provider is not null && !wanted.SequenceEqual(PhotoMarks.Of(m).Faces))
                {
                    try
                    {
                        await MarkService.WriteFacesAsync(provider, m, wanted, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // the storage refused (no write access, the file is gone): the names stay in the database
                        log.LogWarning("The face regions of {Path} could not be written: {Message}", m.Path, StorageErrors.Message(ex));
                    }
                }

                // what the sidecar says now is what the faces say: nothing to apply
                m.FaceRegionsApplied = m.FaceRegions;
                m.FaceRegionsWanted = false;
            }
        }

        await db.SaveChangesAsync(ct);
        return media.Count;
    }

    /// <summary>
    /// The face regions a photo's sidecar should have: every face of a named person, and every face a named person was rejected for (with those names), left to
    /// right.
    /// </summary>
    public static async Task<IReadOnlyList<FaceRegion>> WantedAsync(AppDbContext db, long mediaId, CancellationToken ct)
    {
        var faces = await db.Faces.AsNoTracking().Where(f => f.MediaId == mediaId && !f.IsIgnored).OrderBy(f => f.X)
            .Select(f => new { f.Id, f.X, f.Y, f.Width, f.Height, Name = f.Person == null ? null : f.Person.Name }).ToListAsync(ct);
        var ids = faces.Select(f => f.Id).ToList();
        var rejected = await (from r in db.FaceRejections.AsNoTracking()
                              join p in db.People.AsNoTracking() on r.PersonId equals p.Id
                              where ids.Contains(r.FaceId) && p.Name != null
                              select new { r.FaceId, p.Name }).ToListAsync(ct);
        var regions = new List<FaceRegion>();
        foreach (var face in faces)
        {
            var name = face.Name ?? string.Empty;
            var not = rejected.Where(r => r.FaceId == face.Id && !r.Name!.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(r => r.Name!)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
            if (name.Length == 0 && not.Count == 0)
            {
                continue;
            }

            regions.Add(new FaceRegion
            {
                X = Math.Round(face.X, 4), Y = Math.Round(face.Y, 4), Width = Math.Round(face.Width, 4), Height = Math.Round(face.Height, 4), Name = name, NotNames = not,
            });
        }

        return regions;
    }

    private static async Task<Person?> PersonOfNameAsync(AppDbContext db, string name, bool create, CancellationToken ct)
    {
        var lower = name.ToLower();
        var person = db.People.Local.FirstOrDefault(p => p.UpdateState != SoftEntity.Deleted && p.Name is not null && p.Name.ToLower() == lower)
            ?? await db.People.FirstOrDefaultAsync(p => p.Name != null && p.Name.ToLower() == lower, ct);
        if (person is null && create)
        {
            person = db.People.Add(new Person { Name = PeopleService.Clean(name) ?? name }).Entity;
            await db.SaveChangesAsync(ct);
        }

        return person;
    }

    /// <summary>The people faces left: gone when no face is left.</summary>
    private static async Task TidyAsync(AppDbContext db, IReadOnlyCollection<long> people, CancellationToken ct)
    {
        foreach (var person in await db.People.Where(p => people.Contains(p.Id)).ToListAsync(ct))
        {
            if (!await db.Faces.AnyAsync(f => f.PersonId == person.Id && !f.IsIgnored, ct))
            {
                person.UpdateState = SoftEntity.Deleted;
            }
        }

        await db.SaveChangesAsync(ct);
    }
}
