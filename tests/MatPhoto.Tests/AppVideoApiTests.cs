using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MatPhoto.Data;
using MatPhoto.Services.Apps;
using MatPhoto.Services.Library;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MatPhoto.Tests;

/// <summary>
/// The videos of the API for apps against their contract (ThixPhoto's docs/MATPHOTO-API.md "Videos", read with the shapes ThixPhoto's client reads): a video has
/// <c>durationMs</c> and <c>video</c> (its facts, its edit, its play) and no <c>develop</c>, a photo neither; <c>PUT …/video</c> merges (left out keeps, null clears
/// the end and the cover picture, the refusals with their field, 403 for a Viewer, 404 for another person, 400 for a photo); <c>PUT …/develop</c> of a video is
/// 400; the version changes with an edit and the change feed carries it, the picture version only when the tile changes (not with the sound); <c>play</c> and
/// <c>render</c> with 200, 202 and the edited MP4.
/// </summary>
public sealed class AppVideoApiTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    private sealed record DeviceStart(string DeviceCode, string UserCode);

    private sealed record DeviceToken(string Token);

    private sealed record VideoDto(int? DurationMs, int Width, int Height, double? FrameRate, string? VideoCodec, string? AudioCodec, int TrimStartMs, int? TrimEndMs,
        int? PosterTimeMs, bool Mute, int Rotation, bool FlipHorizontal, string Play);

    private sealed record MediaDto(string Id, string FileName, string Kind, int Width, int Height, JsonElement? Develop, string Version, string PictureVersion, int? DurationMs,
        VideoDto? Video);

    private sealed record MediaPage(IReadOnlyList<MediaDto> Items, string? Next, long Revision);

    private sealed record Changes(IReadOnlyList<MediaDto> Items, long Revision);

    private sealed record Error(string Message, string? Field);

    private const string Album = "2024/2024.07.14 Sommer";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "matphoto-tests", "appvideo-" + Guid.NewGuid().ToString("N")[..12]);
    private TestDatabase? _database;
    private WebApplicationFactory<Program>? _factory;
    private Storage _storage = null!;
    private User _anna = null!;
    private User _ben = null!;
    private User _carl = null!;

    private string Photos => Path.Combine(_root, "photos");

    private string Library => _storage.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public async Task InitializeAsync()
    {
        if (new VideoDbFactAttribute().Skip is not null)
        {
            return;
        }

        _database = await TestDatabase.CreateAsync();
        Directory.CreateDirectory(Path.Combine(Photos, Album));
        File.Copy(VideoFixtures.Path("h264-aac.mov"), Path.Combine(Photos, Album, "MVI_0001.MOV"));
        File.Copy(VideoFixtures.Path("h263-amr.3gp"), Path.Combine(Photos, Album, "CLIP0001.3GP"));
        using (var image = new ImageMagick.MagickImage("plasma:#ff8040-#2040a0", 320, 240))
        {
            image.Write(Path.Combine(Photos, Album, "IMG_2041.JPG"));
        }

        var db = _database.Db;
        _anna = await _database.AddUserAsync("Anna");
        _ben = await _database.AddUserAsync("Ben");
        _carl = await _database.AddUserAsync("Carl");
        _storage = new Storage { Name = "Familie", Kind = StorageKind.Local, RootPath = Photos, ForEveryone = false, IsLibrary = true };
        db.Storages.Add(_storage);
        await db.SaveChangesAsync();
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = _storage.Id, UserId = _anna.Id, Role = AccessRole.Editor });
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = _storage.Id, UserId = _ben.Id, Role = AccessRole.Viewer });
        await db.SaveChangesAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.UseEnvironment("Development");
            web.UseSetting("ConnectionStrings:Default", db.Database.GetConnectionString());
            web.UseSetting("DataDirectory", Path.Combine(_root, "data"));
            web.UseSetting("Logging:LogLevel:Default", "Warning");
            web.ConfigureTestServices(services => services.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>());
        });
        var progress = await _factory.Services.GetRequiredService<LibraryScanner>().ScanAsync(_storage.Id, CancellationToken.None);
        Assert.Equal("done", progress.Phase);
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

    private HttpClient Client(string? token = null)
    {
        var client = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("http://localhost/api/apps/v1/") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private async Task<string> SignInAsync(User user)
    {
        using var api = Client();
        var start = await ReadAsync<DeviceStart>(await api.PostAsJsonAsync("device/start", new { client = "thixphoto", deviceName = "ThixPhoto" }, Json));
        using (var scope = _factory!.Services.CreateScope())
        {
            Assert.True(await AppAccess.ConfirmAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), user.Id, start.UserCode, true));
        }

        return (await ReadAsync<DeviceToken>(await api.PostAsJsonAsync("device/poll", new { deviceCode = start.DeviceCode }, Json))).Token;
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<T>(body, Json)!;
    }

    private static async Task<Error> ErrorAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{(int)response.StatusCode} instead of {(int)expected}: {body}");
        return JsonSerializer.Deserialize<Error>(body, Json)!;
    }

    private async Task<MediaDto> MediaAsync(HttpClient api, string fileName)
        => (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media?limit=500"))).Items.Single(m => m.FileName == fileName);

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [VideoDbFact]
    public async Task A_video_has_its_length_its_facts_its_edit_and_its_play_and_no_develop()
    {
        using var api = Client(await SignInAsync(_anna));
        var mov = await MediaAsync(api, "MVI_0001.MOV");
        Assert.Equal(("video", 3000, (JsonElement?)null), (mov.Kind, mov.DurationMs, mov.Develop is { ValueKind: JsonValueKind.Null } ? null : mov.Develop));
        Assert.Equal(new VideoDto(3000, 320, 180, 25, "h264", "aac", 0, null, null, false, 0, false, "direct"), mov.Video);
        var clip = await MediaAsync(api, "CLIP0001.3GP");
        Assert.Equal(("h263", "amr_nb", "pending"), (clip.Video!.VideoCodec, clip.Video.AudioCodec, clip.Video.Play));
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        Assert.Equal(((int?)null, (VideoDto?)null), (photo.DurationMs, photo.Video));
    }

    [VideoDbFact]
    public async Task An_edit_merges_clears_refuses_and_travels_through_the_change_feed()
    {
        using var api = Client(await SignInAsync(_anna));
        var mov = await MediaAsync(api, "MVI_0001.MOV");
        var revision = (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media?limit=500"))).Revision;
        var url = $"libraries/{Library}/media/{mov.Id}/video";

        var edited = await ReadAsync<MediaDto>(await api.PutAsync(url, Body("""{ "trimStartMs": 1000, "trimEndMs": 2500, "posterTimeMs": 1500, "rotation": 1 }""")));
        Assert.Equal(new VideoDto(3000, 320, 180, 25, "h264", "aac", 1000, 2500, 1500, false, 1, false, "direct"), edited.Video);
        Assert.NotEqual(mov.Version, edited.Version);
        Assert.NotEqual(mov.PictureVersion, edited.PictureVersion);
        Assert.Contains((await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"))).Items, m => m.Id == mov.Id && m.Video!.TrimStartMs == 1000);

        // the sound alone: another version, the same picture; left out keeps
        var muted = await ReadAsync<MediaDto>(await api.PutAsync(url, Body("""{ "mute": true }""")));
        Assert.Equal((1000, 2500, 1500, true, 1), (muted.Video!.TrimStartMs, muted.Video.TrimEndMs, muted.Video.PosterTimeMs, muted.Video.Mute, muted.Video.Rotation));
        Assert.NotEqual(edited.Version, muted.Version);
        Assert.Equal(edited.PictureVersion, muted.PictureVersion);

        // null clears the end and the poster
        var cleared = await ReadAsync<MediaDto>(await api.PutAsync(url, Body("""{ "trimEndMs": null, "posterTimeMs": null }""")));
        Assert.Equal((1000, (int?)null, (int?)null), (cleared.Video!.TrimStartMs, cleared.Video.TrimEndMs, cleared.Video.PosterTimeMs));
        var sidecar = await File.ReadAllTextAsync(Path.Combine(Photos, Album, "MVI_0001.MOV.xmp"));
        Assert.DoesNotContain("TrimEnd", sidecar);
        Assert.Contains("thixphoto:TrimStart=\"1\"", sidecar);

        // the refusals, with their field
        Assert.Equal("trimEndMs", (await ErrorAsync(await api.PutAsync(url, Body("""{ "trimEndMs": 1050 }""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("trimStartMs", (await ErrorAsync(await api.PutAsync(url, Body("""{ "trimStartMs": null }""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("rotation", (await ErrorAsync(await api.PutAsync(url, Body("""{ "rotation": 5 }""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("mute", (await ErrorAsync(await api.PutAsync(url, Body("""{ "mute": "yes" }""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("posterTimeMs", (await ErrorAsync(await api.PutAsync(url, Body("""{ "posterTimeMs": 1, "posterTimeMs": 2 }""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("Das Ende muss mindestens 0,1 s nach dem Anfang liegen.", (await ErrorAsync(await api.PutAsync(url, Body("""{ "trimEndMs": 1050 }""")), HttpStatusCode.BadRequest)).Message);
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        Assert.Equal("video", (await ErrorAsync(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/video", Body("""{ "mute": true }""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("develop", (await ErrorAsync(await api.PutAsync($"libraries/{Library}/media/{mov.Id}/develop", Body("""{ "exposure": 1 }""")), HttpStatusCode.BadRequest)).Field);

        // a Viewer may look, not edit; another person does not find it
        using var ben = Client(await SignInAsync(_ben));
        await ErrorAsync(await ben.PutAsync(url, Body("""{ "mute": false }""")), HttpStatusCode.Forbidden);
        using var carl = Client(await SignInAsync(_carl));
        await ErrorAsync(await carl.PutAsync(url, Body("""{ "mute": false }""")), HttpStatusCode.NotFound);
    }

    [VideoDbFact]
    public async Task Play_and_render_answer_the_file_or_how_far_it_is()
    {
        using var api = Client(await SignInAsync(_ben));
        var mov = await MediaAsync(api, "MVI_0001.MOV");
        var play = await api.GetAsync($"libraries/{Library}/media/{mov.Id}/play");
        Assert.Equal(HttpStatusCode.OK, play.StatusCode);
        Assert.Equal("original", Assert.Single(play.Headers.GetValues(VideoEndpoints.PlayHeader)));
        var head = await api.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"libraries/{Library}/media/{mov.Id}/play"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        var clip = await MediaAsync(api, "CLIP0001.3GP");
        var waiting = await api.GetAsync($"libraries/{Library}/media/{clip.Id}/play");
        Assert.Equal(HttpStatusCode.Accepted, waiting.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(2), waiting.Headers.RetryAfter?.Delta);

        // a video only some devices play (HEVC): the original, and with r=1 – the app could not play it – a rendition of it
        using (var scope = _factory!.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Media.Where(m => m.FileName == "MVI_0001.MOV")
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayMode, PlayMode.Browser));
        }

        play = await api.GetAsync($"libraries/{Library}/media/{mov.Id}/play");
        Assert.Equal((HttpStatusCode.OK, "original"), (play.StatusCode, Assert.Single(play.Headers.GetValues(VideoEndpoints.PlayHeader))));
        Assert.Equal(HttpStatusCode.Accepted, (await api.GetAsync($"libraries/{Library}/media/{mov.Id}/play?r=1")).StatusCode);
        await _factory!.Services.GetRequiredService<VideoWorker>().MakeAsync(long.Parse(mov.Id, System.Globalization.CultureInfo.InvariantCulture), CacheKind.Play, CancellationToken.None);
        play = await api.GetAsync($"libraries/{Library}/media/{mov.Id}/play?r=1");
        Assert.Equal((HttpStatusCode.OK, "rendition"), (play.StatusCode, Assert.Single(play.Headers.GetValues(VideoEndpoints.PlayHeader))));

        var photo = await MediaAsync(api, "IMG_2041.JPG");
        await ErrorAsync(await api.GetAsync($"libraries/{Library}/media/{photo.Id}/play"), HttpStatusCode.NotFound);
        await ErrorAsync(await api.GetAsync($"libraries/{Library}/media/{photo.Id}/render"), HttpStatusCode.NotFound);

        // the render (a Viewer may download it): 202, then the MP4 named as edited
        using var anna = Client(await SignInAsync(_anna));
        await ReadAsync<MediaDto>(await anna.PutAsync($"libraries/{Library}/media/{mov.Id}/video", Body("""{ "trimStartMs": 500, "trimEndMs": 1500, "mute": true }""")));
        Assert.Equal(HttpStatusCode.Accepted, (await api.GetAsync($"libraries/{Library}/media/{mov.Id}/render")).StatusCode);
        await _factory!.Services.GetRequiredService<VideoWorker>().MakeAsync(long.Parse(mov.Id, System.Globalization.CultureInfo.InvariantCulture), CacheKind.Render, CancellationToken.None);
        var render = await api.GetAsync($"libraries/{Library}/media/{mov.Id}/render");
        Assert.Equal(HttpStatusCode.OK, render.StatusCode);
        Assert.Equal("video/mp4", render.Content.Headers.ContentType?.MediaType);
        Assert.Contains("bearbeitet", render.Content.Headers.ContentDisposition?.FileNameStar ?? render.Content.Headers.ContentDisposition?.FileName ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);
    }
}
