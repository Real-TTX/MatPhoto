using System.Globalization;

using System.Text.Json;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Net.Http.Headers;

namespace MatPhoto.Services.Library;

public sealed record IdsRequest(long[]? Ids, bool On = true);

public sealed record NameRequest(string? Name);

/// <summary>
/// What the picker of the albums is for: photos to move (<see cref="Ids"/>), an album to merge (<see cref="Album"/>), the place of one in a library, or the photos of
/// an import, taken from one day to another.
/// </summary>
public sealed record ChoicesRequest(string? For, long[]? Ids, long? Album, long? Storage, string? From = null, string? To = null);

/// <summary>Photos into an album that is there, or into a new one.</summary>
public sealed record MoveRequest(long[]? Ids, long? Album, NewAlbumRequest? New);

public sealed record NewAlbumRequest(long Storage, string? Parent, string? Date, string? Title);

/// <summary>"Rückgängig" of a move: the album the photos went into (made for them or not), and where each came from.</summary>
public sealed record UndoMoveRequest(long Album, bool Made, MovedPhoto[]? Photos);

public sealed record MergeRequest(long Into, long After);

/// <summary>The start of an upload of the web: the library chosen (its id; none: the default one).</summary>
public sealed record UploadRequest(string? Library);

/// <summary>The marks of one photo as the viewer sends them (every part).</summary>
public sealed record MarksRequest(int? Rating, string? Flag, string? Label, string[]? Keywords, string? Title, string? Caption, string? Creator, string? Copyright);

/// <summary>A change of the marks of the selection: what is sent changes, the rest stays (a keyword is added).</summary>
public sealed record MarksManyRequest(long[]? Ids, int? Rating, string? Flag, string? Label, string? Keyword);

/// <summary>The services of the library (one call in Program.cs): the indexer, the cache, the scanner, the import worker.</summary>
public static class LibrarySetup
{
    public static IServiceCollection AddLibrary(this IServiceCollection services)
    {
        services.AddSingleton<LibrarySettings>();
        services.AddSingleton<ThumbnailCache>();
        services.AddSingleton<VideoTools>();
        services.AddSingleton<VideoCache>();
        services.AddSingleton<VideoPosters>();
        services.AddSingleton<VideoWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<VideoWorker>());
        services.AddSingleton<MediaIndexer>();
        services.AddSingleton<DevelopRenderer>();

        // "Open in MatPixel": the capability image.edit; a person waits for the answer
        services.AddHttpClient(ImageEditService.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(15));
        services.AddScoped<ImageEditService>();
        services.AddSingleton<LibraryScanner>();
        services.AddHostedService(sp => sp.GetRequiredService<LibraryScanner>());
        services.AddSingleton<ImportWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<ImportWorker>());

        // the people: the models beside the app (the image downloads them), or where ModelsDirectory says
        services.AddSingleton(sp => new Faces.FaceEngine(sp.GetRequiredService<IConfiguration>()["ModelsDirectory"] ?? Path.Combine(AppContext.BaseDirectory, "models")));
        services.AddSingleton<Faces.FaceCrops>();
        services.AddSingleton<Faces.FaceWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<Faces.FaceWorker>());

        // the image model of the inbox (docs/INBOX-RULES.md, step 4), beside the face models
        services.AddSingleton(sp => new Images.ImageModel(sp.GetRequiredService<IConfiguration>()["ModelsDirectory"] ?? Path.Combine(AppContext.BaseDirectory, "models")));
        services.AddSingleton<Images.ImageEmbeddingWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<Images.ImageEmbeddingWorker>());
        return services;
    }
}

