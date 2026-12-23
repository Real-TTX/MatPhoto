using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatPhoto.Data;
using MatPhoto.Services;
using MatPhoto.Services.Library;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatPhoto.Tests;

/// <summary>The review as a page: hundreds of albums, a Live Photo as one tile, another device meanwhile, what came of it.</summary>
public sealed partial class BackupSortTests
{
    /// <summary>Anna signed in to the web by the page itself.</summary>
    private async Task<HttpClient> WebAsync()
    {
        var hash = _factory!.Services.GetRequiredService<PasswordService>().Hash("Start12345");
        await DbAsync(db => db.Users.Where(u => u.Id == _anna.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.PasswordHash, hash)));
        var web = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var form = Hidden(await web.GetStringAsync("/Account/Login"), "__RequestVerificationToken");
        var answer = await web.PostAsync("/Account/Login", new FormUrlEncodedContent([new("Email", _anna.Email), new("Password", "Start12345"), new("__RequestVerificationToken", form)]));
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return web;
    }

    private static string Hidden(string page, string name) => WebUtility.HtmlDecode(Regex.Match(page, $"name=\"{name}\"[^>]*value=\"([^\"]*)\"").Groups[1].Value);

    private static JsonElement FilesOf(string page)
        => JsonDocument.Parse(Regex.Match(page, "<script type=\"application/json\" data-review-files>(.*?)</script>", RegexOptions.Singleline).Groups[1].Value).RootElement;

    /// <summary>The form as import-review.js sends it: the albums in one value.</summary>
    private static Task<HttpResponseMessage> PostAsync(HttpClient web, Guid token, string page, object groups, string handler = "", object? fates = null, params (string Name, string Value)[] more)
        => web.PostAsync($"/Import/Review/{token:n}{(handler.Length > 0 ? "?handler=" + handler : "")}", new FormUrlEncodedContent(
        [
            new("__RequestVerificationToken", Hidden(page, "__RequestVerificationToken")), new("Version", Hidden(page, "Version")), new("TargetStorageId", Hidden(page, "TargetStorageId")), new("TargetFolder", ""),
            new("ItemFates", JsonSerializer.Serialize(fates ?? new { })), new("GroupsJson", JsonSerializer.Serialize(groups)), .. more.Select(m => new KeyValuePair<string, string>(m.Name, m.Value)),
        ]));

    /// <summary>A review with this many albums of a folder of another storage, as the analysis leaves it.</summary>
    private async Task<Guid> LargeReviewAsync(int albums, int files)
    {
        var inbox = Path.Combine(_root, "inbox");
        Directory.CreateDirectory(inbox);
        return await DbAsync(async db =>
        {
            var source = new Storage { Name = "Karte", Kind = StorageKind.Local, RootPath = inbox, ForEveryone = false, IsLibrary = false };
            var session = new ImportSession { UserId = _anna.Id, Source = ImportSource.Storage, MoveFiles = true, State = ImportState.Review, TargetStorageId = _storage.Id, TotalCount = files, DoneCount = files };
            db.Storages.Add(source);
            await db.SaveChangesAsync();
            db.StorageAccess.Add(new StorageAccessEntry { StorageId = source.Id, UserId = _anna.Id, Role = AccessRole.Editor });
            session.SourceStorageId = source.Id;
            session.SourcePath = string.Empty;
            db.ImportSessions.Add(session);
            await db.SaveChangesAsync();
            var groups = Enumerable.Range(0, albums).Select(i => new ImportGroup
            {
                ImportSessionId = session.Id, Position = i + 1, Name = $"Album {i:D3}", Reason = i % 3 == 0 ? "trip" : "day", StartDate = new DateTime(2020, 1, 1).AddDays(i), EndDate = new DateTime(2020, 1, 1).AddDays(i),
            }).ToList();
            db.ImportGroups.AddRange(groups);
            await db.SaveChangesAsync();
            for (var i = 0; i < files; i++)
            {
                var name = $"IMG_{i:D4}.JPG";
                var bytes = Encoding.ASCII.GetBytes("photo " + i);
                await File.WriteAllBytesAsync(Path.Combine(inbox, name), bytes);
                db.ImportItems.Add(new ImportItem
                {
                    ImportSessionId = session.Id, ImportGroupId = groups[i % albums].Id, SourcePath = name, FileName = name, Size = bytes.Length, FileModified = DateTime.UtcNow, Type = MediaType.Photo,
                    TakenDate = new DateTime(2020, 1, 1).AddDays(i % albums), CameraModel = "iPhone 15 Pro", City = "Munich", Country = "Germany", HasThumb = true, State = ImportItemState.Ready,
                    ContentHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
                });
            }

            await db.SaveChangesAsync();
            return session.Token;
        });
    }

    [DbFact]
    public async Task A_review_of_400_albums_and_7000_files_is_a_small_page_that_saves_merges_and_imports()
    {
        var token = await LargeReviewAsync(400, 7000);
        using var web = await WebAsync();
        var page = await web.GetStringAsync($"/Import/Review/{token:n}");
        Assert.True(page.Length < 3_000_000, $"{page.Length:N0} characters");
        Assert.Single(Regex.Matches(page, "id=\"review-merge-menu\""));
        Assert.Contains("Trips <small>134</small>", page, StringComparison.Ordinal);
        Assert.Contains("Big days <small>266</small>", page, StringComparison.Ordinal);
        var files = FilesOf(page).GetProperty("groups");
        Assert.Equal((400, 7000), (files.EnumerateObject().Count(), files.EnumerateObject().Sum(g => g.Value.GetArrayLength())));

        // every album another name, one switched off, a fate for each file of another one
        var ids = await DbAsync(db => db.ImportGroups.Where(g => g.ImportSession!.Token == token).OrderBy(g => g.Position).Select(g => g.Id).ToListAsync());
        var groups = ids.Select((id, i) => new { id, name = $"Neu {i:D3}", album = "new", fate = i == 1 ? "skip" : "import" }).ToList();
        var fates = files.GetProperty(ids[2].ToString(CultureInfo.InvariantCulture)).EnumerateArray().ToDictionary(f => f[0].GetInt64().ToString(CultureInfo.InvariantCulture), _ => "skip");
        var saved = await PostAsync(web, token, page, groups, "Save", fates);
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Equal(400, await DbAsync(db => db.ImportGroups.CountAsync(g => g.ImportSession!.Token == token && g.Name.StartsWith("Neu "))));
        Assert.Equal(fates.Count, await DbAsync(db => db.ImportItems.CountAsync(i => i.ImportSession!.Token == token && i.Fate == ImportFate.Skip)));

        // two albums into one, then the run
        page = await web.GetStringAsync($"/Import/Review/{token:n}");
        var merged = await PostAsync(web, token, page, groups, "Merge", fates, ("Merge", $"{ids[3]}:{ids[4]}"));
        Assert.Equal($"/Import/Review/{token:n}#group-{ids[4]}", merged.Headers.Location?.ToString());
        page = await web.GetStringAsync($"/Import/Review/{token:n}");
        var started = await PostAsync(web, token, page, groups.Where(g => g.id != ids[3]), "", fates);
        Assert.Equal(HttpStatusCode.Redirect, started.StatusCode);
        await Worker.RunAsync(await SessionAsync(token), CancellationToken.None);
        var session = await DbAsync(db => db.ImportSessions.AsNoTracking().SingleAsync(s => s.Token == token));
        var stay = files.GetProperty(ids[1].ToString(CultureInfo.InvariantCulture)).GetArrayLength() + fates.Count;
        Assert.Equal((ImportState.Done, 7000 - stay, 0), (session.State, session.ImportedCount, session.FailedCount));
        var folders = Directory.GetDirectories(Photos).Where(d => Path.GetFileName(d).StartsWith("Neu ", StringComparison.Ordinal)).ToList();
        Assert.Equal((397, 7000 - stay), (folders.Count, folders.Sum(d => Directory.GetFiles(d).Length)));
        Assert.Equal(stay, Directory.GetFiles(Path.Combine(_root, "inbox")).Length);

        // what came of it: an entry per album, and none of them a link before the scan has read them
        page = await web.GetStringAsync($"/Import/Review/{token:n}");
        Assert.Equal(397, Regex.Matches(page, "class=\"md-card\"").Count);
        Assert.Contains($"data-import-albums=\"{token:n}\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/Albums/View/", page, StringComparison.Ordinal);
    }

    [DbFact]
    public async Task The_page_shows_a_live_photo_once_and_refuses_a_review_changed_meanwhile()
    {
        await LiveAsync("a", "IMG_0001", new DateTime(2025, 3, 1, 10, 0, 0));
        await StoreAsync("b", "photo", "IMG_0002.JPG", new DateTime(2025, 3, 2, 10, 0, 0));
        var token = await ReviewAsync();
        using var web = await WebAsync();
        var page = await web.GetStringAsync($"/Import/Review/{token:n}");
        var group = Assert.Single(FilesOf(page).GetProperty("groups").EnumerateObject());
        Assert.Equal([("IMG_0001.JPG", 4), ("IMG_0002.JPG", 0)], group.Value.EnumerateArray().Select(f => (f[1].GetString()!, f[4].GetInt32() & 4)).Order());
        Assert.Contains("2 files", page, StringComparison.Ordinal);
        Assert.DoesNotContain("md-review__kind", page, StringComparison.Ordinal); // one kind of albums: no heading
        var photo = group.Value.EnumerateArray().Single(f => f[1].GetString() == "IMG_0001.JPG")[0].GetInt64();
        object Groups(string name) => new[] { new { id = long.Parse(group.Name, CultureInfo.InvariantCulture), name, album = "new", fate = "import" } };

        // the phone names the album meanwhile: the older page saves nothing and starts nothing
        Assert.True((await DecideAsync(token, new { groups = new[] { new { id = group.Name, name = "Vom iPhone" } } })).Ok);
        var refused = await PostAsync(web, token, page, Groups("Vom Web"), "", new Dictionary<string, string> { [photo.ToString(CultureInfo.InvariantCulture)] = "discard" });
        Assert.Equal($"/Import/Review/{token:n}", refused.Headers.Location?.ToString());
        Assert.Equal((ImportState.Review, "Vom iPhone", 0), await DbAsync(async db => ((await db.ImportSessions.SingleAsync(s => s.Token == token)).State, (await db.ImportGroups.SingleAsync()).Name,
            await db.ImportItems.CountAsync(i => i.Fate != null))));
        page = await web.GetStringAsync($"/Import/Review/{token:n}");
        Assert.Contains("The import has changed in the meantime.", page, StringComparison.Ordinal);
        Assert.Contains("value=\"Vom iPhone\"", page, StringComparison.Ordinal);
        using (var status = JsonDocument.Parse(await web.GetStringAsync($"/live/import/{token:n}/status")))
        {
            Assert.Equal(Hidden(page, "Version"), status.RootElement.GetProperty("version").GetString());
        }

        // the page as it is now: the Live Photo moves whole, and the next page starts it
        var moved = await PostAsync(web, token, page, Groups("Vom Web"), "Move", null, ("MoveItems", photo.ToString(CultureInfo.InvariantCulture)), ("MoveTo", "new"));
        Assert.Contains("#group-", moved.Headers.Location?.ToString(), StringComparison.Ordinal);
        Assert.Equal((await ItemAsync("IMG_0001.JPG")).ImportGroupId, (await ItemAsync("IMG_0001.MOV")).ImportGroupId);
        page = await web.GetStringAsync($"/Import/Review/{token:n}");
        var all = FilesOf(page).GetProperty("groups").EnumerateObject().Select((g, i) => new { id = long.Parse(g.Name, CultureInfo.InvariantCulture), name = "Album " + i, album = "new", fate = "import" });
        Assert.Equal(HttpStatusCode.Redirect, (await PostAsync(web, token, page, all)).StatusCode);
        await Worker.RunAsync(await SessionAsync(token), CancellationToken.None);
        Assert.Equal(3, Files().Count(f => f.StartsWith("Album ", StringComparison.Ordinal)));
        await ScanAsync();

        // the albums the scan has read are links
        page = await web.GetStringAsync($"/Import/Review/{token:n}");
        Assert.Equal(2, Regex.Matches(page, "class=\"md-card\" href=\"/Albums/View/").Count);
        Assert.Contains("<strong>2 imported</strong>", page, StringComparison.Ordinal); // the photos, as its albums count them
        Assert.Contains("data-import-albums=\"\"", page, StringComparison.Ordinal); // nothing to wait for any more
        using var done = JsonDocument.Parse(await web.GetStringAsync($"/live/import/{token:n}/status"));
        Assert.Equal(2, done.RootElement.GetProperty("albums").GetInt32());
    }
}
