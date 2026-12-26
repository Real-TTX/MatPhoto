using System.Net.Http.Headers;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Apps;
using MatPhoto.Services.Storages;

namespace MatPhoto.Services.Library;

/// <summary>
/// The addresses of "Open in MatPixel" (MatPixel's docs/EDIT.md): the start of a session by the viewer (<c>POST /live/media/{id}/edit</c>, answers the address to
/// open), and the two addresses MatPixel's server calls with the token of the session as a bearer token – <c>GET /api/v1/edit/{id}/content</c> (the photo) and
/// <c>PUT /api/v1/edit/{id}/copy</c> (the finished copy). 401: no token of a session, or it is over; 403: the person may not change the library any more; 404: the
/// photo is gone; errors are <c>{ "error": "a sentence" }</c> in the language of the session.
/// </summary>
public static class EditEndpoints
{
    public const string Prefix = "/api/v1/edit";

    public static void MapEditEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/live/media/{id:long}/edit", async (long id, HttpContext http, AppDbContext db, CurrentUser me, ImageEditService edits) =>
        {
            var started = await edits.StartAsync(me.RequiredId, id, await AppApiEndpoints.BaseUrlAsync(http, db), http.RequestAborted);
            return started.Ok
                ? Results.Json(new { url = started.Value })
                : Results.Json(new { error = started.Message ?? Text.T("Api.Error.NotFound") }, statusCode: started.Status == ChangeStatus.NotFound ? StatusCodes.Status404NotFound : StatusCodes.Status422UnprocessableEntity);
        }).AddEndpointFilter(LibraryEndpoints.Antiforgery);

        var edit = app.MapGroup(Prefix + "/{id:long}").AllowAnonymous().DisableAntiforgery().AddEndpointFilter(AppApiEndpoints.PlainErrors).AddEndpointFilter(ErrorsOfTheContract);
        edit.MapGet("content", async (long id, HttpContext http, AppDbContext db, ImageEditService edits, DevelopRenderer renderer, StorageConnections connections) =>
        {
            if (SessionOf(http, edits, id) is not { } session)
            {
                return Expired();
            }

            var opened = await EditedCopies.OpenAsync(db, session.UserId, id, http.RequestAborted);
            return opened.Ok ? await AppApiEndpoints.EditorPictureAsync(http, renderer, connections, opened.Value!) : AppApiEndpoints.Result(opened, _ => Results.Empty);
        });

        edit.MapPut("copy", async (long id, HttpContext http, AppDbContext db, ImageEditService edits, StorageConnections connections, MediaIndexer indexer, LibrarySettings settings,
            IConfiguration configuration) =>
        {
            if (SessionOf(http, edits, id) is not { } session)
            {
                return Expired();
            }

            return await AppApiEndpoints.SaveCopyAsync(http, db, connections, indexer, settings, configuration, session.UserId, id, new EditedCopyOf(Session: session.Id), async copy =>
            {
                var place = await EditedCopies.PlaceOfAsync(db, copy);
                return Results.Json(new { name = copy.FileName, place, url = ImageEditService.PageOf(session.Origin, copy) });
            });
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());
    }

    /// <summary>The session of the bearer token when it is one of this photo; the request goes on in its language (the answer is shown in the editor).</summary>
    private static EditSession? SessionOf(HttpContext http, ImageEditService edits, long id)
    {
        var token = AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization, out var header) && header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ? header.Parameter : null;
        if (edits.Read(token) is not { } session || session.MediaId != id)
        {
            return null;
        }

        System.Globalization.CultureInfo.CurrentUICulture = Languages.UiCulture(session.Language);
        return session;
    }

    private static IResult Expired() => AppApiEndpoints.Error(StatusCodes.Status401Unauthorized, Text.T("Edit.Error.Expired"));

    /// <summary>The errors both ways share (<see cref="ApiError"/>) in the shape of this contract.</summary>
    private static async ValueTask<object?> ErrorsOfTheContract(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var answer = await next(context);
        return answer is IValueHttpResult { Value: ApiError error } and IStatusCodeHttpResult { StatusCode: { } status }
            ? Results.Json(new { error = error.Message }, statusCode: status)
            : answer;
    }
}
