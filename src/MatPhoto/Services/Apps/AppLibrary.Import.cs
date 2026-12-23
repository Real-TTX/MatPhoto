using System.Globalization;
using System.Text.Json;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Apps;

// The smart import of the apps (a folder of a storage: the inbox a phone syncs to, a card), the shapes on the wire.

/// <summary>What the start of an import offers the account: the storages it may read (<c>canMove</c>: it may move out of them) and the libraries it may import into.</summary>
public sealed record ApiImportChoices(IReadOnlyList<ApiImportSource> Sources, IReadOnlyList<ApiImportTarget> Targets);

public sealed record ApiImportSource(string Id, string Name, bool CanMove);

public sealed record ApiImportTarget(string Id, string Name);

/// <summary>A folder of a storage (the source folder to pick): its name and its path relative to the storage.</summary>
public sealed record ApiFolder(string Name, string Path);

/// <summary>An import started, or – <c>reopened</c> – the open review of the same files the account goes on with.</summary>
public sealed record ApiImportStarted(string Token, bool Reopened = false);

/// <summary>Where an import reads: a folder of a storage (<c>kind</c> <c>storage</c>) or the files uploaded in the web (<c>upload</c>, without storage and path).</summary>
public sealed record ApiImportFrom(string Kind, string? Storage, string? Name, string? Path, bool Move);

/// <summary>Where the new albums go: a library (null until one is chosen) and the folder in it (empty: its top).</summary>
public sealed record ApiImportInto(string? Library, string Folder, bool YearFolders = false);

/// <summary>An album that exists (the one a group goes into).</summary>
public sealed record ApiAlbumRef(string Id, string Library, string Path);

/// <summary>
/// A file of an import: <c>duplicate</c> = it is in the library already or came twice in this import (it stays out). <c>fate</c>: its own (<c>import</c>,
/// <c>reject</c>, <c>discard</c>, <c>skip</c>) or null (as its group); <c>rule</c>: the rule of the inbox that fits it (the file is in "Aufräumen?" unless
/// dismissed); <c>hasThumb</c>: its thumbnail and preview are there; <c>city</c>: the town it was taken in, named in the API's language ("München");
/// <c>live</c>: a Live Photo – its video is not listed, whatever becomes of the photo becomes of it.
/// </summary>
public sealed record ApiImportItem(string Id, string FileName, string Kind, DateTime? TakenDate, string? City, bool Duplicate, string State, string? Error, string? Fate = null,
    ApiImportRule? Rule = null, bool HasThumb = false, bool Live = false);

/// <summary>Why a file is in "Aufräumen?": the words of the rule, what it does (<c>suggest</c>, <c>reject</c>, <c>discard</c>), whether the person took it back out.</summary>
public sealed record ApiImportRule(string Reason, string Then, bool Dismissed);

/// <summary>
/// A suggested album: its reason (<c>time</c>, <c>place</c>, <c>folder</c>, <c>screenshots</c>, <c>nodate</c>) and the words the review page shows for it –
/// <c>place</c> (the town most of its files were taken in, else the country) too, in the API's language ("München", "Deutschland").
/// </summary>
public sealed record ApiImportGroup(string Id, int Position, string Name, DateTime? StartDate, DateTime? EndDate, string? Place, string Reason, string ReasonText, bool Include,
    ApiAlbumRef? ExistingAlbum, int ItemCount, IReadOnlyList<ApiImportItem> Items, string Fate = "import");

/// <summary>
/// An album a group may go into instead of a new folder (those of dates near the import and those the account used last – <c>recent</c> –, of the libraries it may
/// change; any other album of these libraries is taken too).
/// </summary>
public sealed record ApiAlbumChoice(string Id, string Library, string Path, string Name, DateTime? StartDate, bool Recent = false);

/// <summary>An album a done import made or filled: how many photos and videos went into it (a Live Photo once), <c>cover</c>: a file of the import to show for it.</summary>
public sealed record ApiImportAlbum(string Library, string Path, string Name, int Count, string Cover);

