using System.Net;
using MatPhoto.Data;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Tests;

/// <summary>The two fields an upload of the phone may say besides (an older app sends neither).</summary>
public sealed partial class AppApiTests
{
    [DbFact]
    public async Task An_upload_may_say_that_it_is_a_favourite_and_in_which_albums_of_the_phone_it_is()
    {
        using var api = await DeviceOfAnnaAsync();
        MultipartFormDataContent File(string asset, string colours, string? favorite, string? albums)
        {
            var form = BackupFile(asset, "photo", Jpeg(colours, new DateTime(2026, 12, 1, 10, 0, 0)), asset + ".JPG", "2026-12-01T09:00:00Z");
            if (favorite is not null)
            {
                form.Add(new StringContent(favorite), "favorite");
            }

            if (albums is not null)
            {
                form.Add(new StringContent(albums), "albums");
            }

            return form;
        }

        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", File("plain", "#e02020-#2020e0", null, null)));
        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", File("heart", "#20e020-#2020e0", "true", """["Ostsee"," ostsee ","","Familie"]""")));
        Assert.Equal("favorite", (await ErrorAsync(await api.PostAsync("backup/files", File("x", "#101010-#2020e0", "yes", null)), HttpStatusCode.BadRequest)).Field);
        foreach (var wrong in new[] { "Ostsee", "[1]", "{}" })
        {
            Assert.Equal("albums", (await ErrorAsync(await api.PostAsync("backup/files", File("x", "#101010-#2020e0", null, wrong)), HttpStatusCode.BadRequest)).Field);
        }

        var items = await BackupItemsAsync();
        Assert.Equal((2, false, (string?)null), (items.Count, items["plain.JPG"].Favorite, items["plain.JPG"].Albums));
        Assert.Equal((true, """["Ostsee","Familie"]"""), (items["heart.JPG"].Favorite, items["heart.JPG"].Albums));
    }
}
