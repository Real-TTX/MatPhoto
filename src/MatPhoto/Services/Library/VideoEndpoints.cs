using System.Text.Json;
using MatPhoto.Data;
using MatPhoto.Services.Storages;
using Microsoft.Extensions.Caching.Memory;

namespace MatPhoto.Services.Library;

/// <summary>
/// The play of a video (<c>GET|HEAD /media/{id}/play</c>, the same for a shared link: <c>/s/{token}/media/{id}/play</c>, without the right to download): the
/// original when it plays in a browser, else its rendition with ranges; while that is made 202 with <c>Retry-After</c> and how far it is
/// (<c>{ state, phase, progress, queue }</c>), and a GET asks the worker for it – a HEAD never does (a preview of a link must not start work); 422
/// <c>{ state: "failed", error }</c> when it cannot be made. <c>?r=1</c> asks for the rendition of a video whose original a browser could not play after all.
/// </summary>
public static class VideoEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapVideoEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapMethods("/media/{id:long}/play", ["GET", "HEAD"], async (long id, int? r, HttpContext http, AppDbContext db, CurrentUser me, VideoWorker worker, VideoCache cache,
            VideoTools tools, StorageConnections connections) =>
        {
            var media = await LibraryService.FindAsync(db, me.RequiredId, id, http.RequestAborted);
            return media is null ? Results.NotFound() : await PlayAsync(http, db, media, r == 1, "u" + me.RequiredId, worker, cache, tools, connections);
        });

        app.MapMethods("/s/{token}/media/{id:long}/play", ["GET", "HEAD"], async (string token, long id, int? r, HttpContext http, AppDbContext db, LibrarySettings settings,
            IMemoryCache memory, VideoWorker worker, VideoCache cache, VideoTools tools, StorageConnections connections) =>
        {
            var view = await LibraryEndpoints.OpenShareAsync(token, http, db, settings, memory);
            var file = view is null ? null : await ShareService.FileAsync(db, view, id, http.RequestAborted);
            var media = file is null ? null : await ShareService.MediaAsync(db, id, http.RequestAborted);
            return media is null ? Results.NotFound() : await PlayAsync(http, db, media, r == 1, "s" + token, worker, cache, tools, connections);
        }).AllowAnonymous();
    }

    /// <summary>The answer to a request to play <paramref name="media"/> (the person or the link may see it).</summary>
    public static async Task<IResult> PlayAsync(HttpContext http, AppDbContext db, Media media, bool rendition, string origin, VideoWorker worker, VideoCache cache,
        VideoTools tools, StorageConnections connections)
    {
        if (media.Type != MediaType.Video || media.Storage is null)
        {
            return Results.NotFound();
        }

        var ct = http.RequestAborted;
        var choice = VideoService.Choose(media, rendition, tools.IsAvailable);
        if (choice == PlayChoice.Rendition)
        {
            if (await cache.ServeAsync(http, VideoCache.KeyOf(media), media.FileName, ct) is { } served)
            {
                await VideoService.TouchAsync(db, media, ct);
                return served;
            }

            // gone from the cache (the files were deleted by hand): made again
            choice = PlayChoice.Prepare;
        }

        switch (choice)
        {
            case PlayChoice.Original:
                var mime = media.MimeType == "video/webm" ? "video/webm" : "video/mp4";
                return await LibraryEndpoints.OriginalAsync(http, connections, media.Storage, media.Path, media.FileName, tools.IsAvailable ? mime : media.MimeType, media.Size,
                    media.FileModified, download: false);
            case PlayChoice.Failed:
                http.Response.Headers.CacheControl = "no-store";
                return Results.Json(new { state = "failed", error = media.PlayError }, Json, statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        // made now: a GET asks for it, a HEAD only looks
        var progress = HttpMethods.IsHead(http.Request.Method)
            ? worker.ProgressOf(media) ?? new VideoProgress("queued", 0, 0)
            : worker.Request(media, rendition, origin);
        http.Response.Headers.RetryAfter = "2";
        http.Response.Headers.CacheControl = "no-store";
        return Results.Json(new { state = "pending", phase = progress.Phase, progress = progress.Percent, queue = progress.Queue }, Json, statusCode: StatusCodes.Status202Accepted);
    }
}
