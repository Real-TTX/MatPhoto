using System.Globalization;
using MatPhoto.Controls;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.AspNetCore.Mvc;

namespace MatPhoto.Pages.Import;

/// <summary>
/// The start of an import: on top what waits for the person (Wartet auf dich) – the folders of the import folders of the libraries (their web uploads and the
/// backups of their devices – sorted by themselves with one button, or year by year –; for an administrator also the folders nobody owns; Einsortieren starts
/// the import, a folder with an open review goes on with it)
/// and the other imports left in review –, then files of this device (chosen, a whole folder, or dropped; <c>import.js</c> sends them one by one into the import
/// folder of the library chosen and starts the analysis), or a folder of a storage, copied or moved. Either way the next page is the review.
/// </summary>
public sealed class IndexModel(AppDbContext db, LibrarySettings settings, StorageConnections connections, ImportWorker worker) : AppPageModel
{
    [BindProperty] public string SourceStorageId { get; set; } = string.Empty;

    [BindProperty] public string SourcePath { get; set; } = string.Empty;

    [BindProperty] public bool MoveFiles { get; set; }

    public List<Choice> Sources { get; private set; } = [];

    /// <summary>The storages a source may be moved out of (the person is Editor there).</summary>
    public string MovableSources { get; private set; } = string.Empty;

    /// <summary>What waits in the import folders for the person (Wartet auf dich); a folder with an open review goes on with it.</summary>
    public IReadOnlyList<WaitingFolder> Waiting { get; private set; } = [];

    /// <summary>The other imports the person is not done with (a folder of a storage, an upload into the data volume): Wartet auf dich too.</summary>
    public IReadOnlyList<OpenImport> Open { get; private set; } = [];

    public string Zone => Me.TimeZone;

    /// <summary>The libraries an upload may go into (offered when there are several), and the one chosen at first: the default of the installation.</summary>
    public List<Choice> Libraries { get; private set; } = [];

    public string UploadLibrary { get; private set; } = string.Empty;

    /// <summary>The files the picker offers: photos, videos and their XMP sidecars (they go beside their files).</summary>
    public string Accept => MediaFormats.AcceptList + ",.xmp";

    public long MaxUploadBytes => settings.Current.MaxUploadBytes;

    public async Task<IActionResult> OnGetAsync()
    {
        if ((await AlbumService.TargetsAsync(db, UserId, HttpContext.RequestAborted)).Count == 0)
        {
            return NotFound();
        }

        await LoadAsync();
        SourceStorageId = Sources.FirstOrDefault()?.Value ?? string.Empty;
        return Page();
    }

    public async Task<IActionResult> OnPostStorageAsync()
    {
        var outcome = await ImportService.CreateFromStorageAsync(db, UserId, long.TryParse(SourceStorageId, out var id) ? id : 0, SourcePath, MoveFiles, HttpContext.RequestAborted);
        if (outcome.Ok)
        {
            worker.Wake();
            return LocalRedirect($"/Import/Review/{outcome.Value:n}");
        }

        ModelState.AddModelError(nameof(SourcePath), outcome.Error!);
        await LoadAsync();
        return Page();
    }

    /// <summary>A folder of Wartet auf dich: its import starts (the files that wait there, moved within the library).</summary>
    public async Task<IActionResult> OnPostWaitingAsync(long storage, string? path)
    {
        var outcome = await ImportService.CreateFromStorageAsync(db, UserId, storage, path, move: true, HttpContext.RequestAborted);
        if (!outcome.Ok)
        {
            FlashError(outcome.Error ?? Text.T("Import.Error.Waiting"));
            return RedirectToPage();
        }

        worker.Wake();
        return LocalRedirect($"/Import/Review/{outcome.Value:n}");
    }

    /// <summary>A year of the backup of a device (null: all of it): its import starts, or its open review goes on.</summary>
    public async Task<IActionResult> OnPostDeviceAsync(long id, int? year)
    {
        var sorted = await BackupService.SortAsync(db, UserId, id, year, HttpContext.RequestAborted);
        if (!sorted.Ok)
        {
            FlashError(sorted.Message ?? Text.T("Import.Error.Waiting"));
            return RedirectToPage();
        }

        worker.Wake();
        return LocalRedirect($"/Import/Review/{sorted.Value!.Token:n}");
    }

    /// <summary>The one button that does it all: the backup of a device is sorted by itself, what waits first.</summary>
    public async Task<IActionResult> OnPostAutoAsync(long id)
    {
        if (!await BackupService.SetAutoSortAsync(db, UserId, id, on: true, HttpContext.RequestAborted))
        {
            return NotFound();
        }

        var name = (await BackupService.ViewAsync(db, UserId, id, HttpContext.RequestAborted))?.Name ?? string.Empty;
        Flash(Text.T("Import.WaitingFor.AutoStarted", name));
        return RedirectToPage();
    }

    private async Task LoadAsync()
    {
        var ct = HttpContext.RequestAborted;
        var choices = await ImportService.SourcesAsync(db, UserId, ct);
        Sources = choices.Sources.Select(s => new Choice(s.Storage.Id.ToString(CultureInfo.InvariantCulture), s.Storage.Name, StorageAdmin.KindName(s.Storage.Kind))).ToList();
        MovableSources = string.Join(",", choices.Sources.Where(s => s.CanMove).Select(s => s.Storage.Id.ToString(CultureInfo.InvariantCulture)));
        Libraries = choices.Targets.Select(t => new Choice(t.Id.ToString(CultureInfo.InvariantCulture), t.Name)).ToList();
        var fixedId = (await InstanceSettingsAsync()).ImportStorageId?.ToString(CultureInfo.InvariantCulture);
        UploadLibrary = Libraries.FirstOrDefault(l => l.Value == fixedId)?.Value ?? Libraries.FirstOrDefault()?.Value ?? string.Empty;
        Waiting = await ImportFolders.WaitingAsync(db, connections, UserId, ct);
        var listed = Waiting.SelectMany(w => (w.Periods ?? []).Select(p => p.Review).Append(w.Review)).OfType<Guid>().ToHashSet();
        Open = (await ImportService.OpenAsync(db, UserId, ct)).Where(o => !listed.Contains(o.Token)).ToList();
    }

    private Task<SystemSetting> InstanceSettingsAsync() => Services.SettingsStore.LoadAsync(db, HttpContext.RequestAborted);
}
