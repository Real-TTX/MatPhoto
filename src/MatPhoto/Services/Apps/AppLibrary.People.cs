using System.Globalization;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Faces;
using MatPhoto.Services.Library;

namespace MatPhoto.Services.Apps;

/// <summary>
/// A person of the API for apps: the name (null = "who is this?"), how many photos the account sees of them, the face that shows them (its picture:
/// <c>faces/{id}/picture</c>; null when there is none) and whether they are hidden among the people.
/// </summary>
public sealed record ApiPerson(string Id, string? Name, int PhotoCount, string? CoverFaceId, bool Hidden);

/// <summary>A photo named by its library (the id of its storage) and its id: the photos of a person, of an automatic album, the cover of a card.</summary>
public sealed record ApiMediaRef(string Library, string Id);

/// <summary>A face on a photo: of a person (with a name or not yet) or of nobody yet, and its box (relative to the picture upright, 0 … 1 from the top left).</summary>
public sealed record ApiPhotoFace(string FaceId, string? PersonId, string? Name, double X, double Y, double Width, double Height);

/// <summary>What an app sends to change a person: both optional (a name left out or null keeps it, an empty one takes it away).</summary>
public sealed record ApiPersonInput(string? Name, bool? Hidden);

/// <summary>What an app sends to name a face.</summary>
public sealed record ApiFaceInput(string? Name);

public static partial class AppLibrary
{
    /// <summary>
    /// The people the account sees, as the page People lists them: named first, then those with the most photos (the ones without a name too); the hidden ones only
    /// with <paramref name="hidden"/> (then every person, each saying whether it is hidden). Empty while the recognition is switched off.
    /// </summary>
    public static async Task<IReadOnlyList<ApiPerson>> PeopleAsync(AppDbContext db, long userId, LibraryOptions options, bool hidden, CancellationToken ct = default)
    {
        if (!options.FacesEnabled)
        {
            return [];
        }

        var list = await PeopleService.ListAsync(db, userId, new PeopleCriteria(null, hidden ? "all" : null, "count", true, 1, int.MaxValue), ct);
        return list.Items.Select(ToApi).ToList();
    }

    /// <summary>One person the account sees; null when they see no face of them (404).</summary>
    public static async Task<ApiPerson?> PersonAsync(AppDbContext db, long userId, string? id, CancellationToken ct = default)
        => Id(id) is { } personId && await PeopleService.GetAsync(db, userId, personId, ct) is { } person
            ? new ApiPerson(IdText(person.Id), person.Name, person.Photos, person.CoverFaceId is { } cover ? IdText(cover) : null, person.Hidden)
            : null;

    /// <summary>The photos of a person the account sees, newest first (as the page of the person shows them); null when they see none (404).</summary>
    public static async Task<IReadOnlyList<ApiMediaRef>?> PersonMediaAsync(AppDbContext db, long userId, string? id, CancellationToken ct = default)
        => Id(id) is { } personId && await LibraryService.IdsAsync(db, userId, new MediaScope("person", personId), ct) is { } photos ? Refs(photos) : null;

    /// <summary>
    /// Changes a person as the page Edit does (<see cref="PeopleService.ChangeAsync"/>): hidden or not, the name – a name another person has joins the two, and the
    /// answer is the person that remains. Not found when the account sees no face of the person; forbidden when the name is that of a person they may not change.
    /// </summary>
    public static async Task<LibraryChange<ApiPerson>> ChangePersonAsync(AppDbContext db, long userId, string? id, ApiPersonInput input, CancellationToken ct = default)
    {
        if (Id(id) is not { } personId || await PeopleService.GetAsync(db, userId, personId, ct) is null)
        {
            return LibraryChange<ApiPerson>.Fail(ChangeStatus.NotFound);
        }

        if (NameError(input.Name) is { } error)
        {
            return LibraryChange<ApiPerson>.Fail(ChangeStatus.Invalid, error, "name");
        }

        var outcome = await PeopleService.ChangeAsync(db, userId, personId, input.Name, input.Hidden, ct);
        if (!outcome.Ok)
        {
            return LibraryChange<ApiPerson>.Fail(ChangeStatus.Forbidden, Text.T("Api.Error.PersonDenied"), "name");
        }

        return await PersonAsync(db, userId, IdText(outcome.Value), ct) is { } person ? LibraryChange<ApiPerson>.Success(person) : LibraryChange<ApiPerson>.Fail(ChangeStatus.NotFound);
    }

