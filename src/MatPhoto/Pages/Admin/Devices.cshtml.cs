using MatPhoto.Data;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.AspNetCore.Mvc;

namespace MatPhoto.Pages.Admin;

/// <summary>
/// Every device of every person (Administration → Geräte): whose it is, its library and folder, its files backed up and waiting with the space they take, its
/// last backup; and the folders of the import folders that belong to nobody (somebody put them there by hand), with their files – administrators import them
/// from the page Import. What the files show stays the person's: no photo is shown here.
/// </summary>
public sealed class DevicesModel(AppDbContext db, StorageConnections connections) : AppPageModel
{
    public IReadOnlyList<DeviceView> Devices { get; private set; } = [];

    public IReadOnlyList<WaitingFolder> Unowned { get; private set; } = [];

    public string Zone => Me.TimeZone;

    public async Task<IActionResult> OnGetAsync()
    {
        var devices = await BackupService.AllAsync(db, UserId, HttpContext.RequestAborted);
        var unowned = await ImportFolders.UnownedAsync(db, connections, UserId, HttpContext.RequestAborted);
        if (devices is null || unowned is null)
        {
            return NotFound();
        }

        (Devices, Unowned) = (devices, unowned);
        return Page();
    }
}
