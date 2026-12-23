using ImageMagick;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services;
using MatPhoto.Services.Apps;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MatPhoto.Tests;

/// <summary>
/// The library against a real PostgreSQL and a folder of photos: the scan makes albums and records, finds moved, changed and removed files, the business layer shows
/// a person only the storages they may see, albums are renamed on the disk, duplicates and lists work.
/// </summary>
public sealed class LibraryDbTests : IAsyncLifetime
{
    private readonly Saving _saving = new();
    private TestDatabase? _database;
    private TempFolder? _folder;
    private ServiceProvider? _services;
    private string Photos => Path.Combine(_folder!.Root, "photos");

    public async Task InitializeAsync()
    {
        if (TestDatabase.Admin is null)
        {
            return;
        }

        _database = await TestDatabase.CreateAsync();
        _folder = new TempFolder();
        Directory.CreateDirectory(Photos);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataDirectory"] = Path.Combine(_folder.Root, "data"),
            ["StorageRoot"] = _folder.Root,
        }).Build();
        var connection = _database.Db.Database.GetConnectionString();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDataProtection();
        services.AddHttpClient();
        services.AddHttpContextAccessor();
        services.AddScoped<CurrentUser>();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connection).AddInterceptors(_saving));
        services.AddSingleton<StorageConnections>();
        services.AddSingleton<LibrarySettings>();
        services.AddSingleton<ThumbnailCache>();
        services.AddSingleton<VideoTools>();
        services.AddSingleton<MediaIndexer>();
        services.AddSingleton<LibraryScanner>();
        services.AddSingleton<ImportWorker>();
        _services = services.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        if (_database is not null)
        {
            await _database.DisposeAsync();
        }

        _folder?.Dispose();
    }

    private static void Picture(string file, string colours, DateTime taken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var image = new MagickImage($"plasma:{colours}", 640, 480);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.DateTimeOriginal, taken.ToString("yyyy:MM:dd HH:mm:ss"));
        image.SetProfile(exif);
        image.Write(file);
    }

    private async Task<(Storage Storage, User Anna, User Ben)> SetUpAsync()
    {
        var db = _database!.Db;
        var anna = await _database.AddUserAsync("Anna");
        var ben = await _database.AddUserAsync("Ben");
        var storage = new Storage { Name = "NAS", Kind = StorageKind.Local, RootPath = Photos, ForEveryone = false, IsLibrary = true };
        db.Storages.Add(storage);
        await db.SaveChangesAsync();
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = storage.Id, UserId = anna.Id, Role = AccessRole.Editor });
        await db.SaveChangesAsync();

        Picture(Path.Combine(Photos, "2023.11.09 Hochzeit Julius", "IMG_1.jpg"), "#ff8040-#2040a0", new DateTime(2023, 11, 9, 14, 0, 0));
        Picture(Path.Combine(Photos, "2023.11.09 Hochzeit Julius", "IMG_2.jpg"), "#20a040-#a02080", new DateTime(2023, 11, 9, 15, 0, 0));
        Picture(Path.Combine(Photos, "2024", "2024.07.14 Gardasee", "PXL_1.jpg"), "#4060ff-#ffe020", new DateTime(2024, 7, 14, 10, 0, 0));
        Directory.CreateDirectory(Path.Combine(Photos, "@eaDir"));
        Picture(Path.Combine(Photos, "@eaDir", "SYNOPHOTO_THUMB.jpg"), "#000000-#ffffff", new DateTime(2020, 1, 1));
        return (storage, anna, ben);
    }

    private Task<ScanProgress> ScanAsync(long storageId) => _services!.GetRequiredService<LibraryScanner>().ScanAsync(storageId, CancellationToken.None);

    [DbFact]
    public async Task A_scan_makes_the_albums_and_a_person_sees_only_their_storages()
    {
        var (storage, anna, ben) = await SetUpAsync();
        var progress = await ScanAsync(storage.Id);
        Assert.Equal("done", progress.Phase);
        Assert.Equal(3, progress.Files);
        Assert.Equal(0, progress.Failed);

        var db = _database!.Db;
        db.ChangeTracker.Clear();
        var albums = await db.Albums.OrderBy(a => a.Path).ToListAsync();
        Assert.Equal(["2023.11.09 Hochzeit Julius", "2024/2024.07.14 Gardasee"], albums.Select(a => a.Path));
        Assert.Equal(new DateOnly(2023, 11, 9), albums[0].AlbumDate);
        Assert.Equal("Hochzeit Julius", albums[0].Title);
        Assert.Equal(2, albums[0].MediaCount);
        Assert.All(await db.Media.ToListAsync(), m => Assert.Equal(ThumbState.Ready, m.ThumbState));

        var buckets = await LibraryService.BucketsAsync(db, anna.Id, MediaScope.All);
        Assert.Equal(["2024-07", "2023-11"], buckets!.Select(b => b.Key));
        Assert.Empty((await LibraryService.BucketsAsync(db, ben.Id, MediaScope.All))!);
        Assert.Null(await LibraryService.BucketsAsync(db, ben.Id, new MediaScope("album", albums[0].Id)));
        var media = await db.Media.FirstAsync();
        Assert.Null(await LibraryService.DetailAsync(db, ben.Id, media.Id));
        Assert.NotNull(await LibraryService.DetailAsync(db, anna.Id, media.Id));
        Assert.Equal(0, await LibraryService.SetFavoriteAsync(db, ben.Id, [media.Id], true));
    }

    [DbFact]
    public async Task Places_are_shown_in_the_language_of_the_person_and_found_by_their_German_names()
    {
        var (storage, anna, _) = await SetUpAsync();
        await ScanAsync(storage.Id);
        var db = _database!.Db;

        // the places as the scan stores them: the names of GeoNames (the wedding in Munich, the lake near Bussolengo)
        await db.Media.Where(m => m.FileName.StartsWith("IMG_")).ExecuteUpdateAsync(u => u.SetProperty(m => m.City, "Munich").SetProperty(m => m.Region, "Bavaria")
            .SetProperty(m => m.Country, "Germany").SetProperty(m => m.CountryCode, "DE").SetProperty(m => m.Latitude, 48.1374).SetProperty(m => m.Longitude, 11.5755));
        await db.Media.Where(m => m.FileName == "PXL_1.jpg").ExecuteUpdateAsync(u => u.SetProperty(m => m.City, "Bussolengo").SetProperty(m => m.Region, "Veneto")
            .SetProperty(m => m.Country, "Italy").SetProperty(m => m.CountryCode, "IT"));
        var wedding = await db.Media.Where(m => m.FileName == "IMG_1.jpg").Select(m => m.Id).SingleAsync();
        db.ChangeTracker.Clear();

        // the search finds them by the stored names and by the German ones, in either language of the interface
        async Task<int> FoundAsync(string text) => (await LibraryService.BucketsAsync(db, anna.Id, MediaScope.Parse("search:" + text)))!.Sum(b => b.Count);
        foreach (var language in new[] { "de", "en" })
        {
            var before = System.Globalization.CultureInfo.CurrentUICulture;
            System.Globalization.CultureInfo.CurrentUICulture = Languages.UiCulture(language);
            try
            {
                Assert.Equal(2, await FoundAsync("München"));
                Assert.Equal(2, await FoundAsync("münch"));
                Assert.Equal(2, await FoundAsync("Munich"));
                Assert.Equal(2, await FoundAsync("Bayern"));
                Assert.Equal(2, await FoundAsync("Deutschland"));
                Assert.Equal(2, await FoundAsync("münchen 2023"));
                Assert.Equal(0, await FoundAsync("münchen 2024"));
                Assert.Equal(1, await FoundAsync("Venetien"));
                Assert.Equal(1, await FoundAsync("Italien"));
                Assert.Equal(1, await FoundAsync("Bussolengo"));
                Assert.Equal(0, await FoundAsync("Mailand"));
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentUICulture = before;
            }
        }

        // Explore and the viewer: German names for German, the stored ones for English; the keys stay those of what is stored
        var (german, germanPlace) = await InAsync("de", async () => (await LibraryService.ExploreAsync(db, anna.Id), Place(await LibraryService.DetailAsync(db, anna.Id, wedding))));
        Assert.Equal([("place:DE/Munich", "München", "Deutschland", 2), ("place:IT/Bussolengo", "Bussolengo", "Italien", 1)],
            german.Places.Select(c => (c.Scope, c.Title, c.Subtitle, c.Count)));
        Assert.Equal([("place:DE", "Deutschland"), ("place:IT", "Italien")], german.Countries.Select(c => (c.Scope, c.Title)));
        Assert.Equal(("München, Bayern, Deutschland", "/Explore/View?scope=place%3ADE%2FMunich"), germanPlace);
        var (english, englishPlace) = await InAsync("en", async () => (await LibraryService.ExploreAsync(db, anna.Id), Place(await LibraryService.DetailAsync(db, anna.Id, wedding))));
        Assert.Equal([("place:DE/Munich", "Munich", "Germany"), ("place:IT/Bussolengo", "Bussolengo", "Italy")], english.Places.Select(c => (c.Scope, c.Title, c.Subtitle)));
        Assert.Equal(["Germany", "Italy"], english.Countries.Select(c => c.Title));
        Assert.Equal(("Munich, Bavaria, Germany", "/Explore/View?scope=place%3ADE%2FMunich"), englishPlace);
        Assert.Equal(2, (await LibraryService.BucketsAsync(db, anna.Id, MediaScope.Parse("place:DE/Munich")))!.Sum(b => b.Count));

        // a country another dump of GeoNames spells otherwise is still one card
        await db.Media.Where(m => m.Id == wedding).ExecuteUpdateAsync(u => u.SetProperty(m => m.Country, "Federal Republic of Germany"));
        var respelt = await InAsync("de", () => LibraryService.ExploreAsync(db, anna.Id));
        Assert.Equal([("place:DE/Munich", "München", 2)], respelt.Places.Where(c => c.Scope.StartsWith("place:DE")).Select(c => (c.Scope, c.Title, c.Count)));
        Assert.Equal([("place:DE", "Deutschland", 2)], respelt.Countries.Where(c => c.Scope == "place:DE").Select(c => (c.Scope, c.Title, c.Count)));

        // nothing stored changed
        Assert.Equal(["Bussolengo", "Munich", "Munich"], await db.Media.OrderBy(m => m.City).Select(m => m.City!).ToListAsync());
    }

    [DbFact]
    public async Task The_suggestions_of_the_search_and_the_viewer_name_a_place_in_the_language_of_the_person()
    {
        var (storage, anna, ben) = await SetUpAsync();
        await ScanAsync(storage.Id);
        var db = _database!.Db;

        // as the scan stores them: the wedding in Milan, the lake in Vienna – a region named as its town, "Wien" in German too
        await db.Media.Where(m => m.FileName.StartsWith("IMG_")).ExecuteUpdateAsync(u => u.SetProperty(m => m.City, "Milan").SetProperty(m => m.Region, "Lombardy")
            .SetProperty(m => m.Country, "Italy").SetProperty(m => m.CountryCode, "IT"));
        await db.Media.Where(m => m.FileName == "PXL_1.jpg").ExecuteUpdateAsync(u => u.SetProperty(m => m.City, "Vienna").SetProperty(m => m.Region, "Vienna")
            .SetProperty(m => m.Country, "Austria").SetProperty(m => m.CountryCode, "AT"));
        var (wedding, lake) = (await db.Media.Where(m => m.FileName == "IMG_1.jpg").Select(m => m.Id).SingleAsync(),
            await db.Media.Where(m => m.FileName == "PXL_1.jpg").Select(m => m.Id).SingleAsync());
        db.ChangeTracker.Clear();

        // the towns the search of the header bar suggests (/live/suggest): found by the German name and by the stored one in either language, named in the
        // person's, keyed and linked as stored
        Task<List<(string Key, string Title, string Country, int Count, string Href)>> SuggestedAsync(string language, string text, long? userId = null)
            => InAsync(language, async () => (await LibraryService.SuggestPlacesAsync(db, userId ?? anna.Id, text, 4)).Select(p => (p.Key, p.Title, p.Country, p.Count, p.Href)).ToList());
        var milan = ("IT/Milan", "Mailand", "Italien", 2, "/Explore/View?scope=place%3AIT%2FMilan");
        Assert.Equal([milan], await SuggestedAsync("de", "Mailand"));
        Assert.Equal([milan], await SuggestedAsync("de", "mail"));
        Assert.Equal([milan], await SuggestedAsync("de", "milan"));
        Assert.Equal([("IT/Milan", "Milan", "Italy", 2, milan.Item5)], await SuggestedAsync("en", "Mailand"));
        Assert.Equal([("IT/Milan", "Milan", "Italy", 2, milan.Item5)], await SuggestedAsync("en", "Milan"));
        Assert.Equal([("AT/Vienna", "Wien", "Österreich", 1, "/Explore/View?scope=place%3AAT%2FVienna")], await SuggestedAsync("de", "wien"));
        Assert.Empty(await SuggestedAsync("de", "München")); // no photo there
        Assert.Empty(await SuggestedAsync("de", "m")); // too short
        Assert.Empty(await SuggestedAsync("de", "Mailand", ben.Id)); // Ben sees none of Anna's storage

        // the viewer's line: the region named as its town left out in both languages, the link as stored
        var hrefVienna = "/Explore/View?scope=place%3AAT%2FVienna";
        Assert.Equal(("Wien, Österreich", hrefVienna), await InAsync("de", async () => Place(await LibraryService.DetailAsync(db, anna.Id, lake))));
        Assert.Equal(("Vienna, Austria", hrefVienna), await InAsync("en", async () => Place(await LibraryService.DetailAsync(db, anna.Id, lake))));
        Assert.Equal(("Mailand, Lombardei, Italien", "/Explore/View?scope=place%3AIT%2FMilan"),
            await InAsync("de", async () => Place(await LibraryService.DetailAsync(db, anna.Id, wedding))));
    }

    /// <summary>The place line of the viewer's info and its link.</summary>
    private static (string? Value, string? Href) Place(MediaDetail? detail)
    {
        var info = System.Text.Json.JsonSerializer.SerializeToElement(LibraryEndpoints.Describe(detail!, null, false, false));
        var row = info.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("icon").GetString() == "map-pin");
        return (row.GetProperty("value").GetString(), row.GetProperty("href").GetString());
    }

    private static async Task<T> InAsync<T>(string language, Func<Task<T>> action)
    {
        var before = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = Languages.UiCulture(language);
        try
        {
            return await action();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = before;
        }
    }

    [DbFact]
    public async Task The_administrator_who_adds_a_storage_may_import_into_it()
    {
        var db = _database!.Db;
        var admin = await _database.AddUserAsync("Ada", UserRole.Admin);
        var other = await _database.AddUserAsync("Otto", UserRole.Admin);
        Assert.Empty(await AlbumService.TargetsAsync(db, admin.Id));

        var input = new StorageInput("Alle", StorageKind.Local, Photos, null, null, null, null, null, false, null, null, false, false, false, null,
            IsReadOnly: false, IsActive: true, IsLibrary: true, ScanIntervalMinutes: 60, ExcludeFolders: null, Note: null);
        var (id, errors) = await StorageAdmin.SaveAsync(db, _services!.GetRequiredService<StorageConnections>(), admin.Id, null, input);
        Assert.Empty(errors);

        // a new storage is for everybody to look at (the default), and its maker is an Editor: the import is there at once
        Assert.Equal([id!.Value], (await AlbumService.TargetsAsync(db, admin.Id)).Select(g => g.Id));
        Assert.Empty(await AlbumService.TargetsAsync(db, other.Id));
        Assert.Equal(AccessRole.Viewer, (await StorageAccess.ListForPersonAsync(db, other.Id)).Single().Role);

        // saving it again adds nobody
        Assert.Empty((await StorageAdmin.SaveAsync(db, _services!.GetRequiredService<StorageConnections>(), other.Id, id, input)).Errors);
        Assert.Equal([admin.Id], await db.StorageAccess.Where(a => a.StorageId == id).Select(a => a.UserId).ToListAsync());
    }

    [DbFact]
    public async Task A_moved_file_keeps_its_record_and_a_removed_one_goes()
    {
        var (storage, anna, _) = await SetUpAsync();
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var moved = await db.Media.SingleAsync(m => m.FileName == "IMG_2.jpg");
        Assert.Equal(1, await LibraryService.SetFavoriteAsync(db, anna.Id, [moved.Id], true));

        Directory.CreateDirectory(Path.Combine(Photos, "2023.11.10 Party"));
        File.Move(Path.Combine(Photos, "2023.11.09 Hochzeit Julius", "IMG_2.jpg"), Path.Combine(Photos, "2023.11.10 Party", "IMG_2.jpg"));
        File.Delete(Path.Combine(Photos, "2023.11.09 Hochzeit Julius", "IMG_1.jpg"));
        var progress = await ScanAsync(storage.Id);
        Assert.Equal(1, progress.Removed);

        db.ChangeTracker.Clear();
        var again = await db.Media.SingleAsync(m => m.FileName == "IMG_2.jpg");
        Assert.Equal(moved.Id, again.Id);
        Assert.Equal("2023.11.10 Party/IMG_2.jpg", again.Path);
        Assert.True(await db.Favorites.AnyAsync(f => f.MediaId == moved.Id && f.UserId == anna.Id));
        Assert.Equal(2, await db.Media.CountAsync());
        Assert.Equal(0, (await db.Albums.SingleAsync(a => a.Name == "2023.11.09 Hochzeit Julius")).MediaCount);
    }

    [DbFact]
    public async Task An_album_is_renamed_on_the_disk_and_moved_to_the_trash_folder()
    {
        var (storage, anna, ben) = await SetUpAsync();
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var connections = _services!.GetRequiredService<StorageConnections>();
        var options = _services!.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        var album = await db.Albums.SingleAsync(a => a.Name == "2023.11.09 Hochzeit Julius");

        var (found, _) = await AlbumService.SaveAsync(db, connections, options, ben.Id, album.Id, new AlbumInput(storage.Id, null, new DateOnly(2023, 11, 9), "Hochzeit", null, null));
        Assert.False(found);

        var (ok, errors) = await AlbumService.SaveAsync(db, connections, options, anna.Id, album.Id, new AlbumInput(storage.Id, null, new DateOnly(2023, 11, 9), "Hochzeit von Julius", null, null));
        Assert.True(ok);
        Assert.Empty(errors);
        Assert.True(Directory.Exists(Path.Combine(Photos, "2023.11.09 Hochzeit von Julius")));
        db.ChangeTracker.Clear();
        Assert.All(await db.Media.Where(m => m.AlbumId == album.Id).ToListAsync(), m => Assert.StartsWith("2023.11.09 Hochzeit von Julius/", m.Path, StringComparison.Ordinal));

        var trashed = await AlbumService.DeleteAsync(db, connections, anna.Id, album.Id);
        Assert.True(trashed.Ok, trashed.Error);
        Assert.False(Directory.Exists(Path.Combine(Photos, "2023.11.09 Hochzeit von Julius")));
        Assert.Single(Directory.GetDirectories(Path.Combine(Photos, MediaFormats.TrashFolder)));
        Assert.Equal(1, await db.Media.CountAsync());
    }

    // ---- albums inside albums ---------------------------------------------------------------------------------------------------------------------

    /// <summary>The library of <see cref="SetUpAsync"/> with a day inside the Gardasee album and a year folder 2025 with an album and a note beside it, scanned.</summary>
    private async Task<(Storage Storage, User Anna, User Ben)> SetUpNestingAsync(bool top = false)
    {
        var set = await SetUpAsync();
        Picture(Path.Combine(Photos, "2024", "2024.07.14 Gardasee", "Tag 2", "PXL_2.jpg"), "#a0a0ff-#202020", new DateTime(2024, 7, 15, 9, 0, 0));
        Picture(Path.Combine(Photos, "2025", "2025.01.01 Neujahr", "IMG_3.jpg"), "#ffa0a0-#202020", new DateTime(2025, 1, 1, 0, 5, 0));
        await File.WriteAllTextAsync(Path.Combine(Photos, "2025", "Notiz.txt"), "bleibt");
        if (top)
        {
            Picture(Path.Combine(Photos, "IMG_TOP.jpg"), "#202020-#f0f0f0", new DateTime(2022, 5, 1, 12, 0, 0));
        }

        await ScanAsync(set.Storage.Id);
        return set;
    }

    private (StorageConnections Connections, LibraryOptions Options) AlbumTools()
        => (_services!.GetRequiredService<StorageConnections>(), _services!.GetRequiredService<LibrarySettings>().Reload(new SystemSetting()));

    private static string[] Fields((bool Found, List<FieldError> Errors) saved) => saved.Errors.Select(e => e.Field).ToArray();

    [DbFact]
    public async Task An_album_moves_into_another_album_with_everything_in_it_and_the_year_folder_it_emptied_goes()
    {
        var (storage, anna, ben) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Urlaube", null, null))).Errors);
        var gardasee = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee");
        var photos = await db.Media.AsNoTracking().Where(m => m.Path.StartsWith("2024/")).OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
        Assert.Equal(2, photos.Count);
        var into = new AlbumInput(storage.Id, "Urlaube", new DateOnly(2024, 7, 14), "Gardasee", null, null);
        Assert.False((await AlbumService.SaveAsync(db, connections, options, ben.Id, gardasee.Id, into)).Found);

        var (found, errors) = await AlbumService.SaveAsync(db, connections, options, anna.Id, gardasee.Id, into);
        Assert.True(found);
        Assert.Empty(errors);
        Assert.True(File.Exists(Path.Combine(Photos, "Urlaube", "2024.07.14 Gardasee", "PXL_1.jpg")));
        Assert.True(File.Exists(Path.Combine(Photos, "Urlaube", "2024.07.14 Gardasee", "Tag 2", "PXL_2.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "2024"))); // the year folder held nothing else
        db.ChangeTracker.Clear();
        Assert.Equal("Urlaube/2024.07.14 Gardasee", (await db.Albums.SingleAsync(a => a.Id == gardasee.Id)).Path);
        Assert.True(await db.Albums.AnyAsync(a => a.Path == "Urlaube/2024.07.14 Gardasee/Tag 2"));
        var moved = await db.Media.AsNoTracking().Where(m => photos.Contains(m.Id)).OrderBy(m => m.Id).ToListAsync();
        Assert.All(moved, m => Assert.StartsWith("Urlaube/2024.07.14 Gardasee/", m.Path, StringComparison.Ordinal));
        Assert.Equal(["move from 2024/2024.07.14 Gardasee"], await db.Activities.Where(a => a.AlbumId == gardasee.Id).Select(a => a.Detail).ToListAsync());

        // a scan finds every photo where it is now, with its record
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
        db.ChangeTracker.Clear();
        Assert.Equal(photos, await db.Media.Where(m => m.Path.StartsWith("Urlaube/")).OrderBy(m => m.Id).Select(m => m.Id).ToListAsync());

        // a year folder with anything else in it stays; so does an album the album left, even when it is empty now
        var neujahr = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2025/2025.01.01 Neujahr");
        var (leer, _) = await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Leer", null, null));
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, neujahr.Id, new AlbumInput(storage.Id, "Leer", new DateOnly(2025, 1, 1), "Neujahr", null, null))).Errors);
        Assert.True(File.Exists(Path.Combine(Photos, "2025", "Notiz.txt")));
        Assert.True(File.Exists(Path.Combine(Photos, "Leer", "2025.01.01 Neujahr", "IMG_3.jpg")));
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, neujahr.Id, new AlbumInput(storage.Id, "/", new DateOnly(2025, 1, 1), "Neujahr", null, null))).Errors);
        Assert.True(File.Exists(Path.Combine(Photos, "2025.01.01 Neujahr", "IMG_3.jpg")));
        Assert.True(Directory.Exists(Path.Combine(Photos, "Leer")));
        Assert.True(await db.Albums.AnyAsync(a => a.Id == leer && a.Path == "Leer"));
    }

    [DbFact]
    public async Task A_save_moves_and_renames_in_one_step_and_refuses_what_cannot_be()
    {
        var (storage, anna, _) = await SetUpNestingAsync(top: true);
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        var (urlaube, _) = await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Urlaube", null, null));
        var hochzeit = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2023.11.09 Hochzeit Julius");

        // another name and another place at once: one move
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, hochzeit.Id,
            new AlbumInput(storage.Id, "Urlaube", new DateOnly(2023, 11, 9), "Hochzeit von Julius", "Schön war's", null))).Errors);
        Assert.True(File.Exists(Path.Combine(Photos, "Urlaube", "2023.11.09 Hochzeit von Julius", "IMG_1.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "2023.11.09 Hochzeit Julius")));
        db.ChangeTracker.Clear();
        var changed = await db.Albums.SingleAsync(a => a.Id == hochzeit.Id);
        Assert.Equal(("Urlaube/2023.11.09 Hochzeit von Julius", "2023.11.09 Hochzeit von Julius", "Hochzeit von Julius", "Schön war's"),
            (changed.Path, changed.Name, changed.Title, changed.Description));
        Assert.Equal(["move from 2023.11.09 Hochzeit Julius"], await db.Activities.Where(a => a.AlbumId == hochzeit.Id).Select(a => a.Detail).ToListAsync());

        // not into itself or below itself, not into a folder no scan enters, not out of the storage: the field "lies in"
        var self = new AlbumInput(storage.Id, "Urlaube", null, "Urlaube", null, null);
        Assert.Equal(["ParentFolder"], Fields(await AlbumService.SaveAsync(db, connections, options, anna.Id, urlaube!.Value, self)));
        Assert.Equal(["ParentFolder"], Fields(await AlbumService.SaveAsync(db, connections, options, anna.Id, urlaube.Value, self with { ParentFolder = "Urlaube/2023.11.09 Hochzeit von Julius" })));
        Assert.Equal(["ParentFolder"], Fields(await AlbumService.SaveAsync(db, connections, options, anna.Id, urlaube.Value, self with { ParentFolder = ".matphoto-trash" })));
        Assert.Equal(["ParentFolder"], Fields(await AlbumService.SaveAsync(db, connections, options, anna.Id, urlaube.Value, self with { ParentFolder = "../anderswo" })));
        Assert.True(File.Exists(Path.Combine(Photos, "Urlaube", "2023.11.09 Hochzeit von Julius", "IMG_1.jpg")));

        // not onto an album of that name: in another folder the field "lies in", saying where and which name (the folder it holds is there, and is no fault),
        // where it lies the name
        var neujahr = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2025/2025.01.01 Neujahr");
        Assert.Equal([new FieldError("ParentFolder", Text.T("Albums.Error.ExistsIn", "Urlaube", "2023.11.09 Hochzeit von Julius"))],
            (await AlbumService.SaveAsync(db, connections, options, anna.Id, neujahr.Id,
                new AlbumInput(storage.Id, "Urlaube", new DateOnly(2023, 11, 9), "Hochzeit von Julius", null, null))).Errors);
        Assert.Equal([new FieldError("ParentFolder", Text.T("Albums.Error.ExistsAtTop", "Urlaube"))],
            (await AlbumService.SaveAsync(db, connections, options, anna.Id, neujahr.Id, new AlbumInput(storage.Id, "/", null, "Urlaube", null, null))).Errors);
        Assert.Equal("In „Urlaube“ gibt es schon einen Ordner „Fest“.", Languages.In("de", () => Text.T("Albums.Error.ExistsIn", "Urlaube", "Fest")));
        Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, "2025", new DateOnly(2025, 1, 2), "Fest", null, null))).Errors);
        Assert.Equal([new FieldError("Title", Text.T("Albums.Error.Exists"))], (await AlbumService.SaveAsync(db, connections, options, anna.Id, neujahr.Id,
            new AlbumInput(storage.Id, "2025", new DateOnly(2025, 1, 2), "Fest", null, null))).Errors);
        Assert.True(File.Exists(Path.Combine(Photos, "2025", "2025.01.01 Neujahr", "IMG_3.jpg")));

        // the top of a storage keeps its place (its description may change)
        var root = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == string.Empty);
        Assert.Equal(["ParentFolder"], Fields(await AlbumService.SaveAsync(db, connections, options, anna.Id, root.Id, new AlbumInput(storage.Id, "Urlaube", null, null, "Oben", null))));
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, root.Id, new AlbumInput(storage.Id, string.Empty, null, null, "Oben", null))).Errors);
        Assert.True(File.Exists(Path.Combine(Photos, "IMG_TOP.jpg")));
        Assert.Equal((ChangeStatus.Invalid, "path"), Status(await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, string.Empty, "Urlaube/Oben")));

        // the rename of the apps is the same move, with its answers: below itself 400, onto an album 409 (both on newPath), into another album
        Assert.Equal((ChangeStatus.Invalid, "newPath"), Status(await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, "Urlaube", "Urlaube/Unten")));
        Assert.Equal((ChangeStatus.Conflict, "newPath"), Status(await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, "2025/2025.01.01 Neujahr", "2025/2025.01.02 Fest")));
        var elsewhere = await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, "2025/2025.01.01 Neujahr", "Urlaube/2023.11.09 Hochzeit von Julius");
        Assert.Equal((ChangeStatus.Conflict, "newPath", Text.T("Albums.Error.Exists")), (elsewhere.Status, elsewhere.Field, elsewhere.Message)); // its one path names the name
        Assert.Equal((ChangeStatus.NotFound, null), Status(await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, "gibt es nicht", "Urlaube/x")));
        Assert.True((await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, "2025/2025.01.01 Neujahr", "Urlaube/2025.01.01 Neujahr")).Ok);
        Assert.True(File.Exists(Path.Combine(Photos, "Urlaube", "2025.01.01 Neujahr", "IMG_3.jpg")));
        Assert.True(File.Exists(Path.Combine(Photos, "2025", "Notiz.txt"))); // the year folder holds the note and Fest
    }

    private static (ChangeStatus, string?) Status(LibraryChange<Album> change) => (change.Status, change.Field);

    /// <summary>A storage that does not answer (a NAS switched off): every step fails.</summary>
    private sealed class Unreachable : IStorageProvider
    {
        public StorageKind Kind => StorageKind.Smb;

        public bool HasPermissions => false;

        public Task CheckAsync(CancellationToken ct) => throw Gone();

        public Task<IReadOnlyList<StorageEntry>> ListAsync(string path, CancellationToken ct) => throw Gone();

        public Task<StorageEntry?> GetAsync(string path, CancellationToken ct) => throw Gone();

        public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken ct) => throw Gone();

        public Task WriteAsync(string path, Stream content, long? length, bool overwrite, CancellationToken ct) => throw Gone();

        public Task CreateFolderAsync(string path, CancellationToken ct) => throw Gone();

        public Task MoveAsync(string from, string to, bool overwrite, CancellationToken ct) => throw Gone();

        public Task DeleteAsync(string path, CancellationToken ct) => throw Gone();

        public Task<StorageSpace?> SpaceAsync(CancellationToken ct) => throw Gone();

        private static StorageException Gone() => new(StorageError.Unreachable);
    }

    /// <summary>The names of the folders in a folder as the file system spells them, in ordinal order.</summary>
    private static string[] Folders(string folder) => Directory.GetDirectories(folder).Select(d => Path.GetFileName(d)).Order(StringComparer.Ordinal).ToArray();

    [DbFact]
    public async Task The_list_shows_the_albums_at_the_top_a_search_every_one_and_an_album_the_albums_inside_it()
    {
        var (storage, anna, ben) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        var (urlaube, _) = await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Urlaube", null, null));
        Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, "Urlaube", null, "Leer", null, null))).Errors);
        var gardasee = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee");
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, gardasee.Id, new AlbumInput(storage.Id, "Urlaube", new DateOnly(2024, 7, 14), "Gardasee", null, null))).Errors);
        db.ChangeTracker.Clear();

        // the top: Urlaube has no photos of its own but albums with photos inside it, its dates are theirs; what lies in an album is not at the top
        var top = await AlbumService.ListAsync(db, anna.Id, new AlbumCriteria(null, null, null, "date", true, 1, 48));
        Assert.Equal(["2025/2025.01.01 Neujahr", "Urlaube", "2023.11.09 Hochzeit Julius"], top.Items.Select(a => a.Path));
        Assert.Equal((3, 3), (top.Total, top.Matching));
        var card = top.Items.Single(a => a.Path == "Urlaube");
        Assert.Equal((0, 2, 2), (card.MediaCount, card.TotalCount, card.Albums)); // the two photos of Gardasee; Gardasee and the empty Leer
        Assert.Equal((new DateTime(2024, 7, 14, 10, 0, 0), new DateTime(2024, 7, 15, 9, 0, 0)), (card.StartDate, card.EndDate));
        Assert.NotNull(card.CoverId); // a photo of an album inside it
        Assert.Null(card.Parent);
        Assert.Equal([2025, 2024, 2023], top.Years);
        Assert.Equal(["Urlaube"], (await AlbumService.ListAsync(db, anna.Id, new AlbumCriteria(null, null, 2024, "date", true, 1, 48))).Items.Select(a => a.Path));
        var paged = await AlbumService.ListAsync(db, anna.Id, new AlbumCriteria(null, null, null, "name", false, 2, 2));
        Assert.Equal((3, 1), (paged.Matching, paged.Items.Count));

        // a search: every album that matches, wherever it lies, with the album it lies in
        var found = await AlbumService.ListAsync(db, anna.Id, new AlbumCriteria("Gardasee", null, null, "date", true, 1, 48));
        Assert.Equal(["Urlaube/2024.07.14 Gardasee", "Urlaube/2024.07.14 Gardasee/Tag 2"], found.Items.Select(a => a.Path).Order(StringComparer.Ordinal));
        Assert.Equal("Urlaube", found.Items.Single(a => a.Name == "2024.07.14 Gardasee").Parent);
        Assert.Equal("Gardasee", found.Items.Single(a => a.Name == "Tag 2").Parent);
        Assert.Equal(1, found.Items.Single(a => a.Name == "2024.07.14 Gardasee").Albums);
        Assert.Equal(6, found.Total); // every album, the empty Leer too
        Assert.Equal(0, (await AlbumService.ListAsync(db, ben.Id, new AlbumCriteria(null, null, null, "date", true, 1, 48))).Total);

        // the page of Urlaube: the albums directly inside it (the empty one too, last), nothing above it
        var page = await AlbumService.PageAsync(db, anna.Id, urlaube!.Value);
        Assert.Empty(page!.Parents);
        Assert.Equal(["Urlaube/2024.07.14 Gardasee", "Urlaube/Leer"], page.Children.Select(c => c.Path));
        Assert.Equal((1, null), (page.Children[0].Albums, page.Children[0].Parent));
        Assert.False(page.OwnPhotos);

        // a link to Urlaube leaves the albums inside it out (its page says so); Ben sees nothing of it
        Assert.True(await AlbumService.HasAlbumsInsideAsync(db, anna.Id, urlaube.Value));
        Assert.False(await AlbumService.HasAlbumsInsideAsync(db, anna.Id, (await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Urlaube/Leer")).Id));
        Assert.False(await AlbumService.HasAlbumsInsideAsync(db, ben.Id, urlaube.Value));

        // a photo copied into Urlaube shows on its page while the scan reads it, before the scan counts it at its end
        db.Media.Add(new Media
        {
            StorageId = storage.Id, AlbumId = urlaube.Value, Path = "Urlaube/IMG_NEU.jpg", FileName = "IMG_NEU.jpg", MimeType = "image/jpeg", ContentHash = "neu",
            ThumbState = ThumbState.Ready, FileModified = DateTime.UtcNow, SortDate = new DateTime(2024, 8, 1),
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var copied = await AlbumService.PageAsync(db, anna.Id, urlaube.Value);
        Assert.Equal((0, true), (copied!.Album.MediaCount, copied.OwnPhotos));

        // the page of the day: the crumbs Urlaube › Gardasee; Ben sees none of it
        var day = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Urlaube/2024.07.14 Gardasee/Tag 2");
        var dayPage = await AlbumService.PageAsync(db, anna.Id, day.Id);
        Assert.Equal(["Urlaube", "Gardasee"], dayPage!.Parents.Select(p => p.Name));
        Assert.Empty(dayPage.Children);
        Assert.Null(await AlbumService.PageAsync(db, ben.Id, day.Id));

        // the suggestions of "lies in" for Gardasee: every folder of the storage but itself and what lies below it
        Assert.Equal(["2023.11.09 Hochzeit Julius", "2025", "2025/2025.01.01 Neujahr", "Urlaube", "Urlaube/Leer"],
            await AlbumService.FoldersAsync(db, anna.Id, storage.Id, "Urlaube/2024.07.14 Gardasee"));
        Assert.Empty(await AlbumService.FoldersAsync(db, ben.Id, storage.Id));
    }

    [DbFact]
    public async Task The_year_filter_and_the_number_of_photos_of_an_album_are_those_of_everything_in_it()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Urlaube", null, null))).Errors);
        foreach (var (path, date, title) in new[] { ("2024/2024.07.14 Gardasee", new DateOnly(2024, 7, 14), "Gardasee"), ("2025/2025.01.01 Neujahr", new DateOnly(2025, 1, 1), "Neujahr") })
        {
            var album = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == path);
            Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, album.Id, new AlbumInput(storage.Id, "Urlaube", date, title, null, null))).Errors);
        }

        db.ChangeTracker.Clear();

        // Urlaube holds 2024 and 2025: it is found under both, and both are offered though no album at the top starts in 2025
        var top = await AlbumService.ListAsync(db, anna.Id, new AlbumCriteria(null, null, null, "date", true, 1, 48));
        Assert.Equal(["Urlaube", "2023.11.09 Hochzeit Julius"], top.Items.Select(a => a.Path));
        Assert.Equal([2025, 2024, 2023], top.Years);
        foreach (var (year, shown) in new[] { (2025, "Urlaube"), (2024, "Urlaube"), (2023, "2023.11.09 Hochzeit Julius") })
        {
            Assert.Equal([shown], (await AlbumService.ListAsync(db, anna.Id, new AlbumCriteria(null, null, year, "date", true, 1, 48))).Items.Select(a => a.Path));
        }

        Assert.Empty((await AlbumService.ListAsync(db, anna.Id, new AlbumCriteria(null, null, 2022, "date", true, 1, 48))).Items);

        // the card counts and the order sorts by everything in it: 3 photos in Urlaube (none of its own) before the 2 of the wedding
        Assert.Equal((0, 3), top.Items.Select(a => (a.MediaCount, a.TotalCount)).First());
        Assert.Equal(["Urlaube", "2023.11.09 Hochzeit Julius"], (await AlbumService.ListAsync(db, anna.Id, new AlbumCriteria(null, null, null, "count", true, 1, 48))).Items.Select(a => a.Path));
        Assert.Equal(["2023.11.09 Hochzeit Julius", "Urlaube"], (await AlbumService.ListAsync(db, anna.Id, new AlbumCriteria(null, null, null, "count", false, 1, 48))).Items.Select(a => a.Path));

        // a search sees every album, each by its own years
        Assert.Equal(["Urlaube", "Urlaube/2025.01.01 Neujahr"],
            (await AlbumService.ListAsync(db, anna.Id, new AlbumCriteria("e", null, 2025, "name", true, 1, 48))).Items.Select(a => a.Path));

        // a print of 1962 scanned into the wedding: 1962 is offered and finds it, the years between its photos are neither offered nor find it
        Picture(Path.Combine(Photos, "2023.11.09 Hochzeit Julius", "SCAN_1962.jpg"), "#c0a080-#402010", new DateTime(1962, 5, 1, 12, 0, 0));
        await ScanAsync(storage.Id);
        db.ChangeTracker.Clear();
        Assert.Equal([2025, 2024, 2023, 1962], (await AlbumService.ListAsync(db, anna.Id, new AlbumCriteria(null, null, null, "date", true, 1, 48))).Years);
        Assert.Equal(["2023.11.09 Hochzeit Julius"], (await AlbumService.ListAsync(db, anna.Id, new AlbumCriteria(null, null, 1962, "date", true, 1, 48))).Items.Select(a => a.Path));
        Assert.Empty((await AlbumService.ListAsync(db, anna.Id, new AlbumCriteria(null, null, 1975, "date", true, 1, 48))).Items);
        Assert.Empty((await AlbumService.ListAsync(db, anna.Id, new AlbumCriteria(null, null, 99999, "date", true, 1, 48))).Items);
    }

    [DbFact]
    public async Task A_folder_is_taken_as_it_is_spelt_on_the_storage_and_the_folder_an_album_lies_in_needs_no_check()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        Picture(Path.Combine(Photos, "Reisen  2019", "Rom", "IMG_R.jpg"), "#c0c0c0-#402020", new DateTime(2019, 5, 1, 11, 0, 0)); // two spaces: a scan takes it
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        var rom = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Reisen  2019/Rom");

        // the folder it lies in, unchanged, is no move and needs no check, not even a look at the storage: the description is saved while the NAS sleeps
        connections.WrapForTests = _ => new Unreachable();
        try
        {
            Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, rom.Id, new AlbumInput(storage.Id, "Reisen  2019", null, "Rom", "Kolosseum", null))).Errors);
        }
        finally
        {
            connections.WrapForTests = null;
        }

        db.ChangeTracker.Clear();
        var saved = await db.Albums.AsNoTracking().SingleAsync(a => a.Id == rom.Id);
        Assert.Equal(("Reisen  2019/Rom", "Kolosseum"), (saved.Path, saved.Description));
        Assert.True(File.Exists(Path.Combine(Photos, "Reisen  2019", "Rom", "IMG_R.jpg")));

        // a folder that is there is taken as it is (a new album in it, one moved into it), whatever the case it is typed in – a new one only with a clean name
        Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, "Reisen  2019", null, "Neapel", null, null))).Errors);
        Assert.True(Directory.Exists(Path.Combine(Photos, "Reisen  2019", "Neapel")));
        Assert.True(await db.Albums.AnyAsync(a => a.Path == "Reisen  2019/Neapel"));
        var gardasee = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee");
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, gardasee.Id, new AlbumInput(storage.Id, "reisen  2019", new DateOnly(2024, 7, 14), "Gardasee", null, null))).Errors);
        var hochzeit = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2023.11.09 Hochzeit Julius");
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, hochzeit.Id,
            new AlbumInput(storage.Id, " REISEN  2019 / Feste ", new DateOnly(2023, 11, 9), "Hochzeit Julius", null, null))).Errors);
        db.ChangeTracker.Clear();
        Assert.Equal("Reisen  2019/2024.07.14 Gardasee", (await db.Albums.SingleAsync(a => a.Id == gardasee.Id)).Path);
        Assert.Equal("Reisen  2019/Feste/2023.11.09 Hochzeit Julius", (await db.Albums.SingleAsync(a => a.Id == hochzeit.Id)).Path);
        Assert.Equal(["Reisen  2019"], Folders(Photos).Where(n => n.StartsWith("Reisen", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(["2024.07.14 Gardasee", "Feste", "Neapel", "Rom"], Folders(Path.Combine(Photos, "Reisen  2019")));
        Assert.Equal(["ParentFolder"], Fields(await AlbumService.SaveAsync(db, connections, options, anna.Id, rom.Id, new AlbumInput(storage.Id, "Neu:  Ordner", null, "Rom", null, null))));

        // the next scan finds every album where the records say: none is made again, none goes
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
        db.ChangeTracker.Clear();
        Assert.Equal(["Reisen  2019/2024.07.14 Gardasee", "Reisen  2019/2024.07.14 Gardasee/Tag 2", "Reisen  2019/Feste/2023.11.09 Hochzeit Julius", "Reisen  2019/Neapel", "Reisen  2019/Rom"],
            (await db.Albums.Where(a => a.Path.StartsWith("Reisen")).Select(a => a.Path).ToListAsync()).Order(StringComparer.Ordinal));
        Assert.False(await db.Albums.AnyAsync(a => a.Path.StartsWith("reisen") || a.Path.StartsWith("REISEN")));
        Assert.Equal(gardasee.Id, (await db.Albums.SingleAsync(a => a.Path == "Reisen  2019/2024.07.14 Gardasee")).Id);

        // a dated title of the longest a title may be (110 characters) makes a name of 121: the album saves again
        var title = new string('x', 110);
        var (longId, longErrors) = await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, new DateOnly(2020, 2, 2), title, null, null));
        Assert.Empty(longErrors);
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, longId!.Value, new AlbumInput(storage.Id, string.Empty, new DateOnly(2020, 2, 2), title, "Lang", null))).Errors);

        // the apps, which list it, reach it by its path: photos go into it, it is renamed
        var longPath = $"2020.02.02 {title}";
        Assert.NotNull(await AlbumService.FindByPathAsync(db, anna.Id, storage.Id, longPath));
        var photo = await db.Media.AsNoTracking().FirstAsync(m => m.FileName == "IMG_R.jpg");
        var into = await MediaActions.MoveAsync(db, connections, anna.Id, storage.Id, [photo.Id], longPath);
        Assert.True(into.Ok, into.Message);
        Assert.True(File.Exists(Path.Combine(Photos, longPath, "IMG_R.jpg")));
        Assert.True((await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, longPath, longPath + "y")).Ok);
    }

    [DbFact]
    public async Task Nothing_goes_into_a_folder_the_storage_excludes()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        storage.ExcludeFolders = "Backup; Ausschuss";
        await db.SaveChangesAsync();
        var gardasee = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee");
        var move = new AlbumInput(storage.Id, "Ausschuss", new DateOnly(2024, 7, 14), "Gardasee", null, null);

        // the web: not into it, not into one deeper down (whatever the case), not named like it; no new album in it or by its name
        Assert.Equal(["ParentFolder"], Fields(await AlbumService.SaveAsync(db, connections, options, anna.Id, gardasee.Id, move)));
        Assert.Equal(["ParentFolder"], Fields(await AlbumService.SaveAsync(db, connections, options, anna.Id, gardasee.Id, move with { ParentFolder = "2025/backup" })));
        Assert.Equal(["Title"], Fields(await AlbumService.SaveAsync(db, connections, options, anna.Id, gardasee.Id, move with { ParentFolder = "2024", Date = null, Title = "Backup" })));
        Assert.Equal(["ParentFolder"], (await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, "Backup", null, "Neu", null, null))).Errors.Select(e => e.Field));
        Assert.Equal(["Title"], (await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Ausschuss", null, null))).Errors.Select(e => e.Field));

        // the apps: an album renamed or made there, photos moved there
        Assert.Equal((ChangeStatus.Invalid, "newPath"), Status(await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, gardasee.Path, "Ausschuss/Gardasee")));
        Assert.Equal((ChangeStatus.Invalid, "newPath"), Status(await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, gardasee.Path, "2024/Backup")));
        Assert.Equal((ChangeStatus.Invalid, "path"), Status(await AlbumService.CreateAtAsync(db, connections, anna.Id, storage.Id, "Backup/Neu")));
        var photo = await db.Media.AsNoTracking().FirstAsync(m => m.AlbumId == gardasee.Id);
        var moved = await MediaActions.MoveAsync(db, connections, anna.Id, storage.Id, [photo.Id], "Ausschuss");
        Assert.Equal((ChangeStatus.Invalid, "albumPath"), (moved.Status, moved.Field));

        Assert.False(Directory.Exists(Path.Combine(Photos, "Ausschuss")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Backup")));
        Assert.True(File.Exists(Path.Combine(Photos, "2024", "2024.07.14 Gardasee", "PXL_1.jpg")));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
    }

    [DbFact]
    public async Task A_change_of_case_never_puts_an_album_onto_another_one()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        var (fest, _) = await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, "2025", null, "Fest", null, null));

        // "2025/fest" beside "2025/Fest" (a storage that tells the case apart): the rename to it is refused, the folder stays
        var other = db.Albums.Add(new Album { StorageId = storage.Id, Path = "2025/fest", Name = "fest", Title = "fest" }).Entity;
        await db.SaveChangesAsync();
        var lower = new AlbumInput(storage.Id, "2025", null, "fest", null, null);
        Assert.Equal(["Title"], Fields(await AlbumService.SaveAsync(db, connections, options, anna.Id, fest!.Value, lower)));
        Assert.Equal((ChangeStatus.Conflict, "newPath"), Status(await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, "2025/Fest", "2025/fest")));
        Assert.Contains("Fest", Folders(Path.Combine(Photos, "2025")));
        Assert.Equal(1, await db.Albums.CountAsync(a => a.Path == "2025/fest"));

        // without it, a change of the case only is a rename of the folder
        db.Albums.Remove(other);
        await db.SaveChangesAsync();
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, fest.Value, lower)).Errors);
        Assert.Contains("fest", Folders(Path.Combine(Photos, "2025")));
        Assert.DoesNotContain("Fest", Folders(Path.Combine(Photos, "2025")));
        Assert.Equal("2025/fest", (await db.Albums.AsNoTracking().SingleAsync(a => a.Id == fest.Value)).Path);

        // a new album of that name in another case IS that folder on an SMB share: refused, web and apps
        Assert.Equal(["Title"], (await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, "2025", null, "FEST", null, null))).Errors.Select(e => e.Field));
        Assert.Equal((ChangeStatus.Conflict, "path"), Status(await AlbumService.CreateAtAsync(db, connections, anna.Id, storage.Id, "2025/Fest")));
        Assert.False(await db.Albums.AnyAsync(a => a.Path == "2025/FEST" || a.Path == "2025/Fest"));

        // a record the storage spells otherwise (made before that): trashing or moving it would take the folder of the other album – refused, the folder stays
        var stray = db.Albums.Add(new Album { StorageId = storage.Id, Path = "2025/FEST", Name = "FEST", Title = "FEST" }).Entity;
        await db.SaveChangesAsync();
        var trashed = await AlbumService.DeleteAsync(db, connections, anna.Id, stray.Id);
        Assert.False(trashed.Ok);
        Assert.Contains("2025/fest", trashed.Error, StringComparison.Ordinal);
        Assert.Equal((ChangeStatus.Conflict, "newPath"), Status(await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, "2025/FEST", "2025/Anders")));
        Assert.Equal(["fest"], Folders(Path.Combine(Photos, "2025")).Where(n => n.Equals("fest", StringComparison.OrdinalIgnoreCase)));
        Assert.False(Directory.Exists(Path.Combine(Photos, MediaFormats.TrashFolder)));
    }

    /// <summary>
    /// A storage that does what another does, with a step of the test after a listing, a move (<see cref="WhileMoving"/>: awaited, with the path moved) or the
    /// reading of a file (<see cref="AfterRead"/>: the file read whole first, so nothing of it is open meanwhile), or a move it refuses.
    /// </summary>
    private sealed class Hooked(IStorageProvider inner) : IStorageProvider
    {
        public Func<string, Task>? BeforeList { get; init; }

        public Func<string, Task>? AfterList { get; init; }

        public Action? AfterMove { get; init; }

        public Func<string, Task>? WhileMoving { get; init; }

        public Func<string, Task>? AfterRead { get; init; }

        public Exception? RefuseMove { get; init; }

        public StorageKind Kind => inner.Kind;

        public bool HasPermissions => inner.HasPermissions;

        public Task CheckAsync(CancellationToken ct) => inner.CheckAsync(ct);

        public async Task<IReadOnlyList<StorageEntry>> ListAsync(string path, CancellationToken ct)
        {
            if (BeforeList is { } before)
            {
                await before(path);
            }

            var entries = await inner.ListAsync(path, ct);
            if (AfterList is { } after)
            {
                await after(path);
            }

            return entries;
        }

        public Task<StorageEntry?> GetAsync(string path, CancellationToken ct) => inner.GetAsync(path, ct);

        public async Task<Stream> OpenReadAsync(string path, long offset, CancellationToken ct)
        {
            if (AfterRead is not { } after)
            {
                return await inner.OpenReadAsync(path, offset, ct);
            }

            var copy = new MemoryStream();
            await using (var stream = await inner.OpenReadAsync(path, offset, ct))
            {
                await stream.CopyToAsync(copy, ct);
            }

            copy.Position = 0;
            await after(path);
            return copy;
        }

        public Task WriteAsync(string path, Stream content, long? length, bool overwrite, CancellationToken ct) => inner.WriteAsync(path, content, length, overwrite, ct);

        public Task CreateFolderAsync(string path, CancellationToken ct) => inner.CreateFolderAsync(path, ct);

        public async Task MoveAsync(string from, string to, bool overwrite, CancellationToken ct)
        {
            if (RefuseMove is { } refused)
            {
                throw refused;
            }

            await inner.MoveAsync(from, to, overwrite, ct);
            AfterMove?.Invoke();
            if (WhileMoving is { } moving)
            {
                await moving(from);
            }
        }

        public bool CanMove(string from, string to) => inner.CanMove(from, to);

        public Task<bool> TryCopyAsync(string from, string to, CancellationToken ct) => inner.TryCopyAsync(from, to, ct);

        public Task DeleteAsync(string path, CancellationToken ct) => inner.DeleteAsync(path, ct);

        public Task<bool> RemoveEmptyFolderAsync(string path, CancellationToken ct) => inner.RemoveEmptyFolderAsync(path, ct);

        public Task<StorageSpace?> SpaceAsync(CancellationToken ct) => inner.SpaceAsync(ct);

        public string? LocalPathOf(string path) => inner.LocalPathOf(path);

        public Task<StoragePermissions?> PermissionsAsync(string path, CancellationToken ct) => inner.PermissionsAsync(path, ct);

        public Task SetPermissionsAsync(string path, int mode, CancellationToken ct) => inner.SetPermissionsAsync(path, mode, ct);
    }

    /// <summary>A step of a test whenever a context of the services (the scan's) is about to write new photo records (<see cref="Adding"/>).</summary>
    private sealed class Saving : SaveChangesInterceptor
    {
        public Func<Task>? Adding { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Adding is { } adding && eventData.Context is { } context && context.ChangeTracker.Entries<Media>().Any(e => e.State == EntityState.Added))
            {
                await adding();
            }

            return result;
        }
    }

    /// <summary>A photo at a path any file system takes, then moved to its name (an emoji, a Mac's umlaut).</summary>
    private void PictureNamed(string relative, string colours, DateTime taken)
    {
        var plain = Path.Combine(_folder!.Root, $"plain-{Guid.NewGuid():N}.jpg");
        Picture(plain, colours, taken);
        var file = Path.Combine(Photos, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.Move(plain, file);
    }

    [DbFact]
    public async Task A_move_the_storage_refuses_or_the_database_cannot_save_leaves_nothing_behind_and_one_left_by_the_person_is_finished()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Urlaube", null, null))).Errors);
        var gardasee = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee");
        var photos = await db.Media.AsNoTracking().Where(m => m.Path.StartsWith("2024/")).OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
        var into = new AlbumInput(storage.Id, "Reisen/2024/Sommer", new DateOnly(2024, 7, 14), "Gardasee", "Neu", null);

        // the storage refuses the move (a file open below it, no right): the folders made for it go again
        connections.WrapForTests = inner => new Hooked(inner) { RefuseMove = new StorageException(StorageError.AccessDenied) };
        try
        {
            Assert.Equal(["ParentFolder"], Fields(await AlbumService.SaveAsync(db, connections, options, anna.Id, gardasee.Id, into)));
        }
        finally
        {
            connections.WrapForTests = null;
        }

        Assert.False(Directory.Exists(Path.Combine(Photos, "Reisen")));
        Assert.True(File.Exists(Path.Combine(Photos, "2024", "2024.07.14 Gardasee", "PXL_1.jpg")));

        // the database cannot save the paths (a connection lost, a restart): the folder goes back, the folders made for it go, no record changed
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION test_refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW."Path" LIKE 'Reisen/%' THEN RAISE EXCEPTION 'refused'; END IF; RETURN NEW; END $$;
            CREATE TRIGGER test_refuse BEFORE UPDATE ON "Album" FOR EACH ROW EXECUTE FUNCTION test_refuse();
            """);
        Assert.Equal(["ParentFolder"], Fields(await AlbumService.SaveAsync(db, connections, options, anna.Id, gardasee.Id, into)));
        await db.Database.ExecuteSqlRawAsync("""DROP TRIGGER test_refuse ON "Album"; DROP FUNCTION test_refuse();""");
        Assert.True(File.Exists(Path.Combine(Photos, "2024", "2024.07.14 Gardasee", "Tag 2", "PXL_2.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Reisen")));
        db.ChangeTracker.Clear();
        var kept = await db.Albums.AsNoTracking().SingleAsync(a => a.Id == gardasee.Id);
        Assert.Equal(("2024/2024.07.14 Gardasee", null), (kept.Path, kept.Description));
        Assert.All(await db.Media.AsNoTracking().Where(m => photos.Contains(m.Id)).ToListAsync(), m => Assert.StartsWith("2024/2024.07.14 Gardasee/", m.Path, StringComparison.Ordinal));
        Assert.False(await db.Activities.AnyAsync(a => a.AlbumId == gardasee.Id));

        // the trash of the album the same: the database cannot record it, the folder comes back out of the trash folder
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION test_refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused'; END $$;
            CREATE TRIGGER test_refuse BEFORE INSERT ON "TrashItem" FOR EACH ROW EXECUTE FUNCTION test_refuse();
            """);
        Assert.False((await AlbumService.DeleteAsync(db, connections, anna.Id, gardasee.Id)).Ok);
        await db.Database.ExecuteSqlRawAsync("""DROP TRIGGER test_refuse ON "TrashItem"; DROP FUNCTION test_refuse();""");
        db.ChangeTracker.Clear();
        Assert.True(File.Exists(Path.Combine(Photos, "2024", "2024.07.14 Gardasee", "Tag 2", "PXL_2.jpg")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(Photos, MediaFormats.TrashFolder), "*", SearchOption.AllDirectories));
        Assert.Equal(2, await db.Media.CountAsync(m => photos.Contains(m.Id)));
        Assert.True(await db.Albums.AnyAsync(a => a.Id == gardasee.Id));

        // the person leaves while the folder moves (the request is cancelled): the records follow all the same, and the next scan keeps every one
        using var leaving = new CancellationTokenSource();
        connections.WrapForTests = inner => new Hooked(inner) { AfterMove = leaving.Cancel };
        LibraryChange<Album> moved;
        try
        {
            moved = await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, gardasee.Path, "Urlaube/2024.07.14 Gardasee", leaving.Token);
        }
        finally
        {
            connections.WrapForTests = null;
        }

        Assert.True(moved.Ok, moved.Message);
        db.ChangeTracker.Clear();
        Assert.Equal("Urlaube/2024.07.14 Gardasee", (await db.Albums.AsNoTracking().SingleAsync(a => a.Id == gardasee.Id)).Path);
        Assert.All(await db.Media.AsNoTracking().Where(m => photos.Contains(m.Id)).ToListAsync(), m => Assert.StartsWith("Urlaube/2024.07.14 Gardasee/", m.Path, StringComparison.Ordinal));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
        Assert.Equal(photos, await db.Media.AsNoTracking().Where(m => m.Path.StartsWith("Urlaube/")).OrderBy(m => m.Id).Select(m => m.Id).ToListAsync());
    }

    [DbFact]
    public async Task The_new_files_of_an_import_are_read_before_the_library_is_listed()
    {
        var (storage, _, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, _) = AlbumTools();
        Task<List<string>> PathsAsync() => db.Media.AsNoTracking().OrderBy(m => m.Path).Select(m => m.Path).ToListAsync();
        var before = await PathsAsync();

        // an import put two photos into a new album; a third came into it from elsewhere, and an album went from the NAS
        const string Album = "2026/2026.12.19 Kassel";
        foreach (var (name, colours) in new[] { ("A.JPG", "red-blue"), ("B.JPG", "green-yellow"), ("Fremd.JPG", "black-white") })
        {
            PictureNamed($"{Album}/{name}", colours, new DateTime(2026, 12, 19, 10, 0, 0));
        }

        var gone = before.Where(p => p.StartsWith("2024/2024.07.14 Gardasee/", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(gone);
        Directory.Delete(Path.Combine(Photos, "2024", "2024.07.14 Gardasee"), recursive: true);

        List<string>? first = null;
        var read = 0;
        connections.WrapForTests = inner => new Hooked(inner)
        {
            BeforeList = async path =>
            {
                if (path.Length == 0 && first is null)
                {
                    first = await PathsAsync();
                    read = await db.Media.AsNoTracking().CountAsync(m => m.Path.StartsWith(Album + "/") && m.ThumbState == ThumbState.Ready && m.Album!.MediaCount == 2);
                }
            },
        };
        try
        {
            _services!.GetRequiredService<LibraryScanner>().Request(storage.Id, [$"{Album}/A.JPG", $"{Album}/B.JPG", "2026/Weg/C.JPG"]);
            var progress = await ScanAsync(storage.Id);
            Assert.Equal(("done", 3, gone.Count), (progress.Phase, progress.Added, progress.Removed));
        }
        finally
        {
            connections.WrapForTests = null;
        }

        // the two were there with their pictures before the library was listed; everything else waited for that
        Assert.Equal(before.Append($"{Album}/A.JPG").Append($"{Album}/B.JPG").Order(StringComparer.Ordinal), first!.Order(StringComparer.Ordinal));
        Assert.Equal(2, read);
        Assert.Equal(before.Except(gone).Concat([$"{Album}/A.JPG", $"{Album}/B.JPG", $"{Album}/Fremd.JPG"]).Order(StringComparer.Ordinal), (await PathsAsync()).Order(StringComparer.Ordinal));
    }

    [DbFact]
    public async Task A_move_while_a_scan_lists_the_storage_loses_no_record()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Urlaube", null, null))).Errors);
        var gardasee = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee");
        var day = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee/Tag 2");
        var photos = await db.Media.AsNoTracking().Where(m => m.Path.StartsWith("2024/")).OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();

        // the scan has listed every folder – Gardasee still in 2024 – when the album moves into Urlaube; then it compares its listing with the records
        var folders = 1 + Directory.EnumerateDirectories(Photos, "*", SearchOption.AllDirectories)
            .Count(d => !Path.GetRelativePath(Photos, d).Split(Path.DirectorySeparatorChar).Any(p => p.StartsWith('.') || p.StartsWith('@')));
        var listings = 0;
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connections.WrapForTests = inner => new Hooked(inner)
        {
            AfterList = async _ =>
            {
                if (Interlocked.Increment(ref listings) == folders)
                {
                    listed.SetResult();
                    await go.Task;
                }
            },
        };
        ScanProgress progress;
        try
        {
            var scan = ScanAsync(storage.Id);
            await listed.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, gardasee.Id,
                new AlbumInput(storage.Id, "Urlaube", new DateOnly(2024, 7, 14), "Gardasee", null, null))).Errors);
            go.SetResult();
            progress = await scan.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            go.TrySetResult();
            connections.WrapForTests = null;
        }

        // what the move touched stays as the records say: no album and no photo gone, none made at the old place
        Assert.Equal(("done", 0), (progress.Phase, progress.Removed));
        db.ChangeTracker.Clear();
        Assert.Equal(["Urlaube/2024.07.14 Gardasee", "Urlaube/2024.07.14 Gardasee/Tag 2"],
            await db.Albums.Where(a => a.Id == gardasee.Id || a.Id == day.Id).OrderBy(a => a.Id).Select(a => a.Path).ToListAsync());
        Assert.False(await db.Albums.AnyAsync(a => a.Path.StartsWith("2024/")));
        Assert.Equal(photos, await db.Media.AsNoTracking().Where(m => m.Path.StartsWith("Urlaube/")).OrderBy(m => m.Id).Select(m => m.Id).ToListAsync());

        // the next scan sees it as it is: every record kept
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
        db.ChangeTracker.Clear();
        Assert.Equal(gardasee.Id, (await db.Albums.SingleAsync(a => a.Path == "Urlaube/2024.07.14 Gardasee")).Id);
        Assert.Equal(photos, await db.Media.AsNoTracking().Where(m => m.Path.StartsWith("Urlaube/")).OrderBy(m => m.Id).Select(m => m.Id).ToListAsync());
    }

    [DbFact]
    public async Task No_album_moves_onto_the_records_of_a_folder_gone_outside_MatPhoto()
    {
        var (storage, anna, _) = await SetUpAsync();
        Picture(Path.Combine(Photos, "Urlaube", "IMG_U.jpg"), "#a0ffa0-#202020", new DateTime(2022, 8, 1, 10, 0, 0));
        Picture(Path.Combine(Photos, "Urlaube", "Fest", "Teil 1", "IMG_9.jpg"), "#ffa0ff-#202020", new DateTime(2022, 8, 2, 10, 0, 0));
        Picture(Path.Combine(Photos, "2023", "Fest", "IMG_8.jpg"), "#a0a0a0-#ff2020", new DateTime(2023, 6, 1, 10, 0, 0));
        Picture(Path.Combine(Photos, "2023", "Fest", "Teil 1", "IMG_9.jpg"), "#2020ff-#ffff20", new DateTime(2023, 6, 2, 10, 0, 0));
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        var fest = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2023/Fest");

        // "Urlaube/Fest" (a folder without photos of its own) goes outside MatPhoto; its album and photos stay in the records until the next scan
        Directory.Delete(Path.Combine(Photos, "Urlaube", "Fest"), recursive: true);
        var into = new AlbumInput(storage.Id, "Urlaube", null, "Fest", null, null);
        Assert.Equal(["ParentFolder"], Fields(await AlbumService.SaveAsync(db, connections, options, anna.Id, fest.Id, into)));
        Assert.Equal((ChangeStatus.Conflict, "newPath"), Status(await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, "2023/Fest", "Urlaube/Fest")));
        Assert.True(File.Exists(Path.Combine(Photos, "2023", "Fest", "Teil 1", "IMG_9.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Urlaube", "Fest")));

        // a scan forgets them; then it moves, and every scan after it runs
        Assert.Equal("done", (await ScanAsync(storage.Id)).Phase);
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, fest.Id, into)).Errors);
        var after = await ScanAsync(storage.Id);
        Assert.Equal(("done", 0), (after.Phase, after.Removed));
        db.ChangeTracker.Clear();
        Assert.Equal(1, await db.Albums.CountAsync(a => a.Path == "Urlaube/Fest/Teil 1"));
        Assert.Equal(1, await db.Media.CountAsync(a => a.Path == "Urlaube/Fest/Teil 1/IMG_9.jpg"));
    }

    [DbFact]
    public async Task An_album_named_by_its_date_alone_moves_and_a_save_keeps_the_name_it_has()
    {
        var (storage, anna, _) = await SetUpAsync();
        Picture(Path.Combine(Photos, "2024", "2024-07-14", "IMG_D.jpg"), "#c0c0ff-#202020", new DateTime(2024, 7, 14, 10, 0, 0));
        Picture(Path.Combine(Photos, "2023-11-09 Fest", "IMG_F.jpg"), "#ffc0c0-#202020", new DateTime(2023, 11, 9, 20, 0, 0));
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        var day = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024-07-14");
        Assert.Equal((new DateOnly(2024, 7, 14), string.Empty), (day.AlbumDate, day.Title));

        // the edit page posts the date and the empty title it showed, and another place: one move, the name a camera gave stays
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, day.Id, new AlbumInput(storage.Id, "Urlaube", day.AlbumDate, string.Empty, null, null))).Errors);
        Assert.True(File.Exists(Path.Combine(Photos, "Urlaube", "2024-07-14", "IMG_D.jpg")));
        Assert.Equal("Urlaube/2024-07-14", (await db.Albums.AsNoTracking().SingleAsync(a => a.Id == day.Id)).Path);

        // a new description keeps the name; a new title takes the pattern of the installation; without a date a title is needed
        var fest = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2023-11-09 Fest");
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, fest.Id, new AlbumInput(storage.Id, null, fest.AlbumDate, " Fest ", "Schön", null))).Errors);
        Assert.True(Directory.Exists(Path.Combine(Photos, "2023-11-09 Fest")));
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, fest.Id, new AlbumInput(storage.Id, null, fest.AlbumDate, "Feier", "Schön", null))).Errors);
        Assert.True(Directory.Exists(Path.Combine(Photos, "2023.11.09 Feier")));
        Assert.Equal(["Title"], Fields(await AlbumService.SaveAsync(db, connections, options, anna.Id, day.Id, new AlbumInput(storage.Id, null, null, string.Empty, null, null))));
    }

    [DbFact]
    public async Task An_album_with_an_emoji_moves_with_everything_in_it_into_a_folder_a_Mac_named()
    {
        var (storage, anna, _) = await SetUpAsync();
        var mac = "Ausflu" + (char)0x0308 + "ge"; // "ü" as a Mac writes it: u and the dots above
        PictureNamed("2023/\U0001F389 Party/IMG_P1.jpg", "#ffd040-#202080", new DateTime(2023, 12, 31, 22, 0, 0));
        PictureNamed("2023/\U0001F389 Party/Sub/IMG_P2.jpg", "#40d0ff-#802020", new DateTime(2023, 12, 31, 23, 0, 0));
        PictureNamed($"{mac}/Tag/IMG_3.jpg", "#80ff80-#202020", new DateTime(2022, 4, 1, 9, 0, 0));
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        var party = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2023/\U0001F389 Party");
        var sub = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2023/\U0001F389 Party/Sub");

        // typed on a keyboard ("ü" one letter): the folder that is there, as the storage spells it – not a second one that looks the same
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, party.Id, new AlbumInput(storage.Id, "Ausfl" + (char)0x00FC + "ge", null, "\U0001F389 Party", null, null))).Errors);
        Assert.Equal([mac], Folders(Photos).Where(n => n.Normalize(System.Text.NormalizationForm.FormC) == "Ausfl" + (char)0x00FC + "ge"));
        Assert.True(File.Exists(Path.Combine(Photos, mac, "\U0001F389 Party", "Sub", "IMG_P2.jpg")));

        // the paths below the emoji are cut where PostgreSQL counts the characters
        db.ChangeTracker.Clear();
        Assert.Equal($"{mac}/\U0001F389 Party/Sub", (await db.Albums.AsNoTracking().SingleAsync(a => a.Id == sub.Id)).Path);
        Assert.Equal([$"{mac}/\U0001F389 Party/IMG_P1.jpg", $"{mac}/\U0001F389 Party/Sub/IMG_P2.jpg"],
            (await db.Media.AsNoTracking().Where(m => m.FileName == "IMG_P1.jpg" || m.FileName == "IMG_P2.jpg").Select(m => m.Path).ToListAsync()).Order(StringComparer.Ordinal));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
        db.ChangeTracker.Clear();
        Assert.Equal(sub.Id, (await db.Albums.SingleAsync(a => a.Path == $"{mac}/\U0001F389 Party/Sub")).Id);
        Assert.Equal(party.Id, (await db.Albums.SingleAsync(a => a.Path == $"{mac}/\U0001F389 Party")).Id);
    }

    [DbFact]
    public async Task A_trashed_album_comes_back_with_the_albums_in_it_and_a_photo_comes_back_into_its_album_where_it_is_now()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        var (urlaube, _) = await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Urlaube", "Unsere Reisen", null));
        var (leer, _) = await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, "Urlaube", null, "Leer", null, null));
        var gardasee = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee");
        var day = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee/Tag 2");
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, gardasee.Id, new AlbumInput(storage.Id, "Urlaube", new DateOnly(2024, 7, 14), "Gardasee", null, null))).Errors);

        // Urlaube – no photos of its own, Gardasee with its day and the empty Leer in it – goes into the trash, then every photo of it comes back
        Assert.True((await AlbumService.DeleteAsync(db, connections, anna.Id, urlaube!.Value)).Ok);
        db.ChangeTracker.Clear();
        var items = await TrashService.ListAsync(db, anna.Id, storage.Id);
        Assert.Equal(2, items!.Count);
        var restored = await TrashService.RestoreAsync(db, connections, anna.Id, storage.Id, items.Select(t => t.Id).ToList());
        Assert.True(restored.Ok, restored.Message);

        // the albums come back with their records – Urlaube with its description –, the empty Leer with its folder; Urlaube is at the top again, not what lies in it
        db.ChangeTracker.Clear();
        Assert.Equal("Unsere Reisen", (await db.Albums.SingleAsync(a => a.Id == urlaube.Value && a.Path == "Urlaube")).Description);
        Assert.True(await db.Albums.AnyAsync(a => a.Id == gardasee.Id && a.Path == "Urlaube/2024.07.14 Gardasee"));
        Assert.True(await db.Albums.AnyAsync(a => a.Id == day.Id && a.Path == "Urlaube/2024.07.14 Gardasee/Tag 2"));
        Assert.True(await db.Albums.AnyAsync(a => a.Id == leer && a.Path == "Urlaube/Leer"));
        Assert.True(Directory.Exists(Path.Combine(Photos, "Urlaube", "Leer")));
        Assert.True(File.Exists(Path.Combine(Photos, "Urlaube", "2024.07.14 Gardasee", "Tag 2", "PXL_2.jpg")));
        Assert.Equal(["2025/2025.01.01 Neujahr", "Urlaube", "2023.11.09 Hochzeit Julius"],
            (await AlbumService.ListAsync(db, anna.Id, new AlbumCriteria(null, null, null, "date", true, 1, 48))).Items.Select(a => a.Path));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
        db.ChangeTracker.Clear();
        Assert.Equal(urlaube.Value, (await db.Albums.SingleAsync(a => a.Path == "Urlaube")).Id);
        Assert.Equal(leer!.Value, (await db.Albums.SingleAsync(a => a.Path == "Urlaube/Leer")).Id);

        // a photo trashed on its own, then its album moves: it comes back into the album where it is now, not into a new one at the old place
        var hochzeit = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2023.11.09 Hochzeit Julius");
        var photo = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_1.jpg");
        Assert.Equal(1, (await MediaActions.TrashAsync(db, connections, anna.Id, [photo.Id])).Moved);
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, hochzeit.Id, new AlbumInput(storage.Id, "Feste", new DateOnly(2023, 11, 9), "Hochzeit Julius", null, null))).Errors);
        db.ChangeTracker.Clear();
        var item = await db.TrashItems.SingleAsync(t => t.MediaId == photo.Id);
        Assert.True((await TrashService.RestoreAsync(db, connections, anna.Id, storage.Id, [item.Id])).Ok);
        db.ChangeTracker.Clear();
        var back = await db.Media.SingleAsync(m => m.Id == photo.Id);
        Assert.Equal(("Feste/2023.11.09 Hochzeit Julius/IMG_1.jpg", hochzeit.Id), (back.Path, back.AlbumId));
        Assert.True(File.Exists(Path.Combine(Photos, "Feste", "2023.11.09 Hochzeit Julius", "IMG_1.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "2023.11.09 Hochzeit Julius")));
        Assert.False(await db.Albums.AnyAsync(a => a.Path == "2023.11.09 Hochzeit Julius"));

        // an album trashed inside an album that moves afterwards comes back where that one is now, with its records
        Assert.True((await AlbumService.DeleteAsync(db, connections, anna.Id, gardasee.Id)).Ok);
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, urlaube.Value, new AlbumInput(storage.Id, "Reisen", null, "Urlaube", "Unsere Reisen", null))).Errors);
        db.ChangeTracker.Clear();
        var trashed = await TrashService.ListAsync(db, anna.Id, storage.Id);
        Assert.All(trashed!, t => Assert.StartsWith("Reisen/Urlaube/2024.07.14 Gardasee/", t.OriginalPath, StringComparison.Ordinal));
        Assert.True((await TrashService.RestoreAsync(db, connections, anna.Id, storage.Id, trashed!.Select(t => t.Id).ToList())).Ok);
        db.ChangeTracker.Clear();
        Assert.True(await db.Albums.AnyAsync(a => a.Id == gardasee.Id && a.Path == "Reisen/Urlaube/2024.07.14 Gardasee"));
        Assert.True(await db.Albums.AnyAsync(a => a.Id == day.Id && a.Path == "Reisen/Urlaube/2024.07.14 Gardasee/Tag 2"));
        Assert.True(File.Exists(Path.Combine(Photos, "Reisen", "Urlaube", "2024.07.14 Gardasee", "PXL_1.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Urlaube")));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
    }

    [DbFact]
    public async Task A_photo_trashed_while_its_album_moves_goes_into_the_trash_from_where_the_move_put_it()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Urlaube", null, null))).Errors);
        var gardasee = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee");
        var photo = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "PXL_1.jpg");

        // the folder of the album has moved and its records are about to follow when somebody else trashes a photo of it: the trash waits for the storage
        var moving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connections.WrapForTests = inner => new Hooked(inner)
        {
            WhileMoving = async from =>
            {
                if (from == gardasee.Path)
                {
                    moving.TrySetResult();
                    await go.Task;
                }
            },
        };
        TrashResult trashed;
        try
        {
            var move = AlbumService.SaveAsync(db, connections, options, anna.Id, gardasee.Id, new AlbumInput(storage.Id, "Urlaube", new DateOnly(2024, 7, 14), "Gardasee", null, null));
            await moving.Task.WaitAsync(TimeSpan.FromSeconds(60));
            using var scope = _services!.CreateScope();
            var trash = MediaActions.TrashAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, [photo.Id]);
            await Task.Delay(1000); // it found the photo at its old place and waits
            go.SetResult();
            Assert.Empty((await move.WaitAsync(TimeSpan.FromSeconds(60))).Errors);
            trashed = await trash.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            go.TrySetResult();
            connections.WrapForTests = null;
        }

        // it went into the trash from the new place, with its trash item, and comes back with its record
        Assert.Equal((1, 0, 0), (trashed.Moved, trashed.Refused, trashed.Errors.Count));
        db.ChangeTracker.Clear();
        var item = await db.TrashItems.SingleAsync(t => t.MediaId == photo.Id);
        Assert.Equal("Urlaube/2024.07.14 Gardasee/PXL_1.jpg", item.OriginalPath);
        Assert.False(File.Exists(Path.Combine(Photos, "Urlaube", "2024.07.14 Gardasee", "PXL_1.jpg")));
        Assert.True(File.Exists(Path.Combine(Photos, item.TrashPath)));
        Assert.True((await TrashService.RestoreAsync(db, connections, anna.Id, storage.Id, [item.Id])).Ok);
        db.ChangeTracker.Clear();
        var back = await db.Media.SingleAsync(m => m.Id == photo.Id);
        Assert.Equal(("Urlaube/2024.07.14 Gardasee/PXL_1.jpg", gardasee.Id), (back.Path, back.AlbumId));
    }

    [DbFact]
    public async Task A_photo_put_back_or_moved_while_its_album_moves_goes_from_where_the_move_put_it()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        var hochzeit = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2023.11.09 Hochzeit Julius");
        var trashed = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_1.jpg");
        var other = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_2.jpg");
        Assert.Equal(1, (await MediaActions.TrashAsync(db, connections, anna.Id, [trashed.Id])).Moved);
        db.ChangeTracker.Clear();
        var item = await db.TrashItems.AsNoTracking().SingleAsync(t => t.MediaId == trashed.Id);

        // the folder of the wedding has moved into Feste and its records are about to follow when an app puts IMG_1 back and moves IMG_2 into Neujahr: both
        // read their records and wait for the storage
        var moving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connections.WrapForTests = inner => new Hooked(inner)
        {
            WhileMoving = async from =>
            {
                if (from == hochzeit.Path)
                {
                    moving.TrySetResult();
                    await go.Task;
                }
            },
        };
        LibraryChange<IReadOnlyList<Media>> restored;
        LibraryChange<IReadOnlyList<Media>> moved;
        try
        {
            var move = AlbumService.SaveAsync(db, connections, options, anna.Id, hochzeit.Id, new AlbumInput(storage.Id, "Feste", new DateOnly(2023, 11, 9), "Hochzeit Julius", null, null));
            await moving.Task.WaitAsync(TimeSpan.FromSeconds(60));
            using var restoring = _services!.CreateScope();
            using var sorting = _services!.CreateScope();
            var restore = TrashService.RestoreAsync(restoring.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, storage.Id, [item.Id]);
            var into = MediaActions.MoveAsync(sorting.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, storage.Id, [other.Id], "2025/2025.01.01 Neujahr");
            await Task.Delay(1000);
            go.SetResult();
            Assert.Empty((await move.WaitAsync(TimeSpan.FromSeconds(60))).Errors);
            restored = await restore.WaitAsync(TimeSpan.FromSeconds(60));
            moved = await into.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            go.TrySetResult();
            connections.WrapForTests = null;
        }

        // IMG_1 is back in the wedding where the move put it, not in a new album at its old place; IMG_2 went from there into Neujahr
        Assert.True(restored.Ok, restored.Message);
        Assert.True(moved.Ok, moved.Message);
        db.ChangeTracker.Clear();
        var back = await db.Media.SingleAsync(m => m.Id == trashed.Id);
        Assert.Equal(("Feste/2023.11.09 Hochzeit Julius/IMG_1.jpg", hochzeit.Id), (back.Path, back.AlbumId));
        Assert.True(File.Exists(Path.Combine(Photos, "Feste", "2023.11.09 Hochzeit Julius", "IMG_1.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "2023.11.09 Hochzeit Julius")));
        Assert.False(await db.Albums.AnyAsync(a => a.Path == "2023.11.09 Hochzeit Julius"));
        Assert.Equal("2025/2025.01.01 Neujahr/IMG_2.jpg", (await db.Media.SingleAsync(m => m.Id == other.Id)).Path);
        Assert.True(File.Exists(Path.Combine(Photos, "2025", "2025.01.01 Neujahr", "IMG_2.jpg")));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
    }

    [DbFact]
    public async Task A_new_album_where_a_move_put_one_meanwhile_is_refused()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        var hochzeit = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2023.11.09 Hochzeit Julius");
        var moving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connections.WrapForTests = inner => new Hooked(inner)
        {
            WhileMoving = async from =>
            {
                if (from == hochzeit.Path)
                {
                    moving.TrySetResult();
                    await go.Task;
                }
            },
        };

        // the wedding moves into 2025; meanwhile somebody else makes an album of that name there: it finds none yet and waits for the storage
        (long? Id, List<FieldError> Errors) created;
        try
        {
            var move = AlbumService.SaveAsync(db, connections, options, anna.Id, hochzeit.Id, new AlbumInput(storage.Id, "2025", new DateOnly(2023, 11, 9), "Hochzeit Julius", null, null));
            await moving.Task.WaitAsync(TimeSpan.FromSeconds(60));
            using var scope = _services!.CreateScope();
            var create = AlbumService.CreateAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), connections, options, anna.Id,
                new AlbumInput(storage.Id, "2025", new DateOnly(2023, 11, 9), "Hochzeit Julius", null, null));
            await Task.Delay(1000);
            go.SetResult();
            Assert.Empty((await move.WaitAsync(TimeSpan.FromSeconds(60))).Errors);
            created = await create.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            go.TrySetResult();
            connections.WrapForTests = null;
        }

        // refused on the name: one album of that path, and the scans go on
        Assert.Null(created.Id);
        Assert.Equal(["Title"], created.Errors.Select(e => e.Field));
        db.ChangeTracker.Clear();
        Assert.Equal([hochzeit.Id], await db.Albums.Where(a => a.Path == "2025/2023.11.09 Hochzeit Julius").Select(a => a.Id).ToListAsync());
        var scanned = await ScanAsync(storage.Id);
        Assert.Equal(("done", 0), (scanned.Phase, scanned.Removed));

        // the apps the same: an app renames Neujahr into Feste while another makes an album of that path – 409 on "path", not the other album as its own
        var neujahr = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2025/2025.01.01 Neujahr");
        moving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connections.WrapForTests = inner => new Hooked(inner)
        {
            WhileMoving = async from =>
            {
                if (from == neujahr.Path)
                {
                    moving.TrySetResult();
                    await go.Task;
                }
            },
        };
        LibraryChange<Album> made;
        try
        {
            var rename = AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, neujahr.Path, "Feste/2025.01.01 Neujahr");
            await moving.Task.WaitAsync(TimeSpan.FromSeconds(60));
            using var scope = _services!.CreateScope();
            var create = AlbumService.CreateAtAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, storage.Id, "Feste/2025.01.01 Neujahr");
            await Task.Delay(1000);
            go.SetResult();
            Assert.True((await rename.WaitAsync(TimeSpan.FromSeconds(60))).Ok);
            made = await create.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            go.TrySetResult();
            connections.WrapForTests = null;
        }

        Assert.Equal((ChangeStatus.Conflict, "path"), Status(made));
        db.ChangeTracker.Clear();
        Assert.Equal([neujahr.Id], await db.Albums.Where(a => a.Path == "Feste/2025.01.01 Neujahr").Select(a => a.Id).ToListAsync());
        Assert.False(await db.Activities.AnyAsync(a => a.AlbumId == neujahr.Id && a.Detail == "create"));
    }

    [DbFact]
    public async Task A_photo_a_scan_reads_while_its_album_moves_gets_no_second_record_at_the_old_place()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Urlaube", null, null))).Errors);
        var gardasee = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee");
        Picture(Path.Combine(Photos, "2024", "2024.07.14 Gardasee", "PXL_NEU.jpg"), "#ff40ff-#204020", new DateTime(2024, 7, 16, 8, 0, 0));

        // the scan compared long ago and has read the new photo at the old place when the album moves into Urlaube
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connections.WrapForTests = inner => new Hooked(inner)
        {
            AfterRead = async path =>
            {
                if (path.EndsWith("/PXL_NEU.jpg", StringComparison.Ordinal))
                {
                    read.TrySetResult();
                    await go.Task;
                }
            },
        };
        ScanProgress progress;
        try
        {
            var scan = ScanAsync(storage.Id);
            await read.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, gardasee.Id,
                new AlbumInput(storage.Id, "Urlaube", new DateOnly(2024, 7, 14), "Gardasee", null, null))).Errors);
            go.SetResult();
            progress = await scan.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            go.TrySetResult();
            connections.WrapForTests = null;
        }

        // no record of a file that is not there: the photo has its one record, moved with the album, and the next scan reads it where it is
        Assert.Equal(("done", 0), (progress.Phase, progress.Failed));
        db.ChangeTracker.Clear();
        Assert.False(await db.Media.AnyAsync(m => m.Path.StartsWith("2024/")));
        Assert.Equal(1, await db.Media.CountAsync(m => m.FileName == "PXL_NEU.jpg"));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
        db.ChangeTracker.Clear();
        var neu = await db.Media.SingleAsync(m => m.FileName == "PXL_NEU.jpg");
        Assert.Equal(("Urlaube/2024.07.14 Gardasee/PXL_NEU.jpg", gardasee.Id, ThumbState.Ready), (neu.Path, neu.AlbumId, neu.ThumbState));
    }

    [DbFact]
    public async Task A_photo_moved_on_the_NAS_keeps_its_record_when_MatPhoto_changes_its_new_folder_while_a_scan_reads_it()
    {
        var (storage, anna, _) = await SetUpAsync();
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var (connections, _) = AlbumTools();
        var photo = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_1.jpg");
        var other = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_2.jpg");
        Assert.Equal(1, await LibraryService.SetFavoriteAsync(db, anna.Id, [photo.Id], true));

        // IMG_1 moves into the Gardasee album on the NAS; the scan reads it there – perhaps the record that looks gone – when an app moves IMG_2 into that album
        const string there = "2024/2024.07.14 Gardasee/IMG_1.jpg";
        File.Move(Path.Combine(Photos, "2023.11.09 Hochzeit Julius", "IMG_1.jpg"), Path.Combine(Photos, there));
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connections.WrapForTests = inner => new Hooked(inner)
        {
            AfterRead = async path =>
            {
                if (path == there)
                {
                    read.TrySetResult();
                    await go.Task;
                }
            },
        };
        ScanProgress progress;
        try
        {
            var scan = ScanAsync(storage.Id);
            await read.Task.WaitAsync(TimeSpan.FromSeconds(60));
            using var scope = _services!.CreateScope();
            var moved = await MediaActions.MoveAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, storage.Id, [other.Id], "2024/2024.07.14 Gardasee");
            Assert.True(moved.Ok, moved.Message);
            go.SetResult();
            progress = await scan.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            go.TrySetResult();
            connections.WrapForTests = null;
        }

        // the scan leaves the photo it read for the next one – and its record with it: none deleted
        Assert.Equal(("done", 0), (progress.Phase, progress.Removed));
        db.ChangeTracker.Clear();
        Assert.True(await db.Media.AnyAsync(m => m.Id == photo.Id));

        // the next scan finds the record where the photo is now, with its favourite
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
        db.ChangeTracker.Clear();
        var found = await db.Media.SingleAsync(m => m.FileName == "IMG_1.jpg");
        Assert.Equal((photo.Id, there), (found.Id, found.Path));
        Assert.True(await db.Favorites.AnyAsync(f => f.MediaId == photo.Id && f.UserId == anna.Id));
    }

    /// <summary>A scan of the storage that has listed every folder when <paramref name="meanwhile"/> runs, and compares its listing with the records after it.</summary>
    private async Task<ScanProgress> ScanWhileListedAsync(StorageConnections connections, long storageId, Func<Task> meanwhile)
    {
        var folders = 1 + Directory.EnumerateDirectories(Photos, "*", SearchOption.AllDirectories)
            .Count(d => !Path.GetRelativePath(Photos, d).Split(Path.DirectorySeparatorChar).Any(p => p.StartsWith('.') || p.StartsWith('@')));
        var listings = 0;
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connections.WrapForTests = inner => new Hooked(inner)
        {
            AfterList = async _ =>
            {
                if (Interlocked.Increment(ref listings) == folders)
                {
                    listed.SetResult();
                    await go.Task;
                }
            },
        };
        try
        {
            var scan = ScanAsync(storageId);
            await listed.Task.WaitAsync(TimeSpan.FromSeconds(60));
            await meanwhile();
            go.SetResult();
            return await scan.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            go.TrySetResult();
            connections.WrapForTests = null;
        }
    }

    [DbFact]
    public async Task A_photo_moved_on_the_NAS_keeps_its_record_when_MatPhoto_changes_its_new_folder_while_a_scan_lists()
    {
        var (storage, anna, _) = await SetUpAsync();
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var (connections, _) = AlbumTools();
        var photo = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_1.jpg");
        var other = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_2.jpg");
        Assert.Equal(1, await LibraryService.SetFavoriteAsync(db, anna.Id, [photo.Id], true));

        // IMG_1 moves into the Gardasee album on the NAS; the scan has listed it there when an app moves IMG_2 into that album: the scan leaves the folder out
        const string there = "2024/2024.07.14 Gardasee/IMG_1.jpg";
        File.Move(Path.Combine(Photos, "2023.11.09 Hochzeit Julius", "IMG_1.jpg"), Path.Combine(Photos, there));
        var progress = await ScanWhileListedAsync(connections, storage.Id, async () =>
        {
            using var scope = _services!.CreateScope();
            var moved = await MediaActions.MoveAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, storage.Id, [other.Id], "2024/2024.07.14 Gardasee");
            Assert.True(moved.Ok, moved.Message);
        });

        // the record of the photo it left out waits for the next scan: none deleted
        Assert.Equal(("done", 0), (progress.Phase, progress.Removed));
        db.ChangeTracker.Clear();
        Assert.True(await db.Media.AnyAsync(m => m.Id == photo.Id));

        // the next scan finds the record where the photo is now, with its favourite; IMG_2 is where the app put it
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
        db.ChangeTracker.Clear();
        var found = await db.Media.SingleAsync(m => m.FileName == "IMG_1.jpg");
        Assert.Equal((photo.Id, there), (found.Id, found.Path));
        Assert.True(await db.Favorites.AnyAsync(f => f.MediaId == photo.Id && f.UserId == anna.Id));
        Assert.Equal("2024/2024.07.14 Gardasee/IMG_2.jpg", (await db.Media.SingleAsync(m => m.Id == other.Id)).Path);
        Assert.Equal(3, await db.Media.CountAsync());
    }

    [DbFact]
    public async Task A_photo_moved_on_the_NAS_keeps_its_record_when_MatPhoto_changes_its_old_folder_while_a_scan_lists()
    {
        var (storage, anna, _) = await SetUpAsync();
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        var photo = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_1.jpg");
        var hochzeit = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2023.11.09 Hochzeit Julius");
        Assert.Equal(1, await LibraryService.SetFavoriteAsync(db, anna.Id, [photo.Id], true));

        // IMG_1 moves into the Gardasee album on the NAS; the scan has listed it there when the wedding moves into Archiv in the web, its record with it (the
        // record still says IMG_1 is in it): the scan leaves the wedding out, and the photo in Gardasee is not a new one
        const string there = "2024/2024.07.14 Gardasee/IMG_1.jpg";
        File.Move(Path.Combine(Photos, "2023.11.09 Hochzeit Julius", "IMG_1.jpg"), Path.Combine(Photos, there));
        var progress = await ScanWhileListedAsync(connections, storage.Id, async () =>
        {
            using var scope = _services!.CreateScope();
            Assert.Empty((await AlbumService.SaveAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), connections, options, anna.Id, hochzeit.Id,
                new AlbumInput(storage.Id, "Archiv", new DateOnly(2023, 11, 9), "Hochzeit Julius", null, null))).Errors);
        });

        // one record of the photo, none deleted, none made
        Assert.Equal(("done", 0, 0), (progress.Phase, progress.Removed, progress.Added));
        db.ChangeTracker.Clear();
        Assert.Equal([photo.Id], await db.Media.Where(m => m.FileName == "IMG_1.jpg").Select(m => m.Id).ToListAsync());

        // the next scan finds the record where the photo is now, with its favourite
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
        db.ChangeTracker.Clear();
        var found = await db.Media.SingleAsync(m => m.FileName == "IMG_1.jpg");
        Assert.Equal((photo.Id, there), (found.Id, found.Path));
        Assert.True(await db.Favorites.AnyAsync(f => f.MediaId == photo.Id && f.UserId == anna.Id));
        Assert.Equal("Archiv/2023.11.09 Hochzeit Julius/IMG_2.jpg", (await db.Media.SingleAsync(m => m.FileName == "IMG_2.jpg")).Path);
        Assert.Equal(3, await db.Media.CountAsync());
    }

    /// <summary>
    /// Runs <paramref name="batch"/>, a change of two photos (their files <paramref name="paths"/>): the storage holds up the move of the first one it moves, and
    /// <paramref name="other"/>, another change of the library, begins meanwhile – it waits for that photo and has ended before the second one moves.
    /// </summary>
    private async Task<T> AnotherChangeBetweenAsync<T>(StorageConnections connections, string[] paths, Func<AppDbContext, Task<T>> batch, Func<AppDbContext, Task> other)
    {
        var moves = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connections.WrapForTests = inner => new Hooked(inner)
        {
            WhileMoving = async from =>
            {
                if (!paths.Contains(from))
                {
                    return;
                }

                if (Interlocked.Increment(ref moves) == 1)
                {
                    first.TrySetResult();
                    await goFirst.Task;
                }
                else
                {
                    second.TrySetResult();
                    await goSecond.Task;
                }
            },
        };
        try
        {
            using var batchScope = _services!.CreateScope();
            using var otherScope = _services!.CreateScope();
            var running = batch(batchScope.ServiceProvider.GetRequiredService<AppDbContext>());
            await first.Task.WaitAsync(TimeSpan.FromSeconds(60));
            var meanwhile = other(otherScope.ServiceProvider.GetRequiredService<AppDbContext>());
            await Task.Delay(1000);
            Assert.False(meanwhile.IsCompleted); // it waits for the photo that moves
            goFirst.SetResult();
            await meanwhile.WaitAsync(TimeSpan.FromSeconds(20)); // and not for the rest of the batch
            await second.Task.WaitAsync(TimeSpan.FromSeconds(60));
            goSecond.SetResult();
            return await running.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            goFirst.TrySetResult();
            goSecond.TrySetResult();
            connections.WrapForTests = null;
        }
    }

    [DbFact]
    public async Task A_scan_writes_its_new_records_a_part_at_a_time_and_none_where_a_change_came_meanwhile()
    {
        var (storage, _, _) = await SetUpAsync();
        var db = _database!.Db;
        Directory.CreateDirectory(Path.Combine(Photos, "Viele"));
        for (var i = 0; i < 600; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(Photos, "Viele", $"IMG_{i:D4}.jpg"), BitConverter.GetBytes(i)); // its record is written before anything is read
        }

        // a change (an upload of an app) asks for the storage while the first scan writes the first part of its 603 new records: it gets it after that part,
        // not after all of them, and what it touched gets no record from the parts after it
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _saving.Adding = async () =>
        {
            if (writing.TrySetResult())
            {
                await asked.Task.WaitAsync(TimeSpan.FromSeconds(60));
            }
        };
        int written, inViele;
        ScanProgress progress;
        try
        {
            var scan = ScanAsync(storage.Id);
            await writing.Task.WaitAsync(TimeSpan.FromSeconds(60));
            var waiting = LibraryChanges.BeginAsync(db, storage.Id, CancellationToken.None); // behind the part being written
            asked.SetResult();
            using (var change = await waiting.WaitAsync(TimeSpan.FromSeconds(60)))
            {
                written = await db.Media.CountAsync(m => m.StorageId == storage.Id);
                inViele = await db.Media.CountAsync(m => m.StorageId == storage.Id && m.Path.StartsWith("Viele/"));
                change.Touch("Viele"); // as if it moved the folder away
            }

            progress = await scan.WaitAsync(TimeSpan.FromSeconds(300));
        }
        finally
        {
            _saving.Adding = null;
            asked.TrySetResult();
        }

        Assert.InRange(written, 1, 602);
        Assert.Equal("done", progress.Phase);
        Assert.Equal(inViele, await db.Media.CountAsync(m => m.Path.StartsWith("Viele/")));
        Assert.Equal(["IMG_1.jpg", "IMG_2.jpg", "PXL_1.jpg"], (await db.Media.Where(m => !m.Path.StartsWith("Viele/")).Select(m => m.FileName).ToListAsync()).Order(StringComparer.Ordinal));
        Assert.Equal(await db.Media.CountAsync(), progress.Added);

        // the next scan finds the rest where it is
        var next = await ScanAsync(storage.Id);
        Assert.Equal((600 - inViele, 0), (next.Added, next.Removed));
        Assert.Equal(600, await db.Media.CountAsync(m => m.Path.StartsWith("Viele/")));
    }

    [DbFact]
    public async Task A_trash_a_restore_or_a_move_of_many_photos_holds_the_storage_for_one_photo_at_a_time()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        var indexer = _services!.GetRequiredService<MediaIndexer>();
        var upload = Path.Combine(_folder!.Root, "upload.jpg");
        Picture(upload, "#20ffff-#802020", new DateTime(2025, 1, 2, 9, 0, 0));
        await indexer.IndexLocalAsync(upload, "UP.jpg", null, CancellationToken.None); // read once before: the uploads below reach the storage at once
        var photos = await db.Media.AsNoTracking().Where(m => m.FileName == "IMG_1.jpg" || m.FileName == "IMG_2.jpg").OrderBy(m => m.FileName).ToListAsync();
        var ids = photos.Select(m => m.Id).ToList();

        // two photos into the trash while an app uploads one: the upload is in before the second photo goes; each photo is let go once saved (every save looks
        // at everything tracked: a trash of thousands of photos would take minutes)
        var trashed = await AnotherChangeBetweenAsync(connections, photos.Select(m => m.Path).ToArray(),
            async scoped =>
            {
                var result = await MediaActions.TrashAsync(scoped, connections, anna.Id, ids);
                Assert.Empty(scoped.ChangeTracker.Entries());
                return result;
            },
            async scoped => Assert.True((await AppLibrary.ImportAsync(scoped, connections, indexer, anna.Id, storage.Id, "2025/2025.01.01 Neujahr", "UP.jpg", null, upload, keepDuplicate: true)).Ok));
        Assert.Equal((2, 0, 0), (trashed.Moved, trashed.Refused, trashed.Errors.Count));

        // back out of the trash while a new album is made in the web
        db.ChangeTracker.Clear();
        var items = await db.TrashItems.AsNoTracking().Where(t => t.MediaId != null && ids.Contains(t.MediaId.Value)).ToListAsync();
        var restored = await AnotherChangeBetweenAsync(connections, items.Select(t => t.TrashPath).ToArray(),
            scoped => TrashService.RestoreAsync(scoped, connections, anna.Id, storage.Id, items.Select(t => t.Id).ToList()),
            async scoped => Assert.Empty((await AlbumService.CreateAsync(scoped, connections, options, anna.Id, new AlbumInput(storage.Id, "2025", null, "Neu", null, null))).Errors));
        Assert.True(restored.Ok, restored.Message);
        Assert.Equal(ids.Order(), restored.Value!.Select(m => m.Id).Order());

        // into Neujahr by an app while it uploads another one
        db.ChangeTracker.Clear();
        var back = await db.Media.AsNoTracking().Where(m => ids.Contains(m.Id)).Select(m => m.Path).ToArrayAsync();
        var moved = await AnotherChangeBetweenAsync(connections, back,
            scoped => MediaActions.MoveAsync(scoped, connections, anna.Id, storage.Id, ids, "2025/2025.01.01 Neujahr"),
            async scoped => Assert.True((await AppLibrary.ImportAsync(scoped, connections, indexer, anna.Id, storage.Id, "2025/2025.01.01 Neujahr", "UP.jpg", null, upload, keepDuplicate: true)).Ok));
        Assert.True(moved.Ok, moved.Message);

        // every photo where the changes put it, with its record, and the next scan keeps them all
        db.ChangeTracker.Clear();
        Assert.Equal(["IMG_1.jpg", "IMG_2.jpg", "IMG_3.jpg", "UP (2).jpg", "UP.jpg"],
            (await db.Media.Where(m => m.Path.StartsWith("2025/2025.01.01 Neujahr/")).Select(m => m.FileName).ToListAsync()).Order(StringComparer.Ordinal));
        Assert.Equal(ids, await db.Media.Where(m => m.FileName == "IMG_1.jpg" || m.FileName == "IMG_2.jpg").OrderBy(m => m.FileName).Select(m => m.Id).ToListAsync());
        Assert.True(await db.Albums.AnyAsync(a => a.Path == "2025/Neu"));
        Assert.Empty(await db.TrashItems.ToListAsync());
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
    }

    [DbFact]
    public async Task A_photo_put_back_brings_back_only_the_albums_its_trash_took()
    {
        var (storage, anna, _) = await SetUpAsync();
        Picture(Path.Combine(Photos, "Urlaube", "IMG_U.jpg"), "#c0ffc0-#202020", new DateTime(2022, 8, 1, 10, 0, 0));
        Picture(Path.Combine(Photos, "Urlaube", "2023", "IMG_A.jpg"), "#ffc0ff-#202020", new DateTime(2023, 3, 1, 10, 0, 0));
        Picture(Path.Combine(Photos, "Urlaube", "kai", "IMG_K.jpg"), "#c0c0ff-#202020", new DateTime(2023, 4, 1, 10, 0, 0));
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var (connections, _) = AlbumTools();
        var old = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Urlaube/2023");
        await db.Albums.Where(a => a.Id == old.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.Description, "Alt"));

        // 2023 goes into the trash on its own; later a Rom is put into a new 2023 – a plain folder now –, and kai is renamed Kai on the NAS: the scan deletes
        // the record "Urlaube/kai" and makes "Urlaube/Kai" (the photo keeps its record)
        Assert.True((await AlbumService.DeleteAsync(db, connections, anna.Id, old.Id)).Ok);
        Picture(Path.Combine(Photos, "Urlaube", "2023", "Rom", "IMG_R.jpg"), "#ffffc0-#202020", new DateTime(2023, 5, 1, 10, 0, 0));
        Directory.Move(Path.Combine(Photos, "Urlaube", "kai"), Path.Combine(Photos, "Urlaube", "kai-umbenannt"));
        Directory.Move(Path.Combine(Photos, "Urlaube", "kai-umbenannt"), Path.Combine(Photos, "Urlaube", "Kai"));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
        db.ChangeTracker.Clear();
        var kai = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_K.jpg");
        Assert.Equal("Urlaube/Kai/IMG_K.jpg", kai.Path);
        Assert.True(await db.Albums.IgnoreQueryFilters().AnyAsync(a => a.Path == "Urlaube/kai" && a.UpdateState == SoftEntity.Deleted));
        Assert.False(await db.Albums.AnyAsync(a => a.Path == "Urlaube/2023"));

        // a second later Urlaube goes into the trash with everything in it; then only the photo of Rom comes back
        await Task.Delay(1100);
        var urlaube = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Urlaube");
        Assert.True((await AlbumService.DeleteAsync(db, connections, anna.Id, urlaube.Id)).Ok);
        db.ChangeTracker.Clear();
        var rom = await db.TrashItems.AsNoTracking().SingleAsync(t => t.FileName == "IMG_R.jpg");
        var restored = await TrashService.RestoreAsync(db, connections, anna.Id, storage.Id, [rom.Id]);
        Assert.True(restored.Ok, restored.Message);

        // Urlaube and Rom are back; the album trashed before on its own stays in the trash – 2023 stays a folder –, and the folder of Kai stays in the trash
        // folder with its photo, not taken out for the old record "Urlaube/kai" (on SMB or Windows the folder Kai is the folder kai)
        db.ChangeTracker.Clear();
        Assert.True(await db.Albums.AnyAsync(a => a.Id == urlaube.Id && a.Path == "Urlaube"));
        Assert.True(await db.Albums.AnyAsync(a => a.Path == "Urlaube/2023/Rom"));
        Assert.False(await db.Albums.AnyAsync(a => a.Path == "Urlaube/2023"));
        Assert.False(await db.Albums.AnyAsync(a => a.Path == "Urlaube/kai" || a.Path == "Urlaube/Kai"));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Urlaube", "Kai")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Urlaube", "kai")));
        Assert.Single(Directory.GetFiles(Path.Combine(Photos, MediaFormats.TrashFolder), "IMG_K.jpg", SearchOption.AllDirectories));

        // its photo comes back with its record, into the album of its folder
        var k = await db.TrashItems.AsNoTracking().SingleAsync(t => t.FileName == "IMG_K.jpg");
        Assert.True((await TrashService.RestoreAsync(db, connections, anna.Id, storage.Id, [k.Id])).Ok);
        db.ChangeTracker.Clear();
        var back = await db.Media.SingleAsync(m => m.FileName == "IMG_K.jpg");
        Assert.Equal((kai.Id, "Urlaube/Kai/IMG_K.jpg"), (back.Id, back.Path));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
        db.ChangeTracker.Clear();
        Assert.Equal([kai.Id], await db.Media.Where(m => m.FileName == "IMG_K.jpg").Select(m => m.Id).ToListAsync());
        Assert.False(await db.Albums.AnyAsync(a => a.Path == "Urlaube/2023"));
    }

    [DbFact]
    public async Task A_move_of_a_new_album_leaves_the_trash_of_an_old_album_of_its_path_where_it_was()
    {
        var (storage, anna, _) = await SetUpAsync();
        Picture(Path.Combine(Photos, "Urlaub", "IMG_U.jpg"), "#c0ffc0-#204020", new DateTime(2022, 8, 1, 10, 0, 0));
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        var old = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Urlaub");
        await db.Albums.Where(a => a.Id == old.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.Description, "Alt"));
        var (day, _) = await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, "Urlaub", null, "Tag 2", null, null));
        var photo = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_U.jpg");

        // the old Urlaub goes into the trash with its empty Tag 2; later a new Urlaub is made in the web, filled and moved into 2026
        Assert.True((await AlbumService.DeleteAsync(db, connections, anna.Id, old.Id)).Ok);
        var (fresh, _) = await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Urlaub", null, null));
        Assert.NotEqual(old.Id, fresh);
        Picture(Path.Combine(Photos, "Urlaub", "IMG_N.jpg"), "#ffc0c0-#402020", new DateTime(2026, 3, 1, 10, 0, 0));
        await ScanAsync(storage.Id);
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, fresh!.Value, new AlbumInput(storage.Id, "2026", null, "Urlaub", null, null))).Errors);

        // what the old one took into the trash stays where it was: its photo goes back to Urlaub, its Tag 2 stays there
        db.ChangeTracker.Clear();
        var item = await db.TrashItems.AsNoTracking().SingleAsync(t => t.MediaId == photo.Id);
        Assert.Equal("Urlaub/IMG_U.jpg", item.OriginalPath);
        Assert.Equal("Urlaub/Tag 2", (await db.Albums.IgnoreQueryFilters().SingleAsync(a => a.Id == day)).Path);

        // put back, the photo brings back the old album – its record with its description – and its Tag 2 with the folder; the new one keeps its own
        Assert.True((await TrashService.RestoreAsync(db, connections, anna.Id, storage.Id, [item.Id])).Ok);
        db.ChangeTracker.Clear();
        var back = await db.Media.SingleAsync(m => m.Id == photo.Id);
        Assert.Equal(("Urlaub/IMG_U.jpg", old.Id), (back.Path, back.AlbumId));
        Assert.Equal("Alt", (await db.Albums.SingleAsync(a => a.Id == old.Id && a.Path == "Urlaub")).Description);
        Assert.True(await db.Albums.AnyAsync(a => a.Id == day && a.Path == "Urlaub/Tag 2"));
        Assert.True(Directory.Exists(Path.Combine(Photos, "Urlaub", "Tag 2")));
        Assert.Equal(["IMG_N.jpg"], await db.Media.Where(m => m.AlbumId == fresh.Value).Select(m => m.FileName).ToListAsync());
        Assert.False(await db.Albums.AnyAsync(a => a.Path.StartsWith("2026/Urlaub/")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "2026", "Urlaub", "Tag 2")));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
    }

    [DbFact]
    public async Task A_move_of_a_new_album_leaves_an_album_trashed_before_the_old_one_where_it_was_and_an_album_takes_what_it_trashed_along()
    {
        var (storage, anna, _) = await SetUpAsync();
        Picture(Path.Combine(Photos, "Urlaub", "IMG_U.jpg"), "#c0ffc0-#204020", new DateTime(2022, 8, 1, 10, 0, 0));
        Picture(Path.Combine(Photos, "Urlaub", "Tag 2", "IMG_T.jpg"), "#c0c0ff-#202040", new DateTime(2022, 8, 2, 10, 0, 0));
        Picture(Path.Combine(Photos, "Reise", "IMG_R.jpg"), "#ffffc0-#404020", new DateTime(2023, 6, 1, 10, 0, 0));
        Picture(Path.Combine(Photos, "Reise", "Tag 1", "IMG_R1.jpg"), "#ffc0ff-#402040", new DateTime(2023, 6, 2, 10, 0, 0));
        Picture(Path.Combine(Photos, "Ziel", "Reise", "IMG_Z.jpg"), "#c0ffff-#204040", new DateTime(2021, 5, 1, 10, 0, 0));
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        var album = await db.Albums.AsNoTracking().ToDictionaryAsync(a => a.Path);

        // Tag 2 of Urlaub goes into the trash on its own, and so does Tag 1 of Reise; a second later Urlaub follows, and so does Ziel/Reise
        Assert.True((await AlbumService.DeleteAsync(db, connections, anna.Id, album["Urlaub/Tag 2"].Id)).Ok);
        Assert.True((await AlbumService.DeleteAsync(db, connections, anna.Id, album["Reise/Tag 1"].Id)).Ok);
        await Task.Delay(1100);
        Assert.True((await AlbumService.DeleteAsync(db, connections, anna.Id, album["Urlaub"].Id)).Ok);
        Assert.True((await AlbumService.DeleteAsync(db, connections, anna.Id, album["Ziel/Reise"].Id)).Ok);

        // a new Urlaub is made in the web and moved into 2026: Tag 2 lay in the old one, so it and its photo stay at the old place
        var (fresh, _) = await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Urlaub", null, null));
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, fresh!.Value, new AlbumInput(storage.Id, "2026", null, "Urlaub", null, null))).Errors);
        db.ChangeTracker.Clear();
        var day = await db.TrashItems.AsNoTracking().SingleAsync(t => t.FileName == "IMG_T.jpg");
        Assert.Equal("Urlaub/Tag 2/IMG_T.jpg", day.OriginalPath);
        Assert.Equal("Urlaub/Tag 2", (await db.Albums.IgnoreQueryFilters().SingleAsync(a => a.Id == album["Urlaub/Tag 2"].Id)).Path);

        // Reise goes where Ziel/Reise was, then into 2026: its Tag 1, trashed while it lay elsewhere, goes with it; what Ziel/Reise took stays
        Assert.True((await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, "Reise", "Ziel/Reise")).Ok);
        Assert.True((await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, "Ziel/Reise", "2026/Reise")).Ok);
        db.ChangeTracker.Clear();
        var first = await db.TrashItems.AsNoTracking().SingleAsync(t => t.FileName == "IMG_R1.jpg");
        Assert.Equal("2026/Reise/Tag 1/IMG_R1.jpg", first.OriginalPath);
        Assert.Equal("Ziel/Reise/IMG_Z.jpg", (await db.TrashItems.AsNoTracking().SingleAsync(t => t.FileName == "IMG_Z.jpg")).OriginalPath);

        // put back, the photo of Tag 2 brings back Tag 2 at the old place – not inside the new Urlaub –, and the photo of the old Urlaub its album around it;
        // the photo of Tag 1 comes back into Reise where it is now
        foreach (var item in new[] { day, first, await db.TrashItems.AsNoTracking().SingleAsync(t => t.FileName == "IMG_U.jpg") })
        {
            var restored = await TrashService.RestoreAsync(db, connections, anna.Id, storage.Id, [item.Id]);
            Assert.True(restored.Ok, restored.Message);
            db.ChangeTracker.Clear();
        }

        var t = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_T.jpg");
        Assert.Equal(("Urlaub/Tag 2/IMG_T.jpg", album["Urlaub/Tag 2"].Id), (t.Path, t.AlbumId));
        var r = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_R1.jpg");
        Assert.Equal(("2026/Reise/Tag 1/IMG_R1.jpg", album["Reise/Tag 1"].Id), (r.Path, r.AlbumId));
        Assert.True(await db.Albums.AnyAsync(a => a.Id == album["Urlaub"].Id && a.Path == "Urlaub"));
        Assert.True(await db.Albums.AnyAsync(a => a.Id == album["Urlaub/Tag 2"].Id && a.Path == "Urlaub/Tag 2"));
        Assert.False(await db.Albums.AnyAsync(a => a.Path.StartsWith("2026/Urlaub/")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "2026", "Urlaub", "Tag 2")));
        Assert.True(File.Exists(Path.Combine(Photos, "Urlaub", "Tag 2", "IMG_T.jpg")));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
    }

    [DbFact]
    public async Task An_album_moved_onto_the_place_of_a_trashed_album_leaves_what_that_album_trashed_on_its_own_where_it_was()
    {
        var (storage, anna, _) = await SetUpAsync();
        Picture(Path.Combine(Photos, "Reise", "IMG_R.jpg"), "#ffffc0-#404020", new DateTime(2023, 6, 1, 10, 0, 0));
        Picture(Path.Combine(Photos, "Ziel", "Reise", "IMG_Z.jpg"), "#c0ffff-#204040", new DateTime(2021, 5, 1, 10, 0, 0));
        Picture(Path.Combine(Photos, "Ziel", "Reise", "Tag 3", "IMG_Z3.jpg"), "#ffc0ff-#402040", new DateTime(2021, 5, 3, 10, 0, 0));
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        var album = await db.Albums.AsNoTracking().ToDictionaryAsync(a => a.Path);

        // Tag 3 of Ziel/Reise goes into the trash on its own, a second later Ziel/Reise; then Reise – made by the scan before both – goes to the place of
        // Ziel/Reise (the apps' rename) and on into 2026 (the web's save): by their dates, Tag 3 looks like an album trashed in Reise while it lay elsewhere
        Assert.True((await AlbumService.DeleteAsync(db, connections, anna.Id, album["Ziel/Reise/Tag 3"].Id)).Ok);
        await Task.Delay(1100);
        Assert.True((await AlbumService.DeleteAsync(db, connections, anna.Id, album["Ziel/Reise"].Id)).Ok);
        Assert.True((await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, "Reise", "Ziel/Reise")).Ok);
        db.ChangeTracker.Clear();
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, album["Reise"].Id, new AlbumInput(storage.Id, "2026", null, "Reise", null, null))).Errors);

        // Tag 3 lay in the old Ziel/Reise when it went into the trash: its record and its photo stay where they were
        db.ChangeTracker.Clear();
        Assert.Equal("Ziel/Reise/Tag 3", (await db.Albums.IgnoreQueryFilters().SingleAsync(a => a.Id == album["Ziel/Reise/Tag 3"].Id)).Path);
        var day = await db.TrashItems.AsNoTracking().SingleAsync(t => t.FileName == "IMG_Z3.jpg");
        var old = await db.TrashItems.AsNoTracking().SingleAsync(t => t.FileName == "IMG_Z.jpg");
        Assert.Equal(("Ziel/Reise/Tag 3/IMG_Z3.jpg", "Ziel/Reise/IMG_Z.jpg"), (day.OriginalPath, old.OriginalPath));

        // put back, its photo comes back into Tag 3 at the old place – not into Reise –, and the photo of the old Ziel/Reise brings back that album around it
        foreach (var item in new[] { day, old })
        {
            var restored = await TrashService.RestoreAsync(db, connections, anna.Id, storage.Id, [item.Id]);
            Assert.True(restored.Ok, restored.Message);
            db.ChangeTracker.Clear();
        }

        var back = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_Z3.jpg");
        Assert.Equal(("Ziel/Reise/Tag 3/IMG_Z3.jpg", album["Ziel/Reise/Tag 3"].Id), (back.Path, back.AlbumId));
        Assert.True(await db.Albums.AnyAsync(a => a.Id == album["Ziel/Reise/Tag 3"].Id && a.Path == "Ziel/Reise/Tag 3"));
        Assert.True(await db.Albums.AnyAsync(a => a.Id == album["Ziel/Reise"].Id && a.Path == "Ziel/Reise"));
        Assert.Equal(["IMG_R.jpg"], await db.Media.Where(m => m.Path.StartsWith("2026/Reise/")).Select(m => m.FileName).ToListAsync());
        Assert.False(await db.Albums.IgnoreQueryFilters().AnyAsync(a => a.Path.StartsWith("2026/Reise/")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "2026", "Reise", "Tag 3")));
        Assert.True(File.Exists(Path.Combine(Photos, "Ziel", "Reise", "Tag 3", "IMG_Z3.jpg")));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
    }

    [DbFact]
    public async Task A_trash_or_a_move_of_an_album_that_waited_for_a_move_of_the_album_it_lies_in_goes_from_where_that_move_put_it()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Urlaube", null, null))).Errors);
        Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, "2024/2024.07.14 Gardasee", null, "Tag 3", null, null))).Errors);
        var gardasee = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee");
        var day = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee/Tag 2");
        var third = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee/Tag 3");

        // the folder of Gardasee is moving into Urlaube when Tag 2 is trashed in the web and Tag 3 is moved into Archiv: both read their album and wait for the storage
        var moving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connections.WrapForTests = inner => new Hooked(inner)
        {
            WhileMoving = async from =>
            {
                if (from == gardasee.Path)
                {
                    moving.TrySetResult();
                    await go.Task;
                }
            },
        };
        Outcome<string> trashed;
        (bool Found, List<FieldError> Errors) archived;
        try
        {
            var move = AlbumService.SaveAsync(db, connections, options, anna.Id, gardasee.Id, new AlbumInput(storage.Id, "Urlaube", new DateOnly(2024, 7, 14), "Gardasee", null, null));
            await moving.Task.WaitAsync(TimeSpan.FromSeconds(60));
            using var trashing = _services!.CreateScope();
            using var sorting = _services!.CreateScope();
            var trash = AlbumService.DeleteAsync(trashing.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, day.Id);
            var into = AlbumService.SaveAsync(sorting.ServiceProvider.GetRequiredService<AppDbContext>(), connections, options, anna.Id, third.Id,
                new AlbumInput(storage.Id, "Archiv", null, "Tag 3", null, null));
            await Task.Delay(1000);
            go.SetResult();
            Assert.Empty((await move.WaitAsync(TimeSpan.FromSeconds(60))).Errors);
            trashed = await trash.WaitAsync(TimeSpan.FromSeconds(60));
            archived = await into.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            go.TrySetResult();
            connections.WrapForTests = null;
        }

        // Tag 2 went into the trash from where the move put it, Tag 3 into Archiv from there
        Assert.True(trashed.Ok, trashed.Error);
        Assert.Empty(archived.Errors);
        db.ChangeTracker.Clear();
        Assert.Equal("Urlaube/2024.07.14 Gardasee/Tag 2/PXL_2.jpg", (await db.TrashItems.AsNoTracking().SingleAsync(t => t.FileName == "PXL_2.jpg")).OriginalPath);
        Assert.False(await db.Albums.AnyAsync(a => a.Id == day.Id));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Urlaube", "2024.07.14 Gardasee", "Tag 2")));
        Assert.True(await db.Albums.AnyAsync(a => a.Id == third.Id && a.Path == "Archiv/Tag 3"));
        Assert.True(Directory.Exists(Path.Combine(Photos, "Archiv", "Tag 3")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Urlaube", "2024.07.14 Gardasee", "Tag 3")));
        Assert.Equal(["PXL_1.jpg"], await db.Media.Where(m => m.Path.StartsWith("Urlaube/2024.07.14 Gardasee/")).Select(m => m.FileName).ToListAsync());
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
    }

    /// <summary>
    /// Runs <paramref name="first"/> until the storage moved the folder <paramref name="from"/> (its records not yet), then <paramref name="meanwhile"/>, which
    /// read their albums and wait for the storage, and lets the first go a second later.
    /// </summary>
    private static async Task WhileMovingAsync(StorageConnections connections, string from, Func<Task> first, Func<Task> meanwhile)
    {
        var moving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connections.WrapForTests = inner => new Hooked(inner)
        {
            WhileMoving = async path =>
            {
                if (path == from)
                {
                    moving.TrySetResult();
                    await go.Task;
                }
            },
        };
        try
        {
            var move = first();
            await moving.Task.WaitAsync(TimeSpan.FromSeconds(60));
            var others = meanwhile();
            await Task.Delay(1000);
            go.SetResult();
            await move.WaitAsync(TimeSpan.FromSeconds(60));
            await others.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            go.TrySetResult();
            connections.WrapForTests = null;
        }
    }

    [DbFact]
    public async Task An_album_that_waited_for_a_move_of_the_album_it_lies_in_or_goes_into_follows_that_move_and_makes_no_folder_at_the_old_place()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Urlaube", null, null))).Errors);
        foreach (var day in new[] { "Tag 3", "Tag 4" })
        {
            Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, "2024/2024.07.14 Gardasee", null, day, null, null))).Errors);
        }

        var gardasee = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee");
        var second = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee/Tag 2");
        var third = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee/Tag 3");
        var neujahr = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2025/2025.01.01 Neujahr");

        // the folder of Gardasee is moving into Urlaube when ThixPhoto renames Tag 2 where it lies (it sends the folder it read: "2024/2024.07.14 Gardasee"),
        // the web puts Tag 3 into Tag 4 beside it and Neujahr into Gardasee: each read its album and the folder it goes into, and waits for the storage
        using var app = _services!.CreateScope();
        using var sorting = _services!.CreateScope();
        using var joining = _services!.CreateScope();
        Task<LibraryChange<Album>>? rename = null;
        Task<(bool Found, List<FieldError> Errors)>? move = null, sort = null, join = null;
        await WhileMovingAsync(connections, gardasee.Path,
            () => move = AlbumService.SaveAsync(db, connections, options, anna.Id, gardasee.Id,
                new AlbumInput(storage.Id, "Urlaube", new DateOnly(2024, 7, 14), "Gardasee", null, null)),
            () =>
            {
                rename = AlbumService.RenameAtAsync(app.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, storage.Id,
                    "2024/2024.07.14 Gardasee/Tag 2", "2024/2024.07.14 Gardasee/Tag 2b");
                sort = AlbumService.SaveAsync(sorting.ServiceProvider.GetRequiredService<AppDbContext>(), connections, options, anna.Id, third.Id,
                    new AlbumInput(storage.Id, "2024/2024.07.14 Gardasee/Tag 4", null, "Tag 3", null, null));
                join = AlbumService.SaveAsync(joining.ServiceProvider.GetRequiredService<AppDbContext>(), connections, options, anna.Id, neujahr.Id,
                    new AlbumInput(storage.Id, "2024/2024.07.14 Gardasee", new DateOnly(2025, 1, 1), "Neujahr", null, null));
                return Task.WhenAll(rename, sort, join);
            });

        // Tag 2 is renamed where the move put it, Tag 3 went into Tag 4 there and Neujahr into Gardasee there – none pulled out into the old place made again
        Assert.Empty((await move!).Errors);
        var renamed = await rename!;
        Assert.True(renamed.Ok, renamed.Message);
        Assert.Equal("Urlaube/2024.07.14 Gardasee/Tag 2b", renamed.Value!.Path);
        Assert.Empty((await sort!).Errors);
        Assert.Empty((await join!).Errors);
        db.ChangeTracker.Clear();
        Assert.True(await db.Albums.AnyAsync(a => a.Id == second.Id && a.Path == "Urlaube/2024.07.14 Gardasee/Tag 2b"));
        Assert.True(await db.Albums.AnyAsync(a => a.Id == third.Id && a.Path == "Urlaube/2024.07.14 Gardasee/Tag 4/Tag 3"));
        Assert.True(await db.Albums.AnyAsync(a => a.Id == neujahr.Id && a.Path == "Urlaube/2024.07.14 Gardasee/2025.01.01 Neujahr"));
        Assert.Equal("Urlaube/2024.07.14 Gardasee/Tag 2b/PXL_2.jpg", (await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "PXL_2.jpg")).Path);
        Assert.Equal("Urlaube/2024.07.14 Gardasee/2025.01.01 Neujahr/IMG_3.jpg", (await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_3.jpg")).Path);
        Assert.True(File.Exists(Path.Combine(Photos, "Urlaube", "2024.07.14 Gardasee", "Tag 2b", "PXL_2.jpg")));
        Assert.True(Directory.Exists(Path.Combine(Photos, "Urlaube", "2024.07.14 Gardasee", "Tag 4", "Tag 3")));
        Assert.True(File.Exists(Path.Combine(Photos, "Urlaube", "2024.07.14 Gardasee", "2025.01.01 Neujahr", "IMG_3.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "2024")));
        Assert.False(await db.Albums.IgnoreQueryFilters().AnyAsync(a => a.Path.StartsWith("2024/")));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
    }

    [DbFact]
    public async Task A_rename_of_the_apps_stays_in_the_album_a_move_took_it_with_and_a_move_into_an_album_trashed_meanwhile_is_refused()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        foreach (var top in new[] { "Urlaube", "Reisen" })
        {
            Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, top, null, null))).Errors);
        }

        Assert.True((await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, "2024/2024.07.14 Gardasee", "Urlaube/2024.07.14 Gardasee")).Ok);
        db.ChangeTracker.Clear();
        var urlaube = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Urlaube");
        var gardasee = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Urlaube/2024.07.14 Gardasee");

        // Urlaube is moving into Reisen when ThixPhoto renames Gardasee in it (path and new path in "Urlaube"): it is renamed in Urlaube, where Urlaube is now
        using (var app = _services!.CreateScope())
        {
            Task<LibraryChange<Album>>? rename = null;
            await WhileMovingAsync(connections, urlaube.Path,
                async () => Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, urlaube.Id,
                    new AlbumInput(storage.Id, "Reisen", null, "Urlaube", null, null))).Errors),
                () => rename = AlbumService.RenameAtAsync(app.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, storage.Id,
                    "Urlaube/2024.07.14 Gardasee", "Urlaube/2024.07.14 Gardasee am See"));
            var renamed = await rename!;
            Assert.True(renamed.Ok, renamed.Message);
            Assert.Equal("Reisen/Urlaube/2024.07.14 Gardasee am See", renamed.Value!.Path);
        }

        db.ChangeTracker.Clear();
        Assert.True(await db.Albums.AnyAsync(a => a.Id == gardasee.Id && a.Path == "Reisen/Urlaube/2024.07.14 Gardasee am See"));
        Assert.Equal("Reisen/Urlaube/2024.07.14 Gardasee am See/Tag 2/PXL_2.jpg", (await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "PXL_2.jpg")).Path);
        Assert.False(Directory.Exists(Path.Combine(Photos, "Urlaube")));
        Assert.True(File.Exists(Path.Combine(Photos, "Reisen", "Urlaube", "2024.07.14 Gardasee am See", "Tag 2", "PXL_2.jpg")));

        // Urlaube goes into the trash while ThixPhoto moves Neujahr into Gardasee in it and the web the wedding into Urlaube: both refused, nothing is made at
        // the place of the album gone, and both stay where they are
        var neujahr = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2025/2025.01.01 Neujahr");
        var hochzeit = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2023.11.09 Hochzeit Julius");
        using (var app = _services!.CreateScope())
        using (var web = _services!.CreateScope())
        {
            Task<LibraryChange<Album>>? into = null;
            Task<(bool Found, List<FieldError> Errors)>? save = null;
            await WhileMovingAsync(connections, "Reisen/Urlaube",
                async () => Assert.True((await AlbumService.DeleteAsync(db, connections, anna.Id, urlaube.Id)).Ok),
                () =>
                {
                    into = AlbumService.RenameAtAsync(app.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, storage.Id,
                        "2025/2025.01.01 Neujahr", "Reisen/Urlaube/2024.07.14 Gardasee am See/2025.01.01 Neujahr");
                    save = AlbumService.SaveAsync(web.ServiceProvider.GetRequiredService<AppDbContext>(), connections, options, anna.Id, hochzeit.Id,
                        new AlbumInput(storage.Id, "Reisen/Urlaube", new DateOnly(2023, 11, 9), "Hochzeit Julius", null, null));
                    return Task.WhenAll(into, save);
                });
            Assert.Equal((ChangeStatus.Conflict, "newPath"), Status(await into!));
            var saved = await save!;
            Assert.True(saved.Found);
            Assert.Equal(["ParentFolder"], Fields(saved));
            Assert.Contains("Urlaube", saved.Errors[0].Message, StringComparison.Ordinal);
        }

        db.ChangeTracker.Clear();
        Assert.True(await db.Albums.AnyAsync(a => a.Id == neujahr.Id && a.Path == "2025/2025.01.01 Neujahr"));
        Assert.True(await db.Albums.AnyAsync(a => a.Id == hochzeit.Id && a.Path == "2023.11.09 Hochzeit Julius"));
        Assert.True(File.Exists(Path.Combine(Photos, "2025", "2025.01.01 Neujahr", "IMG_3.jpg")));
        Assert.True(File.Exists(Path.Combine(Photos, "2023.11.09 Hochzeit Julius", "IMG_1.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Reisen", "Urlaube")));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
    }

    /// <summary>
    /// Runs <paramref name="request"/> until it listed the folder <paramref name="listed"/> on the storage (looking up the folder it goes into), then
    /// <paramref name="meanwhile"/> to its end – changes that commit after the request read its album and before it looks at the records of that folder – and
    /// lets the request go on.
    /// </summary>
    private static Task<T> AfterListingAsync<T>(StorageConnections connections, string listed, Func<Task<T>> request, Func<Task> meanwhile)
        => AtListingAsync(connections, listed, before: false, request, meanwhile);

    /// <summary>
    /// Runs <paramref name="request"/> until it is about to list the folder <paramref name="listed"/> on the storage for the first time (looking up the folder it
    /// goes into), then <paramref name="meanwhile"/> to its end – a change that commits after the request read its album and before it looked at that folder –,
    /// and lets the request go on.
    /// </summary>
    private static Task<T> BeforeListingAsync<T>(StorageConnections connections, string listed, Func<Task<T>> request, Func<Task> meanwhile)
        => AtListingAsync(connections, listed, before: true, request, meanwhile);

    private static async Task<T> AtListingAsync<T>(StorageConnections connections, string listed, bool before, Func<Task<T>> request, Func<Task> meanwhile)
    {
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var once = 0;
        async Task PauseAsync(string path)
        {
            if (path == listed && Interlocked.Exchange(ref once, 1) == 0)
            {
                paused.TrySetResult();
                await go.Task;
            }
        }

        connections.WrapForTests = inner => before ? new Hooked(inner) { BeforeList = PauseAsync } : new Hooked(inner) { AfterList = PauseAsync };
        try
        {
            var running = request();
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(60));
            await meanwhile().WaitAsync(TimeSpan.FromSeconds(60));
            go.SetResult();
            return await running.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            go.TrySetResult();
            connections.WrapForTests = null;
        }
    }

    [DbFact]
    public async Task A_move_into_a_folder_of_the_album_it_lies_in_follows_that_album_when_its_move_commits_while_the_request_looks_the_folder_up()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        foreach (var top in new[] { "Urlaube", "Reisen" })
        {
            Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, top, null, null))).Errors);
        }

        foreach (var day in new[] { "Tag 3", "Tag 4" })
        {
            Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, "Urlaube", null, day, null, null))).Errors);
        }

        Assert.True((await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, "2025/2025.01.01 Neujahr", "Urlaube/2025.01.01 Neujahr")).Ok);
        db.ChangeTracker.Clear();
        var urlaube = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Urlaube");
        var neujahr = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Urlaube/2025.01.01 Neujahr");
        var third = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Urlaube/Tag 3");

        // the web puts Neujahr into Tag 4 beside it: it read Neujahr in Urlaube and has listed Urlaube for Tag 4 when Urlaube goes into Reisen, folder and records,
        // before it looks at the records of Tag 4 – Neujahr goes into Tag 4 where Urlaube is now, not into a folder "Urlaube/Tag 4" made again at the top
        using (var web = _services!.CreateScope())
        {
            var saved = await AfterListingAsync(connections, "Urlaube",
                () => AlbumService.SaveAsync(web.ServiceProvider.GetRequiredService<AppDbContext>(), connections, options, anna.Id, neujahr.Id,
                    new AlbumInput(storage.Id, "Urlaube/Tag 4", new DateOnly(2025, 1, 1), "Neujahr", null, null)),
                async () => Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, urlaube.Id,
                    new AlbumInput(storage.Id, "Reisen", null, "Urlaube", null, null))).Errors));
            Assert.Empty(saved.Errors);
        }

        db.ChangeTracker.Clear();
        Assert.True(await db.Albums.AnyAsync(a => a.Id == neujahr.Id && a.Path == "Reisen/Urlaube/Tag 4/2025.01.01 Neujahr"));
        Assert.Equal("Reisen/Urlaube/Tag 4/2025.01.01 Neujahr/IMG_3.jpg", (await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_3.jpg")).Path);
        Assert.True(File.Exists(Path.Combine(Photos, "Reisen", "Urlaube", "Tag 4", "2025.01.01 Neujahr", "IMG_3.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Urlaube")));

        // ThixPhoto renames Neujahr into Tag 3 (it sends "Reisen/Urlaube/Tag 3/…"): it read Neujahr in Tag 4 and has listed Reisen/Urlaube for Tag 3 when Urlaube
        // goes back to the top – Neujahr goes into Tag 3 where Urlaube is now, not into a folder made again in Reisen, the album above that stayed
        using (var app = _services!.CreateScope())
        {
            var renamed = await AfterListingAsync(connections, "Reisen/Urlaube",
                () => AlbumService.RenameAtAsync(app.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, storage.Id,
                    "Reisen/Urlaube/Tag 4/2025.01.01 Neujahr", "Reisen/Urlaube/Tag 3/2025.01.01 Neujahr"),
                async () => Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, urlaube.Id,
                    new AlbumInput(storage.Id, string.Empty, null, "Urlaube", null, null))).Errors));
            Assert.True(renamed.Ok, renamed.Message);
            Assert.Equal("Urlaube/Tag 3/2025.01.01 Neujahr", renamed.Value!.Path);
        }

        db.ChangeTracker.Clear();
        Assert.True(await db.Albums.AnyAsync(a => a.Id == neujahr.Id && a.Path == "Urlaube/Tag 3/2025.01.01 Neujahr"));
        Assert.True(File.Exists(Path.Combine(Photos, "Urlaube", "Tag 3", "2025.01.01 Neujahr", "IMG_3.jpg")));
        Assert.Empty(Folders(Path.Combine(Photos, "Reisen")));

        // the web puts Neujahr into a folder in Tag 3: it read Neujahr in Tag 3 and has listed Tag 3 when Neujahr goes out of Tag 3 and Tag 3 into the trash –
        // refused, nothing is made where Tag 3 was, and Neujahr stays where it went
        using (var web = _services!.CreateScope())
        {
            var saved = await AfterListingAsync(connections, "Urlaube/Tag 3",
                () => AlbumService.SaveAsync(web.ServiceProvider.GetRequiredService<AppDbContext>(), connections, options, anna.Id, neujahr.Id,
                    new AlbumInput(storage.Id, "Urlaube/Tag 3/Abends", new DateOnly(2025, 1, 1), "Neujahr", null, null)),
                async () =>
                {
                    Assert.True((await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, "Urlaube/Tag 3/2025.01.01 Neujahr", "Urlaube/2025.01.01 Neujahr")).Ok);
                    db.ChangeTracker.Clear();
                    Assert.True((await AlbumService.DeleteAsync(db, connections, anna.Id, third.Id)).Ok);
                });
            Assert.True(saved.Found);
            Assert.Equal(["ParentFolder"], Fields(saved));
            Assert.Contains("Tag 3", saved.Errors[0].Message, StringComparison.Ordinal);
        }

        db.ChangeTracker.Clear();
        Assert.True(await db.Albums.AnyAsync(a => a.Id == neujahr.Id && a.Path == "Urlaube/2025.01.01 Neujahr"));
        Assert.True(File.Exists(Path.Combine(Photos, "Urlaube", "2025.01.01 Neujahr", "IMG_3.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Urlaube", "Tag 3")));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
    }

    [DbFact]
    public async Task A_move_into_a_folder_of_the_album_it_lies_in_follows_that_album_also_typed_in_another_case_or_gone_between_two_levels_of_the_look()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        foreach (var top in new[] { "Urlaube", "Reisen" })
        {
            Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, top, null, null))).Errors);
        }

        foreach (var day in new[] { "Tag 3", "Tag 4" })
        {
            Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, "Urlaube", null, day, null, null))).Errors);
        }

        Assert.True((await AlbumService.RenameAtAsync(db, connections, anna.Id, storage.Id, "2025/2025.01.01 Neujahr", "Urlaube/2025.01.01 Neujahr")).Ok);
        db.ChangeTracker.Clear();
        var urlaube = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Urlaube");
        var neujahr = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Urlaube/2025.01.01 Neujahr");

        // the web puts Neujahr into Tag 4 beside it, typed "urlaube/Tag 4" (the folder Urlaube IS that folder): it read Neujahr in Urlaube when Urlaube goes into
        // Reisen, folder and records, before it lists the top – the folder typed is gone, and Neujahr goes into Tag 4 where Urlaube is now, not into a folder
        // "urlaube/Tag 4" made at the top
        using (var web = _services!.CreateScope())
        {
            var saved = await BeforeListingAsync(connections, string.Empty,
                () => AlbumService.SaveAsync(web.ServiceProvider.GetRequiredService<AppDbContext>(), connections, options, anna.Id, neujahr.Id,
                    new AlbumInput(storage.Id, "urlaube/Tag 4", new DateOnly(2025, 1, 1), "Neujahr", null, null)),
                async () => Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, urlaube.Id,
                    new AlbumInput(storage.Id, "Reisen", null, "Urlaube", null, null))).Errors));
            Assert.Empty(saved.Errors);
        }

        db.ChangeTracker.Clear();
        Assert.True(await db.Albums.AnyAsync(a => a.Id == neujahr.Id && a.Path == "Reisen/Urlaube/Tag 4/2025.01.01 Neujahr"));
        Assert.True(File.Exists(Path.Combine(Photos, "Reisen", "Urlaube", "Tag 4", "2025.01.01 Neujahr", "IMG_3.jpg")));
        Assert.DoesNotContain(Folders(Photos), f => string.Equals(f, "Urlaube", StringComparison.OrdinalIgnoreCase));

        // ThixPhoto renames Neujahr into Tag 3 (it sends "Reisen/Urlaube/Tag 3/…"): it has listed Reisen and found Urlaube in it when Urlaube goes back to the top,
        // so the folder it looks into next is gone – Neujahr goes into Tag 3 where Urlaube is now (not 500 "Das gibt es hier nicht (mehr).")
        using (var app = _services!.CreateScope())
        {
            var renamed = await AfterListingAsync(connections, "Reisen",
                () => AlbumService.RenameAtAsync(app.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, storage.Id,
                    "Reisen/Urlaube/Tag 4/2025.01.01 Neujahr", "Reisen/Urlaube/Tag 3/2025.01.01 Neujahr"),
                async () => Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, urlaube.Id,
                    new AlbumInput(storage.Id, string.Empty, null, "Urlaube", null, null))).Errors));
            Assert.True(renamed.Ok, renamed.Message);
            Assert.Equal("Urlaube/Tag 3/2025.01.01 Neujahr", renamed.Value!.Path);
        }

        db.ChangeTracker.Clear();
        Assert.True(File.Exists(Path.Combine(Photos, "Urlaube", "Tag 3", "2025.01.01 Neujahr", "IMG_3.jpg")));
        Assert.Empty(Folders(Path.Combine(Photos, "Reisen")));

        // the web puts Neujahr into Tag 4 again: it has listed the top and found Urlaube there when Urlaube goes into Reisen – Neujahr goes into Tag 4 where Urlaube
        // is now, not „Das gibt es hier nicht (mehr).“ at "Liegt in"
        using (var web = _services!.CreateScope())
        {
            var saved = await AfterListingAsync(connections, string.Empty,
                () => AlbumService.SaveAsync(web.ServiceProvider.GetRequiredService<AppDbContext>(), connections, options, anna.Id, neujahr.Id,
                    new AlbumInput(storage.Id, "Urlaube/Tag 4", new DateOnly(2025, 1, 1), "Neujahr", null, null)),
                async () => Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, urlaube.Id,
                    new AlbumInput(storage.Id, "Reisen", null, "Urlaube", null, null))).Errors));
            Assert.Empty(saved.Errors);
        }

        db.ChangeTracker.Clear();
        Assert.True(await db.Albums.AnyAsync(a => a.Id == neujahr.Id && a.Path == "Reisen/Urlaube/Tag 4/2025.01.01 Neujahr"));
        Assert.Equal("Reisen/Urlaube/Tag 4/2025.01.01 Neujahr/IMG_3.jpg", (await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_3.jpg")).Path);
        Assert.True(File.Exists(Path.Combine(Photos, "Reisen", "Urlaube", "Tag 4", "2025.01.01 Neujahr", "IMG_3.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Urlaube")));

        // a folder the look saw go that no album it lies in took along is refused, never made again: a new album typed into "Reisen/Urlaube/Tag 3" whose look
        // found Urlaube in Reisen when Urlaube goes back to the top, and ThixPhoto moving Hochzeit (at the top, in no album) into "Urlaube/Tag 4/…" whose look
        // found Urlaube at the top when Urlaube goes into Reisen – nothing made where Urlaube was
        var hochzeit = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2023.11.09 Hochzeit Julius");
        using (var web = _services!.CreateScope())
        {
            var created = await AfterListingAsync(connections, "Reisen",
                () => AlbumService.CreateAsync(web.ServiceProvider.GetRequiredService<AppDbContext>(), connections, options, anna.Id,
                    new AlbumInput(storage.Id, "Reisen/Urlaube/Tag 3", null, "Abends", null, null)),
                async () => Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, urlaube.Id,
                    new AlbumInput(storage.Id, string.Empty, null, "Urlaube", null, null))).Errors));
            Assert.Null(created.Id);
            Assert.Equal(["ParentFolder"], created.Errors.Select(e => e.Field).ToArray());
            Assert.Contains("Reisen/Urlaube", created.Errors[0].Message, StringComparison.Ordinal);
            Assert.Empty(Folders(Path.Combine(Photos, "Reisen")));
        }

        db.ChangeTracker.Clear();
        using (var app = _services!.CreateScope())
        {
            var refused = await AfterListingAsync(connections, string.Empty,
                () => AlbumService.RenameAtAsync(app.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, storage.Id,
                    "2023.11.09 Hochzeit Julius", "Urlaube/Tag 4/2023.11.09 Hochzeit Julius"),
                async () => Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, urlaube.Id,
                    new AlbumInput(storage.Id, "Reisen", null, "Urlaube", null, null))).Errors));
            Assert.Equal((ChangeStatus.Conflict, "newPath"), Status(refused));
        }

        db.ChangeTracker.Clear();
        Assert.True(await db.Albums.AnyAsync(a => a.Id == hochzeit.Id && a.Path == "2023.11.09 Hochzeit Julius"));
        Assert.True(File.Exists(Path.Combine(Photos, "2023.11.09 Hochzeit Julius", "IMG_1.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Urlaube")));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
    }

    [DbFact]
    public async Task A_move_into_a_folder_in_an_album_that_moves_meanwhile_goes_into_that_folder_where_the_move_put_it()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, "Urlaube", null, null))).Errors);
        Directory.CreateDirectory(Path.Combine(Photos, "2024", "2024.07.14 Gardasee", "Abends")); // a plain folder in Gardasee, no album
        var gardasee = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2024/2024.07.14 Gardasee");
        var neujahr = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2025/2025.01.01 Neujahr");
        var hochzeit = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2023.11.09 Hochzeit Julius");

        // the folder of Gardasee is moving into Urlaube when the web puts Neujahr into the folder Abends in it and ThixPhoto Hochzeit (typed "gardasee": the folder
        // of Gardasee IS that folder): each read its album and looked up the folder while the records of Gardasee were where they were, and waits for the storage
        using var web = _services!.CreateScope();
        using var app = _services!.CreateScope();
        Task<(bool Found, List<FieldError> Errors)>? move = null, save = null;
        Task<LibraryChange<Album>>? rename = null;
        await WhileMovingAsync(connections, gardasee.Path,
            () => move = AlbumService.SaveAsync(db, connections, options, anna.Id, gardasee.Id,
                new AlbumInput(storage.Id, "Urlaube", new DateOnly(2024, 7, 14), "Gardasee", null, null)),
            () =>
            {
                save = AlbumService.SaveAsync(web.ServiceProvider.GetRequiredService<AppDbContext>(), connections, options, anna.Id, neujahr.Id,
                    new AlbumInput(storage.Id, "2024/2024.07.14 Gardasee/Abends", new DateOnly(2025, 1, 1), "Neujahr", null, null));
                rename = AlbumService.RenameAtAsync(app.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, storage.Id,
                    "2023.11.09 Hochzeit Julius", "2024/2024.07.14 gardasee/Abends/2023.11.09 Hochzeit Julius");
                return Task.WhenAll(save, rename);
            });

        // both went into Abends where the move put it – not into Gardasee itself, and no folder 2024 is made again
        Assert.Empty((await move!).Errors);
        Assert.Empty((await save!).Errors);
        var renamed = await rename!;
        Assert.True(renamed.Ok, renamed.Message);
        Assert.Equal("Urlaube/2024.07.14 Gardasee/Abends/2023.11.09 Hochzeit Julius", renamed.Value!.Path);
        db.ChangeTracker.Clear();
        Assert.True(await db.Albums.AnyAsync(a => a.Id == neujahr.Id && a.Path == "Urlaube/2024.07.14 Gardasee/Abends/2025.01.01 Neujahr"));
        Assert.True(await db.Albums.AnyAsync(a => a.Id == hochzeit.Id && a.Path == "Urlaube/2024.07.14 Gardasee/Abends/2023.11.09 Hochzeit Julius"));
        Assert.Equal("Urlaube/2024.07.14 Gardasee/Abends/2025.01.01 Neujahr/IMG_3.jpg", (await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_3.jpg")).Path);
        Assert.True(File.Exists(Path.Combine(Photos, "Urlaube", "2024.07.14 Gardasee", "Abends", "2025.01.01 Neujahr", "IMG_3.jpg")));
        Assert.True(File.Exists(Path.Combine(Photos, "Urlaube", "2024.07.14 Gardasee", "Abends", "2023.11.09 Hochzeit Julius", "IMG_1.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "2024")));
        Assert.False(await db.Albums.IgnoreQueryFilters().AnyAsync(a => a.Path.StartsWith("2024/")));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
    }

    [DbFact]
    public async Task A_save_of_a_page_made_before_a_move_or_a_trash_is_chosen_again_and_makes_no_folder_at_the_old_place()
    {
        var (storage, anna, _) = await SetUpNestingAsync();
        var db = _database!.Db;
        var (connections, options) = AlbumTools();
        foreach (var top in new[] { "Urlaube", "Reisen" })
        {
            Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, null, null, top, null, null))).Errors);
        }

        foreach (var day in new[] { "Tag 3", "Tag 4" })
        {
            Assert.Empty((await AlbumService.CreateAsync(db, connections, options, anna.Id, new AlbumInput(storage.Id, "Urlaube", null, day, null, null))).Errors);
        }

        db.ChangeTracker.Clear();
        var urlaube = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Urlaube");
        var reisen = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Reisen");
        var third = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Urlaube/Tag 3");
        var neujahr = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2025/2025.01.01 Neujahr");

        // the edit page of Tag 3 shows it in Urlaube and offers Urlaube/Tag 4; then Urlaube goes into Reisen. Tag 3 put into "Urlaube/Tag 4" on that page – typed or
        // chosen from the suggestions – is refused: it lies in Reisen/Urlaube now, the person chooses again, and nothing is made at the top
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, urlaube.Id, new AlbumInput(storage.Id, "Reisen", null, "Urlaube", null, null))).Errors);
        db.ChangeTracker.Clear();
        foreach (var offered in new[] { false, true })
        {
            var stale = await AlbumService.SaveAsync(db, connections, options, anna.Id, third.Id,
                new AlbumInput(storage.Id, "Urlaube/Tag 4", null, "Tag 3", null, null, ParentShown: "Urlaube", ParentOffered: offered));
            Assert.True(stale.Found);
            Assert.Equal(["ParentFolder"], Fields(stale));
            Assert.Contains("Reisen/Urlaube", stale.Errors[0].Message, StringComparison.Ordinal);
            db.ChangeTracker.Clear();
        }

        Assert.True(await db.Albums.AnyAsync(a => a.Id == third.Id && a.Path == "Reisen/Urlaube/Tag 3"));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Urlaube")));

        // the same page with "Liegt in" as it showed it (no folder sent) renames it where it lies; one naming where it lies now moves nothing
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, third.Id,
            new AlbumInput(storage.Id, null, null, "Tag 3b", null, null, ParentShown: "Urlaube"))).Errors);
        db.ChangeTracker.Clear();
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, third.Id,
            new AlbumInput(storage.Id, "Reisen/Urlaube", null, "Tag 3b", null, null, ParentShown: "Urlaube", ParentOffered: true))).Errors);
        db.ChangeTracker.Clear();
        Assert.True(await db.Albums.AnyAsync(a => a.Id == third.Id && a.Path == "Reisen/Urlaube/Tag 3b"));

        // the page as it is now puts it into Tag 4
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, third.Id,
            new AlbumInput(storage.Id, "Reisen/Urlaube/Tag 4", null, "Tag 3b", null, null, ParentShown: "Reisen/Urlaube", ParentOffered: true))).Errors);
        db.ChangeTracker.Clear();
        Assert.True(await db.Albums.AnyAsync(a => a.Id == third.Id && a.Path == "Reisen/Urlaube/Tag 4/Tag 3b"));

        // the edit page of Neujahr offers Reisen/Urlaube, the page of a new album Reisen/Urlaube/Tag 4; then Urlaube goes into the trash. Neujahr put into it and a new
        // album made in it are refused – the folder is gone – and nothing is made at its old place
        Assert.True((await AlbumService.DeleteAsync(db, connections, anna.Id, urlaube.Id)).Ok);
        db.ChangeTracker.Clear();
        var trashed = await AlbumService.SaveAsync(db, connections, options, anna.Id, neujahr.Id,
            new AlbumInput(storage.Id, "Reisen/Urlaube", new DateOnly(2025, 1, 1), "Neujahr", null, null, ParentShown: "2025", ParentOffered: true));
        Assert.Equal(["ParentFolder"], Fields(trashed));
        Assert.Contains("Reisen/Urlaube", trashed.Errors[0].Message, StringComparison.Ordinal);
        db.ChangeTracker.Clear();
        var (made, errors) = await AlbumService.CreateAsync(db, connections, options, anna.Id,
            new AlbumInput(storage.Id, "Reisen/Urlaube/Tag 4", null, "Abends", null, null, ParentOffered: true));
        Assert.Null(made);
        Assert.Equal(["ParentFolder"], errors.Select(e => e.Field).ToArray());
        Assert.Empty(Folders(Path.Combine(Photos, "Reisen")));

        // and a folder a move took away: Reisen goes into Archiv, and Neujahr put into Reisen on a page made before is refused
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, reisen.Id, new AlbumInput(storage.Id, "Archiv", null, "Reisen", null, null))).Errors);
        db.ChangeTracker.Clear();
        var moved = await AlbumService.SaveAsync(db, connections, options, anna.Id, neujahr.Id,
            new AlbumInput(storage.Id, "Reisen", new DateOnly(2025, 1, 1), "Neujahr", null, null, ParentShown: "2025", ParentOffered: true));
        Assert.Equal(["ParentFolder"], Fields(moved));
        Assert.Contains("Reisen", moved.Errors[0].Message, StringComparison.Ordinal);
        db.ChangeTracker.Clear();
        Assert.False(Directory.Exists(Path.Combine(Photos, "Reisen")));
        Assert.True(await db.Albums.AnyAsync(a => a.Id == neujahr.Id && a.Path == "2025/2025.01.01 Neujahr"));
        Assert.True(File.Exists(Path.Combine(Photos, "2025", "2025.01.01 Neujahr", "IMG_3.jpg")));
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
    }

    [DbFact]
    public async Task An_upload_a_restore_or_a_photo_moved_into_an_album_while_a_scan_writes_or_reads_leaves_none_of_the_photos_of_the_NAS_in_it_out()
    {
        var (storage, anna, _) = await SetUpAsync();
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var (connections, _) = AlbumTools();
        var indexer = _services!.GetRequiredService<MediaIndexer>();
        var upload = Path.Combine(_folder!.Root, "upload.jpg");
        Picture(upload, "#20ffff-#802020", new DateTime(2025, 1, 2, 9, 0, 0));
        await indexer.IndexLocalAsync(upload, "UP.jpg", null, CancellationToken.None); // read once before: the upload below reaches the storage at once
        const string gardasee = "2024/2024.07.14 Gardasee";
        var album = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == gardasee);

        // 600 photos are copied into Gardasee on the NAS; an app uploads one into that album while the scan writes the first part of their records: it waits for
        // that part, and the part after it writes the rest of the NAS's photos – the upload made no album and moved none of them
        for (var i = 0; i < 600; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(Photos, "2024", "2024.07.14 Gardasee", $"NAS_{i:D4}.jpg"), BitConverter.GetBytes(i)); // a record before any reading
        }

        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _saving.Adding = async () =>
        {
            if (writing.TrySetResult())
            {
                await asked.Task.WaitAsync(TimeSpan.FromSeconds(60));
            }
        };
        ScanProgress progress;
        try
        {
            var scan = ScanAsync(storage.Id);
            await writing.Task.WaitAsync(TimeSpan.FromSeconds(60));
            using var scope = _services!.CreateScope();
            var uploading = AppLibrary.ImportAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), connections, indexer, anna.Id, storage.Id, gardasee, "UP.jpg", null, upload, keepDuplicate: true);
            await Task.Delay(1000);
            Assert.False(uploading.IsCompleted); // it waits for the part being written
            asked.SetResult();
            Assert.True((await uploading.WaitAsync(TimeSpan.FromSeconds(60))).Ok);
            progress = await scan.WaitAsync(TimeSpan.FromSeconds(300));
        }
        finally
        {
            _saving.Adding = null;
            asked.TrySetResult();
        }

        Assert.Equal("done", progress.Phase);
        db.ChangeTracker.Clear();
        Assert.Equal(600, await db.Media.CountAsync(m => m.AlbumId == album.Id && m.FileName.StartsWith("NAS_")));
        Assert.True(await db.Media.AnyAsync(m => m.Path == $"{gardasee}/UP.jpg"));

        // two more photos come onto the NAS; while the scan reads the first of them a photo is moved into Gardasee and another one put back into it: the scan
        // writes what it read of both – only the files those changes moved are left for the next scan
        var photo = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_1.jpg");
        var trashed = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "PXL_1.jpg");
        Assert.Equal(1, (await MediaActions.TrashAsync(db, connections, anna.Id, [trashed.Id])).Moved);
        db.ChangeTracker.Clear();
        var item = await db.TrashItems.AsNoTracking().SingleAsync(t => t.MediaId == trashed.Id);
        Picture(Path.Combine(Photos, "2024", "2024.07.14 Gardasee", "NEU_A.jpg"), "#ff40ff-#204020", new DateTime(2024, 7, 16, 8, 0, 0));
        Picture(Path.Combine(Photos, "2024", "2024.07.14 Gardasee", "NEU_B.jpg"), "#40ffff-#402020", new DateTime(2024, 7, 16, 9, 0, 0));
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connections.WrapForTests = inner => new Hooked(inner)
        {
            AfterRead = async path =>
            {
                if (path == $"{gardasee}/NEU_A.jpg")
                {
                    read.TrySetResult();
                    await go.Task;
                }
            },
        };
        try
        {
            var scan = ScanAsync(storage.Id);
            await read.Task.WaitAsync(TimeSpan.FromSeconds(60));
            using (var moving = _services!.CreateScope())
            {
                var moved = await MediaActions.MoveAsync(moving.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, storage.Id, [photo.Id], gardasee);
                Assert.True(moved.Ok, moved.Message);
            }

            using (var restoring = _services!.CreateScope())
            {
                var restored = await TrashService.RestoreAsync(restoring.ServiceProvider.GetRequiredService<AppDbContext>(), connections, anna.Id, storage.Id, [item.Id]);
                Assert.True(restored.Ok, restored.Message);
            }

            go.SetResult();
            progress = await scan.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            go.TrySetResult();
            connections.WrapForTests = null;
        }

        Assert.Equal(("done", 0), (progress.Phase, progress.Failed));
        db.ChangeTracker.Clear();
        var neu = await db.Media.AsNoTracking().Where(m => m.FileName.StartsWith("NEU_")).OrderBy(m => m.FileName).ToListAsync();
        Assert.Equal([$"{gardasee}/NEU_A.jpg", $"{gardasee}/NEU_B.jpg"], neu.Select(m => m.Path));
        Assert.All(neu, m => Assert.Equal((ThumbState.Ready, true), (m.ThumbState, m.ContentHash.Length > 0)));
        Assert.Equal($"{gardasee}/IMG_1.jpg", (await db.Media.SingleAsync(m => m.Id == photo.Id)).Path);
        Assert.Equal($"{gardasee}/PXL_1.jpg", (await db.Media.SingleAsync(m => m.Id == trashed.Id)).Path);
        Assert.Equal(0, (await ScanAsync(storage.Id)).Removed);
    }

    [DbFact]
    public async Task A_trash_of_photos_the_person_leaves_is_finished_with_the_numbers_of_its_albums()
    {
        var (storage, anna, _) = await SetUpAsync();
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var (connections, _) = AlbumTools();
        var hochzeit = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "2023.11.09 Hochzeit Julius");
        Assert.Equal(2, hochzeit.MediaCount);
        var ids = await db.Media.AsNoTracking().Where(m => m.AlbumId == hochzeit.Id).Select(m => m.Id).ToListAsync();

        // the person leaves the page while the first photo goes into the trash: the second one goes all the same, and the album says it is empty
        using var leaving = new CancellationTokenSource();
        connections.WrapForTests = inner => new Hooked(inner) { AfterMove = leaving.Cancel };
        TrashResult trashed;
        try
        {
            trashed = await MediaActions.TrashAsync(db, connections, anna.Id, ids, leaving.Token);
        }
        finally
        {
            connections.WrapForTests = null;
        }

        Assert.True(leaving.IsCancellationRequested);
        Assert.Equal((2, 0), (trashed.Moved, trashed.Errors.Count));
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.TrashItems.CountAsync(t => t.MediaId != null && ids.Contains(t.MediaId.Value)));
        var emptied = await db.Albums.AsNoTracking().SingleAsync(a => a.Id == hochzeit.Id);
        Assert.Equal((0, 0L, (DateTime?)null, (DateTime?)null), (emptied.MediaCount, emptied.Bytes, emptied.StartDate, emptied.EndDate));
    }

    [DbFact]
    public async Task A_folder_where_another_storage_begins_stays_when_an_album_empties_it()
    {
        var (storage, anna, _) = await SetUpAsync();
        Picture(Path.Combine(Photos, "Eingang", "2024-07-14", "IMG_E.jpg"), "#40ffc0-#202020", new DateTime(2024, 7, 14, 18, 0, 0));
        var db = _database!.Db;

        // the uploads of a phone go into a storage of their own inside the library: a source of imports
        db.Storages.Add(new Storage { Name = "Eingang", Kind = StorageKind.Local, RootPath = Path.Combine(Photos, "Eingang"), IsLibrary = false });
        await db.SaveChangesAsync();
        await ScanAsync(storage.Id);
        var (connections, options) = AlbumTools();
        var day = await db.Albums.AsNoTracking().SingleAsync(a => a.Path == "Eingang/2024-07-14");

        // the album moves into 2024: Eingang holds nothing now, but it is the top of the other storage and stays
        Assert.Empty((await AlbumService.SaveAsync(db, connections, options, anna.Id, day.Id, new AlbumInput(storage.Id, "2024", day.AlbumDate, string.Empty, null, null))).Errors);
        Assert.True(File.Exists(Path.Combine(Photos, "2024", "2024-07-14", "IMG_E.jpg")));
        Assert.True(Directory.Exists(Path.Combine(Photos, "Eingang")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(Photos, "Eingang")));

        // a storage is the same place whatever the case and the slashes of its folder; a folder beside it or of another kind is another place
        Assert.Equal(["Eingang", "a/b"], StorageFolders.RootsInside(storage, [
            new Storage { Id = 90, Kind = StorageKind.Local, RootPath = Path.Combine(Photos, "Eingang") + Path.DirectorySeparatorChar },
            new Storage { Id = 91, Kind = StorageKind.Local, RootPath = Photos.ToUpperInvariant() + "/a/b" },
            new Storage { Id = 92, Kind = StorageKind.Local, RootPath = Photos + " 2" },
            new Storage { Id = 93, Kind = StorageKind.Sftp, Host = "nas", RootPath = Photos + "/c" },
        ]).Roots);

        // a share is the same place whatever name or address its server is given (a name and its address are one NAS); another share is another place, and a
        // storage of the whole server holds every share
        var share = new Storage { Id = 94, Kind = StorageKind.Smb, Host = "nas.fritz.box", Share = "fotos", RootPath = "/" };
        Assert.Equal(["Eingang", "Familie/Neu"], StorageFolders.RootsInside(share, [
            new Storage { Id = 95, Kind = StorageKind.Smb, Host = "nas", Port = 445, Share = "Fotos", RootPath = "Eingang" },
            new Storage { Id = 96, Kind = StorageKind.Smb, Host = "nas", Share = "Andere", RootPath = "Eingang" },
            new Storage { Id = 97, Kind = StorageKind.Smb, Host = "192.168.178.20", Share = "fotos", RootPath = "Familie/Neu" },
        ]).Roots);
        var server = new Storage { Id = 98, Kind = StorageKind.Smb, Host = "nas.fritz.box", RootPath = "/" };
        Assert.Equal(["fotos/Eingang"], StorageFolders.RootsInside(server, [new Storage { Id = 99, Kind = StorageKind.Smb, Host = "nas", Share = "fotos", RootPath = "Eingang" }]).Roots);

        // an SFTP or FTP library without a folder is the home of its account (/home/max), wherever that lies: a storage at /home/max/Eingang may begin at
        // Eingang – which stays –, and so may one at the home of another account at any folder; the home of the same account, or the top of the server, is no
        // folder inside it
        foreach (var kind in new[] { StorageKind.Sftp, StorageKind.Ftp })
        {
            var home = new Storage { Id = 101, Kind = kind, Host = "nas", Username = "max", RootPath = string.Empty };
            var import = StorageFolders.RootsInside(home, [new Storage { Id = 102, Kind = kind, Host = "nas", Username = "max", RootPath = "/home/max/Eingang" }]);
            Assert.Equal(["home/max/Eingang", "max/Eingang", "Eingang"], import.Roots);
            Assert.True(import.Holds("Eingang"));
            Assert.False(import.Holds("2024"));
            Assert.True(StorageFolders.RootsInside(home, [new Storage { Id = 103, Kind = kind, Host = "nas", Username = "eva", RootPath = " " }]).Holds("2024"));
            var same = StorageFolders.RootsInside(home, [
                new Storage { Id = 104, Kind = kind, Host = "NAS", Username = "max", RootPath = string.Empty },
                new Storage { Id = 105, Kind = kind, Host = "nas", Username = "eva", RootPath = "/" },
            ]);
            Assert.Equal((false, 0), (same.Anywhere, same.Roots.Count));
            Assert.False(same.Holds("Eingang"));
            var fixedTop = new Storage { Id = 107, Kind = kind, Host = "nas", Username = "max", RootPath = "/srv/fotos" };
            Assert.True(StorageFolders.RootsInside(fixedTop, [new Storage { Id = 108, Kind = kind, Host = "nas", Username = "eva", RootPath = string.Empty }]).Holds("2024"));
            Assert.Equal(["Eingang"], StorageFolders.RootsInside(fixedTop, [new Storage { Id = 109, Kind = kind, Host = "other", RootPath = "/srv/fotos/Eingang" }]).Roots);
        }

        // a local folder that is a link into the library is the folder it leads to (Windows without the right to make links: a junction, which needs none)
        var link = Path.Combine(_folder!.Root, "eingang-link");
        try
        {
            Directory.CreateSymbolicLink(link, Path.Combine(Photos, "Eingang"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            using var junction = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, Path.Combine(Photos, "Eingang")])
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            })!;
            await junction.WaitForExitAsync();
            Assert.Equal(0, junction.ExitCode);
        }

        Assert.Equal(["Eingang"], StorageFolders.RootsInside(storage, [new Storage { Id = 100, Kind = StorageKind.Local, RootPath = link }]).Roots);
    }

    /// <summary>Analyses an import, takes every group it suggests into the library (its top) and runs it.</summary>
    private async Task<ImportView> RunImportAsync(Guid token, long userId, long targetStorageId)
    {
        var db = _database!.Db;
        var worker = _services!.GetRequiredService<ImportWorker>();
        var session = await db.ImportSessions.SingleAsync(s => s.Token == token);
        await worker.RunAsync(session.Id, CancellationToken.None);
        db.ChangeTracker.Clear();
        var view = (await ImportService.GetAsync(db, userId, token))!;
        var decision = new ImportDecision(targetStorageId, string.Empty, view.Groups.Select(g => new ImportGroupDecision(g.Id, g.Name, true, null)).ToList());
        Assert.True((await ImportService.DecideAsync(db, userId, token, decision, start: true)).Found);
        await worker.RunAsync(session.Id, CancellationToken.None);
        db.ChangeTracker.Clear();
        view = (await ImportService.GetAsync(db, userId, token))!;
        Assert.Equal((ImportState.Done, 0), (view.State, view.FailedCount));
        return view;
    }

    [DbFact]
    public async Task An_import_takes_the_sidecars_and_the_times_of_the_files_along()
    {
        var (storage, anna, _) = await SetUpAsync();
        var card = Path.Combine(_folder!.Root, "card");
        var time = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        Picture(Path.Combine(card, "Urlaub", "IMG.JPG"), "#e0e020-#202080", new DateTime(2021, 3, 4, 12, 0, 0));
        Picture(Path.Combine(card, "Urlaub", "DSC.JPG"), "#20e0e0-#802020", new DateTime(2021, 3, 4, 13, 0, 0));
        Picture(Path.Combine(card, "Urlaub", "PLAIN.JPG"), "#2020e0-#80e020", new DateTime(2021, 3, 4, 14, 0, 0));
        File.WriteAllText(Path.Combine(card, "Urlaub", "IMG.JPG.xmp"), XmpSidecar.Write(null, new PhotoMarks { Rating = 3 }, DevelopSettings.Default));
        File.WriteAllText(Path.Combine(card, "Urlaub", "DSC.XMP"), XmpSidecar.Write(null, new PhotoMarks { Rating = 2, Keywords = ["Lightroom"] }, DevelopSettings.Default));
        foreach (var file in Directory.GetFiles(Path.Combine(card, "Urlaub")))
        {
            File.SetLastWriteTimeUtc(file, time);
        }

        var db = _database!.Db;
        var source = new Storage { Name = "Karte", Kind = StorageKind.Local, RootPath = card, ForEveryone = false };
        db.Storages.Add(source);
        await db.SaveChangesAsync();
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = source.Id, UserId = anna.Id, Role = AccessRole.Editor });
        await db.SaveChangesAsync();
        _services!.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());

        // copied: the files with their sidecars under MatPhoto's names (Lightroom's too) and with the times they had; the source keeps everything
        var copied = await ImportService.CreateFromStorageAsync(db, anna.Id, source.Id, string.Empty, move: false);
        Assert.True(copied.Ok);
        Assert.Equal(3, (await RunImportAsync(copied.Value, anna.Id, storage.Id)).ImportedCount);
        await ScanAsync(storage.Id);
        db.ChangeTracker.Clear();
        var img = await db.Media.SingleAsync(m => m.FileName == "IMG.JPG");
        var dsc = await db.Media.SingleAsync(m => m.FileName == "DSC.JPG");
        var plain = await db.Media.SingleAsync(m => m.FileName == "PLAIN.JPG");
        Assert.Equal((3, 2, 0), (img.Rating, dsc.Rating, plain.Rating));
        Assert.Equal(["Lightroom"], dsc.Keywords);
        var album = Path.Combine(Photos, AlbumNames.ParentOf(img.Path));
        Assert.Equal(["DSC.JPG", "DSC.JPG.xmp", "IMG.JPG", "IMG.JPG.xmp", "PLAIN.JPG"], Directory.GetFiles(album).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.All(new[] { "IMG.JPG", "DSC.JPG", "PLAIN.JPG" }, name => Assert.Equal(time, File.GetLastWriteTimeUtc(Path.Combine(album, name))));
        Assert.Equal(time, img.FileModified);
        Assert.Equal(5, Directory.GetFiles(Path.Combine(card, "Urlaub")).Length);

        // moved: the sidecars leave the source with their files (the files of before are duplicates now and stay)
        Picture(Path.Combine(card, "Neu", "NEW.JPG"), "#e08020-#2080e0", new DateTime(2021, 5, 6, 12, 0, 0));
        Picture(Path.Combine(card, "Neu", "NEW2.JPG"), "#80e020-#e02080", new DateTime(2021, 5, 6, 13, 0, 0));
        File.WriteAllText(Path.Combine(card, "Neu", "NEW.JPG.xmp"), XmpSidecar.Write(null, new PhotoMarks { Rating = 5 }, DevelopSettings.Default));
        File.WriteAllText(Path.Combine(card, "Neu", "NEW2.xmp"), XmpSidecar.Write(null, new PhotoMarks { Rating = 1 }, DevelopSettings.Default));
        var moved = await ImportService.CreateFromStorageAsync(db, anna.Id, source.Id, string.Empty, move: true);
        Assert.True(moved.Ok);
        Assert.Equal(2, (await RunImportAsync(moved.Value, anna.Id, storage.Id)).ImportedCount);
        Assert.False(Directory.Exists(Path.Combine(card, "Neu")) && Directory.EnumerateFileSystemEntries(Path.Combine(card, "Neu")).Any());
        Assert.Equal(5, Directory.GetFiles(Path.Combine(card, "Urlaub")).Length);
        await ScanAsync(storage.Id);
        db.ChangeTracker.Clear();
        Assert.Equal((5, 1), (await db.Media.Where(m => m.FileName == "NEW.JPG").Select(m => m.Rating).SingleAsync(),
            await db.Media.Where(m => m.FileName == "NEW2.JPG").Select(m => m.Rating).SingleAsync()));

        // an upload: the sidecars sent with the files of a folder go beside them, the time the device had goes with the file
        var token = await ImportService.CreateUploadAsync(db, anna.Id);
        var data = Path.Combine(_folder.Root, "data");
        var options = _services!.GetRequiredService<LibrarySettings>().Current;
        Picture(Path.Combine(_folder.Root, "device", "UP.JPG"), "#e02020-#20e080", new DateTime(2022, 6, 1, 8, 0, 0));
        var up = await File.ReadAllBytesAsync(Path.Combine(_folder.Root, "device", "UP.JPG"));
        var sidecar = System.Text.Encoding.UTF8.GetBytes(XmpSidecar.Write(null, new PhotoMarks { Rating = 4 }, DevelopSettings.Default));
        Assert.Null(await ImportService.AddUploadAsync(db, anna.Id, token, data, "UP.xmp", "Sommer/UP.xmp", new MemoryStream(sidecar), sidecar.Length, options));
        Assert.Null(await ImportService.AddUploadAsync(db, anna.Id, token, data, "UP.JPG", "Sommer/UP.JPG", new MemoryStream(up), up.Length, options, time));
        Assert.Equal(1, await db.ImportItems.CountAsync(i => i.ImportSession!.Token == token));
        Assert.True(await ImportService.StartAnalysisAsync(db, anna.Id, token));
        await RunImportAsync(token, anna.Id, storage.Id);
        await ScanAsync(storage.Id);
        db.ChangeTracker.Clear();
        var uploaded = await db.Media.SingleAsync(m => m.FileName == "UP.JPG");
        Assert.Equal((4, time), (uploaded.Rating, uploaded.FileModified));
        Assert.True(File.Exists(Path.Combine(Photos, XmpSidecar.SidecarOf(uploaded.Path))));
    }

    /// <summary>
    /// The analysis names the albums in the language of the person who started the import, whatever the server speaks: the language of the account, else
    /// (an account that follows the browser) the one of the web when the import was started, else (the automatic sorting) the one of the person's last import.
    /// A new album of files without a date or place is named so too, whatever language the request speaks (the API for apps speaks German).
    /// </summary>
    [DbFact]
    public async Task The_analysis_names_the_albums_in_the_language_of_the_person_who_started_the_import()
    {
        var (_, anna, ben) = await SetUpAsync();
        var db = _database!.Db;
        var card = Path.Combine(_folder!.Root, "card");
        Picture(Path.Combine(card, "Screenshot_20260504-091500.jpg"), "#e0e020-#202080", new DateTime(2026, 5, 4, 9, 15, 0));
        using (var undated = new MagickImage("plasma:#20e0e0-#802020", 640, 480))
        {
            undated.Write(Path.Combine(card, "IMG_OHNE.JPG")); // no date of its own: only the time of the file
        }

        var source = new Storage { Name = "Karte", Kind = StorageKind.Local, RootPath = card, ForEveryone = false };
        db.Storages.Add(source);
        await db.SaveChangesAsync();
        db.StorageAccess.AddRange(new StorageAccessEntry { StorageId = source.Id, UserId = anna.Id, Role = AccessRole.Viewer },
            new StorageAccessEntry { StorageId = source.Id, UserId = ben.Id, Role = AccessRole.Viewer });
        await db.SaveChangesAsync();
        _services!.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        var worker = _services!.GetRequiredService<ImportWorker>();
        await db.Users.Where(u => u.Id == anna.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Language, "de"));

        // started in the web of one language, analysed by a server of another: the titles of the albums it suggests
        async Task<(Guid Token, List<string> Titles)> AnalysedAsync(long userId, string web, string server, bool automatic = false)
        {
            var created = await InAsync(web, () => ImportService.CreateFromStorageAsync(db, userId, source.Id, string.Empty, move: false));
            Assert.True(created.Ok);
            if (automatic)
            {
                await db.ImportSessions.Where(s => s.Token == created.Value).ExecuteUpdateAsync(u => u.SetProperty(s => s.Language, string.Empty)); // started by nobody
            }

            var id = await db.ImportSessions.Where(s => s.Token == created.Value).Select(s => s.Id).SingleAsync();
            await InAsync(server, async () =>
            {
                await worker.RunAsync(id, CancellationToken.None);
                Assert.Equal(server, Languages.Current); // the server's language again
                return true;
            });
            db.ChangeTracker.Clear();
            var titles = await db.ImportGroups.Where(g => g.ImportSession!.Token == created.Value).OrderBy(g => g.Position).Select(g => g.Name).ToListAsync();
            return (created.Value, titles.Select(t => AlbumNames.Parse(t).Title).ToList());
        }

        // a person with German: "Ohne Datum" from a server that speaks English, also when the import was started in an English web
        Assert.Equal(["Bildschirmfotos", "Ohne Datum"], (await AnalysedAsync(anna.Id, web: "en", server: "en")).Titles);

        // an account that follows the browser: the language the web spoke when the import was started; the automatic sorting the one of the last import
        Assert.Equal(["Bildschirmfotos", "Ohne Datum"], (await AnalysedAsync(ben.Id, web: "de", server: "en")).Titles);
        Assert.Equal(["Bildschirmfotos", "Ohne Datum"], (await AnalysedAsync(ben.Id, web: "en", server: "en", automatic: true)).Titles);
        Assert.Equal(["Screenshots", "Undated"], (await AnalysedAsync(ben.Id, web: "en", server: "de")).Titles);

        // a person with English from a server that speaks German; a new album of the file without a date, asked in German, is named in English too
        await db.Users.Where(u => u.Id == anna.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Language, "en"));
        var (token, titles) = await AnalysedAsync(anna.Id, web: "de", server: "de");
        Assert.Equal(["Screenshots", "Undated"], titles);
        var undatedId = await db.ImportItems.Where(i => i.ImportSession!.Token == token && i.FileName == "IMG_OHNE.JPG").Select(i => i.Id).SingleAsync();
        var moved = await InAsync("de", () => ImportService.MoveItemsAsync(db, anna.Id, token, [undatedId], null, null));
        Assert.True(moved.Ok);
        db.ChangeTracker.Clear();
        Assert.Equal("Undated", AlbumNames.Parse(await db.ImportGroups.Where(g => g.Id == moved.Value).Select(g => g.Name).SingleAsync()).Title);

        static async Task<T> InAsync<T>(string language, Func<Task<T>> action)
        {
            var before = System.Globalization.CultureInfo.CurrentUICulture;
            System.Globalization.CultureInfo.CurrentUICulture = Languages.UiCulture(language);
            try
            {
                return await action();
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentUICulture = before;
            }
        }
    }

    [DbFact]
    public async Task An_import_of_a_library_into_itself_sorts_it_in_place()
    {
        var (storage, anna, _) = await SetUpAsync();
        Picture(Path.Combine(Photos, "DCIM", "100CANON", "IMG_9.jpg"), "#e0e020-#202080", new DateTime(2025, 5, 1, 12, 0, 0));
        Picture(Path.Combine(Photos, "DCIM", "100CANON", "@eaDir", "IMG_9.jpg", "SYNOPHOTO_THUMB_M.jpg"), "#000000-#ffffff", new DateTime(2020, 1, 1));
        File.WriteAllText(Path.Combine(Photos, "DCIM", "100CANON", "Thumbs.db"), "x");
        Picture(Path.Combine(Photos, "2010 Urlaub", "20100127", "a.jpg"), "#a0a0a0-#20e020", new DateTime(2010, 1, 27, 9, 0, 0));
        File.WriteAllText(Path.Combine(Photos, "2010 Urlaub", "Notizen.txt"), "Packliste");
        _services!.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var favourite = await db.Media.SingleAsync(m => m.FileName == "IMG_9.jpg");
        await LibraryService.SetFavoriteAsync(db, anna.Id, [favourite.Id], true);

        // the whole library into itself, "copy" chosen: it is moved all the same, to the top of the storage
        var created = await ImportService.CreateFromStorageAsync(db, anna.Id, storage.Id, string.Empty, move: false);
        Assert.True(created.Ok);
        var worker = _services!.GetRequiredService<ImportWorker>();
        var session = await db.ImportSessions.SingleAsync(s => s.Token == created.Value);
        await worker.RunAsync(session.Id, CancellationToken.None);
        db.ChangeTracker.Clear();
        var view = (await ImportService.GetAsync(db, anna.Id, created.Value))!;
        Assert.True(view.InPlace);
        Assert.True(view.MoveFiles);
        Assert.Equal(string.Empty, view.TargetFolder);
        Assert.Empty(view.Duplicates);

        // the albums that are folders already stay; the day folders of "2010 Urlaub" become one album; the camera's folder an album of its day
        var wedding = view.Groups.Single(g => g.Items.Any(i => i.FileName == "IMG_1.jpg"));
        Assert.Equal("2023.11.09 Hochzeit Julius", wedding.Name);
        Assert.NotNull(wedding.ExistingAlbumId);
        Assert.NotNull(view.Groups.Single(g => g.Items.Any(i => i.FileName == "PXL_1.jpg")).ExistingAlbumId);
        Assert.Equal("2010.01.27 Urlaub", view.Groups.Single(g => g.Items.Any(i => i.FileName == "a.jpg")).Name);
        var camera = view.Groups.Single(g => g.Items.Any(i => i.FileName == "IMG_9.jpg"));
        Assert.Null(camera.ExistingAlbumId);

        var decision = new ImportDecision(storage.Id, view.TargetFolder, view.Groups.Select(g => new ImportGroupDecision(g.Id, g.Name, true, g.ExistingAlbumId)).ToList());
        var (found, errors) = await ImportService.DecideAsync(db, anna.Id, created.Value, decision, start: true);
        Assert.True(found);
        Assert.Empty(errors);
        await worker.RunAsync(session.Id, CancellationToken.None);
        db.ChangeTracker.Clear();
        view = (await ImportService.GetAsync(db, anna.Id, created.Value))!;
        Assert.Equal(ImportState.Done, view.State);
        Assert.Equal(5, view.ImportedCount);
        Assert.Equal(3, view.Stayed);
        Assert.Equal(0, view.FailedCount);

        // nothing beside itself, nothing twice
        Assert.Equal(["IMG_1.jpg", "IMG_2.jpg"], Directory.GetFiles(Path.Combine(Photos, "2023.11.09 Hochzeit Julius")).Select(Path.GetFileName).Order());
        Assert.True(File.Exists(Path.Combine(Photos, "2024", "2024.07.14 Gardasee", "PXL_1.jpg")));
        Assert.True(File.Exists(Path.Combine(Photos, "2010", "2010.01.27 Urlaub", "a.jpg")));
        var cameraFolder = "2025/" + camera.Name; // the library has a folder of a year already
        Assert.True(File.Exists(Path.Combine(Photos, cameraFolder, "IMG_9.jpg")));

        // the camera's folders held only what a NAS leaves: into the trash; "2010 Urlaub" keeps its notes, only its day folder goes
        Assert.False(Directory.Exists(Path.Combine(Photos, "DCIM")));
        Assert.True(File.Exists(Path.Combine(Photos, "2010 Urlaub", "Notizen.txt")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "2010 Urlaub", "20100127")));
        var trash = Directory.GetDirectories(Path.Combine(Photos, MediaFormats.TrashFolder)).Single();
        Assert.True(Directory.Exists(Path.Combine(trash, "DCIM", "100CANON", "@eaDir")));

        // the scan finds the moved files as the records they were: the favourite stays
        await ScanAsync(storage.Id);
        db.ChangeTracker.Clear();
        Assert.Equal(5, await db.Media.CountAsync());
        var moved = await db.Media.SingleAsync(m => m.FileName == "IMG_9.jpg");
        Assert.Equal(favourite.Id, moved.Id);
        Assert.Equal($"{cameraFolder}/IMG_9.jpg", moved.Path);
        Assert.True(await db.Favorites.AnyAsync(f => f.MediaId == favourite.Id && f.UserId == anna.Id));
    }

    /// <summary>
    /// A photo in the folder Zoo that is a favourite, and the import of that folder that puts it into the album in it (<c>Zoo/Tiere</c>, which a scan lists after its
    /// parent); the new albums of the import would go into <paramref name="target"/> (null: the library itself). Decided, not run yet.
    /// </summary>
    private async Task<(long Favourite, long Session)> ZooAsync(Storage storage, User anna, long? target)
    {
        Picture(Path.Combine(Photos, "Zoo", "IMG_9.jpg"), "#e0e020-#202080", new DateTime(2025, 5, 1, 12, 0, 0));
        Picture(Path.Combine(Photos, "Zoo", "Tiere", "IMG_8.jpg"), "#a0a0a0-#20e020", new DateTime(2025, 5, 1, 9, 0, 0));
        _services!.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var favourite = await db.Media.Where(m => m.FileName == "IMG_9.jpg").Select(m => m.Id).SingleAsync();
        await LibraryService.SetFavoriteAsync(db, anna.Id, [favourite], true);
        var album = await db.Albums.Where(a => a.Path == "Zoo/Tiere").Select(a => a.Id).SingleAsync();
        var token = (await ImportService.CreateFromStorageAsync(db, anna.Id, storage.Id, "Zoo", move: true)).Value;
        var session = await db.ImportSessions.Where(s => s.Token == token).Select(s => s.Id).SingleAsync();
        await _services!.GetRequiredService<ImportWorker>().RunAsync(session, CancellationToken.None);
        db.ChangeTracker.Clear();
        var view = (await ImportService.GetAsync(db, anna.Id, token))!;
        var (_, errors) = await ImportService.DecideAsync(db, anna.Id, token, new ImportDecision(target ?? storage.Id, view.TargetFolder,
            view.Groups.Select(g => new ImportGroupDecision(g.Id, g.Name, true, album)).ToList()), start: true);
        Assert.Empty(errors);
        db.ChangeTracker.Clear();
        return (favourite, session);
    }

    /// <summary>The photo of the zoo is the record it was, in its album, still a favourite.</summary>
    private async Task IsStillTheFavouriteAsync(User anna, long favourite)
    {
        var db = _database!.Db;
        db.ChangeTracker.Clear();
        var photo = await db.Media.AsNoTracking().SingleAsync(m => m.FileName == "IMG_9.jpg");
        Assert.Equal((favourite, "Zoo/Tiere/IMG_9.jpg"), (photo.Id, photo.Path));
        Assert.True(await db.Favorites.AnyAsync(f => f.MediaId == favourite && f.UserId == anna.Id));
    }

    [DbFact]
    public async Task A_photo_an_import_moves_in_its_library_while_a_scan_lists_keeps_its_record()
    {
        var (storage, anna, _) = await SetUpAsync();
        var (favourite, session) = await ZooAsync(storage, anna, target: null);

        // the scan has seen the photo in its folder, not yet the album it goes into, when the import runs
        var ran = false;
        var connections = _services!.GetRequiredService<StorageConnections>();
        connections.WrapForTests = inner => new Hooked(inner)
        {
            AfterList = async path =>
            {
                if (path == "Zoo" && !ran)
                {
                    ran = true;
                    await _services!.GetRequiredService<ImportWorker>().RunAsync(session, CancellationToken.None);
                }
            },
        };
        try
        {
            Assert.Equal("done", (await ScanAsync(storage.Id)).Phase);
        }
        finally
        {
            connections.WrapForTests = null;
        }

        Assert.True(File.Exists(Path.Combine(Photos, "Zoo", "Tiere", "IMG_9.jpg")));
        await ScanAsync(storage.Id);
        await IsStillTheFavouriteAsync(anna, favourite);
    }

    [DbFact]
    public async Task A_photo_an_import_into_another_library_leaves_in_its_own_keeps_its_record()
    {
        var (storage, anna, _) = await SetUpAsync();
        var db = _database!.Db;
        Directory.CreateDirectory(Path.Combine(_folder!.Root, "second"));
        var second = db.Storages.Add(new Storage { Name = "Zweite", Kind = StorageKind.Local, RootPath = Path.Combine(_folder.Root, "second"), IsLibrary = true }).Entity;
        await db.SaveChangesAsync();
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = second.Id, UserId = anna.Id, Role = AccessRole.Editor });
        await db.SaveChangesAsync();

        // new albums go into the other library, but this photo into one of its own: the scan reads what the import brought before it lists the library
        var (favourite, session) = await ZooAsync(storage, anna, second.Id);
        await _services!.GetRequiredService<ImportWorker>().RunAsync(session, CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(Photos, "Zoo", "Tiere", "IMG_9.jpg")));
        await ScanAsync(storage.Id);
        await IsStillTheFavouriteAsync(anna, favourite);
    }

    [DbFact]
    public async Task Duplicates_and_lists()
    {
        var (storage, anna, ben) = await SetUpAsync();
        File.Copy(Path.Combine(Photos, "2023.11.09 Hochzeit Julius", "IMG_1.jpg"), Path.Combine(Photos, "2024", "2024.07.14 Gardasee", "IMG_1 Kopie.jpg"));
        await ScanAsync(storage.Id);
        var db = _database!.Db;

        var report = await DuplicateService.FindAsync(db, anna.Id, 6, "all");
        var group = Assert.Single(report.Groups);
        Assert.True(group.Exact);
        Assert.Equal(2, group.Items.Count);
        Assert.Empty((await DuplicateService.FindAsync(db, ben.Id, 6, "all")).Groups);
        await DuplicateService.DismissAsync(db, anna.Id, group.Items.Select(i => i.Id).ToList());
        Assert.Empty((await DuplicateService.FindAsync(db, anna.Id, 6, "all")).Groups);

        var (listId, _) = await CollectionService.SaveAsync(db, anna.Id, null, new CollectionInput("Girlande Max Geburtstag", null, "#b81f8a", false, null));
        var ids = await db.Media.OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
        Assert.Equal(ids.Count, await CollectionService.AddAsync(db, anna.Id, listId!.Value, ids));
        Assert.Equal(0, await CollectionService.AddAsync(db, anna.Id, listId.Value, ids));
        Assert.Null(await CollectionService.AddAsync(db, ben.Id, listId.Value, ids));
        var items = await LibraryService.ItemsAsync(db, anna.Id, new MediaScope("list", listId), "all", 0, 100);
        Assert.Equal(ids, items!.Select(i => i.Id));
        Assert.Null(await LibraryService.BucketsAsync(db, ben.Id, new MediaScope("list", listId)));
    }

    [DbFact]
    public async Task A_link_shows_one_album_or_list_until_it_expires_or_is_withdrawn()
    {
        var (storage, anna, ben) = await SetUpAsync();
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var wedding = await db.Albums.SingleAsync(a => a.Path == "2023.11.09 Hochzeit Julius");
        var lake = await db.Media.SingleAsync(m => m.FileName == "PXL_1.jpg");
        var weddingPhoto = await db.Media.FirstAsync(m => m.AlbumId == wedding.Id);
        var today = Dates.Today(anna.TimeZone);

        // a person shares only what they may see
        var album = new ShareTarget(true, wedding.Id, wedding.Name);
        Assert.Null(await ShareService.TargetAsync(db, ben.Id, wedding.Id, null));
        Assert.Null((await ShareService.CreateAsync(db, ben.Id, album, new ShareInput(null, null, null, false), today)).Id);
        Assert.NotEmpty((await ShareService.CreateAsync(db, anna.Id, album, new ShareInput(null, null, today.AddDays(-1), false), today)).Errors);
        var (id, errors) = await ShareService.CreateAsync(db, anna.Id, album, new ShareInput("Unsere Hochzeit", "Viel Spaß!", null, false), today);
        Assert.Empty(errors);
        var token = (await ShareService.GetAsync(db, anna.Id, false, id!.Value))!.Token;
        Assert.True(ShareService.IsToken(token));
        Assert.Null(await ShareService.GetAsync(db, ben.Id, false, id.Value));

        // a visitor sees the album and nothing else of the library
        var view = await ShareService.OpenAsync(db, token, true);
        Assert.NotNull(view);
        Assert.Equal("Unsere Hochzeit", view.Title);
        Assert.Equal(["2023-11"], (await LibraryService.BucketsAsync(db, view.OwnerId, view.Scope))!.Select(b => b.Key));
        Assert.NotNull(await ShareService.FileAsync(db, view, weddingPhoto.Id));
        Assert.Null(await ShareService.FileAsync(db, view, lake.Id));
        Assert.Equal(2, (await ShareService.FilesAsync(db, view)).Count);
        Assert.Null(await ShareService.OpenAsync(db, token, sharingEnabled: false));
        Assert.Null(await ShareService.OpenAsync(db, ShareService.NewToken(), true));
        Assert.Null(await ShareService.OpenAsync(db, "../../etc", true));
        await ShareService.CountVisitAsync(db, view.ShareId);
        Assert.Equal(1, (await ShareService.GetAsync(db, anna.Id, false, id.Value))!.Views);

        // expired, or the person who shared may not see it any more or is switched off: the link does not open
        await db.Shares.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.ExpiresDate, today.AddDays(-1)));
        db.ChangeTracker.Clear();
        Assert.Null(await ShareService.OpenAsync(db, token, true));
        Assert.True((await ShareService.ListAsync(db, anna.Id, false, new ShareCriteria(null, null, "created", true, 1, 25))).Items.Single().Expired);
        Assert.Empty((await ShareService.SaveAsync(db, anna.Id, id.Value, new ShareInput("Unsere Hochzeit", null, today.AddDays(-1), true), today)).Errors);
        Assert.Empty((await ShareService.SaveAsync(db, anna.Id, id.Value, new ShareInput("Unsere Hochzeit", null, today.AddDays(7), true), today)).Errors);
        Assert.True((await ShareService.OpenAsync(db, token, true))!.AllowDownload);
        await db.StorageAccess.Where(a => a.UserId == anna.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.Role, AccessRole.None));
        Assert.Null(await ShareService.OpenAsync(db, token, true));
        await db.StorageAccess.Where(a => a.UserId == anna.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.Role, AccessRole.Viewer));
        await db.Users.Where(u => u.Id == anna.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false));
        Assert.Null(await ShareService.OpenAsync(db, token, true));
        await db.Users.Where(u => u.Id == anna.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, true));
        Assert.NotNull(await ShareService.OpenAsync(db, token, true));

        // a list: only its photos
        var (listId, _) = await CollectionService.SaveAsync(db, anna.Id, null, new CollectionInput("Gardasee", null, null, false, null));
        await CollectionService.AddAsync(db, anna.Id, listId!.Value, [lake.Id]);
        var (listShare, _) = await ShareService.CreateAsync(db, anna.Id, new ShareTarget(false, listId.Value, "Gardasee"), new ShareInput(null, null, null, false), today);
        var listView = await ShareService.OpenAsync(db, (await ShareService.GetAsync(db, anna.Id, false, listShare!.Value))!.Token, true);
        Assert.Equal("Gardasee", listView!.Title);
        Assert.NotNull(await ShareService.FileAsync(db, listView, lake.Id));
        Assert.Null(await ShareService.FileAsync(db, listView, weddingPhoto.Id));

        // withdrawn: only by the person who made it (or an administrator)
        Assert.Null(await ShareService.DeleteAsync(db, ben.Id, false, id.Value));
        Assert.Equal(token, await ShareService.DeleteAsync(db, anna.Id, false, id.Value));
        Assert.Null(await ShareService.OpenAsync(db, token, true));
        Assert.Single((await ShareService.ListAsync(db, anna.Id, false, new ShareCriteria(null, null, "created", true, 1, 25))).Items);
    }

    [DbFact]
    public async Task Names_go_through_the_sidecars_both_ways_like_thixphoto_writes_them()
    {
        var (storage, anna, _) = await SetUpAsync();

        // ThixPhoto (or Lightroom) named a face in the sidecar of a photo on the NAS
        var wedding = Path.Combine(Photos, "2023.11.09 Hochzeit Julius", "IMG_1.jpg");
        File.WriteAllText(wedding + ".xmp", XmpSidecar.Write(null, new PhotoMarks
        {
            Rating = 3,
            Faces = [new FaceRegion { Name = "Julius", X = 0.2, Y = 0.3, Width = 0.1, Height = 0.12 }, new FaceRegion { X = 0.6, Y = 0.3, Width = 0.1, Height = 0.12, NotNames = ["Julius"] }],
        }, DevelopSettings.Default));
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var worker = ActivatorUtilities.CreateInstance<Services.Faces.FaceWorker>(_services!, new Services.Faces.FaceEngine(Path.Combine(_folder!.Root, "no-models")));
        await worker.SyncSidecarsAsync(CancellationToken.None);
        db.ChangeTracker.Clear();

        // the scan read the regions; the faces follow them: Julius is a person on one photo, the face beside him is nobody
        var media = await db.Media.SingleAsync(m => m.FileName == "IMG_1.jpg");
        Assert.Equal(2, PhotoMarks.Of(media).Faces.Count);
        var people = await Services.Faces.PeopleService.ListAsync(db, anna.Id, new Services.Faces.PeopleCriteria(null, null, "count", true, 1, 50));
        var julius = Assert.Single(people.Items);
        Assert.Equal(("Julius", 1), (julius.Name, julius.Photos));
        Assert.Equal(2, await db.Faces.CountAsync(f => f.MediaId == media.Id));

        // the recognition finds the face on the second photo; the grouping puts it to Julius and his name goes into that sidecar
        var other = await db.Media.SingleAsync(m => m.FileName == "IMG_2.jpg");
        var random = new Random(5);
        var features = Services.Faces.FaceEngine.Normalize(Enumerable.Range(0, 128).Select(_ => (float)(random.NextDouble() - 0.5)).ToArray());
        await db.Faces.Where(f => f.PersonId == julius.Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.Embedding, features));
        db.Faces.Add(new Face { MediaId = other.Id, X = 0.4f, Y = 0.2f, Width = 0.15f, Height = 0.2f, Score = 0.9f, Embedding = features });
        await db.SaveChangesAsync();
        await worker.GroupAsync(CancellationToken.None);
        await worker.SyncSidecarsAsync(CancellationToken.None);
        db.ChangeTracker.Clear();
        var written = XmpSidecar.Read(File.ReadAllText(Path.Combine(Photos, "2023.11.09 Hochzeit Julius", "IMG_2.jpg.xmp")))!;
        Assert.Equal("Julius", Assert.Single(written.Marks.Faces).Name);
        Assert.Equal(0.4, written.Marks.Faces[0].X, 3);

        // a name given in MatPhoto goes into every sidecar of the person, and the regions others wrote stay
        await Services.Faces.PeopleService.RenameAsync(db, anna.Id, julius.Id, "Julius Berg");
        await worker.SyncSidecarsAsync(CancellationToken.None);
        db.ChangeTracker.Clear();
        var first = XmpSidecar.Read(File.ReadAllText(wedding + ".xmp"))!;
        Assert.Equal(3, first.Marks.Rating);
        Assert.Equal(["Julius Berg", ""], first.Marks.Faces.Select(f => f.Name));
        Assert.Equal(["Julius Berg"], first.Marks.Faces[1].NotNames);

        // a star from the web keeps the regions of the sidecar
        await MarkService.ChangeManyAsync(db, _services!.GetRequiredService<StorageConnections>(), anna.Id, [media.Id], marks => marks with { Rating = 5 });
        db.ChangeTracker.Clear();
        Assert.Equal(2, XmpSidecar.Read(File.ReadAllText(wedding + ".xmp"))!.Marks.Faces.Count);

        // another app takes the name away: the face keeps its features but not the name
        File.WriteAllText(Path.Combine(Photos, "2023.11.09 Hochzeit Julius", "IMG_2.jpg.xmp"), XmpSidecar.Write(null, PhotoMarks.Empty, DevelopSettings.Default));
        File.SetLastWriteTimeUtc(Path.Combine(Photos, "2023.11.09 Hochzeit Julius", "IMG_2.jpg.xmp"), DateTime.UtcNow.AddMinutes(1));
        await ScanAsync(storage.Id);
        await worker.SyncSidecarsAsync(CancellationToken.None);
        db.ChangeTracker.Clear();
        var face = await db.Faces.SingleAsync(f => f.MediaId == other.Id);
        Assert.Null(face.PersonId);
        Assert.Equal(128, face.Embedding.Length);
    }

    [DbFact]
    public async Task A_new_grouping_groups_the_people_nobody_decided_about_anew()
    {
        var (storage, anna, _) = await SetUpAsync();
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var photos = await db.Media.OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
        var random = new Random(29);
        float[] Near(float[] centre) => Services.Faces.FaceEngine.Normalize(centre.Select(v => v + (float)(random.NextDouble() - 0.5) * 0.04f).ToArray());
        float[] Somebody() => Services.Faces.FaceEngine.Normalize(Enumerable.Range(0, 128).Select(_ => (float)(random.NextDouble() - 0.5)).ToArray());

        // the old grouping made one person of two women (chained over a face between them) and another person of Lena again; Max has a name
        var (lena, mia, max) = (Somebody(), Somebody(), Somebody());
        var both = new Person();
        var again = new Person();
        var named = new Person { Name = "Max" };
        db.People.AddRange(both, again, named);
        await db.SaveChangesAsync();
        Face Add(float[] features, long person) => db.Faces.Add(new Face
        {
            MediaId = photos[db.Faces.Local.Count % photos.Count], X = 0.1f * (db.Faces.Local.Count % 8), Y = 0.1f, Width = 0.08f, Height = 0.1f, Score = 0.9f,
            Embedding = Near(features), PersonId = person, Clustered = true, AlignError = 3,
        }).Entity;
        for (var i = 0; i < 6; i++)
        {
            Add(lena, both.Id);
        }

        for (var i = 0; i < 4; i++)
        {
            Add(mia, both.Id);
            Add(lena, again.Id);
            Add(max, named.Id);
        }

        await db.SaveChangesAsync();
        var worker = ActivatorUtilities.CreateInstance<Services.Faces.FaceWorker>(_services!, new Services.Faces.FaceEngine(Path.Combine(_folder!.Root, "no-models")));
        Assert.True(await worker.OutdatedAsync(CancellationToken.None));

        // anew: Lena is one person – the number of the group most of her faces were in –, Mia another one, Max stays as he is
        await worker.GroupAsync(CancellationToken.None, anew: true);
        db.ChangeTracker.Clear();
        Assert.False(await worker.OutdatedAsync(CancellationToken.None));
        Assert.Equal(10, await db.Faces.CountAsync(f => f.PersonId == both.Id));
        Assert.Null(await db.People.Where(p => p.Id == again.Id && p.UpdateState != SoftEntity.Deleted).FirstOrDefaultAsync());
        var miaPerson = await db.Faces.Where(f => f.PersonId != both.Id && f.PersonId != named.Id).Select(f => f.PersonId).Distinct().SingleAsync();
        Assert.Equal(4, await db.Faces.CountAsync(f => f.PersonId == miaPerson));
        Assert.Equal(4, await db.Faces.CountAsync(f => f.PersonId == named.Id));
        var people = await Services.Faces.PeopleService.ListAsync(db, anna.Id, new Services.Faces.PeopleCriteria(null, null, "count", true, 1, 50));
        Assert.Equal(3, people.Items.Count);
        Assert.All(await db.People.Where(p => p.Id == both.Id || p.Id == miaPerson).ToListAsync(), p => Assert.NotNull(p.CoverFaceId));

        // nothing more to do the next time
        await worker.GroupAsync(CancellationToken.None, anew: true);
        db.ChangeTracker.Clear();
        Assert.Equal(10, await db.Faces.CountAsync(f => f.PersonId == both.Id));
    }

    [DbFact]
    public async Task Faces_become_people_a_person_names_joins_and_forgets()
    {
        var (storage, anna, ben) = await SetUpAsync();
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var photos = await db.Media.OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
        var random = new Random(7);
        float[] Near(float[] centre) => Services.Faces.FaceEngine.Normalize(centre.Select(v => v + (float)(random.NextDouble() - 0.5) * 0.04f).ToArray());
        float[] Somebody() => Services.Faces.FaceEngine.Normalize(Enumerable.Range(0, 128).Select(_ => (float)(random.NextDouble() - 0.5)).ToArray());

        // one person on each of the three photos, another one on each of them too, and a stranger once
        var max = Somebody();
        var lena = Somebody();
        foreach (var photo in photos)
        {
            db.Faces.Add(new Face { MediaId = photo, X = 0.1f, Y = 0.1f, Width = 0.2f, Height = 0.2f, Score = 0.9f, Embedding = Near(max) });
            db.Faces.Add(new Face { MediaId = photo, X = 0.6f, Y = 0.1f, Width = 0.2f, Height = 0.2f, Score = 0.9f, Embedding = Near(lena) });
        }

        db.Faces.Add(new Face { MediaId = photos[0], X = 0.4f, Y = 0.5f, Width = 0.1f, Height = 0.1f, Score = 0.9f, Embedding = Somebody() });
        await db.SaveChangesAsync();
        var worker = ActivatorUtilities.CreateInstance<Services.Faces.FaceWorker>(_services!, new Services.Faces.FaceEngine(Path.Combine(_folder!.Root, "no-models")));
        await worker.GroupAsync(CancellationToken.None);
        db.ChangeTracker.Clear();

        // two people without a name; Ben sees none of them (he may not see the storage)
        var people = await Services.Faces.PeopleService.ListAsync(db, anna.Id, new Services.Faces.PeopleCriteria(null, null, "count", true, 1, 50));
        Assert.Equal(2, people.Items.Count);
        Assert.All(people.Items, p => Assert.Null(p.Name));
        Assert.All(people.Items, p => Assert.Equal(3, p.Photos));
        Assert.Empty((await Services.Faces.PeopleService.ListAsync(db, ben.Id, new Services.Faces.PeopleCriteria(null, null, "count", true, 1, 50))).Items);
        var first = people.Items[0].Id;
        var second = people.Items[1].Id;
        Assert.Null(await Services.Faces.PeopleService.GetAsync(db, ben.Id, first));
        Assert.False((await Services.Faces.PeopleService.RenameAsync(db, ben.Id, first, "Max")).Ok);

        // a name; the photos of the person and the search by the name
        Assert.Equal(first, (await Services.Faces.PeopleService.RenameAsync(db, anna.Id, first, "  Max  ")).Value);
        Assert.Equal("Max", (await Services.Faces.PeopleService.GetAsync(db, anna.Id, first))!.Name);
        Assert.Equal(3, (await LibraryService.BucketsAsync(db, anna.Id, new MediaScope("person", first)))!.Sum(b => b.Count));
        Assert.Equal(3, (await LibraryService.BucketsAsync(db, anna.Id, MediaScope.Parse("search:max")))!.Sum(b => b.Count));
        Assert.Null(await LibraryService.BucketsAsync(db, ben.Id, new MediaScope("person", first)));
        var detail = await LibraryService.DetailAsync(db, anna.Id, photos[0]);
        Assert.Contains(detail!.People, p => p.Name == "Max");

        // the same name for the other person joins them (as if it were found twice)
        Assert.Equal(first, (await Services.Faces.PeopleService.RenameAsync(db, anna.Id, second, "max")).Value);
        db.ChangeTracker.Clear();
        Assert.Equal(6, await db.Faces.CountAsync(f => f.PersonId == first));
        Assert.Null(await Services.Faces.PeopleService.GetAsync(db, anna.Id, second));

        // "not this person": the face leaves and is not grouped there again
        var wrong = await db.Faces.Where(f => f.PersonId == first).OrderBy(f => f.Id).Select(f => f.Id).FirstAsync();
        Assert.Equal(1, await Services.Faces.PeopleService.RejectAsync(db, anna.Id, first, [wrong]));
        await db.Faces.Where(f => f.Id == wrong).ExecuteUpdateAsync(u => u.SetProperty(f => f.Clustered, false));
        await worker.GroupAsync(CancellationToken.None);
        db.ChangeTracker.Clear();
        Assert.Null((await db.Faces.FirstAsync(f => f.Id == wrong)).PersonId);

        // forgotten: no person, the faces are not grouped again
        Assert.True(await Services.Faces.PeopleService.ForgetAsync(db, anna.Id, first));
        await worker.GroupAsync(CancellationToken.None);
        db.ChangeTracker.Clear();
        Assert.Empty((await Services.Faces.PeopleService.ListAsync(db, anna.Id, new Services.Faces.PeopleCriteria(null, null, "count", true, 1, 50))).Items);
        Assert.Equal(5, await db.Faces.CountAsync(f => f.IsIgnored));
    }

    [DbFact]
    public async Task A_face_is_named_moved_to_another_person_or_hidden_one_by_one()
    {
        var (storage, anna, ben) = await SetUpAsync();
        await ScanAsync(storage.Id);
        var db = _database!.Db;
        var photos = await db.Media.OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
        var random = new Random(11);
        float[] Near(float[] centre) => Services.Faces.FaceEngine.Normalize(centre.Select(v => v + (float)(random.NextDouble() - 0.5) * 0.04f).ToArray());
        float[] Somebody() => Services.Faces.FaceEngine.Normalize(Enumerable.Range(0, 128).Select(_ => (float)(random.NextDouble() - 0.5)).ToArray());

        // three wax figures alike enough to be one "person", and a stranger once
        var figure = Somebody();
        foreach (var photo in photos)
        {
            db.Faces.Add(new Face { MediaId = photo, X = 0.1f, Y = 0.1f, Width = 0.2f, Height = 0.2f, Score = 0.9f, Embedding = Near(figure) });
        }

        db.Faces.Add(new Face { MediaId = photos[0], X = 0.5f, Y = 0.5f, Width = 0.1f, Height = 0.1f, Score = 0.9f, Embedding = Somebody() });
        await db.SaveChangesAsync();
        var worker = ActivatorUtilities.CreateInstance<Services.Faces.FaceWorker>(_services!, new Services.Faces.FaceEngine(Path.Combine(_folder!.Root, "no-models")));
        await worker.GroupAsync(CancellationToken.None);
        db.ChangeTracker.Clear();
        var group = Assert.Single((await Services.Faces.PeopleService.ListAsync(db, anna.Id, new Services.Faces.PeopleCriteria(null, null, "count", true, 1, 50))).Items).Id;

        // the stranger is on the photo as "who is this?" and gets a name there: a new person
        var detail = await LibraryService.DetailAsync(db, anna.Id, photos[0]);
        var stranger = Assert.Single(detail!.People, p => p.Id is null).FaceId;
        Assert.True((await Services.Faces.PeopleService.AssignAsync(db, ben.Id, [stranger], "Oma Erna")).NotAllowed);
        Assert.False((await Services.Faces.PeopleService.AssignAsync(db, anna.Id, [stranger], "  ")).Ok);
        var erna = (await Services.Faces.PeopleService.AssignAsync(db, anna.Id, [stranger], "Oma Erna")).Value;
        db.ChangeTracker.Clear();
        Assert.Equal("Oma Erna", (await Services.Faces.PeopleService.GetAsync(db, anna.Id, erna))!.Name);
        Assert.True((await db.Faces.SingleAsync(f => f.Id == stranger)).IsConfirmed);

        // the group is split: one figure to a new person, one to Oma Erna's name (written otherwise), the grouping leaves them there
        var faces = await db.Faces.Where(f => f.PersonId == group).OrderBy(f => f.Id).Select(f => f.Id).ToListAsync();
        var elvis = (await Services.Faces.PeopleService.AssignAsync(db, anna.Id, [faces[0]], "Elvis")).Value;
        Assert.Equal(erna, (await Services.Faces.PeopleService.AssignAsync(db, anna.Id, [faces[1]], "oma erna")).Value);
        await worker.GroupAsync(CancellationToken.None);
        db.ChangeTracker.Clear();
        Assert.Equal(elvis, (await db.Faces.SingleAsync(f => f.Id == faces[0])).PersonId);
        Assert.Equal(2, await db.Faces.CountAsync(f => f.PersonId == erna));
        Assert.Equal(1, await db.Faces.CountAsync(f => f.PersonId == group));
        Assert.True(await db.FaceRejections.AnyAsync(r => r.FaceId == faces[0] && r.PersonId == group));

        // the last face of the group goes too: the group is gone; "nobody" hides a face
        await Services.Faces.PeopleService.AssignAsync(db, anna.Id, [faces[2]], "Elvis");
        db.ChangeTracker.Clear();
        Assert.Null(await Services.Faces.PeopleService.GetAsync(db, anna.Id, group));
        Assert.False(await Services.Faces.PeopleService.IgnoreAsync(db, ben.Id, faces[2]));
        Assert.True(await Services.Faces.PeopleService.IgnoreAsync(db, anna.Id, faces[2]));
        db.ChangeTracker.Clear();
        Assert.Equal(1, await db.Faces.CountAsync(f => f.PersonId == elvis));
        Assert.DoesNotContain((await LibraryService.DetailAsync(db, anna.Id, photos[2]))!.People, p => p.FaceId == faces[2]);
    }

    // ---- the import folder of a library (docs/DEVICE-BACKUP.md) ------------------------------------------------------------------------------

    [DbFact]
    public async Task The_import_folder_is_never_scanned_and_its_folders_name_no_album()
    {
        var (storage, anna, ben) = await SetUpAsync();
        var db = _database!.Db;
        var admin = await _database.AddUserAsync("Ada", UserRole.Admin);
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = storage.Id, UserId = ben.Id, Role = AccessRole.Editor });
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = storage.Id, UserId = admin.Id, Role = AccessRole.Editor });
        await db.SaveChangesAsync();

        // a folder somebody put into the import folder by hand: a folder named by a person, the folder of a phone
        Picture(Path.Combine(Photos, "Imports", "Handy", "2010 Urlaub", "a.jpg"), "#a0a0a0-#20e020", new DateTime(2010, 1, 27, 9, 0, 0));
        Picture(Path.Combine(Photos, "Imports", "Handy", "DCIM", "b.jpg"), "#e0a020-#2020e0", new DateTime(2025, 5, 1, 12, 0, 0));
        _services!.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        Assert.Equal(3, (await ScanAsync(storage.Id)).Files);
        db.ChangeTracker.Clear();
        Assert.DoesNotContain(await db.Media.Select(m => m.Path).ToListAsync(), p => p.StartsWith("Imports", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(await db.Albums.Select(a => a.Path).ToListAsync(), p => p.StartsWith("Imports", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain((await LibraryService.BucketsAsync(db, anna.Id, MediaScope.All))!, b => b.Key.StartsWith("2010", StringComparison.Ordinal));

        // nothing goes into it: no album, no photo moved there, not offered as a folder of the import of a storage
        var connections = _services!.GetRequiredService<StorageConnections>();
        var photo = await db.Media.FirstAsync();
        Assert.Equal(ChangeStatus.Invalid, (await AlbumService.CreateAtAsync(db, connections, anna.Id, storage.Id, "Imports/Neu")).Status);
        Assert.Equal(ChangeStatus.Invalid, (await AlbumService.CreateAtAsync(db, connections, anna.Id, storage.Id, "imports")).Status);
        Assert.Equal(ChangeStatus.Invalid, (await MediaActions.MoveAsync(db, connections, anna.Id, storage.Id, [photo.Id], "Imports/Handy")).Status);
        Assert.DoesNotContain((await ImportService.FoldersAsync(db, connections, anna.Id, storage.Id, string.Empty)).Value!.Folders, f => f.Name == "Imports");
        var album = await db.Albums.FirstAsync(a => a.Path == "2023.11.09 Hochzeit Julius");
        var settings = _services!.GetRequiredService<LibrarySettings>().Current;
        Assert.Contains((await AlbumService.SaveAsync(db, connections, settings, anna.Id, album.Id,
            new AlbumInput(storage.Id, "Imports", new DateOnly(2023, 11, 9), "Hochzeit Julius", null, null, ParentShown: string.Empty))).Errors, e => e.Field == nameof(AlbumInput.ParentFolder));

        // nobody owns it: offered to an administrator alone, and only below the import folder itself
        Assert.Empty(await ImportFolders.WaitingAsync(db, connections, anna.Id));
        var offered = Assert.Single(await ImportFolders.WaitingAsync(db, connections, admin.Id));
        Assert.Equal(("Imports/Handy", 2, false, (ImportFolderKind?)null), (offered.Path, offered.Count, offered.Owned, offered.Kind));
        Assert.Equal("path", (await ImportService.CreateFromStorageAsync(db, anna.Id, storage.Id, "Imports/Handy", move: true)).Field);
        Assert.Equal("path", (await ImportService.CreateFromStorageAsync(db, admin.Id, storage.Id, "Imports", move: true)).Field);

        // the library imported in place leaves the import folder alone
        var worker = _services!.GetRequiredService<ImportWorker>();
        var inPlace = await ImportService.CreateFromStorageAsync(db, anna.Id, storage.Id, string.Empty, move: true);
        await worker.RunAsync((await db.ImportSessions.SingleAsync(s => s.Token == inPlace.Value)).Id, CancellationToken.None);
        db.ChangeTracker.Clear();
        Assert.Equal(3, await db.ImportItems.CountAsync(i => i.ImportSession!.Token == inPlace.Value));
        Assert.DoesNotContain(await db.ImportItems.Where(i => i.ImportSession!.Token == inPlace.Value).Select(i => i.SourcePath).ToListAsync(),
            p => p.StartsWith("Imports", StringComparison.Ordinal));
        Assert.True(await ImportService.CancelAsync(db, anna.Id, inPlace.Value, Path.Combine(_folder!.Root, "data")));

        // its import: photos of fifteen years, one album per month (its folders name no album), moved within the storage; the folders left empty go, the import folder stays
        var token = await ImportService.CreateFromStorageAsync(db, admin.Id, storage.Id, "Imports/Handy", move: false);
        Assert.True(token.Ok);
        var view = await RunImportAsync(token.Value, admin.Id, storage.Id);
        Assert.True(view.Inbox);
        Assert.False(view.InPlace);
        Assert.True(view.MoveFiles);
        Assert.Equal(2, view.ImportedCount);
        Assert.Equal(2, view.Groups.Count);
        Assert.DoesNotContain(view.Groups, g => g.Reason == "folder");
        Assert.True(File.Exists(Path.Combine(Photos, "2010", view.Groups[0].Name, "a.jpg")));
        Assert.True(File.Exists(Path.Combine(Photos, "2025", view.Groups[1].Name, "b.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Imports", "Handy")));
        Assert.True(Directory.Exists(Path.Combine(Photos, "Imports")));
        Assert.Empty(await ImportFolders.WaitingAsync(db, connections, admin.Id));
        await ScanAsync(storage.Id);
        db.ChangeTracker.Clear();
        Assert.Equal(5, await db.Media.CountAsync());
    }

    [DbFact]
    public async Task A_web_upload_goes_into_the_import_folder_and_waits_there()
    {
        var (storage, anna, ben) = await SetUpAsync();
        var db = _database!.Db;
        var connections = _services!.GetRequiredService<StorageConnections>();
        var worker = _services!.GetRequiredService<ImportWorker>();
        _services!.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        await ScanAsync(storage.Id);
        var data = Path.Combine(_folder!.Root, "data");
        var options = _services!.GetRequiredService<LibrarySettings>().Current;
        var time = new DateTime(2022, 6, 1, 6, 0, 0, DateTimeKind.Utc);

        // into the web folder of the person and the day in the import folder of the library chosen
        var token = await ImportService.CreateUploadAsync(db, connections, anna.Id, storage.Id);
        var session = await db.ImportSessions.SingleAsync(s => s.Token == token);
        var web = $"Imports/{Dates.Today(anna.TimeZone):yyyy.MM.dd} Anna Web";
        Assert.Equal((ImportSource.Upload, storage.Id, web, true, storage.Id), (session.Source, session.SourceStorageId, session.SourcePath, session.Inbox, session.TargetStorageId));

        // a sidecar and its photo of a folder, a photo of another year: on the storage at once, with the time of the device; nothing in the data volume
        Picture(Path.Combine(_folder.Root, "device", "UP.JPG"), "#e02020-#20e080", new DateTime(2022, 6, 1, 8, 0, 0));
        Picture(Path.Combine(_folder.Root, "device", "OLD.JPG"), "#2020e0-#e08020", new DateTime(2015, 3, 1, 8, 0, 0));
        var up = await File.ReadAllBytesAsync(Path.Combine(_folder.Root, "device", "UP.JPG"));
        var old = await File.ReadAllBytesAsync(Path.Combine(_folder.Root, "device", "OLD.JPG"));
        var sidecar = System.Text.Encoding.UTF8.GetBytes(XmpSidecar.Write(null, new PhotoMarks { Rating = 4 }, DevelopSettings.Default));
        Assert.Null(await ImportService.AddUploadAsync(db, anna.Id, token, data, "UP.xmp", "Sommer/UP.xmp", new MemoryStream(sidecar), sidecar.Length, options, null, connections));
        Assert.Null(await ImportService.AddUploadAsync(db, anna.Id, token, data, "UP.JPG", "Sommer/UP.JPG", new MemoryStream(up), up.Length, options, time, connections));
        Assert.Null(await ImportService.AddUploadAsync(db, anna.Id, token, data, "OLD.JPG", "OLD.JPG", new MemoryStream(old), old.Length, options, time, connections));
        Assert.Equal(up, await File.ReadAllBytesAsync(Path.Combine(Photos, web, "Sommer", "UP.JPG")));
        Assert.True(File.Exists(Path.Combine(Photos, web, "Sommer", "UP.xmp")));
        Assert.Equal(time, File.GetLastWriteTimeUtc(Path.Combine(Photos, web, "OLD.JPG")));
        Assert.False(Directory.Exists(ImportService.StagingFolder(data, token)));
        await ScanAsync(storage.Id);
        db.ChangeTracker.Clear();
        Assert.False(await db.Media.AnyAsync(m => m.FileName == "UP.JPG"));

        // held by its import: nothing waits, the folder is listed with that import (Weiter prüfen); a second upload of the day goes into the same folder
        var held = Assert.Single(await ImportFolders.WaitingAsync(db, connections, anna.Id));
        Assert.Equal((web, 0, 2, (Guid?)token, (ImportState?)ImportState.Collecting), (held.Path, held.Count, held.Held, held.Review, held.ReviewState));
        var second = await ImportService.CreateUploadAsync(db, connections, anna.Id, storage.Id);
        Assert.Equal(web, (await db.ImportSessions.SingleAsync(s => s.Token == second)).SourcePath);
        Assert.True(await ImportService.CancelAsync(db, anna.Id, second, data));

        // left unfinished (the page closed while it sent, nothing else starts its analysis): not while files still come, half an hour after the last one what
        // came is analysed – the folder waits with that import being analysed
        Assert.Equal(0, await ImportService.StartAbandonedUploadsAsync(db, DateTime.UtcNow));
        Assert.Equal(1, await ImportService.StartAbandonedUploadsAsync(db, DateTime.UtcNow + ImportService.UploadAbandoned + TimeSpan.FromMinutes(1)));
        Assert.False(await ImportService.StartAnalysisAsync(db, anna.Id, token));
        Assert.Equal((ImportState?)ImportState.Analyzing, Assert.Single(await ImportFolders.WaitingAsync(db, connections, anna.Id)).ReviewState);

        // the review as before (the folder of the upload names its album); the old photo switched off stays and waits
        await worker.RunAsync(session.Id, CancellationToken.None);
        db.ChangeTracker.Clear();
        var view = (await ImportService.GetAsync(db, anna.Id, token))!;
        Assert.Equal((ImportState.Review, true, false, string.Empty), (view.State, view.Inbox, view.InPlace, view.TargetFolder));
        var summer = view.Groups.Single(g => g.Items.Any(i => i.FileName == "UP.JPG"));
        Assert.Equal("folder", summer.Reason);
        var decision = new ImportDecision(storage.Id, string.Empty, view.Groups.Select(g => new ImportGroupDecision(g.Id, g.Name, g.Id == summer.Id, null)).ToList());
        Assert.Empty((await ImportService.DecideAsync(db, anna.Id, token, decision, start: true)).Errors);
        await worker.RunAsync(session.Id, CancellationToken.None);
        db.ChangeTracker.Clear();
        Assert.Equal((ImportState.Done, 1), ((await ImportService.GetAsync(db, anna.Id, token))!.State, (await ImportService.GetAsync(db, anna.Id, token))!.ImportedCount));
        Assert.True(File.Exists(Path.Combine(Photos, AlbumSuggestions.FolderFor("{year}", summer.Name, summer.StartDate), "UP.JPG")));
        Assert.True(File.Exists(Path.Combine(Photos, AlbumSuggestions.FolderFor("{year}", summer.Name, summer.StartDate), "UP.JPG.xmp")));
        Assert.False(Directory.Exists(Path.Combine(Photos, web, "Sommer")));
        Assert.True(File.Exists(Path.Combine(Photos, web, "OLD.JPG")));

        // it waits for Anna (only for her); its import ran: the next upload of the day goes into another folder
        var waiting = Assert.Single(await ImportFolders.WaitingAsync(db, connections, anna.Id));
        Assert.Equal((web, (ImportFolderKind?)ImportFolderKind.Web, 1, true), (waiting.Path, waiting.Kind, waiting.Count, waiting.Owned));
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = storage.Id, UserId = ben.Id, Role = AccessRole.Editor });
        await db.SaveChangesAsync();
        Assert.Empty(await ImportFolders.WaitingAsync(db, connections, ben.Id));
        Assert.Equal("path", (await ImportService.CreateFromStorageAsync(db, ben.Id, storage.Id, web, move: true)).Field);
        var third = await ImportService.CreateUploadAsync(db, connections, anna.Id, storage.Id);
        Assert.Equal(web + " (2)", (await db.ImportSessions.SingleAsync(s => s.Token == third)).SourcePath);
        Assert.True(await ImportService.CancelAsync(db, anna.Id, third, data));

        // chosen under "Wartet auf dich": grouped by time and place, moved; the folder left empty goes with its record
        var rest = await ImportService.CreateFromStorageAsync(db, anna.Id, storage.Id, web, move: false);
        Assert.True(rest.Ok);
        Assert.Equal(1, (await RunImportAsync(rest.Value, anna.Id, storage.Id)).ImportedCount);
        Assert.True(File.Exists(Path.Combine(Photos, "2015", "2015.03.01", "OLD.JPG")));
        Assert.False(Directory.Exists(Path.Combine(Photos, web)));
        db.ChangeTracker.Clear();
        Assert.False(await db.ImportFolders.AnyAsync(f => f.Path == web));
        await ScanAsync(storage.Id);
        db.ChangeTracker.Clear();
        var uploaded = await db.Media.SingleAsync(m => m.FileName == "UP.JPG");
        Assert.Equal((4, time), (uploaded.Rating, uploaded.FileModified));

        // a library without an import folder takes the uploads as before (into the data volume)
        storage = await db.Storages.SingleAsync(s => s.Id == storage.Id);
        storage.ImportPath = string.Empty;
        await db.SaveChangesAsync();
        var plain = await ImportService.CreateUploadAsync(db, connections, anna.Id, storage.Id);
        Assert.Null((await db.ImportSessions.SingleAsync(s => s.Token == plain)).SourceStorageId);
    }

    [DbFact]
    public async Task The_import_folder_of_a_library_is_named_anew_or_switched_off()
    {
        var (storage, anna, _) = await SetUpAsync();
        var db = _database!.Db;
        var admin = await _database.AddUserAsync("Ada", UserRole.Admin);
        var connections = _services!.GetRequiredService<StorageConnections>();
        Picture(Path.Combine(Photos, "Imports", "2026.12.07 Anna Web", "c.jpg"), "#a0a0a0-#e02020", new DateTime(2026, 12, 7, 9, 0, 0));
        db.ImportFolders.Add(new ImportFolder { StorageId = storage.Id, Path = "Imports/2026.12.07 Anna Web", UserId = anna.Id, Kind = ImportFolderKind.Web });
        await db.SaveChangesAsync();
        await ScanAsync(storage.Id);
        Assert.Equal("Imports", (await ImportFolders.SettingAsync(db, admin.Id, storage.Id))!.Path);
        Assert.Null(await ImportFolders.SettingAsync(db, anna.Id, storage.Id));

        // only an administrator; never a folder where albums lie, a hidden one, one with a name no file system takes
        Assert.True((await ImportFolders.SetPathAsync(db, connections, anna.Id, storage.Id, "Neu")).NotAllowed);
        Assert.Equal("ImportPath", (await ImportFolders.SetPathAsync(db, connections, admin.Id, storage.Id, "2024")).Field);
        Assert.Equal("ImportPath", (await ImportFolders.SetPathAsync(db, connections, admin.Id, storage.Id, ".versteckt")).Field);
        Assert.Equal("ImportPath", (await ImportFolders.SetPathAsync(db, connections, admin.Id, storage.Id, "a:b")).Field);

        // named anew: the folder moves with everything in it, the records follow
        var renamed = await ImportFolders.SetPathAsync(db, connections, admin.Id, storage.Id, "Eingang/Neu");
        Assert.True(renamed.Ok, renamed.Error);
        Assert.True(File.Exists(Path.Combine(Photos, "Eingang", "Neu", "2026.12.07 Anna Web", "c.jpg")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "Imports")));
        db.ChangeTracker.Clear();
        Assert.Equal("Eingang/Neu/2026.12.07 Anna Web", await db.ImportFolders.Select(f => f.Path).SingleAsync());
        Assert.Equal("Eingang/Neu", (await db.Storages.SingleAsync(s => s.Id == storage.Id)).ImportPath);
        Assert.Equal(3, (await ScanAsync(storage.Id)).Files);

        // switched off: the folder stays, and the next scan shows what lies in it as an album
        Assert.True((await ImportFolders.SetPathAsync(db, connections, admin.Id, storage.Id, " ")).Ok);
        Assert.Null(ImportFolders.PathOf(await db.Storages.AsNoTracking().SingleAsync(s => s.Id == storage.Id)));
        Assert.Equal(4, (await ScanAsync(storage.Id)).Files);
        db.ChangeTracker.Clear();
        Assert.Contains("Eingang/Neu/2026.12.07 Anna Web", await db.Albums.Select(a => a.Path).ToListAsync());
    }
}
