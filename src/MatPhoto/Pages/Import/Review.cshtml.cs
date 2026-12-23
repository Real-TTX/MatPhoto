using System.Globalization;
using MatPhoto.Controls;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.AspNetCore.Mvc;

namespace MatPhoto.Pages.Import;

/// <summary>
/// One import: while it is analysed or imported a progress (the page asks every two seconds), then the review – the target, the suggested albums (name, album,
/// action, the files with their own actions; files move into another album or a new one, albums merge), *Aussortieren*, the files already in the library – and
/// at the end what came of it. Moving and merging save the form first, then change the groups (<see cref="ImportService.MoveItemsAsync"/>,
/// <see cref="ImportService.MergeGroupsAsync"/>).
/// </summary>
public sealed class ReviewModel(AppDbContext db, ImportWorker worker, LibrarySettings settings, IConfiguration configuration) : AppPageModel
{
    /// <summary>How many days before or after its photos an album is offered to a group (the business layer offers the albums near any group).</summary>
    private const int NearDays = 7;

    /// <summary>The choice "Neues Album" of a group (any value that is no album id means a new album).</summary>
    public const string NewAlbum = "new";

    /// <summary>The last choice of the album of a group: any other one, searched for in the picker (import-review.js); never saved.</summary>
    public const string OtherAlbum = "other";

    [BindProperty] public string TargetStorageId { get; set; } = string.Empty;

    [BindProperty] public string TargetFolder { get; set; } = string.Empty;

    /// <summary>New albums go into a folder per year.</summary>
    [BindProperty] public bool YearFolders { get; set; }

    [BindProperty] public List<GroupInput> Groups { get; set; } = [];

    /// <summary>
    /// The albums in one value (import-review.js: a JSON list of <see cref="GroupInput"/>, instead of the fields <c>Groups[n]</c>): a form of more than 1,024
    /// fields is refused, and a review may have hundreds of albums.
    /// </summary>
    [BindProperty] public string GroupsJson { get; set; } = string.Empty;

    /// <summary>The review the person decided about (<see cref="ImportView.Version"/>): one changed elsewhere since is shown anew, nothing of the form is saved.</summary>
    [BindProperty] public string Version { get; set; } = string.Empty;

    /// <summary>
    /// The fates of single files (import-review.js): JSON <c>{ "12": "reject" }</c> – <c>import</c> (a file a rule names leaves *Aussortieren*), <c>reject</c>
    /// (of a file whose rule rejects it: the rule's), <c>reject-own</c> (the person's reject of a file whose rule rejects it: it leaves *Aussortieren*, and an
    /// album skipped does not hold it back), <c>discard</c>, <c>skip</c>, <c>keep</c> (as its album, taken out of *Aussortieren*), empty (as its album).
    /// </summary>
    [BindProperty] public string ItemFates { get; set; } = string.Empty;

    /// <summary>A button of *Aussortieren*: every file there <c>discard</c>, <c>reject</c> or <c>keep</c>.</summary>
    [BindProperty] public string CleanupAll { get; set; } = string.Empty;

    /// <summary>The files to move (import-review.js: the selection, or the file of the viewer), their ids with commas.</summary>
    [BindProperty] public string MoveItems { get; set; } = string.Empty;

    /// <summary>Where they go: the id of a group, or <c>new</c> (a new album of them).</summary>
    [BindProperty] public string MoveTo { get; set; } = string.Empty;

    /// <summary>A merge: <c>group:into</c> (every file of the first group into the second).</summary>
    [BindProperty] public string Merge { get; set; } = string.Empty;

    public ImportView Import { get; private set; } = null!;

    public List<Choice> Targets { get; private set; } = [];

    public IReadOnlyList<AlbumChoice> Albums { get; private set; } = [];

    private IReadOnlyDictionary<long, string> labels = new Dictionary<long, string>();

    public string DateFormat => settings.Current.AlbumDateFormat;

    public sealed class GroupInput
    {
        public long Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public bool Include { get; set; }

        /// <summary><c>import</c>, <c>reject</c>, <c>discard</c> or <c>skip</c> (switched off); empty: as <see cref="Include"/> says.</summary>
        public string Fate { get; set; } = string.Empty;

