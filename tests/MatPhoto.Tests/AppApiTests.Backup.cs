using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MatPhoto.Data;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatPhoto.Tests;

/// <summary>No photo of a backup is lost or called backed up when it is not: "I have it" only for a file that is there, whole files, a full disk, two devices.</summary>
public sealed partial class AppApiTests
{
    /// <summary>A storage a test steers: what happens before a write and a move, after a move, its space; not there at all.</summary>
    private sealed class Steered(IStorageProvider inner) : IStorageProvider
    {
        public Func<string, Stream, Task>? Writing { get; init; }

        public Func<string, Task>? Moving { get; init; }

        public Func<string, string, Task>? Moved { get; init; }

        public Func<StorageSpace?>? Room { get; init; }

        public bool Down { get; init; }

        public StorageKind Kind => inner.Kind;

        public bool HasPermissions => inner.HasPermissions;

        private IStorageProvider Inner => Down ? throw new StorageException(StorageError.Unreachable) : inner;

        public Task CheckAsync(CancellationToken ct) => Inner.CheckAsync(ct);

        public Task<IReadOnlyList<StorageEntry>> ListAsync(string path, CancellationToken ct) => Inner.ListAsync(path, ct);

        public Task<StorageEntry?> GetAsync(string path, CancellationToken ct) => Inner.GetAsync(path, ct);

        public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken ct) => Inner.OpenReadAsync(path, offset, ct);

        public async Task WriteAsync(string path, Stream content, long? length, bool overwrite, CancellationToken ct)
        {
            if (Writing is not null)
            {
                await Writing(path, content);
            }

            await Inner.WriteAsync(path, content, length, overwrite, ct);
        }

        public Task CreateFolderAsync(string path, CancellationToken ct) => Inner.CreateFolderAsync(path, ct);

        public async Task MoveAsync(string from, string to, bool overwrite, CancellationToken ct)
        {
            if (Moving is not null)
            {
                await Moving(from);
            }

            await Inner.MoveAsync(from, to, overwrite, ct);
            if (Moved is not null)
            {
                await Moved(from, to);
            }
        }

        public Task DeleteAsync(string path, CancellationToken ct) => Inner.DeleteAsync(path, ct);

        public Task<bool> RemoveEmptyFolderAsync(string path, CancellationToken ct) => Inner.RemoveEmptyFolderAsync(path, ct);

