using MatPhoto.Data;
using MatPhoto.Services.Library;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Tests;

/// <summary>What the phone says of a file beside its bytes: a favourite, the person's own albums it is in.</summary>
public sealed partial class BackupSortTests
{
    private Task<BackupItem> StoreAsync(string asset, string resource, string name, DateTime taken, bool favorite, params string[] albums)
        => DbAsync(async db =>
        {
            var file = Path.Combine(_root, Guid.NewGuid().ToString("N"));
            await File.WriteAllBytesAsync(file, resource == "photo" ? Jpeg(taken, true) : Movie());
            var stored = await BackupService.StoreAsync(db, Connections, _anna.Id, await db.Devices.FirstAsync(d => d.Id == _device),
                new BackupUpload(asset, resource, name, new DateTimeOffset(Utc(taken)), null, favorite, albums), file);
            Assert.True(stored.Ok, stored.Message);
            return stored.Value!;
        });

    private Task<List<string>> HeartsAsync() => DbAsync(db => db.Favorites.Where(f => f.UserId == _anna.Id).Select(f => f.Media!.FileName).OrderBy(n => n).ToListAsync());

    [DbFact]
    public async Task A_favourite_of_the_phone_gets_the_heart_once_when_it_is_imported()
    {
        await StoreAsync("a", "photo", "IMG_0001.JPG", new DateTime(2025, 3, 1, 10, 0, 0), true);
        await StoreAsync("a", "pairedVideo", "IMG_0001.MOV", new DateTime(2025, 3, 1, 10, 0, 0), true);
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2025, 3, 2, 10, 0, 0), false);
        await StoreAsync("c", "photo", "IMG_0003.JPG", new DateTime(2025, 3, 3, 10, 0, 0), true);
        var token = await ReviewAsync();
        await RunAsync(token, new { items = new[] { new { id = (await ItemAsync("IMG_0003.JPG")).Id.ToString(), fate = "skip" } }, start = true });
        Assert.Empty(await HeartsAsync());
        await ScanAsync();
        Assert.Equal(["IMG_0001.JPG"], await HeartsAsync());

        // taken away: the next scan does not give it again; the one skipped gets its heart when it is imported
        await DbAsync(db => db.Favorites.ExecuteDeleteAsync());
        await RunAsync(await ReviewAsync(), new { start = true });
        await ScanAsync();
        Assert.Equal(["IMG_0003.JPG"], await HeartsAsync());
    }

    [DbFact]
    public async Task A_day_most_of_whose_photos_share_an_album_of_the_phone_is_named_after_it()
    {
        for (var i = 0; i < 32; i++)
        {
            // 32 photos of a day in March (18 of them in one album), 32 of a day in April in two albums of the same size
            await StoreAsync($"m{i}", "photo", $"IMG_1{i:D3}.JPG", new DateTime(2025, 3, 8, 10, i, 0), false, i < 18 ? ["Hochzeit Lena", "Familie"] : i < 24 ? ["Familie"] : []);
            await StoreAsync($"a{i}", "photo", $"IMG_2{i:D3}.JPG", new DateTime(2025, 4, 5, 10, i, 0), false, i < 16 ? "Garten" : "Haus");
        }

        for (var i = 0; i < 32; i++)
        {
            await StoreAsync($"x{i}", "photo", $"IMG_3{i:D3}.JPG", new DateTime(2025, 6, 7, 10, i, 0), false, "2025 Umzug");
        }

        await StoreAsync("z", "photo", "IMG_4000.JPG", new DateTime(2025, 5, 1, 10, 0, 0), false, "Garten");
        await ReviewAsync();
        var names = await DbAsync(db => db.ImportGroups.OrderBy(g => g.StartDate).Select(g => g.Name).ToListAsync());
        Assert.Equal(["2025.03.08 Familie", "2025.04.05", "2025.05 Everyday", "2025 Umzug"], names);
    }
}
