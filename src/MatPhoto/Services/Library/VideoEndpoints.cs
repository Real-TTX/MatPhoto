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

        // the pictures of the timeline (the seek bar shows them): kept for good under the key of the file
        app.MapGet("/media/{id:long}/strip", async (long id, HttpContext http, AppDbContext db, CurrentUser me, VideoCache cache) =>
        {
            var media = await LibraryService.FindAsync(db, me.RequiredId, id, http.RequestAborted);
            return media is null ? Results.NotFound() : await StripAsync(http, media, cache);
        });

        app.MapGet("/s/{token}/media/{id:long}/strip", async (string token, long id, HttpContext http, AppDbContext db, LibrarySettings settings, IMemoryCache memory,
            VideoCache cache) =>
        {
            var view = await LibraryEndpoints.OpenShareAsync(token, http, db, settings, memory);
            var media = view is null || await ShareService.FileAsync(db, view, id, http.RequestAborted) is null ? null : await ShareService.MediaAsync(db, id, http.RequestAborted);

            // a link of a trimmed or muted video: its pictures of the whole timeline would show what was cut
            return media is null || LinkPlaysRender(media) ? Results.NotFound() : await StripAsync(http, media, cache);
        }).AllowAnonymous();

        // the edited MP4 of a link (only when it allows downloads; the person's own is /media/{id}/developed)
        app.MapMethods("/s/{token}/media/{id:long}/developed", ["GET", "HEAD"], async (string token, long id, HttpContext http, AppDbContext db, LibrarySettings settings,
            IMemoryCache memory, VideoWorker worker, VideoCache cache, VideoTools tools) =>
        {
            var view = await LibraryEndpoints.OpenShareAsync(token, http, db, settings, memory);
            var media = view is not { AllowDownload: true } || await ShareService.FileAsync(db, view, id, http.RequestAborted) is null
                ? null : await ShareService.MediaAsync(db, id, http.RequestAborted);
            return media is not { Type: MediaType.Video } ? Results.NotFound() : await RenderAsync(http, media, "s" + token, download: true, share: true, worker, cache, tools);
        }).AllowAnonymous();
    }

    /// <summary>The timeline pictures of a video: 404 while they are not made (the player shows its bar without them).</summary>
    private static async Task<IResult> StripAsync(HttpContext http, Media media, VideoCache cache)
    {
        if (media.Type != MediaType.Video || media.StripState != StripState.Ready
            || await cache.ServeAsync(http, VideoCache.KeyOf(media), media.FileName, http.RequestAborted, CacheKind.Strip) is not { } served)
        {
            return Results.NotFound();
        }

        http.Response.Headers.CacheControl = http.Request.Query.ContainsKey("v") ? "private, max-age=31536000, immutable" : "private, no-cache";
        return served;
    }

    /// <summary>
    /// The edited render of a video as it is set now (<see cref="VideoPlayback.RenderKeyOf"/>; without an edit the whole video as an MP4): 200 with ranges –
    /// <paramref name="download"/> as a file "… (bearbeitet).mp4", else inline (what a link plays of a trimmed or muted video) –, while it is made 202 (a GET asks the
    /// worker, a HEAD only looks), 503 while it waits after a failure, 422 when ffmpeg failed or this server cannot make one (no ffmpeg, no H.264 encoder; a link
    /// gets no words of ffmpeg), 404 when it would hold nothing (the sound of a file without a picture removed).
    /// </summary>
    public static async Task<IResult> RenderAsync(HttpContext http, Media media, string origin, bool download, bool share, VideoWorker worker, VideoCache cache,
        VideoTools tools)
    {
        var ct = http.RequestAborted;
        var edit = VideoEdit.FromJson(media.VideoEdit);
        if (RendersNothing(media.PlayMode, media.VideoCodec, edit))
        {
            return Results.NotFound();
        }

        if (!CanRender(tools))
        {
            return Failed(http, Localization.Text.T("Viewer.CannotRender"), share, "render");
        }

        var edited = !edit.IsDefault || DevelopSettings.FromJson(media.Develop) is { Rotation: not 0 } or { FlipHorizontal: true };
        var stem = Path.GetFileNameWithoutExtension(media.FileName);
        var name = download ? (edited ? Localization.Text.T("Viewer.EditedVideoFile", stem) : stem + ".mp4") : null;
        http.Response.Headers[PlayHeader] = "rendition";
        if (await cache.ServeAsync(http, VideoPlayback.RenderKeyOf(media), media.FileName, ct, CacheKind.Render, name) is { } served)
        {
            return served;
        }

        http.Response.Headers.Remove(PlayHeader);
        http.Response.Headers.CacheControl = "no-store";
        if (worker.RenderFailure(media) is { } error)
        {
            return Failed(http, error, share, "render");
        }

        var progress = HttpMethods.IsHead(http.Request.Method) ? worker.RenderProgressOf(media) ?? new VideoProgress("queued", 0, 0) : worker.RequestRender(media, origin);
        if (progress.Phase == "unavailable")
        {
            http.Response.Headers.RetryAfter = progress.RetryAfter.ToString(CultureInfo.InvariantCulture);
            return Results.Json(new { state = "unavailable", retryAfter = progress.RetryAfter }, Json, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        http.Response.Headers.RetryAfter = "2";
        return Results.Json(new { state = "pending", phase = progress.Phase, progress = progress.Percent, queue = progress.Queue }, Json, statusCode: StatusCodes.Status202Accepted);
    }

    /// <summary>
    /// 422 for a video that cannot be played or rendered: <c>{ state: "failed", error }</c> (a link gets no words of ffmpeg), for the API for apps its shape of
    /// errors, <c>{ message, field }</c>.
    /// </summary>
    private static IResult Failed(HttpContext http, string? error, bool share, string field)
    {
        http.Response.Headers.CacheControl = "no-store";
        return http.Request.Path.StartsWithSegments("/api/apps")
            ? Apps.AppApiEndpoints.Error(StatusCodes.Status422UnprocessableEntity, error ?? Localization.Text.T("Api.Error.VideoFailed"), field)
            : Results.Json(new { state = "failed", error = share ? null : error }, Json, statusCode: StatusCodes.Status422UnprocessableEntity);
    }

    /// <summary>Whether this server makes edited renders: ffmpeg with an H.264 encoder.</summary>
    public static bool CanRender(VideoTools tools) => tools.IsAvailable && tools.Encoder is not null;

    /// <summary>
    /// Whether the render of a video would hold nothing: its sound removed, and it has no picture (sound alone; known once it was probed, never of a video of
    /// before).
    /// </summary>
    public static bool RendersNothing(PlayMode mode, string? videoCodec, VideoEdit edit) => edit.Mute && mode != PlayMode.Unknown && videoCodec is null;

    /// <summary>Whether a link plays the edited render of a video instead of the whole file: it is trimmed or its sound is removed (the visitor gets nothing of what was cut).</summary>
    public static bool LinkPlaysRender(Media media) => VideoService.LinkPlaysRender(media);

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

        // a link of a trimmed or muted video plays its edited render: the visitor gets nothing of what was cut or silenced (without ffmpeg: nothing)
        if (share && LinkPlaysRender(media))
        {
            return await RenderAsync(http, media, origin, download: false, share: true, worker, cache, tools);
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
                return Failed(http, media.PlayError, share, "play");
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