/// <summary>
/// An import as the review page shows it. Besides the contract: <c>duplicates</c> (the files left out because they are there already), <c>unreadable</c> (the
/// files that could not be read) and <c>inPlace</c> (a library sorted in place: the files are moved within it, the albums go to its top). <c>inbox</c>: the files
/// lie in an import folder; <c>canSkip</c>: a file not imported stays where it is (false only for an upload into the data volume); <c>waiting</c>: the files of
/// a done import that still wait in the import folder; <c>version</c>: another one after every change of the review (sent back with a decision, so nobody
/// decides about what they do not see); <c>albums</c>: those a done import made or filled; <c>failures</c>: the files it could not import, with their <c>error</c>.
/// </summary>
public sealed record ApiImport(string Token, string State, ApiImportFrom Source, int Total, int Done, int Imported, int Skipped, int Failed, string? Message, ApiImportInto Target,
    IReadOnlyList<ApiImportGroup> Groups, IReadOnlyList<ApiAlbumChoice> AlbumChoices, IReadOnlyList<ApiImportItem> Duplicates, IReadOnlyList<ApiImportItem> Unreadable, bool InPlace,
    IReadOnlyList<string>? Cleanup = null, int Rejected = 0, int Discarded = 0, bool Inbox = false, bool CanSkip = true, int Waiting = 0,
    string Version = "", IReadOnlyList<ApiImportAlbum>? Albums = null, IReadOnlyList<ApiImportItem>? Failures = null);

/// <summary>
/// An import of the history: <c>source</c> is the name of the storage (or the words for an upload of the web); <c>automatic</c>: started by the automatic sorting
/// of a device (its suggestions unchanged); <c>path</c>: the folder imported, relative to its storage (null for an upload into the data volume); <c>library</c>:
/// the library the files go into (null while none is chosen).
/// </summary>
public sealed record ApiImportRow(string Token, string Source, string State, int Total, int Imported, int Skipped, int Failed, DateTimeOffset CreateDate, DateTimeOffset? FinishedDate,
    bool Automatic = false, string? Path = null, string? Library = null);

/// <summary>What an app sends to start an import of a folder of a storage.</summary>
public sealed record ApiImportInput(string? Storage, string? Path, bool? Move);

/// <summary>
/// The decisions of the review: the target (left out or a part null: as it is), per group its name, whether it is imported and the album it goes into (null: a
/// new folder); groups left out stay as they are. <c>start</c> runs the import. <c>version</c>: that of the answer decided about – a review changed since is
/// refused (409 on <c>version</c>); left out: not checked.
/// </summary>
public sealed record ApiImportDecision(ApiImportTargetInput? Target, IReadOnlyList<ApiImportGroupInput>? Groups, bool? Start, IReadOnlyList<ApiImportItemInput>? Items = null,
    string? Version = null);

public sealed record ApiImportTargetInput(string? Library, string? Folder, bool? YearFolders = null);

/// <summary><c>existingAlbum</c>: the id of an album, <c>{ "id" }</c> or <c>{ "library", "path" }</c>; null: a new folder.</summary>
public sealed record ApiImportGroupInput(string? Id, string? Name, bool? Include, JsonElement? ExistingAlbum, string? Fate = null);

/// <summary>The fate of one file: <c>import</c>, <c>reject</c>, <c>discard</c>, <c>skip</c> or null (as its group); <c>dismissed</c> true takes it out of "Aufräumen?".</summary>
public sealed record ApiImportItemInput(string? Id, string? Fate, bool? Dismissed = null);

public static partial class AppLibrary
{
    /// <summary>How the history is cut (as the page History reads it).</summary>
    private const int HistoryTaken = 1000;

