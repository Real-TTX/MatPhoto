using System.Globalization;
using MatPhoto.Controls;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.AspNetCore.Mvc;

namespace MatPhoto.Pages.Albums;

/// <summary>
/// Create or change an album. The album is a folder: its name is the date and the title (<c>2023.11.09 Hochzeit Julius</c>), a new album makes the folder in the
/// chosen storage and folder, a new name and another folder it lies in ("Liegt in": a folder or an album of the same storage) move the folder in one step. The
/// folder field suggests the folders of the storage (a datalist; free text stays possible). Delete moves the folder into the trash folder of the storage.
/// </summary>
public sealed class EditModel(AppDbContext db, StorageConnections connections, LibrarySettings settings) : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long? Id { get; set; }

    [BindProperty] public string StorageId { get; set; } = string.Empty;

    [BindProperty] public string ParentFolder { get; set; } = string.Empty;

    /// <summary>
    /// "Liegt in" as the page showed it (a hidden field): the album moves only when the field differs from it (<see cref="ParentToSave"/>), and not when the album
    /// lies elsewhere now (an album it lies in moved since the page was made: <see cref="AlbumInput.ParentShown"/>).
    /// </summary>
    [BindProperty] public string ParentFolderShown { get; set; } = string.Empty;

    /// <summary>
    /// Whether the folder field holds one of the folders the page offered (album-folders.js sets it when the form is sent): such a folder was there when the page
    /// was made, and gone now it is not made again (<see cref="AlbumInput.ParentOffered"/>).
    /// </summary>
    [BindProperty] public bool ParentFolderOffered { get; set; }

    [BindProperty] public string Date { get; set; } = string.Empty;

    [BindProperty] public string Title { get; set; } = string.Empty;

    [BindProperty] public string Description { get; set; } = string.Empty;

    public bool IsNew => Id is null;

    public string Heading { get; private set; } = string.Empty;

    public string FolderName { get; private set; } = string.Empty;

    public string Where { get; private set; } = string.Empty;

    public bool IsRoot { get; private set; }

    public List<Choice> Storages { get; private set; } = [];

    /// <summary>
    /// The suggestions of the folder field, per storage (the id of the datalist is <c>album-folders-&lt;storage&gt;</c>; it names the storage for the hint
    /// "lies in", which follows the storage chosen and the folder typed: album-folders.js).
    /// </summary>
    public List<(string StorageId, string StorageName, IReadOnlyList<string> Folders)> FolderLists { get; private set; } = [];

    /// <summary>The name of the folder after the save: its own while the date and the title are as they are (<see cref="AlbumNames.NameFor"/>).</summary>
    public string Example => _album is { Path.Length: > 0 } a
        ? AlbumNames.NameFor(AlbumNames.FolderName(a.Path), a.AlbumDate, a.Title, Dates.ParseIso(Date), Title, settings.Current.AlbumDateFormat)
        : AlbumNames.Compose(Dates.ParseIso(Date), Title, settings.Current.AlbumDateFormat);

    /// <summary>The pattern of the date of a folder name (album-folders.js makes the name of the hint from the date and the title as they are typed).</summary>
    public string DateFormat => settings.Current.AlbumDateFormat;

    /// <summary>
    /// The album as it is, for the hint: the name of its folder and the date and title it keeps while they stay as they are (<see cref="AlbumNames.NameFor"/>);
    /// null for a new album and the top of a storage.
    /// </summary>
    public (string Folder, string Date, string Title)? Own => _album is { Path.Length: > 0 } a
        ? (AlbumNames.FolderName(a.Path), a.AlbumDate is { } d ? Dates.Iso(d) : string.Empty, a.Title)
        : null;

    /// <summary>Where the folder lies (the storage and the folder of the field): "NAS / 2023".</summary>
    public string Destination
    {
        get
        {
            var storage = IsNew ? Storages.FirstOrDefault(s => s.Value == StorageId)?.Label ?? string.Empty : _album?.StorageName ?? string.Empty;
            var folder = AlbumService.CleanPath(ParentFolder) ?? (ParentFolder ?? string.Empty).Trim();
            return folder.Length == 0 ? storage : $"{storage} / {folder}";
        }
    }

    private AlbumDetail? _album;

    public async Task<IActionResult> OnGetAsync()
    {
        if (Id is { } id)
        {
            if (await AlbumService.GetAsync(db, UserId, id, HttpContext.RequestAborted) is not { CanEdit: true } album)
            {
                return NotFound();
            }

            Date = album.AlbumDate is { } d ? Dates.Iso(d) : string.Empty;
            Title = album.Title;
            Description = album.Description ?? string.Empty;
            ParentFolder = ParentFolderShown = AlbumNames.ParentOf(album.Path);
            await ShowAsync(album);
            return Page();
        }

        await LoadTargetsAsync();
        if (Storages.Count == 0)
        {
            return NotFound();
        }

        StorageId = Storages[0].Value;
        Date = Dates.Iso(Today);
        Heading = Text.T("Albums.New");
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var input = new AlbumInput(long.TryParse(StorageId, out var s) ? s : 0, ParentFolder, Dates.ParseIso(Date), Title, Description, null,
            ParentOffered: ParentFolderOffered);
        if (Id is { } id)
        {
            var current = await AlbumService.GetAsync(db, UserId, id, HttpContext.RequestAborted);
            var (found, errors) = await AlbumService.SaveAsync(db, connections, settings.Current, UserId, id,
                input with { ParentFolder = ParentToSave(current, ParentFolder, ParentFolderShown), ParentShown = ParentFolderShown, CoverId = current?.CoverId },
                HttpContext.RequestAborted);
            if (!found || current is null)
            {
                return NotFound();
            }

            if (errors.Count > 0)
            {
                // the page as it is now: an album moved since the page was made shows where it lies now, and the folder is chosen again from there
                var now = await AlbumService.GetAsync(db, UserId, id, HttpContext.RequestAborted) ?? current;
                if (!string.Equals(AlbumNames.ParentOf(now.Path), ParentFolderShown, StringComparison.Ordinal))
                {
                    ModelState.Remove(nameof(ParentFolder));
                    ParentFolder = ParentFolderShown = AlbumNames.ParentOf(now.Path);
                }

                errors.ForEach(e => ModelState.AddModelError(e.Field, e.Message));
                await ShowAsync(now);
                return Page();
            }

            var saved = current.Path.Length == 0
                ? current.Name
                : AlbumNames.NameFor(AlbumNames.FolderName(current.Path), current.AlbumDate, current.Title, input.Date, input.Title, settings.Current.AlbumDateFormat);
            Flash(Text.T("Common.SavedNamed", saved));
            return LocalRedirect($"/Albums/View/{id}");
        }

        var (created, createErrors) = await AlbumService.CreateAsync(db, connections, settings.Current, UserId, input, HttpContext.RequestAborted);
        if (created is { } newId)
        {
            Flash(Text.T("Albums.Created", AlbumNames.Compose(input.Date, input.Title, settings.Current.AlbumDateFormat)));
            return LocalRedirect($"/Albums/View/{newId}");
        }

        createErrors.ForEach(e => ModelState.AddModelError(e.Field, e.Message));
        await LoadTargetsAsync();
        Heading = Text.T("Albums.New");
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        var outcome = await AlbumService.DeleteAsync(db, connections, UserId, Id ?? 0, HttpContext.RequestAborted);
        if (outcome.NotAllowed)
        {
            return NotFound();
        }

        if (!outcome.Ok)
        {
            FlashError(outcome.Error!);
            return LocalRedirect($"/Albums/Edit?id={Id}");
        }

        Flash(Text.T("Albums.Trashed", outcome.Value!));
        return LocalRedirect("/Albums");
    }

    /// <summary>
    /// The folder a save puts the album into: the field "Liegt in" when the person changed it (empty: the top of the storage), else null – it stays where it lies,
    /// also when a form without the field is posted (a page opened before the field existed: both are empty) or it was moved meanwhile. The top of a storage has none.
    /// </summary>
    public static string? ParentToSave(AlbumDetail? album, string? field, string? shown)
        => album is { Path.Length: > 0 } && !string.Equals(field ?? string.Empty, shown ?? string.Empty, StringComparison.Ordinal) ? field ?? string.Empty : null;

    private async Task ShowAsync(AlbumDetail album)
    {
        Heading = album.Title.Length > 0 ? album.Title : album.Name;
        FolderName = album.Name;
        Where = album.StorageName + " / " + album.Path;
        IsRoot = album.Path.Length == 0;
        StorageId = album.StorageId.ToString(CultureInfo.InvariantCulture);
        _album = album;
        if (!IsRoot)
        {
            // never the album itself or what lies below it
            FolderLists = [(StorageId, album.StorageName, await AlbumService.FoldersAsync(db, UserId, album.StorageId, album.Path, HttpContext.RequestAborted))];
        }
    }

    private async Task LoadTargetsAsync()
    {
        var targets = await AlbumService.TargetsAsync(db, UserId, HttpContext.RequestAborted);
        Storages = targets.Select(g => new Choice(g.Id.ToString(CultureInfo.InvariantCulture), g.Name, Services.Storages.StorageAdmin.KindName(g.Kind))).ToList();
        FolderLists = [];
        foreach (var target in targets)
        {
            FolderLists.Add((target.Id.ToString(CultureInfo.InvariantCulture), target.Name, await AlbumService.FoldersAsync(db, UserId, target.Id, ct: HttpContext.RequestAborted)));
        }
    }
}
