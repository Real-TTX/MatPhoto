using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace MatPhoto.Services.Apps;

/// <summary>An error of the API for apps: a message for people (German, the language of ThixPhoto) and the field it is about.</summary>
public sealed record ApiError(string Message, string? Field = null);

public sealed record DeviceStartInput(string? Client, string? DeviceName);

public sealed record DevicePollInput(string? DeviceCode);

public sealed record ApiAlbumInput(string? Path, string? NewPath);

public sealed record MediaIdsInput(string[]? Ids, string? AlbumPath);

/// <summary>
/// The API for apps (<c>/api/apps/v1</c>, ThixPhoto's docs/MATPHOTO-API.md): the sign-in of a device, the libraries, the photos with their marks and development, the
/// change feed, albums, moves, the trash, uploads and the collections. Every request but the sign-in carries a bearer token of <see cref="AppAccess"/> and runs with
/// the rights of its person (a Viewer gets 403 for every change); the cookie of the browser is never accepted here. Errors are JSON
/// <c>{ "message", "field" }</c> with the usual codes (401, 403, 404, 409, 413).
/// </summary>
public static partial class AppApiEndpoints
{
    public const string Prefix = "/api/apps/v1";

    /// <summary>The header of an upload answered with the photo of the library that has its content (nothing was written).</summary>
    public const string DuplicateHeader = "X-MatPhoto-Duplicate";

    /// <summary>How long a change of a video waits for its new cover picture (it goes on being made).</summary>
    private static readonly TimeSpan PosterWait = TimeSpan.FromSeconds(5);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static void MapAppApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup(Prefix).DisableAntiforgery().AddEndpointFilter(PlainErrors);

        // ---- the sign-in of a device (no token yet) ------------------------------------------------------------------------------------------
        api.MapPost("device/start", async (HttpContext http, AppDbContext db) =>
        {
            var (input, error) = await BodyAsync<DeviceStartInput>(http);
            if (error is not null)
            {
                return error;
            }

            var start = await AppAccess.StartAsync(db, input!.Client, input.DeviceName, await BaseUrlAsync(http, db), http.RequestAborted);
            return Results.Json(start, Json);
        }).AllowAnonymous().RequireRateLimiting("device");

        api.MapPost("device/poll", async (HttpContext http, AppDbContext db) =>
        {
            var (input, error) = await BodyAsync<DevicePollInput>(http);
            if (error is not null)
            {
                return error;
            }

            var poll = await AppAccess.PollAsync(db, input!.DeviceCode, http.RequestAborted);
            return poll.Waiting ? Error(StatusCodes.Status428PreconditionRequired, Text.T("Api.Device.Waiting"))
                : poll.Token is null ? Error(StatusCodes.Status400BadRequest, Text.T("Api.Device.Gone"), "deviceCode")
                : Results.Json(new { token = poll.Token, accountName = poll.AccountName }, Json);
        }).AllowAnonymous().RequireRateLimiting("device");

        // ---- everything else with a token -----------------------------------------------------------------------------------------------
        var policy = new AuthorizationPolicyBuilder(AppTokenHandler.SchemeName).RequireAuthenticatedUser().Build();
        var lib = api.MapGroup("libraries").RequireAuthorization(policy);

        lib.MapGet("", async (AppDbContext db, CurrentUser me, LibrarySettings settings, CancellationToken ct) =>
            Results.Json(await AppLibrary.LibrariesAsync(db, me.RequiredId, settings.Current, ct), Json));

        // the photos of the library, or – with album=<path> – those of one album, newest first, with "album" and "total" in the answer
        lib.MapGet("{lib}/media", async (string lib, string? album, string? cursor, int? limit, AppDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, ct) is not { } found)
            {
                return NotFound();
            }

            if (album is null)
            {
                return Results.Json(await AppLibrary.MediaAsync(db, me.RequiredId, found.Storage.Id, cursor, limit, ct), Json);
            }