    /// <summary>The faces on a photo of a library as the info of the web's viewer shows them: its people (each once, not the hidden ones) and the largest faces of nobody.</summary>
    public static async Task<IReadOnlyList<ApiPhotoFace>?> PhotoFacesAsync(AppDbContext db, long storageId, string? id, CancellationToken ct = default)
        => await FindAsync(db, storageId, id, ct) is { } media ? await FacesOfAsync(db, media.Id, ct) : null;

    /// <summary>
    /// Names a face (the viewer's "who is this?", <see cref="PeopleService.AssignAsync"/>: a name nobody has makes a person) and answers the faces of its photo. Not
    /// found when the account may not see it; an empty name is invalid.
    /// </summary>
    public static async Task<LibraryChange<IReadOnlyList<ApiPhotoFace>>> NameFaceAsync(AppDbContext db, long userId, string? faceId, string? name, CancellationToken ct = default)
    {
        if (Id(faceId) is not { } face || await PeopleService.PhotoOfFaceAsync(db, userId, face, ct) is not { } photo)
        {
            return LibraryChange<IReadOnlyList<ApiPhotoFace>>.Fail(ChangeStatus.NotFound);
        }

        if (NameError(name) is { } error)
        {
            return LibraryChange<IReadOnlyList<ApiPhotoFace>>.Fail(ChangeStatus.Invalid, error, "name");
        }

        var outcome = await PeopleService.AssignAsync(db, userId, [face], name, ct);
        return outcome.NotAllowed ? LibraryChange<IReadOnlyList<ApiPhotoFace>>.Fail(ChangeStatus.NotFound)
            : !outcome.Ok ? LibraryChange<IReadOnlyList<ApiPhotoFace>>.Fail(ChangeStatus.Invalid, outcome.Error, "name")
            : LibraryChange<IReadOnlyList<ApiPhotoFace>>.Success(await FacesOfAsync(db, photo.MediaId, ct));
    }

    /// <summary>A name an app sends: null when it may be kept (an empty one too), else why not – longer than the web would keep it (it cuts it).</summary>
    private static string? NameError(string? name) =>
        string.Join(' ', (name ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries)).Length > PeopleService.NameMax
            ? Text.T("Api.Error.NameTooLong", PeopleService.NameMax)
            : null;

    private static async Task<IReadOnlyList<ApiPhotoFace>> FacesOfAsync(AppDbContext db, long mediaId, CancellationToken ct)
        => (await PeopleService.OnPhotoAsync(db, mediaId, ct)).Select(p => new ApiPhotoFace(IdText(p.FaceId), p.Id is { } person ? IdText(person) : null, p.Name,
            Math.Round(p.X, 5), Math.Round(p.Y, 5), Math.Round(p.Width, 5), Math.Round(p.Height, 5))).ToList();

    private static ApiPerson ToApi(PersonCard p) => new(IdText(p.Id), p.Name, p.Photos, p.CoverFaceId is { } cover ? IdText(cover) : null, p.Hidden);

    private static IReadOnlyList<ApiMediaRef> Refs(IEnumerable<(long StorageId, long Id)> photos) => photos.Select(p => new ApiMediaRef(IdText(p.StorageId), IdText(p.Id))).ToList();

    /// <summary>An id of an address (digits only, more than 0), else null.</summary>
    private static long? Id(string? text) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    private static string IdText(long id) => id.ToString(CultureInfo.InvariantCulture);
}
