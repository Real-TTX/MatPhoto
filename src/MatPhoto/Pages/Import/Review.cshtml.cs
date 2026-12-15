using System.Globalization;
using MatPhoto.Controls;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.AspNetCore.Mvc;

namespace MatPhoto.Pages.Import;

/// <summary>
/// One import: while it is analysed or imported a progress (the page asks every two seconds), then the review – the suggested albums with their names (to change), whether
/// each is imported and into which album, the target storage and folder, the duplicates that stay out – and at the end what came of it.
/// </summary>
public sealed class ReviewModel(AppDbContext db, ImportWorker worker, LibrarySettings settings, IConfiguration configuration) : AppPageModel
{
    [BindProperty] public string TargetStorageId { get; set; } = string.Empty;

    [BindProperty] public string TargetFolder { get; set; } = string.Empty;

    [BindProperty] public List<GroupInput> Groups { get; set; } = [];

    /// <summary>The fates of single files (import.js): JSON <c>{ "12": "reject" }</c> – <c>import</c>, <c>reject</c>, <c>discard</c>, <c>keep</c> (taken out of
    /// "Aufräumen?"), empty (as its group).</summary>
    [BindProperty] public string ItemFates { get; set; } = string.Empty;

    /// <summary>A button of "Aufräumen?": every file there <c>discard</c>, <c>reject</c> or <c>keep</c>.</summary>
    [BindProperty] public string CleanupAll { get; set; } = string.Empty;

    public ImportView Import { get; private set; } = null!;

    public List<Choice> Targets { get; private set; } = [];

    public IReadOnlyList<AlbumChoice> Albums { get; private set; } = [];

    public string DateFormat => settings.Current.AlbumDateFormat;

    public sealed class GroupInput
    {
        public long Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public bool Include { get; set; }

        /// <summary><c>import</c>, <c>reject</c>, <c>discard</c> or <c>off</c> (switched off); empty: as <see cref="Include"/> says.</summary>
        public string Fate { get; set; } = string.Empty;

        public string Album { get; set; } = string.Empty;
    }

    /// <summary>The choices of what becomes of a group.</summary>
    public static List<Choice> FateOptions() =>
        [new("import", Text.T("Import.Fate.import")), new("reject", Text.T("Import.Fate.reject")), new("discard", Text.T("Import.Fate.discard")), new("off", Text.T("Import.Fate.off"))];

    /// <summary>The choice of a group as the page shows it.</summary>
    public static string FateValue(ImportGroupView group) => !group.Include ? "off" : FateName(group.Fate);

    public static string FateName(ImportFate fate) => fate switch { ImportFate.Reject => "reject", ImportFate.Discard => "discard", ImportFate.Skip => "skip", _ => "import" };

    /// <summary>The fates of the files as import.js starts with them (those of their own and those taken out of "Aufräumen?").</summary>
    public string ItemFatesJson() => System.Text.Json.JsonSerializer.Serialize(Import.Groups.SelectMany(g => g.Items)
        .Where(i => i.Fate is not null || i.RuleDismissed)
        .ToDictionary(i => i.Id.ToString(CultureInfo.InvariantCulture), i => i.RuleDismissed && i.Fate is null or ImportFate.Import ? "keep" : FateName(i.Fate!.Value)));

    public async Task<IActionResult> OnGetAsync(Guid token)
    {
        if (!await LoadAsync(token))
        {
            return NotFound();
        }

        TargetStorageId = Import.TargetStorageId?.ToString(CultureInfo.InvariantCulture) ?? Targets.FirstOrDefault()?.Value ?? string.Empty;
        TargetFolder = Import.TargetFolder;
        return Page();
    }

    public Task<IActionResult> OnPostAsync(Guid token) => DecideAsync(token, start: true);

    public Task<IActionResult> OnPostSaveAsync(Guid token) => DecideAsync(token, start: false);

    public async Task<IActionResult> OnPostCancelAsync(Guid token)
    {
        if (!await ImportService.CancelAsync(db, UserId, token, configuration["DataDirectory"] ?? "/data", HttpContext.RequestAborted))
        {
            return NotFound();
        }

        Flash(Text.T("Import.Cancelled"));
        return LocalRedirect("/Import/History");
    }

    private async Task<IActionResult> DecideAsync(Guid token, bool start)
    {
        var items = new List<ImportItemDecision>();
        try
        {
            foreach (var (key, value) in System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(string.IsNullOrWhiteSpace(ItemFates) ? "{}" : ItemFates) ?? [])
            {
                if (long.TryParse(key, CultureInfo.InvariantCulture, out var id))
                {
                    items.Add(ItemDecision(id, value));
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // a broken field changes no file
        }

        // "Alle verwerfen / ablehnen / behalten" of "Aufräumen?": every file still there once the fates posted with it are saved (a file just kept is not)
        ImportCleanup? cleanup = CleanupAll switch { "discard" => ImportCleanup.Discard, "reject" => ImportCleanup.Reject, "keep" => ImportCleanup.Keep, _ => null };
        if (cleanup is not null)
        {
            start = false;
        }

        var decision = new ImportDecision(long.TryParse(TargetStorageId, out var target) ? target : null, TargetFolder,
            Groups.Select(g => new ImportGroupDecision(g.Id, g.Name, g.Fate is "" ? g.Include : g.Fate is not ("off" or "skip"), long.TryParse(g.Album, out var album) ? album : null,
                g.Fate switch { "reject" => ImportFate.Reject, "discard" => ImportFate.Discard, _ => ImportFate.Import })).ToList(), items, cleanup);
        var (found, errors) = await ImportService.DecideAsync(db, UserId, token, decision, start, HttpContext.RequestAborted);
        if (!found)
        {
            return NotFound();
        }

        if (errors.Count > 0)
        {
            errors.ForEach(e => ModelState.AddModelError(e.Field, e.Message));
            await LoadAsync(token);
            return Page();
        }

        if (start)
        {
            worker.Wake();
        }
        else
        {
            Flash(Text.T("Common.Saved"));
        }

        return LocalRedirect($"/Import/Review/{token:n}");
    }

    private static ImportItemDecision ItemDecision(long id, string? fate) => fate switch
    {
        "import" => new(id, ImportFate.Import),
        "reject" => new(id, ImportFate.Reject),
        "discard" => new(id, ImportFate.Discard),
        "skip" => new(id, ImportFate.Skip),
        "keep" => new(id, null, Dismissed: true),
        _ => new(id, null, Dismissed: false),
    };

    private async Task<bool> LoadAsync(Guid token)
    {
        var ct = HttpContext.RequestAborted;
        if (await ImportService.GetAsync(db, UserId, token, ct) is not { } view)
        {
            return false;
        }

        Import = view;
        Targets = (await AlbumService.TargetsAsync(db, UserId, ct)).Select(g => new Choice(g.Id.ToString(CultureInfo.InvariantCulture), g.Name, StorageAdmin.KindName(g.Kind))).ToList();
        if (view.State == ImportState.Review)
        {
            Albums = await ImportService.AlbumChoicesAsync(db, UserId, view, ct);
        }

        return true;
    }

    /// <summary>
    /// The choices of the album of a group: a new folder, or an album that exists (those of dates near the import; where two share a name, where each lies).
    /// </summary>
    public List<Choice> AlbumOptions()
    {
        var labels = ImportService.AlbumLabels(Albums);
        var list = new List<Choice> { new(string.Empty, Text.T("Import.NewAlbum")) };
        list.AddRange(Albums.Select(a => new Choice(a.Id.ToString(CultureInfo.InvariantCulture), labels[a.Id])));
        return list;
    }
}
