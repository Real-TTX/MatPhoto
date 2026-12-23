using System.Globalization;
using ImageMagick;
using MatPhoto.Data;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatPhoto.Tests;

/// <summary>
/// What goes wrong while a backup is sorted – the storage goes away, the phone sends more, two phones at once –, and the trips that lie across the portions: no
/// photo is lost or forgotten, and one trip is one album.
/// </summary>
public sealed partial class BackupSortTests
{
    private static readonly (double Lat, double Lon) Munich = (48.137, 11.575), Rimini = (44.060, 12.568), Riccione = (43.999, 12.656);

    /// <summary>A photo with its time and its place in the file.</summary>
    private byte[] Placed(DateTime taken, (double Lat, double Lon) place)
    {
        using var image = new MagickImage(Jpeg(taken, dated: true));
        var exif = (ExifProfile)image.GetExifProfile()!;
        static Rational[] Degrees(double value) => [new((uint)value, 1), new((uint)Math.Round((value - Math.Floor(value)) * 60_000), 1000), new(0, 1)];
        exif.SetValue(ExifTag.GPSLatitudeRef, "N");
        exif.SetValue(ExifTag.GPSLatitude, Degrees(place.Lat));
        exif.SetValue(ExifTag.GPSLongitudeRef, "E");
        exif.SetValue(ExifTag.GPSLongitude, Degrees(place.Lon));
        image.SetProfile(exif);
        return image.ToByteArray();
    }

    /// <summary>The library knows where home is: a photo on each of twelve days.</summary>
    private async Task HomeAsync(int year, int month)
    {
        var album = Path.Combine(Photos, string.Create(CultureInfo.InvariantCulture, $"{year}.{month:D2} Everyday"));
        Directory.CreateDirectory(album);
        for (var day = 1; day <= 12; day++)
        {
            await File.WriteAllBytesAsync(Path.Combine(album, $"home{day}.JPG"), Placed(new DateTime(year, month, day, 12, 0, 0), Munich));
        }

        await ScanAsync();
    }

    private List<string> FoldersOf(string names) => [.. Files().Where(f => Path.GetFileName(f).StartsWith(names, StringComparison.Ordinal)).Select(f => f[..f.LastIndexOf('/')]).Distinct()];

    // ---- the storage ---------------------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public Task A_storage_that_is_gone_while_a_portion_is_read_makes_no_file_one_nobody_sorts() => GoneWhileReadAsync(mountPointStays: false);

    [DbFact]
    public Task A_storage_that_is_not_mounted_while_a_portion_is_read_makes_no_file_one_nobody_sorts() => GoneWhileReadAsync(mountPointStays: true);

