using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using ImageMagick;
using MatPhoto.Data;
using MatPhoto.Services;
using MatPhoto.Services.Auth;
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
/// Photos into albums on the web with a real PostgreSQL and folders of photos: "Verschieben nach …" with its suggestions and a new album, "Rückgängig" (the album
/// and the name each photo had), "Zusammenführen mit …" (nothing is lost, what MatPhoto does not know keeps the folder), an empty album in the list, the page
/// Papierkorb, and the rights of every one of them on the server.
/// </summary>
public sealed partial class AlbumStepTests : IAsyncLifetime
{
    private const string Lake = "2024/2024.07.14 Gardasee";
    private const string Harz = "2025/2025.05.03 Harz";
    private const string Attic = "Dachboden";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "matphoto-tests", "steps-" + Guid.NewGuid().ToString("N")[..12]);
    private TestDatabase? _database;
    private WebApplicationFactory<Program>? _factory;
    private Storage _family = null!;
    private Storage _work = null!;
    private User _anna = null!;
    private User _ben = null!;

    private string Photos => Path.Combine(_root, "photos");

    private StorageConnections Connections => _factory!.Services.GetRequiredService<StorageConnections>();

    private LibraryOptions Options => _factory!.Services.GetRequiredService<LibrarySettings>().Current;

    public async Task InitializeAsync()
    {
        if (TestDatabase.Admin is null)
        {
            return;
        }

        _database = await TestDatabase.CreateAsync();
        Picture(Path.Combine(Photos, Lake, "IMG_1.jpg"), "#ff8040-#2040a0", new DateTime(2024, 7, 14, 10, 0, 0));
        Picture(Path.Combine(Photos, Lake, "IMG_2.jpg"), "#20a040-#a02080", new DateTime(2024, 7, 14, 12, 0, 0));
        Picture(Path.Combine(Photos, Harz, "IMG_1.jpg"), "#4060ff-#ffe020", new DateTime(2025, 5, 3, 9, 0, 0));
        Picture(Path.Combine(Photos, Attic, "IMG_9.jpg"), "#808080-#102030", new DateTime(2024, 7, 14, 18, 0, 0));
        Picture(Path.Combine(_root, "work", "Baustelle", "B_1.jpg"), "#103050-#f0f0f0", new DateTime(2024, 7, 14, 8, 0, 0));

        var db = _database.Db;
        _anna = await _database.AddUserAsync("Anna");
        _ben = await _database.AddUserAsync("Ben");
        _family = new Storage { Name = "Familie", Kind = StorageKind.Local, RootPath = Photos, ForEveryone = false, IsLibrary = true };
        _work = new Storage { Name = "Arbeit", Kind = StorageKind.Local, RootPath = Path.Combine(_root, "work"), ForEveryone = false, IsLibrary = true };
        db.Storages.AddRange(_family, _work);
        await db.SaveChangesAsync();
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = _family.Id, UserId = _anna.Id, Role = AccessRole.Editor });
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = _work.Id, UserId = _anna.Id, Role = AccessRole.Editor });
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = _family.Id, UserId = _ben.Id, Role = AccessRole.Viewer });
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
        image.SetProfile(exif);
        image.Write(file);
    }

    private async Task ScanAsync()
    {
        foreach (var storage in new[] { _family, _work })
        {
            Assert.Equal("done", (await _factory!.Services.GetRequiredService<LibraryScanner>().ScanAsync(storage.Id, CancellationToken.None)).Phase);
        }
    }

    private async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        using var scope = _factory!.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task<long> PhotoAsync(string path) => WithDbAsync(db => db.Media.Where(m => m.Path == path).Select(m => m.Id).SingleAsync());

    private Task<long> AlbumAsync(string path) => WithDbAsync(db => db.Albums.Where(a => a.Path == path).Select(a => a.Id).SingleAsync());

    private Task<string> PathAsync(long photo) => WithDbAsync(db => db.Media.Where(m => m.Id == photo).Select(m => m.Path).SingleAsync());

    private bool Exists(string path) => File.Exists(Path.Combine(Photos, path));

    private Task<LibraryChange<AlbumStep>> MoveAsync(long userId, long album, params long[] ids) =>
        WithDbAsync(db => AlbumService.MoveToAsync(db, Connections, userId, ids, album));

    private Task<LibraryChange<(int Moved, IReadOnlyList<string> Errors)>> UndoAsync(long userId, AlbumStep step) =>
        WithDbAsync(db => AlbumService.UndoMoveAsync(db, Connections, userId, step.AlbumId, step.Moved.ToList(), step.Made));

    /// <summary>A merge as the page asks for it: step after step.</summary>
    private async Task<(int Moved, MergeStep Last, List<string> Errors)> MergeAsync(long from, long into)
    {
        var (moved, after, errors) = (0, 0L, new List<string>());
        while (true)
        {
            var step = await WithDbAsync(db => AlbumService.MergeAsync(db, Connections, _anna.Id, from, into, after));
            Assert.True(step.Ok, step.Message);
            moved += step.Value!.Moved;
            errors.AddRange(step.Value.Errors);
            after = step.Value.After;
            if (step.Value.Done)
            {
                return (moved, step.Value, errors);
            }
        }
    }

    [DbFact]
    public async Task A_move_goes_back_into_the_albums_the_photos_came_from_under_their_old_names()
    {
        var (lake1, lake2, harz1, attic) = (await PhotoAsync($"{Lake}/IMG_1.jpg"), await PhotoAsync($"{Lake}/IMG_2.jpg"), await PhotoAsync($"{Harz}/IMG_1.jpg"), await AlbumAsync(Attic));
        await WithDbAsync(db => LibraryService.SetFavoriteAsync(db, _anna.Id, [lake1], true));

        var step = await MoveAsync(_anna.Id, attic, lake1, lake2, harz1, await PhotoAsync($"{Attic}/IMG_9.jpg"));
        Assert.True(step.Ok, step.Message);
        Assert.Equal((3, 1, 0, false), (step.Value!.Moved.Count, step.Value.There, step.Value.Elsewhere, step.Value.Made));
        Assert.Equal("Dachboden", step.Value.Album);
        Assert.True(Exists($"{Attic}/IMG_1.jpg") && Exists($"{Attic}/IMG_1 (2).jpg") && Exists($"{Attic}/IMG_2.jpg")); // two of one name: both are there
        Assert.False(Exists($"{Lake}/IMG_1.jpg"));

        // one of them moved on by hand meanwhile stays where the person put it
        var harzAlbum = await AlbumAsync(Harz);
        Assert.True((await MoveAsync(_anna.Id, harzAlbum, lake2)).Ok);
        var back = await UndoAsync(_anna.Id, step.Value);
        Assert.True(back.Ok, back.Message);
        Assert.Equal(2, back.Value.Moved);
        Assert.Empty(back.Value.Errors);
        Assert.Equal($"{Lake}/IMG_1.jpg", await PathAsync(lake1));
        Assert.Equal($"{Harz}/IMG_1.jpg", await PathAsync(harz1));
        Assert.Equal($"{Harz}/IMG_2.jpg", await PathAsync(lake2));
        Assert.True(Exists($"{Lake}/IMG_1.jpg") && Exists($"{Harz}/IMG_1.jpg") && Exists($"{Attic}/IMG_9.jpg"));
        Assert.True(await WithDbAsync(db => db.Favorites.AnyAsync(f => f.UserId == _anna.Id && f.MediaId == lake1)));
        Assert.Equal((1, 2, 1), await WithDbAsync(async db => (await CountAsync(db, Lake), await CountAsync(db, Harz), await CountAsync(db, Attic))));
        await ScanAsync(); // the storage and the library say the same: nothing new, nothing gone
        Assert.Equal(5, await WithDbAsync(db => db.Media.CountAsync()));
    }

    private static Task<int> CountAsync(AppDbContext db, string album) => db.Albums.Where(a => a.Path == album).Select(a => a.MediaCount).SingleAsync();

    [DbFact]
    public async Task Back_goes_only_where_the_album_is_now_and_never_into_one_that_is_gone()
    {
        var (lake1, harz1, lake, attic) = (await PhotoAsync($"{Lake}/IMG_1.jpg"), await PhotoAsync($"{Harz}/IMG_1.jpg"), await AlbumAsync(Lake), await AlbumAsync(Attic));
        var step = (await MoveAsync(_anna.Id, attic, lake1, harz1)).Value!;

        // the one album is renamed meanwhile, the other one trashed
        Assert.True((await WithDbAsync(db => AlbumService.RenameAtAsync(db, Connections, _anna.Id, _family.Id, Lake, "2024/2024.07.14 Lago di Garda"))).Ok);
        Assert.True((await WithDbAsync(db => AlbumService.TrashAtAsync(db, Connections, _anna.Id, _family.Id, Harz))).Ok);
        var back = await UndoAsync(_anna.Id, step);
        Assert.Equal(1, back.Value.Moved);
        Assert.Single(back.Value.Errors);
        Assert.Equal("2024/2024.07.14 Lago di Garda/IMG_1.jpg", await PathAsync(lake1));
        Assert.Equal(lake, await WithDbAsync(db => db.Media.Where(m => m.Id == lake1).Select(m => m.AlbumId).SingleAsync()));
        Assert.True(Exists(await PathAsync(harz1)));
        Assert.False(Directory.Exists(Path.Combine(Photos, Harz)));
    }

    [DbFact]
    public async Task The_name_that_comes_back_is_only_one_the_move_changed()
    {
        Assert.True(MediaActions.IsNameOf("IMG_1.jpg", "IMG_1 (2).jpg"));
        Assert.True(MediaActions.IsNameOf("IMG_1.jpg", "IMG_1.jpg"));
        Assert.False(MediaActions.IsNameOf("IMG_1.html", "IMG_1.jpg"));
        Assert.False(MediaActions.IsNameOf("Anders.jpg", "IMG_1.jpg"));
        Assert.False(MediaActions.IsNameOf("../IMG_1.jpg", "IMG_1.jpg"));

        // what a page sends is never a way to rename a photo
        var (lake1, attic) = (await PhotoAsync($"{Lake}/IMG_1.jpg"), await AlbumAsync(Attic));
        var step = (await MoveAsync(_anna.Id, attic, lake1)).Value!;
        Assert.Equal(1, (await UndoAsync(_anna.Id, step with { Moved = [step.Moved[0] with { Name = "../../weg.jpg" }] })).Value.Moved);
        Assert.Equal($"{Lake}/IMG_1.jpg", await PathAsync(lake1));
    }

    [DbFact]
    public async Task A_new_album_takes_the_photos_and_goes_again_with_undo()
    {
        var (lake1, lake2) = (await PhotoAsync($"{Lake}/IMG_1.jpg"), await PhotoAsync($"{Lake}/IMG_2.jpg"));
        var choices = (await WithDbAsync(db => AlbumService.ForPhotosAsync(db, _anna.Id, [lake1, lake2])))!;
        Assert.Equal((_family.Id, "2024", new DateOnly(2024, 7, 14)), (choices.New!.StorageId, choices.New.Parent, choices.New.Date)); // the year has its folder here

        var step = await WithDbAsync(db => AlbumService.MoveToNewAsync(db, Connections, Options, _anna.Id, [lake1, lake2],
            new AlbumInput(_family.Id, choices.New.Parent, choices.New.Date, "Am Strand", null, null)));
        Assert.True(step.Ok, step.Message);
        Assert.True(step.Value!.Made);
        Assert.Equal("Am Strand", step.Value.Album);
        Assert.Equal("2024/2024.07.14 Am Strand/IMG_1.jpg", await PathAsync(lake1));

        // the same name once more: refused, nothing moves
        var again = await WithDbAsync(db => AlbumService.MoveToNewAsync(db, Connections, Options, _anna.Id, [lake1], new AlbumInput(_family.Id, "2024", new DateOnly(2024, 7, 14), "Am Strand", null, null)));
        Assert.Equal(ChangeStatus.Invalid, again.Status);

        var back = await UndoAsync(_anna.Id, step.Value);
        Assert.Equal(2, back.Value.Moved);
        Assert.False(Directory.Exists(Path.Combine(Photos, "2024", "2024.07.14 Am Strand")));
        Assert.False(await WithDbAsync(db => db.Albums.AnyAsync(a => a.Path == "2024/2024.07.14 Am Strand")));
        Assert.True(Exists($"{Lake}/IMG_1.jpg") && Exists($"{Lake}/IMG_2.jpg"));

        // photos of no library of hers: no album is made for them
        var none = await WithDbAsync(db => AlbumService.MoveToNewAsync(db, Connections, Options, _anna.Id, [999_999], new AlbumInput(_family.Id, null, null, "Nichts", null, null)));
        Assert.Equal(ChangeStatus.NotFound, none.Status);
        Assert.False(Directory.Exists(Path.Combine(Photos, "Nichts")));
    }

    [DbFact]
    public async Task The_picker_offers_the_albums_used_last_then_those_of_the_days_then_all()
    {
        var (lake1, harz1) = (await PhotoAsync($"{Lake}/IMG_1.jpg"), await PhotoAsync($"{Harz}/IMG_1.jpg"));
        Assert.True((await WithDbAsync(db => AlbumService.CreateAtAsync(db, Connections, _anna.Id, _family.Id, "Leer"))).Ok);
        Assert.True((await MoveAsync(_anna.Id, await AlbumAsync("Leer"), harz1)).Ok);

        // the album the photo lies in is no choice; Dachboden has a photo of that day; the empty Harz is offered
        var choices = (await WithDbAsync(db => AlbumService.ForPhotosAsync(db, _anna.Id, [lake1])))!.Albums;
        Assert.Equal([("recent", "Leer"), ("days", Attic), ("all", Harz)], choices.Select(c => (c.Group, c.Path)));
        Assert.NotNull(choices[0].CoverId);

        // photos of two libraries: the albums of both, each saying its library
        var both = (await WithDbAsync(db => AlbumService.ForPhotosAsync(db, _anna.Id, [lake1, db.Media.Where(m => m.FileName == "B_1.jpg").Select(m => m.Id).Single()])))!;
        Assert.Contains(both.Albums, c => c.Path == "Baustelle" && c.Line.EndsWith("Arbeit", StringComparison.Ordinal));
        Assert.Contains(both.Albums, c => c.Path == Lake);
        Assert.True(await WithDbAsync(db => db.Media.AnyAsync(m => m.Id == both.New!.Photo && m.StorageId == both.New.StorageId))); // goes with the first ones into a new album

        // an album takes only photos of its library, and the step says so
        var mixed = await MoveAsync(_anna.Id, await AlbumAsync(Attic), lake1, await PhotoAsync("Baustelle/B_1.jpg"));
        Assert.Equal((1, 1), (mixed.Value!.Moved.Count, mixed.Value.Elsewhere));
        Assert.Null(await WithDbAsync(db => AlbumService.ForPhotosAsync(db, _ben.Id, [lake1]))); // he may only look

        // the places of an album: folders with albums in them first, never itself
        var places = (await WithDbAsync(db => AlbumService.ForPlaceAsync(db, _anna.Id, _family.Id, db.Albums.Single(a => a.Path == Lake).Id)))!.Albums;
        Assert.Equal(["2025", "2024"], places.Where(p => p.Group == "holds").Select(p => p.Path));
        Assert.DoesNotContain(places, p => p.Path == Lake);
    }

    [Fact]
    public void A_new_album_goes_into_the_folder_of_its_year_where_the_library_has_such_folders()
    {
        var day = new DateOnly(2026, 12, 24);
        Assert.Equal("2026", AlbumService.ParentFor("", day, ["2024/2024.07.14 Gardasee", "Dachboden"]));
        Assert.Equal("", AlbumService.ParentFor("", day, ["2024.07.14 Gardasee", "Urlaube/Rom"]));
        Assert.Equal("Fotos/2026", AlbumService.ParentFor("Fotos", day, ["Fotos/2019/Rom", "2024/Fest"]));
        Assert.Equal("Fotos", AlbumService.ParentFor("Fotos", day, ["Fotos/Rom", "Fotos", "2024/Fest"]));
    }

    [DbFact]
    public async Task A_merge_moves_every_photo_and_takes_the_empty_album_away()
    {
        var (lake, harz) = (await AlbumAsync(Lake), await AlbumAsync(Harz));
        Picture(Path.Combine(Photos, Lake, "Tag 2", "IMG_3.jpg"), "#aa4040-#20a0a0", new DateTime(2024, 7, 15, 10, 0, 0));
        Picture(Path.Combine(Photos, Lake, "Panorama", "IMG_4.jpg"), "#aa40f0-#20a010", new DateTime(2024, 7, 15, 11, 0, 0));
        Picture(Path.Combine(Photos, Harz, "Panorama", "IMG_4.jpg"), "#1a40f0-#f0a010", new DateTime(2025, 5, 4, 11, 0, 0));
        Directory.CreateDirectory(Path.Combine(Photos, Lake, "@eaDir")); // what a NAS puts beside the photos does not keep the folder
        await File.WriteAllTextAsync(Path.Combine(Photos, Lake, "@eaDir", "x"), "x");
        const string lightroom = """<x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"><rdf:Description xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmp:Rating="4"/></rdf:RDF></x:xmpmeta>""";
        await File.WriteAllTextAsync(Path.Combine(Photos, Lake, "IMG_2.xmp"), lightroom); // Lightroom's sidecar: its photo takes a copy along, and it does not keep the folder
        await ScanAsync();
        var lake1 = await PhotoAsync($"{Lake}/IMG_1.jpg");
        await WithDbAsync(db => MarkService.SetAsync(db, Connections, _anna.Id, lake1, null, new PhotoMarks { Flag = PhotoFlag.Reject }, null)); // a rejected one goes along
        await WithDbAsync(db => db.Albums.Where(a => a.Id == lake).ExecuteUpdateAsync(u => u.SetProperty(a => a.Description, "Mit dem Boot")));
        var ids = await WithDbAsync(db => db.Media.Where(m => m.StorageId == _family.Id).Select(m => m.Id).Order().ToListAsync());

        var (moved, last, errors) = await MergeAsync(lake, harz);
        Assert.Empty(errors);
        Assert.Equal((3, false, "Harz"), (moved, last.Stays, last.Into)); // the two of the album and the one of Panorama, Tag 2 went as a whole
        Assert.False(Directory.Exists(Path.Combine(Photos, Lake)));
        Assert.False(Directory.Exists(Path.Combine(Photos, "2024"))); // the folder of the year is empty too
        Assert.True(Exists($"{Harz}/IMG_1.jpg") && Exists($"{Harz}/IMG_1 (2).jpg") && Exists($"{Harz}/IMG_1 (2).jpg.xmp") && Exists($"{Harz}/IMG_2.jpg"));
        Assert.Equal(lightroom, await File.ReadAllTextAsync(Path.Combine(Photos, Harz, "IMG_2.jpg.xmp")));
        Assert.Contains(MediaFormats.TrashFolder, Assert.Single(Directory.GetFiles(Photos, "IMG_2.xmp", SearchOption.AllDirectories)));
        Assert.True(Exists($"{Harz}/Tag 2/IMG_3.jpg") && Exists($"{Harz}/Panorama/IMG_4.jpg") && Exists($"{Harz}/Panorama/IMG_4 (2).jpg"));
        Assert.Equal(["2025/2025.05.03 Harz", $"{Harz}/Panorama", $"{Harz}/Tag 2", "Dachboden"],
            await WithDbAsync(async db => (await db.Albums.Where(a => a.StorageId == _family.Id).Select(a => a.Path).ToListAsync()).Order(StringComparer.Ordinal)));
        Assert.Equal("Mit dem Boot", await WithDbAsync(db => db.Albums.Where(a => a.Id == harz).Select(a => a.Description).SingleAsync()));

        // every photo is the record it was, and a scan finds nothing else
        await ScanAsync();
        Assert.Equal(ids, await WithDbAsync(db => db.Media.Where(m => m.StorageId == _family.Id).Select(m => m.Id).Order().ToListAsync()));
        Assert.All(await WithDbAsync(db => db.Media.Where(m => m.StorageId == _family.Id).Select(m => m.Path).ToListAsync()), p => Assert.True(Exists(p), p));
    }

    [DbFact]
    public async Task A_merge_leaves_what_the_library_does_not_know_and_never_goes_into_itself()
    {
        var (lake, harz, attic) = (await AlbumAsync(Lake), await AlbumAsync(Harz), await AlbumAsync(Attic));
        await File.WriteAllTextAsync(Path.Combine(Photos, Lake, "Reisebericht.docx"), "Text");
        var (moved, last, errors) = await MergeAsync(lake, harz);
        Assert.Empty(errors);
        Assert.Equal((2, true), (moved, last.Stays));
        Assert.True(File.Exists(Path.Combine(Photos, Lake, "Reisebericht.docx")));
        Assert.True(await WithDbAsync(db => db.Albums.AnyAsync(a => a.Id == lake)));

        // a photo copied into the folder that no scan saw yet stays too, with its folder
        Picture(Path.Combine(Photos, Attic, "NEU.jpg"), "#aa4040-#20a0a0", new DateTime(2024, 7, 15, 10, 0, 0));
        Assert.True((await MergeAsync(attic, harz)).Last.Stays);
        Assert.True(Exists($"{Attic}/NEU.jpg"));

        // into itself, into an album inside it, into another library, by somebody who may only look
        Assert.True((await WithDbAsync(db => AlbumService.CreateAtAsync(db, Connections, _anna.Id, _family.Id, $"{Harz}/Brocken"))).Ok);
        async Task<ChangeStatus> Refused(long user, long from, long into) => (await WithDbAsync(db => AlbumService.MergeAsync(db, Connections, user, from, into, 0))).Status;
        Assert.Equal(ChangeStatus.Invalid, await Refused(_anna.Id, harz, harz));
        Assert.Equal(ChangeStatus.Invalid, await Refused(_anna.Id, harz, await AlbumAsync($"{Harz}/Brocken")));
        Assert.Equal(ChangeStatus.Invalid, await Refused(_anna.Id, harz, await AlbumAsync("Baustelle")));
        Assert.Equal(ChangeStatus.Forbidden, await Refused(_ben.Id, lake, harz));
        Assert.Equal(ChangeStatus.NotFound, await Refused(_ben.Id, await AlbumAsync("Baustelle"), harz));
        Assert.DoesNotContain((await WithDbAsync(db => AlbumService.ForMergeAsync(db, _anna.Id, harz)))!.Albums, a => a.Path.StartsWith(Harz, StringComparison.Ordinal));
    }

    [DbFact]
    public async Task A_live_photo_keeps_its_video_and_takes_none_of_the_album()
    {
        void Video(string path) => File.WriteAllBytes(Path.Combine(Photos, path), System.Text.Encoding.UTF8.GetBytes("video " + path));
        Picture(Path.Combine(Photos, Lake, "IMG_5.jpg"), "#aa4040-#20a0a0", new DateTime(2024, 7, 14, 13, 0, 0));
        Video($"{Lake}/IMG_5.MOV");
        Video($"{Harz}/IMG_5.MOV"); // clips of another phone with the same numbers
        Video($"{Harz}/IMG_2.MOV");
        await ScanAsync();
        var (live, video, lake2) = (await PhotoAsync($"{Lake}/IMG_5.jpg"), await PhotoAsync($"{Lake}/IMG_5.MOV"), await PhotoAsync($"{Lake}/IMG_2.jpg"));
        var clips = new[] { await PhotoAsync($"{Harz}/IMG_5.MOV"), await PhotoAsync($"{Harz}/IMG_2.MOV") };
        Task<long?> VideoOf(long photo) => WithDbAsync(db => db.Media.Where(m => m.Id == photo).Select(m => m.LiveVideoId).SingleAsync());
        Assert.Equal(video, await VideoOf(live));

        var step = (await MoveAsync(_anna.Id, await AlbumAsync(Harz), live, lake2)).Value!;
        Assert.Empty(step.Errors);
        Assert.Equal(video, await VideoOf(live));
        Assert.Null(await VideoOf(lake2));
        Assert.Equal(($"{Harz}/IMG_5 (2).jpg", $"{Harz}/IMG_5 (2).MOV"), (await PathAsync(live), await PathAsync(video)));
        Assert.Equal(0, await WithDbAsync(db => db.Media.CountAsync(m => clips.Contains(m.Id) && (m.Traits & MediaTraits.LiveVideo) != 0))); // still seen in the album

        Assert.Equal(2, (await UndoAsync(_anna.Id, step)).Value.Moved);
        Assert.Equal(($"{Lake}/IMG_5.jpg", $"{Lake}/IMG_5.MOV", $"{Lake}/IMG_2.jpg"), (await PathAsync(live), await PathAsync(video), await PathAsync(lake2)));
        Assert.Equal(video, await VideoOf(live));
    }

    [DbFact]
    public async Task A_merge_takes_an_album_inside_along_whatever_its_name()
    {
        // two spaces: a scan takes the name as it is, MatPhoto would not give it
        Picture(Path.Combine(Photos, Lake, "Tag  2", "IMG_3.jpg"), "#aa4040-#20a0a0", new DateTime(2024, 7, 15, 10, 0, 0));
        await ScanAsync();
        var (_, last, errors) = await MergeAsync(await AlbumAsync(Lake), await AlbumAsync(Harz));
        Assert.Empty(errors);
        Assert.False(last.Stays);
        Assert.True(Exists($"{Harz}/Tag  2/IMG_3.jpg"));
        Assert.False(Directory.Exists(Path.Combine(Photos, Lake)));
    }

    [DbFact]
    public async Task Emptying_the_trash_deletes_only_what_the_page_counted()
    {
        var (lake1, lake2, harz1) = (await PhotoAsync($"{Lake}/IMG_1.jpg"), await PhotoAsync($"{Lake}/IMG_2.jpg"), await PhotoAsync($"{Harz}/IMG_1.jpg"));
        await WithDbAsync(db => MediaActions.TrashAsync(db, Connections, _anna.Id, [lake1, lake2]));
        var page = await WithDbAsync(db => TrashService.PageAsync(db, _anna.Id, 1, 48));
        Assert.Equal(2, page.CanEmpty);
        await WithDbAsync(db => MediaActions.TrashAsync(db, Connections, _anna.Id, [harz1])); // on another device, while the page asks "delete 2 photos for good?"
        string TrashFile(long photo) => WithDbAsync(db => db.TrashItems.Where(t => t.MediaId == photo).Select(t => t.TrashPath).SingleAsync()).GetAwaiter().GetResult();
        var (later, back) = (TrashFile(harz1), TrashFile(lake2));

        // and one is put back while the emptying waits for the storage: its file is not the trash's any more
        Task<(int Deleted, IReadOnlyList<string> Errors)> emptying;
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            using (await LibraryChanges.BeginAsync(db, _family.Id, CancellationToken.None))
            {
                emptying = WithDbAsync(other => TrashService.EmptyAllAsync(other, Connections, _anna.Id, page.Newest));
                await Task.Delay(500);
                Assert.True(Exists(back));
                await db.TrashItems.Where(t => t.MediaId == lake2).ExecuteDeleteAsync();
            }
        }

        var (deleted, errors) = await emptying;
        Assert.Equal((1, 0), (deleted, errors.Count));
        Assert.True(Exists(back));
        Assert.True(Exists(later));
        Assert.Equal(1, (await WithDbAsync(db => TrashService.RestorePhotosAsync(db, Connections, _anna.Id, [harz1]))).Restored);

        // a file that cannot be deleted stays listed, and the person hears which one
        await WithDbAsync(async db =>
        {
            db.TrashItems.Add(new TrashItem { StorageId = _family.Id, OriginalPath = "x.jpg", TrashPath = "../x.jpg", FileName = "x.jpg" });
            return await db.SaveChangesAsync();
        });
        (deleted, errors) = await WithDbAsync(db => TrashService.EmptyAllAsync(db, Connections, _anna.Id, long.MaxValue));
        Assert.Equal(0, deleted);
        Assert.StartsWith("x.jpg: ", Assert.Single(errors), StringComparison.Ordinal);
    }

    [DbFact]
    public async Task What_cannot_be_put_back_waits_in_the_trash_with_its_record_and_is_named()
    {
        var (lake1, harz1) = (await PhotoAsync($"{Lake}/IMG_1.jpg"), await PhotoAsync($"{Harz}/IMG_1.jpg"));
        await WithDbAsync(db => LibraryService.SetFavoriteAsync(db, _anna.Id, [lake1], true));
        await WithDbAsync(db => MarkService.SetAsync(db, Connections, _anna.Id, lake1, null, new PhotoMarks { Rating = 4 }, null));
        await WithDbAsync(db => MediaActions.TrashAsync(db, Connections, _anna.Id, [lake1, harz1]));

        // the storage refuses the sidecar: the photo does not go back without its record
        var blocked = Path.Combine(Photos, Lake, "IMG_1.jpg.xmp");
        Directory.CreateDirectory(blocked);
        var (restored, errors) = await WithDbAsync(db => TrashService.RestorePhotosAsync(db, Connections, _anna.Id, [lake1, harz1]));
        Assert.Equal(1, restored);
        Assert.StartsWith("IMG_1.jpg: ", Assert.Single(errors), StringComparison.Ordinal);
        Assert.False(Exists($"{Lake}/IMG_1.jpg"));

        // the next try brings it back as it was
        Directory.Delete(blocked);
        Assert.Equal(1, (await WithDbAsync(db => TrashService.RestorePhotosAsync(db, Connections, _anna.Id, [lake1]))).Restored);
        await ScanAsync();
        Assert.Equal((lake1, 4), await WithDbAsync(async db => (await db.Media.Where(m => m.Path == $"{Lake}/IMG_1.jpg").Select(m => new { m.Id, m.Rating }).SingleAsync()) is var m ? (m.Id, m.Rating) : default));
        Assert.True(await WithDbAsync(db => db.Favorites.AnyAsync(f => f.UserId == _anna.Id && f.MediaId == lake1)));
    }

    [DbFact]
    public async Task An_empty_album_stays_in_the_list_at_its_date()
    {
        var (id, errors) = await WithDbAsync(db => AlbumService.CreateAsync(db, Connections, Options, _anna.Id, new AlbumInput(_family.Id, null, new DateOnly(2024, 12, 24), "Weihnachten", null, null)));
        Assert.Empty(errors);
        await ScanAsync();
        var list = await WithDbAsync(db => AlbumService.ListAsync(db, _anna.Id, new AlbumCriteria(null, _family.Id, null, "date", true, 1, 48)));
        Assert.Equal([Harz, "2024.12.24 Weihnachten", Lake, Attic], list.Items.Select(a => a.Path).OrderBy(p => p == Attic));
        Assert.Equal(1, list.Items.ToList().FindIndex(a => a.Id == id)); // between the albums of 2025 and of the summer
        Assert.Equal(0, list.Items[1].TotalCount);
        Assert.Contains((await WithDbAsync(db => AlbumService.ListAsync(db, _anna.Id, new AlbumCriteria(null, null, 2024, "date", false, 1, 48)))).Items, a => a.Id == id);
        Assert.DoesNotContain((await WithDbAsync(db => AlbumService.ListAsync(db, _anna.Id, new AlbumCriteria(null, null, 2025, "date", true, 1, 48)))).Items, a => a.Id == id);
    }

    [DbFact]
    public async Task The_trash_shows_what_went_puts_it_back_and_empties_only_for_an_editor()
    {
        var (lake1, harz1) = (await PhotoAsync($"{Lake}/IMG_1.jpg"), await PhotoAsync($"{Harz}/IMG_1.jpg"));
        await WithDbAsync(db => MediaActions.TrashAsync(db, Connections, _anna.Id, [lake1, harz1]));
        var page = await WithDbAsync(db => TrashService.PageAsync(db, _anna.Id, 1, 48));
        Assert.Equal((2, 2), (page.Total, page.CanEmpty));
        Assert.Contains(page.Items, r => r is { FileName: "IMG_1.jpg", Album: "2024.07.14 Gardasee", CanRestore: true, Hash.Length: > 0 });
        var theirs = await WithDbAsync(db => TrashService.PageAsync(db, _ben.Id, 1, 48));
        Assert.Equal((2, 0), (theirs.Total, theirs.CanEmpty));
        Assert.All(theirs.Items, r => Assert.False(r.CanRestore));

        // Ben neither puts back nor empties
        Assert.Equal(0, (await WithDbAsync(db => TrashService.RestorePhotosAsync(db, Connections, _ben.Id, [lake1]))).Restored);
        Assert.Equal(0, (await WithDbAsync(db => TrashService.EmptyAllAsync(db, Connections, _ben.Id, page.Newest))).Deleted);
        Assert.Equal(2, await WithDbAsync(db => db.TrashItems.CountAsync()));

        // "Rückgängig" by the photo, then the rest for good
        var (restored, errors) = await WithDbAsync(db => TrashService.RestorePhotosAsync(db, Connections, _anna.Id, [lake1]));
        Assert.Equal((1, 0), (restored, errors.Count));
        Assert.True(Exists($"{Lake}/IMG_1.jpg"));
        Assert.Equal(1, (await WithDbAsync(db => TrashService.EmptyAllAsync(db, Connections, _anna.Id, page.Newest))).Deleted);
        Assert.Equal(0, (await WithDbAsync(db => TrashService.PageAsync(db, _anna.Id, 1, 48))).Total);
        Assert.True(Exists($"{Lake}/IMG_1.jpg") && Exists($"{Lake}/IMG_2.jpg"));
    }
}
