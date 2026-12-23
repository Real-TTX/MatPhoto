using System.Globalization;
using System.Text.Json;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;

namespace MatPhoto.Services.Apps;

// The backup of devices (docs/DEVICE-BACKUP.md), the shapes on the wire: every call names the device by the header X-Mat-Device.

/// <summary>The files of a device by what became of them: <c>backedUp</c> = everything the server has of it (waiting, imported, there already).</summary>
public sealed record ApiBackupCounts(int BackedUp, int Waiting, int Imported);

/// <summary>
/// A device: <c>id</c> is MatPhoto's id of it, <c>library</c> the library it backs up into (null: none chosen), <c>folder</c> its folder there
/// (<c>Imports/Backup Anna iPhone</c>), <c>lastBackup</c> its last upload (UTC). Besides the concept: <c>app</c>, <c>selection</c> (as the device sent it) and
/// <c>current</c> (the device of the header).
/// </summary>
public sealed record ApiDevice(string Id, string Name, string App, string? Library, string? Folder, ApiBackupCounts Counts, DateTimeOffset? LastBackup, bool AutoSort,
    JsonElement? Selection, bool Current);

/// <summary>What MatPhoto knows of a file: <c>unknown</c>, <c>waiting</c>, <c>imported</c> or <c>there</c>, with the photo (and its library) where it has one.</summary>
public sealed record ApiKnown(string Asset, string Resource, string State, string? MediaId, string? Library);

/// <summary>A file a device backed up: its state (<c>waiting</c>, <c>imported</c>, <c>there</c>, <c>discarded</c>), where it lies, the photo it became or is.</summary>
public sealed record ApiBackupItem(string Id, string Asset, string Resource, string FileName, string State, string? Path, string? Library, string? MediaId, long Size, string Hash,
    DateTimeOffset? TakenDate);

/// <summary>A page of the waiting files of a device, newest first: <c>next</c> is the cursor of the next page (null: none), <c>total</c> all waiting.</summary>
public sealed record ApiBackupPage(IReadOnlyList<ApiBackupItem> Items, string? Next, int Total);

/// <summary>
/// A folder of an import folder with new files (the top of the page Import): <c>kind</c> <c>web</c>, <c>device</c> or <c>other</c> (nobody's: administrators);
/// <c>count</c> the files no import holds, <c>held</c> those an import holds, <c>review</c> the token of the account's open review of it (Weiter prüfen) or null.
/// Of a device: a Live Photo counts once, <c>periods</c> are its years (the newest first), <c>autoSort</c> whether it is sorted by itself.
/// </summary>
public sealed record ApiWaitingFolder(string Library, string LibraryName, string Path, string Name, string Kind, string? Device, string? DeviceName, int Count, long Bytes, bool Owned,
    string? Review = null, int Held = 0, IReadOnlyList<ApiWaitingPeriod>? Periods = null, bool? AutoSort = null);

/// <summary>A year of the waiting files of a device (<c>backup/sort { year }</c>): <c>review</c> the open review of that year alone.</summary>
public sealed record ApiWaitingPeriod(int Year, int Count, string? Review, int Held);

/// <summary>What a device asks about its files (<c>backup/known</c>).</summary>
public sealed record ApiKnownInput(IReadOnlyList<ApiKnownQuestion>? Items);

public sealed record ApiKnownQuestion(string? Asset, string? Resource, string? Hash, long? Size);

public static partial class AppLibrary
{
    /// <summary>The most files <c>backup/known</c> answers in one request.</summary>
    public const int MaxKnown = 1000;

    /// <summary>The longest selection a device may send (as JSON): with <c>notBackedUp.photos</c>, up to <see cref="MaxNotBackedUp"/> ids of Photos.</summary>
    public const int MaxSelection = 400_000;

    /// <summary>The most photos a device names in <c>selection.notBackedUp.photos</c> (docs/INBOX-RULES.md, step 2).</summary>
    public const int MaxNotBackedUp = 5000;

    /// <summary>The fields a device sends of itself, as an error names them.</summary>
    private static readonly string[] DeviceFields = ["name", "app", "library", "selection", "autoSort"];

    /// <summary>A device as the API answers it (with its numbers); <paramref name="current"/>: the device of the request.</summary>
    public static ApiDevice ToApi(DeviceView d, long current)
    {
        JsonElement? selection = null;
        if (d.Selection is { Length: > 0 } json)
        {
            try
            {
                using var document = JsonDocument.Parse(json);
                selection = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                // not readable: none
            }
        }

        return new ApiDevice(IdText(d.Id), d.Name, d.App, d.LibraryId is { } library ? IdText(library) : null, d.Folder,
            new ApiBackupCounts(d.BackedUp, d.Waiting, d.Imported), d.LastBackupDate is { } last ? Utc(last) : null, d.AutoSort, selection, d.Id == current);
    }