            return await AppLibrary.AlbumMediaAsync(db, me.RequiredId, found.Storage.Id, album, cursor, limit, ct) is { } page ? Results.Json(page, Json) : NotFound();
        });

        // one photo as its sidecar says it (read first when its development is not confirmed, developRead): an app about to copy its development or open it asks for this
        lib.MapGet("{lib}/media/{id}", async (string lib, string id, AppDbContext db, CurrentUser me, StorageConnections connections, CancellationToken ct) =>
            await AppLibrary.OpenAsync(db, me.RequiredId, lib, ct) is { } found && await AppLibrary.PhotoAsync(db, connections, me.RequiredId, found.Storage, id, ct) is { } media
                ? Results.Json(media, Json)
                : NotFound());

        // the heart of the account (personal: a Viewer may set it); the photo comes through the change feed with it
        lib.MapPut("{lib}/media/{id}/favorite", async (string lib, string id, HttpContext http, AppDbContext db, CurrentUser me) =>
        {
            var (body, error) = await BodyAsync<JsonElement>(http);
            if (error is not null || AppLibrary.FlagOf(body, "favorite") is not { } favorite)
            {
                return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Favorite"), "favorite");
            }

            return await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is { } found
                && await AppLibrary.SetFavoriteAsync(db, me.RequiredId, found.Storage.Id, id, favorite, http.RequestAborted) is { } media
                ? Results.Json(media, Json)
                : NotFound();
        });

        // the faces on a photo as the info of the web's viewer shows them (boxes relative 0 … 1 from the top left)
        lib.MapGet("{lib}/media/{id}/people", async (string lib, string id, AppDbContext db, CurrentUser me, CancellationToken ct) =>
            await AppLibrary.OpenAsync(db, me.RequiredId, lib, ct) is { } found && await AppLibrary.PhotoFacesAsync(db, found.Storage.Id, id, ct) is { } faces
                ? Results.Json(faces, Json)
                : NotFound());

        // the rules of the inbox of a library (docs/INBOX-RULES.md): the same JSON as ThixPhoto's .thixphoto/inbox-rules.json
        lib.MapGet("{lib}/inbox-rules", async (string lib, AppDbContext db, CurrentUser me, Images.ImageModel model, CancellationToken ct) =>
            await AppLibrary.OpenAsync(db, me.RequiredId, lib, ct) is { } found && await AppLibrary.InboxRulesAsync(db, model, me.RequiredId, found.Storage.Id, ct) is { } rules
                ? Results.Json(rules, Json)
                : NotFound());

        lib.MapPut("{lib}/inbox-rules", async (string lib, HttpContext http, AppDbContext db, CurrentUser me, Images.ImageModel model, Images.ImageEmbeddingWorker worker) =>
        {
            var (body, error) = await BodyAsync<JsonElement>(http);
            if (error is not null)
            {
                return error;
            }

            return await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is { } found
                ? Result(await AppLibrary.SaveInboxRulesAsync(db, model, me.RequiredId, found.Storage.Id, body, http.RequestAborted), rules =>
                {
                    if (rules.ImageModel?.Enabled == true)
                    {
                        worker.Wake();
                    }

                    return Results.Json(rules, Json);
                })
                : NotFound();
        });

        lib.MapGet("{lib}/changes", async (string lib, string? since, AppDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, ct) is not { } found)
            {
                return NotFound();
            }

            var revision = long.TryParse(since, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? Math.Max(0, value) : 0;
            return Results.Json(await AppLibrary.ChangesAsync(db, me.RequiredId, found.Storage.Id, revision, ct), Json);
        });

        lib.MapGet("{lib}/albums", async (string lib, AppDbContext db, CurrentUser me, CancellationToken ct) =>
            await AppLibrary.OpenAsync(db, me.RequiredId, lib, ct) is { } found ? Results.Json(await AppLibrary.AlbumsAsync(db, found.Storage.Id, ct), Json) : NotFound());

        // ---- the pictures ---------------------------------------------------------------------------------------------------------------
        lib.MapGet("{lib}/media/{id}/thumb", (string lib, string id, HttpContext http, AppDbContext db, CurrentUser me, ThumbnailCache cache, DevelopRenderer renderer)
            => PictureAsync(lib, id, ThumbKind.Thumb, http, db, me, cache, renderer));
        lib.MapGet("{lib}/media/{id}/preview", (string lib, string id, HttpContext http, AppDbContext db, CurrentUser me, ThumbnailCache cache, DevelopRenderer renderer)
            => PictureAsync(lib, id, ThumbKind.Preview, http, db, me, cache, renderer));
        lib.MapMethods("{lib}/media/{id}/original", ["GET", "HEAD"], async (string lib, string id, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) =>
        {
            if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is not { } found
                || await AppLibrary.FindAsync(db, found.Storage.Id, id, http.RequestAborted) is not { Storage: not null } media)
            {
                return NotFound();
            }

            return await LibraryEndpoints.OriginalAsync(http, connections, media.Storage, media.Path, media.FileName, media.MimeType, media.Size, media.FileModified, download: false);
        });

        // ---- videos: the play (the original or the rendition) and the edited render, with 202 while they are made -----------------------------
        lib.MapMethods("{lib}/media/{id}/play", ["GET", "HEAD"], async (string lib, string id, HttpContext http, AppDbContext db, CurrentUser me, VideoWorker worker, VideoCache cache,
            VideoTools tools, StorageConnections connections) =>
        {
            if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is not { } found
                || await AppLibrary.FindAsync(db, found.Storage.Id, id, http.RequestAborted) is not { Storage: not null, Type: MediaType.Video } media)
            {
                return NotFound();
            }

            return await VideoEndpoints.PlayAsync(http, db, media, rendition: http.Request.Query["r"] == "1", "a" + me.RequiredId, share: false, worker, cache, tools, connections);
        });

        lib.MapMethods("{lib}/media/{id}/render", ["GET", "HEAD"], async (string lib, string id, HttpContext http, AppDbContext db, CurrentUser me, VideoWorker worker,
            VideoCache cache, VideoTools tools) =>
        {
            if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is not { } found
                || await AppLibrary.FindAsync(db, found.Storage.Id, id, http.RequestAborted) is not { Storage: not null, Type: MediaType.Video } media)
            {
                return NotFound();
            }

            return await VideoEndpoints.RenderAsync(http, media, "a" + me.RequiredId, download: true, share: false, worker, cache, tools);
        });

        // what is set on a video: a field left out keeps its value, null clears the end and the cover picture (ThixPhoto's MATPHOTO-API.md)
        lib.MapPut("{lib}/media/{id}/video", async (string lib, string id, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections,
            DevelopRenderer renderer) =>
        {
            var (change, error) = await BodyAsync<JsonElement>(http);
            if (error is not null)
            {
                return error;
            }

            if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is not { } found
                || !long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var mediaId))
            {
                return NotFound();
            }

            var changed = await MarkService.SetVideoAsync(db, connections, me.RequiredId, mediaId, found.Storage.Id, change, http.RequestAborted);
            if (changed.Ok)
            {
                // the tile of the new cover picture is mostly ready when the app asks for it: waited for 5 s at most (it goes on being made; the answer never
                // waits for a copy of a large remote video)
                using var bound = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
                bound.CancelAfter(PosterWait);
                try
                {
                    await renderer.EnsureAsync(changed.Value!, bound.Token);
                }
                catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
                {
                    // still being made
                }
            }

            return await ResultAsync(changed, async media => Results.Json(await AppLibrary.ToApiAsync(db, me.RequiredId, media, http.RequestAborted), Json));
        });

        // ---- marks and development -------------------------------------------------------------------------------------------------------
        lib.MapPut("{lib}/media/{id}/marks", async (string lib, string id, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) =>
        {
            var (input, error) = await BodyAsync<ApiMarksInput>(http);
            if (error is not null)
            {
                return error;
            }

            var (marks, field) = AppLibrary.ReadMarks(input);
            if (marks is null)
            {
                return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Marks"), field);
            }

            return await ChangeMediaAsync(lib, id, http, db, me, connections, marks, null, null);
        });

        // "Verbessern" in an app: what the sidecar has with the looks, and the photo with another tone while somebody tries it (docs/APP-API.md)
        lib.MapGet("{lib}/media/{id}/develop", async (string lib, string id, AppDbContext db, CurrentUser me, StorageConnections connections, CancellationToken ct) =>
            await AppLibrary.OpenAsync(db, me.RequiredId, lib, ct) is { } found && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var mediaId)
                ? Result(await PhotoToneService.OpenAsync(db, connections, me.RequiredId, mediaId, found.Storage.Id, ct), tone => Results.Json(LibraryEndpoints.ToneJson(tone), Json))
                : NotFound());
        lib.MapGet("{lib}/media/{id}/draft", async (string lib, string id, string? s, int? edge, HttpContext http, AppDbContext db, CurrentUser me, DevelopRenderer renderer) =>
        {
            if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is not { } found || !long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var mediaId))
            {
                return NotFound();
            }

            if (LibraryEndpoints.ToneOf(s) is not { } tone)
            {
                return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Body"), "s");
            }

            return await ResultAsync(await PhotoToneService.FindAsync(db, me.RequiredId, mediaId, found.Storage.Id, http.RequestAborted), async media =>
                await LibraryEndpoints.DraftAsync(media, tone, edge, http, renderer) ?? Error(StatusCodes.Status404NotFound, Text.T("Api.Error.NoPicture")));
        });

        lib.MapPut("{lib}/media/{id}/develop", async (string lib, string id, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections, DevelopRenderer renderer) =>
        {
            // a change: what the body leaves out keeps the value the sidecar has (a client that knows fewer tools erases none)
            var (change, error) = await BodyAsync<JsonElement>(http);
            if (error is not null)
            {
                return error;
            }

            try
            {
                DevelopSettings.Merge(DevelopSettings.Default, change);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                // no object, far too many names, a field named twice, a value of the wrong kind or JSON that is no text: never a 500
                return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Body"), ex is JsonException json ? FieldOf(json) : null);
            }

            // a video is edited through …/video (its turn and mirror are part of that change, its develop is null)
            if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is { } library && await AppLibrary.FindAsync(db, library.Storage.Id, id, http.RequestAborted) is { Type: MediaType.Video })
            {
                return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.VideoDevelop"), "develop");
            }

            return await ChangeMediaAsync(lib, id, http, db, me, connections, null, current => DevelopSettings.Merge(current, change).Clamped(), renderer);
        });

        // ---- albums --------------------------------------------------------------------------------------------------------------------------
        lib.MapPost("{lib}/albums", async (string lib, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) =>
        {
            var (input, error) = await BodyAsync<ApiAlbumInput>(http);
            return error ?? await WithLibraryAsync(lib, db, me, http, async storageId =>
                Result(await AlbumService.CreateAtAsync(db, connections, me.RequiredId, storageId, input!.Path, http.RequestAborted), a => Results.Json(new ApiAlbum(a.Path, a.MediaCount), Json)));
        });

        lib.MapPost("{lib}/albums/rename", async (string lib, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) =>
        {
            var (input, error) = await BodyAsync<ApiAlbumInput>(http);
            return error ?? await WithLibraryAsync(lib, db, me, http, async storageId =>
                Result(await AlbumService.RenameAtAsync(db, connections, me.RequiredId, storageId, input!.Path, input.NewPath, http.RequestAborted),
                    a => Results.Json(new ApiAlbum(a.Path, a.MediaCount), Json)));
        });

        lib.MapPost("{lib}/albums/trash", async (string lib, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) =>
        {
            var (input, error) = await BodyAsync<ApiAlbumInput>(http);
            return error ?? await WithLibraryAsync(lib, db, me, http, async storageId =>
                Result(await AlbumService.TrashAtAsync(db, connections, me.RequiredId, storageId, input!.Path, http.RequestAborted), _ => Results.Json(new { ok = true }, Json)));
        });

        lib.MapPost("{lib}/albums/merge", async (string lib, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) =>
        {
            var (input, error) = await BodyAsync<ApiAlbumMergeInput>(http, named: true);
            return error ?? await WithLibraryAsync(lib, db, me, http, async storageId =>
                Result(await AlbumService.MergeAtAsync(db, connections, me.RequiredId, storageId, input!.From, input.Into, http.RequestAborted), merge => Results.Json(merge, Json)));
        });

        // ---- moving, the trash ------------------------------------------------------------------------------------------------------------
        lib.MapPost("{lib}/media/move", async (string lib, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) =>
        {
            var (input, error) = await BodyAsync<MediaIdsInput>(http);
            if (error is not null)
            {
                return error;
            }

            if (Ids(input!.Ids) is not { } ids)
            {
                return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Ids"), "ids");
            }

            return await WithLibraryAsync(lib, db, me, http, async storageId =>
                Result(await AppLibrary.MoveMediaAsync(db, connections, me.RequiredId, storageId, ids, input.AlbumPath, http.RequestAborted), moved => Results.Json(moved, Json)));
        });

        lib.MapPost("{lib}/media/trash", async (string lib, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) =>
        {
            var (input, error) = await BodyAsync<MediaIdsInput>(http);
            if (error is not null)
            {
                return error;
            }

            if (Ids(input!.Ids) is not { } ids)
            {
                return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Ids"), "ids");
            }

            return await WithLibraryAsync(lib, db, me, http, async storageId =>
            {
                if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is not { Role: >= AccessRole.Editor })
                {
                    return Error(StatusCodes.Status403Forbidden, Text.T("Marks.Error.ReadOnly"));
                }

                var inLibrary = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(db.Media.Where(m => m.StorageId == storageId && ids.Contains(m.Id)).Select(m => m.Id), http.RequestAborted);
                if (inLibrary.Count != ids.Length)
                {
                    return NotFound();
                }

                var result = await MediaActions.TrashAsync(db, connections, me.RequiredId, ids, http.RequestAborted);
                return result.Errors.Count > 0
                    ? Error(StatusCodes.Status500InternalServerError, string.Join(" ", result.Errors))
                    : Results.Json(new { moved = result.Moved }, Json);
            });
        });

        lib.MapGet("{lib}/trash", async (string lib, AppDbContext db, CurrentUser me, CancellationToken ct) =>
            await AppLibrary.OpenAsync(db, me.RequiredId, lib, ct) is { } found && await TrashService.ListAsync(db, me.RequiredId, found.Storage.Id, ct) is { } items
                ? Results.Json(items.Select(AppLibrary.ToApi), Json)
                : NotFound());

        lib.MapPost("{lib}/trash/restore", async (string lib, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) =>
        {
            var (input, error) = await BodyAsync<MediaIdsInput>(http);
            if (error is not null)
            {
                return error;
            }

            if (Ids(input!.Ids) is not { } ids)
            {
                return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Ids"), "ids");
            }

            return await WithLibraryAsync(lib, db, me, http, async storageId =>
                await ResultAsync(await TrashService.RestoreAsync(db, connections, me.RequiredId, storageId, ids, http.RequestAborted),
                    async restored => Results.Json(await AppLibrary.ToApiAsync(db, me.RequiredId, restored.ToList(), http.RequestAborted), Json)));
        });

        lib.MapPost("{lib}/trash/empty", (string lib, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) =>
            WithLibraryAsync(lib, db, me, http, async storageId =>
                Result(await TrashService.EmptyAsync(db, connections, me.RequiredId, storageId, http.RequestAborted), deleted => Results.Json(new { deleted }, Json))));

        // ---- the upload of an import -----------------------------------------------------------------------------------------------------
        lib.MapPost("{lib}/media", (string lib, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections, MediaIndexer indexer, LibrarySettings settings,
            Microsoft.Extensions.Configuration.IConfiguration configuration) => UploadAsync(lib, http, db, me, connections, indexer, settings, configuration["DataDirectory"] ?? "/data"))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());

        MapEdited(lib);

        // ---- collections -------------------------------------------------------------------------------------------------------------------
        lib.MapGet("{lib}/collections", async (string lib, AppDbContext db, CurrentUser me, CancellationToken ct) =>
            await AppLibrary.OpenAsync(db, me.RequiredId, lib, ct) is { } found
                ? Results.Json(await AppLibrary.CollectionsAsync(db, me.RequiredId, found.Storage.Id, ct), Json)
                : NotFound());

        lib.MapPut("{lib}/collections/{id}", async (string lib, string id, HttpContext http, AppDbContext db, CurrentUser me) =>
        {
            var (input, error) = await BodyAsync<ApiCollectionInput>(http);
            return error ?? await WithLibraryAsync(lib, db, me, http, async storageId =>
            {
                if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is not { Role: >= AccessRole.Editor })
                {
                    return Error(StatusCodes.Status403Forbidden, Text.T("Marks.Error.ReadOnly"));
                }

                return Result(await AppLibrary.SaveCollectionAsync(db, me.RequiredId, storageId, id, input, http.RequestAborted), uid => Results.Json(new { id = uid.ToString("D") }, Json));
            });
        });

        lib.MapDelete("{lib}/collections/{id}", (string lib, string id, HttpContext http, AppDbContext db, CurrentUser me) =>
            WithLibraryAsync(lib, db, me, http, async storageId =>
            {
                if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is not { Role: >= AccessRole.Editor })
                {
                    return Error(StatusCodes.Status403Forbidden, Text.T("Marks.Error.ReadOnly"));
                }

                return Result(await AppLibrary.DeleteCollectionAsync(db, me.RequiredId, storageId, id, http.RequestAborted), _ => Results.Json(new { ok = true }, Json));
            }));

        MapPeople(api, policy);
        MapImport(api, policy);
        MapExplore(api, policy);
        MapBackup(api, policy);
    }

    /// <summary>
    /// The backup of a phone or tablet (docs/DEVICE-BACKUP.md): every call names the device by the header <c>X-Mat-Device</c> (400, field <c>device</c>, without it);
    /// the device is made at its first call. Its files go into its folder below the import folder of its library and are sorted by the smart import.
    /// </summary>
    private static void MapBackup(RouteGroupBuilder api, AuthorizationPolicy policy)
    {
        var backup = api.MapGroup("backup").RequireAuthorization(policy);
        backup.MapGet("device", (HttpContext http, AppDbContext db, CurrentUser me) =>
            WithDeviceAsync(http, db, me, async device => Results.Json(await AppLibrary.DeviceAsync(db, me.RequiredId, device, http.RequestAborted), Json)));
        backup.MapPut("device", (HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) => ChangeDeviceAsync(http, db, me, connections));
        backup.MapPatch("device", (HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) => ChangeDeviceAsync(http, db, me, connections));
        backup.MapGet("devices", (HttpContext http, AppDbContext db, CurrentUser me) =>
            WithDeviceAsync(http, db, me, async device => Results.Json(await AppLibrary.DevicesAsync(db, me.RequiredId, device, http.RequestAborted), Json)));

        // what the server knows of files of the device (by its ids of them, by their content): a reinstalled app or a second app uploads nothing twice
        backup.MapPost("known", (HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) => WithDeviceAsync(http, db, me, async device =>
        {
            var (input, error) = await BodyAsync<ApiKnownInput>(http, named: true);
            if (error is not null)
            {
                return error;
            }

            if (AppLibrary.ReadKnown(input!) is not { } questions)
            {
                return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.BackupKnown", AppLibrary.MaxKnown), "items");
            }

            return Results.Json(AppLibrary.ToApi(await BackupService.KnownAsync(db, connections, me.RequiredId, device, questions, http.RequestAborted)), Json);
        }));

        backup.MapPost("files", (HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections, LibrarySettings settings, IConfiguration configuration) =>
            WithDeviceAsync(http, db, me, device => BackupFileAsync(http, db, me, device, connections, settings, configuration["DataDirectory"] ?? "/data")))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());

        backup.MapGet("waiting", (string? cursor, int? limit, HttpContext http, AppDbContext db, CurrentUser me) =>
            WithDeviceAsync(http, db, me, async device => Results.Json(await AppLibrary.WaitingAsync(db, device, cursor, limit, http.RequestAborted), Json)));

        backup.MapGet("waiting/{id}/thumb", (string id, HttpContext http, AppDbContext db, CurrentUser me, ThumbnailCache cache, MediaIndexer indexer, StorageConnections connections) =>
            WithDeviceAsync(http, db, me, async device =>
            {
                if (await AppLibrary.WaitingThumbAsync(db, cache, indexer, connections, me.RequiredId, device, id, http.RequestAborted) is not { } data)
                {
                    return Error(StatusCodes.Status404NotFound, Text.T("Api.Error.NoPicture"));
                }

                http.Response.Headers.CacheControl = "private, max-age=3600";
                return Results.Bytes(data, "image/jpeg");
            }));

        // the import of the waiting files (all, those of a year, or those named): its review is import/{token}, as every import – or the open review of them (reopened)
        backup.MapPost("sort", (HttpContext http, AppDbContext db, CurrentUser me, ImportWorker worker) => WithDeviceAsync(http, db, me, async device =>
        {
            var (body, error) = await OptionalBodyAsync(http);
            if (error is not null)
            {
                return error;
            }

            if (AppLibrary.IdsOf(body, "items", optional: true) is not { } ids)
            {
                return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.BackupItems"), "items");
            }

            var (year, valid) = AppLibrary.YearOf(body);
            if (!valid || (year is not null && ids.Length > 0))
            {
                return Error(StatusCodes.Status400BadRequest, AppLibrary.BackupFieldText("year"), "year");
            }

            var sorted = await BackupService.SortAsync(db, me.RequiredId, device, ids.Length == 0 ? null : ids, automatic: false, year, http.RequestAborted);
            if (sorted.Ok)
            {
                worker.Wake(); // the analysis starts now
            }

            return Result(sorted, start => Results.Json(AppLibrary.ToApi(start), Json));
        }));

        backup.MapPost("discard", (HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) => WithDeviceAsync(http, db, me, async device =>
        {
            var (body, error) = await BodyAsync<JsonElement>(http);
            if (error is not null)
            {
                return error;
            }

            if (AppLibrary.IdsOf(body, "items", optional: false) is not { } ids)
            {
                return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.BackupItems"), "items");
            }

            return Result(await BackupService.DiscardAsync(db, connections, me.RequiredId, device, ids, http.RequestAborted),
                discarded => Results.Json(new { ok = true, discarded }, Json));
        }));
    }

    /// <summary>The header that names the device of a request of the backup.</summary>
    public const string DeviceHeader = "X-Mat-Device";

    /// <summary>Runs a request of the backup with its device (made at its first call); 400 (field <c>device</c>) without a header that names one.</summary>
    private static async Task<IResult> WithDeviceAsync(HttpContext http, AppDbContext db, CurrentUser me, Func<Device, Task<IResult>> work)
    {
        var key = http.Request.Headers[DeviceHeader].ToString().Trim();
        if (!BackupService.IsKey(key))
        {
            return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Device"), "device");
        }

        var token = long.TryParse(http.User.FindFirst("app")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : (long?)null;
        return await work(await BackupService.DeviceAsync(db, me.RequiredId, key, token, http.RequestAborted));
    }

    private static Task<IResult> ChangeDeviceAsync(HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) => WithDeviceAsync(http, db, me, async device =>
    {
        var (body, error) = await BodyAsync<JsonElement>(http);
        if (error is not null)
        {
            return error;
        }

        var (change, field) = AppLibrary.ReadDevice(body);
        if (change is null)
        {
            return Error(StatusCodes.Status400BadRequest, field is null ? Text.T("Api.Error.Body") : AppLibrary.BackupFieldText(field), field);
        }

        return await ResultAsync(await BackupService.ChangeAsync(db, connections, me.RequiredId, device, change, http.RequestAborted),
            async changed => Results.Json(await AppLibrary.DeviceAsync(db, me.RequiredId, changed, http.RequestAborted), Json));
    });

    /// <summary>
    /// One file of a backup (multipart: the text fields <c>asset</c>, <c>resource</c>, <c>takenDate</c>, <c>modified</c>, <c>favorite</c>, <c>albums</c> and the
    /// file part <c>file</c>, in any order): answers its record – <c>waiting</c> with its path, or <c>there</c> (nothing was written).
    /// </summary>
    private static async Task<IResult> BackupFileAsync(HttpContext http, AppDbContext db, CurrentUser me, Device device, StorageConnections connections, LibrarySettings settings,
        string dataDirectory)
    {
        var ct = http.RequestAborted;
        AllowSlowBody(http);
        if (device.LibraryId is null)
        {
            return Error(StatusCodes.Status409Conflict, Text.T("Api.Error.BackupNoLibrary"), "library");
        }

        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var type) || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 and <= 200 } boundary)
        {
            return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.BackupMultipart"), "file");
        }

        var max = settings.Current.MaxUploadBytes;
        if (max > 0 && http.Request.ContentLength > max + 64 * 1024)
        {
            return Error(StatusCodes.Status413PayloadTooLarge, Text.T("Api.Error.TooLarge", Ui.Bytes(max)), "file");
        }

        if (await NoRoomAsync(http, db, me.RequiredId, connections, device.LibraryId.Value, dataDirectory) is { } full)
        {
            return full;
        }

        string? asset = null, resource = null, taken = null, modified = null, favorite = null, albums = null, fileName = null, temp = null;
        try
        {
            var reader = new MultipartReader(boundary, http.Request.Body) { HeadersLengthLimit = 16 * 1024 };
            while (await reader.ReadNextSectionAsync(ct) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition))
                {
                    continue;
                }

                var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
                if (disposition.IsFileDisposition() || name == "file")
                {
                    if (temp is not null)
                    {
                        continue; // one file per request
                    }

                    fileName = HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value;
                    var folder = Path.Combine(dataDirectory, "tmp");
                    Directory.CreateDirectory(folder);
                    temp = Path.Combine(folder, $"{Guid.NewGuid():N}{Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant()}");
                    if (!await CopyLimitedAsync(section.Body, temp, max, ct))
                    {
                        return Error(StatusCodes.Status413PayloadTooLarge, Text.T("Api.Error.TooLarge", Ui.Bytes(max)), "file");
                    }
                }
                else
                {
                    using var text = new StreamReader(section.Body);
                    var buffer = new char[name == "albums" ? AppLibrary.MaxPhoneAlbums : 4096];
                    var read = await text.ReadBlockAsync(buffer, ct);
                    var value = new string(buffer, 0, read).Trim();
                    switch (name)
                    {
                        case "favorite":
                            favorite = value;
                            break;
                        case "albums":
                            albums = value;
                            break;
                        case "asset":
                            asset = value;
                            break;
                        case "resource":
                            resource = value;
                            break;
                        case "takenDate":
                            taken = value;
                            break;
                        case "modified":
                            modified = value;
                            break;
                    }
                }
            }

            if (asset is not { Length: > 0 and <= BackupService.AssetMax })
            {
                return Error(StatusCodes.Status400BadRequest, AppLibrary.BackupFieldText("asset"), "asset");
            }

            if (resource is null || !BackupService.Resources.Contains(resource))
            {
                return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.BackupResource"), "resource");
            }

            var original = Path.GetFileName((fileName ?? string.Empty).Replace('\\', '/'));
            if (temp is null || original.Length == 0 || !MediaFormats.IsMedia(original))
            {
                return Error(StatusCodes.Status400BadRequest, temp is null ? Text.T("Api.Error.BackupMultipart") : Text.T("Api.Error.FileType"), "file");
            }

            DateTimeOffset? takenDate = null, modifiedDate = null;
            if (!string.IsNullOrEmpty(taken) && (takenDate = AppLibrary.MomentOf(taken)) is null)
            {
                return Error(StatusCodes.Status400BadRequest, AppLibrary.BackupFieldText("takenDate"), "takenDate");
            }

            if (!string.IsNullOrEmpty(modified) && (modifiedDate = AppLibrary.MomentOf(modified)) is null)
            {
                return Error(StatusCodes.Status400BadRequest, AppLibrary.BackupFieldText("modified"), "modified");
            }

            if (!string.IsNullOrEmpty(favorite) && favorite is not ("true" or "false"))
            {
                return Error(StatusCodes.Status400BadRequest, AppLibrary.BackupFieldText("favorite"), "favorite");
            }

            List<string>? inAlbums = null;
            if (!string.IsNullOrEmpty(albums) && (inAlbums = AppLibrary.PhoneAlbumsOf(albums)) is null)
            {
                return Error(StatusCodes.Status400BadRequest, AppLibrary.BackupFieldText("albums"), "albums");
            }

            // the whole file is here: it is stored, also when the app is gone by now (iOS lets go of a background upload whenever it likes)
            var stored = await BackupService.StoreAsync(db, connections, me.RequiredId, device,
                new BackupUpload(asset, resource, original, takenDate, modifiedDate, favorite == "true", inAlbums), temp, CancellationToken.None);
            return Result(stored, item => Results.Json(AppLibrary.ToApi(item), Json));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException && !ct.IsCancellationRequested)
        {
            return BodyFailed(http, ex, Text.T("Api.Error.BackupMultipart"));
        }
        finally
        {
            if (temp is not null && File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    /// <summary>
    /// An upload of a file may pause: iOS lets a background upload of a phone go as it pleases, a large video waits seconds between its pieces.
    /// Kestrel's minimum data rate (240 bytes a second after 5 s) would end such a body halfway – and the app would read the end as a bad request.
    /// </summary>
    private static void AllowSlowBody(HttpContext http)
    {
        if (http.Features.Get<IHttpMinRequestBodyDataRateFeature>() is { } rate)
        {
            rate.MinDataRate = null;
        }
    }

    /// <summary>
    /// 507 for an upload that has no room: in the data volume, which takes the body first, or on the disk of a local library (the others say it when they are
    /// written to: asking them costs a connection per photo). Said before the body is read – a video of gigabytes need not travel for it.
    /// </summary>
    private static async Task<IResult?> NoRoomAsync(HttpContext http, AppDbContext db, long userId, StorageConnections connections, long libraryId, string dataDirectory)
    {
        if (http.Request.ContentLength is not { } length)
        {
            return null;
        }

        try
        {
            var room = new DriveInfo(Path.GetFullPath(dataDirectory)).AvailableFreeSpace >= length;
            if (room && await StorageAccess.FindAsync(db, userId, libraryId, ct: http.RequestAborted) is { Storage: { Kind: StorageKind.Local } library })
            {
                room = await connections.Create(library).SpaceAsync(http.RequestAborted) is not { } space || space.Free >= length;
            }

            return room ? null : Error(StatusCodes.Status507InsufficientStorage, Text.T("Storages.Error.Full"), "space");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or StorageException)
        {
            return null; // a disk that does not say how much is free: the write finds out
        }
    }

    /// <summary>
    /// The body of an upload could not be read: a malformed multipart is 400 (`malformed`); a body that broke off (the connection, a timeout) is 408 –
    /// nothing wrong with the file, the app sends it again. Both are logged. A data volume that is full while it takes the body says so (507).
    /// </summary>
    private static IResult BodyFailed(HttpContext http, Exception ex, string malformed)
    {
        var log = http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("MatPhoto.Apps.Upload");
        if (ex is InvalidDataException)
        {
            log?.LogInformation("An upload of {Path} was no readable multipart: {Message}", http.Request.Path.Value, ex.Message);
            return Error(StatusCodes.Status400BadRequest, malformed, "file");
        }

        if (ex is IOException io && StorageErrors.IsFull(io))
        {
            log?.LogWarning("An upload of {Path} ({Length} bytes) found no room in the data volume.", http.Request.Path.Value, http.Request.ContentLength);
            return Error(StatusCodes.Status507InsufficientStorage, Text.T("Storages.Error.Full"), "space");
        }

        log?.LogInformation("An upload of {Path} ({Length} bytes) broke off: {Message}", http.Request.Path.Value, http.Request.ContentLength, ex.Message);
        return Error(StatusCodes.Status408RequestTimeout, Text.T("Api.Error.BodyAborted"), "file");
    }

    /// <summary>The JSON of a request that may have none (an empty body is <c>{}</c>); 400 for one that is no JSON.</summary>
    private static async Task<(JsonElement Body, IResult? Error)> OptionalBodyAsync(HttpContext http)
    {
        using var reader = new StreamReader(http.Request.Body);
        var text = await reader.ReadToEndAsync(http.RequestAborted);
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
            return (document.RootElement.Clone(), null);
        }
        catch (JsonException)
        {
            return (default, Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Body")));
        }
    }

    /// <summary>
    /// The people (found on the server, the same for the whole installation): a person exists for an account only on the photos it may see, who may then also name
    /// it, hide it and name its faces – as in the web (a name changes no file the account could not change: a Viewer may).
    /// </summary>
    private static void MapPeople(RouteGroupBuilder api, AuthorizationPolicy policy)
    {
        var people = api.MapGroup("people").RequireAuthorization(policy);
        people.MapGet("", async (bool? hidden, AppDbContext db, CurrentUser me, LibrarySettings settings, CancellationToken ct) =>
            Results.Json(await AppLibrary.PeopleAsync(db, me.RequiredId, settings.Current, hidden == true, ct), Json));

        people.MapGet("{id}", async (string id, AppDbContext db, CurrentUser me, CancellationToken ct) =>
            await AppLibrary.PersonAsync(db, me.RequiredId, id, ct) is { } person ? Results.Json(person, Json) : NotFound());

        people.MapGet("{id}/media", async (string id, AppDbContext db, CurrentUser me, CancellationToken ct) =>
            await AppLibrary.PersonMediaAsync(db, me.RequiredId, id, ct) is { } media ? Results.Json(media, Json) : NotFound());

        people.MapPut("{id}", async (string id, HttpContext http, AppDbContext db, CurrentUser me) =>
        {
            var (input, error) = await BodyAsync<ApiPersonInput>(http, named: true);
            return error is not null
                ? error
                : Result(await AppLibrary.ChangePersonAsync(db, me.RequiredId, id, input!, http.RequestAborted), person => Results.Json(person, Json));
        });

        var faces = api.MapGroup("faces").RequireAuthorization(policy);

        // the round picture of a face (the web's, 192 px), only of a photo the account may see
        faces.MapGet("{faceId}/picture", async (string faceId, HttpContext http, AppDbContext db, CurrentUser me, Faces.FaceCrops crops) =>
        {
            var face = long.TryParse(faceId, NumberStyles.None, CultureInfo.InvariantCulture, out var key) ? await Faces.PeopleService.FaceAsync(db, me.RequiredId, key, http.RequestAborted) : null;
            var data = face is { } f ? await crops.GetAsync(key, f.Hash, f.X, f.Y, f.Width, f.Height, http.RequestAborted) : null;
            if (data is null)
            {
                return Error(StatusCodes.Status404NotFound, Text.T("Api.Error.NoPicture"));
            }

            http.Response.Headers.CacheControl = "private, max-age=31536000, immutable"; // the address of a face never shows anything else
            return Results.Bytes(data, "image/jpeg");
        });

        faces.MapPut("{faceId}/person", async (string faceId, HttpContext http, AppDbContext db, CurrentUser me) =>
        {
            var (input, error) = await BodyAsync<ApiFaceInput>(http);
            return error is not null
                ? Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Body"), "name")
                : Result(await AppLibrary.NameFaceAsync(db, me.RequiredId, faceId, input!.Name, http.RequestAborted), list => Results.Json(list, Json));
        });

        faces.MapPost("{faceId}/ignore", async (string faceId, AppDbContext db, CurrentUser me, CancellationToken ct) =>
            long.TryParse(faceId, NumberStyles.None, CultureInfo.InvariantCulture, out var key) && await Faces.PeopleService.IgnoreAsync(db, me.RequiredId, key, ct)
                ? Results.Json(new { ok = true }, Json)
                : NotFound());
    }

    /// <summary>The smart import of a folder of a storage, as the import pages of the web do it (only the person's own imports exist for them).</summary>
    private static void MapImport(RouteGroupBuilder api, AuthorizationPolicy policy)
    {
        var import = api.MapGroup("import").RequireAuthorization(policy);
        import.MapGet("sources", async (AppDbContext db, CurrentUser me, CancellationToken ct) =>
            Result(await AppLibrary.ImportChoicesAsync(db, me.RequiredId, ct), choices => Results.Json(choices, Json)));

        import.MapGet("sources/{storage}/folders", async (string storage, string? path, AppDbContext db, CurrentUser me, StorageConnections connections, CancellationToken ct) =>
            Result(await AppLibrary.ImportFoldersAsync(db, connections, me.RequiredId, storage, path, ct), folders => Results.Json(folders, Json)));

        import.MapPost("", async (HttpContext http, AppDbContext db, CurrentUser me, ImportWorker worker) =>
        {
            var (input, error) = await BodyAsync<ApiImportInput>(http, named: true);
            if (error is not null)
            {
                return error;
            }

            var started = await AppLibrary.StartImportAsync(db, me.RequiredId, input!, http.RequestAborted);
            if (started.Ok)
            {
                worker.Wake(); // the analysis starts now, not in a few seconds
            }

            return Result(started, token => Results.Json(token, Json));
        });

        import.MapGet("history", async (AppDbContext db, CurrentUser me, CancellationToken ct) =>
            Results.Json(await AppLibrary.ImportHistoryAsync(db, me.RequiredId, ct), Json));

        // what waits in the import folders of the person (the top of the page Import): started with POST import { storage, path } (a device: backup/sort)
        import.MapGet("waiting", async (AppDbContext db, CurrentUser me, StorageConnections connections, CancellationToken ct) =>
            Results.Json(await AppLibrary.WaitingFoldersAsync(db, connections, me.RequiredId, ct), Json));

        import.MapGet("{token}", async (string token, AppDbContext db, CurrentUser me, CancellationToken ct) =>
            await AppLibrary.ImportAsync(db, me.RequiredId, token, ct) is { } view ? Results.Json(view, Json) : NotFound());

        import.MapGet("{token}/items/{id}/thumb", async (string token, string id, HttpContext http, AppDbContext db, CurrentUser me, ThumbnailCache cache) =>
            Picture(http, await AppLibrary.ImportThumbAsync(db, cache, me.RequiredId, token, id, http.RequestAborted)));

        // the picture of a file shown large (the viewer of the review)
        import.MapGet("{token}/items/{id}/preview", async (string token, string id, HttpContext http, AppDbContext db, CurrentUser me, ThumbnailCache cache) =>
            Picture(http, await AppLibrary.ImportPreviewAsync(db, cache, me.RequiredId, token, id, http.RequestAborted)));

        // files into another group or a new one, a group into another one (only in review)
        import.MapPost("{token}/move", async (string token, HttpContext http, AppDbContext db, CurrentUser me) =>
        {
            var (body, error) = await BodyAsync<JsonElement>(http);
            return error ?? Result(await AppLibrary.MoveImportAsync(db, me.RequiredId, token, body, http.RequestAborted), view => Results.Json(view, Json));
        });

        import.MapPost("{token}/merge", async (string token, HttpContext http, AppDbContext db, CurrentUser me) =>
        {
            var (body, error) = await BodyAsync<JsonElement>(http);
            return error ?? Result(await AppLibrary.MergeImportAsync(db, me.RequiredId, token, body, http.RequestAborted), view => Results.Json(view, Json));
        });

        import.MapPost("{token}/decide", async (string token, HttpContext http, AppDbContext db, CurrentUser me, ImportWorker worker) =>
        {
            var (input, error) = await BodyAsync<ApiImportDecision>(http, named: true);
            if (error is not null)
            {
                return error;
            }

            var decided = await AppLibrary.DecideImportAsync(db, me.RequiredId, token, input!, http.RequestAborted);
            if (decided.Ok && input!.Start == true)
            {
                worker.Wake(); // the run starts now
            }

            return Result(decided, view => Results.Json(view, Json));
        });

        import.MapPost("{token}/cancel", async (string token, AppDbContext db, CurrentUser me, IConfiguration configuration, CancellationToken ct) =>
            Result(await AppLibrary.CancelImportAsync(db, me.RequiredId, token, configuration["DataDirectory"] ?? "/data", ct), _ => Results.Json(new { ok = true }, Json)));
    }

    /// <summary>Explore: the automatic albums of the web page Explore (<c>?all=true</c>: every place, country and camera) and the photos of one of them.</summary>
    private static void MapExplore(RouteGroupBuilder api, AuthorizationPolicy policy)
    {
        var explore = api.MapGroup("explore").RequireAuthorization(policy);
        explore.MapGet("", async (bool? all, AppDbContext db, CurrentUser me, LibrarySettings settings, CancellationToken ct) =>
            Results.Json(await AppLibrary.ExploreAsync(db, me.RequiredId, settings.Current, all == true, ct), Json));

        explore.MapGet("media", async (string? scope, AppDbContext db, CurrentUser me, CancellationToken ct) =>
            Result(await AppLibrary.ExploreMediaAsync(db, me.RequiredId, scope, ct), media => Results.Json(media, Json)));
    }

    // ---- the pieces ------------------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> ChangeMediaAsync(string lib, string id, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections, PhotoMarks? marks,
        Func<DevelopSettings, DevelopSettings>? changeDevelop, DevelopRenderer? renderer)
    {
        if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is not { } found
            || !long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var mediaId))
        {
            return NotFound();
        }

        var change = await MarkService.SetAsync(db, connections, me.RequiredId, mediaId, found.Storage.Id, marks, changeDevelop, http.RequestAborted);
        if (change.Ok && renderer is not null)
        {
            // the thumbnails of the new development are ready when the app asks for them
            await renderer.EnsureAsync(change.Value!, http.RequestAborted);
        }

        return await ResultAsync(change, async media => Results.Json(await AppLibrary.ToApiAsync(db, me.RequiredId, media, http.RequestAborted), Json));
    }

    private static async Task<IResult> PictureAsync(string lib, string id, ThumbKind kind, HttpContext http, AppDbContext db, CurrentUser me, ThumbnailCache cache, DevelopRenderer renderer)
    {
        if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is not { } found
            || await AppLibrary.FindAsync(db, found.Storage.Id, id, http.RequestAborted) is not { } media)
        {
            return NotFound();
        }

        var key = media.ContentHash;
        byte[]? data = null;
        if (media.DevelopHash is { } developed)
        {
            data = await renderer.ReadAsync(media, kind, http.RequestAborted);
            key = data is null ? key : developed;
        }

        var undeveloped = media.DevelopHash is not null && data is null;
        data ??= ThumbnailCache.IsHash(media.ContentHash) ? await cache.ReadAsync(media.ContentHash, kind, http.RequestAborted) : null;
        if (data is null)
        {
            return Error(StatusCodes.Status404NotFound, Text.T("Api.Error.NoPicture"));
        }

        if (undeveloped)
        {
            // the developed picture cannot be made now (the original cannot be read for the moment …): the picture as it is, which no app may keep under the
            // pictureVersion of the developed one – the next request asks for the developed picture again
            LibraryEndpoints.Undeveloped(http.Response);
            return Results.Bytes(data, "image/jpeg");
        }

        var etag = $"\"{key[..16]}{(kind == ThumbKind.Thumb ? "t" : "p")}\"";
        http.Response.Headers.ETag = etag;
        http.Response.Headers.CacheControl = "private, no-cache";
        if (http.Request.Headers.IfNoneMatch.ToString().Contains(etag, StringComparison.Ordinal))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        return Results.Bytes(data, "image/jpeg");
    }

    private static async Task<IResult> UploadAsync(string lib, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections, MediaIndexer indexer,
        LibrarySettings settings, string dataDirectory)
    {
        var ct = http.RequestAborted;
        if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, ct) is not { } found)
        {
            return NotFound();
        }

        if (found.Role < AccessRole.Editor)
        {
            return Error(StatusCodes.Status403Forbidden, Text.T("Marks.Error.ReadOnly"));
        }

        AllowSlowBody(http);
        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var type) || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 and <= 200 } boundary)
        {
            return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Multipart"), "file");
        }

        var max = settings.Current.MaxUploadBytes;
        if (max > 0 && http.Request.ContentLength > max + AppLibrary.MaxSidecarBytes + 64 * 1024)
        {
            return Error(StatusCodes.Status413PayloadTooLarge, Text.T("Api.Error.TooLarge", Ui.Bytes(max)), "file");
        }

        if (await NoRoomAsync(http, db, me.RequiredId, connections, found.Storage.Id, dataDirectory) is { } full)
        {
            return full;
        }

        string? albumPath = null, fileName = null, temp = null, sidecar = null;
        DateTimeOffset? modified = null;
        var keep = false;
        try
        {
            var reader = new MultipartReader(boundary, http.Request.Body) { HeadersLengthLimit = 16 * 1024 };
            while (await reader.ReadNextSectionAsync(ct) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition))
                {
                    continue;
                }

                var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
                if (name == "sidecar")
                {
                    // the XMP sidecar of the file (after it): a text of at most 2 MB, read by the safe reader of the sidecars (AppLibrary.ImportAsync)
                    if (sidecar is null)
                    {
                        sidecar = await ReadLimitedTextAsync(section.Body, AppLibrary.MaxSidecarBytes, ct);
                        if (sidecar is null)
                        {
                            return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Sidecar", Ui.Bytes(AppLibrary.MaxSidecarBytes)), "sidecar");
                        }
                    }
                }
                else if (disposition.IsFileDisposition() || name == "file")
                {
                    if (temp is not null)
                    {
                        continue; // one file per request
                    }

                    fileName = HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value;
                    var folder = Path.Combine(dataDirectory, "tmp");
                    Directory.CreateDirectory(folder);
                    temp = Path.Combine(folder, $"{Guid.NewGuid():N}{Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant()}");
                    if (!await CopyLimitedAsync(section.Body, temp, max, ct))
                    {
                        return Error(StatusCodes.Status413PayloadTooLarge, Text.T("Api.Error.TooLarge", Ui.Bytes(max)), "file");
                    }
                }
                else
                {
                    using var text = new StreamReader(section.Body);
                    var buffer = new char[4096];
                    var read = await text.ReadBlockAsync(buffer, ct);
                    var value = new string(buffer, 0, read).Trim();
                    if (name == "albumPath")
                    {
                        albumPath = value;
                    }
                    else if (name == "modified" && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
                    {
                        modified = time;
                    }
                    else if (name == "duplicates")
                    {
                        keep = value.Equals("keep", StringComparison.OrdinalIgnoreCase); // skip (the default) or keep
                    }
                }
            }

            if (temp is null || albumPath is null)
            {
                return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Multipart"), temp is null ? "file" : "albumPath");
            }

            var change = await AppLibrary.ImportAsync(db, connections, indexer, me.RequiredId, found.Storage.Id, albumPath, fileName, modified, temp, sidecar, keep, CancellationToken.None);
            return await ResultAsync(change, async upload =>
            {
                if (upload.Duplicate)
                {
                    http.Response.Headers[DuplicateHeader] = "true"; // the photo of the library with this content: nothing was written
                }

                return Results.Json(await AppLibrary.ToApiAsync(db, me.RequiredId, upload.Media, CancellationToken.None), Json);
            });
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException && !ct.IsCancellationRequested)
        {
            return BodyFailed(http, ex, Text.T("Api.Error.Multipart"));
        }
        finally
        {
            if (temp is not null && File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    /// <summary>Copies the bytes of an upload into a file; false when they are more than <paramref name="max"/> (0 = no limit).</summary>
    private static async Task<bool> CopyLimitedAsync(Stream source, string file, long max, CancellationToken ct)
    {
        await using var target = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (max > 0 && total > max)
            {
                return false;
            }

            await target.WriteAsync(buffer.AsMemory(0, read), ct);
        }

        return true;
    }

    /// <summary>The text of a part of an upload (UTF-8, a byte order mark honoured); null when it is more than <paramref name="max"/> bytes.</summary>
    private static async Task<string?> ReadLimitedTextAsync(Stream source, long max, CancellationToken ct)
    {
        using var bytes = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            if (bytes.Length + read > max)
            {
                return null;
            }

            bytes.Write(buffer, 0, read);
        }

        bytes.Position = 0;
        using var reader = new StreamReader(bytes, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(ct);
    }

    /// <summary>Runs a change of a library the person may see (404 otherwise).</summary>
    private static async Task<IResult> WithLibraryAsync(string lib, AppDbContext db, CurrentUser me, HttpContext http, Func<long, Task<IResult>> change)
        => await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is { } found ? await change(found.Storage.Id) : NotFound();

    private static async Task<IResult> ResultAsync<T>(LibraryChange<T> change, Func<T, Task<IResult>> ok) => change.Ok ? await ok(change.Value!) : Result(change, _ => Results.Empty);

    internal static IResult Result<T>(LibraryChange<T> change, Func<T, IResult> ok) => change.Status switch
    {
        ChangeStatus.Ok => ok(change.Value!),
        ChangeStatus.NotFound => change.Field is null ? NotFound() : Error(StatusCodes.Status404NotFound, change.Message ?? Text.T("Api.Error.NotFound"), change.Field),
        ChangeStatus.Forbidden => Error(StatusCodes.Status403Forbidden, change.Message ?? Text.T("Api.Error.Forbidden"), change.Field),
        ChangeStatus.Invalid => Error(StatusCodes.Status400BadRequest, change.Message ?? Text.T("Common.CheckForm"), change.Field),
        ChangeStatus.Conflict => Error(StatusCodes.Status409Conflict, change.Message ?? Text.T("Api.Error.Conflict"), change.Field),
        ChangeStatus.Full => Error(StatusCodes.Status507InsufficientStorage, change.Message ?? Text.T("Storages.Error.Full"), "space"),
        _ => Error(StatusCodes.Status500InternalServerError, change.Message ?? Text.T("Api.Error.Storage"), change.Field),
    };

    private static IResult NotFound() => Error(StatusCodes.Status404NotFound, Text.T("Api.Error.NotFound"));

    /// <summary>A JPEG of a file of an import (kept an hour by the app), or 404 when there is none (yet).</summary>
    private static IResult Picture(HttpContext http, byte[]? data)
    {
        if (data is null)
        {
            return Error(StatusCodes.Status404NotFound, Text.T("Api.Error.NoPicture"));
        }

        http.Response.Headers.CacheControl = "private, max-age=3600";
        return Results.Bytes(data, "image/jpeg");
    }

    public static IResult Error(int status, string message, string? field = null) => Results.Json(new ApiError(message, field), Json, statusCode: status);

    private static long[]? Ids(string[]? ids)
    {
        if (ids is null || ids.Length == 0 || ids.Length > 5000)
        {
            return null;
        }

        var parsed = ids.Select(s => long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0).Distinct().ToArray();
        return parsed.All(id => id > 0) ? parsed : null;
    }

    /// <summary>
    /// Reads the JSON of a request; an empty, broken or not-JSON body answers 400 with a message – <paramref name="named"/>: with the field a value of the wrong
    /// kind is in (<c>{ "name": 5 }</c>: <c>name</c>; the endpoints of the people and the import).
    /// </summary>
    private static async Task<(T? Value, IResult? Error)> BodyAsync<T>(HttpContext http, bool named = false)
    {
        try
        {
            var value = await http.Request.ReadFromJsonAsync<T>(Json, http.RequestAborted);
            return value is null ? (default, Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Body"))) : (value, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            return (default, Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Body"), named && ex is JsonException json ? FieldOf(json) : null));
        }
    }

    /// <summary>The field of a body a <see cref="JsonException"/> is about (its path <c>$.sky</c>: <c>sky</c>), else null.</summary>
    private static string? FieldOf(JsonException ex) =>
        ex.Path is { Length: > 2 } path && path.StartsWith("$.", StringComparison.Ordinal) ? path[2..].Split(['.', '['])[0] : null;

    /// <summary>The address of MatPhoto the person opens (the public address of the administration, else the one of the request).</summary>
    internal static async Task<string> BaseUrlAsync(HttpContext http, AppDbContext db)
    {
        var configured = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
            db.SystemSettings.Where(s => s.Id == 1).Select(s => s.PublicUrl), http.RequestAborted);
        var fixedUrl = http.RequestServices.GetService<MatPlatform.MatPlatformSettings>()?.AppPublicUrl;
        var url = !string.IsNullOrWhiteSpace(fixedUrl) ? fixedUrl : configured;
        return !string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out _) ? url.TrimEnd('/') : $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}";
    }

    /// <summary>The API answers with its own JSON: the status pages of the browser (an HTML page for 404) stay out of it.</summary>
    internal static ValueTask<object?> PlainErrors(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (context.HttpContext.Features.Get<IStatusCodePagesFeature>() is { } pages)
        {
            pages.Enabled = false;
        }

        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return next(context);
    }
}
