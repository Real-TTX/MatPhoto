using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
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

/// <summary>A test that needs PostgreSQL and a real ffmpeg (both: see <see cref="DbFactAttribute"/> and <see cref="FfmpegFactAttribute"/>).</summary>
public sealed class VideoDbFactAttribute : FactAttribute
{
    public VideoDbFactAttribute()
    {
        Skip = new DbFactAttribute().Skip ?? new FfmpegFactAttribute().Skip;
    }
}

/// <summary>
/// The play of the videos against a real PostgreSQL and a real ffmpeg, MatPhoto in memory without its background services (the tests run the worker when they mean
/// to): the scan decides the way of each video, the worker makes each rendition once (two records of one file share it), a changed file is made again, a remote
/// video is probed from its ends and copied whole only to be converted (and the copy goes), a storage that fails leaves the video waiting, ffmpeg failing marks it
/// failed until an administrator retries it, the play of a shared link (ranges, HEAD that starts nothing, 202 while it is made, 422), the cache kept to its size
/// without a rendition played within a day and free of renditions no record has.
/// </summary>
public sealed class VideoDbTests : IAsyncLifetime
{
    private const string Handy = "2008.05.01 Handy";
    private const string Urlaub = "2012.07.14 Urlaub";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "matphoto-tests", "video-" + Guid.NewGuid().ToString("N")[..12]);
    private TestDatabase? _database;
    private WebApplicationFactory<Program>? _factory;
    private Storage _storage = null!;
    private User _anna = null!;

    private string Photos => Path.Combine(_root, "photos");

    private string Data => Path.Combine(_root, "data");

    public async Task InitializeAsync()
    {
        if (new VideoDbFactAttribute().Skip is not null)
        {
            return;
        }

        _database = await TestDatabase.CreateAsync();
        var at = new DateTime(2008, 5, 1, 10, 0, 0, DateTimeKind.Utc);
        Put("h263-amr.3gp", Handy, "CLIP0001.3GP", at);
        Put("h263v1-sar1211.3gp", Handy, "CLIP0002.3GP", at.AddMinutes(1));
        Put("mjpeg-pcm.avi", Handy, "MOV0001.AVI", at.AddMinutes(2));
        Put("h264-aac.mov", Urlaub, "MVI_0001.MOV", at.AddYears(4));

        // the same clip copied into another album, with its time: one rendition for both
        Put("h263-amr.3gp", Urlaub, "CLIP0001.3GP", at);

        var db = _database.Db;
        _anna = await _database.AddUserAsync("Anna");
        _storage = new Storage { Name = "NAS", Kind = StorageKind.Local, RootPath = Photos, ForEveryone = false, IsLibrary = true };
        db.Storages.Add(_storage);
        await db.SaveChangesAsync();
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = _storage.Id, UserId = _anna.Id, Role = AccessRole.Editor });
        await db.SaveChangesAsync();

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.UseEnvironment("Development");
            web.UseSetting("ConnectionStrings:Default", db.Database.GetConnectionString());
            web.UseSetting("DataDirectory", Data);
            web.UseSetting("Logging:LogLevel:Default", "Warning");
            web.ConfigureTestServices(services => services.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>());
        });
        await ScanAsync();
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

    private void Put(string fixture, string album, string name, DateTime modified)
    {
        var file = Path.Combine(Photos, album, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.Copy(VideoFixtures.Path(fixture), file, overwrite: true);
        File.SetLastWriteTimeUtc(file, modified);
    }

    private async Task ScanAsync()
    {
        var progress = await _factory!.Services.GetRequiredService<LibraryScanner>().ScanAsync(_storage.Id, CancellationToken.None);
        Assert.Equal("done", progress.Phase);
        Assert.True(progress.Failed == 0 && progress.Indexed == progress.ToIndex, $"{progress.Result} indexed {progress.Indexed} of {progress.ToIndex}");
    }

    private VideoWorker Worker => _factory!.Services.GetRequiredService<VideoWorker>();

    private async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        using var scope = _factory!.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task<Media> RecordAsync(string album, string name)
        => WithDbAsync(db => db.Media.AsNoTracking().SingleAsync(m => m.Path == album + "/" + name));

    /// <summary>Runs the background lane until it has nothing left to do; answers the jobs of renditions and probes (the pictures of the timelines not counted).</summary>
    private async Task<int> PrepareAllAsync()
    {
        var jobs = 0;
        var all = 0;
        while (await Worker.BackgroundStepAsync(CancellationToken.None) is { } kind)
        {
            Assert.True(++all < 30, "the background lane never ends");
            jobs += kind == CacheKind.Strip ? 0 : 1;
        }

        return jobs;
    }

    private async Task SetAsync(SettingsChange change)
    {
        using var scope = _factory!.Services.CreateScope();
        Assert.Null(await scope.ServiceProvider.GetRequiredService<InstanceService>().SaveSettingsAsync(change));
    }

    private async Task<string> ShareAsync(string album, bool download = false)
    {
        var token = await WithDbAsync(async db =>
        {
            var a = await db.Albums.SingleAsync(x => x.Path == album);
            var created = await ShareService.CreateAsync(db, _anna.Id, new ShareTarget(true, a.Id, a.Name), new ShareInput(null, null, null, download), DateOnly.FromDateTime(DateTime.Today));
            return (await ShareService.GetAsync(db, _anna.Id, false, created.Id!.Value))!.Token;
        });
        return token;
    }

    private HttpClient Web() => _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <summary>The names in the ZIP of a link.</summary>
    private static async Task<List<string>> ZipNamesAsync(HttpClient web, string token)
    {
        var zip = await web.GetAsync($"/s/{token}/zip");
        Assert.Equal(HttpStatusCode.OK, zip.StatusCode);
        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(await zip.Content.ReadAsByteArrayAsync()));
        return archive.Entries.Select(e => e.Name).ToList();
    }

    private string CacheFolder => Path.Combine(Data, "cache", "v");

    private int CacheFiles() => Directory.Exists(CacheFolder) ? Directory.EnumerateFiles(CacheFolder, "*.mp4", SearchOption.AllDirectories).Count() : 0;

    [VideoDbFact]
    public async Task The_scan_decides_the_way_of_each_video_and_the_worker_makes_each_rendition_once()
    {
        var clip = await RecordAsync(Handy, "CLIP0001.3GP");
        Assert.Equal((PlayMode.Transcode, PlayState.Pending, "amr_nb", 176, 144), (clip.PlayMode, clip.PlayState, clip.AudioCodec, clip.Width, clip.Height));
        var sar = await RecordAsync(Handy, "CLIP0002.3GP");
        Assert.Equal((PlayMode.Transcode, 192, 144), (sar.PlayMode, sar.Width, sar.Height));
        var mov = await RecordAsync(Urlaub, "MVI_0001.MOV");
        Assert.Equal((PlayMode.Direct, PlayState.None), (mov.PlayMode, mov.PlayState));
        Assert.StartsWith("avc1.6400", mov.PlayCodecs);
        Assert.Equal((PlayMode.Transcode, PlayState.Pending), ((await RecordAsync(Handy, "MOV0001.AVI")).PlayMode, (await RecordAsync(Handy, "MOV0001.AVI")).PlayState));

        // three files to convert (the clip of both albums is one file); the MOV plays as it is
        Assert.Equal(3, await PrepareAllAsync());
        Assert.Equal(3, CacheFiles());
        var twice = await WithDbAsync(db => db.Media.AsNoTracking().Where(m => m.FileName == "CLIP0001.3GP").ToListAsync());
        Assert.Equal(2, twice.Count);
        Assert.All(twice, m => Assert.Equal(PlayState.Ready, m.PlayState));
        Assert.Single(twice.Select(m => m.PlayBytes).Distinct());
        Assert.True(twice[0].PlayBytes > 0);
        Assert.Equal(PlayState.None, (await RecordAsync(Urlaub, "MVI_0001.MOV")).PlayState);
        Assert.Equal(4, (await WithDbAsync(db => VideoService.StatusAsync(db))).Ready);

        // made in the background, never played: no use noted
        Assert.All(twice, m => Assert.Null(m.PlayUsedDate));

        // a record of the file probed again (as after an older version) takes the rendition over: the ready one is neither reset nor made again over itself
        var file = Path.Combine(CacheFolder, VideoCache.KeyOf(twice[0])[..2], VideoCache.KeyOf(twice[0]) + ".mp4");
        var written = File.GetLastWriteTimeUtc(file);
        var copy = twice.Single(m => m.Path.StartsWith(Urlaub, StringComparison.Ordinal));
        await WithDbAsync(db => db.Media.Where(m => m.Id == copy.Id).ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayMode, PlayMode.Unknown).SetProperty(m => m.PlayState, PlayState.Pending)));
        Assert.Equal(CacheKind.Play, await Worker.BackgroundStepAsync(CancellationToken.None));
        Assert.Equal(PlayState.Ready, (await RecordAsync(Handy, "CLIP0001.3GP")).PlayState);
        Assert.Equal((PlayMode.Transcode, PlayState.Pending), ((await RecordAsync(Urlaub, "CLIP0001.3GP")).PlayMode, (await RecordAsync(Urlaub, "CLIP0001.3GP")).PlayState));
        Assert.Equal(1, await PrepareAllAsync());
        Assert.Equal(PlayState.Ready, (await RecordAsync(Urlaub, "CLIP0001.3GP")).PlayState);
        Assert.Equal(written, File.GetLastWriteTimeUtc(file));
        await Worker.MakeAsync(copy.Id, forced: false, CancellationToken.None);
        Assert.Equal(written, File.GetLastWriteTimeUtc(file));

        // the file changes: made again
        Put("h263-amr.3gp", Handy, "CLIP0002.3GP", new DateTime(2009, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await ScanAsync();
        var changed = await RecordAsync(Handy, "CLIP0002.3GP");
        Assert.Equal((PlayState.Pending, (long?)null, 176), (changed.PlayState, changed.PlayBytes, changed.Width));
        Assert.Equal(1, await PrepareAllAsync());
        Assert.Equal(PlayState.Ready, (await RecordAsync(Handy, "CLIP0002.3GP")).PlayState);
    }

    [VideoDbFact]
    public async Task A_shared_link_plays_with_ranges_a_HEAD_starts_nothing_and_a_GET_asks_for_the_rendition()
    {
        var token = await ShareAsync(Handy);
        var clip = await RecordAsync(Handy, "CLIP0001.3GP");
        using var web = Web();
        var play = $"/s/{token}/media/{clip.Id}/play";

        // looking does not start the work (a preview of the link)
        var head = await web.SendAsync(new HttpRequestMessage(HttpMethod.Head, play));
        Assert.Equal(HttpStatusCode.Accepted, head.StatusCode);
        Assert.Null(Worker.ProgressOf(clip));

        // asking does: 202 with how far it is
        var asked = await web.GetAsync(play);
        Assert.Equal(HttpStatusCode.Accepted, asked.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(2), asked.Headers.RetryAfter?.Delta);
        using (var body = JsonDocument.Parse(await asked.Content.ReadAsStringAsync()))
        {
            Assert.Equal("pending", body.RootElement.GetProperty("state").GetString());
            Assert.Equal("queued", body.RootElement.GetProperty("phase").GetString());
        }

        Assert.NotNull(Worker.ProgressOf(clip));

        // made: the rendition with ranges, as a player asks for it
        await Worker.MakeAsync(clip.Id, forced: false, CancellationToken.None);
        var bytes = (await RecordAsync(Handy, "CLIP0001.3GP")).PlayBytes!.Value;
        var range = new HttpRequestMessage(HttpMethod.Get, play);
        range.Headers.Range = new RangeHeaderValue(0, 99);
        var part = await web.SendAsync(range);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal("rendition", Assert.Single(part.Headers.GetValues(VideoEndpoints.PlayHeader)));
        Assert.Equal($"bytes 0-99/{bytes}", part.Content.Headers.ContentRange?.ToString());
        Assert.Equal("video/mp4", part.Content.Headers.ContentType?.MediaType);
        Assert.Equal(100, (await part.Content.ReadAsByteArrayAsync()).Length);
        var whole = await web.SendAsync(new HttpRequestMessage(HttpMethod.Head, play));
        Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
        Assert.Equal(bytes, whole.Content.Headers.ContentLength);
        Assert.NotNull((await RecordAsync(Handy, "CLIP0001.3GP")).PlayUsedDate);

        // the viewer of the link learns the way
        using (var detail = JsonDocument.Parse(await web.GetStringAsync($"/s/{token}/live/media/{clip.Id}")))
        {
            var video = detail.RootElement.GetProperty("video");
            Assert.Equal("ready", video.GetProperty("play").GetProperty("state").GetString());
            Assert.Equal(play, video.GetProperty("play").GetProperty("url").GetString());
            Assert.Equal("amr_nb", video.GetProperty("audioCodec").GetString());
        }

        // a video of another album is not the link's
        var mov = await RecordAsync(Urlaub, "MVI_0001.MOV");
        Assert.Equal(HttpStatusCode.NotFound, (await web.GetAsync($"/s/{token}/media/{mov.Id}/play")).StatusCode);

        // a MOV with AAC plays as it is, as an MP4 (Firefox opens a MOV so), also without the right to download
        var other = await ShareAsync(Urlaub);
        var original = await web.GetAsync($"/s/{other}/media/{mov.Id}/play");
        Assert.Equal(HttpStatusCode.OK, original.StatusCode);
        Assert.Equal("original", Assert.Single(original.Headers.GetValues(VideoEndpoints.PlayHeader)));
        Assert.Equal("video/mp4", original.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new FileInfo(Path.Combine(Photos, Urlaub, "MVI_0001.MOV")).Length, (await original.Content.ReadAsByteArrayAsync()).Length);

        // a video every browser plays is never converted on request: ?r=1 gets the original too
        var forced = await web.GetAsync($"/s/{other}/media/{mov.Id}/play?r=1");
        Assert.Equal((HttpStatusCode.OK, "original"), (forced.StatusCode, Assert.Single(forced.Headers.GetValues(VideoEndpoints.PlayHeader))));
        Assert.Null(Worker.ProgressOf(mov));

        // one a browser may not know (HEVC …): a browser that cannot play it after all asks for a rendition (?r=1); the others keep the original
        await WithDbAsync(db => db.Media.Where(m => m.Id == mov.Id).ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayMode, PlayMode.Browser)));
        Assert.Equal(HttpStatusCode.Accepted, (await web.GetAsync($"/s/{other}/media/{mov.Id}/play?r=1")).StatusCode);
        await Worker.MakeAsync(mov.Id, forced: true, CancellationToken.None);
        var made = await web.GetAsync($"/s/{other}/media/{mov.Id}/play?r=1");
        Assert.Equal((HttpStatusCode.OK, "rendition"), (made.StatusCode, Assert.Single(made.Headers.GetValues(VideoEndpoints.PlayHeader))));
        var still = await web.GetAsync($"/s/{other}/media/{mov.Id}/play");
        Assert.Equal((HttpStatusCode.OK, "original"), (still.StatusCode, Assert.Single(still.Headers.GetValues(VideoEndpoints.PlayHeader))));

        // a video of before on a local storage is probed in the request: one every browser plays plays at once, without waiting for the worker
        await WithDbAsync(db => db.Media.Where(m => m.Id == mov.Id).ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayMode, PlayMode.Unknown)
            .SetProperty(m => m.PlayState, PlayState.Pending).SetProperty(m => m.PlayCodecs, (string?)null)));
        var probed = await web.GetAsync($"/s/{other}/media/{mov.Id}/play");
        Assert.Equal((HttpStatusCode.OK, "original"), (probed.StatusCode, Assert.Single(probed.Headers.GetValues(VideoEndpoints.PlayHeader))));
        Assert.Equal((PlayMode.Direct, PlayState.None), ((await RecordAsync(Urlaub, "MVI_0001.MOV")).PlayMode, (await RecordAsync(Urlaub, "MVI_0001.MOV")).PlayState));
    }

    [VideoDbFact]
    public async Task A_rendition_somebody_plays_counts_as_played_and_the_background_never_fills_the_cache_nor_makes_what_it_took_out()
    {
        // made for somebody who plays it: played now (a full cache takes the never played first); made in the background: never played
        var clip = await RecordAsync(Handy, "CLIP0001.3GP");
        await Worker.MakeAsync(clip.Id, forced: false, CancellationToken.None, origin: "u1");
        Assert.NotNull((await RecordAsync(Handy, "CLIP0001.3GP")).PlayUsedDate);

        // the cache is full (2 GB of 1): the background converts nothing more – it makes no room for itself – but still probes
        await WithDbAsync(db => db.Media.Where(m => m.FileName == "CLIP0001.3GP").ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayBytes, 2L * 1024 * 1024 * 1024)));
        await SetAsync(new SettingsChange(VideoCacheGb: 1));
        var mov = await RecordAsync(Urlaub, "MVI_0001.MOV");
        await WithDbAsync(db => db.Media.Where(m => m.Id == mov.Id).ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayMode, PlayMode.Unknown).SetProperty(m => m.PlayState, PlayState.Pending)));
        Assert.Equal(1, await PrepareAllAsync());
        Assert.Equal(PlayMode.Direct, (await RecordAsync(Urlaub, "MVI_0001.MOV")).PlayMode);
        Assert.Equal(PlayState.Pending, (await RecordAsync(Handy, "CLIP0002.3GP")).PlayState);
        Assert.Equal(PlayState.Ready, (await RecordAsync(Handy, "CLIP0001.3GP")).PlayState);

        // room again: the background makes the rest, as never played
        await WithDbAsync(db => db.Media.Where(m => m.FileName == "CLIP0001.3GP").ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayBytes, 1000L)));
        Assert.Equal(2, await PrepareAllAsync());
        var sar = await RecordAsync(Handy, "CLIP0002.3GP");
        Assert.Equal(PlayState.Ready, sar.PlayState);
        Assert.Null(sar.PlayUsedDate);

        // a full cache takes out the never played first, never the one just made for somebody, never one played within a day; what it took out the background
        // leaves (it is made again when it is played)
        var cache = _factory!.Services.GetRequiredService<VideoCache>();
        await WithDbAsync(db => VideoService.EvictAsync(db, cache, 1, keep: VideoCache.KeyOf(sar)));
        Assert.Equal(PlayState.Ready, (await RecordAsync(Handy, "CLIP0002.3GP")).PlayState);
        Assert.Equal(PlayState.Ready, (await RecordAsync(Handy, "CLIP0001.3GP")).PlayState);
        Assert.Equal(PlayState.Evicted, (await RecordAsync(Handy, "MOV0001.AVI")).PlayState);
        Assert.Equal(0, await PrepareAllAsync());
        var token = await ShareAsync(Handy);
        using var web = Web();
        var avi = await RecordAsync(Handy, "MOV0001.AVI");
        Assert.Equal(HttpStatusCode.Accepted, (await web.GetAsync($"/s/{token}/media/{avi.Id}/play")).StatusCode);
    }

    [VideoDbFact]
    public async Task A_video_that_cannot_be_converted_is_failed_with_its_reason_until_an_administrator_retries_it()
    {
        // not a video at all: the scan says so
        await File.WriteAllBytesAsync(Path.Combine(Photos, Handy, "BROKEN.3GP"), [.. Enumerable.Range(0, 5000).Select(i => (byte)(i * 7))]);
        await ScanAsync();
        var broken = await RecordAsync(Handy, "BROKEN.3GP");
        Assert.Equal((PlayMode.None, PlayState.Failed), (broken.PlayMode, broken.PlayState));
        Assert.False(string.IsNullOrEmpty(broken.PlayError));

        // ffmpeg cannot read the file when it converts it
        var avi = await RecordAsync(Handy, "MOV0001.AVI");
        await File.WriteAllBytesAsync(Path.Combine(Photos, Handy, "MOV0001.AVI"), new byte[4096]);
        File.SetLastWriteTimeUtc(Path.Combine(Photos, Handy, "MOV0001.AVI"), avi.FileModified);
        await WithDbAsync(db => db.Media.Where(m => m.Id == avi.Id).ExecuteUpdateAsync(u => u.SetProperty(m => m.Size, 4096L)));
        await Worker.MakeAsync(avi.Id, forced: false, CancellationToken.None);
        var failed = await RecordAsync(Handy, "MOV0001.AVI");
        Assert.Equal(PlayState.Failed, failed.PlayState);
        Assert.False(string.IsNullOrEmpty(failed.PlayError));

        var token = await ShareAsync(Handy);
        using var web = Web();
        var answer = await web.GetAsync($"/s/{token}/media/{avi.Id}/play");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, answer.StatusCode);
        using (var body = JsonDocument.Parse(await answer.Content.ReadAsStringAsync()))
        {
            // a visitor of a link gets no words of ffmpeg
            Assert.Equal("failed", body.RootElement.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("error").ValueKind);
        }

        using (var detail = JsonDocument.Parse(await web.GetStringAsync($"/s/{token}/live/media/{avi.Id}")))
        {
            var play = detail.RootElement.GetProperty("video").GetProperty("play");
            Assert.Equal("failed", play.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, play.GetProperty("error").ValueKind);
        }

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await web.GetAsync($"/s/{token}/media/{broken.Id}/play")).StatusCode);

        // the background does not try it again; the administration does
        Assert.Equal(2, await PrepareAllAsync());
        Assert.Equal(PlayState.Failed, (await RecordAsync(Handy, "MOV0001.AVI")).PlayState);
        Assert.Equal(2, (await WithDbAsync(db => VideoService.StatusAsync(db))).Failed);
        Assert.Equal(2, await WithDbAsync(db => VideoService.RetryFailedAsync(db)));
        Assert.Equal((PlayMode.Transcode, PlayState.Pending, (string?)null), ((await RecordAsync(Handy, "MOV0001.AVI")).PlayMode, (await RecordAsync(Handy, "MOV0001.AVI")).PlayState,
            (await RecordAsync(Handy, "MOV0001.AVI")).PlayError));
        Assert.Equal((PlayMode.Unknown, PlayState.Pending), ((await RecordAsync(Handy, "BROKEN.3GP")).PlayMode, (await RecordAsync(Handy, "BROKEN.3GP")).PlayState));
    }

    [VideoDbFact]
    public async Task A_remote_video_is_probed_from_its_ends_copied_whole_only_to_be_converted_and_a_storage_that_fails_leaves_it_waiting()
    {
        // the videos of before the renditions: not probed yet
        await WithDbAsync(db => db.Media.Where(m => m.Type == MediaType.Video).ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayMode, PlayMode.Unknown)
            .SetProperty(m => m.PlayState, PlayState.Pending).SetProperty(m => m.AudioCodec, (string?)null).SetProperty(m => m.PlayCodecs, (string?)null)));
        var reads = new List<string>();
        var failing = true;
        using var remote = Remote(path =>
        {
            lock (reads)
            {
                reads.Add(path);
            }

            return failing && path.EndsWith("MOV0001.AVI", StringComparison.Ordinal) ? new StorageException(StorageError.Locked) : null;
        });

        // nothing is prepared: the videos are only probed (the AVI is locked by another program: it waits)
        await SetAsync(new SettingsChange(VideoPrepare: VideoPrepare.None));
        await PrepareAllAsync();
        Assert.Equal((PlayMode.Transcode, PlayState.Pending, "amr_nb"), ((await RecordAsync(Handy, "CLIP0001.3GP")).PlayMode, (await RecordAsync(Handy, "CLIP0001.3GP")).PlayState,
            (await RecordAsync(Handy, "CLIP0001.3GP")).AudioCodec));
        Assert.Equal((PlayMode.Direct, PlayState.None), ((await RecordAsync(Urlaub, "MVI_0001.MOV")).PlayMode, (await RecordAsync(Urlaub, "MVI_0001.MOV")).PlayState));
        Assert.Equal((PlayMode.Unknown, PlayState.Pending), ((await RecordAsync(Handy, "MOV0001.AVI")).PlayMode, (await RecordAsync(Handy, "MOV0001.AVI")).PlayState));
        Assert.Equal(0, CacheFiles());
        Assert.Empty(Directory.Exists(TempFolder) ? Directory.EnumerateFiles(TempFolder) : []);

        // prepared: the clips are converted from whole copies, which go afterwards; the AVI waits for its storage, it does not fail
        await SetAsync(new SettingsChange(VideoPrepare: VideoPrepare.Unplayable));
        Assert.Equal(2, await PrepareAllAsync());
        Assert.Equal(PlayState.Ready, (await RecordAsync(Handy, "CLIP0002.3GP")).PlayState);
        Assert.Equal(PlayState.Pending, (await RecordAsync(Handy, "MOV0001.AVI")).PlayState);
        Assert.Null((await RecordAsync(Handy, "MOV0001.AVI")).PlayError);
        Assert.Empty(Directory.EnumerateFiles(TempFolder));

        // somebody who plays it meanwhile does not hurry it (a viewer asks every second): 503, ask again later
        var token = await ShareAsync(Handy);
        using (var web = Web())
        {
            var avi = await RecordAsync(Handy, "MOV0001.AVI");
            var answer = await web.GetAsync($"/s/{token}/media/{avi.Id}/play");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.StatusCode);
            Assert.True(answer.Headers.RetryAfter?.Delta > TimeSpan.FromMinutes(4));
            Assert.Null(Worker.ProgressOf(avi));
        }

        // the file can be read again: after the wait it is made
        failing = false;
        await Worker.MakeAsync((await RecordAsync(Handy, "MOV0001.AVI")).Id, forced: false, CancellationToken.None);
        Assert.Equal((PlayMode.Transcode, PlayState.Ready), ((await RecordAsync(Handy, "MOV0001.AVI")).PlayMode, (await RecordAsync(Handy, "MOV0001.AVI")).PlayState));
        Assert.Empty(Directory.EnumerateFiles(TempFolder));
    }

    [VideoDbFact]
    public async Task Any_error_of_a_storage_leaves_the_video_waiting_and_a_storage_that_does_not_answer_holds_none_of_the_others_up()
    {
        // an error the provider does not word (a library's own, a cancelled request): the video waits, it is not taken again at once, the others go on
        Exception? fault = new InvalidOperationException("The SSH channel was closed.");
        using var remote = Remote(path => path.EndsWith("CLIP0002.3GP", StringComparison.Ordinal) ? fault : null);
        Assert.Equal(3, await PrepareAllAsync());
        Assert.Equal((PlayState.Pending, (string?)null), ((await RecordAsync(Handy, "CLIP0002.3GP")).PlayState, (await RecordAsync(Handy, "CLIP0002.3GP")).PlayError));
        Assert.Equal(PlayState.Ready, (await RecordAsync(Handy, "MOV0001.AVI")).PlayState);
        Assert.Equal(PlayState.Ready, (await RecordAsync(Handy, "CLIP0001.3GP")).PlayState);

        // a storage that does not answer: every video of it waits (the background goes on with other storages), somebody who plays one hears so
        Worker.ForgetWaits();
        fault = new StorageException(StorageError.Unreachable);
        Assert.Equal(1, await PrepareAllAsync());
        await WithDbAsync(db => db.Media.Where(m => m.FileName == "MOV0001.AVI").ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayState, PlayState.Pending)));
        Assert.Null(await Worker.BackgroundStepAsync(CancellationToken.None));
        var token = await ShareAsync(Handy);
        using var web = Web();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await web.GetAsync($"/s/{token}/media/{(await RecordAsync(Handy, "MOV0001.AVI")).Id}/play")).StatusCode);

        // the administration retries: the storage is asked again
        fault = null;
        Worker.ForgetWaits();
        Assert.Equal(2, await PrepareAllAsync());
        Assert.Equal(PlayState.Ready, (await RecordAsync(Handy, "CLIP0002.3GP")).PlayState);
    }

    [VideoDbFact]
    public async Task A_new_place_of_the_cache_drops_the_renditions_of_the_old_one_and_makes_them_again()
    {
        Assert.Equal(3, await PrepareAllAsync());
        Assert.Equal(3, CacheFiles());
        var place = Path.Combine(_root, "cache");
        Directory.CreateDirectory(place);
        var storage = await WithDbAsync(async db =>
        {
            var s = new Storage { Name = "Cache", Kind = StorageKind.Local, RootPath = place, IsLibrary = false };
            db.Storages.Add(s);
            await db.SaveChangesAsync();
            return s;
        });
        await SetAsync(new SettingsChange(CacheStorageId: storage.Id, CacheFolder: ".matphoto-cache"));
        Assert.False(Directory.Exists(CacheFolder));
        Assert.Equal(PlayState.Pending, (await RecordAsync(Handy, "CLIP0001.3GP")).PlayState);
        Assert.Equal(3, await PrepareAllAsync());
        Assert.Equal(3, Directory.EnumerateFiles(Path.Combine(place, ".matphoto-cache", "v"), "*.mp4", SearchOption.AllDirectories).Count());

        // and back: those of the storage go
        await SetAsync(new SettingsChange(CacheStorageId: 0));
        Assert.False(Directory.Exists(Path.Combine(place, ".matphoto-cache", "v")));
    }

    [VideoDbFact]
    public async Task The_cache_keeps_to_its_size_without_a_rendition_played_within_a_day_and_loses_what_no_record_has()
    {
        Assert.Equal(3, await PrepareAllAsync());
        var now = DateTime.UtcNow;
        var clip = await RecordAsync(Handy, "CLIP0001.3GP");
        var sar = await RecordAsync(Handy, "CLIP0002.3GP");
        await WithDbAsync(db => VideoService.SameFile(db, clip).ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayUsedDate, now.AddHours(-2))));
        await WithDbAsync(db => VideoService.SameFile(db, sar).ExecuteUpdateAsync(u => u.SetProperty(m => m.PlayUsedDate, now.AddDays(-2))));
        var cache = _factory!.Services.GetRequiredService<VideoCache>();

        // one byte allowed: everything goes but what was played within a day
        var freed = await WithDbAsync(db => VideoService.EvictAsync(db, cache, 1));
        Assert.True(freed > 0);
        Assert.Equal(PlayState.Ready, (await RecordAsync(Handy, "CLIP0001.3GP")).PlayState);
        Assert.Equal(PlayState.Ready, (await RecordAsync(Urlaub, "CLIP0001.3GP")).PlayState);
        Assert.Equal((PlayState.Evicted, (long?)null), ((await RecordAsync(Handy, "CLIP0002.3GP")).PlayState, (await RecordAsync(Handy, "CLIP0002.3GP")).PlayBytes));
        Assert.Equal(PlayState.Evicted, (await RecordAsync(Handy, "MOV0001.AVI")).PlayState);
        Assert.Equal(1, CacheFiles());

        // an evicted video is made again when it is played; the background leaves it
        Assert.Equal(0, await PrepareAllAsync());
        var token = await ShareAsync(Handy);
        using var web = Web();
        Assert.Equal(HttpStatusCode.Accepted, (await web.GetAsync($"/s/{token}/media/{sar.Id}/play")).StatusCode);

        // a rendition no record has goes (not one written within the hour: the worker may be about to save it)
        var orphan = Path.Combine(CacheFolder, "ab", "ab" + new string('0', 62) + ".mp4");
        var fresh = Path.Combine(CacheFolder, "cd", "cd" + new string('0', 62) + ".mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
        Directory.CreateDirectory(Path.GetDirectoryName(fresh)!);
        await File.WriteAllBytesAsync(orphan, [1, 2, 3]);
        await File.WriteAllBytesAsync(fresh, [1, 2, 3]);
        File.SetLastWriteTimeUtc(orphan, now.AddDays(-3));
        Assert.Equal(1, await WithDbAsync(db => VideoService.CleanUpAsync(db, cache, long.MaxValue)));
        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(fresh));
        Assert.Equal(PlayState.Ready, (await RecordAsync(Handy, "CLIP0001.3GP")).PlayState);
        Assert.Equal(2, CacheFiles());
    }

    // ---- what is set on a video (stage B) ---------------------------------------------------------------------------------------------

    private async Task<LibraryChange<Media>> EditAsync(Media media, string json) => await WithDbAsync(db =>
        MarkService.SetVideoAsync(db, _factory!.Services.GetRequiredService<StorageConnections>(), _anna.Id, media.Id, null, JsonDocument.Parse(json).RootElement));

    [VideoDbFact]
    public async Task An_edit_goes_into_the_sidecar_the_record_the_key_of_the_tile_the_grid_and_the_change_feed()
    {
        var mov = await RecordAsync(Urlaub, "MVI_0001.MOV");
        var revision = mov.Revision;
        Assert.True((await EditAsync(mov, """{ "trimStartMs": 1000, "trimEndMs": 2500, "posterTimeMs": 1500, "mute": true, "rotation": 1 }""")).Ok);
        var sidecar = await File.ReadAllTextAsync(Path.Combine(Photos, Urlaub, "MVI_0001.MOV.xmp"));
        Assert.Contains("thixphoto:TrimStart=\"1\"", sidecar);
        Assert.Contains("thixphoto:TrimEnd=\"2.5\"", sidecar);
        Assert.Contains("thixphoto:PosterTime=\"1.5\"", sidecar);
        Assert.Contains("thixphoto:Mute=\"True\"", sidecar);
        Assert.Contains("thixphoto:Rotation=\"1\"", sidecar);
        var edited = await RecordAsync(Urlaub, "MVI_0001.MOV");
        Assert.Equal(new VideoEdit { TrimStartMs = 1000, TrimEndMs = 2500, PosterTimeMs = 1500, Mute = true }, VideoEdit.FromJson(edited.VideoEdit));
        Assert.Equal(VideoEdit.KeyOf(edited.ContentHash, 1, false, VideoEdit.FromJson(edited.VideoEdit), edited.DurationMs!.Value), edited.DevelopHash);
        Assert.True(edited.Revision > revision);

        // the grid: the length of the range, the shape of the turn
        var buckets = (await WithDbAsync(db => LibraryService.BucketsAsync(db, _anna.Id, MediaScope.All)))!;
        var items = new List<GridItem>();
        foreach (var bucket in buckets)
        {
            items.AddRange((await WithDbAsync(db => LibraryService.ItemsAsync(db, _anna.Id, MediaScope.All, bucket.Key, 0, 100)))!);
        }

        var item = Assert.Single(items, i => i.Id == mov.Id);
        Assert.Equal((1500, edited.Height, edited.Width), (item.DurationMs, item.Width, item.Height));

        // a change of the mute only: the same tile, another revision; a star keeps every video property
        var key = edited.DevelopHash;
        Assert.True((await EditAsync(edited, """{ "mute": false }""")).Ok);
        Assert.Equal(key, (await RecordAsync(Urlaub, "MVI_0001.MOV")).DevelopHash);
        Assert.True(await WithDbAsync(async db => (await MarkService.SetAsync(db, _factory!.Services.GetRequiredService<StorageConnections>(), _anna.Id, mov.Id, null,
            PhotoMarks.Empty with { Rating = 5 }, null)).Ok));
        var starred = await File.ReadAllTextAsync(Path.Combine(Photos, Urlaub, "MVI_0001.MOV.xmp"));
        Assert.Contains("thixphoto:TrimStart=\"1\"", starred);
        Assert.Contains("thixphoto:PosterTime=\"1.5\"", starred);
        Assert.Contains("thixphoto:Rotation=\"1\"", starred);
        Assert.Equal(new VideoEdit { TrimStartMs = 1000, TrimEndMs = 2500, PosterTimeMs = 1500 }, VideoEdit.FromJson((await RecordAsync(Urlaub, "MVI_0001.MOV")).VideoEdit));

        // refusals: a photo is no video; a range under 0.1 s
        Assert.Equal(("trimEndMs", ChangeStatus.Invalid), ((await EditAsync(edited, """{ "trimEndMs": 1050 }""")).Field, (await EditAsync(edited, """{ "trimEndMs": 1050 }""")).Status));
    }

    [VideoDbFact]
    public async Task ThixPhotos_edit_comes_with_the_scan_and_Adobes_sidecar_of_a_Live_Photo_stays_the_photos()
    {
        // ThixPhoto set the clip on the NAS: the scan reads it (the reader of now reads every sidecar of an older one again)
        await File.WriteAllTextAsync(Path.Combine(Photos, Handy, "CLIP0001.3GP.xmp"),
            XmpSidecar.Write(null, PhotoMarks.Empty, DevelopSettings.Default with { FlipHorizontal = true }, null, new VideoEdit { TrimStartMs = 500, PosterTimeMs = 1200 }));
        await ScanAsync();
        var clip = await RecordAsync(Handy, "CLIP0001.3GP");
        Assert.Equal(new VideoEdit { TrimStartMs = 500, PosterTimeMs = 1200 }, VideoEdit.FromJson(clip.VideoEdit));
        Assert.NotNull(clip.DevelopHash);
        Assert.Equal(XmpSidecar.ReaderVersion, clip.SidecarReader);

        // a Live Photo: IMG_0001.JPG + IMG_0001.MOV + Lightroom's IMG_0001.xmp – the xmp is the photo's, never the video's
        var live = Path.Combine(Photos, "2013.08.01 Live");
        Directory.CreateDirectory(live);
        using (var image = new ImageMagick.MagickImage("plasma:#ff8040-#2040a0", 320, 240))
        {
            image.Write(Path.Combine(live, "IMG_0001.JPG"));
        }

        File.Copy(VideoFixtures.Path("h264-noaudio.mp4"), Path.Combine(live, "IMG_0001.MOV"));
        await File.WriteAllTextAsync(Path.Combine(live, "IMG_0001.xmp"),
            XmpSidecar.Write(null, PhotoMarks.Empty with { Rating = 5 }, DevelopSettings.Default, null, new VideoEdit { Mute = true }));
        await ScanAsync();
        var photo = await RecordAsync("2013.08.01 Live", "IMG_0001.JPG");
        var video = await WithDbAsync(db => db.Media.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.Path == "2013.08.01 Live/IMG_0001.MOV"));
        Assert.Equal(5, photo.Rating);
        Assert.Equal((0, (string?)null), (video.Rating, video.VideoEdit));
    }

    [VideoDbFact]
    public async Task An_edited_video_gets_its_cover_picture_and_a_link_plays_only_its_render()
    {
        var mov = await RecordAsync(Urlaub, "MVI_0001.MOV");
        Assert.True((await EditAsync(mov, """{ "trimStartMs": 500, "trimEndMs": 1500, "rotation": 1 }""")).Ok);
        var token = await ShareAsync(Urlaub);
        var download = await ShareAsync(Urlaub, download: true);
        using var web = Web();
        var edited = await RecordAsync(Urlaub, "MVI_0001.MOV");

        // the tile: the cover picture turned (taller than wide)
        var thumb = await web.GetAsync($"/s/{token}/media/{mov.Id}/thumb?v={edited.DevelopHash![..16]}");
        Assert.Equal(HttpStatusCode.OK, thumb.StatusCode);
        Assert.False(thumb.Headers.Contains(LibraryEndpoints.PictureHeader));
        using (var picture = new ImageMagick.MagickImage(await thumb.Content.ReadAsByteArrayAsync()))
        {
            Assert.True(picture.Height > picture.Width);
        }

        // whatever version the address of a link asks for: the edited cover picture, never the picture of the whole video
        var asked = await web.GetAsync($"/s/{token}/media/{mov.Id}/preview?v={mov.ContentHash[..12]}");
        Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        Assert.False(asked.Headers.Contains(LibraryEndpoints.PictureHeader));
        Assert.Equal(await (await web.GetAsync($"/s/{token}/media/{mov.Id}/preview?v={edited.DevelopHash[..16]}")).Content.ReadAsByteArrayAsync(),
            await asked.Content.ReadAsByteArrayAsync());

        // a link of a trimmed video plays its render, never the whole file – nor its timeline, nor the file in the ZIP while the render is not made
        Assert.Equal(HttpStatusCode.NotFound, (await web.GetAsync($"/s/{token}/media/{mov.Id}/original")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await web.GetAsync($"/s/{token}/media/{mov.Id}/strip?v=1")).StatusCode);
        Assert.DoesNotContain(await ZipNamesAsync(web, download), n => n.StartsWith("MVI_0001", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Accepted, (await web.GetAsync($"/s/{token}/media/{mov.Id}/play")).StatusCode);
        using (var detail = JsonDocument.Parse(await web.GetStringAsync($"/s/{token}/live/media/{mov.Id}")))
        {
            var video = detail.RootElement.GetProperty("video");
            Assert.Equal(("pending", 1000, 0), (video.GetProperty("play").GetProperty("state").GetString(), video.GetProperty("durationMs").GetInt32(),
                video.GetProperty("edit").GetProperty("trimStartMs").GetInt32()));
            Assert.Equal(JsonValueKind.Null, video.GetProperty("developed").ValueKind);
        }

        await Worker.MakeAsync(mov.Id, CacheKind.Render, CancellationToken.None);
        var played = await web.GetAsync($"/s/{token}/media/{mov.Id}/play");
        Assert.Equal(HttpStatusCode.OK, played.StatusCode);
        Assert.Equal("rendition", Assert.Single(played.Headers.GetValues(VideoEndpoints.PlayHeader)));
        var rendered = Path.Combine(_root, "render.mp4");
        await File.WriteAllBytesAsync(rendered, await played.Content.ReadAsByteArrayAsync());
        var info = await VideoFixtures.Tools.InfoAsync(rendered, CancellationToken.None);
        Assert.InRange(info!.DurationMs!.Value, 960, 1040);
        Assert.Equal((180, 320), (info.Width, info.Height));

        // downloads: only a link that allows them, as "… (bearbeitet).mp4"
        Assert.Equal(HttpStatusCode.NotFound, (await web.GetAsync($"/s/{token}/media/{mov.Id}/developed")).StatusCode);
        var file = await web.GetAsync($"/s/{download}/media/{mov.Id}/developed");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.EndsWith(".mp4", file.Content.Headers.ContentDisposition?.FileNameStar ?? file.Content.Headers.ContentDisposition?.FileName);

        // the ZIP of the link: the render under the name of a download, the other video as it is
        var names = await ZipNamesAsync(web, download);
        Assert.Contains("CLIP0001.3GP", names);
        var inZip = Assert.Single(names, n => n.StartsWith("MVI_0001", StringComparison.Ordinal));
        Assert.True(inZip.StartsWith("MVI_0001 (", StringComparison.Ordinal) && inZip.EndsWith(").mp4", StringComparison.Ordinal), inZip);

        // a new edit is another render
        Assert.True((await EditAsync(edited, """{ "mute": true }""")).Ok);
        Assert.Equal(HttpStatusCode.Accepted, (await web.GetAsync($"/s/{token}/media/{mov.Id}/play")).StatusCode);

        // an unedited link video plays as before
        var plain = await RecordAsync(Handy, "CLIP0002.3GP");
        var handy = await ShareAsync(Handy);
        Assert.NotEqual(HttpStatusCode.NotFound, (await web.GetAsync($"/s/{handy}/media/{plain.Id}/original")).StatusCode);
    }

    [VideoDbFact]
    public async Task A_failed_render_is_tried_again_later_and_a_render_goes_a_day_after_its_last_use()
    {
        var mov = await RecordAsync(Urlaub, "MVI_0001.MOV");
        Assert.True((await EditAsync(mov, """{ "trimStartMs": 500, "trimEndMs": 1500 }""")).Ok);
        var edited = await RecordAsync(Urlaub, "MVI_0001.MOV");
        var key = VideoPlayback.RenderKeyOf(edited);
        var token = await ShareAsync(Urlaub, download: true);
        using var web = Web();

        // a failure is answered for a while, the administration's retry forgets it
        Worker.RenderFailed(key, "broken");
        Assert.Equal("broken", Worker.RenderFailure(edited));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await web.GetAsync($"/s/{token}/media/{mov.Id}/play")).StatusCode);
        Worker.ForgetWaits();
        Assert.Null(Worker.RenderFailure(edited));
        Assert.Equal(HttpStatusCode.Accepted, (await web.GetAsync($"/s/{token}/media/{mov.Id}/play")).StatusCode);

        // made two days ago and never used since: gone; used since: kept
        await Worker.MakeAsync(mov.Id, CacheKind.Render, CancellationToken.None);
        var render = Path.Combine(Data, "cache", "r", key[..2], key + ".mp4");
        Assert.True(File.Exists(render));
        var cache = _factory!.Services.GetRequiredService<VideoCache>();
        Task<int> CleanUpAsync() => WithDbAsync(db => VideoService.CleanUpAsync(db, cache, long.MaxValue / 2));
        File.SetLastWriteTimeUtc(render, DateTime.UtcNow.AddDays(-2));
        Assert.Equal(HttpStatusCode.OK, (await web.GetAsync($"/s/{token}/media/{mov.Id}/developed")).StatusCode);
        await CleanUpAsync();
        Assert.True(File.Exists(render));
        File.SetLastWriteTimeUtc(render, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(Path.Combine(Data, "cache", "r-used", key[..2], key), DateTime.UtcNow.AddDays(-2));
        await CleanUpAsync();
        Assert.False(File.Exists(render));
    }

    [VideoDbFact]
    public async Task A_sound_alone_without_its_sound_has_no_render_to_play_or_offer()
    {
        Put("amr-audio-only.3gp", Handy, "VOICE001.3GP", new DateTime(2008, 5, 1, 13, 0, 0, DateTimeKind.Utc));
        await ScanAsync();
        var voice = await RecordAsync(Handy, "VOICE001.3GP");
        Assert.Null(voice.VideoCodec);
        Assert.True((await EditAsync(voice, """{ "mute": true }""")).Ok);
        var token = await ShareAsync(Handy, download: true);
        using var web = Web();
        Assert.Equal(HttpStatusCode.NotFound, (await web.GetAsync($"/s/{token}/media/{voice.Id}/play")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await web.GetAsync($"/s/{token}/media/{voice.Id}/developed")).StatusCode);
        using var detail = JsonDocument.Parse(await web.GetStringAsync($"/s/{token}/live/media/{voice.Id}"));
        var video = detail.RootElement.GetProperty("video");
        Assert.Equal(JsonValueKind.Null, video.GetProperty("developed").ValueKind);
        Assert.Equal("failed", video.GetProperty("play").GetProperty("state").GetString());
    }

    [VideoDbFact]
    public async Task No_remote_video_is_copied_for_its_timeline_pictures()
    {
        Assert.Equal(3, await PrepareAllAsync());
        await WithDbAsync(async db =>
        {
            await db.Media.ExecuteUpdateAsync(u => u.SetProperty(m => m.StripState, StripState.None));
            return await db.Storages.Where(s => s.Id == _storage.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Kind, StorageKind.WebDav));
        });

        // the converted ones from their renditions in the data volume; the MOV that plays as it is waits until it is converted or never
        while (await Worker.BackgroundStepAsync(CancellationToken.None) is { } kind)
        {
            Assert.Equal(CacheKind.Strip, kind);
        }

        Assert.Equal(StripState.Ready, (await RecordAsync(Handy, "CLIP0001.3GP")).StripState);
        Assert.Equal(StripState.None, (await RecordAsync(Urlaub, "MVI_0001.MOV")).StripState);
    }

    [VideoDbFact]
    public async Task A_star_landing_while_a_video_is_saved_keeps_its_trim()
    {
        var mov = await RecordAsync(Urlaub, "MVI_0001.MOV");
        var connections = _factory!.Services.GetRequiredService<StorageConnections>();
        for (var i = 1; i <= 8; i++)
        {
            var rating = i % 5 + 1;
            var trim = i * 100;
            var results = await Task.WhenAll(
                Task.Run(async () => (await EditAsync(mov, $$"""{ "trimStartMs": {{trim}} }""")).Ok),
                Task.Run(() => WithDbAsync(async db =>
                    (await MarkService.SetAsync(db, connections, _anna.Id, mov.Id, null, PhotoMarks.Empty with { Rating = rating }, null)).Ok)));
            Assert.All(results, Assert.True);
            var sidecar = XmpSidecar.Read(await File.ReadAllTextAsync(Path.Combine(Photos, Urlaub, "MVI_0001.MOV.xmp")))!;
            Assert.Equal((rating, trim), (sidecar.Marks.Rating, sidecar.Video?.TrimStartMs));
            var record = await RecordAsync(Urlaub, "MVI_0001.MOV");
            Assert.Equal((rating, trim), (record.Rating, VideoEdit.FromJson(record.VideoEdit).TrimStartMs));
        }
    }

    [VideoDbFact]
    public async Task The_pictures_of_the_timeline_are_made_with_the_rendition_and_for_a_video_that_plays_as_it_is()
    {
        Assert.Equal(3, await PrepareAllAsync());
        var clip = await RecordAsync(Handy, "CLIP0001.3GP");
        var mov = await RecordAsync(Urlaub, "MVI_0001.MOV");
        Assert.Equal((StripState.Ready, StripState.Ready), (clip.StripState, mov.StripState));
        var token = await ShareAsync(Handy);
        using var web = Web();
        var strip = await web.GetAsync($"/s/{token}/media/{clip.Id}/strip?v=1");
        Assert.Equal(HttpStatusCode.OK, strip.StatusCode);
        Assert.Equal("image/jpeg", strip.Content.Headers.ContentType?.MediaType);
        using (var detail = JsonDocument.Parse(await web.GetStringAsync($"/s/{token}/live/media/{clip.Id}")))
        {
            var s = detail.RootElement.GetProperty("video").GetProperty("strip");
            Assert.Equal((10, 90, 2000), (s.GetProperty("columns").GetInt32(), s.GetProperty("height").GetInt32(), s.GetProperty("intervalMs").GetInt32()));
        }

        // a new file: made again
        Put("h263v1-sar1211.3gp", Handy, "CLIP0001.3GP", new DateTime(2010, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await ScanAsync();
        Assert.Equal(StripState.None, (await RecordAsync(Handy, "CLIP0001.3GP")).StripState);
    }

    private string TempFolder => _factory!.Services.GetRequiredService<VideoCache>().TempFolder;

    /// <summary>Every storage looks remote (no local path: ffmpeg reads copies) and fails as <paramref name="fault"/> says until the result is disposed.</summary>
    private IDisposable Remote(Func<string, Exception?> fault)
    {
        var connections = _factory!.Services.GetRequiredService<StorageConnections>();
        connections.WrapForTests = inner => new RemoteProvider(inner, fault);
        return new Unwrap(connections);
    }

    private sealed class Unwrap(StorageConnections connections) : IDisposable
    {
        public void Dispose() => connections.WrapForTests = null;
    }

    private sealed class RemoteProvider(IStorageProvider inner, Func<string, Exception?> fault) : IStorageProvider
    {
        public StorageKind Kind => inner.Kind;

        public bool HasPermissions => inner.HasPermissions;

        public Task CheckAsync(CancellationToken ct) => inner.CheckAsync(ct);

        public Task<IReadOnlyList<StorageEntry>> ListAsync(string path, CancellationToken ct) => inner.ListAsync(path, ct);

        public Task<StorageEntry?> GetAsync(string path, CancellationToken ct) => inner.GetAsync(path, ct);

        public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken ct) => fault(path) is { } error ? throw error : inner.OpenReadAsync(path, offset, ct);

        public Task WriteAsync(string path, Stream content, long? length, bool overwrite, CancellationToken ct) => inner.WriteAsync(path, content, length, overwrite, ct);

        public Task CreateFolderAsync(string path, CancellationToken ct) => inner.CreateFolderAsync(path, ct);

        public Task MoveAsync(string from, string to, bool overwrite, CancellationToken ct) => inner.MoveAsync(from, to, overwrite, ct);

        public Task DeleteAsync(string path, CancellationToken ct) => inner.DeleteAsync(path, ct);

        public Task<StorageSpace?> SpaceAsync(CancellationToken ct) => inner.SpaceAsync(ct);
    }
}