    /// <summary>A device of the person as the API answers it.</summary>
    public static async Task<ApiDevice> DeviceAsync(AppDbContext db, long userId, Device device, CancellationToken ct = default)
        => ToApi((await BackupService.ViewAsync(db, userId, device.Id, ct))!, device.Id);

    /// <summary>The devices of the person (<c>backup/devices</c>), the device of the request marked <c>current</c>.</summary>
    public static async Task<IReadOnlyList<ApiDevice>> DevicesAsync(AppDbContext db, long userId, Device device, CancellationToken ct = default)
        => (await BackupService.ListAsync(db, userId, ct)).Select(d => ToApi(d, device.Id)).ToList();

    /// <summary>
    /// What a device sends of itself (<c>PUT</c>/<c>PATCH backup/device</c>): <c>name</c> (1 to 120 characters), <c>app</c> (1 to 40), <c>library</c> (the id of a
    /// library, a string or a number; null: none), <c>selection</c> (an object: <c>albums</c> null or a list, <c>videos</c>, <c>screenshots</c>, <c>wifiOnly</c>
    /// true/false, <c>since</c> null or a date; null: none), <c>autoSort</c> (true/false). A part left out keeps what the device has; a name named twice (in any
    /// case) or a value of the wrong kind is refused with its field (<c>selection.videos</c> …). Null and the field when it is refused.
    /// </summary>
    public static (DeviceChange? Change, string? Field) ReadDevice(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        var change = new DeviceChange();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in body.EnumerateObject())
        {
            if (!seen.Add(property.Name))
            {
                return (null, DeviceFields.FirstOrDefault(f => f.Equals(property.Name, StringComparison.OrdinalIgnoreCase)) ?? property.Name);
            }

            var value = property.Value;
            switch (property.Name.ToLowerInvariant())
            {
                case "name":
                    if (TextOf(value, BackupService.NameMax) is not { } name)
                    {
                        return (null, "name");
                    }

                    change = change with { Name = name };
                    break;
                case "app":
                    if (TextOf(value, BackupService.AppMax) is not { } app)
                    {
                        return (null, "app");
                    }

                    change = change with { App = app };
                    break;
                case "library":
                    if (value.ValueKind == JsonValueKind.Null)
                    {
                        change = change with { SetLibrary = true, LibraryId = null };
                    }
                    else if (IdOf(value) is { } library)
                    {
                        change = change with { SetLibrary = true, LibraryId = library };
                    }
                    else
                    {
                        return (null, "library");
                    }

                    break;
                case "selection":
                    if (value.ValueKind == JsonValueKind.Null)
                    {
                        change = change with { SetSelection = true, Selection = null };
                    }
                    else if (SelectionField(value) is { } wrong)
                    {
                        return (null, wrong);
                    }
                    else
                    {
                        change = change with { SetSelection = true, Selection = value.GetRawText() };
                    }

                    break;
                case "autosort":
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return (null, "autoSort");
                    }

                    change = change with { AutoSort = value.GetBoolean() };
                    break;
            }
        }

        return (change, null);
    }

    /// <summary>The field of a selection that is not what a device sends (<c>selection.albums</c> …), or null when it is fine.</summary>
    private static string? SelectionField(JsonElement selection)
    {
        if (selection.ValueKind != JsonValueKind.Object || selection.GetRawText().Length > MaxSelection)
        {
            return "selection";
        }

        foreach (var property in selection.EnumerateObject())
        {
            var value = property.Value;
            var ok = property.Name.ToLowerInvariant() switch
            {
                "albums" => value.ValueKind == JsonValueKind.Null || (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= 1000
                    && value.EnumerateArray().All(a => a.ValueKind is JsonValueKind.String or JsonValueKind.Object)),
                "videos" or "screenshots" or "wifionly" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "since" => value.ValueKind == JsonValueKind.Null || (value.ValueKind == JsonValueKind.String && SinceOf(value.GetString()) is not null),
                "notbackedup" => value.ValueKind == JsonValueKind.Null || NotBackedUpOk(value),
                _ => true,
            };
            if (!ok)
            {
                return "selection." + property.Name;
            }
        }

        return null;
    }

    /// <summary>
    /// What a device never backs up (<c>selection.notBackedUp</c>, docs/INBOX-RULES.md step 2): <c>albums</c> (the names of the albums of Photos, at most 1000),
    /// <c>photos</c> (the ids of single photos in Photos, at most <see cref="MaxNotBackedUp"/>, each up to 200 characters), <c>photoCount</c> (how many, also
    /// when the list is left out), <c>hidden</c> (the hidden photos of the device are never backed up). Other fields are kept as they come.
    /// </summary>
    private static bool NotBackedUpOk(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var property in value.EnumerateObject())
        {
            var field = property.Value;
            var ok = property.Name.ToLowerInvariant() switch
            {
                "albums" => field.ValueKind == JsonValueKind.Array && field.GetArrayLength() <= 1000
                    && field.EnumerateArray().All(a => a.ValueKind == JsonValueKind.String && a.GetString()!.Length <= 200),
                "photos" => field.ValueKind == JsonValueKind.Array && field.GetArrayLength() <= MaxNotBackedUp
                    && field.EnumerateArray().All(a => a.ValueKind == JsonValueKind.String && a.GetString()!.Length is > 0 and <= 200),
                "photocount" => field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var count) && count >= 0,
                "hidden" => field.ValueKind is JsonValueKind.True or JsonValueKind.False,
                _ => true,
            };
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The date a selection starts from (<c>2024-01-01</c> or a moment of ISO 8601).</summary>
    public static DateOnly? SinceOf(string? text)
        => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day
            : DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var moment) ? DateOnly.FromDateTime(moment.UtcDateTime)
            : null;

    /// <summary>
    /// The questions of <c>backup/known</c>, checked: at most <see cref="MaxKnown"/>, each with an asset (1 to 200 characters), a resource (<c>photo</c>,
    /// <c>video</c>, <c>pairedVideo</c>), a hash of 64 hex digits or none, a size of 0 or more or none. Null when one is not.
    /// </summary>
    public static IReadOnlyList<KnownQuestion>? ReadKnown(ApiKnownInput input)
    {
        var items = input.Items ?? [];
        if (items.Count > MaxKnown)
        {
            return null;
        }

        var questions = new List<KnownQuestion>();
        foreach (var item in items)
        {
            if (item is null || item.Asset is not { Length: > 0 and <= BackupService.AssetMax } asset || !BackupService.Resources.Contains(item.Resource)
                || (item.Hash is { } h && !IsHash(h)) || item.Size < 0)
            {
                return null;
            }

            questions.Add(new KnownQuestion(asset, item.Resource!, item.Hash?.ToLowerInvariant(), item.Size));
        }

        return questions;
    }

    /// <summary>The answers of <c>backup/known</c> on the wire.</summary>
    public static IReadOnlyList<ApiKnown> ToApi(IReadOnlyList<KnownAnswer> answers) => answers.Select(a => new ApiKnown(a.Asset, a.Resource,
        a.State switch { null => "unknown", BackupState.Waiting => "waiting", BackupState.Imported => "imported", _ => "there" },
        a.MediaId is { } media ? IdText(media) : null, a.StorageId is { } library ? IdText(library) : null)).ToList();

    /// <summary>A backed up file on the wire.</summary>
    public static ApiBackupItem ToApi(BackupItem b) => new(IdText(b.Id), b.Asset, b.Resource, b.FileName, b.State.ToString().ToLowerInvariant(), b.Path,
        b.StorageId is { } library ? IdText(library) : null, b.MediaId is { } media ? IdText(media) : null, b.Size, b.ContentHash, b.TakenDate is { } taken ? Utc(taken) : null);

    /// <summary>The waiting files of a device, a page at a time (<c>backup/waiting</c>).</summary>
    public static async Task<ApiBackupPage> WaitingAsync(AppDbContext db, Device device, string? cursor, int? limit, CancellationToken ct = default)
    {
        var page = await BackupService.WaitingAsync(db, device, cursor, limit, ct);
        return new ApiBackupPage(page.Items.Select(ToApi).ToList(), page.Next, page.Total);
    }

    /// <summary>
    /// The thumbnail of a waiting file of a device (<c>backup/waiting/{id}/thumb</c>): from the cache by its content, else made once from the file as the analysis
    /// of an import makes it. Null when it is no waiting file of the device or no picture can be made.
    /// </summary>
    public static async Task<byte[]?> WaitingThumbAsync(AppDbContext db, ThumbnailCache cache, MediaIndexer indexer, StorageConnections connections, long userId, Device device,
        string? id, CancellationToken ct = default)
    {
        if (Id(id) is not { } itemId || await BackupService.WaitingFileAsync(db, userId, device, itemId, ct) is not { } found)
        {
            return null;
        }

        if (ThumbnailCache.IsHash(found.Item.ContentHash) && await cache.ReadAsync(found.Item.ContentHash, ThumbKind.Thumb, ct) is { } data)
        {
            return data;
        }

        try
        {
            var provider = connections.Create(found.Storage);
            if (await provider.GetAsync(found.Item.Path!, ct) is not { IsFolder: false } entry)
            {
                return null;
            }

            var facts = await indexer.IndexAsync(provider, found.Item.Path!, entry.Size, DateTime.SpecifyKind(entry.Modified, DateTimeKind.Utc), null, ct);
            return facts.ThumbReady ? await cache.ReadAsync(facts.ContentHash, ThumbKind.Thumb, ct) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// The folders of the import folders with new files for the person (<c>import/waiting</c>; the top of the page Import), and those whose files the person's
    /// open review holds (<c>count</c> 0 with its <c>review</c>).
    /// </summary>
    public static async Task<IReadOnlyList<ApiWaitingFolder>> WaitingFoldersAsync(AppDbContext db, StorageConnections connections, long userId, CancellationToken ct = default)
        => (await ImportFolders.WaitingAsync(db, connections, userId, ct)).Select(f => new ApiWaitingFolder(IdText(f.StorageId), f.StorageName, f.Path, f.Name,
            f.Kind switch { ImportFolderKind.Web => "web", ImportFolderKind.Device => "device", _ => "other" }, f.DeviceId is { } device ? IdText(device) : null, f.DeviceName,
            f.Count, f.Bytes, f.Owned, f.Review?.ToString("n"), f.Held, f.Periods?.Select(p => new ApiWaitingPeriod(p.Year, p.Count, p.Review?.ToString("n"), p.Held)).ToList(),
            f.AutoSort)).ToList();

    /// <summary>The year of a body (<c>backup/sort { "year": 2025 }</c>): null when it has none; not ok when it is no year.</summary>
    public static (int? Year, bool Ok) YearOf(JsonElement body)
    {
        var found = body.ValueKind == JsonValueKind.Object ? body.EnumerateObject().Where(p => p.Name.Equals("year", StringComparison.OrdinalIgnoreCase)).Select(p => p.Value).ToList() : [];
        return found switch
        {
            [] or [{ ValueKind: JsonValueKind.Null }] => (null, true),
            [{ ValueKind: JsonValueKind.Number } value] when value.TryGetInt32(out var year) && year is > 1800 and < 2200 => (year, true),
            _ => (null, false),
        };
    }

    /// <summary>
    /// The ids of a body (<c>{ "items": ["12", 13] }</c>, strings or numbers): null when there is no such list or an id is none; an empty list when
    /// <paramref name="optional"/> and the body has no list.
    /// </summary>
    public static long[]? IdsOf(JsonElement body, string name, bool optional)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        JsonElement? list = null;
        foreach (var property in body.EnumerateObject().Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            if (list is not null)
            {
                return null; // named twice
            }

            list = property.Value;
        }

        if (list is not { } value || value.ValueKind == JsonValueKind.Null)
        {
            return optional ? [] : null;
        }

        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is 0 or > 5000)
        {
            return null;
        }

        var ids = new List<long>();
        foreach (var element in value.EnumerateArray())
        {
            if (IdOf(element) is not { } id)
            {
                return null;
            }

            ids.Add(id);
        }

        return ids.Distinct().ToArray();
    }

    /// <summary>An id of the API: a string of digits or a whole number, above 0.</summary>
    private static long? IdOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => Id(value.GetString()),
        JsonValueKind.Number when value.TryGetInt64(out var number) && number > 0 => number,
        _ => null,
    };

    /// <summary>A text of 1 to <paramref name="max"/> characters (control characters taken out, trimmed); null when it is none.</summary>
    private static string? TextOf(JsonElement value, int max)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = new string((value.GetString() ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        return text.Length is > 0 and var length && length <= max ? text : null;
    }

    private static bool IsHash(string text) => text.Length == 64 && text.All(char.IsAsciiHexDigit);

    /// <summary>A moment a device sent (<c>takenDate</c>, <c>modified</c>): ISO 8601, without a zone counted as UTC; null when it is none.</summary>
    public static DateTimeOffset? MomentOf(string? text)
        => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var moment) && moment.Year is > 1900 and < 2200 ? moment : null;

    /// <summary>The most characters of <c>albums</c>, the names of the phone's albums a file is in.</summary>
    public const int MaxPhoneAlbums = 32 * 1024;

    /// <summary>The names of <c>albums</c> (a JSON list of texts), empty ones left out; null when it is none.</summary>
    public static List<string>? PhoneAlbumsOf(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string?>>(json)?.Select(name => name?.Trim() ?? string.Empty).Where(name => name.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToList();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The words of the field of a backup that is not what was expected.</summary>
    public static string BackupFieldText(string? field) => Text.T("Api.Error.BackupField", field ?? "?");
}