    /// <summary>
    /// What the import page offers the account (<see cref="ImportService.SourcesAsync"/>); forbidden when it may not import at all (no library it may change: the
    /// web shows no import then).
    /// </summary>
    public static async Task<LibraryChange<ApiImportChoices>> ImportChoicesAsync(AppDbContext db, long userId, CancellationToken ct = default)
    {
        var choices = await ImportService.SourcesAsync(db, userId, ct);
        return choices.Targets.Count == 0
            ? LibraryChange<ApiImportChoices>.Fail(ChangeStatus.Forbidden, Text.T("Api.Error.NoImport"))
            : LibraryChange<ApiImportChoices>.Success(new ApiImportChoices(
                choices.Sources.Select(s => new ApiImportSource(IdText(s.Storage.Id), s.Storage.Name, s.CanMove)).ToList(),
                choices.Targets.Select(t => new ApiImportTarget(IdText(t.Id), t.Name)).ToList()));
    }

    /// <summary>The folders in a folder of a storage the account may read (the suggestions of the web's picker, <see cref="ImportService.FoldersAsync"/>).</summary>
    public static async Task<LibraryChange<IReadOnlyList<ApiFolder>>> ImportFoldersAsync(AppDbContext db, StorageConnections connections, long userId, string? storage,
        string? path, CancellationToken ct = default)
    {
        if (Id(storage) is not { } storageId)
        {
            return LibraryChange<IReadOnlyList<ApiFolder>>.Fail(ChangeStatus.NotFound);
        }

        var list = await ImportService.FoldersAsync(db, connections, userId, storageId, path, ct);
        return list.Ok
            ? LibraryChange<IReadOnlyList<ApiFolder>>.Success(list.Value!.Folders.Select(f => new ApiFolder(f.Name, f.Path)).ToList())
            : LibraryChange<IReadOnlyList<ApiFolder>>.Fail(list.Status, list.Message, list.Field);
    }

    /// <summary>
    /// Starts an import of a folder of a storage, as the import page does (<see cref="ImportService.CreateFromStorageAsync"/>; the caller wakes the worker). Forbidden
    /// when the account may not import at all; the refusals of the page on their fields (<c>storage</c>, <c>move</c>, <c>path</c>).
    /// </summary>
    public static async Task<LibraryChange<ApiImportStarted>> StartImportAsync(AppDbContext db, long userId, ApiImportInput input, CancellationToken ct = default)
    {
        if ((await AlbumService.TargetsAsync(db, userId, ct)).Count == 0)
        {
            return LibraryChange<ApiImportStarted>.Fail(ChangeStatus.Forbidden, Text.T("Api.Error.NoImport"));
        }

        if (Id(input.Storage) is not { } storageId)
        {
            return LibraryChange<ApiImportStarted>.Fail(ChangeStatus.Invalid, Text.T("Import.Error.Source"), "storage");
        }

        var outcome = await ImportService.StartFromStorageAsync(db, userId, storageId, input.Path, input.Move == true, ct);
        return outcome.Ok
            ? LibraryChange<ApiImportStarted>.Success(ToApi(outcome.Value!))
            : LibraryChange<ApiImportStarted>.Fail(ChangeStatus.Invalid, outcome.Error, outcome.Field);
    }

    /// <summary>An import started (or the open review reopened) on the wire.</summary>
    public static ApiImportStarted ToApi(ImportStart start) => new(start.Token.ToString("n"), start.Reopened);

