using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.AspNetCore.Mvc;

namespace MatPhoto.Pages.Admin.Storages;

/// <summary>
/// The tab "Import" of a library: its import folder (<c>Imports</c> by default; another name moves the folder with everything in it, empty switches it off). Only
/// a library that is not read-only has one.
/// </summary>
public sealed class ImportModel(AppDbContext db, StorageConnections connections) : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long Id { get; set; }

    [BindProperty] public string ImportPath { get; set; } = string.Empty;

    public ImportFolderSetting Info { get; private set; } = null!;

    public async Task<IActionResult> OnGetAsync()
    {
        if (await ImportFolders.SettingAsync(db, UserId, Id, HttpContext.RequestAborted) is not { } info)
        {
            return NotFound();
        }

        Info = info;
        ImportPath = info.Path ?? string.Empty;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var saved = await ImportFolders.SetPathAsync(db, connections, UserId, Id, ImportPath, HttpContext.RequestAborted);
        if (saved.NotAllowed)
        {
            return NotFound();
        }

        if (!saved.Ok)
        {
            ModelState.AddModelError(nameof(ImportPath), saved.Error!);
            Info = (await ImportFolders.SettingAsync(db, UserId, Id, HttpContext.RequestAborted))!;
            return Page();
        }

        Flash(saved.Value is { } path ? Text.T("Storages.Import.Saved", path) : Text.T("Storages.Import.SavedOff"));
        return LocalRedirect($"/Admin/Storages/Import?id={Id}");
    }
}