        public string Album { get; set; } = string.Empty;
    }

    /// <summary>The actions of a group; Überspringen is "Nicht importieren" where a file not imported is gone (an upload into the data volume).</summary>
    public static List<Choice> FateOptions(bool canSkip) =>
    [
        new("import", Text.T("Import.Fate.import")), new("reject", Text.T("Import.Fate.reject")), new("discard", Text.T("Import.Fate.discard")),
        new("skip", Text.T(canSkip ? "Import.Fate.skip" : "Import.Fate.NotImport")),
    ];

    /// <summary>The action of a group as the page shows it.</summary>
    public static string FateValue(ImportGroupView group) => !group.Include ? "skip" : FateName(group.Fate);

    public static string FateName(ImportFate fate) => fate switch { ImportFate.Reject => "reject", ImportFate.Discard => "discard", ImportFate.Skip => "skip", _ => "import" };

    /// <summary>The kinds of albums, each a heading of the review, in the order shown: the trips and the big days first, they are what somebody looks at.</summary>
    private static readonly string[] Kinds = ["Trips", "Days", "Albums", "Everyday", "Screenshots", "Undated"];

    private static string KindOf(string reason) => reason switch
    {
        "trip" => "Trips", "day" => "Days", "month" => "Everyday", "screenshots" => "Screenshots", "nodate" => "Undated", _ => "Albums",
    };

    /// <summary>The albums of the review by their kind (<c>Import.Kind.*</c>).</summary>
    public List<(string Kind, List<ImportGroupView> Groups)> Sections()
    {
        var kinds = Import.Groups.ToLookup(g => KindOf(g.Reason));
        return Kinds.Where(k => kinds[k].Any()).Select(k => (k, kinds[k].ToList())).ToList();
    }

    /// <summary>
    /// The files of the review for import-review.js, which makes their tiles: per album (and those already in the library) <c>[id, name, when, place, flags,
    /// rule]</c> – <c>place</c> and <c>rule</c> are numbers of the lists <c>places</c> ("iPhone 15 · München") and <c>rules</c> (reason, action), <c>flags</c> 1
    /// = a video, 2 = it has a picture, 4 = a Live Photo –, and per reason of *Aussortieren* the ids of its files. A Live Photo is its photo.
    /// </summary>
    public string FilesJson()
    {
        var culture = CultureInfo.CurrentUICulture;
        var places = new Dictionary<string, int>();
        var rules = new Dictionary<(string Reason, string Action), int>();
        int Number<T>(Dictionary<T, int> known, T value)
            where T : notnull => known.TryGetValue(value, out var number) ? number : known[value] = known.Count;
        object?[] Row(ImportItemView i, bool ruled)
        {
            var (city, country) = GeoPlaces.Shown(i.City, i.Country); // the place in the UI language ("München")
            var place = Number(places, string.Join(" · ", new[] { i.CameraModel, city ?? country }.Where(s => !string.IsNullOrEmpty(s))));
            var flags = (i.Type == MediaType.Video ? 1 : 0) | (i.HasThumb ? 2 : 0) | (i.LiveVideoId is null ? 0 : 4);
            return ruled && i is { Rule: { } reason, RuleDismissed: false }
                ? [i.Id, i.FileName, i.TakenDate?.ToString("g", culture), place, flags, Number(rules, (reason, InboxRules.ActionName(i.RuleAction ?? InboxRuleAction.Suggest)))]
                : [i.Id, i.FileName, i.TakenDate?.ToString("g", culture), place, flags];
        }

        var groups = Import.Groups.ToDictionary(g => g.Id.ToString(CultureInfo.InvariantCulture), g => Listed(g.Items).Select(i => Row(i, true)).ToList());
        var duplicates = Listed(Import.Duplicates).Select(i => Row(i, false)).ToList();
        var copies = Cleanup().Select(r => r.Files.Select(i => i.Id)).ToList();
        return System.Text.Json.JsonSerializer.Serialize(new { places = places.Keys, rules = rules.Keys.Select(r => new[] { r.Reason, r.Action }), groups, copies, duplicates });
    }

    /// <summary>The files as the page shows them: a Live Photo is one, its photo.</summary>
    public static IEnumerable<ImportItemView> Listed(IEnumerable<ImportItemView> items) => items.Where(i => i.LivePhotoId is null);

