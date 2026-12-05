using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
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
public static class AppApiEndpoints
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

        lib.MapGet("{lib}/media", async (string lib, string? cursor, int? limit, AppDbContext db, CurrentUser me, CancellationToken ct) =>
            await AppLibrary.OpenAsync(db, me.RequiredId, lib, ct) is { } found
                ? Results.Json(await AppLibrary.MediaAsync(db, found.Storage.Id, cursor, limit, ct), Json)
                : NotFound());

        // one photo as its sidecar says it (read first when its development is not confirmed, developRead): an app about to copy its development or open it asks for this
        lib.MapGet("{lib}/media/{id}", async (string lib, string id, AppDbContext db, CurrentUser me, StorageConnections connections, CancellationToken ct) =>
            await AppLibrary.OpenAsync(db, me.RequiredId, lib, ct) is { } found && await AppLibrary.PhotoAsync(db, connections, found.Storage, id, ct) is { } media
                ? Results.Json(media, Json)
                : NotFound());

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

            return await VideoEndpoints.PlayAsync(http, db, media, rendition: false, "a" + me.RequiredId, share: false, worker, cache, tools, connections);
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

            return Result(changed, media => Results.Json(AppLibrary.ToApi(media), Json));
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
                Result(await MediaActions.MoveAsync(db, connections, me.RequiredId, storageId, ids, input.AlbumPath, http.RequestAborted),
                    moved => Results.Json(moved.Select(AppLibrary.ToApi), Json)));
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
                Result(await TrashService.RestoreAsync(db, connections, me.RequiredId, storageId, ids, http.RequestAborted), restored => Results.Json(restored.Select(AppLibrary.ToApi), Json)));
        });

        lib.MapPost("{lib}/trash/empty", (string lib, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections) =>
            WithLibraryAsync(lib, db, me, http, async storageId =>
                Result(await TrashService.EmptyAsync(db, connections, me.RequiredId, storageId, http.RequestAborted), deleted => Results.Json(new { deleted }, Json))));

        // ---- the upload of an import -----------------------------------------------------------------------------------------------------
        lib.MapPost("{lib}/media", (string lib, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections, MediaIndexer indexer, LibrarySettings settings,
            Microsoft.Extensions.Configuration.IConfiguration configuration) => UploadAsync(lib, http, db, me, connections, indexer, settings, configuration["DataDirectory"] ?? "/data"))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());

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

        return Result(change, media => Results.Json(AppLibrary.ToApi(media), Json));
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

            var change = await AppLibrary.ImportAsync(db, connections, indexer, me.RequiredId, found.Storage.Id, albumPath, fileName, modified, temp, sidecar, keep, ct);
            return Result(change, upload =>
            {
                if (upload.Duplicate)
                {
                    http.Response.Headers[DuplicateHeader] = "true"; // the photo of the library with this content: nothing was written
                }

                return Results.Json(AppLibrary.ToApi(upload.Media), Json);
            });
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException && !ct.IsCancellationRequested)
        {
            return Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Multipart"), "file");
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

    private static IResult Result<T>(LibraryChange<T> change, Func<T, IResult> ok) => change.Status switch
    {
        ChangeStatus.Ok => ok(change.Value!),
        ChangeStatus.NotFound => NotFound(),
        ChangeStatus.Forbidden => Error(StatusCodes.Status403Forbidden, change.Message ?? Text.T("Api.Error.Forbidden"), change.Field),
        ChangeStatus.Invalid => Error(StatusCodes.Status400BadRequest, change.Message ?? Text.T("Common.CheckForm"), change.Field),
        ChangeStatus.Conflict => Error(StatusCodes.Status409Conflict, change.Message ?? Text.T("Api.Error.Conflict"), change.Field),
        _ => Error(StatusCodes.Status500InternalServerError, change.Message ?? Text.T("Api.Error.Storage"), change.Field),
    };

    private static IResult NotFound() => Error(StatusCodes.Status404NotFound, Text.T("Api.Error.NotFound"));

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

    /// <summary>Reads the JSON of a request; an empty, broken or not-JSON body answers 400 with a message.</summary>
    private static async Task<(T? Value, IResult? Error)> BodyAsync<T>(HttpContext http)
    {
        try
        {
            var value = await http.Request.ReadFromJsonAsync<T>(Json, http.RequestAborted);
            return value is null ? (default, Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Body"))) : (value, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            return (default, Error(StatusCodes.Status400BadRequest, Text.T("Api.Error.Body")));
        }
    }

    /// <summary>The field of a body a <see cref="JsonException"/> is about (its path <c>$.sky</c>: <c>sky</c>), else null.</summary>
    private static string? FieldOf(JsonException ex) =>
        ex.Path is { Length: > 2 } path && path.StartsWith("$.", StringComparison.Ordinal) ? path[2..].Split(['.', '['])[0] : null;

    /// <summary>The address of MatPhoto the person opens (the public address of the administration, else the one of the request).</summary>
    private static async Task<string> BaseUrlAsync(HttpContext http, AppDbContext db)
    {
        var configured = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
            db.SystemSettings.Where(s => s.Id == 1).Select(s => s.PublicUrl), http.RequestAborted);
        var fixedUrl = http.RequestServices.GetService<MatPlatform.MatPlatformSettings>()?.AppPublicUrl;
        var url = !string.IsNullOrWhiteSpace(fixedUrl) ? fixedUrl : configured;
        return !string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out _) ? url.TrimEnd('/') : $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}";
    }

    /// <summary>The API answers with its own JSON: the status pages of the browser (an HTML page for 404) stay out of it.</summary>
    private static ValueTask<object?> PlainErrors(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (context.HttpContext.Features.Get<IStatusCodePagesFeature>() is { } pages)
        {
            pages.Enabled = false;
        }

        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return next(context);
    }
}
