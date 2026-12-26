using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;

namespace MatPhoto.Services.Library;

/// <summary>
/// A look of the page "Verbessern": a name (<c>Viewer.Look.{key}</c>) for a set of values of the tools of the development. It is no tool of its own – what is
/// stored is the values –, so a photo with a look is developed the same in MatPhoto Desktop and by its engine here.
/// </summary>
public sealed record PhotoLook(string Key, DevelopSettings Tone)
{
    /// <summary>The name in the language of the request.</summary>
    public string Name => Text.T("Viewer.Look." + Key);
}

/// <summary>What the page "Verbessern" starts with: the development the sidecar has and the looks.</summary>
public sealed record PhotoTone(DevelopSettings Develop, IReadOnlyList<PhotoLook> Looks);

/// <summary>
/// "Verbessern": a few sliders and a row of looks for a photo, in the web viewer and in an app (docs/APP-API.md). The values are those of the development in the
/// sidecar; the pictures while somebody tries them are drafts (<see cref="DevelopRenderer.DraftAsync"/>), stored nowhere.
/// </summary>
public static class PhotoToneService
{
    /// <summary>The looks in the order of the row, the same keys and values as MatPhoto Desktop (<c>LookService</c>): change both.</summary>
    public static readonly IReadOnlyList<PhotoLook> Looks =
    [
        new("auto", new DevelopSettings { Enhance = 60 }),
        new("crisp", new DevelopSettings { Enhance = 30, Contrast = 12, Texture = 20, Clarity = 8, Vibrance = 15 }),
        new("dramatic-sky", new DevelopSettings { Sky = 70, Contrast = 15, Dehaze = 12, Texture = 15, Vibrance = 10 }),
        new("golden-hour", new DevelopSettings { GoldenHour = 60, Glow = 15, Vibrance = 12, Shadows = 10 }),
        new("clear-view", new DevelopSettings { Dehaze = 35, Sky = 30, Texture = 15, Contrast = 8 }),
        new("cinema", new DevelopSettings
        {
            Contrast = 20, Saturation = -12, Blacks = -8, Vignette = -20, ShadowHue = 190, ShadowSaturation = 40, HighlightHue = 32, HighlightSaturation = 32,
        }),
        new("bw-classic", new DevelopSettings { Grayscale = true, Contrast = 20, Texture = 15 }),
    ];

    /// <summary>A photo the person may develop: 404 for one they do not see, 400 on the field <c>develop</c> for a video, 403 for a Viewer.</summary>
    public static async Task<LibraryChange<Media>> FindAsync(AppDbContext db, long userId, long mediaId, long? storageId, CancellationToken ct = default)
    {
        var media = await LibraryService.FindAsync(db, userId, mediaId, ct);
        if (media?.Storage is null || (storageId is { } only && only != media.StorageId) || (media.Traits & MediaTraits.LiveVideo) != 0)
        {
            return LibraryChange<Media>.Fail(ChangeStatus.NotFound);
        }

        if (media.Type != MediaType.Photo)
        {
            return LibraryChange<Media>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.VideoDevelop"), "develop");
        }

        return (await StorageAccess.WritableIdsAsync(db, userId, ct)).Contains(media.StorageId)
            ? LibraryChange<Media>.Success(media)
            : LibraryChange<Media>.Fail(ChangeStatus.Forbidden, Text.T("Marks.Error.ReadOnly"));
    }

    /// <summary>The development of a photo as its sidecar says it (read first when its reading is not confirmed) and the looks.</summary>
    public static async Task<LibraryChange<PhotoTone>> OpenAsync(AppDbContext db, StorageConnections connections, long userId, long mediaId, long? storageId, CancellationToken ct = default)
    {
        var found = await FindAsync(db, userId, mediaId, storageId, ct);
        if (!found.Ok)
        {
            return new LibraryChange<PhotoTone>(found.Status, null, found.Message, found.Field);
        }

        return await MarkService.ReadIfUnreadAsync(db, connections, found.Value!.Storage!, found.Value, ct) is { } media
            ? LibraryChange<PhotoTone>.Success(new PhotoTone(DevelopSettings.FromJson(media.Develop), Looks))
            : LibraryChange<PhotoTone>.Fail(ChangeStatus.NotFound);
    }
}
