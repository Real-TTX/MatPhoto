using System.Globalization;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;

namespace MatPhoto.Services.Apps;

/// <summary>
/// A photo out to an editor on the computer of a person and its finished copy back in (docs/APP-API.md, "A photo in an editor"); the business layer is
/// <see cref="EditedCopies"/>, the same as for MatPixel in the browser (<see cref="EditEndpoints"/>), which shares the reading of the body and the answers here.
/// </summary>
public static partial class AppApiEndpoints
{
    private static void MapEdited(RouteGroupBuilder lib)
    {
        // the photo as it is shown, in full size: the original of a JPEG, PNG or WebP without a development, else a JPEG made for this request
        lib.MapGet("{lib}/media/{id}/developed", async (string lib, string id, HttpContext http, AppDbContext db, CurrentUser me, DevelopRenderer renderer, StorageConnections connections) =>
        {
            if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is not { } found
                || await AppLibrary.FindAsync(db, found.Storage.Id, id, http.RequestAborted) is not { Type: MediaType.Photo } media)
            {
                return NotFound();
            }

            var etag = $"\"{AppLibrary.PictureVersionOf(media)}\"";
            http.Response.Headers.ETag = etag;
            http.Response.Headers.CacheControl = "private, no-cache";
            return http.Request.Headers.IfNoneMatch.ToString().Contains(etag, StringComparison.Ordinal)
                ? Results.StatusCode(StatusCodes.Status304NotModified)
                : await EditorPictureAsync(http, renderer, connections, media);
        });

        lib.MapPost("{lib}/media/{id}/edited", async (string lib, string id, string? copy, HttpContext http, AppDbContext db, CurrentUser me, StorageConnections connections,
            MediaIndexer indexer, LibrarySettings settings, IConfiguration configuration) =>
        {
            if (await AppLibrary.OpenAsync(db, me.RequiredId, lib, http.RequestAborted) is not { } found
                || await AppLibrary.FindAsync(db, found.Storage.Id, id, http.RequestAborted) is not { } media)
            {
                return NotFound();
            }

            var before = long.TryParse(copy, NumberStyles.None, CultureInfo.InvariantCulture, out var known) ? known : (long?)null;
            return await SaveCopyAsync(http, db, connections, indexer, settings, configuration, me.RequiredId, media.Id, new EditedCopyOf(Copy: before),
                async saved => Results.Json(await AppLibrary.ToApiAsync(db, me.RequiredId, saved, CancellationToken.None), Json));
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());
    }

    /// <summary>The photo for an editor (<see cref="EditedCopies.PictureAsync"/>): the bytes of the original, or the JPEG made for it. 422 when it cannot be drawn.</summary>
    internal static async Task<IResult> EditorPictureAsync(HttpContext http, DevelopRenderer renderer, StorageConnections connections, Media media)
    {
        var picture = await EditedCopies.PictureAsync(renderer, connections, media, http.RequestAborted);
        if (picture.Ok)
        {
            return picture.Value!.Jpeg is { } jpeg
                ? Results.Bytes(jpeg, "image/jpeg")
                : await LibraryEndpoints.OriginalAsync(http, connections, media.Storage!, media.Path, media.FileName, picture.Value.MimeType, media.Size, media.FileModified, download: false);
        }

        http.Response.Headers.Remove(Microsoft.Net.Http.Headers.HeaderNames.ETag);
        return picture.Status == ChangeStatus.Invalid ? Error(StatusCodes.Status422UnprocessableEntity, picture.Message!) : Result(picture, _ => Results.Empty);
    }

    /// <summary>
    /// The finished copy of a photo: the raw picture of the body (JPEG or PNG) with the limits of an upload, taken into the library by <see cref="EditedCopies.SaveAsync"/>;
    /// the right is checked before the body is read (a copy of many megabytes need not travel for a 403).
    /// </summary>
    internal static async Task<IResult> SaveCopyAsync(HttpContext http, AppDbContext db, StorageConnections connections, MediaIndexer indexer, LibrarySettings settings,
        IConfiguration configuration, long userId, long mediaId, EditedCopyOf known, Func<Media, Task<IResult>> answer)
    {
        var ct = http.RequestAborted;
        var opened = await EditedCopies.OpenAsync(db, userId, mediaId, ct);
        if (!opened.Ok)
        {
            return Result(opened, _ => Results.Empty);
        }

        AllowSlowBody(http);
        var data = configuration["DataDirectory"] ?? "/data";
        var max = settings.Current.MaxUploadBytes;
        if (max > 0 && http.Request.ContentLength > max)
        {
            return Error(StatusCodes.Status413PayloadTooLarge, Text.T("Api.Error.TooLarge", Ui.Bytes(max)), "file");
        }

        if (await NoRoomAsync(http, db, userId, connections, opened.Value!.StorageId, data) is { } full)
        {
            return full;
        }

        var folder = Path.Combine(data, "tmp");
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $"{Guid.NewGuid():N}.edited");
        try
        {
            return await CopyLimitedAsync(http.Request.Body, temp, max, ct)
                ? await ResultAsync(await EditedCopies.SaveAsync(db, connections, indexer, userId, mediaId, temp, known, CancellationToken.None), answer)
                : Error(StatusCodes.Status413PayloadTooLarge, Text.T("Api.Error.TooLarge", Ui.Bytes(max)), "file");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException && !ct.IsCancellationRequested)
        {
            return BodyFailed(http, ex, Text.T("Edit.Error.Picture"));
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
