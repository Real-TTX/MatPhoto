using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using ImageMagick;
using MatPhoto.Data;
using MatPhoto.Services.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MatPhoto.Tests;

/// <summary>
/// A photo in an editor and its copy back: "Open in MatPixel" against a fake MatPixel (MatPixel's docs/EDIT.md: the session with the key, the content read, the copy
/// saved with the token of the session) and the same for the apps (<c>developed</c>, <c>edited</c>).
/// </summary>
public sealed partial class AppApiTests
{
    private const string PixelKey = "key-of-the-fake-matpixel";

    private readonly FakePixel _pixel = new();

    /// <summary>MatPixel's server as MatPhoto's server reaches it: it takes the key, keeps the body of the session and answers the address of its editor.</summary>
    private sealed class FakePixel : HttpMessageHandler
    {
        public List<(string Url, JsonElement Body)> Sessions { get; } = [];

        /// <summary>Another answer than a session: a status with a body, or an exception.</summary>
        public Func<HttpResponseMessage>? Instead { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Instead is { } instead)
            {
                return instead();
            }

            if (request.Headers.Authorization is not { Scheme: "Bearer", Parameter: PixelKey } || request.Method != HttpMethod.Post)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            Sessions.Add((request.RequestUri!.AbsoluteUri, JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { path = "/Editor#edit=abc", url = "https://pixel.example.com/Editor#edit=abc", expires = DateTimeOffset.UtcNow.AddDays(7) }),
            };
        }
    }

    /// <summary>Connects the fake MatPixel as a broker does: by the variables of the capability.</summary>
    private void ConnectPixel()
    {
        var configuration = _factory!.Services.GetRequiredService<IConfiguration>();
        configuration["MAT_IMAGE_EDIT_URL"] = "https://pixel.example.com/";
        configuration["MAT_IMAGE_EDIT_INTERNAL_URL"] = "http://matpixel-web:7101";
        configuration["MAT_IMAGE_EDIT_KEY"] = PixelKey;
    }

    /// <summary>A person in the web whose scripts may change something (the antiforgery header).</summary>
    private async Task<HttpClient> LiveAsync(User user, string language = "de")
    {
        await WithDbAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Language, language)));
        var web = await WebAsync(user);
        var page = await web.GetStringAsync("/Photos");
        web.DefaultRequestHeaders.Add("RequestVerificationToken", Regex.Match(page, "data-page-token.*?name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"", RegexOptions.Singleline).Groups[1].Value);
        return web;
    }

    private async Task<bool> OffersPixelAsync(HttpClient web, string id)
        => (await web.GetFromJsonAsync<JsonElement>($"/live/media/{id}")).GetProperty("pixel").GetBoolean();

    /// <summary>Opens a photo in the fake MatPixel; what it was given.</summary>
    private async Task<JsonElement> OpenInPixelAsync(HttpClient web, string id)
    {
        var answer = await web.PostAsync($"/live/media/{id}/edit", null);
        var body = await answer.Content.ReadAsStringAsync();
        Assert.True(answer.StatusCode == HttpStatusCode.OK, body);
        Assert.Equal("https://pixel.example.com/Editor#edit=abc", JsonDocument.Parse(body).RootElement.GetProperty("url").GetString());
        return _pixel.Sessions[^1].Body;
    }

    /// <summary>MatPixel's server with the token of a session (no cookie, no key).</summary>
    private HttpClient EditorOf(JsonElement session) => EditorOf(session.GetProperty("accessToken").GetString()!);

    private HttpClient EditorOf(string token)
    {
        var client = _factory!.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static ByteArrayContent Body(byte[] bytes, string mime = "image/jpeg")
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        return content;
    }

    /// <summary>A picture as an editor saves it: no EXIF.</summary>
    private static byte[] Edited(string colours, MagickFormat format = MagickFormat.Jpeg, uint width = 640, uint height = 480)
    {
        using var image = new MagickImage($"plasma:{colours}", width, height);
        image.Strip();
        image.Format = format;
        return image.ToByteArray();
    }

    private static async Task<string> RefusedAsync(HttpResponseMessage answer, HttpStatusCode expected)
    {
        var body = await answer.Content.ReadAsStringAsync();
        Assert.True(expected == answer.StatusCode, $"{(int)answer.StatusCode} instead of {(int)expected}: {body}");
        var error = JsonDocument.Parse(body).RootElement.GetProperty("error").GetString();
        Assert.False(string.IsNullOrWhiteSpace(error));
        return error!;
    }

    private static async Task<(string Name, string Place, string Url)> SavedAsync(HttpResponseMessage answer)
    {
        var body = await answer.Content.ReadAsStringAsync();
        Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{(int)answer.StatusCode}: {body}");
        var saved = JsonDocument.Parse(body).RootElement;
        return (saved.GetProperty("name").GetString()!, saved.GetProperty("place").GetString()!, saved.GetProperty("url").GetString()!);
    }

    private string[] FilesOf(string album) => [.. Directory.GetFiles(Path.Combine(Photos, album)).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    [DbFact]
    public async Task A_photo_opens_in_MatPixel_and_its_copy_comes_back_beside_it()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        var path = Path.Combine(Photos, Summer, "IMG_2041.JPG");
        await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/marks",
            JsonBody(JsonSerializer.Serialize(new MarksDto(4, "pick", "red", ["See", "Boot"], "Am See", "Der erste Tag", "Anna", "© Anna"), Json))));
        await WithDbAsync(db => db.Media.Where(m => m.FileName == "IMG_2041.JPG").ExecuteUpdateAsync(u => u.SetProperty(m => m.Latitude, 45.6512).SetProperty(m => m.Longitude, 10.7213)
            .SetProperty(m => m.City, "Garda").SetProperty(m => m.CountryCode, "IT")));
        var original = await File.ReadAllBytesAsync(path);
        using var web = await LiveAsync(_anna);

        // no editor connected: no button, and one sentence for a page that still shows one
        Assert.False(await OffersPixelAsync(web, photo.Id));
        Assert.Equal("MatPixel ist nicht verbunden.", await RefusedAsync(await web.PostAsync($"/live/media/{photo.Id}/edit", null), HttpStatusCode.UnprocessableEntity));

        ConnectPixel();
        Assert.True(await OffersPixelAsync(web, photo.Id));
        var session = await OpenInPixelAsync(web, photo.Id);
        Assert.Equal("http://matpixel-web:7101/api/provides/image.edit/sessions", _pixel.Sessions[^1].Url);
        Assert.Equal(("MatPhoto", "IMG_2041.JPG", "IMG_2041 (bearbeitet)", "de"),
            (session.GetProperty("app").GetString(), session.GetProperty("fileName").GetString(), session.GetProperty("title").GetString(), session.GetProperty("language").GetString()));
        Assert.Equal(["jpg", "png"], session.GetProperty("saves").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal(($"{_anna.Id}", "Anna", "anna@example.com"),
            (session.GetProperty("user").GetProperty("id").GetString(), session.GetProperty("user").GetProperty("name").GetString(), session.GetProperty("user").GetProperty("email").GetString()));
        Assert.Equal($"https://photos.example.com/api/v1/edit/{photo.Id}/content", session.GetProperty("contentUrl").GetString());
        Assert.Equal($"https://photos.example.com/api/v1/edit/{photo.Id}/copy", session.GetProperty("saveUrl").GetString());
        var place = session.GetProperty("place").GetString();
        Assert.Matches("^https://photos.example.com/Albums/View/[0-9]+#m" + photo.Id + "$", session.GetProperty("returnUrl").GetString());

        // a shared link of the album never offers it, whoever looks
        var album = await WithDbAsync(db => db.Albums.SingleAsync(a => a.Path == Summer));
        var link = await WithDbAsync(async db =>
        {
            var share = await ShareService.CreateAsync(db, _anna.Id, new ShareTarget(true, album.Id, album.Name), new ShareInput(null, null, null, true), DateOnly.FromDateTime(DateTime.UtcNow));
            return await db.Shares.Where(s => s.Id == share.Id).Select(s => s.Token).SingleAsync();
        });
        using (var visitor = _factory!.CreateClient())
        {
            var shown = await visitor.GetFromJsonAsync<JsonElement>($"/s/{link}/live/media/{photo.Id}");
            Assert.Equal(("IMG_2041.JPG", false), (shown.GetProperty("name").GetString(), shown.GetProperty("pixel").GetBoolean()));
            Assert.NotEqual(HttpStatusCode.OK, (await visitor.PostAsync($"/live/media/{photo.Id}/edit", null)).StatusCode);
        }

        // the content: the untouched file
        using var editor = EditorOf(session);
        var content = await editor.GetAsync(session.GetProperty("contentUrl").GetString());
        Assert.Equal("image/jpeg", content.Content.Headers.ContentType?.MediaType);
        Assert.Equal(original, await content.Content.ReadAsByteArrayAsync());

        // the first save: a new photo beside the original, with its date, camera and place
        var saved = await SavedAsync(await editor.PutAsync(session.GetProperty("saveUrl").GetString(), Body(Edited("#101010-#f0f0f0"))));
        Assert.Equal(("IMG_2041 (bearbeitet).jpg", place), (saved.Name, saved.Place));
        var copy = await MediaAsync(api, "IMG_2041 (bearbeitet).jpg");
        Assert.Matches("^https://photos.example.com/Albums/View/[0-9]+#m" + copy.Id + "$", saved.Url);
        Assert.Equal((Summer, photo.TakenDate, "Canon", "Canon EOS R6"), (copy.AlbumPath, copy.TakenDate, copy.CameraMake, copy.CameraModel));
        var marks = copy.Marks!;
        Assert.Equal(("Am See", "Der erste Tag", "Anna", "© Anna"), (marks.Title, marks.Caption, marks.Creator, marks.Copyright));
        Assert.Equal(["Boot", "See"], marks.Keywords.Order());
        Assert.Equal((0, "none", "none", false), (marks.Rating, marks.Flag, marks.Label, copy.Favorite));
        Assert.Null(copy.Develop);
        await using (var stream = File.OpenRead(Path.Combine(Photos, Summer, saved.Name)))
        {
            var meta = MetadataReader.Read(stream, MediaFormats.Of(saved.Name)!);
            Assert.Equal((photo.TakenDate, 1), (meta.TakenDate!.Value, meta.Orientation));
            Assert.Equal(45.6512, meta.Latitude!.Value, 5);
            Assert.Equal(10.7213, meta.Longitude!.Value, 5);
        }

        // the person marks the copy; the next save replaces its file and nothing else
        await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{copy.Id}/marks", JsonBody(Marks(5, title: "Mein Bild"))));
        var again = await SavedAsync(await editor.PutAsync(session.GetProperty("saveUrl").GetString(), Body(Edited("#ff0000-#00ff00", width: 500, height: 300))));
        Assert.Equal((saved.Name, saved.Url), (again.Name, again.Url));
        var replaced = await MediaAsync(api, saved.Name);
        Assert.Equal((copy.Id, 500, 300, 5, "Mein Bild"), (replaced.Id, replaced.Width, replaced.Height, replaced.Marks!.Rating, replaced.Marks.Title));
        Assert.NotEqual(copy.PictureVersion, replaced.PictureVersion);
        Assert.Equal(["IMG_2041 (bearbeitet).jpg", "IMG_2041 (bearbeitet).jpg.xmp", "IMG_2041.JPG", "IMG_2041.JPG.xmp", "IMG_2047.JPG"], FilesOf(Summer));

        // the original as it was, and a scan has nothing to add
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Equal((4, "pick"), ((await MediaAsync(api, "IMG_2041.JPG")).Marks!.Rating, (await MediaAsync(api, "IMG_2041.JPG")).Marks!.Flag));
        await ScanAsync();
        var scanned = await MediaAsync(api, saved.Name);
        Assert.Equal((replaced.Id, replaced.Version, 4), (scanned.Id, scanned.Version, (await AllMediaAsync(api)).Count));

        // another session is another copy
        var second = await OpenInPixelAsync(web, photo.Id);
        using var other = EditorOf(second);
        Assert.Equal("IMG_2041 (bearbeitet) (2).jpg", (await SavedAsync(await other.PutAsync(second.GetProperty("saveUrl").GetString(), Body(Edited("#202020-#808080"))))).Name);
    }

    [DbFact]
    public async Task A_copy_is_found_where_it_is_now_and_never_takes_the_place_of_a_file_somebody_made()
    {
        using var api = Client(await SignInAsync(_anna));
        using var web = await LiveAsync(_anna, "en");
        ConnectPixel();
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        var mine = Edited("#123456-#654321");
        await File.WriteAllBytesAsync(Path.Combine(Photos, Summer, "IMG_2041 (edited).jpg"), mine);
        var session = await OpenInPixelAsync(web, photo.Id);
        Assert.Equal(("IMG_2041 (edited)", "en"), (session.GetProperty("title").GetString(), session.GetProperty("language").GetString()));
        using var editor = EditorOf(session);
        var save = session.GetProperty("saveUrl").GetString();

        // the album moved since the photo went out: the copy goes where the original is now; a name no scan saw yet is taken too
        const string moved = "2024/2024.07.14 Gardasee";
        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/albums/rename", new { path = Summer, newPath = moved }, Json)).IsSuccessStatusCode);
        var first = await SavedAsync(await editor.PutAsync(save, Body(Edited("#101010-#f0f0f0"))));
        Assert.Equal("IMG_2041 (edited) (2).jpg", first.Name);
        Assert.True(File.Exists(Path.Combine(Photos, moved, first.Name)));
        Assert.Equal(mine, await File.ReadAllBytesAsync(Path.Combine(Photos, moved, "IMG_2041 (edited).jpg")));
        var copy = await MediaAsync(api, first.Name);

        // the copy moved into another album: replaced there
        await ReadAsync<List<MediaDto>>(await api.PostAsJsonAsync($"libraries/{Library}/media/move", new { ids = new[] { copy.Id }, albumPath = Harz }, Json));
        var second = await SavedAsync(await editor.PutAsync(save, Body(Edited("#ff0000-#0000ff", width: 400, height: 300))));
        Assert.Equal(first.Name, second.Name);
        var there = await MediaAsync(api, first.Name);
        Assert.Equal((copy.Id, Harz, 400), (there.Id, there.AlbumPath, there.Width));
        Assert.False(File.Exists(Path.Combine(Photos, moved, first.Name)));

        // a PNG after a JPEG: the same photo with its own ending
        var png = await SavedAsync(await editor.PutAsync(save, Body(Edited("#ff00ff-#00ffff", MagickFormat.Png), "image/png")));
        Assert.Equal("IMG_2041 (edited) (2).png", png.Name);
        Assert.Equal((copy.Id, photo.TakenDate), ((await MediaAsync(api, png.Name)).Id, (await MediaAsync(api, png.Name)).TakenDate));
        Assert.Equal(["IMG_2041 (edited) (2).png", "P1050101.JPG"], FilesOf(Harz));

        // renamed outside MatPhoto and seen by a scan: replaced under its new name
        File.Move(Path.Combine(Photos, Harz, png.Name), Path.Combine(Photos, Harz, "Titelbild.png"));
        await ScanAsync();
        Assert.Equal("Titelbild.png", (await SavedAsync(await editor.PutAsync(save, Body(Edited("#00ff00-#0000ff", MagickFormat.Png), "image/png")))).Name);
        Assert.Equal(copy.Id, (await MediaAsync(api, "Titelbild.png")).Id);

        // changed by somebody else, no scan has seen it: theirs stays, the save is a new copy beside the original
        var theirs = Edited("#ffffff-#000000", MagickFormat.Png, 200, 100);
        await File.WriteAllBytesAsync(Path.Combine(Photos, Harz, "Titelbild.png"), theirs);
        var fresh = await SavedAsync(await editor.PutAsync(save, Body(Edited("#444444-#999999"))));
        Assert.Equal("IMG_2041 (edited) (2).jpg", fresh.Name);
        Assert.Equal(theirs, await File.ReadAllBytesAsync(Path.Combine(Photos, Harz, "Titelbild.png")));

        // that one is the copy of the session now; in the trash it is gone: a new one again
        Assert.Equal(fresh.Name, (await SavedAsync(await editor.PutAsync(save, Body(Edited("#444444-#aaaaaa"))))).Name);
        var last = await MediaAsync(api, fresh.Name);
        Assert.Equal(moved, last.AlbumPath);
        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/media/trash", new { ids = new[] { last.Id } }, Json)).IsSuccessStatusCode);
        Assert.Equal(fresh.Name, (await SavedAsync(await editor.PutAsync(save, Body(Edited("#554444-#aaaaaa"))))).Name);
        Assert.NotEqual(last.Id, (await MediaAsync(api, fresh.Name)).Id);
    }

    [DbFact]
    public async Task Only_who_may_change_the_library_sends_a_photo_to_MatPixel_and_the_right_is_asked_again_every_time()
    {
        using var api = Client(await SignInAsync(_anna));
        ConnectPixel();
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        var neighbour = await MediaAsync(api, "IMG_2047.JPG");
        using (var ben = await LiveAsync(_ben))
        {
            Assert.False(await OffersPixelAsync(ben, photo.Id));
            await RefusedAsync(await ben.PostAsync($"/live/media/{photo.Id}/edit", null), HttpStatusCode.UnprocessableEntity);
        }

        using var web = await LiveAsync(_anna);
        await RefusedAsync(await web.PostAsync("/live/media/999999/edit", null), HttpStatusCode.NotFound);
        Assert.Empty(_pixel.Sessions);

        // one sentence for every way MatPixel can fail
        _pixel.Instead = () => throw new HttpRequestException("no route");
        Assert.Equal("MatPixel antwortet gerade nicht.", await RefusedAsync(await web.PostAsync($"/live/media/{photo.Id}/edit", null), HttpStatusCode.UnprocessableEntity));
        _pixel.Instead = () => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        Assert.Equal("MatPixel nimmt den Schlüssel der Verbindung nicht an.", await RefusedAsync(await web.PostAsync($"/live/media/{photo.Id}/edit", null), HttpStatusCode.UnprocessableEntity));
        _pixel.Instead = () => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { error = "Dieses Format kann MatPixel nicht öffnen." }) };
        Assert.Equal("Dieses Format kann MatPixel nicht öffnen.", await RefusedAsync(await web.PostAsync($"/live/media/{photo.Id}/edit", null), HttpStatusCode.UnprocessableEntity));
        _pixel.Instead = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { url = "javascript:alert(1)" }) };
        Assert.Equal("MatPixel konnte das Foto nicht öffnen.", await RefusedAsync(await web.PostAsync($"/live/media/{photo.Id}/edit", null), HttpStatusCode.UnprocessableEntity));
        _pixel.Instead = null;

        var session = await OpenInPixelAsync(web, photo.Id);
        var content = session.GetProperty("contentUrl").GetString()!;
        var save = session.GetProperty("saveUrl").GetString()!;
        using var editor = EditorOf(session);
        Assert.Equal(HttpStatusCode.OK, (await editor.GetAsync(content)).StatusCode);

        // no token, one of another photo, a wrong one, one that is over, and the cookie of a person: 401
        using (var scope = _factory!.Services.CreateScope())
        {
            var edits = scope.ServiceProvider.GetRequiredService<ImageEditService>();
            var over = edits.TokenOf(new EditSession(Guid.NewGuid(), long.Parse(photo.Id, System.Globalization.CultureInfo.InvariantCulture), _anna.Id, EditSession.Edit, "de", "https://photos.example.com"),
                TimeSpan.FromSeconds(-1));
            using var late = EditorOf(over);
            await RefusedAsync(await late.GetAsync(content), HttpStatusCode.Unauthorized);
            await RefusedAsync(await late.PutAsync(save, Body(Edited("#101010-#f0f0f0"))), HttpStatusCode.Unauthorized);
        }

        using var wrong = EditorOf("mpa_nothing");
        await RefusedAsync(await wrong.GetAsync(content), HttpStatusCode.Unauthorized);
        await RefusedAsync(await editor.GetAsync($"/api/v1/edit/{neighbour.Id}/content"), HttpStatusCode.Unauthorized);
        await RefusedAsync(await editor.PutAsync($"/api/v1/edit/{neighbour.Id}/copy", Body(Edited("#101010-#f0f0f0"))), HttpStatusCode.Unauthorized);
        await RefusedAsync(await web.GetAsync(content), HttpStatusCode.Unauthorized);

        // what is no whole JPEG or PNG, and what is too large, never becomes a photo
        await RefusedAsync(await editor.PutAsync(save, Body("<html>"u8.ToArray())), HttpStatusCode.BadRequest);
        await RefusedAsync(await editor.PutAsync(save, Body(Edited("#101010-#f0f0f0", MagickFormat.WebP), "image/webp")), HttpStatusCode.BadRequest);
        await RefusedAsync(await editor.PutAsync(save, Body([])), HttpStatusCode.BadRequest);
        var half = Edited("#101010-#f0f0f0", MagickFormat.Png);
        await RefusedAsync(await editor.PutAsync(save, Body(half[..(half.Length / 2)], "image/png")), HttpStatusCode.BadRequest);
        var settings = _factory!.Services.GetRequiredService<LibrarySettings>();
        settings.Reload(new SystemSetting { MaxUploadBytes = 1000 });
        await RefusedAsync(await editor.PutAsync(save, Body(Edited("#101010-#f0f0f0"))), HttpStatusCode.RequestEntityTooLarge);
        settings.Reload(new SystemSetting());

        // the file was taken away on the drive itself: 404, and nothing breaks
        var file = Directory.GetFiles(Photos, photo.FileName, SearchOption.AllDirectories).Single();
        File.Move(file, file + ".away");
        await RefusedAsync(await editor.GetAsync(content), HttpStatusCode.NotFound);
        File.Move(file + ".away", file);
        Assert.Equal(HttpStatusCode.OK, (await editor.GetAsync(content)).StatusCode);

        // the right taken, the library read-only, the account switched off: 403; the photo in the trash: 404
        async Task<string> BothAsync(HttpStatusCode status)
        {
            await RefusedAsync(await editor.GetAsync(content), status);
            return await RefusedAsync(await editor.PutAsync(save, Body(Edited("#101010-#f0f0f0"))), status);
        }

        await WithDbAsync(db => db.StorageAccess.Where(a => a.UserId == _anna.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.Role, AccessRole.Viewer)));
        await BothAsync(HttpStatusCode.Forbidden);
        await WithDbAsync(db => db.StorageAccess.Where(a => a.UserId == _anna.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.Role, AccessRole.Editor)));
        await WithDbAsync(db => db.Storages.Where(s => s.Id == _storage.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.IsReadOnly, true)));
        await BothAsync(HttpStatusCode.Forbidden);
        Assert.False(await OffersPixelAsync(web, photo.Id));
        await WithDbAsync(db => db.Storages.Where(s => s.Id == _storage.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.IsReadOnly, false)));
        await WithDbAsync(db => db.Users.Where(u => u.Id == _anna.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false)));
        await BothAsync(HttpStatusCode.Forbidden);
        await WithDbAsync(db => db.Users.Where(u => u.Id == _anna.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, true)));
        Assert.Equal(HttpStatusCode.OK, (await editor.GetAsync(content)).StatusCode);
        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/media/trash", new { ids = new[] { photo.Id } }, Json)).IsSuccessStatusCode);
        await BothAsync(HttpStatusCode.NotFound);
        Assert.Equal(["IMG_2047.JPG"], FilesOf(Summer));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "data", "tmp")));
    }

    [DbFact]
    public async Task An_app_reads_a_photo_as_it_is_shown_and_sends_its_copy()
    {
        using var api = Client(await SignInAsync(_anna));
        using var ben = Client(await SignInAsync(_ben));
        using var carl = Client(await SignInAsync(_carl));
        using (var tiff = new MagickImage("plasma:#40c0ff-#c04000", 900, 600))
        {
            tiff.Orientation = Orientation.RightTop;
            tiff.Write(Path.Combine(Photos, Harz, "Scan.tif"), MagickFormat.Tiff);
            tiff.Orientation = Orientation.Undefined;
            tiff.Write(Path.Combine(Photos, Harz, "Karte.webp"), MagickFormat.WebP);
        }

        await File.WriteAllBytesAsync(Path.Combine(Photos, Harz, "CLIP.MOV"), [.. "....ftypqt  "u8.ToArray(), .. new byte[900]]);
        await ScanAsync();
        var photo = await MediaAsync(api, "P1050101.JPG");
        string Developed(string id) => $"libraries/{Library}/media/{id}/developed";
        string Send(string id, string? copy = null) => $"libraries/{Library}/media/{id}/edited" + (copy is null ? "" : "?copy=" + copy);

        // without a development the file itself, for a Viewer too; the version of the picture is its ETag
        var plain = await ben.GetAsync(Developed(photo.Id));
        Assert.Equal((HttpStatusCode.OK, "image/jpeg", $"\"{photo.PictureVersion}\""), (plain.StatusCode, plain.Content.Headers.ContentType?.MediaType, plain.Headers.ETag?.Tag));
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(Photos, Harz, "P1050101.JPG")), await plain.Content.ReadAsByteArrayAsync());
        using (var again = new HttpRequestMessage(HttpMethod.Get, Developed(photo.Id)))
        {
            again.Headers.IfNoneMatch.Add(plain.Headers.ETag!);
            Assert.Equal(HttpStatusCode.NotModified, (await api.SendAsync(again)).StatusCode);
        }

        // developed: a JPEG in full size with the turn and the crop, under another version
        var developed = await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody("""{"rotation":1,"cropRight":0.5,"grayscale":true}""")));
        var made = await api.GetAsync(Developed(photo.Id));
        Assert.Equal(("image/jpeg", $"\"{developed.PictureVersion}\""), (made.Content.Headers.ContentType?.MediaType, made.Headers.ETag?.Tag));
        Assert.NotEqual(photo.PictureVersion, developed.PictureVersion);
        using (var image = new MagickImage(await made.Content.ReadAsByteArrayAsync()))
        {
            Assert.Equal((240u, 640u), (image.Width, image.Height));
            Assert.Equal(95u, image.Quality);
        }

        // a TIFF comes as a JPEG, upright and whole; a WebP as it is; a video not at all
        var scan = await api.GetAsync(Developed((await MediaAsync(api, "Scan.tif")).Id));
        Assert.Equal("image/jpeg", scan.Content.Headers.ContentType?.MediaType);
        using (var image = new MagickImage(await scan.Content.ReadAsByteArrayAsync()))
        {
            Assert.Equal((600u, 900u), (image.Width, image.Height));
        }

        Assert.Equal("image/webp", (await api.GetAsync(Developed((await MediaAsync(api, "Karte.webp")).Id))).Content.Headers.ContentType?.MediaType);
        var video = await MediaAsync(api, "CLIP.MOV");
        await ErrorAsync(await api.GetAsync(Developed(video.Id)), HttpStatusCode.NotFound);
        await ErrorAsync(await api.PostAsync(Send(video.Id), Body(Edited("#101010-#f0f0f0"))), HttpStatusCode.NotFound);
        await ErrorAsync(await api.GetAsync(Developed("999999")), HttpStatusCode.NotFound);
        await ErrorAsync(await carl.GetAsync(Developed(photo.Id)), HttpStatusCode.NotFound);

        // the copy: a Viewer may not; without the development, the names in German
        await ErrorAsync(await ben.PostAsync(Send(photo.Id), Body(Edited("#101010-#f0f0f0"))), HttpStatusCode.Forbidden);
        await ErrorAsync(await carl.PostAsync(Send(photo.Id), Body(Edited("#101010-#f0f0f0"))), HttpStatusCode.NotFound);
        Assert.Equal("file", (await ErrorAsync(await api.PostAsync(Send(photo.Id), Body("no picture"u8.ToArray())), HttpStatusCode.BadRequest)).Field);
        var copy = await ReadAsync<MediaDto>(await api.PostAsync(Send(photo.Id), Body(Edited("#101010-#f0f0f0", MagickFormat.Png), "image/png")));
        Assert.Equal(("P1050101 (bearbeitet).png", Harz, 640, 480, photo.TakenDate), (copy.FileName, copy.AlbumPath, copy.Width, copy.Height, copy.TakenDate));
        Assert.Null(copy.Develop);

        // the copy made before, named: replaced; anything else that is no copy of this photo: never touched, a new one
        var replaced = await ReadAsync<MediaDto>(await api.PostAsync(Send(photo.Id, copy.Id), Body(Edited("#ff1010-#f0f0f0", MagickFormat.Png, 300, 200), "image/png")));
        Assert.Equal((copy.Id, copy.FileName, 300), (replaced.Id, replaced.FileName, replaced.Width));
        var neighbour = await MediaAsync(api, "IMG_2041.JPG");
        var untouched = await File.ReadAllBytesAsync(Path.Combine(Photos, Summer, "IMG_2041.JPG"));
        foreach (var (stranger, number) in new[] { (photo.Id, 2), (neighbour.Id, 3), ("999999", 4), ("x", 5) })
        {
            var another = await ReadAsync<MediaDto>(await api.PostAsync(Send(photo.Id, stranger), Body(Edited("#1010ff-#f0f0f0", MagickFormat.Png), "image/png")));
            Assert.Equal(($"P1050101 (bearbeitet) ({number}).png", Harz), (another.FileName, another.AlbumPath));
        }

        // a copy of one photo is none of another: it stays, whoever names it
        var ofNeighbour = await ReadAsync<MediaDto>(await api.PostAsync(Send(neighbour.Id, copy.Id), Body(Edited("#1010ff-#f0f0f0"))));
        Assert.Equal(("IMG_2041 (bearbeitet).jpg", Summer), (ofNeighbour.FileName, ofNeighbour.AlbumPath));
        Assert.Equal(replaced.PictureVersion, (await MediaAsync(api, copy.FileName)).PictureVersion);
        Assert.Equal(untouched, await File.ReadAllBytesAsync(Path.Combine(Photos, Summer, "IMG_2041.JPG")));

        // two first saves of a session at once make one copy
        ConnectPixel();
        using var web = await LiveAsync(_anna);
        var session = await OpenInPixelAsync(web, neighbour.Id);
        using var editor = EditorOf(session);
        var twice = await Task.WhenAll(new[] { "#aa0000-#00aa00", "#0000aa-#aaaa00" }.Select(async colours =>
            await SavedAsync(await editor.PutAsync(session.GetProperty("saveUrl").GetString(), Body(Edited(colours))))));
        Assert.Equal(("IMG_2041 (bearbeitet) (2).jpg", twice[0]), (twice[0].Name, twice[1]));
        Assert.Single(await WithDbAsync(db => db.EditedCopies.Where(c => c.Session != null).ToListAsync()));
    }
}
