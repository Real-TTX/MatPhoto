using MatPhoto.Data;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Faces;

/// <summary>
/// Looks for the faces of the photos in the background, while the recognition is switched on (<see cref="LibraryOptions.FacesEnabled"/>) and its models are there:
/// the newest photos first, a few at a time, from their previews in the cache (the NAS does not read the originals again). Then it groups the new faces into people
/// (<see cref="FaceGrouping"/>) – after every few hundred photos and whenever there is nothing more to look at. A photo whose file changed is looked at again; a face
/// found where one was keeps its person. A new grouping (<see cref="FaceGrouping.Revision"/>) groups the people nobody decided about anew once.
/// Always – also while the recognition is off – it brings the faces in line with the face regions of the sidecars and writes the names changed in MatPhoto into
/// them (<see cref="PeopleSidecars"/>).
/// </summary>
public sealed class FaceWorker(IServiceScopeFactory scopes, FaceEngine engine, ThumbnailCache cache, LibrarySettings settings, StorageConnections connections,
    ILogger<FaceWorker> log) : BackgroundService
{
    private const int Batch = 16;

    /// <summary>The faces are grouped after this many photos (and when nothing is left).</summary>
    private const int GroupEvery = 300;

    private readonly SemaphoreSlim _wake = new(0);

    /// <summary>Looks at once (a scan found new photos, the administration switched it on).</summary>
    public void Wake()
    {
        if (_wake.CurrentCount == 0)
        {
            _wake.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
            if (!engine.IsAvailable)
            {
                log.LogInformation("The face recognition is not available: its models are not in {Folder}.", engine.Folder);
            }

            var sinceGrouping = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                var looked = 0;
                try
                {
                    looked += await SyncSidecarsAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning(ex, "The names of the sidecars could not be brought in line for a moment.");
                }

                if (settings.Current.FacesEnabled && engine.IsAvailable)
                {
                    try
                    {
                        var photos = await LookAsync(stoppingToken);
                        looked += photos;
                        sinceGrouping += photos;
                        if (photos == 0 && await OutdatedAsync(stoppingToken))
                        {
                            // a new grouping: once every photo was looked at again (FaceQuality), the people nobody decided about are grouped anew
                            await GroupAsync(stoppingToken, anew: true);
                            sinceGrouping = 0;
                        }
                        else if ((photos == 0 && sinceGrouping > 0) || sinceGrouping >= GroupEvery || (photos == 0 && await UngroupedAsync(stoppingToken)))
                        {
                            await GroupAsync(stoppingToken);
                            sinceGrouping = 0;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log.LogWarning(ex, "The face recognition failed for a moment.");
                    }
                }

                if (looked == 0)
                {
                    await _wake.WaitAsync(TimeSpan.FromMinutes(1), stoppingToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the app stops
        }
    }

    /// <summary>Writes the names changed in MatPhoto into the sidecars, then brings the faces in line with sidecars that changed; answers how many photos.</summary>
    internal async Task<int> SyncSidecarsAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await PeopleSidecars.WriteAsync(db, connections, log, ct) + await PeopleSidecars.ApplyAsync(db, ct);
    }

    /// <summary>Looks for the faces of a few photos; answers how many photos it looked at.</summary>
    internal async Task<int> LookAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var photos = await PeopleService.Eligible(db).Where(m => m.FaceState == FaceState.Pending)
            .OrderByDescending(m => m.SortDate).Take(Batch).Select(m => new { m.Id, m.ContentHash }).ToListAsync(ct);
        foreach (var photo in photos)
        {
            var state = FaceState.Done;
            var found = new List<FoundFace>();
            try
            {
                var preview = await cache.ReadAsync(photo.ContentHash, ThumbKind.Preview, ct);
                if (preview is null)
                {
                    state = FaceState.Failed;
                }
                else
                {
                    found.AddRange(await Task.Run(() => engine.Analyze(preview), ct));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogDebug(ex, "The faces of photo {Id} could not be looked for.", photo.Id);
                state = FaceState.Failed;
            }

            // a face found where one was (the photo looked at again: the same file, a new reader) keeps its person and what a person decided; the faces of an
            // earlier version of the file go, the new ones come
            var before = await db.Faces.Where(f => f.MediaId == photo.Id).ToListAsync(ct);
            var kept = new HashSet<Face>();
            foreach (var f in found.OrderByDescending(f => f.Score))
            {
                var same = before.Where(b => !kept.Contains(b)).MaxBy(b => Overlap(b, f));
                if (same is not null && Overlap(same, f) >= 0.5f)
                {
                    kept.Add(same);
                    (same.X, same.Y, same.Width, same.Height, same.Score, same.Embedding, same.AlignError) = (f.X, f.Y, f.Width, f.Height, f.Score, f.Embedding, f.AlignError);
                }
                else
                {
                    db.Faces.Add(new Face
                    {
                        MediaId = photo.Id, X = f.X, Y = f.Y, Width = f.Width, Height = f.Height, Score = f.Score, Embedding = f.Embedding, AlignError = f.AlignError,
                    });
                }
            }

            db.Faces.RemoveRange(before.Where(b => !kept.Contains(b)));
            // the regions of the sidecar come onto the new faces again (PeopleSidecars.ApplyAsync)
            await db.Media.Where(m => m.Id == photo.Id).ExecuteUpdateAsync(u => u.SetProperty(m => m.FaceState, state).SetProperty(m => m.FaceRegionsApplied, (string?)null), ct);
            await db.SaveChangesAsync(ct);
        }

        return photos.Count;
    }

    private async Task<bool> UngroupedAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Faces.AnyAsync(f => !f.Clustered && !f.IsIgnored, ct);
    }

    /// <summary>The people were grouped by an older grouping (<see cref="FaceGrouping.Revision"/>): group the undecided ones anew.</summary>
    internal async Task<bool> OutdatedAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.SystemSettings.AsNoTracking().Select(s => s.FaceGrouping).FirstOrDefaultAsync(ct) < FaceGrouping.Revision;
    }

    /// <summary>
    /// Groups the faces into people (<see cref="FaceGrouping"/>): faces far from their person leave it, faces without one join the person most alike, new people
    /// without a name, people alike joined. With <paramref name="anew"/> (once per <see cref="FaceGrouping.Revision"/>) the people nobody decided about – without a
    /// name, not hidden, no face put there by a person – are grouped anew from their faces; a new person made mostly of the faces of one of them keeps its number
    /// (its address, "not this person"), the others go.
    /// </summary>
    internal async Task GroupAsync(CancellationToken ct, bool anew = false)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pending = await db.Faces.Where(f => !f.Clustered && !f.IsIgnored).Select(f => f.Id).ToListAsync(ct);
        if (pending.Count == 0 && !anew)
        {
            return;
        }

        var faces = await db.Faces.AsNoTracking().Where(f => f.Media!.UpdateState != SoftEntity.Deleted)
            .Select(f => new { f.Id, f.MediaId, f.PersonId, f.Embedding, f.IsConfirmed, f.IsIgnored, f.Score, f.AlignError, f.Width, f.Height }).ToListAsync(ct);
        var people = await db.People.AsNoTracking().Where(p => p.UpdateState != SoftEntity.Deleted)
            .Select(p => new { p.Id, p.Name, p.IsHidden, p.CoverFaceId, Decided = db.Faces.Any(f => f.PersonId == p.Id && f.IsConfirmed) }).ToListAsync(ct);
        var loose = anew ? people.Where(p => p.Name is null && !p.IsHidden && !p.Decided).Select(p => p.Id).ToHashSet() : [];
        var rejected = (await db.FaceRejections.AsNoTracking().Select(r => new { r.FaceId, r.PersonId }).ToListAsync(ct)).Select(r => (r.FaceId, r.PersonId)).ToHashSet();
        var started = DateTime.UtcNow;
        var grouping = await Task.Run(() => FaceGrouping.Group(
            faces.Select(f => new GroupFace(f.Id, f.PersonId is { } p && loose.Contains(p) ? null : f.PersonId, f.Embedding, f.IsConfirmed, f.IsIgnored, f.Score, f.AlignError)).ToList(),
            people.Where(p => !loose.Contains(p.Id)).Select(p => new GroupPerson(p.Id, p.Name is not null, p.IsHidden)).ToList(),
            rejected.Where(r => !loose.Contains(r.PersonId)).ToHashSet()), ct);

        // a new person made mostly of the faces of a person grouped anew keeps that person's number
        var before = faces.ToDictionary(f => f.Id, f => f.PersonId);
        var reused = new Dictionary<long, long>();
        foreach (var (made, old) in grouping.Assigned.Where(a => a.Value < 0)
                     .Select(a => (Created: a.Value, Old: before[a.Key]))
                     .Where(x => x.Old is { } o && loose.Contains(o)).GroupBy(x => x).OrderByDescending(g => g.Count()).Select(g => (g.Key.Created, g.Key.Old!.Value)))
        {
            if (!reused.ContainsKey(made) && !reused.ContainsValue(old))
            {
                reused[made] = old;
            }
        }

        var quality = faces.ToDictionary(f => f.Id, f => f.Score * f.Width * f.Height * ((f.AlignError ?? 0) <= FaceGrouping.ClearAlignError ? 1f : 0.2f));
        var created = new Dictionary<long, Person>();
        foreach (var group in grouping.Assigned.Where(a => a.Value < 0 && !reused.ContainsKey(a.Value)).GroupBy(a => a.Value))
        {
            var person = new Person { CoverFaceId = group.MaxBy(a => quality.GetValueOrDefault(a.Key)).Key };
            db.People.Add(person);
            created[group.Key] = person;
        }

        await db.SaveChangesAsync(ct);
        long PersonOf(long label) => label > 0 ? label : reused.TryGetValue(label, out var old) ? old : created[label].Id;

        // where every face ends: changed ones only
        var after = new Dictionary<long, long?>();
        foreach (var f in faces.Where(f => !f.IsIgnored))
        {
            long? person = grouping.Assigned.TryGetValue(f.Id, out var label) ? PersonOf(label)
                : grouping.Released.Contains(f.Id) || (f.PersonId is { } p && loose.Contains(p)) ? null : f.PersonId;
            if (person != f.PersonId)
            {
                after[f.Id] = person;
            }
        }

        foreach (var group in after.GroupBy(a => a.Value))
        {
            var ids = group.Select(a => a.Key).ToList();
            await db.Faces.Where(f => ids.Contains(f.Id)).ExecuteUpdateAsync(u => u.SetProperty(f => f.PersonId, group.Key), ct);
        }

        // people joined into another: "not this person" goes along; the people grouped anew that kept no face go with theirs
        foreach (var (from, to) in grouping.Merged)
        {
            await db.FaceRejections.Where(r => r.PersonId == from && !db.FaceRejections.Any(o => o.FaceId == r.FaceId && o.PersonId == to)).ExecuteUpdateAsync(u => u.SetProperty(r => r.PersonId, to), ct);
        }

        var gone = grouping.Merged.Keys.Concat(loose.Where(l => !reused.ContainsValue(l))).ToList();
        await db.FaceRejections.Where(r => gone.Contains(r.PersonId)).ExecuteDeleteAsync(ct);

        // every person whose faces changed: gone without a face, else a cover of its own faces
        var touched = after.Values.Where(v => v is not null).Select(v => v!.Value).Concat(after.Keys.Select(k => before[k]).Where(v => v is not null).Select(v => v!.Value))
            .Concat(gone).Concat(reused.Values).ToHashSet();
        var facesOf = faces.Where(f => !f.IsIgnored).Select(f => (f.Id, Person: after.TryGetValue(f.Id, out var a) ? a : f.PersonId)).Where(x => x.Person is not null)
            .GroupBy(x => x.Person!.Value).ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToList());
        foreach (var person in await db.People.Where(p => touched.Contains(p.Id) && p.UpdateState != SoftEntity.Deleted).ToListAsync(ct))
        {
            if (!facesOf.TryGetValue(person.Id, out var own))
            {
                person.UpdateState = SoftEntity.Deleted;
            }
            else if (person.CoverFaceId is not { } cover || !own.Contains(cover))
            {
                person.CoverFaceId = own.MaxBy(f => quality.GetValueOrDefault(f));
                person.UpdateState = SoftEntity.Updated;
            }
        }

        await db.SaveChangesAsync(ct);
        await db.Faces.Where(f => !f.Clustered).ExecuteUpdateAsync(u => u.SetProperty(f => f.Clustered, true), ct);
        if (anew)
        {
            var setting = await SettingsStore.LoadAsync(db, ct);
            setting.FaceGrouping = FaceGrouping.Revision;
            await db.SaveChangesAsync(ct);
        }

        // a face that came to or left a named person: its sidecar says so
        var named = people.Where(p => p.Name is not null).Select(p => p.Id).ToHashSet();
        var marked = faces.Where(f => after.TryGetValue(f.Id, out var a) && ((a is { } x && named.Contains(x)) || (f.PersonId is { } y && named.Contains(y))))
            .Select(f => f.MediaId).Distinct().ToList();
        await PeopleSidecars.MarkAsync(db, marked, ct);
        log.LogInformation("Faces grouped{Anew}: {Pending} new faces, {Changed} changed, {Released} left their person, {Created} new people, {Merged} joined ({Ms} ms).",
            anew ? " anew" : string.Empty, pending.Count, after.Count, grouping.Released.Count, created.Count + reused.Count, grouping.Merged.Count,
            (int)(DateTime.UtcNow - started).TotalMilliseconds);
    }

    /// <summary>How much two boxes overlap (intersection over union; relative boxes).</summary>
    private static float Overlap(Face a, FoundFace b)
    {
        var w = Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X);
        var h = Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y);
        if (w <= 0 || h <= 0)
        {
            return 0;
        }

        var inter = w * h;
        return inter / (a.Width * a.Height + b.Width * b.Height - inter);
    }
}