    /// <summary>The files of *Aussortieren* by the rule that names them.</summary>
    public List<(string Reason, InboxRuleAction Action, List<ImportItemView> Files)> Cleanup()
        => Listed(Import.Cleanup ?? []).GroupBy(i => (Rule: i.Rule ?? string.Empty, Action: i.RuleAction ?? InboxRuleAction.Suggest)).Select(g => (g.Key.Rule, g.Key.Action, g.ToList())).ToList();

    /// <summary>The files a done import could not import, by the reason.</summary>
    public List<(string Reason, List<string> Names)> Failures()
        => Listed(ImportService.FailuresOf(Import)).GroupBy(i => i.Error ?? string.Empty).Select(g => (g.Key, g.Select(i => i.FileName).ToList())).ToList();

    /// <summary>The files of a done import with this outcome, a Live Photo as one (as its albums count them).</summary>
    public int Count(ImportItemState state) => Listed(Import.Groups.SelectMany(g => g.Items)).Count(i => i.State == state);

    /// <summary>The towns of the files that went into an album of a done import.</summary>
    public string? PlacesOf(ImportAlbumView album)
        => AlbumText.Places((imported ??= Import.Groups.SelectMany(g => g.Items).Where(i => i is { State: ImportItemState.Imported, TargetPath: not null })
            .ToLookup(i => (i.TargetStorageId ?? Import.TargetStorageId, AlbumNames.ParentOf(i.TargetPath!))))[(album.StorageId, album.Path)].Select(i => (i.City, i.Country)));

    private ILookup<(long?, string), ImportItemView>? imported;

    /// <summary>The fate a file has of its own as import-review.js keeps it (<c>keep</c>: taken out of *Aussortieren*, as its album), empty: as its album.</summary>
    public static string OwnFate(ImportItemView item) => item.Fate is { } own ? FateName(own) : item.RuleDismissed ? "keep" : string.Empty;

    /// <summary>The fates of the files as import-review.js starts with them (those of their own and those taken out of *Aussortieren*); after a refusal those posted.</summary>
    public string ItemFatesJson() => System.Text.Json.JsonSerializer.Serialize(postedFates ?? Import.Groups.SelectMany(g => Listed(g.Items))
        .Where(i => i.Fate is not null || i.RuleDismissed)
        .ToDictionary(i => i.Id.ToString(CultureInfo.InvariantCulture), OwnFate));

    /// <summary>
    /// What the card of a group shows – its name, album, action and heading: after a refusal (nothing was saved) what the person posted, so no change is lost,
    /// else what is stored.
    /// </summary>
    public (string Name, string Album, string Action, string Title) Shown(ImportGroupView group)
    {
        posted ??= Groups.GroupBy(p => p.Id).ToDictionary(p => p.Key, p => p.First());
        return Shown(group, posted.GetValueOrDefault(group.Id));
    }

    private Dictionary<long, GroupInput>? posted;

    private (string Name, string Album, string Action, string Title) Shown(ImportGroupView group, GroupInput? posted)
    {
        var album = posted is null ? group.ExistingAlbumId?.ToString(CultureInfo.InvariantCulture) ?? NewAlbum
            : long.TryParse(posted.Album, CultureInfo.InvariantCulture, out var chosen) && labels.ContainsKey(chosen) ? posted.Album : NewAlbum;
        var name = posted?.Name ?? group.Name;
        var action = posted is { Fate: "import" or "reject" or "discard" or "skip" } ? posted.Fate : FateValue(group);
        var title = long.TryParse(album, CultureInfo.InvariantCulture, out var id) && labels.TryGetValue(id, out var label) ? label : name;
        return (name, album, action, title);
    }

    private Dictionary<string, string>? postedFates;