        public Task<StorageSpace?> SpaceAsync(CancellationToken ct) => Room?.Invoke() is { } room ? Task.FromResult<StorageSpace?>(room) : Inner.SpaceAsync(ct);
    }

    private const string PhoneMonth = "Imports/Backup Anna iPhone/2026/2026.12";

    private static readonly DateTime December = new(2026, 12, 1, 9, 0, 0);

    private readonly Dictionary<string, byte[]> _shots = [];

    /// <summary>The bytes of a photo of a phone: the same for the same colours (a picture drawn anew is another file).</summary>
    private byte[] Shot(string colours, DateTime taken) => _shots.TryGetValue(colours, out var bytes) ? bytes : _shots[colours] = Jpeg(colours, taken.AddHours(1));

    /// <summary>Backs up a photo of a phone taken at <paramref name="taken"/> (UTC), the same bytes for the same colours.</summary>
    private async Task<BackupItemDto> PhoneAsync(HttpClient api, string asset, string colours, DateTime taken, string fileName)
        => await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files",
            BackupFile(asset, "photo", Shot(colours, taken), fileName, taken.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture))));

    /// <summary>A second device of Anna that backs up into the library (a new iPhone).</summary>
    private async Task<HttpClient> SecondDeviceAsync()
    {
        var api = Device(await SignInAsync(_anna), "anna-new");
        await ReadAsync<DeviceDto>(await api.PutAsync("backup/device", JsonBody($$"""{"name":"iPhone neu","app":"matmobile","library":"{{Library}}"}""")));
        return api;
    }

    private static async Task<KnownDto> KnownAsync(HttpClient api, string asset, string? hash = null)
        => Assert.Single(await ReadAsync<List<KnownDto>>(await api.PostAsJsonAsync("backup/known", new { items = new[] { new { asset, resource = "photo", hash } } }, Json)));

    private static async Task<BackupCountsDto> CountsAsync(HttpClient api) => (await ReadAsync<DeviceDto>(await api.GetAsync("backup/device"))).Counts;

    private string OnDisk(string? path) => Path.Combine(Photos, path!.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Another library on this disk, with a role for Anna.</summary>
    private async Task<(long Id, string Root)> LibraryAsync(string name, AccessRole role)
    {
        var root = Path.Combine(_root, name);
        Directory.CreateDirectory(root);
        var id = await WithDbAsync(async db =>
        {
            var storage = new Storage { Name = name, Kind = StorageKind.Local, RootPath = root, ForEveryone = false, IsLibrary = true };
            db.Storages.Add(storage);
            await db.SaveChangesAsync();
            db.StorageAccess.Add(new StorageAccessEntry { StorageId = storage.Id, UserId = _anna.Id, Role = role });
            await db.SaveChangesAsync();
            return storage.Id;
        });
        return (id, root);
    }

    private async Task ScanAsync(long storageId)
        => Assert.Equal("done", (await _factory!.Services.GetRequiredService<LibraryScanner>().ScanAsync(storageId, CancellationToken.None)).Phase);

    // ---- "I have it" only for a file that is there -------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_photo_sent_again_whose_file_is_gone_is_written_again_and_a_twin_that_is_gone_does_not_count()
    {
        using var api = await DeviceOfAnnaAsync();
        var item = await PhoneAsync(api, "asset-1", "#e04040-#4040e0", December, "IMG_0001.JPG");
        File.Delete(OnDisk(item.Path));

        // another device has the same photo: the waiting file it would rely on is not there
        using var second = await SecondDeviceAsync();
        var bytes = Shot("#e04040-#4040e0", December);
        var own = await ReadAsync<BackupItemDto>(await second.PostAsync("backup/files", BackupFile("new-1", "photo", bytes, "IMG_0001.JPG", "2026-12-01T09:00:00Z")));
        Assert.Equal(("waiting", "Imports/Backup Anna iPhone neu/2026/2026.12/IMG_0001.JPG"), (own.State, own.Path));

        // the first one sends it again: the twin of the second device is there now, and its record says so
        var again = await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-1", "photo", bytes, "IMG_0001.JPG", "2026-12-01T09:00:00Z")));
        Assert.Equal((item.Id, "there", own.Path), (again.Id, again.State, again.Path));

        // that one gone too: written into its own folder, the same record
        File.Delete(OnDisk(own.Path));
        again = await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-1", "photo", bytes, "IMG_0001.JPG", "2026-12-01T09:00:00Z")));
        Assert.Equal((item.Id, "waiting", $"{PhoneMonth}/IMG_0001.JPG"), (again.Id, again.State, again.Path));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(OnDisk(again.Path)));

        // a storage that does not answer proves nothing: the record stands
        using (Wrap(inner => new Steered(inner) { Down = true }))
        {
            again = await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-1", "photo", bytes, "IMG_0001.JPG")));
            Assert.Equal((item.Id, "waiting"), (again.Id, again.State));
        }
    }

    [DbFact]
    public async Task The_scan_lets_go_of_waiting_files_that_are_gone_so_the_device_sends_them_again()
    {
        using var api = await DeviceOfAnnaAsync();
        await PhoneAsync(api, "asset-1", "#e04040-#4040e0", December, "IMG_0001.JPG");
        var gone = await PhoneAsync(api, "asset-2", "#40e040-#e0e040", December.AddHours(1), "IMG_0002.JPG");
        var sorted = await PhoneAsync(api, "asset-3", "#4040e0-#e04040", December.AddHours(2), "IMG_0003.JPG");
        Assert.Equal(new BackupCountsDto(3, 3, 0), await CountsAsync(api));

        // one tidied away on the NAS, one put into an album by hand
        File.Delete(OnDisk(gone.Path));
        File.Move(OnDisk(sorted.Path), Path.Combine(Photos, Harz, "IMG_0003.JPG"));
        _factory!.Services.GetRequiredService<LibraryScanner>().ForgetBackupChecks(); // the first scan looked already
        await ScanAsync();
        Assert.Equal(new BackupCountsDto(2, 1, 1), await CountsAsync(api));
        Assert.Equal(["waiting", "unknown", "imported"],
            new[] { await KnownAsync(api, "asset-1"), await KnownAsync(api, "asset-2"), await KnownAsync(api, "asset-3") }.Select(k => k.State));
        Assert.Equal((await PhotoIdsAsync())["IMG_0003.JPG"].ToString(), (await KnownAsync(api, "asset-3")).MediaId);

        // sent again, it waits again
        Assert.Equal("waiting", (await PhoneAsync(api, "asset-2", "#40e040-#e0e040", December.AddHours(1), "IMG_0002.JPG")).State);
    }

    [DbFact]
    public async Task A_share_not_mounted_that_looks_empty_proves_nothing()
    {
        using var api = await DeviceOfAnnaAsync();
        await PhoneAsync(api, "asset-1", "#e04040-#4040e0", December, "IMG_0001.JPG");
        await PhoneAsync(api, "asset-2", "#40e040-#e0e040", December.AddHours(1), "IMG_0002.JPG");

        // the mount is gone, its folder is there and empty; a photo that comes meanwhile lands in it
        var away = Path.Combine(_root, "away");
        Directory.Move(Photos, away);
        Directory.CreateDirectory(Photos);
        await PhoneAsync(api, "asset-3", "#4040e0-#e04040", December.AddHours(2), "IMG_0003.JPG");
        var scanner = _factory!.Services.GetRequiredService<LibraryScanner>();
        scanner.ForgetBackupChecks();
        await ScanAsync();
        Assert.Equal(new BackupCountsDto(3, 3, 0), await CountsAsync(api));
        Assert.Equal("waiting", (await KnownAsync(api, "asset-1")).State);

        // mounted again, every file is there but the one that went into the empty folder: that one is asked for again
        Directory.Delete(Photos, recursive: true);
        Directory.Move(away, Photos);
        scanner.ForgetBackupChecks();
        await ScanAsync();
        Assert.Equal(["waiting", "waiting", "unknown"],
            new[] { await KnownAsync(api, "asset-1"), await KnownAsync(api, "asset-2"), await KnownAsync(api, "asset-3") }.Select(k => k.State));
    }

    [DbFact]
    public async Task A_share_that_goes_away_after_the_scan_listed_it_proves_nothing_either()
    {
        using var api = await DeviceOfAnnaAsync();
        await PhoneAsync(api, "asset-1", "#e04040-#4040e0", December, "IMG_0001.JPG");

        // the records of the library are older than the backup, but none of its files is there: they prove nothing
        var away = Path.Combine(_root, "away");
        Directory.Move(Photos, away);
        Directory.CreateDirectory(Photos);
        var connections = _factory!.Services.GetRequiredService<StorageConnections>();
        Task<int> CheckAsync() => WithDbAsync(async db => await BackupService.CheckAsync(db, connections, await db.Storages.AsNoTracking().SingleAsync(s => s.Id == _storage.Id)));
        Assert.Equal(0, await CheckAsync());
        Assert.Equal("waiting", (await KnownAsync(api, "asset-1")).State);
        Assert.Empty(Directory.GetFileSystemEntries(Photos)); // and the empty folder is not marked as the library

        // mounted again and the file gone: a photo that is there proves it
        Directory.Delete(Photos, recursive: true);
        Directory.Move(away, Photos);
        File.Delete(OnDisk($"{PhoneMonth}/IMG_0001.JPG"));
        Assert.Equal(1, await CheckAsync());
        Assert.Equal("unknown", (await KnownAsync(api, "asset-1")).State);
    }

    [DbFact]
    public async Task A_sorted_photo_counts_while_the_library_or_its_trash_has_it()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        using var api = await DeviceOfAnnaAsync();
        await PhoneAsync(api, "asset-1", "#e04040-#4040e0", December, "IMG_0001.JPG");
        await PhoneAsync(api, "asset-2", "#40e040-#e0e040", December.AddHours(1), "IMG_0002.JPG");
        await PhoneAsync(api, "asset-3", "#4040e0-#e04040", December.AddHours(2), "IMG_0003.JPG");
        await SortIntoAsync(api, worker, null);
        await WithDbAsync(db => db.Media.CountAsync());

        // moved on in the library, into the trash on purpose, and one deleted on the NAS
        await _factory.Services.GetRequiredService<LibraryScanner>().ScanAsync(_storage.Id, CancellationToken.None);
        var photos = await PhotoIdsAsync();
        await ReadAsync<List<MediaDto>>(await api.PostAsJsonAsync($"libraries/{Library}/media/move", new { ids = new[] { photos["IMG_0001.JPG"].ToString() }, albumPath = Harz }, Json));
        Assert.Equal(HttpStatusCode.OK, (await api.PostAsJsonAsync($"libraries/{Library}/media/trash", new { ids = new[] { photos["IMG_0002.JPG"].ToString() } }, Json)).StatusCode);
        var third = await WithDbAsync(db => db.Media.Where(m => m.FileName == "IMG_0003.JPG").Select(m => m.Path).SingleAsync());
        File.Delete(OnDisk(third));

        // the first scan of a day looks at the backups; this is the one of the next day
        _factory.Services.GetRequiredService<LibraryScanner>().ForgetBackupChecks();
        await ScanAsync();
        Assert.Equal(["imported", "imported", "unknown"],
            new[] { await KnownAsync(api, "asset-1"), await KnownAsync(api, "asset-2"), await KnownAsync(api, "asset-3") }.Select(k => k.State));

        // the trash emptied: gone on purpose, never asked for again
        Assert.Equal(HttpStatusCode.OK, (await api.PostAsync($"libraries/{Library}/trash/empty", null)).StatusCode);
        _factory.Services.GetRequiredService<LibraryScanner>().ForgetBackupChecks();
        await ScanAsync();
        Assert.Equal("there", (await KnownAsync(api, "asset-2")).State);
        Assert.Equal("discarded", (await PhoneAsync(api, "asset-2", "#40e040-#e0e040", December.AddHours(1), "IMG_0002.JPG")).State);

        // a trash emptied before MatPhoto kept that: the log says a person trashed it, so it is not asked for again either
        await WithDbAsync(db => db.BackupItems.Where(b => b.State == BackupState.Discarded).ExecuteUpdateAsync(u => u.SetProperty(b => b.State, BackupState.Imported)));
        _factory.Services.GetRequiredService<LibraryScanner>().ForgetBackupChecks();
        await ScanAsync();
        Assert.Equal("imported", (await KnownAsync(api, "asset-2")).State);
    }

    /// <summary>Sorts everything that waits, into an album or as suggested, and runs the import to its end.</summary>
    private async Task<string> SortIntoAsync(HttpClient api, ImportWorker worker, long? album)
    {
        var token = (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null))).Token;
        var session = await SessionIdAsync(token);
        await worker.RunAsync(session, CancellationToken.None);
        var review = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        await ReadAsync<ImportDto>(await api.PostAsJsonAsync($"import/{token}/decide", new
        {
            target = new { library = Library, folder = "" },
            groups = review.Groups.Select(g => new { id = g.Id, include = true, existingAlbum = album?.ToString(System.Globalization.CultureInfo.InvariantCulture) }).ToArray(),
            start = true,
        }, Json));
        await worker.RunAsync(session, CancellationToken.None);
        return token;
    }

    // ---- libraries that count --------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_photo_of_a_library_the_person_may_only_see_is_no_backup_of_theirs()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        var (other, root) = await LibraryAsync("Fremd", AccessRole.Viewer);
        var bytes = Shot("#e04040-#4040e0", December);
        Directory.CreateDirectory(Path.Combine(root, "Album"));
        await File.WriteAllBytesAsync(Path.Combine(root, "Album", "ORIGINAL.JPG"), bytes);
        await ScanAsync(other);

        using var api = await DeviceOfAnnaAsync();
        Assert.Equal("unknown", (await KnownAsync(api, "asset-1", Hash(bytes))).State);
        var item = await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-1", "photo", bytes, "IMG_0001.JPG", "2026-12-01T09:00:00Z")));
        Assert.Equal(("waiting", Library), (item.State, item.Library));

        // sorted, it is no duplicate of that library either: it goes into the album, never into the trash
        var token = await SortIntoAsync(api, worker, null);
        var done = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        Assert.Equal((1, 0), (done.Imported, done.Skipped));
        Assert.Equal(1, await WithDbAsync(db => db.BackupItems.CountAsync(b => b.State == BackupState.Imported && b.StorageId == _storage.Id)));

        // an "I have it" of before that rests on such a library counts no more
        await WithDbAsync(db => db.BackupItems.ExecuteUpdateAsync(u => u.SetProperty(b => b.State, BackupState.There).SetProperty(b => b.StorageId, other).SetProperty(b => b.Path, (string?)null)));
        Assert.Equal(0, (await CountsAsync(api)).BackedUp);
    }

    [DbFact]
    public async Task A_library_that_was_removed_has_no_backup_any_more()
    {
        var (other, _) = await LibraryAsync("Alt", AccessRole.Editor);
        using var api = await DeviceOfAnnaAsync();
        await ReadAsync<DeviceDto>(await api.PatchAsync("backup/device", JsonBody($$"""{"library":"{{other}}"}""")));
        await PhoneAsync(api, "asset-1", "#e04040-#4040e0", December, "IMG_0001.JPG");
        Assert.Equal(1, (await CountsAsync(api)).BackedUp);

        await WithDbAsync(db => db.Users.Where(u => u.Id == _carl.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Role, UserRole.Admin)));
        var connections = _factory!.Services.GetRequiredService<StorageConnections>();
        Assert.True(await WithDbAsync(db => StorageAdmin.DeleteAsync(db, connections, _carl.Id, other)));
        await ReadAsync<DeviceDto>(await api.PatchAsync("backup/device", JsonBody($$"""{"library":"{{Library}}"}""")));
        Assert.Equal(0, (await CountsAsync(api)).BackedUp);
        Assert.Equal("unknown", (await KnownAsync(api, "asset-1")).State);
        var sent = await PhoneAsync(api, "asset-1", "#e04040-#4040e0", December, "IMG_0001.JPG");
        Assert.Equal(("waiting", Library), (sent.State, sent.Library));
        Assert.True(File.Exists(OnDisk(sent.Path)));
    }

    // ---- two devices ---------------------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Removing_a_device_or_discarding_gives_the_only_copy_to_the_device_that_relies_on_it()
    {
        using var old = await DeviceOfAnnaAsync();
        var video = new byte[4096];
        new Random(3).NextBytes(video);
        var one = await PhoneAsync(old, "asset-1", "#e04040-#4040e0", December, "IMG_0001.JPG");
        await ReadAsync<BackupItemDto>(await old.PostAsync("backup/files", BackupFile("asset-1", "pairedVideo", video, "IMG_0001.MOV", "2026-12-01T09:00:00Z")));
        var two = await PhoneAsync(old, "asset-2", "#40e040-#e0e040", December.AddHours(1), "IMG_0002.JPG");
        var alone = await PhoneAsync(old, "asset-3", "#4040e0-#e04040", December.AddHours(2), "IMG_0003.JPG");

        // the new iPhone: everything is there already
        using var fresh = await SecondDeviceAsync();
        Assert.Equal("there", (await PhoneAsync(fresh, "new-1", "#e04040-#4040e0", December, "IMG_0001.JPG")).State);
        Assert.Equal("there", (await ReadAsync<BackupItemDto>(await fresh.PostAsync("backup/files", BackupFile("new-1", "pairedVideo", video, "IMG_0001.MOV", "2026-12-01T09:00:00Z")))).State);
        Assert.Equal("there", (await PhoneAsync(fresh, "new-2", "#40e040-#e0e040", December.AddHours(1), "IMG_0002.JPG")).State);

        // discarded at the old one: the new one keeps it, waiting in its own folder
        Assert.Equal(HttpStatusCode.OK, (await old.PostAsJsonAsync("backup/discard", new { items = new[] { two.Id } }, Json)).StatusCode);
        var page = await ReadAsync<BackupPageDto>(await fresh.GetAsync("backup/waiting"));
        Assert.Equal("Imports/Backup Anna iPhone neu/2026/2026.12/IMG_0002.JPG", Assert.Single(page.Items).Path);
        Assert.True(File.Exists(OnDisk(page.Items[0].Path)));
        Assert.Equal("there", (await KnownAsync(old, "asset-2")).State);

        // the old one removed, its folder into the trash: what the new one relies on stays, the rest goes
        var connections = _factory!.Services.GetRequiredService<StorageConnections>();
        var id = long.Parse((await ReadAsync<DeviceDto>(await old.GetAsync("backup/device"))).Id, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True((await WithDbAsync(db => BackupService.RemoveAsync(db, connections, _anna.Id, id, DeviceFolderChoice.Trash))).Ok);
        page = await ReadAsync<BackupPageDto>(await fresh.GetAsync("backup/waiting"));
        Assert.Equal(["IMG_0001.JPG", "IMG_0001.MOV", "IMG_0002.JPG"], page.Items.Select(i => Path.GetFileName(i.Path)).Order(StringComparer.Ordinal));
        Assert.All(page.Items, i => Assert.True(File.Exists(OnDisk(i.Path))));
        Assert.Equal(new BackupCountsDto(3, 3, 0), await CountsAsync(fresh));
        Assert.False(File.Exists(OnDisk(one.Path)));
        Assert.False(File.Exists(OnDisk(alone.Path)));
        Assert.Single(Directory.GetFiles(Path.Combine(Photos, MediaFormats.TrashFolder), "IMG_0003.JPG", SearchOption.AllDirectories));
    }

    [DbFact]
    public async Task A_photo_two_devices_have_that_is_trashed_in_the_library_is_asked_of_neither_again()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        var scanner = _factory.Services.GetRequiredService<LibraryScanner>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        using var old = await DeviceOfAnnaAsync();
        await PhoneAsync(old, "asset-1", "#e04040-#4040e0", December, "IMG_0001.JPG");
        using var fresh = await SecondDeviceAsync();
        Assert.Equal("there", (await PhoneAsync(fresh, "new-1", "#e04040-#4040e0", December, "IMG_0001.JPG")).State);
        await SortIntoAsync(old, worker, null);
        await ScanAsync();

        var photo = (await PhotoIdsAsync())["IMG_0001.JPG"].ToString();
        Assert.Equal(HttpStatusCode.OK, (await old.PostAsJsonAsync($"libraries/{Library}/media/trash", new { ids = new[] { photo } }, Json)).StatusCode);
        scanner.ForgetBackupChecks();
        await ScanAsync();
        Assert.Equal(["imported", "there"], new[] { await KnownAsync(old, "asset-1"), await KnownAsync(fresh, "new-1") }.Select(k => k.State));

        // the trash emptied: gone on purpose for both
        Assert.Equal(HttpStatusCode.OK, (await old.PostAsync($"libraries/{Library}/trash/empty", null)).StatusCode);
        Assert.Equal(2, await WithDbAsync(db => db.BackupItems.CountAsync(b => b.State == BackupState.Discarded)));
        Assert.Equal(["there", "there"], new[] { await KnownAsync(old, "asset-1"), await KnownAsync(fresh, "new-1") }.Select(k => k.State));
    }

    /// <summary>A device that sent nothing, because MatPhoto said "I have it" from another device's file, relies on that file as well.</summary>
    [DbFact]
    public async Task A_device_told_that_a_file_is_there_keeps_it_when_the_other_device_is_removed()
    {
        using var old = await DeviceOfAnnaAsync();
        await PhoneAsync(old, "asset-1", "#e04040-#4040e0", December, "IMG_0001.JPG");
        await PhoneAsync(old, "asset-2", "#40e040-#e0e040", December.AddHours(1), "IMG_0002.JPG");
        using var fresh = await SecondDeviceAsync();
        Assert.Equal("waiting", (await KnownAsync(fresh, "asset-1")).State); // by the id: a second app on this phone
        Assert.Equal("waiting", (await KnownAsync(fresh, "new-2", Hash(Shot("#40e040-#e0e040", December.AddHours(1))))).State); // by the content: a new phone

        var connections = _factory!.Services.GetRequiredService<StorageConnections>();
        var id = long.Parse((await ReadAsync<DeviceDto>(await old.GetAsync("backup/device"))).Id, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True((await WithDbAsync(db => BackupService.RemoveAsync(db, connections, _anna.Id, id, DeviceFolderChoice.Trash))).Ok);
        var page = await ReadAsync<BackupPageDto>(await fresh.GetAsync("backup/waiting"));
        Assert.Equal(["IMG_0001.JPG", "IMG_0002.JPG"], page.Items.Select(i => Path.GetFileName(i.Path)).Order(StringComparer.Ordinal));
        Assert.All(page.Items, i => Assert.True(File.Exists(OnDisk(i.Path))));
        Assert.Equal(new BackupCountsDto(2, 2, 0), await CountsAsync(fresh));
    }

    [DbFact]
    public async Task A_device_with_the_same_photo_twice_leaves_one_to_the_device_that_relies_on_it()
    {
        using var old = await DeviceOfAnnaAsync();
        var one = await PhoneAsync(old, "asset-1", "#e04040-#4040e0", December, "IMG_0001.JPG");
        var two = await PhoneAsync(old, "asset-2", "#e04040-#4040e0", December, "IMG_0002.JPG");
        using var fresh = await SecondDeviceAsync();
        Assert.Equal("there", (await PhoneAsync(fresh, "new-1", "#e04040-#4040e0", December, "IMG_0001.JPG")).State);

        // both sent at one moment: both were written
        var twin = $"{PhoneMonth}/IMG_0002.JPG";
        File.Copy(OnDisk(one.Path), OnDisk(twin));
        await WithDbAsync(db => db.BackupItems.Where(b => b.Asset == "asset-2").ExecuteUpdateAsync(u => u.SetProperty(b => b.State, BackupState.Waiting).SetProperty(b => b.Path, twin)));

        var connections = _factory!.Services.GetRequiredService<StorageConnections>();
        var id = long.Parse((await ReadAsync<DeviceDto>(await old.GetAsync("backup/device"))).Id, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True((await WithDbAsync(db => BackupService.RemoveAsync(db, connections, _anna.Id, id, DeviceFolderChoice.Trash))).Ok);
        Assert.True(File.Exists(OnDisk(Assert.Single((await ReadAsync<BackupPageDto>(await fresh.GetAsync("backup/waiting"))).Items).Path)));
    }

    // ---- whole files, a full disk ----------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_failed_copy_leaves_nothing_behind_and_one_that_began_is_finished_without_the_app()
    {
        using var api = await DeviceOfAnnaAsync();
        var folder = Path.Combine(Photos, "Imports", "Backup Anna iPhone");
        var bytes = Shot("#e04040-#4040e0", December);

        // half of it written, then the storage fails
        using (Wrap(inner => new Steered(inner)
        {
            Writing = async (path, _) =>
            {
                await File.WriteAllBytesAsync(OnDisk(path), bytes[..100]);
                throw new StorageException(StorageError.Remote);
            },
        }))
        {
            await ErrorAsync(await api.PostAsync("backup/files", BackupFile("asset-1", "photo", bytes, "IMG_0001.JPG", "2026-12-01T09:00:00Z")), HttpStatusCode.InternalServerError);
        }

        Assert.Empty(Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories) : []);

        // the app goes away while the server copies: the file has its hidden name until it is whole, then it is recorded, and the retry finds it
        using var leaving = new CancellationTokenSource();
        var during = new List<string>();
        using (Wrap(inner => new Steered(inner)
        {
            Writing = async (path, _) =>
            {
                during.Add(Path.GetFileName(path));
                await leaving.CancelAsync();
                await Task.Delay(300);
            },
        }))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => api.PostAsync("backup/files", BackupFile("asset-1", "photo", bytes, "IMG_0001.JPG", "2026-12-01T09:00:00Z"), leaving.Token));
            for (var i = 0; i < 100 && !await WithDbAsync(db => db.BackupItems.AnyAsync()); i++)
            {
                await Task.Delay(100);
            }
        }

        Assert.StartsWith(".", Assert.Single(during));
        var again = await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-1", "photo", bytes, "IMG_0001.JPG", "2026-12-01T09:00:00Z")));
        Assert.Equal(("waiting", $"{PhoneMonth}/IMG_0001.JPG"), (again.State, again.Path));
        Assert.Equal(["IMG_0001.JPG"], Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(OnDisk(again.Path)));

        // an upload into an album the same way: a failure leaves no half file in the album
        using (Wrap(inner => new Steered(inner)
        {
            Writing = async (path, _) =>
            {
                await File.WriteAllBytesAsync(OnDisk(path), bytes[..100]);
                throw new StorageException(StorageError.Remote);
            },
        }))
        {
            using var upload = new MultipartFormDataContent { { new StringContent(Harz), "albumPath" }, { new ByteArrayContent(bytes), "file", "NEU.JPG" } };
            await ErrorAsync(await api.PostAsync($"libraries/{Library}/media", upload), HttpStatusCode.InternalServerError);
        }

        Assert.Equal(["P1050101.JPG"], Directory.GetFiles(Path.Combine(Photos, Harz)).Select(Path.GetFileName));
    }

    [DbFact]
    public async Task What_a_stopped_server_left_of_a_copy_goes_after_a_day_and_never_a_copy_that_runs()
    {
        var album = Path.Combine(Photos, Harz);
        string? name = null;
        using (Wrap(inner => new Steered(inner)
        {
            Writing = (path, _) =>
            {
                name = Path.GetFileName(path);
                return Task.CompletedTask;
            },
        }))
        {
            using var api = await DeviceOfAnnaAsync();
            await PhoneAsync(api, "asset-1", "#e04040-#4040e0", December, "IMG_0001.JPG");
        }

        // Nextcloud and ownCloud refuse every name that ends with .part or .filepart
        Assert.False(name!.EndsWith("part", StringComparison.OrdinalIgnoreCase), name);
        var (running, old) = (Path.Combine(album, name), Path.Combine(album, name.Replace("matphoto-", "matphoto-0", StringComparison.Ordinal)));
        await File.WriteAllTextAsync(running, "half");
        await File.WriteAllTextAsync(old, "half");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        await ScanAsync();
        Assert.Equal((true, false), (File.Exists(running), File.Exists(old)));

        // a WebDAV server that names no time: nobody knows how old it is, it may be written just now
        Assert.False(ImportFolders.IsOldPart(new StorageEntry(name, $"{Harz}/{name}", false, 4, DateTime.MinValue, true)));
    }

    [DbFact]
    public async Task A_trash_whose_storage_does_not_answer_says_so_and_keeps_its_list()
    {
        using var api = Client(await SignInAsync(_anna));
        var photos = await AllMediaAsync(api);
        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/media/trash", new { ids = photos.Select(p => p.Id) }, Json)).IsSuccessStatusCode);
        var asked = 0;
        using (Wrap(inner => new Faulty(inner, _ => null, deleting: _ =>
        {
            asked++;
            throw new StorageException(StorageError.Unreachable);
        })))
        {
            // one file is tried, not each of thousands with its timeout
            await ErrorAsync(await api.PostAsync($"libraries/{Library}/trash/empty", null), HttpStatusCode.InternalServerError);
        }

        Assert.Equal(1, asked);
        Assert.Equal(photos.Count, (await ReadAsync<List<TrashDto>>(await api.GetAsync($"libraries/{Library}/trash"))).Count);
    }

    [DbFact]
    public async Task A_full_disk_is_said_in_its_own_words()
    {
        using var api = await DeviceOfAnnaAsync();
        var bytes = Shot("#e04040-#4040e0", December);

        // full while it copies (ENOSPC as this system says it)
        var full = OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28;
        using (Wrap(inner => new Steered(inner) { Writing = (_, _) => throw new IOException("full", full) }))
        {
            var error = await ErrorAsync(await api.PostAsync("backup/files", BackupFile("asset-1", "photo", bytes, "IMG_0001.JPG")), HttpStatusCode.InsufficientStorage);
            Assert.Equal(("space", "Auf dem Server ist kein Platz mehr."), (error.Field, error.Message));
        }

        // a server that only says that it failed, and has no room for the file
        StorageSpace? space = null;
        using (Wrap(inner => new Steered(inner)
        {
            Writing = (_, _) =>
            {
                space = new StorageSpace(1000, 10);
                throw new StorageException(StorageError.Remote);
            },
            Room = () => space,
        }))
        {
            Assert.Equal("space", (await ErrorAsync(await api.PostAsync("backup/files", BackupFile("asset-1", "photo", bytes, "IMG_0001.JPG")), HttpStatusCode.InsufficientStorage)).Field);
            using var upload = new MultipartFormDataContent { { new StringContent(Harz), "albumPath" }, { new ByteArrayContent(bytes), "file", "NEU.JPG" } };
            Assert.Equal("space", (await ErrorAsync(await api.PostAsync($"libraries/{Library}/media", upload), HttpStatusCode.InsufficientStorage)).Field);
        }

        Assert.Equal(0, await WithDbAsync(db => db.BackupItems.CountAsync()));
    }

    // ---- the run of an import --------------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_live_photo_keeps_one_name_in_an_album_that_has_its_name_already()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        using var api = await DeviceOfAnnaAsync();
        await PhoneAsync(api, "asset-1", "#e04040-#4040e0", December, "IMG_2041.JPG"); // the album has another IMG_2041.JPG
        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files",
            BackupFile("asset-1", "pairedVideo", await File.ReadAllBytesAsync(VideoFixtures.Path("h264-aac.mov")), "IMG_2041.MOV", "2026-12-01T09:00:00Z")));
        await SortIntoAsync(api, worker, await WithDbAsync(db => db.Albums.Where(a => a.Path == Summer).Select(a => a.Id).SingleAsync()));
        Assert.Equal(["IMG_2041 (2).JPG", "IMG_2041 (2).MOV", "IMG_2041.JPG", "IMG_2047.JPG"],
            Directory.GetFiles(Path.Combine(Photos, Summer)).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [DbFact]
    public async Task An_album_renamed_or_trashed_while_an_import_runs_is_not_made_again()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        using var api = await DeviceOfAnnaAsync();
        var connections = _factory.Services.GetRequiredService<StorageConnections>();
        var harz = await WithDbAsync(db => db.Albums.Where(a => a.Path == Harz).Select(a => a.Id).SingleAsync());
        const string brocken = "2025/2025.05.03 Brocken";

        // the first photo is in the album when somebody renames it: the second follows it
        await PhoneAsync(api, "asset-1", "#e04040-#4040e0", December, "IMG_0001.JPG");
        await PhoneAsync(api, "asset-2", "#40e040-#e0e040", December.AddMinutes(5), "IMG_0002.JPG");
        Task? change = null;
        using (Wrap(inner => new Steered(inner)
        {
            Moved = async (from, to) =>
            {
                if (change is null && to.EndsWith("IMG_0001.JPG", StringComparison.Ordinal))
                {
                    change = Task.Run(() => WithDbAsync(db => AlbumService.RenameAtAsync(db, connections, _anna.Id, _storage.Id, Harz, brocken)));
                    await Task.WhenAny(change, Task.Delay(500)); // it waits for this photo, then goes before the next
                }
            },
        }))
        {
            await SortIntoAsync(api, worker, harz);
            await change!;
        }

        Assert.False(Directory.Exists(Path.Combine(Photos, Harz)));
        Assert.Equal(["IMG_0001.JPG", "IMG_0002.JPG", "P1050101.JPG"], Directory.GetFiles(OnDisk(brocken)).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // trashed meanwhile: the rest waits, and the import says why
        await PhoneAsync(api, "asset-3", "#4040e0-#e04040", December.AddMinutes(10), "IMG_0003.JPG");
        await PhoneAsync(api, "asset-4", "#e0e040-#40e0e0", December.AddMinutes(15), "IMG_0004.JPG");
        change = null;
        string token;
        using (Wrap(inner => new Steered(inner)
        {
            Moved = async (from, to) =>
            {
                if (change is null && to.EndsWith("IMG_0003.JPG", StringComparison.Ordinal))
                {
                    change = Task.Run(() => WithDbAsync(db => AlbumService.TrashAtAsync(db, connections, _anna.Id, _storage.Id, brocken)));
                    await Task.WhenAny(change, Task.Delay(500));
                }
            },
        }))
        {
            token = await SortIntoAsync(api, worker, harz);
            await change!;
        }

        Assert.False(Directory.Exists(OnDisk(brocken)));
        var last = (await BackupItemsAsync())["IMG_0004.JPG"];
        Assert.Equal(BackupState.Waiting, last.State);
        Assert.True(File.Exists(OnDisk(last.Path)));
        var item = (await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"))).Groups.SelectMany(g => g.Items).Single(i => i.FileName == "IMG_0004.JPG");
        Assert.Equal(("failed", "Das Album liegt inzwischen im Papierkorb."), (item.State, item.Error));
    }

    [DbFact]
    public async Task An_import_stopped_in_the_middle_of_a_file_finishes_it_and_goes_on()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        using var api = await DeviceOfAnnaAsync();
        await PhoneAsync(api, "asset-1", "#e04040-#4040e0", December, "IMG_0001.JPG");
        await PhoneAsync(api, "asset-2", "#40e040-#e0e040", December.AddMinutes(5), "IMG_0002.JPG");
        var token = (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null))).Token;
        var session = await SessionIdAsync(token);
        await worker.RunAsync(session, CancellationToken.None);
        await ReadAsync<ImportDto>(await api.PostAsJsonAsync($"import/{token}/decide", new { target = new { library = Library, folder = "" }, start = true }, Json));

        // the server stops right after the first file moved: that one is finished
        using var stopping = new CancellationTokenSource();
        using (Wrap(inner => new Steered(inner) { Moved = (_, _) => stopping.CancelAsync() }))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.RunAsync(session, stopping.Token));
        }

        Assert.Equal(ImportItemState.Imported, await WithDbAsync(db => db.ImportItems.Where(i => i.FileName == "IMG_0001.JPG").Select(i => i.State).SingleAsync()));

        // it was killed between the move and the record of the second file: the file lies where the run said it goes
        var first = await WithDbAsync(db => db.ImportItems.Where(i => i.FileName == "IMG_0001.JPG").Select(i => i.TargetPath).SingleAsync());
        var planned = $"{AlbumNames.ParentOf(first!)}/IMG_0002.JPG";
        File.Move(OnDisk($"{PhoneMonth}/IMG_0002.JPG"), OnDisk(planned));
        await WithDbAsync(db => db.ImportItems.Where(i => i.FileName == "IMG_0002.JPG")
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.TargetPath, planned).SetProperty(i => i.TargetStorageId, _storage.Id)));
        await worker.RunAsync(session, CancellationToken.None);
        var done = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        Assert.Equal(("done", 2, 0), (done.State, done.Imported, done.Failed));
        Assert.All((await BackupItemsAsync()).Values, b => Assert.Equal(BackupState.Imported, b.State));
    }
}
