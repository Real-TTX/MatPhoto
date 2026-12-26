using System.Net;
using System.Text.Json;
using ImageMagick;
using MatPhoto.Data;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Tests;

/// <summary>"Verbessern": the development with the looks, the drafts while somebody tries them, and the change of the web viewer.</summary>
public sealed partial class AppApiTests
{
    [DbFact]
    public async Task Improve_gives_the_development_with_the_looks_and_only_to_an_editor()
    {
        using var api = Client(await SignInAsync(_anna));
        Assert.True(Assert.Single(await ReadAsync<List<LibraryDto>>(await api.GetAsync("libraries"))).CanDevelop);
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody("""{"sky":40,"rotation":1}""")));

        var state = await ReadAsync<JsonElement>(await api.GetAsync($"libraries/{Library}/media/{photo.Id}/develop"));
        var develop = state.GetProperty("develop");
        Assert.Equal((40, 1, 0, 1), (develop.GetProperty("sky").GetDouble(), develop.GetProperty("rotation").GetInt32(), develop.GetProperty("exposure").GetDouble(), develop.GetProperty("cropRight").GetDouble()));
        var looks = state.GetProperty("looks").EnumerateArray().ToList();
        Assert.Equal(["auto", "crisp", "dramatic-sky", "golden-hour", "clear-view", "cinema", "bw-classic"], looks.Select(l => l.GetProperty("key").GetString()));
        Assert.Equal("Automatisch", looks[0].GetProperty("name").GetString());
        Assert.Equal(60, looks[0].GetProperty("develop").GetProperty("enhance").GetDouble());

        // a Viewer of the library sees the photo and changes nothing: no page, no draft; somebody else sees nothing at all
        using var viewer = Client(await SignInAsync(_ben));
        Assert.False(Assert.Single(await ReadAsync<List<LibraryDto>>(await viewer.GetAsync("libraries"))).CanDevelop);
        await ErrorAsync(await viewer.GetAsync($"libraries/{Library}/media/{photo.Id}/develop"), HttpStatusCode.Forbidden);
        await ErrorAsync(await viewer.GetAsync($"libraries/{Library}/media/{photo.Id}/draft"), HttpStatusCode.Forbidden);
        using var stranger = Client(await SignInAsync(_carl));
        await ErrorAsync(await stranger.GetAsync($"libraries/{Library}/media/{photo.Id}/develop"), HttpStatusCode.NotFound);
        await ErrorAsync(await stranger.GetAsync($"libraries/{Library}/media/{photo.Id}/draft"), HttpStatusCode.NotFound);
        await ErrorAsync(await api.GetAsync($"libraries/{Library}/media/999999/draft"), HttpStatusCode.NotFound);
        await ErrorAsync(await api.GetAsync($"libraries/{Library}/media/abc/develop"), HttpStatusCode.NotFound);
    }

    [DbFact]
    public async Task A_draft_has_the_tone_asked_for_on_the_geometry_of_the_photo_and_is_stored_nowhere()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        var stored = await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody("""{"exposure":-2,"rotation":1,"cropRight":0.5}""")));
        async Task<HttpResponseMessage> DraftAsync(string? tone, int? edge = 320) =>
            await api.GetAsync($"libraries/{Library}/media/{photo.Id}/draft?edge={edge}" + (tone is null ? "" : "&s=" + Uri.EscapeDataString(tone)));

        // the turn and the crop of the photo (480 × 640, the left half: 240 × 640), the tone of the address alone – not the darker one that is stored
        var answer = await DraftAsync(null);
        Assert.Equal((HttpStatusCode.OK, "image/jpeg", true), (answer.StatusCode, answer.Content.Headers.ContentType?.MediaType, answer.Headers.CacheControl?.NoStore));
        using var plain = new MagickImage(await answer.Content.ReadAsByteArrayAsync());
        Assert.Equal((120u, 320u), (plain.Width, plain.Height));
        using var darker = new MagickImage(await (await DraftAsync("""{"exposure":-2,"rotation":2,"cropRight":0.1}""")).Content.ReadAsByteArrayAsync());
        Assert.Equal((120u, 320u), (darker.Width, darker.Height));
        using var gray = new MagickImage(await (await DraftAsync("""{"grayscale":true}""")).Content.ReadAsByteArrayAsync());
        static double Light(MagickImage image) => image.Statistics().Composite().Mean;
        Assert.True(Light(darker) < Light(plain) * 0.8, $"{Light(darker)} < {Light(plain)}");
        using (var pixels = gray.GetPixels())
        {
            var pixel = pixels.GetPixel(60, 160).ToColor()!;
            Assert.True(Math.Abs(pixel.R - pixel.G) <= 2 && Math.Abs(pixel.G - pixel.B) <= 2);
        }

        // never larger than the preview, whatever is asked for
        using var large = new MagickImage(await (await DraftAsync(null, 99999)).Content.ReadAsByteArrayAsync());
        Assert.Equal((240u, 640u), (large.Width, large.Height));

        // what is no tone is refused
        foreach (var wrong in new[] { "{", "[1]", """{"sky":"viel"}""", """{"sky":1,"Sky":2}""", """{"\uDC00":0}""", "{\"sky\":" + new string(' ', 4100) + "1}" })
        {
            Assert.Equal("s", (await ErrorAsync(await DraftAsync(wrong), HttpStatusCode.BadRequest)).Field);
        }

        // trying changed nothing
        var after = await MediaAsync(api, "IMG_2041.JPG");
        Assert.Equal((stored.Develop, stored.Version, stored.PictureVersion), (after.Develop, after.Version, after.PictureVersion));
    }

    [DbFact]
    public async Task The_web_viewer_improves_a_photo_with_the_values_that_changed()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "IMG_2047.JPG");
        await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody("""{"contrast":15,"rotation":1}""")));

        using var web = await WebAsync(_anna);
        var token = System.Text.RegularExpressions.Regex.Match(await web.GetStringAsync("/Photos"), "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        async Task<HttpResponseMessage> SaveAsync(HttpClient client, string body, string? antiforgery)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/live/media/{photo.Id}/develop") { Content = JsonBody(body) };
            if (antiforgery is not null)
            {
                request.Headers.Add("RequestVerificationToken", antiforgery);
            }

            return await client.SendAsync(request);
        }

        var before = JsonDocument.Parse(await web.GetStringAsync($"/live/media/{photo.Id}")).RootElement;
        Assert.True(before.GetProperty("canDevelop").GetBoolean());
        Assert.Equal(15, JsonDocument.Parse(await web.GetStringAsync($"/live/media/{photo.Id}/develop")).RootElement.GetProperty("develop").GetProperty("contrast").GetDouble());
        Assert.Equal(HttpStatusCode.OK, (await web.GetAsync($"/media/{photo.Id}/draft?edge=240&s=%7B%22sky%22%3A50%7D")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await web.GetAsync($"/media/{photo.Id}/draft?s=x")).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await SaveAsync(web, """{"sky":50}""", null)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SaveAsync(web, """{"sky":"viel"}""", token)).StatusCode);
        var saved = await SaveAsync(web, """{"sky":50,"exposure":0.35}""", token);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var detail = JsonDocument.Parse(await saved.Content.ReadAsStringAsync()).RootElement;
        Assert.True(detail.GetProperty("developed").GetBoolean());
        Assert.NotEqual(before.GetProperty("hash").GetString(), detail.GetProperty("hash").GetString());

        // the values left out stay
        var develop = (await MediaAsync(api, "IMG_2047.JPG")).Develop!;
        Assert.Equal((50, 0.35, 15, 1), (develop.Sky, develop.Exposure, develop.Contrast, develop.Rotation));

        // a Viewer sees the photo without the button and is refused; a photo of another library is not there
        using var viewer = await WebAsync(_ben);
        Assert.False(JsonDocument.Parse(await viewer.GetStringAsync($"/live/media/{photo.Id}")).RootElement.GetProperty("canDevelop").GetBoolean());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await viewer.GetAsync($"/live/media/{photo.Id}/develop")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/media/{photo.Id}/draft")).StatusCode);
        using var stranger = await WebAsync(_carl);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/live/media/{photo.Id}/develop")).StatusCode);

        // a video has its own edit mode
        await WithDbAsync(db => db.Media.Where(m => m.Id == long.Parse(photo.Id, System.Globalization.CultureInfo.InvariantCulture)).ExecuteUpdateAsync(s => s.SetProperty(m => m.Type, MediaType.Video)));
        await ErrorAsync(await api.GetAsync($"libraries/{Library}/media/{photo.Id}/develop"), HttpStatusCode.BadRequest);
        await ErrorAsync(await api.GetAsync($"libraries/{Library}/media/{photo.Id}/draft"), HttpStatusCode.BadRequest);
    }
}
