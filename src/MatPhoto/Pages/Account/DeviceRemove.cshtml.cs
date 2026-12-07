using MatPhoto.Controls;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.AspNetCore.Mvc;

namespace MatPhoto.Pages.Account;

/// <summary>
/// Removing a device asks what becomes of its folder: sort it first (the import of its waiting files starts, its review follows), keep it (it stays the
/// person's, under Import → Wartet auf dich) or put it into the trash of the storage. The device is disconnected either way.
/// </summary>
public sealed class DeviceRemoveModel(AppDbContext db, StorageConnections connections, ImportWorker worker) : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long Id { get; set; }

    [BindProperty] public string Folder { get; set; } = nameof(DeviceFolderChoice.Keep);

    public DeviceView Device { get; private set; } = null!;

    public List<Choice> Choices { get; } =
    [
        new(nameof(DeviceFolderChoice.Sort), Text.T("Devices.Folder.Sort"), Text.T("Devices.Folder.SortHint")),
        new(nameof(DeviceFolderChoice.Keep), Text.T("Devices.Folder.Keep"), Text.T("Devices.Folder.KeepHint")),
        new(nameof(DeviceFolderChoice.Trash), Text.T("Devices.Folder.Trash"), Text.T("Devices.Folder.TrashHint")),
    ];

    public async Task<IActionResult> OnGetAsync()
    {
        if (await BackupService.ViewAsync(db, UserId, Id, HttpContext.RequestAborted) is not { } device)
        {
            return NotFound();
        }

        Device = device;
        Folder = device.Waiting > 0 ? nameof(DeviceFolderChoice.Sort) : nameof(DeviceFolderChoice.Keep);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (await BackupService.ViewAsync(db, UserId, Id, HttpContext.RequestAborted) is not { } device)
        {
            return NotFound();
        }

        var choice = Enum.TryParse<DeviceFolderChoice>(Folder, out var c) ? c : DeviceFolderChoice.Keep;
        var removed = await BackupService.RemoveAsync(db, connections, UserId, Id, choice, HttpContext.RequestAborted);
        if (removed.NotAllowed)
        {
            return NotFound();
        }

        if (!removed.Ok)
        {
            ModelState.AddModelError(nameof(Folder), removed.Error!);
            Device = device;
            return Page();
        }

        Flash(Text.T("Devices.Removed", device.Name));
        if (removed.Value is { } token)
        {
            worker.Wake();
            return LocalRedirect($"/Import/Review/{token:n}");
        }

        return LocalRedirect("/Account/Devices");
    }
}