    /// <summary>An import of the account as the review page shows it; null for an import of somebody else or none (404).</summary>
    public static async Task<ApiImport?> ImportAsync(AppDbContext db, long userId, string? token, CancellationToken ct = default)
    {
        if (!Guid.TryParse(token, out var key) || await ImportService.GetAsync(db, userId, key, ct) is not { } view)
        {
            return null;
        }

        var albumIds = view.Groups.Where(g => g.ExistingAlbumId is not null).Select(g => g.ExistingAlbumId!.Value).Distinct().ToList();
        var albums = await db.Albums.IgnoreQueryFilters().AsNoTracking().Where(a => albumIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => new ApiAlbumRef(IdText(a.Id), IdText(a.StorageId), a.Path), ct);
        var choices = view.State == ImportState.Review ? await ImportService.AlbumChoicesAsync(db, userId, view, [], ct) : [];
        var source = view.Source == ImportSource.Upload
            ? new ApiImportFrom("upload", null, Text.T("Import.Source.Upload"), null, false)
            : new ApiImportFrom("storage", view.SourceStorageId is { } sourceId ? IdText(sourceId) : null, view.SourceName, view.SourcePath, view.MoveFiles);
        return new ApiImport(view.Token.ToString("n"), StateName(view.State), source, view.TotalCount, view.DoneCount, view.ImportedCount, view.SkippedCount, view.FailedCount,
            view.Message, new ApiImportInto(view.TargetStorageId is { } target ? IdText(target) : null, view.TargetFolder, view.YearFolders),
            view.Groups.Select(g => new ApiImportGroup(IdText(g.Id), g.Position, g.Name, g.StartDate, g.EndDate,
                ImportService.PlaceName(g.Place, g.Items.Select(i => (i.City, i.Country))), g.Reason, Text.T("Import.Reason." + g.Reason), g.Include,
                g.ExistingAlbumId is { } album ? albums.GetValueOrDefault(album) : null, ImportService.PhotosOf(g.Items), Listed(g.Items), FateText(g.Fate))).ToList(),
            choices.Select(c => new ApiAlbumChoice(IdText(c.Id), IdText(c.StorageId), c.Path, c.Name, c.StartDate, c.Recent)).ToList(),
            Listed(view.Duplicates), Listed(view.Unreadable), view.InPlace,
            (view.Cleanup ?? []).Where(i => i.LivePhotoId is null).Select(i => IdText(i.Id)).ToList(), view.RejectedCount, view.DiscardedCount, view.Inbox, view.CanSkip, view.Waiting,
            view.Version, (view.Albums ?? []).Select(a => new ApiImportAlbum(IdText(a.StorageId), a.Path, a.Name, a.Count, IdText(a.CoverItemId))).ToList(),
            Listed(ImportService.FailuresOf(view)));
    }

    /// <summary>The files as an app lists them: a Live Photo is its photo.</summary>
    private static List<ApiImportItem> Listed(IEnumerable<ImportItemView> items) => items.Where(i => i.LivePhotoId is null).Select(ToApi).ToList();

    /// <summary>The thumbnail of a file of an import of the account (the review page shows it), or null when it has none (yet).</summary>
    public static Task<byte[]?> ImportThumbAsync(AppDbContext db, ThumbnailCache cache, long userId, string? token, string? item, CancellationToken ct = default)
        => ImportPictureAsync(db, cache, userId, token, item, ThumbKind.Thumb, ct);

    /// <summary>The preview of a file of an import of the account (the viewer of the review shows it large), or null when it has none.</summary>
    public static Task<byte[]?> ImportPreviewAsync(AppDbContext db, ThumbnailCache cache, long userId, string? token, string? item, CancellationToken ct = default)
        => ImportPictureAsync(db, cache, userId, token, item, ThumbKind.Preview, ct);

    private static async Task<byte[]?> ImportPictureAsync(AppDbContext db, ThumbnailCache cache, long userId, string? token, string? item, ThumbKind kind, CancellationToken ct)
        => Guid.TryParse(token, out var key) && Id(item) is { } itemId && await ImportService.ItemHashAsync(db, userId, key, itemId, ct) is { } hash
            ? await cache.ReadAsync(hash, kind, ct)
            : null;