    public async Task<IActionResult> OnGetAsync(Guid token)
    {
        if (!await LoadAsync(token))
        {
            return NotFound();
        }

        TargetStorageId = Import.TargetStorageId?.ToString(CultureInfo.InvariantCulture) ?? Targets.FirstOrDefault()?.Value ?? string.Empty;
        TargetFolder = Import.TargetFolder;
        YearFolders = Import.YearFolders;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(Guid token) => await DecideAsync(token, start: true) ?? Back(token);

    public async Task<IActionResult> OnPostSaveAsync(Guid token)
    {
        if (await DecideAsync(token, start: false) is { } refused)
        {
            return refused;
        }

        Flash(Text.T("Common.Saved"));
        return Back(token);
    }

    /// <summary>Files into another album of the review or a new one: the form is saved first, then the files move.</summary>
    public async Task<IActionResult> OnPostMoveAsync(Guid token)
    {
        if (await DecideAsync(token, start: false) is { } refused)
        {
            return refused;
        }

        var ids = MoveItems.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => long.TryParse(s, CultureInfo.InvariantCulture, out var id) ? id : 0).Where(id => id > 0).ToList();
        long? group = MoveTo == "new" ? null : long.TryParse(MoveTo, CultureInfo.InvariantCulture, out var to) ? to : -1;
        return await ChangedAsync(token, await ImportService.MoveItemsAsync(db, UserId, token, ids, group, null, HttpContext.RequestAborted));
    }

    /// <summary>An album of the review into another one: the form is saved first, then the albums merge.</summary>
    public async Task<IActionResult> OnPostMergeAsync(Guid token)
    {
        if (await DecideAsync(token, start: false) is { } refused)
        {
            return refused;
        }

        var parts = Merge.Split(':');
        var from = parts.Length == 2 && long.TryParse(parts[0], CultureInfo.InvariantCulture, out var f) ? f : 0;
        var into = parts.Length == 2 && long.TryParse(parts[1], CultureInfo.InvariantCulture, out var i) ? i : 0;
        return await ChangedAsync(token, await ImportService.MergeGroupsAsync(db, UserId, token, from, into, HttpContext.RequestAborted));
    }

    /// <summary>An upload not finished (its page was closed): what came is analysed now; the page then shows the analysis, or how the import stands.</summary>
    public async Task<IActionResult> OnPostAnalyzeAsync(Guid token)
    {
        if (await ImportService.StartAnalysisAsync(db, UserId, token, HttpContext.RequestAborted))
        {
            worker.Wake();
        }
        else if (await ImportService.GetAsync(db, UserId, token, HttpContext.RequestAborted) is null)
        {
            return NotFound();
        }

        return Back(token);
    }

    public async Task<IActionResult> OnPostCancelAsync(Guid token)
    {
        if (await ImportService.CancelAsync(db, UserId, token, configuration["DataDirectory"] ?? "/data", HttpContext.RequestAborted))
        {
            Flash(Text.T("Import.Cancelled"));
            return LocalRedirect("/Import/History");
        }

        // not there for the person – or it runs (or is done) and cannot be stopped any more: the page says how it stands
        if (await ImportService.GetAsync(db, UserId, token, HttpContext.RequestAborted) is not { } view)
        {
            return NotFound();
        }

        if (view.State == ImportState.Importing)
        {
            FlashError(Text.T("Import.Error.Running"));
        }

        return Back(token);
    }

