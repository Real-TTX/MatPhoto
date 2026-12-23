using System.Globalization;
using System.Text;
using ImageMagick;
using MatPhoto.Data;
using MatPhoto.Services;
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
/// The backup of a phone on its way into albums: portions, years, a restart in the middle, and that no photo is lost, doubled or separated from the video of its
/// Live Photo.
/// </summary>
public sealed partial class BackupSortTests : IAsyncLifetime
{
    private TestDatabase? _database;
    private WebApplicationFactory<Program>? _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matphoto-tests", "sort-" + Guid.NewGuid().ToString("N")[..12]);
    private Storage _storage = null!;
    private User _anna = null!;
    private long _device;
    private int _seed;

    /// <summary>Nine o'clock in the morning on the 20th of December 2026, on the clock of the installation.</summary>
    private static readonly DateTime Now = Utc(new DateTime(2026, 12, 20, 9, 0, 0));

    private string Photos => Path.Combine(_root, "photos");

    private ImportWorker Worker => _factory!.Services.GetRequiredService<ImportWorker>();

    private StorageConnections Connections => _factory!.Services.GetRequiredService<StorageConnections>();

    public async Task InitializeAsync()
    {
        if (TestDatabase.Admin is null)
        {
            return;
        }

        _database = await TestDatabase.CreateAsync();
        var db = _database.Db;
        _anna = await _database.AddUserAsync("Anna");
        _anna.Language = "en";
        Directory.CreateDirectory(Photos);
        _storage = new Storage { Name = "Familie", Kind = StorageKind.Local, RootPath = Photos, ForEveryone = false, IsLibrary = true };
        db.Storages.Add(_storage);
        await db.SaveChangesAsync();
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = _storage.Id, UserId = _anna.Id, Role = AccessRole.Editor });
        await db.SaveChangesAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.UseEnvironment("Development");
            web.UseSetting("ConnectionStrings:Default", db.Database.GetConnectionString());
            web.UseSetting("DataDirectory", Path.Combine(_root, "data"));
            web.UseSetting("Logging:LogLevel:Default", "Warning");
            web.ConfigureTestServices(services => services.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>());
        });
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        _device = await WithDbAsync(async services =>
        {
            var scoped = services.GetRequiredService<AppDbContext>();
            var device = await BackupService.DeviceAsync(scoped, _anna.Id, "phone-1", null);
            Assert.True((await BackupService.ChangeAsync(scoped, Connections, _anna.Id, device, new DeviceChange(Name: "iPhone", SetLibrary: true, LibraryId: _storage.Id))).Ok);
            return device.Id;
        });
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

    // ---- helpers -------------------------------------------------------------------------------------------------------------------------------------

    private static DateTime Utc(DateTime local) => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeZoneInfo.Local);

    private async Task<T> WithDbAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        using var scope = _factory!.Services.CreateScope();
        return await work(scope.ServiceProvider);
    }

    private Task<T> DbAsync<T>(Func<AppDbContext, Task<T>> work) => WithDbAsync(s => work(s.GetRequiredService<AppDbContext>()));

    /// <summary>A photo no other test photo has the bytes of; <paramref name="dated"/>: with the time in the file, as the camera writes it (else as a messenger saves it).</summary>
    private byte[] Jpeg(DateTime taken, bool dated)
    {
        using var image = new MagickImage($"xc:rgb({(++_seed * 37) % 256},{(_seed * 91) % 256},{(_seed * 13) % 256})", 64, 48) { Format = MagickFormat.Jpeg };
        image.Comment = "photo " + _seed;
        if (dated)
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.DateTimeOriginal, taken.ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture));
            image.SetProfile(exif);
        }

        return image.ToByteArray();
    }

    private byte[] Movie() => [.. Encoding.ASCII.GetBytes("....ftypqt  movie " + ++_seed), .. new byte[2000]];

    private async Task<BackupItem> StoreAsync(string asset, string resource, string name, DateTime taken, byte[]? bytes = null, bool dated = true)
    {
        var file = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(file, bytes ?? (resource == "photo" ? Jpeg(taken, dated) : Movie()));
        var stored = await DbAsync(async db => await BackupService.StoreAsync(db, Connections, _anna.Id, await db.Devices.FirstAsync(d => d.Id == _device),
            new BackupUpload(asset, resource, name, new DateTimeOffset(Utc(taken)), null), file));
        Assert.True(stored.Ok, stored.Message);
        return stored.Value!;
    }

    /// <summary>A Live Photo as a phone sends it: the photo, then its video.</summary>
    private async Task LiveAsync(string asset, string stem, DateTime taken)
    {
        await StoreAsync(asset, "photo", stem + ".JPG", taken);
        await StoreAsync(asset, "pairedVideo", stem + ".MOV", taken);
    }

    /// <summary>The files came this long before <see cref="Now"/>.</summary>
    private Task UploadedAsync(TimeSpan ago, string? month = null) => DbAsync(db => db.BackupItems.Where(b => month == null || b.Path!.Contains("/" + month + "/"))
        .ExecuteUpdateAsync(u => u.SetProperty(b => b.CreateDate, Now - ago)));

    private async Task<long> OpenAsync() => await DbAsync(db => db.ImportSessions.Where(s => s.State == ImportState.Analyzing || s.State == ImportState.Importing).Select(s => s.Id).SingleAsync());

    /// <summary>The next portion of the automatic sorting, from its start to its end; the files it took.</summary>
    private async Task<List<string>> PortionAsync(DateTime now)
    {
        if (await Worker.AutoSortAsync(now, CancellationToken.None) == 0)
        {
            return [];
        }

        var id = await OpenAsync();
        await Worker.RunAsync(id, CancellationToken.None);
        await Worker.RunAsync(id, CancellationToken.None);
        Assert.Equal(ImportState.Done, await DbAsync(db => db.ImportSessions.Where(s => s.Id == id).Select(s => s.State).SingleAsync()));
        await ScanAsync();
        return await DbAsync(db => db.ImportItems.Where(i => i.ImportSessionId == id).Select(i => i.FileName).OrderBy(n => n).ToListAsync());
    }

    private async Task ScanAsync() => Assert.Equal("done", (await _factory!.Services.GetRequiredService<LibraryScanner>().ScanAsync(_storage.Id, CancellationToken.None)).Phase);

    /// <summary>Every photo and video on the storage but the trash (and the mark MatPhoto leaves in the import folder).</summary>
    private List<string> Files() => [.. Directory.EnumerateFiles(Photos, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Photos, f).Replace('\\', '/'))
        .Where(f => !f.StartsWith(MediaFormats.TrashFolder, StringComparison.Ordinal) && !f.EndsWith("/" + BackupService.PlaceFile, StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

    private Task<LibraryChange<ImportStart>> SortAsync(int? year = null) => DbAsync(db => BackupService.SortAsync(db, _anna.Id, _device, year));

    private Task<WaitingFolder> WaitingAsync() => DbAsync(async db => Assert.Single(await ImportFolders.WaitingAsync(db, Connections, _anna.Id)));

    /// <summary>A person's review of what waits, as suggested, to its end.</summary>
    private async Task ImportAllAsync()
    {
        var token = (await SortAsync()).Value!.Token;
        var id = await DbAsync(db => db.ImportSessions.Where(s => s.Token == token).Select(s => s.Id).SingleAsync());
        await Worker.RunAsync(id, CancellationToken.None);
        await StartAsync(token);
        await Worker.RunAsync(id, CancellationToken.None);
    }

    private Task<bool> StartAsync(Guid token) => DbAsync(async db =>
    {
        var view = (await ImportService.GetAsync(db, _anna.Id, token))!;
        var (found, errors) = await ImportService.DecideAsync(db, _anna.Id, token, new ImportDecision(view.TargetStorageId, view.TargetFolder,
            [.. view.Groups.Select(g => new ImportGroupDecision(g.Id, g.Name, g.Include, g.ExistingAlbumId))]), start: true);
        Assert.Empty(errors);
        return found;
    });

    /// <summary>The storage of the app with one of its functions replaced, until the result is disposed.</summary>
    private Undo Wrap(Func<string, string, CancellationToken, Exception?> move)
    {
        Connections.WrapForTests = inner => new Moving(inner, move);
        return new Undo(Connections);
    }

    private sealed class Undo(StorageConnections connections) : IDisposable
    {
        public void Dispose() => connections.WrapForTests = null;
    }

    private sealed class Moving(IStorageProvider inner, Func<string, string, CancellationToken, Exception?> move) : IStorageProvider
    {
        public StorageKind Kind => inner.Kind;

        public bool HasPermissions => inner.HasPermissions;

        public Task CheckAsync(CancellationToken ct) => inner.CheckAsync(ct);

        public Task<IReadOnlyList<StorageEntry>> ListAsync(string path, CancellationToken ct) => inner.ListAsync(path, ct);

        public Task<StorageEntry?> GetAsync(string path, CancellationToken ct) => inner.GetAsync(path, ct);

        public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken ct) => inner.OpenReadAsync(path, offset, ct);

        public Task WriteAsync(string path, Stream content, long? length, bool overwrite, CancellationToken ct) => inner.WriteAsync(path, content, length, overwrite, ct);

        public Task CreateFolderAsync(string path, CancellationToken ct) => inner.CreateFolderAsync(path, ct);

        public Task MoveAsync(string from, string to, bool overwrite, CancellationToken ct) => move(from, to, ct) is { } error ? throw error : inner.MoveAsync(from, to, overwrite, ct);

        public Task DeleteAsync(string path, CancellationToken ct) => inner.DeleteAsync(path, ct);

        public Task<bool> RemoveEmptyFolderAsync(string path, CancellationToken ct) => inner.RemoveEmptyFolderAsync(path, ct);

        public Task<StorageSpace?> SpaceAsync(CancellationToken ct) => inner.SpaceAsync(ct);
    }

    // ---- the date the phone sent -----------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_photo_without_a_date_has_the_phones_in_the_review_and_in_the_library()
    {
        await StoreAsync("m-1", "photo", "ab12cd.JPG", new DateTime(2025, 3, 4, 18, 30, 0), dated: false);
        await ImportAllAsync();
        Assert.Equal(["2025.03 Everyday/ab12cd.JPG"], Files());
        await ScanAsync();
        var media = await DbAsync(db => db.Media.SingleAsync());
        Assert.Equal((new DateTime(2025, 3, 4, 18, 30, 0), DateSource.Device, new DateTime(2025, 3, 4, 18, 30, 0)), (media.TakenDate, media.DateSource, media.SortDate));
    }

    // ---- Live Photos ----------------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Two_live_photos_of_one_name_stay_two_live_photos()
    {
        // the counter of the camera starts again: the same name twice in a month, and one is in the album already
        await LiveAsync("a", "IMG_0001", new DateTime(2025, 3, 1, 10, 0, 0));
        await ImportAllAsync();
        await ScanAsync();
        await LiveAsync("b", "IMG_0001", new DateTime(2025, 3, 9, 10, 0, 0));
        await LiveAsync("c", "IMG_0001", new DateTime(2025, 3, 20, 10, 0, 0));
        await ImportAllAsync();
        await ScanAsync();
        Assert.Equal(6, Files().Count);
        Assert.Equal(3, await DbAsync(db => db.Media.CountAsync(m => m.LiveVideoId != null)));
        var backups = await DbAsync(db => db.BackupItems.OrderBy(b => b.Asset).ThenBy(b => b.Resource).ToListAsync());
        Assert.All(backups.GroupBy(b => b.Asset), pair => Assert.Single(pair.Select(b => Path.ChangeExtension(b.Path, null)).Distinct()));
    }

    [DbFact]
    public async Task The_video_that_came_a_night_later_goes_beside_its_photo()
    {
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 1, 10, 0, 0));
        await ImportAllAsync();
        await ScanAsync();

        // the person moved the photo into an album of its own meanwhile; another photo of that name came besides
        Directory.CreateDirectory(Path.Combine(Photos, "2025.03.01 Zoo"));
        File.Move(Path.Combine(Photos, "2025.03 Everyday", "IMG_0001.JPG"), Path.Combine(Photos, "2025.03.01 Zoo", "IMG_0001.JPG"));
        await ScanAsync();
        await StoreAsync("a", "pairedVideo", "IMG_0001.MOV", new DateTime(2025, 3, 1, 10, 0, 0));
        await StoreAsync("b", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 12, 10, 0, 0));
        await ImportAllAsync();
        Assert.Equal(["2025.03 Everyday/IMG_0001.JPG", "2025.03.01 Zoo/IMG_0001.JPG", "2025.03.01 Zoo/IMG_0001.MOV"], Files());
    }

    [DbFact]
    public async Task A_photo_the_library_has_already_waits_beside_its_video_all_the_same()
    {
        // the bytes of the photo are in the library (sent by a friend, imported), without its video
        var bytes = Jpeg(new DateTime(2025, 3, 1, 10, 0, 0), dated: true);
        Directory.CreateDirectory(Path.Combine(Photos, "Freunde"));
        await File.WriteAllBytesAsync(Path.Combine(Photos, "Freunde", "von Ben.JPG"), bytes);
        await ScanAsync();
        await StoreAsync("a", "pairedVideo", "IMG_0001.MOV", new DateTime(2025, 3, 1, 10, 0, 0));
        Assert.Equal(BackupState.Waiting, (await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 1, 10, 0, 0), bytes)).State);
        await ImportAllAsync();
        await ScanAsync();
        var photo = await DbAsync(db => db.Media.SingleAsync(m => m.LiveVideoId != null));
        Assert.Equal(Path.ChangeExtension(photo.Path, ".MOV"), await DbAsync(db => db.Media.Where(m => m.Id == photo.LiveVideoId).Select(m => m.Path).SingleAsync()));
    }

    [DbFact]
    public async Task A_live_photo_whose_video_is_locked_waits_as_a_whole()
    {
        await LiveAsync("a", "IMG_0001", new DateTime(2025, 3, 1, 10, 0, 0));
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2025, 3, 2, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        using (Wrap((from, _, _) => from.EndsWith("IMG_0001.MOV", StringComparison.Ordinal) ? new StorageException(StorageError.Locked) : null))
        {
            Assert.Equal(3, (await PortionAsync(Now)).Count);
        }

        Assert.Equal(["2025.03 Everyday/IMG_0002.JPG", "Imports/Backup Anna iPhone/2025/2025.03/IMG_0001.JPG", "Imports/Backup Anna iPhone/2025/2025.03/IMG_0001.MOV"], Files());

        // tried again after an hour, not in a loop
        var ended = await DbAsync(db => db.ImportSessions.MaxAsync(s => s.FinishedDate))!;
        Assert.Empty(await PortionAsync(ended!.Value.AddMinutes(45) > Now ? ended.Value.AddMinutes(45) : Now));
        Assert.Equal(["IMG_0001.JPG", "IMG_0001.MOV"], await PortionAsync((ended.Value > Now ? ended.Value : Now).AddMinutes(61)));
        Assert.Equal(["2025.03 Everyday/IMG_0001.JPG", "2025.03 Everyday/IMG_0001.MOV", "2025.03 Everyday/IMG_0002.JPG"], Files());
    }

    // ---- a restart in the middle ------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_server_that_stops_in_the_middle_of_a_portion_goes_on_and_loses_nothing()
    {
        for (var day = 1; day <= 4; day++)
        {
            await LiveAsync("a" + day, "IMG_000" + day, new DateTime(2025, 3, day, 10, 0, 0));
        }

        await UploadedAsync(TimeSpan.FromHours(2));
        Assert.Equal(1, await Worker.AutoSortAsync(Now, CancellationToken.None));
        var id = await OpenAsync();
        await Worker.RunAsync(id, CancellationToken.None);

        // stopped after each file once: before it moved, and after it moved but before that was saved
        for (var stop = 1; stop <= 8; stop++)
        {
            var moves = 0;
            using var source = new CancellationTokenSource();
            using (Wrap((_, _, _) => ++moves == 2 ? new OperationCanceledException() : null))
            {
                try
                {
                    await Worker.RunAsync(id, source.Token);
                }
                catch (OperationCanceledException)
                {
                    // the app went down
                }
            }

            if (await DbAsync(db => db.ImportSessions.Where(s => s.Id == id).Select(s => s.State).SingleAsync()) == ImportState.Done)
            {
                break;
            }
        }

        await Worker.RunAsync(id, CancellationToken.None);
        var session = await DbAsync(db => db.ImportSessions.SingleAsync(s => s.Id == id));
        Assert.Equal((ImportState.Done, 4, 0), (session.State, session.ImportedCount, session.FailedCount)); // (four Live Photos: eight files)
        Assert.Equal([.. Enumerable.Range(1, 4).SelectMany(d => new[] { $"2025.03 Everyday/IMG_000{d}.JPG", $"2025.03 Everyday/IMG_000{d}.MOV" })], Files());
        Assert.False(Directory.Exists(Path.Combine(Photos, "Imports", "Backup Anna iPhone", "2025")));
        Assert.Equal(8, await DbAsync(db => db.BackupItems.CountAsync(b => b.State == BackupState.Imported && b.Path!.StartsWith("2025.03 Everyday/"))));
    }

    [DbFact]
    public async Task An_automatic_import_stopped_before_it_decided_goes_on_but_never_one_the_person_touched()
    {
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 1, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        await Worker.AutoSortAsync(Now, CancellationToken.None);
        var id = await OpenAsync();
        await Worker.RunAsync(id, CancellationToken.None);
        await DbAsync(db => db.ImportSessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Review).SetProperty(s => s.UpdateUserId, _anna.Id)));
        await Worker.AutoSortAsync(Now, CancellationToken.None);
        Assert.Equal(ImportState.Review, await DbAsync(db => db.ImportSessions.Select(s => s.State).SingleAsync()));
        await DbAsync(db => db.ImportSessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.UpdateUserId, (long?)null)));
        await Worker.AutoSortAsync(Now, CancellationToken.None);
        Assert.Equal(ImportState.Importing, await DbAsync(db => db.ImportSessions.Select(s => s.State).SingleAsync()));
    }

    // ---- the automatic sorting --------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_new_phone_is_sorted_by_itself_month_by_month_while_it_still_uploads()
    {
        Assert.True(await DbAsync(db => db.Devices.Select(d => d.AutoSort).SingleAsync()));
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2026, 12, 18, 10, 0, 0));
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2026, 11, 5, 10, 0, 0));
        await StoreAsync("c", "photo", "IMG_0003.JPG", new DateTime(2025, 6, 5, 10, 0, 0));

        // of today, and of a night that is not over
        await StoreAsync("d", "photo", "IMG_0004.JPG", new DateTime(2026, 12, 20, 8, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));

        // June of 2025 is still coming in
        await UploadedAsync(TimeSpan.FromMinutes(5), "2025.06");
        Assert.Equal(["IMG_0001.JPG", "IMG_0002.JPG"], await PortionAsync(Now));
        Assert.Empty(await PortionAsync(Now.AddMinutes(1)));
        Assert.Equal(["IMG_0003.JPG"], await PortionAsync(Now.AddMinutes(26)));
        Assert.Empty(await PortionAsync(Now.AddHours(10)));
        Assert.Equal(["IMG_0004.JPG"], await PortionAsync(Now.AddHours(20)));
        Assert.Equal(["2025.06 Everyday/IMG_0003.JPG", "2026.11 Everyday/IMG_0002.JPG", "2026.12 Everyday/IMG_0001.JPG", "2026.12 Everyday/IMG_0004.JPG"], Files());
    }

    [DbFact]
    public async Task The_night_belongs_to_the_day_before_until_four()
    {
        Assert.Equal(new DateTime(2026, 12, 20, 4, 0, 0), AutoSorting.DayOver(Utc(new DateTime(2026, 12, 20, 4, 0, 0))));
        Assert.Equal(new DateTime(2026, 12, 19, 4, 0, 0), AutoSorting.DayOver(Utc(new DateTime(2026, 12, 20, 3, 59, 0))));
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2026, 12, 19, 23, 0, 0));
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2026, 12, 20, 1, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(10));
        Assert.Empty(await PortionAsync(Utc(new DateTime(2026, 12, 20, 3, 0, 0))));
        Assert.Equal(["IMG_0001.JPG", "IMG_0002.JPG"], await PortionAsync(Now));
    }

    [DbFact]
    public async Task A_portion_takes_whole_months_up_to_its_size_and_the_next_waits_for_the_scan()
    {
        // 1,000 files of May, 700 of April, 100 of March: records alone, the portions are only counted
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2025, 5, 1, 10, 0, 0));
        await DbAsync(async db =>
        {
            var first = await db.BackupItems.AsNoTracking().SingleAsync();
            foreach (var (month, count) in new[] { (5, 999), (4, 700), (3, 100) })
            {
                for (var n = 0; n < count; n++)
                {
                    db.BackupItems.Add(new BackupItem
                    {
                        DeviceId = _device, Asset = $"{month}-{n}", Resource = "photo", ContentHash = new string('0', 64), Size = 1, StorageId = first.StorageId, FileName = "x.JPG",
                        Path = $"Imports/Backup Anna iPhone/2025/2025.0{month}/x{n}.JPG", TakenDate = Utc(new DateTime(2025, month, 2, 10, 0, 0)), CreateDate = first.CreateDate,
                    });
                }
            }

            return await db.SaveChangesAsync();
        });
        await UploadedAsync(TimeSpan.FromHours(2));
        Assert.Equal(1, await Worker.AutoSortAsync(Now, CancellationToken.None));
        Assert.Equal(1000, await DbAsync(db => db.ImportItems.CountAsync()));

        // one portion of a phone at a time
        Assert.Equal(0, await Worker.AutoSortAsync(Now.AddMinutes(1), CancellationToken.None));

        // done, but the scan has not shown its albums yet; then, or after half an hour, the next one
        await DbAsync(db => db.ImportItems.ExecuteUpdateAsync(u => u.SetProperty(i => i.State, ImportItemState.Imported)));
        await DbAsync(db => db.BackupItems.Where(b => b.Path!.Contains("/2025.05/")).ExecuteUpdateAsync(u => u.SetProperty(b => b.State, BackupState.Imported)));
        await DbAsync(db => db.ImportSessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Done).SetProperty(s => s.ImportedCount, 1000).SetProperty(s => s.FinishedDate, Now)));
        await DbAsync(db => db.Storages.ExecuteUpdateAsync(u => u.SetProperty(s => s.LastScanDate, Now.AddMinutes(-5))));
        Assert.Equal(0, await Worker.AutoSortAsync(Now.AddMinutes(2), CancellationToken.None));
        await DbAsync(db => db.Storages.ExecuteUpdateAsync(u => u.SetProperty(s => s.LastScanDate, Now.AddMinutes(3))));
        Assert.Equal(1, await Worker.AutoSortAsync(Now.AddMinutes(4), CancellationToken.None));
        Assert.Equal(1800, await DbAsync(db => db.ImportItems.CountAsync()));
    }

    [DbFact]
    public async Task A_portion_that_fails_does_not_stop_the_other_months()
    {
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2026, 11, 5, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        Assert.Equal(1, await Worker.AutoSortAsync(Now, CancellationToken.None));
        await DbAsync(db => db.ImportSessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Failed).SetProperty(s => s.FinishedDate, Now)));
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2026, 10, 5, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        Assert.Equal(["IMG_0002.JPG"], await PortionAsync(Now.AddMinutes(1)));

        // an hour later, then after two, four … a day at most
        Assert.Equal(["IMG_0001.JPG"], await PortionAsync(Now.AddMinutes(61)));
        Assert.Equal([1, 2, 4, 8, 16, 24, 24], Enumerable.Range(1, 7).Select(n => (int)AutoSorting.Patience(n).TotalHours));
    }

    [DbFact]
    public async Task An_automatic_import_that_cannot_be_decided_does_not_stop_the_others()
    {
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2026, 11, 5, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        Assert.Equal(1, await Worker.AutoSortAsync(Now, CancellationToken.None));
        await DbAsync(db => db.ImportSessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Review)));
        await DbAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION broken() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'broken'; END $$;
            CREATE TRIGGER broken BEFORE UPDATE ON "ImportSession" FOR EACH ROW WHEN (NEW."UpdateUserId" IS NOT NULL) EXECUTE FUNCTION broken();
            """));
        await Worker.AutoSortAsync(Now, CancellationToken.None);
        Assert.Equal(ImportState.Failed, await DbAsync(db => db.ImportSessions.Select(s => s.State).SingleAsync()));
        await DbAsync(db => db.Database.ExecuteSqlRawAsync("""DROP TRIGGER broken ON "ImportSession";"""));
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2026, 10, 5, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        Assert.Contains("IMG_0002.JPG", await PortionAsync(DateTime.UtcNow));
    }

    [DbFact]
    public async Task A_person_who_sorts_by_hand_keeps_what_they_have_open()
    {
        await LiveAsync("a", "IMG_0001", new DateTime(2025, 3, 1, 10, 0, 0));
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2024, 3, 1, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        var review = (await SortAsync(2025)).Value!;
        Assert.Equal(["IMG_0002.JPG"], await PortionAsyncBeside(review.Token));

        // nothing of the review was touched; a video left waiting on purpose keeps its photo
        Assert.Equal(["2024.03 Everyday/IMG_0002.JPG", "Imports/Backup Anna iPhone/2025/2025.03/IMG_0001.JPG", "Imports/Backup Anna iPhone/2025/2025.03/IMG_0001.MOV"], Files());
        await DbAsync(db => db.ImportSessions.Where(s => s.Token == review.Token).ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Cancelled)));
        await DbAsync(db => db.BackupItems.Where(b => b.Resource == "pairedVideo").ExecuteUpdateAsync(u => u.SetProperty(b => b.SkippedDate, Now)));
        Assert.Equal(0, await Worker.AutoSortAsync(Now.AddMinutes(5), CancellationToken.None));
    }

    private async Task<List<string>> PortionAsyncBeside(Guid review)
    {
        await DbAsync(db => db.ImportSessions.Where(s => s.Token == review).ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Review)));
        return await PortionAsync(Now);
    }

    // ---- the years ---------------------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_year_is_sorted_for_itself_and_does_not_block_another()
    {
        await LiveAsync("a", "IMG_0001", new DateTime(2025, 3, 1, 10, 0, 0));
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2025, 7, 1, 10, 0, 0));
        await StoreAsync("c", "photo", "IMG_0003.JPG", new DateTime(2024, 7, 1, 10, 0, 0));
        var waiting = await WaitingAsync();
        Assert.Equal((3, 0, true), (waiting.Count, waiting.Held, waiting.AutoSort));
        Assert.Equal([new WaitingPeriod(2025, 2), new WaitingPeriod(2024, 1)], waiting.Periods);

        var first = (await SortAsync(2025)).Value!;
        var other = (await SortAsync(2024)).Value!;
        Assert.False(first.Reopened || other.Reopened);
        Assert.NotEqual(first.Token, other.Token);
        Assert.Equal(new ImportStart(first.Token, Reopened: true), (await SortAsync(2025)).Value);
        Assert.Equal(ChangeStatus.Conflict, (await SortAsync(2023)).Status);
        waiting = await WaitingAsync();
        Assert.Equal((0, 3), (waiting.Count, waiting.Held));
        Assert.Equal([(2025, 0, first.Token, 2), (2024, 0, other.Token, 1)], waiting.Periods!.Select(p => (p.Year, p.Count, p.Review!.Value, p.Held)));
        Assert.Equal(["IMG_0001.JPG", "IMG_0001.MOV", "IMG_0002.JPG"],
            await DbAsync(db => db.ImportItems.Where(i => i.ImportSession!.Token == first.Token).Select(i => i.FileName).OrderBy(n => n).ToListAsync()));

        // the review of the whole phone has nothing of a year whose photos came later
        await DbAsync(db => db.ImportSessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Cancelled)));
        var all = (await SortAsync()).Value!;
        Assert.Equal(all.Token, (await SortAsync(2024)).Value!.Token);
        await StoreAsync("d", "photo", "IMG_0004.JPG", new DateTime(2023, 7, 1, 10, 0, 0));
        Assert.NotEqual(all.Token, (await SortAsync(2023)).Value!.Token);
    }

    [DbFact]
    public async Task A_review_of_an_import_folder_waits_for_ever_and_an_upload_into_the_data_volume_a_week()
    {
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 1, 10, 0, 0));
        var review = (await SortAsync()).Value!.Token;
        var upload = await DbAsync(async db =>
        {
            var session = db.ImportSessions.Add(new ImportSession { UserId = _anna.Id, Source = ImportSource.Upload }).Entity;
            await db.SaveChangesAsync();
            return session.Token;
        });
        await DbAsync(db => db.ImportSessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Review).SetProperty(s => s.UpdateDate, DateTime.UtcNow.AddDays(-60))));
        await WithDbAsync(s => s.GetRequiredService<InstanceService>().CleanUpAsync());
        Assert.Equal(ImportState.Review, await DbAsync(db => db.ImportSessions.Where(s => s.Token == review).Select(s => s.State).SingleAsync()));
        Assert.Equal(ImportState.Cancelled, await DbAsync(db => db.ImportSessions.Where(s => s.Token == upload).Select(s => s.State).SingleAsync()));
    }

    // ---- year folders -------------------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task New_albums_go_into_the_folder_of_their_year_when_the_library_has_such_folders()
    {
        Directory.CreateDirectory(Path.Combine(Photos, "2024", "2024.07.14 Sommer"));
        await File.WriteAllBytesAsync(Path.Combine(Photos, "2024", "2024.07.14 Sommer", "A.JPG"), Jpeg(new DateTime(2024, 7, 14, 10, 0, 0), dated: true));
        await ScanAsync();
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 1, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        await PortionAsync(Now);
        Assert.Contains("2025/2025.03 Everyday/IMG_0001.JPG", Files());

        // a review shows it as a switch, and switched off the albums go to the top
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2025, 5, 1, 10, 0, 0));
        var token = (await SortAsync()).Value!.Token;
        await Worker.RunAsync(await OpenAsync(), CancellationToken.None);
        var view = (await DbAsync(db => ImportService.GetAsync(db, _anna.Id, token)))!;
        Assert.Equal((string.Empty, true), (view.TargetFolder, view.YearFolders));
        await DbAsync(db => ImportService.DecideAsync(db, _anna.Id, token, new ImportDecision(view.TargetStorageId, view.TargetFolder,
            [.. view.Groups.Select(g => new ImportGroupDecision(g.Id, g.Name, true, null))], YearFolders: false), start: true));
        await Worker.RunAsync(await OpenAsync(), CancellationToken.None);
        Assert.Contains("2025.05 Everyday/IMG_0002.JPG", Files());
    }
}