    /// <summary>
    /// The decisions of the review page (<see cref="ImportService.DecideAsync"/>) and, with <c>start</c>, the run (the caller wakes the worker); answers the import.
    /// Not found for an import of somebody else, a conflict for one that waits for no decision (any more). The first refusal of the page on its field, nothing
    /// saved: <c>target.library</c>, <c>target.folder</c>, <c>groups</c> (nothing chosen, a group without a number), <c>group:&lt;id&gt;</c> (a group without a
    /// name, an album it cannot go into, a fate not known), <c>items</c> (no file of a group of this import) or <c>item:&lt;id&gt;</c> (a fate not known,
    /// <c>skip</c> where a file not imported would be gone). A conflict on <c>version</c>: the review changed since the version sent.
    /// </summary>
    public static async Task<LibraryChange<ApiImport>> DecideImportAsync(AppDbContext db, long userId, string? token, ApiImportDecision input, CancellationToken ct = default)
    {
        if (!Guid.TryParse(token, out var key) || await ImportService.GetAsync(db, userId, key, ct) is not { } view)
        {
            return LibraryChange<ApiImport>.Fail(ChangeStatus.NotFound);
        }

        if (view.State != ImportState.Review)
        {
            return LibraryChange<ApiImport>.Fail(ChangeStatus.Conflict, Text.T("Api.Error.ImportNotReview"));
        }

        long? target = view.TargetStorageId;
        if (input.Target?.Library is { } library)
        {
            if (Id(library) is not { } chosen)
            {
                return LibraryChange<ApiImport>.Fail(ChangeStatus.Invalid, Text.T("Import.Error.Target"), "target.library");
            }

            target = chosen;
        }

        // what the app sent of a group (a name or include left out: as it is), the groups it left out as they are – every group decided, as the page sends
        // them, so the target is checked whenever a group needs one
        var sent = new Dictionary<long, ImportGroupDecision>();
        var named = await NamedAlbumsAsync(db, input.Groups ?? [], ct);
        foreach (var group in input.Groups ?? [])
        {
            if (Id(group.Id) is not { } groupId)
            {
                return LibraryChange<ApiImport>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.ImportGroup"), "groups");
            }

            long? album = null;
            if (group.ExistingAlbum is { ValueKind: not JsonValueKind.Null } existing)
            {
                if ((AlbumRefOf(existing) is { } place ? named.GetValueOrDefault(place) : AlbumIdOf(existing)) is not { } albumId)
                {
                    return LibraryChange<ApiImport>.Fail(ChangeStatus.Invalid, Text.T("Import.Error.Album"), GroupField(groupId));
                }

                album = albumId;
            }

            var current = view.Groups.FirstOrDefault(g => g.Id == groupId);
            ImportFate fate = current?.Fate ?? ImportFate.Import;
            if (group.Fate is { } text)
            {
                // a group is skipped with include false: its fate is import, reject or discard
                if (FateOf(text) is not { } chosen || chosen == ImportFate.Skip)
                {
                    return LibraryChange<ApiImport>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.ImportFate"), GroupField(groupId));
                }

                fate = chosen;
            }

            sent[groupId] = new ImportGroupDecision(groupId, group.Name ?? current?.Name, group.Include ?? current?.Include ?? true, album, fate);
        }

        // the fates of single files (only files of the groups of this import; null: as its group)
        var files = view.Groups.SelectMany(g => g.Items).Select(i => i.Id).ToHashSet();
        var items = new List<ImportItemDecision>();
        foreach (var item in input.Items ?? [])
        {
            if (Id(item.Id) is not { } itemId || !files.Contains(itemId))
            {
                return LibraryChange<ApiImport>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.ImportItem"), "items");
            }

            ImportFate? fate = null;
            if (item.Fate is { } text && (fate = FateOf(text)) is null)
            {
                return LibraryChange<ApiImport>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.ImportFate"), "item:" + IdText(itemId));
            }

            items.Add(new ImportItemDecision(itemId, fate, item.Dismissed));
        }

        var groups = view.Groups.Select(g => sent.GetValueOrDefault(g.Id) ?? new ImportGroupDecision(g.Id, g.Name, g.Include, g.ExistingAlbumId, g.Fate)).ToList();
        var decision = new ImportDecision(target, input.Target?.Folder ?? view.TargetFolder, groups, items, YearFolders: input.Target?.YearFolders, Version: input.Version);
        var start = input.Start == true;
        var (found, errors) = await ImportService.DecideAsync(db, userId, key, decision, start, ct);
        if (!found)
        {
            return LibraryChange<ApiImport>.Fail(ChangeStatus.Conflict, Text.T("Api.Error.ImportNotReview"));
        }

        if (errors.FirstOrDefault() is { } error)
        {
            if (error.Field == "Version")
            {
                return LibraryChange<ApiImport>.Fail(ChangeStatus.Conflict, error.Message, "version");
            }

            return LibraryChange<ApiImport>.Fail(ChangeStatus.Invalid, error.Message, error.Field switch
            {
                "TargetStorageId" => "target.library",
                "TargetFolder" => "target.folder",
                "Groups" => "groups",
                var field when field.StartsWith("Group", StringComparison.Ordinal) => "group:" + field["Group".Length..],
                var field when field.StartsWith("Item", StringComparison.Ordinal) => "item:" + field["Item".Length..],
                var field => field,
            });
        }

        return await ImportAsync(db, userId, token, ct) is { } answer ? LibraryChange<ApiImport>.Success(answer) : LibraryChange<ApiImport>.Fail(ChangeStatus.NotFound);
    }