    private async Task GoneWhileReadAsync(bool mountPointStays)
    {
        await LiveAsync("a", "IMG_0001", new DateTime(2025, 3, 1, 10, 0, 0));
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2025, 3, 2, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        Assert.Equal(1, await Worker.AutoSortAsync(Now, CancellationToken.None));
        var id = await OpenAsync();

        // the NAS restarts: its folder is gone, or – not mounted – empty
        Directory.Move(Photos, Photos + ".off");
        if (mountPointStays)
        {
            Directory.CreateDirectory(Photos);
        }

        await Assert.ThrowsAsync<StorageException>(() => Worker.RunAsync(id, CancellationToken.None));
        if (mountPointStays)
        {
            Directory.Delete(Photos);
        }

        Directory.Move(Photos + ".off", Photos);
        Assert.Equal(3, await DbAsync(db => db.BackupItems.CountAsync(b => b.State == BackupState.Waiting && b.SkippedDate == null)));

        // the background ends such an import; its files are tried again
        await DbAsync(db => db.ImportSessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Failed).SetProperty(s => s.FinishedDate, Now)));
        Assert.Equal(3, (await PortionAsync(Now.AddMinutes(61))).Count);
        Assert.Equal(["2025.03 Everyday/IMG_0001.JPG", "2025.03 Everyday/IMG_0001.MOV", "2025.03 Everyday/IMG_0002.JPG"], Files());
    }

    [DbFact]
    public async Task A_storage_known_to_be_gone_starts_no_portion()
    {
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 1, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        Connections.Report(_storage.Id, new StorageStatus(false, DateTime.UtcNow, StorageError.Unreachable));
        Assert.Equal(0, await Worker.AutoSortAsync(Now, CancellationToken.None));
        Connections.Report(_storage.Id, new StorageStatus(true, DateTime.UtcNow));
        Assert.Equal(1, await Worker.AutoSortAsync(Now, CancellationToken.None));
    }

    [DbFact]
    public async Task A_file_the_storage_does_not_give_once_is_read_again()
    {
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 1, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        var reads = 0;
        Connections.WrapForTests = inner => new Troubled(inner) { Read = _ => ++reads == 1 ? new StorageException(StorageError.Timeout) : null };
        using (new Undo(Connections))
        {
            await PortionAsync(Now);
        }

        Assert.Equal(["2025.03 Everyday/IMG_0001.JPG"], Files());
    }

    [DbFact]
    public async Task A_storage_that_goes_away_during_the_run_stops_it_and_every_file_is_tried_again()
    {
        for (var day = 1; day <= 5; day++)
        {
            await LiveAsync("a" + day, "IMG_000" + day, new DateTime(2025, 3, day, 10, 0, 0));
        }

        await UploadedAsync(TimeSpan.FromHours(2));
        await Worker.AutoSortAsync(Now, CancellationToken.None);
        var id = await OpenAsync();
        await Worker.RunAsync(id, CancellationToken.None);

        // gone after the photo of the second one moved: nothing can bring it back
        int moves = 0, tried = 0;
        bool Gone() => moves >= 3;
        Connections.WrapForTests = inner => new Troubled(inner)
        {
            Check = () => Gone() ? new StorageException(StorageError.Unreachable) : null,
            Move = (_, _) =>
            {
                if (Gone())
                {
                    tried++;
                    return new StorageException(StorageError.Unreachable);
                }

                moves++;
                return null;
            },
        };
        using (new Undo(Connections))
        {
            await Assert.ThrowsAsync<StorageException>(() => Worker.RunAsync(id, CancellationToken.None));
        }

        Assert.Equal(2, tried); // the video, and the photo on its way back: not every other file too, a minute each
        await DbAsync(db => db.ImportSessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Failed).SetProperty(s => s.FinishedDate, Now)));
        Assert.Equal((3, 7), await DbAsync(async db => (await db.BackupItems.CountAsync(b => b.State == BackupState.Imported),
            await db.BackupItems.CountAsync(b => b.State == BackupState.Waiting && b.SkippedDate == null))));
        await ScanAsync();
        Assert.Equal(7, (await PortionAsync(Now.AddMinutes(61))).Count);
        Assert.Equal([.. Enumerable.Range(1, 5).SelectMany(d => new[] { $"2025.03 Everyday/IMG_000{d}.JPG", $"2025.03 Everyday/IMG_000{d}.MOV" })], Files());
        Assert.Equal(5, await DbAsync(db => db.Media.CountAsync(m => m.LiveVideoId != null)));
    }

    [DbFact]
    public async Task A_move_the_storage_did_but_did_not_confirm_keeps_a_live_photo_whole()
    {
        await LiveAsync("a", "IMG_0001", new DateTime(2025, 3, 1, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        Connections.WrapForTests = inner => new Troubled(inner)
        {
            Moved = (from, _) => from.StartsWith("Imports/", StringComparison.Ordinal) && from.EndsWith(".MOV", StringComparison.Ordinal) ? new StorageException(StorageError.Timeout) : null,
        };
        using (new Undo(Connections))
        {
            await PortionAsync(Now);
        }

        Assert.Equal(["2025.03 Everyday/IMG_0001.JPG", "2025.03 Everyday/IMG_0001.MOV"], Files());
        Assert.Equal(2, await DbAsync(db => db.BackupItems.CountAsync(b => b.State == BackupState.Imported)));
    }

    [DbFact]
    public async Task A_copy_that_breaks_off_leaves_no_half_photo_in_the_album()
    {
        var other = Path.Combine(_root, "other");
        Directory.CreateDirectory(other);
        var into = await DbAsync(async db =>
        {
            var storage = new Storage { Name = "Andere", Kind = StorageKind.Local, RootPath = other, ForEveryone = true, IsLibrary = true };
            db.Storages.Add(storage);
            await db.SaveChangesAsync();
            db.StorageAccess.Add(new StorageAccessEntry { StorageId = storage.Id, UserId = _anna.Id, Role = AccessRole.Editor });
            await db.SaveChangesAsync();
            return storage.Id;
        });
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 1, 10, 0, 0));
        var token = await ReviewAsync();
        Connections.WrapForTests = inner => new Troubled(inner) { BreakOff = 40 };
        using (new Undo(Connections))
        {
            await RunAsync(token, new { target = new { library = into.ToString(CultureInfo.InvariantCulture) }, start = true });
        }

        Assert.DoesNotContain(Directory.EnumerateFiles(other, "*.JPG", SearchOption.AllDirectories), f => !f.Contains(MediaFormats.TrashFolder, StringComparison.Ordinal));
        Assert.Equal(["Imports/Backup Anna iPhone/2025/2025.03/IMG_0001.JPG"], Files());
        Assert.Equal(1, await DbAsync(db => db.BackupItems.CountAsync(b => b.State == BackupState.Waiting && b.SkippedDate == null)));
    }

    // ---- the phone goes on -----------------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_photo_of_the_same_name_that_comes_while_a_portion_runs_is_not_taken_for_the_one_that_moved()
    {
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 1, 10, 0, 0));
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2025, 3, 2, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        var moves = 0;
        using (Wrap((_, _, _) =>
        {
            if (++moves == 2)
            {
                Task.Run(() => StoreAsync("c", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 3, 10, 0, 0))).GetAwaiter().GetResult();
            }

            return null;
        }))
        {
            await PortionAsync(Now);
        }

        Assert.Equal([("a", BackupState.Imported), ("b", BackupState.Imported), ("c", BackupState.Waiting)],
            await DbAsync(async db => (await db.BackupItems.OrderBy(b => b.Asset).ToListAsync()).Select(b => (b.Asset, b.State)).ToList()));
        await UploadedAsync(TimeSpan.FromHours(2));
        await PortionAsync(DateTime.UtcNow.AddDays(1));
        Assert.Equal(3, Files().Count(f => f.StartsWith("2025.03 Everyday/", StringComparison.Ordinal)));
        foreach (var backup in await DbAsync(db => db.BackupItems.ToListAsync()))
        {
            Assert.Equal(backup.ContentHash, await DbAsync(db => db.Media.Where(m => m.Path == backup.Path).Select(m => m.ContentHash).SingleAsync()));
        }
    }

    [DbFact]
    public async Task A_photo_that_comes_while_the_empty_folder_of_its_month_goes_stays()
    {
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 1, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        await File.WriteAllTextAsync(Path.Combine(Photos, "Imports", "Backup Anna iPhone", "2025", "2025.03", ".DS_Store"), "left by a Mac");
        var came = false;
        void Come()
        {
            if (!came)
            {
                came = true;
                Task.Run(() => StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2025, 3, 3, 10, 0, 0))).GetAwaiter().GetResult();
            }
        }

        Connections.WrapForTests = inner => new Troubled(inner)
        {
            Remove = _ => Come(),
            Move = (from, _) =>
            {
                if (from.EndsWith("/2025", StringComparison.Ordinal) || from.EndsWith("/2025.03", StringComparison.Ordinal))
                {
                    Come();
                }

                return null;
            },
        };
        using (new Undo(Connections))
        {
            await PortionAsync(Now);
        }

        Assert.True(came);
        Assert.Equal(["2025.03 Everyday/IMG_0001.JPG", "Imports/Backup Anna iPhone/2025/2025.03/IMG_0002.JPG"], Files());
    }

    [DbFact]
    public async Task A_scan_that_began_before_a_portion_ended_does_not_let_the_next_one_go()
    {
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2025, 5, 1, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        await Worker.AutoSortAsync(Now, CancellationToken.None);
        var id = await OpenAsync();
        await Worker.RunAsync(id, CancellationToken.None);
        await Worker.RunAsync(id, CancellationToken.None);
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2025, 4, 1, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        await DbAsync(db => db.ImportSessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.FinishedDate, Now)));
        await DbAsync(db => db.Storages.ExecuteUpdateAsync(u => u.SetProperty(s => s.LastScanDate, Now.AddMinutes(1))));
        Assert.Equal(0, await Worker.AutoSortAsync(Now.AddMinutes(2), CancellationToken.None));
        await ScanAsync();
        await DbAsync(db => db.Storages.ExecuteUpdateAsync(u => u.SetProperty(s => s.LastScanDate, Now.AddMinutes(3))));
        Assert.Equal(1, await Worker.AutoSortAsync(Now.AddMinutes(4), CancellationToken.None));
    }

    [DbFact]
    public async Task A_photo_from_the_future_does_not_wait_for_its_day()
    {
        await StoreAsync("a", "photo", "DSC_0001.JPG", new DateTime(2041, 1, 1, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromDays(2));
        Assert.Equal(["DSC_0001.JPG"], await PortionAsync(Now));
    }

    // ---- one trip, one album ------------------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_trip_over_new_years_eve_and_the_edge_of_a_portion_is_one_album_and_its_next_day_goes_there_too()
    {
        await HomeAsync(2026, 11);
        var morning = Utc(new DateTime(2027, 1, 3, 9, 0, 0));
        foreach (var day in new[] { new DateTime(2026, 12, 30), new DateTime(2026, 12, 31), new DateTime(2027, 1, 1), new DateTime(2027, 1, 2) })
        {
            for (var n = 1; n <= 3; n++)
            {
                await StoreAsync($"{day:MMdd}-{n}", "photo", $"T{day:MMdd}{n}.JPG", day.AddHours(10 + n), Placed(day.AddHours(10 + n), Rimini));
            }
        }

        // December is still coming in when January is sorted
        await DbAsync(db => db.BackupItems.ExecuteUpdateAsync(u => u.SetProperty(b => b.CreateDate, morning.AddHours(-5))));
        await DbAsync(db => db.BackupItems.Where(b => b.Path!.Contains("/2026.12/")).ExecuteUpdateAsync(u => u.SetProperty(b => b.CreateDate, morning.AddMinutes(-5))));
        Assert.Equal(6, (await PortionAsync(morning)).Count);
        Assert.Equal(6, (await PortionAsync(morning.AddMinutes(40))).Count);
        await StoreAsync("last", "photo", "T0103.JPG", new DateTime(2027, 1, 3, 11, 0, 0), Placed(new DateTime(2027, 1, 3, 11, 0, 0), Rimini));
        await DbAsync(db => db.BackupItems.Where(b => b.Asset == "last").ExecuteUpdateAsync(u => u.SetProperty(b => b.CreateDate, morning.AddHours(3))));
        Assert.Single(await PortionAsync(morning.AddDays(1)));
        Assert.Contains("Rimini", Assert.Single(FoldersOf("T")), StringComparison.Ordinal);
        Assert.Equal(13, Files().Count(f => Path.GetFileName(f).StartsWith('T')));
    }

    [DbFact]
    public async Task Two_phones_of_a_family_are_sorted_one_after_the_other_and_share_the_album_of_the_trip()
    {
        await HomeAsync(2026, 6);
        var (anna, phone) = (_anna, _device);
        async Task TripAsync(string stem, (double Lat, double Lon) place)
        {
            for (var n = 1; n <= 6; n++)
            {
                var taken = new DateTime(2026, 7, 11 + ((n + 1) / 2), 10 + n, 0, 0);
                await StoreAsync(stem + n, "photo", $"IMG_000{n}.JPG", taken, Placed(taken, place));
            }
        }

        await TripAsync("a", Rimini);
        _anna = await _database!.AddUserAsync("Ben");
        _device = await DbAsync(async db =>
        {
            db.StorageAccess.Add(new StorageAccessEntry { StorageId = _storage.Id, UserId = _anna.Id, Role = AccessRole.Editor });
            await db.SaveChangesAsync();
            var device = await BackupService.DeviceAsync(db, _anna.Id, "phone-2", null);
            Assert.True((await BackupService.ChangeAsync(db, Connections, _anna.Id, device, new DeviceChange(Name: "iPhone", SetLibrary: true, LibraryId: _storage.Id))).Ok);
            return device.Id;
        });
        await TripAsync("b", Riccione);
        await UploadedAsync(TimeSpan.FromHours(2));
        Assert.Equal(6, (await PortionAsync(Now)).Count);

        // Anna's phone has more; Ben's waited longer
        (_anna, _device) = (anna, phone);
        await StoreAsync("a7", "photo", "IMG_0007.JPG", new DateTime(2026, 7, 14, 10, 0, 0), Placed(new DateTime(2026, 7, 14, 10, 0, 0), Rimini));
        await UploadedAsync(TimeSpan.FromHours(2));
        Assert.Equal(6, (await PortionAsync(Now.AddMinutes(1))).Count);
        Assert.Single(await PortionAsync(Now.AddMinutes(2)));
        Assert.Single(FoldersOf("IMG_"));
        Assert.Equal(13, Files().Count(f => Path.GetFileName(f).StartsWith("IMG_", StringComparison.Ordinal)));
    }

    [DbFact]
    public async Task The_last_portions_of_a_backup_go_into_folders_per_year_as_the_first_did()
    {
        for (var day = 1; day <= 15; day++)
        {
            var album = Path.Combine(Photos, $"2020.01.{day:D2} Fest");
            Directory.CreateDirectory(album);
            await File.WriteAllBytesAsync(Path.Combine(album, "A.JPG"), Jpeg(new DateTime(2020, 1, day, 10, 0, 0), dated: true));
        }

        await ScanAsync();
        for (var month = 0; month < 14; month++)
        {
            await StoreAsync("m" + month, "photo", $"IMG_{month:D4}.JPG", new DateTime(2025, 10, 5, 10, 0, 0).AddMonths(month));
        }

        // the two oldest months come in last
        await UploadedAsync(TimeSpan.FromHours(2));
        await UploadedAsync(TimeSpan.FromMinutes(5), "2025.10");
        await UploadedAsync(TimeSpan.FromMinutes(5), "2025.11");
        Assert.Equal(12, (await PortionAsync(Now)).Count);
        Assert.Contains("2026/2026.11 Everyday/IMG_0013.JPG", Files());
        Assert.Equal(2, (await PortionAsync(Now.AddMinutes(40))).Count);
        Assert.Contains("2025/2025.10 Everyday/IMG_0000.JPG", Files());
    }

    // ---- the last copy --------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>The month of the backup in the import folder of the phone.</summary>
    private const string March = "Imports/Backup Anna iPhone/2025/2025.03";

    private string OnDisk(string path) => Path.Combine(Photos, path.Replace('/', Path.DirectorySeparatorChar));

    [DbFact]
    public async Task A_copy_of_a_photo_the_library_lost_since_its_last_scan_is_not_trashed()
    {
        var taken = new DateTime(2025, 3, 1, 10, 0, 0);
        var bytes = Jpeg(taken, dated: true);
        await StoreAsync("a", "photo", "IMG_0001.JPG", taken, bytes);
        Directory.CreateDirectory(OnDisk("Zoo"));
        await File.WriteAllBytesAsync(OnDisk("Zoo/Tiger.JPG"), bytes);
        await ScanAsync();
        var token = await ReviewAsync();
        Assert.NotNull((await ItemAsync("IMG_0001.JPG")).DuplicateOfMediaId);

        // taken out of the library on the NAS, no scan has seen it: the file of the phone is the last one
        File.Delete(OnDisk("Zoo/Tiger.JPG"));
        await StartAsync(token);
        await Worker.RunAsync(await SessionAsync(token), CancellationToken.None);
        Assert.Equal([$"{March}/IMG_0001.JPG"], Files());
        Assert.Equal(BackupState.Waiting, await DbAsync(db => db.BackupItems.Select(b => b.State).SingleAsync()));

        // the next sorting takes it
        await ScanAsync();
        await ImportAllAsync();
        Assert.Equal(["2025.03 Everyday/IMG_0001.JPG"], Files());
    }

    [DbFact]
    public async Task A_review_left_open_does_not_hide_that_a_file_is_gone()
    {
        var taken = new DateTime(2025, 3, 1, 10, 0, 0);
        var bytes = Jpeg(taken, dated: true);
        await StoreAsync("a", "photo", "IMG_0001.JPG", taken, bytes);
        await StoreAsync("b", "photo", "IMG_0002.JPG", taken.AddDays(1));
        await StoreAsync("c", "photo", "IMG_0003.JPG", taken.AddDays(2));
        await ScanAsync(); // marks the place of the backups
        await ReviewAsync(); // and nobody goes on with it
        File.Delete(OnDisk($"{March}/IMG_0001.JPG"));
        File.Delete(OnDisk($"{March}/IMG_0002.JPG"));

        // the phone sends one again: it is written, not only said to be there
        await StoreAsync("a", "photo", "IMG_0001.JPG", taken, bytes);
        Assert.Equal([$"{March}/IMG_0001.JPG", $"{March}/IMG_0003.JPG"], Files());

        // the other one is asked for after the next daily look
        _factory!.Services.GetRequiredService<LibraryScanner>().ForgetBackupChecks();
        await ScanAsync();
        Assert.Equal(["a", "c"], await DbAsync(db => db.BackupItems.OrderBy(b => b.Asset).Select(b => b.Asset).ToListAsync()));
    }

    [DbFact]
    public async Task A_photo_that_comes_under_the_name_of_one_gone_from_an_open_review_is_not_taken_for_it()
    {
        // a copy of a photo of the library, in a review that stays open; then somebody deletes the copy on the NAS
        var taken = new DateTime(2025, 3, 1, 10, 0, 0);
        var bytes = Jpeg(taken, dated: true);
        await StoreAsync("a", "photo", "IMG_0001.JPG", taken, bytes);
        await StoreAsync("b", "photo", "IMG_0002.JPG", taken.AddDays(1));
        Directory.CreateDirectory(OnDisk("Zoo"));
        await File.WriteAllBytesAsync(OnDisk("Zoo/Tiger.JPG"), bytes);
        await ScanAsync();
        var token = await ReviewAsync();
        File.Delete(OnDisk($"{March}/IMG_0001.JPG"));
        _factory!.Services.GetRequiredService<LibraryScanner>().ForgetBackupChecks();
        await ScanAsync();

        // another photo of that name and month, before the review goes on
        var other = Jpeg(taken.AddDays(9), dated: true);
        await StoreAsync("c", "photo", "IMG_0001.JPG", taken.AddDays(9), other);
        await StartAsync(token);
        await Worker.RunAsync(await SessionAsync(token), CancellationToken.None);
        var stored = await DbAsync(db => db.BackupItems.SingleAsync(b => b.Asset == "c"));
        Assert.Equal(BackupState.Waiting, stored.State);
        Assert.Equal(other, await File.ReadAllBytesAsync(OnDisk(stored.Path!)));
    }

    [DbFact]
    public async Task A_photo_that_comes_under_the_name_of_one_moved_away_by_hand_does_not_take_its_record()
    {
        // two photos of an album; somebody moves the favourite on the NAS, no scan has seen it
        var taken = new DateTime(2025, 3, 1, 10, 0, 0);
        const string album = "2025.03 Everyday";
        Directory.CreateDirectory(OnDisk(album));
        Directory.CreateDirectory(OnDisk("Zoo"));
        await File.WriteAllBytesAsync(OnDisk($"{album}/IMG_0001.JPG"), Jpeg(taken.AddDays(3), dated: true));
        await File.WriteAllBytesAsync(OnDisk($"{album}/IMG_0002.JPG"), Jpeg(taken.AddDays(4), dated: true));
        await ScanAsync();
        var favourite = await DbAsync(db => db.Media.Where(m => m.FileName == "IMG_0001.JPG").Select(m => m.Id).SingleAsync());
        File.Move(OnDisk($"{album}/IMG_0001.JPG"), OnDisk("Zoo/Tiger.JPG"));

        // the photo of a phone with the name it had goes into the album it was in
        var bytes = Jpeg(taken.AddDays(1), dated: true);
        await StoreAsync("a", "photo", "IMG_0001.JPG", taken.AddDays(1), bytes);
        var token = await ReviewAsync();
        await StartAsync(token);
        await Worker.RunAsync(await SessionAsync(token), CancellationToken.None);
        Assert.Contains(Directory.EnumerateFiles(OnDisk(album)), f => File.ReadAllBytes(f).AsSpan().SequenceEqual(bytes));
        await ScanAsync();
        Assert.Equal(favourite, await DbAsync(db => db.Media.Where(m => m.Path == "Zoo/Tiger.JPG").Select(m => m.Id).SingleAsync()));
        Assert.Equal(3, await DbAsync(db => db.Media.CountAsync()));
    }

    [DbFact]
    public async Task A_copy_waits_while_the_photo_of_the_library_cannot_be_looked_at()
    {
        var taken = new DateTime(2025, 3, 1, 10, 0, 0);
        var bytes = Jpeg(taken, dated: true);
        await StoreAsync("a", "photo", "IMG_0001.JPG", taken, bytes);
        Directory.CreateDirectory(OnDisk("Zoo"));
        await File.WriteAllBytesAsync(OnDisk("Zoo/Tiger.JPG"), bytes);
        await ScanAsync();
        var token = await ReviewAsync();
        await StartAsync(token);
        Connections.WrapForTests = inner => new Troubled(inner) { Look = path => path == "Zoo/Tiger.JPG" ? new StorageException(StorageError.Unreachable) : null };
        using (new Undo(Connections))
        {
            await Worker.RunAsync(await SessionAsync(token), CancellationToken.None);
        }

        Assert.True(File.Exists(OnDisk($"{March}/IMG_0001.JPG")));
        Assert.Equal(BackupState.Waiting, await DbAsync(db => db.BackupItems.Select(b => b.State).SingleAsync()));

        // it answers again: the copy goes beside the photo
        token = await ReviewAsync();
        await StartAsync(token);
        await Worker.RunAsync(await SessionAsync(token), CancellationToken.None);
        Assert.False(File.Exists(OnDisk($"{March}/IMG_0001.JPG")));
        Assert.Equal(BackupState.There, await DbAsync(db => db.BackupItems.Select(b => b.State).SingleAsync()));
    }

    [DbFact]
    public async Task A_photo_a_second_upload_sends_while_the_first_ends_is_not_trashed_with_their_folder()
    {
        // two uploads of a person on one day go into one folder
        var taken = new DateTime(2025, 3, 1, 10, 0, 0);
        var bytes = Jpeg(taken, dated: true);
        var options = LibraryOptions.From(new SystemSetting());
        var (first, web) = await DbAsync(async db =>
        {
            var token = await ImportService.CreateUploadAsync(db, Connections, _anna.Id, _storage.Id);
            Assert.Null(await ImportService.AddUploadAsync(db, _anna.Id, token, _root, "A.JPG", "A.JPG", new MemoryStream(bytes), bytes.Length, options, Utc(taken), Connections));
            var other = await ImportService.CreateUploadAsync(db, Connections, _anna.Id, _storage.Id);
            var folders = await db.ImportSessions.Where(s => s.Token == token || s.Token == other).Select(s => s.SourcePath!).Distinct().ToListAsync();
            Assert.True(await ImportService.StartAnalysisAsync(db, _anna.Id, token));
            return (token, Assert.Single(folders));
        });
        await Worker.RunAsync(await SessionAsync(first), CancellationToken.None);
        await StartAsync(first);

        // the first one's import looked at the folder it emptied, and the second one's first file comes
        void Comes(string folder)
        {
            if (folder == web)
            {
                File.WriteAllBytes(OnDisk($"{web}/B.JPG"), bytes);
            }
        }

        Connections.WrapForTests = inner => new Troubled(inner) { Remove = Comes, Move = (from, _) => { Comes(from); return null; } };
        using (new Undo(Connections))
        {
            await Worker.RunAsync(await SessionAsync(first), CancellationToken.None);
        }

        Assert.False(File.Exists(OnDisk($"{web}/A.JPG")));
        Assert.True(File.Exists(OnDisk($"{web}/B.JPG")));
    }

    [DbFact]
    public async Task A_file_the_storage_has_empty_is_no_backup()
    {
        var taken = new DateTime(2025, 3, 1, 10, 0, 0);
        var bytes = Jpeg(taken, dated: true);
        await StoreAsync("a", "photo", "IMG_0001.JPG", taken, bytes);
        await StoreAsync("b", "photo", "IMG_0002.JPG", taken.AddDays(1));
        await StoreAsync("c", "photo", "IMG_0003.JPG", taken.AddDays(2));
        await ScanAsync();

        // the power went before the disk had the bytes: the names are there, nothing in them
        await File.WriteAllBytesAsync(OnDisk($"{March}/IMG_0001.JPG"), []);
        await File.WriteAllBytesAsync(OnDisk($"{March}/IMG_0002.JPG"), []);
        var again = await StoreAsync("a", "photo", "IMG_0001.JPG", taken, bytes);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(OnDisk(again.Path!)));
        _factory!.Services.GetRequiredService<LibraryScanner>().ForgetBackupChecks();
        await ScanAsync();
        Assert.Equal(["a", "c"], await DbAsync(db => db.BackupItems.OrderBy(b => b.Asset).Select(b => b.Asset).ToListAsync()));
    }

    [DbFact]
    public async Task A_photo_the_library_had_until_another_took_its_place_is_written()
    {
        var taken = new DateTime(2025, 3, 1, 10, 0, 0);
        var bytes = Jpeg(taken, dated: true);
        Directory.CreateDirectory(OnDisk("Zoo"));
        await File.WriteAllBytesAsync(OnDisk("Zoo/Tiger.JPG"), bytes);
        await ScanAsync();

        // replaced on the NAS under its name, no scan has seen it
        await File.WriteAllBytesAsync(OnDisk("Zoo/Tiger.JPG"), [.. Jpeg(taken, dated: true), 1, 2, 3]);
        var stored = await StoreAsync("a", "photo", "IMG_0001.JPG", taken, bytes);
        Assert.Equal((BackupState.Waiting, $"{March}/IMG_0001.JPG"), (stored.State, stored.Path));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(OnDisk(stored.Path!)));
    }

    [DbFact]
    public async Task A_file_the_storage_takes_without_its_bytes_is_not_said_to_be_there()
    {
        var file = Path.Combine(_root, "sent");
        await File.WriteAllBytesAsync(file, Jpeg(new DateTime(2025, 3, 1, 10, 0, 0), dated: true));
        Connections.WrapForTests = inner => new Troubled(inner) { TakesNothing = true };
        using (new Undo(Connections))
        {
            Assert.False((await DbAsync(async db => await BackupService.StoreAsync(db, Connections, _anna.Id, await db.Devices.SingleAsync(d => d.Id == _device),
                new BackupUpload("a", "photo", "IMG_0001.JPG", new DateTimeOffset(Utc(new DateTime(2025, 3, 1, 10, 0, 0))), null), file))).Ok);
        }

        Assert.Empty(Files());
        Assert.Equal(0, await DbAsync(db => db.BackupItems.CountAsync()));
    }

    [DbFact]
    public async Task A_photo_that_went_back_without_an_answer_waits_with_its_video()
    {
        await LiveAsync("a", "IMG_0001", new DateTime(2025, 3, 1, 10, 0, 0));
        await UploadedAsync(TimeSpan.FromHours(2));
        Connections.WrapForTests = inner => new Troubled(inner)
        {
            Move = (from, _) => from.EndsWith(".MOV", StringComparison.Ordinal) ? new StorageException(StorageError.Locked) : null,
            Moved = (_, to) => to.StartsWith("Imports/", StringComparison.Ordinal) ? new StorageException(StorageError.Timeout) : null,
        };
        using (new Undo(Connections))
        {
            await PortionAsync(Now);
        }

        Assert.Equal([$"{March}/IMG_0001.JPG", $"{March}/IMG_0001.MOV"], Files());
        Assert.Equal(2, await DbAsync(db => db.BackupItems.CountAsync(b => b.State == BackupState.Waiting && b.SkippedDate == null)));
        var ended = (await DbAsync(db => db.ImportSessions.MaxAsync(s => s.FinishedDate)))!.Value;
        Assert.Equal(2, (await PortionAsync((ended > Now ? ended : Now).AddMinutes(61))).Count);
        Assert.Equal(["2025.03 Everyday/IMG_0001.JPG", "2025.03 Everyday/IMG_0001.MOV"], Files());
    }

    [DbFact]
    public async Task A_photo_handed_to_another_device_is_not_taken_for_one_its_import_moved()
    {
        // the iPad relies on a photo of the iPhone; it has another one of that name itself
        var taken = new DateTime(2025, 3, 5, 10, 0, 0);
        var bytes = Jpeg(taken, dated: true);
        var shared = await StoreAsync("x", "photo", "IMG_0001.JPG", taken, bytes);
        var phone = _device;
        _device = await DbAsync(async db =>
        {
            var pad = await BackupService.DeviceAsync(db, _anna.Id, "pad-1", null);
            Assert.True((await BackupService.ChangeAsync(db, Connections, _anna.Id, pad, new DeviceChange(Name: "iPad", SetLibrary: true, LibraryId: _storage.Id))).Ok);
            return pad.Id;
        });
        await StoreAsync("1", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 1, 10, 0, 0));
        await StoreAsync("2", "photo", "IMG_0002.JPG", new DateTime(2025, 3, 2, 10, 0, 0));
        var relied = await StoreAsync("x", "photo", "IMG_0001.JPG", taken, bytes);
        Assert.Equal((BackupState.There, shared.Path), (relied.State, relied.Path));

        // the import of the iPad has moved its first photo when the server stops; before it goes on, the photo of the iPhone is discarded
        var token = await ReviewAsync();
        await StartAsync(token);
        var id = await SessionAsync(token);
        var moves = 0;
        using (Wrap((_, _, _) => ++moves == 2 ? new OperationCanceledException() : null))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Worker.RunAsync(id, CancellationToken.None));
        }

        Assert.True((await DbAsync(async db => await BackupService.DiscardAsync(db, Connections, _anna.Id, await db.Devices.SingleAsync(d => d.Id == phone), [shared.Id]))).Ok);
        await Worker.RunAsync(id, CancellationToken.None);

        // it waits for the iPad, and its record says where
        var handed = await DbAsync(db => db.BackupItems.SingleAsync(b => b.DeviceId == _device && b.Asset == "x"));
        Assert.Equal(BackupState.Waiting, handed.State);
        Assert.Equal(["2025.03 Everyday/IMG_0001.JPG", "2025.03 Everyday/IMG_0002.JPG", handed.Path!], Files());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(OnDisk(handed.Path!)));
    }

    [DbFact]
    public Task A_file_that_comes_under_the_name_of_a_copy_not_made_yet_stays() => StoppedBeforeTheCopyAsync("another photo"u8.ToArray());

    [DbFact]
    public Task An_empty_file_under_the_name_of_a_copy_not_made_yet_is_not_the_photo() => StoppedBeforeTheCopyAsync([]);

    /// <summary>The server stops when it has decided where a copy goes and not made it yet; then a file of somebody else comes there under that name.</summary>
    private async Task StoppedBeforeTheCopyAsync(byte[] theirs)
    {
        var (into, other) = await OtherLibraryAsync();
        var taken = new DateTime(2025, 3, 1, 10, 0, 0);
        var bytes = Jpeg(taken, dated: true);
        await StoreAsync("a", "photo", "IMG_0001.JPG", taken, bytes);
        var token = await ReviewAsync();
        Connections.WrapForTests = inner => new Troubled(inner) { Write = _ => new OperationCanceledException() };
        using (new Undo(Connections))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(token, new { target = new { library = into.ToString(CultureInfo.InvariantCulture) }, start = true }));
        }

        var planned = Path.Combine(other, "2025.03 Everyday", "IMG_0001.JPG");
        await File.WriteAllBytesAsync(planned, theirs);
        await Worker.RunAsync(await SessionAsync(token), CancellationToken.None);
        Assert.Contains(new[] { Photos, other }.SelectMany(r => Directory.EnumerateFiles(r, "*", SearchOption.AllDirectories)), f => File.ReadAllBytes(f).AsSpan().SequenceEqual(bytes));
        Assert.Equal(theirs, await File.ReadAllBytesAsync(planned));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(other, "2025.03 Everyday", "IMG_0001 (2).JPG")));
        Assert.Empty(Files());
        Assert.Equal("2025.03 Everyday/IMG_0001 (2).JPG", await DbAsync(db => db.BackupItems.Where(b => b.State == BackupState.Imported).Select(b => b.Path).SingleAsync()));
    }

    /// <summary>A second library the person may change, and its folder.</summary>
    private async Task<(long Id, string Folder)> OtherLibraryAsync()
    {
        var folder = Path.Combine(_root, "other");
        Directory.CreateDirectory(folder);
        return (await DbAsync(async db =>
        {
            var storage = new Storage { Name = "Andere", Kind = StorageKind.Local, RootPath = folder, ForEveryone = false, IsLibrary = true };
            db.Storages.Add(storage);
            await db.SaveChangesAsync();
            db.StorageAccess.Add(new StorageAccessEntry { StorageId = storage.Id, UserId = _anna.Id, Role = AccessRole.Editor });
            await db.SaveChangesAsync();
            return storage.Id;
        }), folder);
    }

    [DbFact]
    public async Task A_photo_is_not_deleted_for_good_when_the_storage_does_not_say_its_copy_is_whole()
    {
        // a server that names no sizes took the copy without its bytes
        var (into, _) = await OtherLibraryAsync();
        var taken = new DateTime(2025, 3, 1, 10, 0, 0);
        var bytes = Jpeg(taken, dated: true);
        await StoreAsync("a", "photo", "IMG_0001.JPG", taken, bytes);
        var token = await ReviewAsync();
        Connections.WrapForTests = inner => new Troubled(inner) { As = StorageKind.WebDav, TakesNothing = true };
        using (new Undo(Connections))
        {
            await RunAsync(token, new { target = new { library = into.ToString(CultureInfo.InvariantCulture) }, start = true });
        }

        Assert.Contains(Directory.EnumerateFiles(Photos, "*", SearchOption.AllDirectories), f => File.ReadAllBytes(f).AsSpan().SequenceEqual(bytes));
    }

    [DbFact]
    public async Task A_photo_with_a_long_name_is_still_a_photo_in_its_album()
    {
        var name = new string('x', 130) + ".JPG";
        await StoreAsync("a", "photo", name, new DateTime(2025, 3, 1, 10, 0, 0));
        await ImportAllAsync();
        Assert.Equal(["2025.03 Everyday/" + name], Files());
    }

    /// <summary>A storage in trouble: what it answers instead of doing its work (<see cref="Moved"/>: after it).</summary>
    private sealed class Troubled(IStorageProvider inner) : IStorageProvider
    {
        public Func<StorageException?> Check { get; init; } = () => null;

        public Func<string, StorageException?> Look { get; init; } = _ => null;

        public Func<string, StorageException?> Read { get; init; } = _ => null;

        public Func<string, string, StorageException?> Move { get; init; } = (_, _) => null;

        public Func<string, string, StorageException?> Moved { get; init; } = (_, _) => null;

        /// <summary>What happens just before an empty folder goes.</summary>
        public Action<string> Remove { get; init; } = _ => { };

        /// <summary>A file written breaks off after so many bytes (0: never).</summary>
        public int BreakOff { get; init; }

        public Func<string, Exception?> Write { get; init; } = _ => null;

        /// <summary>A file written is there afterwards with nothing in it, and no error says so (a full disk behind a mount).</summary>
        public bool TakesNothing { get; init; }

        public StorageKind? As { get; init; }

        public StorageKind Kind => As ?? inner.Kind;

        public bool HasPermissions => inner.HasPermissions;

        public Task CheckAsync(CancellationToken ct) => Check() is { } error ? throw error : inner.CheckAsync(ct);

        public Task<IReadOnlyList<StorageEntry>> ListAsync(string path, CancellationToken ct) => Check() is { } error ? throw error : inner.ListAsync(path, ct);

        public Task<StorageEntry?> GetAsync(string path, CancellationToken ct) => (Check() ?? Look(path)) is { } error ? throw error : inner.GetAsync(path, ct);

        public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken ct) => (Check() ?? Read(path)) is { } error ? throw error : inner.OpenReadAsync(path, offset, ct);

        public async Task WriteAsync(string path, Stream content, long? length, bool overwrite, CancellationToken ct)
        {
            if (Write(path) is { } stopped)
            {
                throw stopped;
            }

            if (BreakOff == 0)
            {
                await inner.WriteAsync(path, TakesNothing ? Stream.Null : content, TakesNothing ? 0 : length, overwrite, ct);
                return;
            }

            var part = new byte[BreakOff];
            await content.ReadExactlyAsync(part, ct);
            await inner.WriteAsync(path, new MemoryStream(part), part.Length, overwrite, ct);
            throw new StorageException(StorageError.Remote);
        }

        public Task CreateFolderAsync(string path, CancellationToken ct) => inner.CreateFolderAsync(path, ct);

        public async Task MoveAsync(string from, string to, bool overwrite, CancellationToken ct)
        {
            if (Move(from, to) is { } error)
            {
                throw error;
            }

            await inner.MoveAsync(from, to, overwrite, ct);
            if (Moved(from, to) is { } late)
            {
                throw late;
            }
        }

        public Task DeleteAsync(string path, CancellationToken ct) => inner.DeleteAsync(path, ct);

        public Task<bool> RemoveEmptyFolderAsync(string path, CancellationToken ct)
        {
            Remove(path);
            return inner.RemoveEmptyFolderAsync(path, ct);
        }

        public Task<StorageSpace?> SpaceAsync(CancellationToken ct) => inner.SpaceAsync(ct);
    }
}
