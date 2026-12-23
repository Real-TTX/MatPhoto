using System.Net;
using System.Net.Http.Json;
using MatPhoto.Data;
using MatPhoto.Services.Library;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Tests;

/// <summary>Albums and photos put in order by the apps: two albums into one, a move and its undo.</summary>
public sealed partial class AppApiTests
{
    private sealed record MovedDto(string Id, string AlbumPath, string FileName, string From);

    private sealed record MergeDto(string Path, int PhotoCount, int Moved, bool Removed);

    /// <summary>A Live Photo in a folder of the library, as a scan knows it.</summary>
    private async Task LivePhotoAsync(string folder, string stem, string colours)
    {
        Directory.CreateDirectory(Path.Combine(Photos, folder));
        await File.WriteAllBytesAsync(Path.Combine(Photos, folder, stem + ".JPG"), Jpeg(colours, new DateTime(2025, 5, 3, 12, 0, 0)));
        await File.WriteAllBytesAsync(Path.Combine(Photos, folder, stem + ".MOV"), [.. System.Text.Encoding.ASCII.GetBytes("....ftypqt  " + folder + stem), .. new byte[900]]);
        await ScanAsync();
        await WithDbAsync(db => db.Media.Where(m => m.FileName == stem + ".MOV").ExecuteUpdateAsync(u => u.SetProperty(m => m.DurationMs, 2500)));
        await ScanAsync();
    }