    /// <summary>The id of an album named by it: <c>"17"</c>, <c>17</c> or <c>{ "id": "17" }</c>.</summary>
    private static long? AlbumIdOf(JsonElement value) => IdOf(value.ValueKind == JsonValueKind.Object ? Property(value, "id") ?? default : value);

    /// <summary>An album named by its place, <c>{ "library": "3", "path": "2024/2024.07.14 Gardasee" }</c> (an <c>id</c> beside it wins: the album may have moved).</summary>
    private static (long Library, string Path)? AlbumRefOf(JsonElement value)
        => value.ValueKind == JsonValueKind.Object && Property(value, "id") is not { ValueKind: not JsonValueKind.Null }
            && Property(value, "library") is { } library && IdOf(library) is { } storage && Property(value, "path") is { ValueKind: JsonValueKind.String } path
            ? (storage, path.GetString()!.Trim('/')) : null;

    /// <summary>The ids of the albums the groups name by their place; one that is not there is missing (whether the person may change it is for the decision to say).</summary>
    private static async Task<Dictionary<(long Library, string Path), long?>> NamedAlbumsAsync(AppDbContext db, IReadOnlyList<ApiImportGroupInput> groups, CancellationToken ct)
    {
        var places = groups.Select(g => g.ExistingAlbum is { } value ? AlbumRefOf(value) : null).OfType<(long Library, string Path)>().ToHashSet();
        var paths = places.Select(p => p.Path).Distinct().ToList();
        return (await db.Albums.AsNoTracking().Where(a => paths.Contains(a.Path)).Select(a => new { a.Id, a.StorageId, a.Path }).ToListAsync(ct))
            .Where(a => places.Contains((a.StorageId, a.Path))).ToDictionary(a => (a.StorageId, a.Path), a => (long?)a.Id);
    }

