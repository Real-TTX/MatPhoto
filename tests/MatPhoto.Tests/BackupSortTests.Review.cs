using System.Text.Json;
using MatPhoto.Data;
using MatPhoto.Services.Apps;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Tests;

/// <summary>The review of an import as the apps and the page use it: a Live Photo is one thing, two devices, albums by their path, what came of it.</summary>
public sealed partial class BackupSortTests
{
    /// <summary>What waits, analysed and in its review.</summary>
    private async Task<Guid> ReviewAsync()
    {
        var token = (await SortAsync()).Value!.Token;
        await Worker.RunAsync(await SessionAsync(token), CancellationToken.None);
        return token;
    }

    private Task<long> SessionAsync(Guid token) => DbAsync(db => db.ImportSessions.Where(s => s.Token == token).Select(s => s.Id).SingleAsync());

    private Task<ImportItem> ItemAsync(string name) => DbAsync(db => db.ImportItems.AsNoTracking().Where(i => i.FileName == name).OrderByDescending(i => i.Id).FirstAsync());

    private Task<ApiImport?> ImportAsync(Guid token) => DbAsync(db => AppLibrary.ImportAsync(db, _anna.Id, token.ToString("n")));

    private static T Read<T>(object body) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(body), JsonSerializerOptions.Web)!;

    private Task<LibraryChange<ApiImport>> DecideAsync(Guid token, object body)
        => DbAsync(db => AppLibrary.DecideImportAsync(db, _anna.Id, token.ToString("n"), Read<ApiImportDecision>(body)));

    private Task<LibraryChange<ApiImport>> MoveAsync(Guid token, object body)
        => DbAsync(db => AppLibrary.MoveImportAsync(db, _anna.Id, token.ToString("n"), Read<JsonElement>(body)));

    private Task<LibraryChange<ApiImport>> MergeAsync(Guid token, object body)
        => DbAsync(db => AppLibrary.MergeImportAsync(db, _anna.Id, token.ToString("n"), Read<JsonElement>(body)));

    /// <summary>Starts the review with these decisions and runs it to its end.</summary>
    private async Task RunAsync(Guid token, object body)
    {
        var started = await DecideAsync(token, body);
        Assert.True(started.Ok, started.Message);
        await Worker.RunAsync(await SessionAsync(token), CancellationToken.None);
    }

    // ---- a Live Photo is one thing -----------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_live_photo_moves_with_its_video_whichever_of_the_two_an_app_names()
    {
        await LiveAsync("a", "IMG_0001", new DateTime(2025, 3, 1, 10, 0, 0));
        await LiveAsync("b", "IMG_0002", new DateTime(2025, 3, 2, 10, 0, 0));
        await StoreAsync("c", "photo", "IMG_0003.JPG", new DateTime(2025, 3, 3, 10, 0, 0));
        var token = await ReviewAsync();
        var (photo, video) = (await ItemAsync("IMG_0001.JPG"), await ItemAsync("IMG_0002.MOV"));
        Assert.True((await MoveAsync(token, new { items = new[] { photo.Id.ToString() }, name = "Oma" })).Ok);
        Assert.True((await MoveAsync(token, new { items = new[] { video.Id.ToString() }, name = "Opa" })).Ok);
        Assert.Equal((await ItemAsync("IMG_0001.JPG")).ImportGroupId, (await ItemAsync("IMG_0001.MOV")).ImportGroupId);
        Assert.Equal((await ItemAsync("IMG_0002.JPG")).ImportGroupId, (await ItemAsync("IMG_0002.MOV")).ImportGroupId);
        await RunAsync(token, new { start = true });
        Assert.Equal(["2025.03 Everyday/IMG_0003.JPG", "Oma/IMG_0001.JPG", "Oma/IMG_0001.MOV", "Opa/IMG_0002.JPG", "Opa/IMG_0002.MOV"], Files());
    }

    [DbFact]
    public async Task The_fate_of_a_live_photo_is_that_of_its_video_and_one_sent_for_the_video_alone_takes_no_photo_away()
    {
        await LiveAsync("a", "IMG_0001", new DateTime(2025, 3, 1, 10, 0, 0));
        await LiveAsync("b", "IMG_0002", new DateTime(2025, 3, 2, 10, 0, 0));
        await LiveAsync("c", "IMG_0003", new DateTime(2025, 3, 3, 10, 0, 0));
        await LiveAsync("d", "IMG_0004", new DateTime(2025, 3, 4, 10, 0, 0));
        var token = await ReviewAsync();
        async Task<object> Fate(string name, string? fate) => new { id = (await ItemAsync(name)).Id.ToString(), fate };
        await RunAsync(token, new
        {
            items = new[] { await Fate("IMG_0001.JPG", "discard"), await Fate("IMG_0002.JPG", "skip"), await Fate("IMG_0003.MOV", "discard"), await Fate("IMG_0004.JPG", "import"), await Fate("IMG_0004.MOV", "discard") },
            start = true,
        });
        Assert.Equal(["2025.03 Everyday/IMG_0003.JPG", "2025.03 Everyday/IMG_0003.MOV", "2025.03 Everyday/IMG_0004.JPG", "2025.03 Everyday/IMG_0004.MOV",
            "Imports/Backup Anna iPhone/2025/2025.03/IMG_0002.JPG", "Imports/Backup Anna iPhone/2025/2025.03/IMG_0002.MOV"], Files());
        Assert.Equal(2, Directory.GetFiles(Path.Combine(Photos, MediaFormats.TrashFolder), "IMG_0001.*", SearchOption.AllDirectories).Length);

        // the result counts photos as the review and what waits do: a Live Photo is one ("1 importiert · 231 warten weiter" beside 182 photos waiting)
        var done = (await DbAsync(db => ImportService.GetAsync(db, _anna.Id, token)))!;
        Assert.Equal((ImportState.Done, 4, 2, 1, 1, 0), (done.State, done.TotalCount, done.ImportedCount, done.DiscardedCount, done.Waiting, done.FailedCount));
        var row = await WaitingAsync();
        Assert.Equal(done.Waiting, row.Count);
    }

    [DbFact]
    public async Task The_apps_get_a_live_photo_once_and_a_review_of_before_with_its_halves_apart_is_put_together()
    {
        await LiveAsync("a", "IMG_0001", new DateTime(2025, 3, 1, 10, 0, 0));
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2025, 3, 2, 10, 0, 0));
        await StoreAsync("c", "video", "IMG_0002.MOV", new DateTime(2025, 3, 2, 11, 0, 0));
        var token = await ReviewAsync();
        var group = Assert.Single((await ImportAsync(token))!.Groups);
        Assert.Equal([("IMG_0001.JPG", true), ("IMG_0002.JPG", false), ("IMG_0002.MOV", false)], group.Items.Select(i => (i.FileName, i.Live)));
        Assert.Equal(3, group.ItemCount);

        // the video in a group of its own, discarded there: what a review of before may hold
        await DbAsync(async db =>
        {
            var video = await db.ImportItems.SingleAsync(i => i.FileName == "IMG_0001.MOV");
            var alone = new ImportGroup { ImportSessionId = video.ImportSessionId, Name = "Videos", Position = 2, Include = true, ItemCount = 1, Fate = ImportFate.Discard };
            db.ImportGroups.Add(alone);
            await db.SaveChangesAsync();
            video.ImportGroupId = alone.Id;
            return await db.SaveChangesAsync();
        });
        Assert.Equal(3, Assert.Single((await ImportAsync(token))!.Groups).Items.Count);
        await RunAsync(token, new { start = true });
        Assert.Equal(["2025.03 Everyday/IMG_0001.JPG", "2025.03 Everyday/IMG_0001.MOV", "2025.03 Everyday/IMG_0002.JPG"], Files().Where(f => f.EndsWith(".JPG", StringComparison.Ordinal) || f.Contains("IMG_0001", StringComparison.Ordinal)));
        Assert.Single(Files(), f => f.StartsWith("2025.03 Everyday/IMG_0002", StringComparison.Ordinal) && f.EndsWith(".MOV", StringComparison.Ordinal));
    }

    [DbFact]
    public async Task An_album_no_scan_would_ever_read_is_refused()
    {
        var taken = new DateTime(2025, 3, 1, 10, 0, 0);
        await StoreAsync("a", "photo", "IMG_0001.JPG", taken);
        await DbAsync(db => db.Storages.ExecuteUpdateAsync(s => s.SetProperty(x => x.ExcludeFolders, "Privat; tmp")));
        var token = await ReviewAsync();
        var group = Assert.Single((await ImportAsync(token))!.Groups);
        foreach (var name in new[] { ".Geheim", "privat", "@eaDir" })
        {
            var refused = await DecideAsync(token, new { groups = new[] { new { id = group.Id, name } }, start = true });
            Assert.Equal((ChangeStatus.Invalid, MatPhoto.Localization.Text.T("Albums.Error.Folder")), (refused.Status, refused.Message));
        }

        Assert.Equal("review", (await ImportAsync(token))!.State);
        await RunAsync(token, new { groups = new[] { new { id = group.Id, name = "Privates" } }, start = true });
        Assert.True(File.Exists(OnDisk("Privates/IMG_0001.JPG")));
    }

    // ---- two devices -----------------------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_review_changed_on_another_device_meanwhile_is_refused_and_nothing_is_saved()
    {
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 1, 10, 0, 0));
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2025, 3, 2, 10, 0, 0));
        var token = await ReviewAsync();
        var first = (await ImportAsync(token))!;
        var group = Assert.Single(first.Groups);

        // the phone names the album, the browser still shows the old one
        var named = await DecideAsync(token, new { version = first.Version, groups = new[] { new { id = group.Id, name = "Oma" } } });
        Assert.True(named.Ok, named.Message);
        Assert.NotEqual(first.Version, named.Value!.Version);
        Assert.Equal(named.Value.Version, (await ImportAsync(token))!.Version);

        var photo = (await ItemAsync("IMG_0001.JPG")).Id.ToString();
        void Refused(LibraryChange<ApiImport> change)
        {
            Assert.Equal((ChangeStatus.Conflict, "version"), (change.Status, change.Field));
            Assert.Equal(MatPhoto.Localization.Text.T("Import.Error.Changed"), change.Message);
        }

        foreach (var version in new[] { first.Version, "0", "x", "99999999999999999999" })
        {
            Refused(await DecideAsync(token, new { version, groups = new[] { new { id = group.Id, name = "Opa" } }, start = true }));
            Refused(await MoveAsync(token, new { version, items = new[] { photo } }));
            Refused(await MergeAsync(token, new { version, group = group.Id, into = group.Id }));
        }

        var now = (await ImportAsync(token))!;
        Assert.Equal(("review", "Oma", named.Value.Version), (now.State, Assert.Single(now.Groups).Name, now.Version));

        // the one of now is taken, and an app that sends none works as always
        var moved = await MoveAsync(token, new { version = now.Version, items = new[] { photo }, name = "Tante" });
        Assert.True(moved.Ok, moved.Message);
        Assert.True((await MergeAsync(token, new { version = moved.Value!.Version, group = moved.Value.Groups[1].Id, into = moved.Value.Groups[0].Id })).Ok);
        Assert.True((await DecideAsync(token, new { groups = new[] { new { id = group.Id, name = "Onkel" } } })).Ok);
    }

    // ---- the album of a group ------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_group_goes_into_any_album_the_person_may_change_named_by_its_path_and_the_albums_used_last_are_offered()
    {
        Directory.CreateDirectory(Path.Combine(Photos, "2010 Hochzeit"));
        Directory.CreateDirectory(Path.Combine(Photos, "2011 Taufe"));
        await File.WriteAllBytesAsync(Path.Combine(Photos, "2010 Hochzeit", "a.jpg"), Jpeg(new DateTime(2010, 5, 1), true));
        await File.WriteAllBytesAsync(Path.Combine(Photos, "2011 Taufe", "b.jpg"), Jpeg(new DateTime(2011, 5, 1), true));
        await ScanAsync();
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 1, 10, 0, 0));
        var token = await ReviewAsync();
        var review = (await ImportAsync(token))!;
        Assert.Empty(review.AlbumChoices);
        var group = Assert.Single(review.Groups).Id;
        object Into(object? album) => new { groups = new[] { new { id = group, existingAlbum = album } } };
        var library = _storage.Id.ToString();

        // nobody's album, an empty place, another library
        foreach (var no in new object[] { new { library, path = "2012 Nichts" }, new { library, path = "" }, new { library = "999", path = "2010 Hochzeit" }, new { library }, "x", new { id = "999" } })
        {
            var refused = await DecideAsync(token, Into(no));
            Assert.Equal((ChangeStatus.Invalid, "group:" + group), (refused.Status, refused.Field));
        }

        var chosen = await DecideAsync(token, Into(new { library, path = "2010 Hochzeit" }));
        Assert.True(chosen.Ok, chosen.Message);
        var album = Assert.Single(chosen.Value!.Groups).ExistingAlbum!;
        Assert.Equal((library, "2010 Hochzeit"), (album.Library, album.Path));
        Assert.Equal(album.Path, Assert.Single((await DecideAsync(token, Into(album.Id))).Value!.Groups).ExistingAlbum!.Path);
        Assert.Equal(album.Path, Assert.Single((await DecideAsync(token, Into(album))).Value!.Groups).ExistingAlbum!.Path);
        await RunAsync(token, new { groups = new[] { new { id = group, existingAlbum = new { library, path = "2010 Hochzeit" } } }, start = true });
        Assert.Contains("2010 Hochzeit/IMG_0001.JPG", Files());

        // an album a photo was moved into, and the one of the last import: offered for a photo of quite another time
        await ScanAsync();
        await DbAsync(async db => (await MediaActions.MoveAsync(db, Connections, _anna.Id, _storage.Id, [await db.Media.Where(m => m.FileName == "a.jpg").Select(m => m.Id).SingleAsync()], "2011 Taufe")).Ok);
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2025, 9, 1, 10, 0, 0));
        Assert.Equal([("2010 Hochzeit", true), ("2011 Taufe", true)], (await ImportAsync(await ReviewAsync()))!.AlbumChoices.Select(c => (c.Path, c.Recent)).Order());

        // an album of a library they may only see
        await DbAsync(db => db.StorageAccess.ExecuteUpdateAsync(u => u.SetProperty(a => a.Role, AccessRole.Viewer)));
        Assert.Equal(ChangeStatus.Invalid, (await DecideAsync((await DbAsync(db => db.ImportSessions.Where(s => s.State == ImportState.Review).Select(s => s.Token).SingleAsync())),
            new { groups = new[] { new { id = (await ItemAsync("IMG_0002.JPG")).ImportGroupId.ToString(), existingAlbum = new { library, path = "2010 Hochzeit" } } } })).Status);
    }

    // ---- what came of it ------------------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task An_album_folder_that_cannot_be_made_fails_only_its_own_photos_and_the_result_names_the_albums()
    {
        await LiveAsync("a", "IMG_0001", new DateTime(2025, 3, 1, 10, 0, 0));
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2025, 3, 2, 10, 0, 0));
        await StoreAsync("c", "photo", "IMG_0003.JPG", new DateTime(2025, 3, 3, 10, 0, 0));
        var token = await ReviewAsync();
        await MoveAsync(token, new { items = new[] { (await ItemAsync("IMG_0001.JPG")).Id.ToString() }, name = "Oma" });
        await MoveAsync(token, new { items = new[] { (await ItemAsync("IMG_0002.JPG")).Id.ToString() }, name = "Opa" });

        // a file lies where the folder of the first group should be
        await File.WriteAllTextAsync(Path.Combine(Photos, "Oma"), "no folder");
        await RunAsync(token, new { start = true });

        var done = (await ImportAsync(token))!;
        Assert.Equal("done", done.State);
        Assert.Equal([("2025.03 Everyday", 1), ("Opa", 1)], done.Albums!.Select(a => (a.Path, a.Count)).Order());
        Assert.All(done.Albums!, a => Assert.Equal((_storage.Id.ToString(), a.Path), (a.Library, a.Name)));
        var failed = Assert.Single(done.Failures!);
        Assert.Equal(("IMG_0001.JPG", true), (failed.FileName, failed.Live));
        Assert.False(string.IsNullOrEmpty(failed.Error));

        // both halves wait where they were, for another try
        Assert.Equal(2, Files().Count(f => f.StartsWith("Imports/", StringComparison.Ordinal) && f.Contains("IMG_0001", StringComparison.Ordinal)));
        File.Delete(Path.Combine(Photos, "Oma"));
        await RunAsync(await ReviewAsync(), new { start = true });
        Assert.Equal(["2025.03 Everyday/IMG_0001.JPG", "2025.03 Everyday/IMG_0001.MOV"], Files().Where(f => f.Contains("IMG_0001", StringComparison.Ordinal)));
    }
}