/// <summary>
/// The addresses of the library: the pictures (<c>/media/{id}/thumb|preview|original</c>: the thumbnails are kept by the browser for good, their address names their
/// content; an original is streamed with ranges so a video can be wound), and the JSON of the scripts under <c>/live</c> (every change with the anti-forgery header).
/// What a request may see and do is decided by the business layer; what it may not see answers 404.
/// </summary>
public static class LibraryEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapLibraryEndpoints(this IEndpointRouteBuilder app)
    {
        StorageErrors.Log ??= app.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("MatPhoto.Storages");

        // ---- pictures ----------------------------------------------------------------------------------------------------------
        app.MapGet("/media/{id:long}/thumb", (long id, HttpContext http, AppDbContext db, CurrentUser me, ThumbnailCache cache, DevelopRenderer renderer)
            => Picture(id, ThumbKind.Thumb, http, db, me, cache, renderer));
        app.MapGet("/media/{id:long}/preview", (long id, HttpContext http, AppDbContext db, CurrentUser me, ThumbnailCache cache, DevelopRenderer renderer)
            => Picture(id, ThumbKind.Preview, http, db, me, cache, renderer));

        // a photo with the tone of the address (s, JSON) while somebody tries it: "Verbessern"
        app.MapGet("/media/{id:long}/draft", async (long id, string? s, int? edge, HttpContext http, AppDbContext db, CurrentUser me, DevelopRenderer renderer) =>
        {
            var found = await PhotoToneService.FindAsync(db, me.RequiredId, id, null, http.RequestAborted);
            return !found.Ok ? Results.NotFound() : ToneOf(s) is { } tone ? await DraftAsync(found.Value!, tone, edge, http, renderer) ?? Results.NotFound() : Results.BadRequest();
        });

        // the photo developed in full size (a JPEG made each time; the original stays as it is)
        app.MapMethods("/media/{id:long}/developed", ["GET", "HEAD"], async (long id, HttpContext http, AppDbContext db, CurrentUser me, DevelopRenderer renderer, VideoWorker worker, VideoTools tools,
            VideoCache videos) =>
        {
            var media = await LibraryService.FindAsync(db, me.RequiredId, id, http.RequestAborted);
            if (media is { Type: MediaType.Video })
            {
                // a video: its edited render (or the whole video as an MP4), made by the worker
                return await VideoEndpoints.RenderAsync(http, media, "u" + me.RequiredId, download: true, share: false, worker, videos, tools);
            }

            var data = media?.DevelopHash is null ? null : await renderer.FullAsync(media, http.RequestAborted);
            if (data is null)
            {
                return Results.NotFound();
            }

            OriginalHeaders(http);
            return Results.File(data, "image/jpeg", Text.T("Viewer.EditedFile", Path.GetFileNameWithoutExtension(media!.FileName)));
        });
        app.MapMethods("/media/{id:long}/original", ["GET", "HEAD"], async (long id, bool? download, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) =>
        {
            var media = await LibraryService.FindAsync(db, me.RequiredId, id, http.RequestAborted);
            return media?.Storage is null ? Results.NotFound() : await OriginalAsync(http, connections, media.Storage, media.Path, media.FileName, media.MimeType, media.Size, media.FileModified, download == true);
        });

        // the round picture of a face (a person): cut out of the preview, only of photos the person may see
        app.MapGet("/faces/{faceId:long}/thumb", async (long faceId, HttpContext http, AppDbContext db, CurrentUser me, Faces.FaceCrops crops) =>
        {
            var face = await Faces.PeopleService.FaceAsync(db, me.RequiredId, faceId, http.RequestAborted);
            var data = face is { } f ? await crops.GetAsync(faceId, f.Hash, f.X, f.Y, f.Width, f.Height, http.RequestAborted) : null;
            if (data is null)
            {
                return Results.NotFound();
            }

            http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
            return Results.Bytes(data, "image/jpeg");
        });

        // a photo in the trash (its page): the small picture alone, as the photo was
        app.MapGet("/trash/{id:long}/thumb", async (long id, HttpContext http, AppDbContext db, CurrentUser me, ThumbnailCache cache)
            => await TrashService.HashAsync(db, me.RequiredId, id, http.RequestAborted) is { } hash ? await PictureAsync(hash, ThumbKind.Thumb, http, cache) : Results.NotFound());

        // the files of an import (the review page shows them before they are in the library)
        app.MapGet("/import/{token:guid}/thumb/{itemId:long}", (Guid token, long itemId, HttpContext http, AppDbContext db, CurrentUser me, ThumbnailCache cache)
            => ImportPicture(token, itemId, ThumbKind.Thumb, http, db, me, cache));
        app.MapGet("/import/{token:guid}/preview/{itemId:long}", (Guid token, long itemId, HttpContext http, AppDbContext db, CurrentUser me, ThumbnailCache cache)
            => ImportPicture(token, itemId, ThumbKind.Preview, http, db, me, cache));
        app.MapMethods("/import/{token:guid}/original/{itemId:long}", ["GET", "HEAD"], async (Guid token, long itemId, HttpContext http, AppDbContext db, CurrentUser me,
            StorageConnections connections, IConfiguration configuration) =>
        {
            var file = await ImportService.FileAsync(db, me.RequiredId, token, itemId, configuration["DataDirectory"] ?? "/data", http.RequestAborted);
            if (file?.LocalFile is { } local)
            {
                OriginalHeaders(http);
                return Results.File(local, Inline(file.MimeType) ? file.MimeType : "application/octet-stream", null,
                    new DateTimeOffset(DateTime.SpecifyKind(file.Modified, DateTimeKind.Utc)), enableRangeProcessing: true);
            }

            return file?.Storage is null || file.Path is null
                ? Results.NotFound()
                : await OriginalAsync(http, connections, file.Storage, file.Path, file.FileName, file.MimeType, file.Size, file.Modified, download: false);
        });

        // ---- a link for people without an account (/s/{token}): the grid, the viewer, the pictures, the originals and the ZIP of one album or list --------------
        var shared = app.MapGroup("/s/{token}").AllowAnonymous();
        shared.MapGet("/live/timeline", async (string token, HttpContext http, AppDbContext db, LibrarySettings settings, IMemoryCache memory) =>
            await OpenShareAsync(token, http, db, settings, memory) is { } view
                ? Timeline(await LibraryService.BucketsAsync(db, view.OwnerId, view.Scope, http.RequestAborted, rejected: RejectedPhotos.Hidden))
                : Results.NotFound());

        shared.MapGet("/live/items", async (string token, string? bucket, int? offset, int? limit, HttpContext http, AppDbContext db, LibrarySettings settings, IMemoryCache memory) =>
            await OpenShareAsync(token, http, db, settings, memory) is { } view
                ? Items(await LibraryService.ItemsAsync(db, view.OwnerId, view.Scope, bucket ?? string.Empty, offset ?? 0, limit ?? 500, http.RequestAborted,
                    rejected: RejectedPhotos.Hidden), favorites: false)
                : Results.NotFound());

        shared.MapGet("/live/media/{id:long}", async (string token, long id, HttpContext http, AppDbContext db, LibrarySettings settings, IMemoryCache memory, VideoTools tools) =>
        {
            if (await OpenShareAsync(token, http, db, settings, memory) is not { } view || await ShareService.FileAsync(db, view, id, http.RequestAborted) is null)
            {
                return Results.NotFound();
            }

            var d = await LibraryService.DetailAsync(db, view.OwnerId, id, http.RequestAborted);
            return d is null ? Results.NotFound() : Results.Json(Describe(d, view, tools.IsAvailable, VideoEndpoints.CanRender(tools)), Json);
        });

        shared.MapGet("/media/{id:long}/thumb", (string token, long id, HttpContext http, AppDbContext db, LibrarySettings settings, IMemoryCache memory, ThumbnailCache cache,
            DevelopRenderer renderer) => SharedPicture(token, id, ThumbKind.Thumb, http, db, settings, memory, cache, renderer));
        shared.MapGet("/media/{id:long}/preview", (string token, long id, HttpContext http, AppDbContext db, LibrarySettings settings, IMemoryCache memory, ThumbnailCache cache,
            DevelopRenderer renderer) => SharedPicture(token, id, ThumbKind.Preview, http, db, settings, memory, cache, renderer));

        // the original: a video always plays; a photo in full size and every download only when the link allows downloads
        shared.MapMethods("/media/{id:long}/original", ["GET", "HEAD"], async (string token, long id, bool? download, HttpContext http, AppDbContext db, LibrarySettings settings,
            IMemoryCache memory, StorageConnections connections) =>
        {
            if (await OpenShareAsync(token, http, db, settings, memory) is not { } view || await ShareService.FileAsync(db, view, id, http.RequestAborted) is not { } file
                || (!view.AllowDownload && (download == true || file.Type != MediaType.Video)))
            {
                return Results.NotFound();
            }

            // a trimmed or muted video: a link never gives its whole file (what was cut or silenced), only the edited render it plays
            if (file.RenderKey is not null)
            {
                return Results.NotFound();
            }

            return await OriginalAsync(http, connections, file.Storage, file.Path, file.FileName, file.MimeType, file.Size, file.Modified, download == true);
        });

        shared.MapGet("/zip", async (string token, HttpContext http, AppDbContext db, LibrarySettings settings, IMemoryCache memory, StorageConnections connections,
            VideoCache videos) =>
        {
            if (await OpenShareAsync(token, http, db, settings, memory) is not { AllowDownload: true } view)
            {
                return Results.NotFound();
            }

            await ZipAsync(http, connections, videos, view.Title, await ShareService.FilesAsync(db, view, http.RequestAborted));
            return Results.Empty;
        });

        // ---- the JSON of the grids and the viewer ----------------------------------------------------------------------------------
        var live = app.MapGroup("/live").AddEndpointFilter(Antiforgery);

        // ?rejected=hide: the switch "Abgelehnte ausblenden" of an album or a list (the other grids leave them out anyway)
        live.MapGet("/timeline", async (string? scope, string? rejected, HttpContext http, AppDbContext db, CurrentUser me, CancellationToken ct) =>
            Timeline(await LibraryService.BucketsAsync(db, me.RequiredId, MediaScope.Parse(scope), ct, GridFilter(http.Request.Query), RejectedOf(rejected))));

        live.MapGet("/items", async (string? scope, string? bucket, int? offset, int? limit, string? rejected, HttpContext http, AppDbContext db, CurrentUser me, CancellationToken ct) =>
            Items(await LibraryService.ItemsAsync(db, me.RequiredId, MediaScope.Parse(scope), bucket ?? string.Empty, offset ?? 0, limit ?? 500, ct, GridFilter(http.Request.Query),
                RejectedOf(rejected)), favorites: true));

        // the view Abgelehnt: "Alle in den Papierkorb" – every rejected photo the person sees, through the recorded trash (only where they are an Editor)
        live.MapPost("/rejected/trash", async (AppDbContext db, CurrentUser me, StorageConnections connections, CancellationToken ct) =>
        {
            var result = await RejectedService.TrashAllAsync(db, connections, me.RequiredId, ct);
            return Results.Json(new
            {
                moved = result.Moved,
                refused = result.Refused,
                errors = result.Errors,
                message = Text.T("Trash.Moved", result.Moved) + (result.Refused > 0 ? " " + Text.T("Trash.Refused", result.Refused) : string.Empty),
            }, Json);
        });

        // ---- the marks: stars, flag, colour, keywords, title, caption (written into the sidecar beside the file) ----------------------------
        live.MapPost("/media/{id:long}/marks", async (long id, MarksRequest body, AppDbContext db, CurrentUser me, StorageConnections connections, CancellationToken ct) =>
        {
            var flag = PhotoMarks.FlagOf(body.Flag);
            var label = PhotoMarks.LabelOf(body.Label);
            if (body.Rating is < 0 or > 5 || flag is null || label is null)
            {
                return Problem(Text.T("Marks.Error.Invalid"));
            }

            var marks = new PhotoMarks
            {
                Rating = body.Rating ?? 0, Flag = flag.Value, Label = label.Value, Keywords = body.Keywords ?? [], Title = body.Title ?? string.Empty,
                Caption = body.Caption ?? string.Empty, Creator = body.Creator ?? string.Empty, Copyright = body.Copyright ?? string.Empty,
            };
            var change = await MarkService.SetAsync(db, connections, me.RequiredId, id, null, marks, null, ct);
            return change.Status switch
            {
                ChangeStatus.Ok => Results.Json(new { marks = MarksJson(PhotoMarks.Of(change.Value!)), message = Text.T("Marks.Saved") }, Json),
                ChangeStatus.NotFound => Results.NotFound(),
                _ => Problem(change.Message),
            };
        });

        live.MapPost("/media/marks", async (MarksManyRequest body, AppDbContext db, CurrentUser me, StorageConnections connections, CancellationToken ct) =>
        {
            var flag = body.Flag is null ? null : PhotoMarks.FlagOf(body.Flag);
            var label = body.Label is null ? null : PhotoMarks.LabelOf(body.Label);
            if (body.Rating is < 0 or > 5 || (body.Flag is not null && flag is null) || (body.Label is not null && label is null))
            {
                return Problem(Text.T("Marks.Error.Invalid"));
            }

            var keyword = (body.Keyword ?? string.Empty).Trim();
            var result = await MarkService.ChangeManyAsync(db, connections, me.RequiredId, Ids(body.Ids), m => m with
            {
                Rating = body.Rating ?? m.Rating,
                Flag = flag ?? m.Flag,
                Label = label ?? m.Label,
                Keywords = keyword.Length == 0 ? m.Keywords : [.. m.Keywords, keyword],
            }, ct);
            return Results.Json(new
            {
                changed = result.Changed,
                refused = result.Refused,
                errors = result.Errors,
                message = Text.T("Marks.Changed", result.Changed) + (result.Refused > 0 ? " " + Text.T("Marks.Refused", result.Refused) : string.Empty),
            }, Json);
        });

        // the keywords there are (the field of the viewer suggests them)
        live.MapGet("/keywords", async (string? q, AppDbContext db, CurrentUser me, CancellationToken ct) =>
            Results.Json(new { keywords = await LibraryService.KeywordsAsync(db, me.RequiredId, q, ct) }, Json));

        // what is set on a video (the edit mode of the viewer): the change of the API, the detail after it
        live.MapPost("/media/{id:long}/video", async (long id, JsonElement body, AppDbContext db, CurrentUser me, StorageConnections connections, VideoTools tools, CancellationToken ct) =>
        {
            var change = await MarkService.SetVideoAsync(db, connections, me.RequiredId, id, null, body, ct);
            if (change.Status == ChangeStatus.NotFound)
            {
                return Results.NotFound();
            }

            if (!change.Ok)
            {
                return Results.Json(new { error = change.Message, field = change.Field }, Json, statusCode: StatusCodes.Status422UnprocessableEntity);
            }

            var d = await LibraryService.DetailAsync(db, me.RequiredId, id, ct);
            return d is null ? Results.NotFound() : Results.Json(Describe(d, null, tools.IsAvailable, VideoEndpoints.CanRender(tools)), Json);
        });

        // "Verbessern": what the sidecar has and the looks; the change names the fields that changed, the others keep what the sidecar has
        live.MapGet("/media/{id:long}/develop", async (long id, AppDbContext db, CurrentUser me, StorageConnections connections, CancellationToken ct) =>
        {
            var tone = await PhotoToneService.OpenAsync(db, connections, me.RequiredId, id, null, ct);
            return tone.Ok ? Results.Json(ToneJson(tone.Value!), Json) : Refused(tone);
        });

        live.MapPost("/media/{id:long}/develop", async (long id, JsonElement body, AppDbContext db, CurrentUser me, StorageConnections connections, VideoTools tools, ImageEditService edits, CancellationToken ct) =>
        {
            var found = await PhotoToneService.FindAsync(db, me.RequiredId, id, null, ct);
            if (!found.Ok)
            {
                return Refused(found);
            }

            try
            {
                DevelopSettings.Merge(DevelopSettings.Default, body);
            }
            catch (JsonException)
            {
                return Refused(LibraryChange<Media>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.Body")));
            }

            var change = await MarkService.SetAsync(db, connections, me.RequiredId, id, null, null, current => DevelopSettings.Merge(current, body).Clamped(), ct);
            if (!change.Ok)
            {
                return Refused(change);
            }

            var d = await LibraryService.DetailAsync(db, me.RequiredId, id, ct);
            return d is null ? Results.NotFound() : Results.Json(Describe(d, null, tools.IsAvailable, VideoEndpoints.CanRender(tools), await edits.OffersAsync(d, ct)), Json);
        });

        live.MapGet("/media/{id:long}", async (long id, AppDbContext db, CurrentUser me, VideoTools tools, ImageEditService edits, CancellationToken ct) =>
        {
            var d = await LibraryService.DetailAsync(db, me.RequiredId, id, ct);
            return d is null ? Results.NotFound() : Results.Json(Describe(d, null, tools.IsAvailable, VideoEndpoints.CanRender(tools), await edits.OffersAsync(d, ct)), Json);
        });

        live.MapPost("/media/favorite", async (IdsRequest body, AppDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            var ids = Ids(body.Ids);
            var changed = await LibraryService.SetFavoriteAsync(db, me.RequiredId, ids, body.On, ct);
            return Results.Json(new { changed }, Json);
        });

        live.MapPost("/media/trash", async (IdsRequest body, AppDbContext db, CurrentUser me, StorageConnections connections, CancellationToken ct) =>
        {
            var result = await MediaActions.TrashAsync(db, connections, me.RequiredId, Ids(body.Ids), ct);
            return Results.Json(new
            {
                moved = result.Moved,
                refused = result.Refused,
                errors = result.Errors,
                message = Text.T("Trash.Moved", result.Moved) + (result.Refused > 0 ? " " + Text.T("Trash.Refused", result.Refused) : string.Empty),
            }, Json);
        });

        // ---- photos into albums, and back ------------------------------------------------------------------------------------
        live.MapPost("/albums/choices", async (ChoicesRequest body, AppDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            var choices = body.For switch
            {
                "photos" => await AlbumService.ForPhotosAsync(db, me.RequiredId, Ids(body.Ids), ct),
                "merge" => await AlbumService.ForMergeAsync(db, me.RequiredId, body.Album ?? 0, ct),
                "place" => await AlbumService.ForPlaceAsync(db, me.RequiredId, body.Storage ?? 0, body.Album, ct),
                "import" => await AlbumService.ForImportAsync(db, me.RequiredId, Dates.ParseIso(body.From), Dates.ParseIso(body.To), ct),
                _ => null,
            };
            return choices is null ? Problem(Text.T("Marks.Error.ReadOnly")) : Results.Json(choices, Json);
        });
        live.MapPost("/media/move", async (MoveRequest body, AppDbContext db, CurrentUser me, LibrarySettings settings, StorageConnections connections, CancellationToken ct) =>
        {
            var step = body.New is { } album
                ? await AlbumService.MoveToNewAsync(db, connections, settings.Current, me.RequiredId, Ids(body.Ids),
                    new AlbumInput(album.Storage, album.Parent, Dates.ParseIso(album.Date), album.Title, null, null), ct)
                : await AlbumService.MoveToAsync(db, connections, me.RequiredId, Ids(body.Ids), body.Album ?? 0, ct);
            return step.Ok ? Results.Json(step.Value, Json) : Refused(step);
        });
        live.MapPost("/media/move/undo", async (UndoMoveRequest body, AppDbContext db, CurrentUser me, StorageConnections connections, CancellationToken ct) =>
        {
            var back = await AlbumService.UndoMoveAsync(db, connections, me.RequiredId, body.Album, (body.Photos ?? []).Where(p => p.Name is not null).Take(5000).ToList(), body.Made, ct);
            return back.Ok ? Results.Json(new { moved = back.Value.Moved, errors = back.Value.Errors }, Json) : Refused(back);
        });
        live.MapPost("/albums/{id:long}/merge", async (long id, MergeRequest body, AppDbContext db, CurrentUser me, StorageConnections connections, CancellationToken ct) =>
        {
            var step = await AlbumService.MergeAsync(db, connections, me.RequiredId, id, body.Into, body.After, ct);
            return step.Ok ? Results.Json(step.Value, Json) : Refused(step);
        });
        live.MapPost("/media/restore", async (IdsRequest body, AppDbContext db, CurrentUser me, StorageConnections connections, CancellationToken ct) =>
        {
            var (restored, errors) = await TrashService.RestorePhotosAsync(db, connections, me.RequiredId, Ids(body.Ids), ct);
            return Results.Json(new { moved = restored, errors }, Json);
        });

        // ---- the faces of a photo (the viewer: "who is this?") -----------------------------------------------------------------
        live.MapGet("/people/names", async (AppDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            var names = await Faces.PeopleService.NamesAsync(db, me.RequiredId, ct);
            return Results.Json(new { names = names.Select(n => n.Name) }, Json);
        });

        live.MapPost("/faces/{faceId:long}/name", async (long faceId, NameRequest body, AppDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            var outcome = await Faces.PeopleService.AssignAsync(db, me.RequiredId, [faceId], body.Name, ct);
            return outcome.NotAllowed ? Results.NotFound()
                : outcome.Ok ? Results.Json(new { person = outcome.Value, message = Text.T("People.Named", Faces.PeopleService.Clean(body.Name)!) }, Json)
                : Problem(outcome.Error);
        });

        live.MapPost("/faces/{faceId:long}/ignore", async (long faceId, AppDbContext db, CurrentUser me, CancellationToken ct)
            => await Faces.PeopleService.IgnoreAsync(db, me.RequiredId, faceId, ct) ? Results.Json(new { ok = true, message = Text.T("People.Ignored") }, Json) : Results.NotFound());

        live.MapGet("/lists", async (AppDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            var lists = await CollectionService.TargetsAsync(db, me.RequiredId, ct);
            return Results.Json(new { lists = lists.Select(l => new { id = l.Id, name = l.Name, colour = l.Colour }) }, Json);
        });

        live.MapPost("/lists", async (NameRequest body, AppDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            var outcome = await CollectionService.QuickCreateAsync(db, me.RequiredId, body.Name, ct);
            return outcome.Ok ? Results.Json(new { id = outcome.Value.Id, name = outcome.Value.Name }, Json) : Problem(outcome.Error);
        });

        live.MapPost("/lists/{id:long}/add", async (long id, IdsRequest body, AppDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            var added = await CollectionService.AddAsync(db, me.RequiredId, id, Ids(body.Ids), ct);
            return added is null ? Results.NotFound() : Results.Json(new { added, message = Text.T("Lists.Added", added) }, Json);
        });

        live.MapPost("/lists/{id:long}/remove", async (long id, IdsRequest body, AppDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            var removed = await CollectionService.RemoveAsync(db, me.RequiredId, id, Ids(body.Ids), ct);
            return removed is null ? Results.NotFound() : Results.Json(new { removed, message = Text.T("Lists.Removed", removed) }, Json);
        });

        live.MapPost("/duplicates/dismiss", async (IdsRequest body, AppDbContext db, CurrentUser me, CancellationToken ct) =>
            Results.Json(new { dismissed = await DuplicateService.DismissAsync(db, me.RequiredId, Ids(body.Ids), ct) }, Json));

        // the folders of a storage (the pickers of the import: its source and its target)
        live.MapGet("/storages/{id:long}/folders", async (long id, string? path, AppDbContext db, CurrentUser me, StorageConnections connections, CancellationToken ct) =>
        {
            var list = await ImportService.FoldersAsync(db, connections, me.RequiredId, id, path, ct);
            return list.Status == ChangeStatus.NotFound ? Results.NotFound()
                : !list.Ok ? Problem(list.Message)
                : Results.Json(new { path = list.Value!.Path, folders = list.Value.Folders.Select(f => new { name = f.Name, path = f.Path }), files = list.Value.Files }, Json);
        });

        // the suggestions of the search of the header bar: albums, lists and places (the photos are on the page of the results)
        live.MapGet("/suggest", async (string? q, int? limit, AppDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            var text = (q ?? string.Empty).Trim();
            if (text.Length < 2)
            {
                return Results.Json(new { groups = Array.Empty<object>() }, Json);
            }

            var take = Math.Clamp(limit ?? 8, 1, 20);
            var albums = await AlbumService.ListAsync(db, me.RequiredId, new AlbumCriteria(text, null, null, "date", true, 1, take), ct);
            var lists = await CollectionService.ListAsync(db, me.RequiredId, new CollectionCriteria(text, null, "name", false, 1, 4), ct);
            var places = await LibraryService.SuggestPlacesAsync(db, me.RequiredId, text, 4, ct); // a town by its German name too ("Mailand" finds Milan)
            var people = await Faces.PeopleService.ListAsync(db, me.RequiredId, new Faces.PeopleCriteria(text, "named", "count", true, 1, 4), ct);
            var groups = new List<object>();
            if (people.Items.Count > 0)
            {
                groups.Add(new
                {
                    name = Text.T("People.Title"),
                    items = people.Items.Select(p => new { title = p.Name, text = Text.T("People.Photos", p.Photos), href = $"/People/View/{p.Id}", icon = "user", kind = "person", id = p.Id.ToString(CultureInfo.InvariantCulture) }),
                });
            }

            if (albums.Items.Count > 0)
            {
                groups.Add(new
                {
                    name = Text.T("Albums.Title"),
                    items = albums.Items.Select(a => new { title = a.Name, text = AlbumText.Line(a), href = $"/Albums/View/{a.Id}", icon = "album", kind = "album", id = a.Id.ToString(CultureInfo.InvariantCulture) }),
                });
            }

            if (lists.Items.Count > 0)
            {
                groups.Add(new
                {
                    name = Text.T("Lists.Title"),
                    items = lists.Items.Select(l => new { title = l.Name, text = Text.T("Explore.Count", l.Count), href = $"/Lists/View/{l.Id}", icon = "list", kind = "list", id = l.Id.ToString(CultureInfo.InvariantCulture) }),
                });
            }

            if (places.Count > 0)
            {
                groups.Add(new
                {
                    name = Text.T("Explore.Places"),
                    items = places.Select(p => new
                    {
                        title = p.Title, text = p.Country + " · " + Text.T("Explore.Count", p.Count), href = p.Href, icon = "map-pin", kind = "place", id = p.Key,
                    }),
                });
            }

            return Results.Json(new { groups }, Json);
        });

        // ---- the import -----------------------------------------------------------------------------------------------------------
        // an upload: into the import folder of the library chosen ({ "library": "<id>" }, else the default one), where it has one
        live.MapPost("/import", async (HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections, CancellationToken ct) =>
        {
            if ((await AlbumService.TargetsAsync(db, me.RequiredId, ct)).Count == 0)
            {
                return Results.NotFound();
            }

            long? library = null;
            if (http.Request.ContentLength > 0 || http.Request.HasJsonContentType())
            {
                try
                {
                    var body = await http.Request.ReadFromJsonAsync<UploadRequest>(Json, ct);
                    library = long.TryParse(body?.Library, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    // no library chosen: the default one
                }
            }

            var token = await ImportService.CreateUploadAsync(db, connections, me.RequiredId, library, ct);
            return Results.Json(new { token }, Json);
        });

        live.MapPost("/import/{token:guid}/files", async (Guid token, HttpContext http, AppDbContext db, CurrentUser me, LibrarySettings settings, StorageConnections connections,
            IConfiguration configuration) =>
        {
            var name = Uri.UnescapeDataString(http.Request.Headers["X-File-Name"].ToString());
            var relative = Uri.UnescapeDataString(http.Request.Headers["X-Relative-Path"].ToString());
            DateTimeOffset? modified = long.TryParse(http.Request.Headers["X-File-Modified"].ToString(), out var ms) && ms > 0 && ms < 253402300799999
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null; // the time of the file on the device (lastModified)
            var error = await ImportService.AddUploadAsync(db, me.RequiredId, token, configuration["DataDirectory"] ?? "/data", name, relative, http.Request.Body, http.Request.ContentLength,
                settings.Current, modified, connections, http.RequestAborted);
            return error is null ? Results.Json(new { ok = true }, Json) : Problem(error);
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());

        live.MapPost("/import/{token:guid}/analyze", async (Guid token, AppDbContext db, CurrentUser me, ImportWorker worker, CancellationToken ct) =>
        {
            var started = await ImportService.StartAnalysisAsync(db, me.RequiredId, token, ct);
            worker.Wake();
            return started ? Results.Json(new { ok = true }, Json) : Results.NotFound();
        });

        // version: the review as it is now (a page left open asks when somebody comes back to it); albums: how many of a done import the scan has read
        live.MapGet("/import/{token:guid}/status", async (Guid token, AppDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            var s = await db.ImportSessions.AsNoTracking().FirstOrDefaultAsync(x => x.Token == token && x.UserId == me.RequiredId, ct);
            return s is null ? Results.NotFound() : Results.Json(new
            {
                state = s.State.ToString().ToLowerInvariant(),
                total = s.TotalCount,
                done = s.DoneCount,
                imported = s.ImportedCount,
                failed = s.FailedCount,
                message = s.Message,
                version = ImportService.VersionOf(s),
                albums = s.State == ImportState.Done ? await ImportService.AlbumsShownAsync(db, s, ct) : 0,
            }, Json);
        });

        // ---- the scans (administration) --------------------------------------------------------------------------------------------
        live.MapPost("/storages/{id:long}/scan", async (long id, AppDbContext db, CurrentUser me, LibraryScanner scanner, CancellationToken ct) =>
        {
            if (!me.IsAdmin || !await db.Storages.AnyAsync(s => s.Id == id && s.IsActive && s.IsLibrary, ct))
            {
                return Results.NotFound();
            }

            scanner.Request(id);
            return Results.Json(new { ok = true, message = Text.T("Scan.Started") }, Json);
        });

        live.MapGet("/scans", (CurrentUser me, LibraryScanner scanner) => !me.IsAdmin ? Results.NotFound() : Results.Json(new
        {
            scans = scanner.Progress.Select(p => new
            {
                id = p.StorageId,
                name = p.StorageName,
                phase = p.Phase,
                phaseText = Text.T("Scan.Phase." + p.Phase),
                running = p.Running,
                folders = p.Folders,
                files = p.Files,
                toIndex = p.ToIndex,
                indexed = p.Indexed,
                failed = p.Failed,
                current = p.Current,
                result = p.Result,
            }),
        }, Json));
    }

    // ---- pictures ------------------------------------------------------------------------------------------------------------------

    /// <summary>A thumbnail or a preview from the cache. The address carries the start of the content hash (<c>?v=</c>), so the browser keeps it for a year.</summary>
    private static async Task<IResult> Picture(long id, ThumbKind kind, HttpContext http, AppDbContext db, CurrentUser me, ThumbnailCache cache, DevelopRenderer renderer)
    {
        var media = await LibraryService.FindAsync(db, me.RequiredId, id, http.RequestAborted);
        return media is null ? Results.NotFound() : await MediaPictureAsync(media, kind, http, cache, renderer);
    }

    /// <summary>A thumbnail or a preview of a photo of a link (only of the album or the list it shows).</summary>
    private static async Task<IResult> SharedPicture(string token, long id, ThumbKind kind, HttpContext http, AppDbContext db, LibrarySettings settings, IMemoryCache memory,
        ThumbnailCache cache, DevelopRenderer renderer)
    {
        var view = await OpenShareAsync(token, http, db, settings, memory);
        var file = view is null ? null : await ShareService.FileAsync(db, view, id, http.RequestAborted);
        if (file is null)
        {
            return Results.NotFound();
        }

        var media = await db.Media.AsNoTracking().Include(m => m.Storage).FirstOrDefaultAsync(m => m.Id == id, http.RequestAborted);
        return media is null ? await PictureAsync(file.Hash, kind, http, cache)
            : await MediaPictureAsync(media, kind, http, cache, renderer, edited: VideoEndpoints.LinkPlaysRender(media));
    }

    /// <summary>
    /// The picture of a photo: developed when it has a development and the address asks for it (<c>?v=</c> the start of the key of the development, or no version),
    /// else as it is (an address with the content hash keeps showing the photo as it was). <paramref name="edited"/> (a link of a trimmed or muted video, whose
    /// whole file the visitor never gets): only the edited cover picture, whatever the address asks – while it cannot be made 503, never the picture of the
    /// whole video, which may show what was cut.
    /// </summary>
    private static async Task<IResult> MediaPictureAsync(Media media, ThumbKind kind, HttpContext http, ThumbnailCache cache, DevelopRenderer renderer, bool edited = false)
    {
        var version = http.Request.Query["v"].ToString();
        if (media.DevelopHash is { } key && (edited || version.Length == 0 || key.StartsWith(version, StringComparison.Ordinal)))
        {
            var current = version.Length > 0 && key.StartsWith(version, StringComparison.Ordinal);
            var etag = $"\"{key}{(kind == ThumbKind.Thumb ? "t" : "p")}\"";
            if (http.Request.Headers.IfNoneMatch.ToString().Contains(etag, StringComparison.Ordinal))
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            if (await renderer.ReadAsync(media, kind, http.RequestAborted) is { } developed)
            {
                http.Response.Headers.CacheControl = current ? "private, max-age=31536000, immutable" : "private, no-cache";
                http.Response.Headers.ETag = etag;
                return Results.Bytes(developed, "image/jpeg");
            }

            if (edited)
            {
                http.Response.Headers.CacheControl = "no-store";
                http.Response.Headers.RetryAfter = "10";
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            // the developed picture cannot be made now (the original cannot be read for the moment …): the picture as it is, kept by nobody
            return await PictureAsync(media.ContentHash, kind, http, cache, undeveloped: true);
        }

        // (an edited video without a key of its own shows the frame of the unedited tile: it lies inside the range)
        return await PictureAsync(media.ContentHash, kind, http, cache);
    }

    /// <summary>The longest text of a tone in an address (all of its tools take about 600).</summary>
    private const int MaxToneText = 4000;

    /// <summary>The tone an address names (<c>s</c>: the values that are not 0 as JSON; none: the photo without a tone); null when it is no tone.</summary>
    internal static DevelopSettings? ToneOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return DevelopSettings.Default;
        }

        if (text.Length > MaxToneText)
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(text);
            return DevelopSettings.Merge(DevelopSettings.Default, json.RootElement).Clamped();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The draft of a photo (<see cref="DevelopRenderer.DraftAsync"/>), kept by nobody; null when there is none.</summary>
    internal static async Task<IResult?> DraftAsync(Media media, DevelopSettings tone, int? edge, HttpContext http, DevelopRenderer renderer)
    {
        if (await renderer.DraftAsync(media, tone, edge ?? 1280, http.RequestAborted) is not { } data)
        {
            return null;
        }

        http.Response.Headers.CacheControl = "no-store";
        return Results.Bytes(data, "image/jpeg");
    }

    /// <summary>What "Verbessern" starts with: every value of the development, and the looks with theirs.</summary>
    internal static object ToneJson(PhotoTone tone) => new { develop = tone.Develop, looks = tone.Looks.Select(l => new { key = l.Key, name = l.Name, develop = l.Tone }) };

    /// <summary>The header of a picture of a photo with a development that is answered undeveloped, because the developed one cannot be made now.</summary>
    public const string PictureHeader = "X-MatPhoto-Picture";

    /// <summary>
    /// Marks the answer of a picture as the undeveloped stand-in of a developed one (<see cref="PictureHeader"/>: <c>undeveloped</c>): nobody may keep it – not the
    /// browser, its service worker or an app under the version of the developed picture –, so the next request asks for the developed one again.
    /// </summary>
    internal static void Undeveloped(HttpResponse response)
    {
        response.Headers[PictureHeader] = "undeveloped";
        response.Headers.CacheControl = "no-store";
    }

    private static async Task<IResult> PictureAsync(string hash, ThumbKind kind, HttpContext http, ThumbnailCache cache, bool undeveloped = false)
    {
        var etag = new EntityTagHeaderValue($"\"{hash}{(kind == ThumbKind.Thumb ? "t" : "p")}\"");
        if (!undeveloped && http.Request.Headers.IfNoneMatch.ToString().Contains(etag.Tag.ToString(), StringComparison.Ordinal))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        var data = hash.Length > 0 ? await cache.ReadAsync(hash, kind, http.RequestAborted) : null;
        if (data is null)
        {
            return Results.NotFound();
        }

        if (undeveloped)
        {
            Undeveloped(http.Response);
            return Results.Bytes(data, "image/jpeg");
        }

        http.Response.Headers.CacheControl = http.Request.Query.ContainsKey("v") ? "private, max-age=31536000, immutable" : "private, no-cache";
        http.Response.Headers.ETag = etag.ToString();
        return Results.Bytes(data, "image/jpeg");
    }

    /// <summary>What a grid of the web does with the rejected photos: <c>?rejected=hide</c> leaves them out of an album or a list too.</summary>
    private static RejectedPhotos RejectedOf(string? rejected) =>
        string.Equals(rejected, "hide", StringComparison.OrdinalIgnoreCase) ? RejectedPhotos.Hidden : RejectedPhotos.ByScope;

    /// <summary>The filter of a grid from its address: <c>r</c> at least so many stars, <c>flag</c> pick/reject/none, <c>label</c> a colour, <c>kw</c> a keyword.</summary>
    private static MarkFilter? GridFilter(IQueryCollection query)
    {
        var rating = int.TryParse(query["r"], NumberStyles.None, CultureInfo.InvariantCulture, out var r) ? Math.Clamp(r, 0, 5) : 0;
        var flag = query.ContainsKey("flag") ? PhotoMarks.FlagOf(query["flag"]) : null;
        var label = query.ContainsKey("label") ? PhotoMarks.LabelOf(query["label"]) : null;
        var keyword = query["kw"].ToString().Trim();
        var filter = new MarkFilter { MinRating = rating, Flag = flag, Label = label, Keyword = keyword.Length > 200 ? keyword[..200] : keyword };
        return filter.IsEmpty ? null : filter;
    }

    private static object MarksJson(PhotoMarks m) => new
    {
        rating = m.Rating,
        flag = PhotoMarks.FlagName(m.Flag),
        label = PhotoMarks.LabelName(m.Label),
        keywords = m.Keywords,
        title = m.Title,
        caption = m.Caption,
        creator = m.Creator,
        copyright = m.Copyright,
    };

    /// <summary>
    /// The file itself: from a local storage with the ranges of ASP.NET Core; from a remote one streamed from the asked offset (one range: what a video player asks).
    /// Shown inline only for pictures and videos (never SVG or HTML), always with a sandbox.
    /// </summary>
    /// <summary>Images and videos are shown in the page; anything else (and SVG, which could hold a script) only downloads.</summary>
    private static bool Inline(string mime)
        => (mime.StartsWith("image/", StringComparison.Ordinal) || mime.StartsWith("video/", StringComparison.Ordinal)) && mime != "image/svg+xml";

    /// <summary>An original gets a policy of its own: nothing runs, nothing loads.</summary>
    internal static void OriginalHeaders(HttpContext http)
    {
        var headers = http.Response.Headers;
        headers[HeaderNames.XContentTypeOptions] = "nosniff";
        headers.CacheControl = "private, max-age=3600";
        headers.ContentSecurityPolicy = "default-src 'none'; img-src 'self' data:; media-src 'self'; sandbox; frame-ancestors 'self'";
    }

    /// <summary>The thumbnail or the preview of a file of an import (only of the person's own imports).</summary>
    private static async Task<IResult> ImportPicture(Guid token, long itemId, ThumbKind kind, HttpContext http, AppDbContext db, CurrentUser me, ThumbnailCache cache)
    {
        var hash = await ImportService.ItemHashAsync(db, me.RequiredId, token, itemId, http.RequestAborted);
        var data = hash is null ? null : await cache.ReadAsync(hash, kind, http.RequestAborted);
        if (data is null)
        {
            return Results.NotFound();
        }

        http.Response.Headers.CacheControl = "private, max-age=3600";
        return Results.Bytes(data, "image/jpeg");
    }

    public static async Task<IResult> OriginalAsync(HttpContext http, StorageConnections connections, Storage storage, string path, string fileName, string mime, long size, DateTime modified,
        bool download)
    {
        var inline = !download && Inline(mime);
        var type = inline ? mime : "application/octet-stream";
        var headers = http.Response.Headers;
        OriginalHeaders(http);
        var lastModified = new DateTimeOffset(DateTime.SpecifyKind(modified, DateTimeKind.Utc));
        var provider = connections.Create(storage);
        if (provider.LocalPathOf(path) is { } local)
        {
            return Results.File(local, type, inline ? null : fileName, lastModified, enableRangeProcessing: true);
        }

        if (!inline || download)
        {
            headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = fileName }.ToString();
        }

        headers.AcceptRanges = "bytes";
        headers.LastModified = lastModified.ToString("R", CultureInfo.InvariantCulture);
        long from = 0, to = size - 1;
        var ranged = false;
        if (RangeHeaderValue.TryParse(http.Request.Headers.Range.ToString(), out var range) && range.Unit == "bytes" && range.Ranges.Count == 1 && size > 0)
        {
            var r = range.Ranges.First();
            if (r.From is { } f)
            {
                from = f;
                to = r.To is { } t ? Math.Min(t, size - 1) : size - 1;
            }
            else if (r.To is { } suffix)
            {
                from = Math.Max(0, size - suffix);
            }

            if (from > to || from >= size)
            {
                headers.ContentRange = $"bytes */{size}";
                return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
            }

            ranged = true;
        }

        var length = to - from + 1;
        http.Response.StatusCode = ranged ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
        http.Response.ContentType = type;
        http.Response.ContentLength = length;
        if (ranged)
        {
            headers.ContentRange = $"bytes {from}-{to}/{size}";
        }

        if (HttpMethods.IsHead(http.Request.Method))
        {
            return Results.Empty;
        }

        try
        {
            await using var stream = await provider.OpenReadAsync(path, from, http.RequestAborted);
            var buffer = new byte[81920];
            var left = length;
            while (left > 0)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), http.RequestAborted);
                if (read == 0)
                {
                    break;
                }

                await http.Response.Body.WriteAsync(buffer.AsMemory(0, read), http.RequestAborted);
                left -= read;
            }
        }
        catch (OperationCanceledException)
        {
            // the player asked for another range
        }
        catch (Exception ex) when (!http.Response.HasStarted)
        {
            return Problem(StorageErrors.Message(ex));
        }

        return Results.Empty;
    }

    // ---- links -----------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The link of a request of a visitor, kept 30 seconds in memory (a grid asks for hundreds of thumbnails); a link that does not open is not kept, and a change or
    /// the withdrawal of a link forgets it at once (<see cref="ForgetShare"/>).
    /// </summary>
    internal static async Task<SharedView?> OpenShareAsync(string token, HttpContext http, AppDbContext db, LibrarySettings settings, IMemoryCache memory)
    {
        http.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        if (!settings.Current.SharingEnabled || !ShareService.IsToken(token))
        {
            return null;
        }

        var key = "share:" + token;
        if (memory.TryGetValue(key, out SharedView? kept) && kept is not null)
        {
            return kept;
        }

        var view = await ShareService.OpenAsync(db, token, true, http.RequestAborted);
        if (view is not null)
        {
            memory.Set(key, view, TimeSpan.FromSeconds(30));
        }

        return view;
    }

    /// <summary>Forgets what is kept of a link (after it was changed or withdrawn).</summary>
    public static void ForgetShare(IMemoryCache memory, string token) => memory.Remove("share:" + token);

    /// <summary>
    /// Every file of a link as one ZIP, streamed while it is read from the storages (stored, not compressed: photos and videos are compressed already). Two files of
    /// the same name get " (2)"; a file that cannot be read is left out. A trimmed or muted video (<see cref="SharedFile.RenderKey"/>) goes in as its edited
    /// render, "… (bearbeitet).mp4", when that is made – else it is left out: the visitor gets nothing of what was cut or silenced.
    /// </summary>
    private static async Task ZipAsync(HttpContext http, StorageConnections connections, VideoCache videos, string title, IReadOnlyList<SharedFile> files)
    {
        var ct = http.RequestAborted;
        var name = string.Concat(title.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c)).Trim();
        http.Response.ContentType = "application/zip";
        http.Response.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = (name.Length == 0 ? "MatPhoto" : name) + ".zip" }.ToString();
        http.Response.Headers.CacheControl = "no-store";
        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpBodyControlFeature>() is { } body)
        {
            body.AllowSynchronousIO = true; // the end of the archive may be written without await
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var zip = await System.IO.Compression.ZipArchive.CreateAsync(http.Response.Body, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct);
        foreach (var file in files)
        {
            try
            {
                Stream source;
                string fileName;
                DateTime modified;
                if (file.RenderKey is { } key)
                {
                    if (await videos.OpenReadAsync(key, CacheKind.Render, ct) is not { } render)
                    {
                        continue;
                    }

                    (source, modified) = render;
                    fileName = Text.T("Viewer.EditedVideoFile", Path.GetFileNameWithoutExtension(file.FileName));
                }
                else
                {
                    source = await connections.Create(file.Storage).OpenReadAsync(file.Path, 0, ct);
                    (fileName, modified) = (file.FileName, file.Modified);
                }

                await using (source)
                {
                    var entryName = fileName;
                    for (var n = 2; !used.Add(entryName); n++)
                    {
                        entryName = $"{Path.GetFileNameWithoutExtension(fileName)} ({n}){Path.GetExtension(fileName)}";
                    }

                    var entry = zip.CreateEntry(entryName, System.IO.Compression.CompressionLevel.NoCompression);
                    entry.LastWriteTime = new DateTimeOffset(DateTime.SpecifyKind(modified, DateTimeKind.Utc));
                    await using var target = await entry.OpenAsync(ct);
                    await source.CopyToAsync(target, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                StorageErrors.Log?.LogWarning(ex, "A file of a link could not be read for the ZIP: {Path}", file.Path);
            }
        }
    }

    // ---- what the grids and the viewer show ------------------------------------------------------------------------------------------------

    private static IResult Timeline(IReadOnlyList<TimelineBucket>? buckets) => buckets is null ? Results.NotFound() : Results.Json(new
    {
        buckets = buckets.Select(b => new { k = b.Key, y = b.Year, m = b.Month, n = b.Count, label = BucketLabel(b) }),
        total = buckets.Sum(b => b.Count),
    }, Json);

    private static IResult Items(IReadOnlyList<GridItem>? items, bool favorites) => items is null ? Results.NotFound() : Results.Json(new
    {
        items = items.Select(i => new
        {
            i = i.Id,
            w = i.Width,
            h = i.Height,
            k = i.Hash.Length >= 12 ? i.Hash[..12] : i.Hash,
            v = i.Type == MediaType.Video ? Math.Max(1, i.DurationMs ?? 1) : 0,
            l = i.Live ? 1 : 0,
            f = favorites && i.Favorite ? 1 : 0,
            t = i.HasThumb ? 1 : 0,
            d = i.Date.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture),

            // the marks on the tile (not for the visitors of a link)
            r = favorites ? i.Rating : 0,
            p = favorites ? (int)i.Flag : 0,
            c = favorites ? (int)i.Label : 0,
        }),
    }, Json);

    /// <summary>The info of the viewer; for a visitor of a link (<paramref name="share"/>) without the place, the album, the people and anything of the person who shared it.</summary>
    internal static object Describe(MediaDetail d, SharedView? share, bool videoTools, bool renders, bool pixel = false)
    {
        var culture = CultureInfo.CurrentUICulture;
        var rows = new List<object>();
        void Row(string icon, string label, string? value, string? secondary = null, string? href = null)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                rows.Add(new { icon, label, value, secondary, href });
            }
        }

        var date = d.TakenDate ?? d.SortDate;
        Row("calendar", Text.T("Viewer.Taken"), date.ToString("D", culture) + ", " + date.ToString("t", culture), Text.T("Viewer.DateSource." + d.DateSource));
        var camera = string.Join(" ", new[] { d.CameraMake, d.CameraModel }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
        if (d.CameraModel is not null && d.CameraMake is not null && d.CameraModel.StartsWith(d.CameraMake, StringComparison.OrdinalIgnoreCase))
        {
            camera = d.CameraModel;
        }

        var exposure = string.Join(" · ", new[]
        {
            d.FNumber is { } f ? "ƒ/" + f.ToString("0.#", culture) : null,
            d.ExposureTime is { } e ? (e >= 1 ? e.ToString("0.#", culture) + " s" : "1/" + Math.Round(1 / e).ToString(culture) + " s") : null,
            d.FocalLength is { } fl ? fl.ToString("0.#", culture) + " mm" : null,
            d.Iso is { } iso ? "ISO " + iso.ToString(culture) : null,
        }.Where(s => s is not null));
        Row("camera", Text.T("Viewer.Camera"), camera, string.Join(" · ", new[] { d.LensModel, exposure }.Where(s => !string.IsNullOrWhiteSpace(s))));
        var size = d.Width > 0 ? $"{d.Width} × {d.Height}" + (d.Type == MediaType.Photo ? $" · {Math.Round(d.Width * (double)d.Height / 1_000_000, 1).ToString(culture)} MP" : string.Empty) : null;
        Row(d.Type == MediaType.Video ? "video" : "image", d.FileName, string.Join(" · ", new[] { size, Ui.Bytes(d.Size) }.Where(s => s is not null)),
            d.Type == MediaType.Video ? VideoLine(d, videoTools) : null);
        if (share is null && (d.City is not null || d.Latitude is not null))
        {
            // in the UI language ("München, Bayern, Deutschland"; "Wien, Österreich" as "Vienna, Austria"); the link keeps the stored key
            var place = GeoPlaces.Line(d.CountryCode, d.City, d.Region, d.Country);
            var position = d.Latitude is { } lat && d.Longitude is { } lon
                ? lat.ToString("0.#####", CultureInfo.InvariantCulture) + ", " + lon.ToString("0.#####", CultureInfo.InvariantCulture) + (d.Altitude is { } alt ? $" · {Math.Round(alt).ToString(culture)} m" : string.Empty)
                : null;
            Row("map-pin", Text.T("Viewer.Place"), place.Length > 0 ? place : position, place.Length > 0 ? position : null,
                d.CountryCode is null ? null : "/Explore/View?scope=" + Uri.EscapeDataString(d.City is null ? $"place:{d.CountryCode}" : $"place:{d.CountryCode}/{d.City}"));
        }

        if (share is null)
        {
            Row("album", Text.T("Viewer.Album"), d.AlbumName, d.StorageName + " · " + d.Path, "/Albums/View/" + d.AlbumId.ToString(CultureInfo.InvariantCulture));
        }

        var traits = Enum.GetValues<MediaTraits>().Where(t => t is not MediaTraits.None and not MediaTraits.LiveVideo && d.Traits.HasFlag(t)).Select(t => Text.T("Viewer.Trait." + t)).ToList();
        Row("tag", Text.T("Viewer.Recognised"), string.Join(", ", traits));
        if (share is null && d.Developed)
        {
            Row("sliders", Text.T("Viewer.Developed"), Text.T("Viewer.Developed"), Text.T("Viewer.DevelopedText"));
        }
        return new
        {
            id = d.Id,
            name = d.FileName,
            type = d.Type == MediaType.Video ? "video" : "photo",
            mime = d.MimeType,
            width = d.Width,
            height = d.Height,
            hash = d.Hash.Length >= 12 ? d.Hash[..12] : d.Hash,
            hasThumb = d.HasThumb,
            favorite = share is null && d.Favorite,
            canEdit = share is null && d.CanEdit,
            canDevelop = share is null && d.CanEdit && d.HasThumb && d.Type == MediaType.Photo,
            canDownload = share?.AllowDownload ?? true,
            live = d.LiveVideoId,
            browserCanShow = d.BrowserCanShow,
            pixel = share is null && pixel,
            albumId = share is null ? d.AlbumId : 0,
            marks = share is null && d.Marks is { } marks ? MarksJson(marks) : null,
            developed = d.Developed,
            lists = share is null ? d.Lists.Select(l => new { id = l.Id, name = l.Name }) : [],
            people = (share is null ? d.People : []).Select(p => new
            {
                id = p.Id,
                name = p.Name ?? (p.Id is null ? Text.T("People.WhoIsThis") : Text.T("People.Unnamed")),
                current = p.Name ?? string.Empty,
                named = p.Name is not null,
                face = p.FaceId,
            }),
            title = date.ToString("D", culture),
            rows,
            video = d.Play is { } play ? VideoJson(d, play, share, videoTools, renders) : null,
        };
    }

    /// <summary>
    /// The video of the viewer: its facts, what is set on it (the player applies the range, the turn and the sound; a link of a trimmed or muted video plays the
    /// edited render instead – with nothing more to apply), how it plays, the pictures of its timeline, whether the person may edit it and what can be downloaded.
    /// </summary>
    private static object VideoJson(MediaDetail d, VideoPlay play, SharedView? share, bool videoTools, bool renders)
    {
        var id = d.Id.ToString(CultureInfo.InvariantCulture);
        var prefix = share is null ? string.Empty : "/s/" + share.Token;
        var edit = VideoEdit.FromJson(play.Edit);
        var duration = d.DurationMs ?? 0;
        var linkRenders = edit.Mute || edit.Trims(duration);

        // a link of a trimmed or muted video plays only the render (none without ffmpeg, none of a file without a picture whose sound is removed: it fails)
        var rendered = share is not null && linkRenders;
        var renderable = renders && !VideoEndpoints.RendersNothing(play.Mode, d.VideoCodec, edit);
        var shown = rendered ? VideoEdit.Empty : edit;
        var (start, end) = edit.Range(duration);
        var (interval, count, _) = VideoPlayback.StripPlan(rendered ? end - start : duration);
        var edited = !edit.IsDefault || play.Rotation != 0 || play.Flip;
        return new
        {
            durationMs = !rendered ? d.DurationMs : end != int.MaxValue ? (int?)(end - start) : null,
            trimmedMs = edit.Length(d.DurationMs),
            width = d.Width,
            height = d.Height,
            frameRate = play.FrameRate,
            videoCodec = d.VideoCodec,
            audioCodec = play.AudioCodec,
            edit = new
            {
                trimStartMs = shown.TrimStartMs,
                trimEndMs = shown.TrimEndMs,
                posterTimeMs = shown.PosterTimeMs,
                mute = shown.Mute,
                rotation = rendered ? 0 : play.Rotation,
                flipHorizontal = !rendered && play.Flip,
            },
            edited,
            play = new
            {
                state = rendered ? (renderable ? "pending" : "failed") : !videoTools ? "direct" : PlayStateName(play),
                url = $"{prefix}/media/{id}/play",
                mime = rendered ? "video/mp4" : !videoTools ? d.MimeType : d.MimeType == "video/webm" && play.Mode == PlayMode.Browser ? "video/webm" : "video/mp4",
                codecs = play.Mode == PlayMode.Browser && !rendered ? play.Codecs : null,
                // a link gets no words of ffmpeg
                error = share is null && (play.State == PlayState.Failed || play.Mode == PlayMode.None) ? play.Error : null,
            },
            strip = play.Strip == StripState.Ready && !rendered && play.Key is { } key ? new
            {
                url = $"{prefix}/media/{id}/strip?v={key[..12]}",
                count,
                columns = VideoPlayback.StripColumns,
                width = VideoPlayback.StripWidth(d.Width, d.Height),
                height = VideoPlayback.StripHeight,
                intervalMs = interval,
            } : null,
            canEdit = share is null && d.CanEdit && (d.Traits & MediaTraits.LiveVideo) == 0 && videoTools,
            // the downloads of the menu: the edited MP4 ("Bearbeitet (MP4)") or the whole video as one ("Als MP4" for a video no browser plays as it is)
            developed = renderable && (share is null || share.AllowDownload) ? $"{prefix}/media/{id}/developed" : null,
            convertible = renderable && play.Mode is PlayMode.Remux or PlayMode.Transcode,
            linkRenders,
        };
    }

    /// <summary>
    /// The way of a video for the player: <c>direct</c> (the original plays), <c>browser</c> (the original plays where the browser knows its codecs), <c>ready</c>
    /// (the rendition is made), <c>pending</c> (it is made when asked), <c>failed</c>.
    /// </summary>
    private static string PlayStateName(VideoPlay play) => play.Mode switch
    {
        PlayMode.Direct => "direct",
        PlayMode.Browser => "browser",
        PlayMode.None => "failed",
        _ => play.State switch { PlayState.Ready => "ready", PlayState.Failed => "failed", _ => "pending" },
    };

    /// <summary>The second line of the file of a video: its length, its codecs and whether the browser gets a rendition ("0:06 · H.263 · AMR-NB · converted for the browser").</summary>
    private static string? VideoLine(MediaDetail d, bool videoTools)
    {
        var parts = new List<string>();
        static string Clock(int ms) => TimeSpan.FromMilliseconds(ms).ToString(ms >= 3_600_000 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.CurrentUICulture);
        if (d.DurationMs is { } ms)
        {
            var length = VideoEdit.FromJson(d.Play?.Edit).Length(ms) ?? ms;
            parts.Add(length < ms ? Text.T("Viewer.Trimmed", Clock(length), Clock(ms)) : Clock(ms));
        }

        if (d.VideoCodec is { } video)
        {
            parts.Add(VideoPlayback.CodecName(video));
        }

        if (d.Play?.AudioCodec is { } audio)
        {
            parts.Add(VideoPlayback.CodecName(audio));
        }

        if (videoTools && d.Play is { Mode: PlayMode.Remux or PlayMode.Transcode })
        {
            parts.Add(Text.T("Viewer.VideoConverted"));
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static string BucketLabel(TimelineBucket b)
        => b.Key == "all" ? string.Empty : new DateTime(b.Year, b.Month, 1).ToString(Languages.IsGerman ? "MMMM yyyy" : "MMMM yyyy", CultureInfo.CurrentUICulture);

    private static long[] Ids(long[]? ids) => (ids ?? []).Where(id => id > 0).Distinct().Take(5000).ToArray();

    private static IResult Problem(string? error) => Results.Json(new { error }, Json, statusCode: StatusCodes.Status422UnprocessableEntity);

    /// <summary>A change that was refused, in the words for the person: 404 for what is not there for them, else 422.</summary>
    private static IResult Refused<T>(LibraryChange<T> change)
        => Results.Json(new { error = change.Message, field = change.Field }, Json, statusCode: change.Status == ChangeStatus.NotFound ? StatusCodes.Status404NotFound : StatusCodes.Status422UnprocessableEntity);

    /// <summary>The anti-forgery token of the page in the header <c>RequestVerificationToken</c> for every change; reads pass.</summary>
    public static async ValueTask<object?> Antiforgery(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
        {
            try
            {
                await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.BadRequest();
            }
        }

        return await next(context);
    }
}