    /// <summary>
    /// <c>POST import/{token}/move</c> <c>{ "items": ["12"], "group": "5" | null, "name": "Oma 80" | null }</c>: the files into group 5, or (group null or left
    /// out) into a new group of them right after the group of the first one (<see cref="ImportService.MoveItemsAsync"/>); answers the import. Not found for an
    /// import of somebody else, a conflict when it is not in review; invalid on <c>items</c> (none, not a list, a file that is no file of a group of this import)
    /// or <c>group</c> (no group of this import), <c>name</c> (no text). <c>version</c> as in <see cref="DecideImportAsync"/>.
    /// </summary>
    public static async Task<LibraryChange<ApiImport>> MoveImportAsync(AppDbContext db, long userId, string? token, JsonElement body, CancellationToken ct = default)
    {
        if (!Guid.TryParse(token, out var key) || await ImportService.GetAsync(db, userId, key, ct) is not { } view)
        {
            return LibraryChange<ApiImport>.Fail(ChangeStatus.NotFound);
        }

        if (view.State != ImportState.Review)
        {
            return LibraryChange<ApiImport>.Fail(ChangeStatus.Conflict, Text.T("Api.Error.ImportNotReview"));
        }

        if (IdsOf(body, "items", optional: false) is not { } items)
        {
            return LibraryChange<ApiImport>.Fail(ChangeStatus.Invalid, Text.T("Import.Error.MoveItems"), "items");
        }

        long? group = null;
        if (Property(body, "group") is { ValueKind: not JsonValueKind.Null } value)
        {
            if (IdOf(value) is not { } id)
            {
                return LibraryChange<ApiImport>.Fail(ChangeStatus.Invalid, Text.T("Import.Error.MoveGroup"), "group");
            }

            group = id;
        }

        string? name = null;
        if (Property(body, "name") is { ValueKind: not JsonValueKind.Null } text)
        {
            if (text.ValueKind != JsonValueKind.String)
            {
                return LibraryChange<ApiImport>.Fail(ChangeStatus.Invalid, Text.T("Api.Error.Body"), "name");
            }

            name = text.GetString();
        }

        return await AnswerAsync(db, userId, token, await ImportService.MoveItemsAsync(db, userId, key, items, group, name, ct, VersionOf(body)), ct);
    }

    /// <summary>
    /// <c>POST import/{token}/merge</c> <c>{ "group": "7", "into": "5" }</c>: every file of group 7 into group 5, group 7 gone
    /// (<see cref="ImportService.MergeGroupsAsync"/>); answers the import. Not found for an import of somebody else, a conflict when it is not in review; invalid
    /// on <c>group</c> (no group of this import, or the same as <c>into</c>) or <c>into</c>. <c>version</c> as in <see cref="DecideImportAsync"/>.
    /// </summary>
    public static async Task<LibraryChange<ApiImport>> MergeImportAsync(AppDbContext db, long userId, string? token, JsonElement body, CancellationToken ct = default)
    {
        if (!Guid.TryParse(token, out var key) || await ImportService.GetAsync(db, userId, key, ct) is not { } view)
        {
            return LibraryChange<ApiImport>.Fail(ChangeStatus.NotFound);
        }

        if (view.State != ImportState.Review)
        {
            return LibraryChange<ApiImport>.Fail(ChangeStatus.Conflict, Text.T("Api.Error.ImportNotReview"));
        }

        if (Property(body, "group") is not { } from || IdOf(from) is not { } group)
        {
            return LibraryChange<ApiImport>.Fail(ChangeStatus.Invalid, Text.T("Import.Error.MoveGroup"), "group");
        }

        if (Property(body, "into") is not { } to || IdOf(to) is not { } into)
        {
            return LibraryChange<ApiImport>.Fail(ChangeStatus.Invalid, Text.T("Import.Error.MoveGroup"), "into");
        }

        return await AnswerAsync(db, userId, token, await ImportService.MergeGroupsAsync(db, userId, key, group, into, ct, VersionOf(body)), ct);
    }

    /// <summary>The version of the review an app changes (null: none sent; something else than a text is no version of any review).</summary>
    private static string? VersionOf(JsonElement body)
        => Property(body, "version") is { ValueKind: not JsonValueKind.Null } version ? version.ValueKind == JsonValueKind.String ? version.GetString() : version.GetRawText() : null;

