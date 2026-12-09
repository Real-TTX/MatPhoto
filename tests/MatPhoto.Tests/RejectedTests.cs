using ImageMagick;
using MatPhoto.Data;
using MatPhoto.Services.Faces;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MatPhoto.Tests;

/// <summary>
/// The rejected photos (docs/INBOX-RULES.md, step 1) with a real PostgreSQL and a folder of photos: the moment of a rejection in the sidecar and the record, what
/// leaves the memories (timeline, favourites, Explore, people, search, covers, links) and what keeps them (albums, lists, a filter by the flag), the view
/// Abgelehnt with "Alle in den Papierkorb", and the timer of a library.
/// </summary>
public sealed class RejectedTests : IAsyncLifetime
{
    private const string Summer = "2024/2024.07.14 Sommer am See";
    private const string Harz = "2025/2025.05.03 Wanderung im Harz";

    private TestDatabase? _database;
    private WebApplicationFactory<Program>? _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matphoto-tests", "rejected-" + Guid.NewGuid().ToString("N")[..12]);
    private Storage _storage = null!;
    private User _anna = null!;
    private User _ben = null!;

    private string Photos => Path.Combine(_root, "photos");

    public async Task InitializeAsync()
    {
        if (TestDatabase.Admin is null)
        {
            return;
        }

        _database = await TestDatabase.CreateAsync();
        Picture(Path.Combine(Photos, Summer, "IMG_2041.JPG"), "#ff8040-#2040a0", new DateTime(2024, 7, 14, 10, 12, 5));
        Picture(Path.Combine(Photos, Summer, "IMG_2047.JPG"), "#20a040-#a02080", new DateTime(2024, 7, 14, 12, 40, 31));
        Picture(Path.Combine(Photos, Summer, "IMG_2050.JPG"), "#a0a020-#2020a0", new DateTime(2024, 7, 14, 15, 2, 0));
        Picture(Path.Combine(Photos, Harz, "P1050101.JPG"), "#4060ff-#ffe020", new DateTime(2025, 5, 3, 9, 1, 0));

        var db = _database.Db;
        _anna = await _database.AddUserAsync("Anna");
        _ben = await _database.AddUserAsync("Ben");
        _storage = new Storage { Name = "Familie", Kind = StorageKind.Local, RootPath = Photos, ForEveryone = false, IsLibrary = true };
        db.Storages.Add(_storage);
        await db.SaveChangesAsync();
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = _storage.Id, UserId = _anna.Id, Role = AccessRole.Editor });
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = _storage.Id, UserId = _ben.Id, Role = AccessRole.Viewer });
        await db.SaveChangesAsync();

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.UseEnvironment("Development");
            web.UseSetting("ConnectionStrings:Default", db.Database.GetConnectionString());
            web.UseSetting("DataDirectory", Path.Combine(_root, "data"));
            web.UseSetting("StorageRoot", _root);
            web.UseSetting("Logging:LogLevel:Default", "Warning");
            web.UseSetting("MAT_PUBLIC_URL", "https://photos.example.com/");
            web.ConfigureTestServices(services => services.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>());
        });
        await ScanAsync();
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        if (_database is not null)
        {
            await _database.DisposeAsync();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static void Picture(string file, string colours, DateTime taken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var image = new MagickImage($"plasma:{colours}", 320, 240);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.DateTimeOriginal, taken.ToString("yyyy:MM:dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        exif.SetValue(ExifTag.Make, "Canon");
        exif.SetValue(ExifTag.Model, "Canon EOS R6");
        image.SetProfile(exif);
        image.Write(file);
    }

    private async Task ScanAsync()
    {
        var progress = await _factory!.Services.GetRequiredService<LibraryScanner>().ScanAsync(_storage.Id, CancellationToken.None);
        Assert.Equal("done", progress.Phase);
    }

    private async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        using var scope = _factory!.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private StorageConnections Connections => _factory!.Services.GetRequiredService<StorageConnections>();

    private async Task<Dictionary<string, long>> PhotoIdsAsync() =>
        await WithDbAsync(db => db.Media.Where(m => m.StorageId == _storage.Id).ToDictionaryAsync(m => m.FileName, m => m.Id));

    /// <summary>Sets the flag of a photo as the web does (Anna, an Editor) and answers the record.</summary>
    private async Task<Media> FlagAsync(long id, PhotoFlag flag, int rating = 0)
    {
        var change = await WithDbAsync(db => MarkService.SetAsync(db, Connections, _anna.Id, id, null, new PhotoMarks { Flag = flag, Rating = rating }, null));
        Assert.True(change.Ok, change.Message);
        return change.Value!;
    }

    private Task<int> CountAsync(long userId, MediaScope scope, MarkFilter? filter = null, RejectedPhotos rejected = RejectedPhotos.ByScope) =>
        WithDbAsync(async db => (await LibraryService.BucketsAsync(db, userId, scope, default, filter, rejected))?.Sum(b => b.Count) ?? -1);

    [DbFact]
    public async Task A_rejection_writes_its_moment_into_the_sidecar_keeps_it_and_takes_it_away_with_the_flag()
    {
        var photos = await PhotoIdsAsync();
        var sidecar = Path.Combine(Photos, Summer, "IMG_2041.JPG.xmp");
        var before = DateTime.UtcNow.AddSeconds(-2);
        var rejected = await FlagAsync(photos["IMG_2041.JPG"], PhotoFlag.Reject);
        Assert.Equal(PhotoFlag.Reject, rejected.Flag);
        var at = Assert.IsType<DateTime>(rejected.RejectedAt);
        Assert.InRange(at, before, DateTime.UtcNow.AddSeconds(2));
        Assert.Contains($"thixphoto:RejectedAt=\"{PhotoMarks.RejectedText(at)}\"", await File.ReadAllTextAsync(sidecar), StringComparison.Ordinal);

        // a star while it stays rejected keeps the moment; the scan reads it back from the file
        await Task.Delay(1100);
        Assert.Equal(at, (await FlagAsync(photos["IMG_2041.JPG"], PhotoFlag.Reject, rating: 2)).RejectedAt);
        await WithDbAsync(db => db.Media.Where(m => m.Id == photos["IMG_2041.JPG"]).ExecuteUpdateAsync(u => u.SetProperty(m => m.RejectedAt, (DateTime?)null)
            .SetProperty(m => m.SidecarReader, 0)));
        await ScanAsync();
        Assert.Equal(at, await WithDbAsync(db => db.Media.Where(m => m.Id == photos["IMG_2041.JPG"]).Select(m => m.RejectedAt).SingleAsync()));

        // out of reject: gone from the record and from the file
        var back = await FlagAsync(photos["IMG_2041.JPG"], PhotoFlag.None);
        Assert.Null(back.RejectedAt);
        Assert.DoesNotContain("RejectedAt", await File.ReadAllTextAsync(sidecar), StringComparison.Ordinal);

        // a selection rejected at once (the grid's X) gets it too
        var (changed, _, _) = await WithDbAsync(db => MarkService.ChangeManyAsync(db, Connections, _anna.Id, [photos["IMG_2047.JPG"]], m => m with { Flag = PhotoFlag.Reject }));
        Assert.Equal(1, changed);
        Assert.NotNull(await WithDbAsync(db => db.Media.Where(m => m.Id == photos["IMG_2047.JPG"]).Select(m => m.RejectedAt).SingleAsync()));
    }

    [DbFact]
    public async Task A_rejected_photo_leaves_the_memories_and_stays_in_its_album_and_its_lists()
    {
        var photos = await PhotoIdsAsync();
        var thrown = photos["IMG_2047.JPG"];
        var album = await WithDbAsync(db => db.Media.Where(m => m.Id == thrown).Select(m => m.AlbumId).SingleAsync());
        await WithDbAsync(db => LibraryService.SetFavoriteAsync(db, _anna.Id, [thrown, photos["P1050101.JPG"]], true));
        await WithDbAsync(db => db.Albums.Where(a => a.Id == album).ExecuteUpdateAsync(u => u.SetProperty(a => a.CoverMediaId, thrown)));
        var (list, _) = await WithDbAsync(db => CollectionService.SaveAsync(db, _anna.Id, null, new CollectionInput("Projekt", null, null, false, null)));
        await WithDbAsync(db => CollectionService.AddAsync(db, _anna.Id, list!.Value, [thrown, photos["IMG_2041.JPG"]]));
        await WithDbAsync(db => db.Collections.Where(c => c.Id == list).ExecuteUpdateAsync(u => u.SetProperty(c => c.CoverMediaId, thrown)));
        var person = await WithDbAsync(async db =>
        {
            var lena = new Person { Name = "Lena" };
            db.People.Add(lena);
            await db.SaveChangesAsync();
            foreach (var id in new[] { thrown, photos["IMG_2041.JPG"] })
            {
                db.Faces.Add(new Face { MediaId = id, PersonId = lena.Id, X = 0.1f, Y = 0.1f, Width = 0.2f, Height = 0.2f, Score = 0.9f, Embedding = new float[128] });
            }

            await db.SaveChangesAsync();
            return lena.Id;
        });
        var token = await WithDbAsync(async db =>
        {
            var (id, _) = await ShareService.CreateAsync(db, _anna.Id, new ShareTarget(true, album, string.Empty), new ShareInput(null, null, null, true), DateOnly.FromDateTime(DateTime.Today));
            return await db.Shares.Where(s => s.Id == id).Select(s => s.Token).SingleAsync();
        });
        Assert.Equal(4, await CountAsync(_anna.Id, MediaScope.All));

        await FlagAsync(thrown, PhotoFlag.Reject);

        // the timeline, its head, the favourites, a type, a year, a camera, a person and the search leave it out
        Assert.Equal(3, await CountAsync(_anna.Id, MediaScope.All));
        Assert.Equal(3, (await WithDbAsync(db => LibraryService.CountsAsync(db, _anna.Id))).Photos);
        Assert.Equal(1, await CountAsync(_anna.Id, new MediaScope("favorites")));
        Assert.Equal(3, await CountAsync(_anna.Id, new MediaScope("noplace")));
        Assert.Equal(2, await CountAsync(_anna.Id, new MediaScope("year", 2024)));
        Assert.Equal(1, await CountAsync(_anna.Id, new MediaScope("person", person)));
        Assert.Equal(2, await CountAsync(_anna.Id, new MediaScope("search", Value: "sommer")));
        Assert.Equal(1, await CountAsync(_anna.Id, new MediaScope("search", Value: "sommer"), new MarkFilter { Flag = PhotoFlag.Reject }));
        Assert.Equal(1, await CountAsync(_anna.Id, MediaScope.All, new MarkFilter { Flag = PhotoFlag.Reject })); // a filter by the flag shows them anywhere
        Assert.DoesNotContain((await WithDbAsync(db => LibraryService.IdsAsync(db, _anna.Id, new MediaScope("favorites"))))!, r => r.Id == thrown);

        // Explore: no count, no year, no cover of it
        var explore = await WithDbAsync(db => LibraryService.ExploreAsync(db, _anna.Id));
        Assert.Equal(3, Assert.Single(explore.Cameras).Count);
        Assert.Equal([("year:2025", 1), ("year:2024", 2)], explore.Years.Select(y => (y.Scope, y.Count)));
        Assert.DoesNotContain(explore.Years.Concat(explore.Cameras).Concat(explore.Types), c => c.CoverId == thrown);

        // the people: its count and its cover without it
        var lena = Assert.Single((await WithDbAsync(db => PeopleService.ListAsync(db, _anna.Id, new PeopleCriteria(null, null, "count", true, 1, 10)))).Items);
        Assert.Equal(1, lena.Photos);
        Assert.Equal(1, (await WithDbAsync(db => PeopleService.GetAsync(db, _anna.Id, person)))!.Photos);

        // the album and the list keep it (shown dimmed) – unless the switch hides it; their covers never show it, also not as the chosen one
        Assert.Equal(3, await CountAsync(_anna.Id, new MediaScope("album", album)));
        Assert.Equal(2, await CountAsync(_anna.Id, new MediaScope("album", album), rejected: RejectedPhotos.Hidden));
        Assert.Equal(2, await CountAsync(_anna.Id, new MediaScope("list", list)));
        Assert.Equal(1, await CountAsync(_anna.Id, new MediaScope("list", list), rejected: RejectedPhotos.Hidden));
        Assert.Equal(1, await CountAsync(_anna.Id, new MediaScope("album", album), new MarkFilter { Flag = PhotoFlag.Reject }, RejectedPhotos.Hidden));
        var card = Assert.Single((await WithDbAsync(db => AlbumService.ListAsync(db, _anna.Id, new AlbumCriteria("Sommer", null, null, "date", true, 1, 10)))).Items);
        Assert.NotNull(card.CoverId);
        Assert.NotEqual(thrown, card.CoverId);
        var listCard = Assert.Single((await WithDbAsync(db => CollectionService.ListAsync(db, _anna.Id, new CollectionCriteria(null, null, "name", false, 1, 10)))).Items);
        Assert.Equal(photos["IMG_2041.JPG"], listCard.CoverId);
        Assert.Equal(2, listCard.Count);

        // a link of the album: no page, no picture, not in the ZIP
        var view = (await WithDbAsync(db => ShareService.OpenAsync(db, token, true)))!;
        Assert.Null(await WithDbAsync(db => ShareService.FileAsync(db, view, thrown)));
        Assert.NotNull(await WithDbAsync(db => ShareService.FileAsync(db, view, photos["IMG_2041.JPG"])));
        Assert.DoesNotContain(await WithDbAsync(db => ShareService.FilesAsync(db, view)), f => f.Id == thrown);
        using var visitor = _factory!.CreateClient();
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await visitor.GetAsync($"/s/{token}/media/{thrown}/thumb")).StatusCode);
        var timeline = await visitor.GetStringAsync($"/s/{token}/live/timeline");
        Assert.Contains("\"total\":2", timeline, StringComparison.Ordinal);

        // taken back: a memory again
        await FlagAsync(thrown, PhotoFlag.None);
        Assert.Equal(4, await CountAsync(_anna.Id, MediaScope.All));
        Assert.NotNull(await WithDbAsync(db => ShareService.FileAsync(db, view, thrown)));
    }

    [DbFact]
    public async Task The_view_rejected_shows_them_newest_first_and_moves_all_into_the_recorded_trash()
    {
        var photos = await PhotoIdsAsync();
        await FlagAsync(photos["IMG_2041.JPG"], PhotoFlag.Reject);
        await FlagAsync(photos["P1050101.JPG"], PhotoFlag.Reject);
        var rejected = new MediaScope("rejected");
        Assert.Equal(rejected, MediaScope.Parse("rejected"));
        Assert.Equal([photos["P1050101.JPG"], photos["IMG_2041.JPG"]], (await WithDbAsync(db => LibraryService.IdsAsync(db, _anna.Id, rejected)))!.Select(r => r.Id));
        Assert.Equal(2, await CountAsync(_ben.Id, rejected));
        Assert.Equal(new RejectedSummary(2, true), await WithDbAsync(db => RejectedService.SummaryAsync(db, _anna.Id)));
        Assert.Equal(new RejectedSummary(2, false), await WithDbAsync(db => RejectedService.SummaryAsync(db, _ben.Id)));

        // a viewer moves nothing
        var refused = await WithDbAsync(db => RejectedService.TrashAllAsync(db, Connections, _ben.Id));
        Assert.Equal((0, 2), (refused.Moved, refused.Refused));
        Assert.Equal(2, await CountAsync(_anna.Id, rejected));

        // an editor: every one into the trash folder, recorded (restorable), the others stay
        var result = await WithDbAsync(db => RejectedService.TrashAllAsync(db, Connections, _anna.Id));
        Assert.Equal((2, 0), (result.Moved, result.Refused));
        Assert.Empty(result.Errors);
        Assert.Equal(0, await CountAsync(_anna.Id, rejected));
        Assert.Equal(2, await CountAsync(_anna.Id, MediaScope.All));
        Assert.False(File.Exists(Path.Combine(Photos, Harz, "P1050101.JPG")));
        var items = (await WithDbAsync(db => TrashService.ListAsync(db, _anna.Id, _storage.Id)))!;
        Assert.Equal(["IMG_2041.JPG", "P1050101.JPG"], items.Select(i => i.FileName).Order());
        var restored = await WithDbAsync(db => TrashService.RestoreAsync(db, Connections, _anna.Id, _storage.Id, items.Select(i => i.Id).ToList()));
        Assert.True(restored.Ok, restored.Message);
        Assert.True(File.Exists(Path.Combine(Photos, Harz, "P1050101.JPG")));
        Assert.Equal(2, await CountAsync(_anna.Id, rejected)); // back, and still rejected
    }

    [DbFact]
    public async Task The_timer_of_a_library_trashes_only_photos_rejected_longer_ago_with_their_moment()
    {
        var photos = await PhotoIdsAsync();
        var now = DateTime.UtcNow;
        await FlagAsync(photos["IMG_2041.JPG"], PhotoFlag.Reject);
        await FlagAsync(photos["IMG_2047.JPG"], PhotoFlag.Reject);
        await FlagAsync(photos["IMG_2050.JPG"], PhotoFlag.Reject);
        async Task RejectedAgo(string name, double? days) => await WithDbAsync(db => db.Media.Where(m => m.Id == photos[name])
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.RejectedAt, days is { } d ? now.AddDays(-d) : null)));
        await RejectedAgo("IMG_2041.JPG", 40); // older than the days
        await RejectedAgo("IMG_2047.JPG", 10); // not yet
        await RejectedAgo("IMG_2050.JPG", null); // Lightroom's reject: never by the timer

        // off by default: nothing goes
        Assert.Equal(0, await WithDbAsync(db => RejectedService.TrashExpiredAsync(db, Connections, now)));

        // a read-only library: nothing goes either
        await WithDbAsync(db => db.Storages.Where(s => s.Id == _storage.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.RejectedTrashDays, 30).SetProperty(s => s.IsReadOnly, true)));
        Assert.Equal(0, await WithDbAsync(db => RejectedService.TrashExpiredAsync(db, Connections, now)));

        await WithDbAsync(db => db.Storages.Where(s => s.Id == _storage.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.IsReadOnly, false)));
        Assert.Equal(1, await WithDbAsync(db => RejectedService.TrashExpiredAsync(db, Connections, now)));
        Assert.False(File.Exists(Path.Combine(Photos, Summer, "IMG_2041.JPG")));
        Assert.True(File.Exists(Path.Combine(Photos, Summer, "IMG_2047.JPG")));
        Assert.True(File.Exists(Path.Combine(Photos, Summer, "IMG_2050.JPG")));
        var item = Assert.Single((await WithDbAsync(db => TrashService.ListAsync(db, _anna.Id, _storage.Id)))!);
        Assert.Equal("IMG_2041.JPG", item.FileName);
        Assert.Equal(["rejected", "trash"], await WithDbAsync(db => db.Activities.Where(a => a.Action == "rejected" || a.Action == "trash").Select(a => a.Action).OrderBy(a => a).ToListAsync()));

        // twenty days later the second goes too; the reject without a moment stays for good; one taken back meanwhile stays
        await FlagAsync(photos["IMG_2047.JPG"], PhotoFlag.None);
        Assert.Equal(0, await WithDbAsync(db => RejectedService.TrashExpiredAsync(db, Connections, now.AddDays(25))));
        await FlagAsync(photos["IMG_2047.JPG"], PhotoFlag.Reject);
        await RejectedAgo("IMG_2047.JPG", 10);
        Assert.Equal(1, await WithDbAsync(db => RejectedService.TrashExpiredAsync(db, Connections, now.AddDays(25))));
        Assert.Equal(0, await WithDbAsync(db => RejectedService.TrashExpiredAsync(db, Connections, now.AddDays(3650))));
        Assert.True(File.Exists(Path.Combine(Photos, Summer, "IMG_2050.JPG")));
    }

    [DbFact]
    public async Task A_photo_the_timer_trashed_and_put_back_stays_rejected_with_a_new_moment_and_the_next_pass_leaves_it()
    {
        var photos = await PhotoIdsAsync();
        var id = photos["IMG_2041.JPG"];
        var sidecar = Path.Combine(Photos, Summer, "IMG_2041.JPG.xmp");
        var now = (await FlagAsync(id, PhotoFlag.Reject)).RejectedAt;
        var old = PhotoMarks.Second(DateTime.UtcNow.AddDays(-40));
        await WithDbAsync(db => db.Media.Where(m => m.Id == id).ExecuteUpdateAsync(u => u.SetProperty(m => m.RejectedAt, old)));
        await File.WriteAllTextAsync(sidecar, (await File.ReadAllTextAsync(sidecar)).Replace(PhotoMarks.RejectedText(now)!, PhotoMarks.RejectedText(old)!,
            StringComparison.Ordinal)); // the sidecar says the same as the record: rejected 40 days ago
        Assert.Contains(PhotoMarks.RejectedText(old)!, await File.ReadAllTextAsync(sidecar), StringComparison.Ordinal);
        await WithDbAsync(db => db.Storages.Where(s => s.Id == _storage.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.RejectedTrashDays, 30)));
        Assert.Equal(1, await WithDbAsync(db => RejectedService.TrashExpiredAsync(db, Connections, DateTime.UtcNow)));
        Assert.False(File.Exists(Path.Combine(Photos, Summer, "IMG_2041.JPG")));

        // put back (the web's and the apps' restore): still rejected, the days counting from now – in the record and in the sidecar
        var before = DateTime.UtcNow.AddSeconds(-1);
        var item = Assert.Single((await WithDbAsync(db => TrashService.ListAsync(db, _anna.Id, _storage.Id)))!);
        var restored = await WithDbAsync(db => TrashService.RestoreAsync(db, Connections, _anna.Id, _storage.Id, [item.Id]));
        Assert.True(restored.Ok, restored.Message);
        var record = await WithDbAsync(db => db.Media.SingleAsync(m => m.Id == id));
        Assert.Equal(PhotoFlag.Reject, record.Flag);
        Assert.InRange(Assert.IsType<DateTime>(record.RejectedAt), PhotoMarks.Second(before), DateTime.UtcNow.AddSeconds(1));
        Assert.Contains($"thixphoto:RejectedAt=\"{PhotoMarks.RejectedText(record.RejectedAt)}\"", await File.ReadAllTextAsync(sidecar), StringComparison.Ordinal);
        Assert.Equal(1, await CountAsync(_anna.Id, new MediaScope("rejected")));

        // the next pass leaves it, and so does one 29 days later; after 31 days it goes again
        Assert.Equal(0, await WithDbAsync(db => RejectedService.TrashExpiredAsync(db, Connections, DateTime.UtcNow)));
        Assert.Equal(0, await WithDbAsync(db => RejectedService.TrashExpiredAsync(db, Connections, DateTime.UtcNow.AddDays(29))));
        Assert.True(File.Exists(Path.Combine(Photos, Summer, "IMG_2041.JPG")));

        // a reject without a moment (Lightroom's) put back stays without one: the timer never takes it
        await WithDbAsync(db => MediaActions.TrashAsync(db, Connections, _anna.Id, [photos["IMG_2050.JPG"]]));
        var lightroom = Path.Combine(Photos, ".matphoto-trash");
        var trashed = Directory.GetFiles(lightroom, "IMG_2050.JPG", SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(trashed + ".xmp", """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
             <rdf:Description rdf:about="" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmp:Rating="-1"/>
            </rdf:RDF></x:xmpmeta>
            """);
        var other = Assert.Single((await WithDbAsync(db => TrashService.ListAsync(db, _anna.Id, _storage.Id)))!);
        await WithDbAsync(db => db.Media.Where(m => m.Id == photos["IMG_2050.JPG"]).ExecuteUpdateAsync(u => u.SetProperty(m => m.Flag, PhotoFlag.Reject)));
        Assert.True((await WithDbAsync(db => TrashService.RestoreAsync(db, Connections, _anna.Id, _storage.Id, [other.Id]))).Ok);
        Assert.Null(await WithDbAsync(db => db.Media.Where(m => m.Id == photos["IMG_2050.JPG"]).Select(m => m.RejectedAt).SingleAsync()));
        Assert.DoesNotContain("RejectedAt", await File.ReadAllTextAsync(Path.Combine(Photos, Summer, "IMG_2050.JPG.xmp")), StringComparison.Ordinal);
        Assert.Equal(1, await WithDbAsync(db => RejectedService.TrashExpiredAsync(db, Connections, DateTime.UtcNow.AddDays(31)))); // IMG_2041 again, never IMG_2050
        Assert.True(File.Exists(Path.Combine(Photos, Summer, "IMG_2050.JPG")));
    }

    [DbFact]
    public async Task The_days_of_a_library_are_one_of_the_choices()
    {
        var detail = await WithDbAsync(async db =>
        {
            var admin = await db.Users.FirstAsync(u => u.Id == _anna.Id);
            admin.Role = UserRole.Admin;
            await db.SaveChangesAsync();
            return (await StorageAdmin.GetAsync(db, Connections, _anna.Id, _storage.Id))!;
        });
        Assert.Equal(0, detail.RejectedTrashDays);
        StorageInput Input(int days) => new(detail.Name, detail.Kind, detail.RootPath, null, null, null, null, null, false, null, null, false, false, false, null,
            false, true, true, 60, null, null, days);
        var (_, errors) = await WithDbAsync(db => StorageAdmin.SaveAsync(db, Connections, _anna.Id, _storage.Id, Input(14)));
        Assert.Equal(nameof(StorageInput.RejectedTrashDays), Assert.Single(errors).Field);
        var (saved, none) = await WithDbAsync(db => StorageAdmin.SaveAsync(db, Connections, _anna.Id, _storage.Id, Input(30)));
        Assert.Empty(none);
        Assert.Equal(_storage.Id, saved);
        Assert.Equal(30, await WithDbAsync(db => db.Storages.Where(s => s.Id == _storage.Id).Select(s => s.RejectedTrashDays).SingleAsync()));
    }
}
