using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPlatform;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>
/// What the token of a session names: the photo, the person, the right, and – for the answer of a save, which arrives at the address for apps – the language and the
/// public address of MatPhoto.
/// </summary>
public sealed record EditSession(Guid Id, long MediaId, long UserId, string Right, string Language, string Origin)
{
    /// <summary>Reads the photo and saves a copy of it.</summary>
    public const string Edit = "edit";
}

/// <summary>
/// "Open in MatPixel": MatPhoto consumes the capability <c>image.edit</c> (MatPixel's docs/EDIT.md, version 1). The server starts a session at the editor with the key
/// of the binding and gets the address the browser opens. The editor's server then reads the photo and saves the copy at the endpoints of
/// <see cref="EditEndpoints"/> with the token of the session: protected, valid for seven days, and only a name for the photo and the person – the right is checked
/// again at every request (<see cref="EditedCopies.OpenAsync"/>).
/// </summary>
public sealed class ImageEditService(AppDbContext db, MatBindings bindings, MatPlatformSettings platform, IDataProtectionProvider protection, IHttpClientFactory clients,
    ILogger<ImageEditService> log)
{
    public const string Capability = "image.edit";
    public const string HttpClientName = "image.edit";

    private const string Purpose = "MatPhoto.ImageEdit.v1";
    private const int MaxError = 300;

    /// <summary>How long a session lives, at the editor and here.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Started(string? Path, string? Url);

    private sealed record Refused(string? Error);

    /// <summary>Whether the viewer offers a photo to the editor: one the person may change, and an editor is connected (by a broker or by hand).</summary>
    public async Task<bool> OffersAsync(MediaDetail photo, CancellationToken ct = default)
        => photo is { Type: MediaType.Photo, CanEdit: true } && (await bindings.GetAsync(Capability, ct)).IsBound;

    /// <summary>Starts a session for a photo; the value is the address to open. <paramref name="origin"/> is the address of MatPhoto the person uses.</summary>
    public async Task<LibraryChange<string>> StartAsync(long userId, long mediaId, string origin, CancellationToken ct = default)
    {
        var opened = await EditedCopies.OpenAsync(db, userId, mediaId, ct);
        if (!opened.Ok)
        {
            return LibraryChange<string>.Fail(opened.Status, opened.Message);
        }

        var editor = await bindings.GetAsync(Capability, ct);
        if (!editor.IsBound)
        {
            return LibraryChange<string>.Fail(ChangeStatus.Failed, Text.T("Edit.Error.NotConnected"));
        }

        var media = opened.Value!;
        var person = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.DisplayName, u.Email }).FirstAsync(ct);
        var forApps = $"{platform.AppInternalUrl ?? origin}{EditEndpoints.Prefix}/{mediaId.ToString(CultureInfo.InvariantCulture)}";
        var body = new
        {
            app = "MatPhoto",
            fileName = FileNameOf(media),
            title = EditedCopies.TitleOf(media.FileName),
            place = media.Album?.Name ?? string.Empty,
            contentUrl = forApps + "/content",
            saveUrl = forApps + "/copy",
            accessToken = TokenOf(new EditSession(Guid.NewGuid(), mediaId, userId, EditSession.Edit, Languages.Current, origin)),
            saves = new[] { "jpg", "png" },
            user = new { id = userId.ToString(CultureInfo.InvariantCulture), name = person.DisplayName, email = person.Email },
            returnUrl = PageOf(origin, media),
            language = Languages.Current,
        };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{editor.ServerUrl}/api/provides/{Capability}/sessions") { Content = JsonContent.Create(body, options: Json) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", editor.Key);
            using var response = await clients.CreateClient(HttpClientName).SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
            {
                var started = await response.Content.ReadFromJsonAsync<Started>(Json, ct);
                if (AddressOf(started, editor) is { } address)
                {
                    return LibraryChange<string>.Success(address);
                }
            }

            log.LogWarning("MatPixel refused a session for a photo: {Status}", (int)response.StatusCode);
            return LibraryChange<string>.Fail(ChangeStatus.Failed, response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => Text.T("Edit.Error.Key"),
                HttpStatusCode.BadRequest when await ReasonAsync(response, ct) is { } reason => reason,
                _ => Text.T("Edit.Error.Failed"),
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or UriFormatException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            log.LogWarning("MatPixel could not be asked for a session: {Message}", ex.Message);
            return LibraryChange<string>.Fail(ChangeStatus.Failed, Text.T(ex is JsonException ? "Edit.Error.Failed" : "Edit.Error.Unreachable"));
        }
    }

    /// <summary>The page of a photo in its album.</summary>
    public static string PageOf(string origin, Media media)
        => string.Create(CultureInfo.InvariantCulture, $"{origin}/Albums/View/{media.AlbumId}#m{media.Id}");

    /// <summary>The session a token names; null when it is none of MatPhoto, or over.</summary>
    public EditSession? Read(string? token)
    {
        try
        {
            return string.IsNullOrEmpty(token) || JsonSerializer.Deserialize<EditSession>(Protector().Unprotect(token), Json) is not { Right: EditSession.Edit } session ? null : session;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    internal string TokenOf(EditSession session, TimeSpan? lifetime = null) => Protector().Protect(JsonSerializer.Serialize(session, Json), lifetime ?? Lifetime);

    private ITimeLimitedDataProtector Protector() => protection.CreateProtector(Purpose).ToTimeLimitedDataProtector();

    /// <summary>The name of the original with the ending of what the editor gets: a HEIC, a RAW and a developed photo go out as a JPEG.</summary>
    private static string FileNameOf(Media media)
        => media.DevelopHash is null && Path.GetExtension(media.FileName).ToLowerInvariant() is ".jpg" or ".jpeg" or ".jpe" or ".png" or ".webp"
            ? media.FileName
            : Path.GetFileNameWithoutExtension(media.FileName) + ".jpg";

    /// <summary>Where the browser goes: the address the editor answers; its path at the public address of the binding when it names none.</summary>
    private static string? AddressOf(Started? started, MatBinding editor)
        => Uri.TryCreate(started?.Url, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" ? started!.Url
            : started?.Path is { } path && path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal) ? editor.Url + path
            : null;

    /// <summary>The sentence of a 400 of the editor.</summary>
    private static async Task<string?> ReasonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var error = (await response.Content.ReadFromJsonAsync<Refused>(Json, ct))?.Error?.Trim();
            return string.IsNullOrEmpty(error) || error.Length > MaxError ? null : error;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