    /// <summary>The import after a change of its groups, or the refusal of the change (a conflict answers the words of the API).</summary>
    private static async Task<LibraryChange<ApiImport>> AnswerAsync(AppDbContext db, long userId, string? token, LibraryChange<long> change, CancellationToken ct)
    {
        if (!change.Ok)
        {
            return LibraryChange<ApiImport>.Fail(change.Status, change is { Status: ChangeStatus.Conflict, Field: null } ? Text.T("Api.Error.ImportNotReview") : change.Message, change.Field);
        }

        return await ImportAsync(db, userId, token, ct) is { } answer ? LibraryChange<ApiImport>.Success(answer) : LibraryChange<ApiImport>.Fail(ChangeStatus.NotFound);
    }

    /// <summary>A property of a body by its name in any case (null: not there, or the body is no object; the first when it is named twice).</summary>
    private static JsonElement? Property(JsonElement body, string name)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in body.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }

    /// <summary>Cancels an import of the account that does not run and is not done (its uploads go); not found for somebody else's, a conflict otherwise.</summary>
    public static async Task<LibraryChange<bool>> CancelImportAsync(AppDbContext db, long userId, string? token, string dataDirectory, CancellationToken ct = default)
    {
        if (!Guid.TryParse(token, out var key) || await ImportService.GetAsync(db, userId, key, ct) is null)
        {
            return LibraryChange<bool>.Fail(ChangeStatus.NotFound);
        }

        return await ImportService.CancelAsync(db, userId, key, dataDirectory, ct)
            ? LibraryChange<bool>.Success(true)
            : LibraryChange<bool>.Fail(ChangeStatus.Conflict, Text.T("Api.Error.ImportRunning"));
    }

    /// <summary>The imports of the account, newest first (the page History).</summary>
    public static async Task<IReadOnlyList<ApiImportRow>> ImportHistoryAsync(AppDbContext db, long userId, CancellationToken ct = default)
        => (await ImportService.HistoryAsync(db, userId, HistoryTaken, ct)).Select(r => new ApiImportRow(r.Token.ToString("n"),
            r.Source == ImportSource.Upload ? Text.T("Import.Source.Upload") : r.SourceName ?? string.Empty, StateName(r.State), r.TotalCount, r.ImportedCount, r.SkippedCount,
            r.FailedCount, Utc(r.CreateDate), r.FinishedDate is { } finished ? Utc(finished) : null, r.Automatic,
            r.SourceStorageId is null ? null : r.SourcePath ?? string.Empty, r.TargetStorageId is { } library ? IdText(library) : null)).ToList();

    /// <summary>The field of a group of the review in an error: <c>group:&lt;id&gt;</c>.</summary>
    public static string GroupField(long groupId) => "group:" + IdText(groupId);

    private static ApiImportItem ToApi(ImportItemView i) => new(IdText(i.Id), i.FileName, i.Type == MediaType.Video ? "video" : "photo", i.TakenDate,
        GeoPlaces.Shown(i.City, i.Country).City,
        i.DuplicateOfMediaId is not null || i.DuplicateOfItemId is not null, i.State.ToString().ToLowerInvariant(), i.Error, i.Fate is { } fate ? FateText(fate) : null,
        i.Rule is { } reason ? new ApiImportRule(reason, InboxRules.ActionName(i.RuleAction ?? InboxRuleAction.Suggest), i.RuleDismissed) : null, i.HasThumb, i.LiveVideoId is not null);

    private static string FateText(ImportFate fate) => fate switch
    {
        ImportFate.Reject => "reject",
        ImportFate.Discard => "discard",
        ImportFate.Skip => "skip",
        _ => "import",
    };

    private static ImportFate? FateOf(string text) => text.Trim().ToLowerInvariant() switch
    {
        "import" => ImportFate.Import,
        "reject" => ImportFate.Reject,
        "discard" => ImportFate.Discard,
        "skip" => ImportFate.Skip,
        _ => null,
    };

    private static string StateName(ImportState state) => state.ToString().ToLowerInvariant();

    private static DateTimeOffset Utc(DateTime time) => new(DateTime.SpecifyKind(time, DateTimeKind.Utc));
}
