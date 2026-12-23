using System.Text.Json;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services;
using MatPhoto.Services.Apps;
using MatPhoto.Services.Library;
using Microsoft.AspNetCore.Mvc;

namespace MatPhoto.Pages.Account;

/// <summary>
/// The devices of the person (replaces "Connected apps"): each phone that backs up with its connection, its library and folder, its last backup, what it backs up,
/// its files backed up and waiting – "Einsortieren" starts the import of what waits, "automatisch einsortieren" switches the automatic sorting, "Entfernen" asks
/// what becomes of its folder (its own page) –, and the apps that only work with the photos (ThixPhoto on a computer), disconnected at once.
/// </summary>
public sealed class DevicesModel(AppDbContext db, ImportWorker worker) : AppPageModel
{
    public IReadOnlyList<DeviceView> Devices { get; private set; } = [];

    /// <summary>The connections of the person by their id (the devices show theirs).</summary>
    public IReadOnlyDictionary<long, ConnectedApp> Connections { get; private set; } = new Dictionary<long, ConnectedApp>();

    /// <summary>The connected apps that are no device of a backup.</summary>
    public IReadOnlyList<ConnectedApp> Apps { get; private set; } = [];

    public string Zone => Me.TimeZone;

    public async Task OnGetAsync()
    {
        Devices = await BackupService.ListAsync(db, UserId, HttpContext.RequestAborted);
        var apps = await AppAccess.ListAsync(db, UserId, HttpContext.RequestAborted);
        Connections = apps.ToDictionary(a => a.Id);
        Apps = apps.Where(a => !Devices.Any(d => d.AppTokenId == a.Id)).ToList();
    }

    public async Task<IActionResult> OnPostSortAsync(long id)
    {
        var sorted = await BackupService.SortAsync(db, UserId, id, ct: HttpContext.RequestAborted);
        if (sorted.Status == ChangeStatus.NotFound)
        {
            return NotFound();
        }

        if (!sorted.Ok)
        {
            FlashError(sorted.Message ?? Text.T("Api.Error.Forbidden"));
            return RedirectToPage();
        }

        worker.Wake();
        return LocalRedirect($"/Import/Review/{sorted.Value!.Token:n}");
    }

    public async Task<IActionResult> OnPostAutoAsync(long id, bool on)
    {
        if (!await BackupService.SetAutoSortAsync(db, UserId, id, on, HttpContext.RequestAborted))
        {
            return NotFound();
        }

        var name = (await BackupService.ViewAsync(db, UserId, id, HttpContext.RequestAborted))?.Name ?? string.Empty;
        Flash(Text.T(on ? "Devices.AutoOn" : "Devices.AutoOff", name));
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRevokeAsync(long id)
    {
        var name = await AppAccess.RevokeAsync(db, UserId, id, HttpContext.RequestAborted);
        if (name is null)
        {
            return NotFound();
        }

        Flash(Text.T("Apps.Revoked", name));
        return RedirectToPage();
    }

    /// <summary>What a device backs up, in words: "Alle Fotos · ohne Videos · ab 1. Jan. 2024 · nur WLAN" (empty when it said nothing).</summary>
    public static string SelectionText(string? selection)
    {
        if (string.IsNullOrWhiteSpace(selection))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(selection);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return string.Empty;
            }

            JsonElement? Field(string name) => root.EnumerateObject().Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => (JsonElement?)p.Value).FirstOrDefault();
            var parts = new List<string>
            {
                Field("albums") is { ValueKind: JsonValueKind.Array } albums ? Text.T("Devices.Selection.Albums", albums.GetArrayLength()) : Text.T("Devices.Selection.All"),
            };
            if (Field("videos") is { ValueKind: JsonValueKind.False })
            {
                parts.Add(Text.T("Devices.Selection.NoVideos"));
            }

            if (Field("screenshots") is { ValueKind: JsonValueKind.False })
            {
                parts.Add(Text.T("Devices.Selection.NoScreenshots"));
            }

            if (Field("since") is { ValueKind: JsonValueKind.String } since && AppLibrary.SinceOf(since.GetString()) is { } day)
            {
                parts.Add(Text.T("Devices.Selection.Since", Dates.Long(day, withYear: true)));
            }

            if (Field("wifiOnly") is { ValueKind: JsonValueKind.True })
            {
                parts.Add(Text.T("Devices.Selection.WifiOnly"));
            }

            // what the device never backs up (docs/INBOX-RULES.md, step 2): albums of Photos, single photos, the hidden ones
            if (Field("notBackedUp") is { ValueKind: JsonValueKind.Object } never)
            {
                JsonElement? Of(string name) => never.EnumerateObject().Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => (JsonElement?)p.Value).FirstOrDefault();
                var neverAlbums = Of("albums") is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!).ToList() : [];
                var photos = Of("photoCount") is { ValueKind: JsonValueKind.Number } count && count.TryGetInt32(out var n) ? n
                    : Of("photos") is { ValueKind: JsonValueKind.Array } ids ? ids.GetArrayLength() : 0;
                if (neverAlbums.Count > 0)
                {
                    parts.Add(Text.T("Devices.Selection.NotAlbums", string.Join(", ", neverAlbums.Take(3).Select(a => $"„{a}“")) + (neverAlbums.Count > 3 ? " …" : "")));
                }

                if (photos > 0)
                {
                    parts.Add(Text.T("Devices.Selection.NotPhotos", photos));
                }

                if (Of("hidden") is { ValueKind: JsonValueKind.True })
                {
                    parts.Add(Text.T("Devices.Selection.NotHidden"));
                }
            }

            return string.Join(" · ", parts);
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }
}
