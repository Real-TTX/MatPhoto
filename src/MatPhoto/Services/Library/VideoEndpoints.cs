using System.Globalization;
using System.Text.Json;
using MatPhoto.Data;
using MatPhoto.Services.Storages;
using Microsoft.Extensions.Caching.Memory;

namespace MatPhoto.Services.Library;

/// <summary>
/// The play of a video (<c>GET|HEAD /media/{id}/play</c>, the same for a shared link: <c>/s/{token}/media/{id}/play</c>, without the right to download): the
/// original when it plays in a browser, else its rendition with ranges – <see cref="PlayHeader"/> says which one came; while that is made 202 with
/// <c>Retry-After</c> and how far it is (<c>{ state, phase, progress, queue }</c>), and a GET asks the worker for it – a HEAD never does (a preview of a link must
/// not start work); 503 <c>{ state: "unavailable" }</c> with <c>Retry-After</c> while its storage failed a moment ago; 422 <c>{ state: "failed", error }</c> when
/// it cannot be made (a link gets no words of ffmpeg). <c>?r=1</c> asks for the rendition of a <see cref="PlayMode.Browser"/> video the browser could not play
/// after all (a video every browser plays gets its original whatever it asks). A video of before on a local storage is probed in the request (a moment).
/// </summary>
public static class VideoEndpoints
{
    /// <summary>The header of an answer of the play that says what came: <c>original</c> or <c>rendition</c>.</summary>
    public const string PlayHeader = "X-MatPhoto-Play";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapVideoEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapMethods("/media/{id:long}/play", ["GET", "HEAD"], async (long id, int? r, HttpContext http, AppDbContext db, CurrentUser me, VideoWorker worker, VideoCache cache,
            VideoTools tools, StorageConnections connections) =>
        {
            var media = await LibraryService.FindAsync(db, me.RequiredId, id, http.RequestAborted);
            return media is null ? Results.NotFound() : await PlayAsync(http, db, media, r == 1, "u" + me.RequiredId, share: false, worker, cache, tools, connections);
        });

        app.MapMethods("/s/{token}/media/{id:long}/play", ["GET", "HEAD"], async (string token, long id, int? r, HttpContext http, AppDbContext db, LibrarySettings settings,
            IMemoryCache memory, VideoWorker worker, VideoCache cache, VideoTools tools, StorageConnections connections) =>
        {
            var view = await LibraryEndpoints.OpenShareAsync(token, http, db, settings, memory);
            var file = view is null ? null : await ShareService.FileAsync(db, view, id, http.RequestAborted);
            var media = file is null ? null : await ShareService.MediaAsync(db, id, http.RequestAborted);
            return media is null ? Results.NotFound() : await PlayAsync(http, db, media, r == 1, "s" + token, share: true, worker, cache, tools, connections);
        }).AllowAnonymous();
    }

    /// <summary>The answer to a request to play <paramref name="media"/> (the person or the link may see it).</summary>
    public static async Task<IResult> PlayAsync(HttpContext http, AppDbContext db, Media media, bool rendition, string origin, bool share, VideoWorker worker, VideoCache cache,
        VideoTools tools, StorageConnections connections)
    {
        if (media.Type != MediaType.Video || media.Storage is null)
        {
            return Results.NotFound();
        }

        var ct = http.RequestAborted;
        if (media.PlayMode == PlayMode.Unknown)
        {
            await worker.ProbeNowAsync(media, ct);
        }

        // only the original of a video a browser may not know is ever replaced on request
        rendition &= media.PlayMode == PlayMode.Browser;
        var choice = VideoService.Choose(media, rendition, tools.IsAvailable);
        if (choice == PlayChoice.Rendition)
        {
            http.Response.Headers[PlayHeader] = "rendition";
            if (await cache.ServeAsync(http, VideoCache.KeyOf(media), media.FileName, ct) is { } served)
            {
                await VideoService.TouchAsync(db, media, ct);
                return served;
            }

            // gone from the cache (the files were deleted by hand): made again
            http.Response.Headers.Remove(PlayHeader);
            choice = PlayChoice.Prepare;
        }

        switch (choice)
        {
            case PlayChoice.Original:
                http.Response.Headers[PlayHeader] = "original";
                var mime = media.MimeType == "video/webm" ? "video/webm" : "video/mp4";
                return await LibraryEndpoints.OriginalAsync(http, connections, media.Storage, media.Path, media.FileName, tools.IsAvailable ? mime : media.MimeType, media.Size,
                    media.FileModified, download: false);
            case PlayChoice.Failed:
                http.Response.Headers.CacheControl = "no-store";
                return Results.Json(new { state = "failed", error = share ? null : media.PlayError }, Json, statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        // made now: a GET asks for it, a HEAD only looks
        var progress = HttpMethods.IsHead(http.Request.Method)
            ? worker.ProgressOf(media) ?? new VideoProgress("queued", 0, 0)
            : worker.Request(media, rendition, origin);
        http.Response.Headers.CacheControl = "no-store";
        if (progress.Phase == "unavailable")
        {
            http.Response.Headers.RetryAfter = progress.RetryAfter.ToString(CultureInfo.InvariantCulture);
            return Results.Json(new { state = "unavailable", retryAfter = progress.RetryAfter }, Json, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        http.Response.Headers.RetryAfter = "2";
        return Results.Json(new { state = "pending", phase = progress.Phase, progress = progress.Percent, queue = progress.Queue }, Json, statusCode: StatusCodes.Status202Accepted);
    }
}