    private LocalRedirectResult Back(Guid token, long? group = null) => LocalRedirect($"/Import/Review/{token:n}{(group is { } id ? "#group-" + id.ToString(CultureInfo.InvariantCulture) : string.Empty)}");

    /// <summary>After a move or a merge: back to the album the files are in now, or the reason on the page.</summary>
    private async Task<IActionResult> ChangedAsync(Guid token, LibraryChange<long> change)
    {
        switch (change.Status)
        {
            case ChangeStatus.Ok:
                return Back(token, change.Value);
            case ChangeStatus.NotFound:
                return NotFound();
            case ChangeStatus.Conflict:
                FlashError(change.Message ?? Text.T("Import.Error.NotReview"));
                return Back(token);
            default:
                ModelState.AddModelError(string.Empty, change.Message ?? Text.T("Common.CheckForm"));
                await LoadAsync(token);
                return Page();
        }
    }

    /// <summary>Saves what the form says (and starts the import with <paramref name="start"/>); null when it was taken, else the page to answer.</summary>
    private async Task<IActionResult?> DecideAsync(Guid token, bool start)
    {
        if (GroupsJson.Length > 0)
        {
            try
            {
                Groups = System.Text.Json.JsonSerializer.Deserialize<List<GroupInput>>(GroupsJson, System.Text.Json.JsonSerializerOptions.Web) ?? [];
            }
            catch (System.Text.Json.JsonException)
            {
                return BadRequest(); // no form of this page
            }
        }

        var items = new List<ImportItemDecision>();
        try
        {
            postedFates = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(string.IsNullOrWhiteSpace(ItemFates) ? "{}" : ItemFates) ?? [];
            foreach (var (key, value) in postedFates)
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
            postedFates = null;
        }

        // a button of *Aussortieren*: every file still there once the fates posted with it are saved (a file the person just decided about is not)
        ImportCleanup? cleanup = CleanupAll switch { "discard" => ImportCleanup.Discard, "reject" => ImportCleanup.Reject, "keep" => ImportCleanup.Keep, _ => null };
        if (cleanup is not null)
        {
            start = false;
        }

        var decision = new ImportDecision(long.TryParse(TargetStorageId, out var target) ? target : null, TargetFolder,
            Groups.Select(g => new ImportGroupDecision(g.Id, g.Name, g.Fate is "" ? g.Include : g.Fate is not ("off" or "skip"), long.TryParse(g.Album, out var album) ? album : null,
                g.Fate switch { "reject" => ImportFate.Reject, "discard" => ImportFate.Discard, _ => ImportFate.Import })).ToList(), items, cleanup, YearFolders,
            Version.Length == 0 ? null : Version);
        var (found, errors) = await ImportService.DecideAsync(db, UserId, token, decision, start, HttpContext.RequestAborted);
        if (!found)
        {
            // not the person's, or not in review any more (started or cancelled meanwhile): the page shows how it stands
            if (await ImportService.GetAsync(db, UserId, token, HttpContext.RequestAborted) is null)
            {
                return NotFound();
            }

            FlashError(Text.T("Import.Error.NotReview"));
            return Back(token);
        }

        if (errors.Find(e => e.Field == nameof(Version)) is { } changed)
        {
            FlashError(changed.Message);
            return Back(token);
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

        return null;
    }

    /// <summary>
    /// What a value of <see cref="ItemFates"/> decides: Importieren takes a file a rule names out of *Aussortieren* (as the apps do: in an album skipped it is
    /// imported all the same), and so does the person's reject of a file whose rule rejects it (<c>reject-own</c>: the reject is theirs, an album skipped does
    /// not hold it back); a <c>reject</c> or <c>discard</c> sent as it was leaves the file as it is.
    /// </summary>
    private static ImportItemDecision ItemDecision(long id, string? fate) => fate switch
    {
        "import" => new(id, ImportFate.Import, Dismissed: true),
        "reject-own" => new(id, ImportFate.Reject, Dismissed: true),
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
            var posted = Groups.Select(g => long.TryParse(g.Album, CultureInfo.InvariantCulture, out var id) ? id : 0).Where(id => id > 0).Distinct().ToList();
            Albums = await ImportService.AlbumChoicesAsync(db, UserId, view, posted, ct);
            labels = ImportService.AlbumLabels(Albums);
        }

        return true;
    }

    /// <summary>
    /// The choices of the album of a group: a new album, or an album that exists within a week of its photos (all of them for a group without a date) and the
    /// one it is in now (or was chosen in the form); where two share a name, where each lies; at the end the way to every other one.
    /// </summary>
    public List<Choice> AlbumOptions(ImportGroupView group)
    {
        var list = new List<Choice> { new(NewAlbum, Text.T("Import.NewAlbum")) };
        var shown = long.TryParse(Shown(group).Album, CultureInfo.InvariantCulture, out var chosen) ? chosen : 0;
        var from = group.StartDate?.Date.AddDays(-NearDays);
        var to = (group.EndDate ?? group.StartDate)?.Date.AddDays(NearDays + 1);
        list.AddRange(Albums.Where(a => a.Id == group.ExistingAlbumId || a.Id == shown || from is null
                || (a.StartDate is { } start && start >= from && start < to))
            .Select(a => new Choice(a.Id.ToString(CultureInfo.InvariantCulture), labels[a.Id])));
        list.Add(new(OtherAlbum, Text.T("Import.OtherAlbum")));
        return list;
    }
}