    [DbFact]
    public async Task An_album_goes_into_another_one_with_every_photo_and_its_live_photos_stay_whole()
    {
        await LivePhotoAsync("2025/Oma", "IMG_0001", "#e04040-#4040e0");
        await LivePhotoAsync("2025/Opa", "IMG_0001", "#40e040-#e0e040");
        await File.WriteAllBytesAsync(Path.Combine(Photos, "2025/Oma", "IMG_0002.JPG"), Jpeg("#101010-#e0e0e0", new DateTime(2025, 5, 4, 12, 0, 0)));
        await ScanAsync();
        await WithDbAsync(db => db.Media.Where(m => m.FileName == "IMG_0002.JPG").ExecuteUpdateAsync(u => u.SetProperty(m => m.Flag, PhotoFlag.Reject)));
        using var api = Client(await SignInAsync(_anna));
        var merged = await ReadAsync<MergeDto>(await api.PostAsJsonAsync($"libraries/{Library}/albums/merge", new { from = "2025/Oma", into = "2025/Opa" }, Json));
        Assert.Equal(("2025/Opa", 2, true), (merged.Path, merged.Moved, merged.Removed));
        Assert.Equal(["IMG_0001 (2).JPG", "IMG_0001 (2).MOV", "IMG_0001.JPG", "IMG_0001.MOV", "IMG_0002.JPG"],
            Directory.GetFiles(Path.Combine(Photos, "2025/Opa")).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(Photos, "2025/Oma")));
        var albums = await ReadAsync<List<AlbumDto>>(await api.GetAsync($"libraries/{Library}/albums"));
        Assert.DoesNotContain(albums, a => a.Path == "2025/Oma");
        Assert.Equal(merged.PhotoCount, albums.Single(a => a.Path == "2025/Opa").PhotoCount);
        await WithDbAsync(async db =>
        {
            // each photo has its own video still, by its name and its record
            foreach (var photo in await db.Media.AsNoTracking().Where(m => m.FileName.StartsWith("IMG_0001") && m.Type == MediaType.Photo).ToListAsync())
            {
                Assert.Equal(Path.ChangeExtension(photo.Path, ".MOV"), (await db.Media.AsNoTracking().SingleAsync(m => m.Id == photo.LiveVideoId)).Path);
            }

            return true;
        });
    }

    [DbFact]
    public async Task A_merge_that_cannot_be_is_refused_and_moves_nothing()
    {
        Directory.CreateDirectory(Path.Combine(Photos, Harz, "Abend"));
        await File.WriteAllBytesAsync(Path.Combine(Photos, Harz, "Abend", "IMG_9.JPG"), Jpeg("#e04040-#4040e0", new DateTime(2025, 5, 3, 20, 0, 0)));
        await ScanAsync();
        using var api = Client(await SignInAsync(_anna));
        Task<HttpResponseMessage> Merge(HttpClient who, string from, string into) => who.PostAsJsonAsync($"libraries/{Library}/albums/merge", new { from, into }, Json);
        var before = Directory.GetFiles(Photos, "*", SearchOption.AllDirectories);
        Assert.Equal("into", (await ErrorAsync(await Merge(api, Summer, Summer), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("into", (await ErrorAsync(await Merge(api, Harz, Harz + "/Abend"), HttpStatusCode.BadRequest)).Field);
        await ErrorAsync(await Merge(api, Summer, "2099 Nichts"), HttpStatusCode.NotFound);
        await ErrorAsync(await Merge(api, "2099 Nichts", Summer), HttpStatusCode.NotFound);
        using var ben = Client(await SignInAsync(_ben));
        await ErrorAsync(await Merge(ben, Summer, Harz), HttpStatusCode.Forbidden);
        Assert.Equal(before, Directory.GetFiles(Photos, "*", SearchOption.AllDirectories));

        // into the album it lies in; a file MatPhoto does not know keeps the folder
        await File.WriteAllTextAsync(Path.Combine(Photos, Harz, "Abend", "Notizen.docx"), "x");
        var merged = await ReadAsync<MergeDto>(await Merge(api, Harz + "/Abend", Harz));
        Assert.Equal((1, false), (merged.Moved, merged.Removed));
        Assert.True(File.Exists(Path.Combine(Photos, Harz, "IMG_9.JPG")));
        Assert.True(File.Exists(Path.Combine(Photos, Harz, "Abend", "Notizen.docx")));

        // an album with an album in it takes it along, with what MatPhoto does not know
        merged = await ReadAsync<MergeDto>(await Merge(api, Harz, Summer));
        Assert.True(merged.Removed);
        Assert.False(Directory.Exists(Path.Combine(Photos, Harz)));
        Assert.True(File.Exists(Path.Combine(Photos, Summer, "IMG_9.JPG")));
        Assert.True(File.Exists(Path.Combine(Photos, Summer, "Abend", "Notizen.docx")));
    }

    [DbFact]
    public async Task A_move_says_where_the_photos_came_from_and_takes_them_back_there_also_to_the_top()
    {
        await File.WriteAllBytesAsync(Path.Combine(Photos, "IMG_7.JPG"), Jpeg("#e04040-#4040e0", new DateTime(2025, 5, 3, 20, 0, 0)));
        await ScanAsync();
        using var api = Client(await SignInAsync(_anna));
        var top = await MediaAsync(api, "IMG_7.JPG");
        var other = await MediaAsync(api, "IMG_2041.JPG");
        async Task<List<MovedDto>> Move(string albumPath, params string[] ids)
            => await ReadAsync<List<MovedDto>>(await api.PostAsJsonAsync($"libraries/{Library}/media/move", new { ids, albumPath }, Json));
        var moved = await Move("Neu", top.Id, other.Id);
        Assert.Equal([("", "Neu"), (Summer, "Neu")], moved.OrderBy(m => m.From, StringComparer.Ordinal).Select(m => (m.From, m.AlbumPath)));
        foreach (var from in moved.GroupBy(m => m.From))
        {
            Assert.All(await Move(from.Key, [.. from.Select(m => m.Id)]), m => Assert.Equal((from.Key, "Neu"), (m.AlbumPath, m.From)));
        }

        Assert.True(File.Exists(Path.Combine(Photos, "IMG_7.JPG")));
        Assert.True(File.Exists(Path.Combine(Photos, Summer, "IMG_2041.JPG")));
        await ScanAsync();
        Assert.Equal((top.Id, ""), await WithDbAsync(db => db.Media.Where(m => m.FileName == "IMG_7.JPG").Select(m => new ValueTuple<string, string>(m.Id.ToString(), AlbumNames.ParentOf(m.Path))).SingleAsync()));
    }
}
