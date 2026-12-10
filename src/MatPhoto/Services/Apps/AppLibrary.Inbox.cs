using System.Globalization;
using System.Text.Json;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;

namespace MatPhoto.Services.Apps;

// The rules of the inbox of a library (docs/INBOX-RULES.md, step 3), the shapes on the wire: the JSON ThixPhoto keeps in .thixphoto/inbox-rules.json.

/// <summary>The rules of a library: <c>custom</c> false = it has none of its own (the default is answered), <c>canChange</c>: the account may save them.</summary>
public sealed record ApiInboxRules(int Version, IReadOnlyList<ApiInboxRule> Rules, bool Custom, bool CanChange, ApiImageModel? ImageModel = null);

/// <summary>The image model of the library (step 4): switched on, installed on the server, how many of its photos it has looked at.</summary>
public sealed record ApiImageModel(bool Enabled, bool Available, int Done, int Total);

/// <summary>One rule: when every condition it names fits (a list when one of its entries does), <c>then</c> (<c>suggest</c>, <c>reject</c>, <c>discard</c>).</summary>
public sealed record ApiInboxRule(string Name, bool Enabled, ApiInboxWhen When, string Then);

/// <summary>The conditions of a rule (empty lists and null days name none).</summary>
public sealed record ApiInboxWhen(IReadOnlyList<string> Kinds, IReadOnlyList<string> Sources, IReadOnlyList<string> Cameras, IReadOnlyList<string> Aspects, string? From,
    string? To, IReadOnlyList<string>? Contents = null, string? Similar = null);

public static partial class AppLibrary
{
    /// <summary>The rules of the inbox of a library the account sees (null: 404).</summary>
    public static async Task<ApiInboxRules?> InboxRulesAsync(AppDbContext db, Images.ImageModel model, long userId, long storageId, CancellationToken ct = default)
        => await InboxRuleService.GetAsync(db, userId, storageId, ct) is { } set ? ToApi(set) with { ImageModel = await ModelOfAsync(db, model, userId, storageId, ct) } : null;

    private static async Task<ApiImageModel?> ModelOfAsync(AppDbContext db, Images.ImageModel model, long userId, long storageId, CancellationToken ct)
        => await Images.ImageEmbeddings.StateAsync(db, model, userId, storageId, ct) is { } state ? new ApiImageModel(state.Enabled, state.Available, state.Done, state.Total) : null;

    /// <summary>
    /// Saves the rules of a library from the body <c>{ "rules": [...] }</c> (<c>"rules": null</c>: back to the default): 400 with the first error and its field
    /// (<c>rules[2].when.kinds</c>), 403 for a Viewer or a read-only library, 404 for a library the account does not see.
    /// </summary>
    public static async Task<LibraryChange<ApiInboxRules>> SaveInboxRulesAsync(AppDbContext db, Images.ImageModel model, long userId, long storageId, JsonElement body,
        CancellationToken ct = default)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return LibraryChange<ApiInboxRules>.Fail(ChangeStatus.Invalid, Text.T("Inbox.Error.Json"), "rules");
        }

        // the switch of the image model (step 4), alone or with the rules
        if (body.TryGetProperty("imageModel", out var switched) && switched.ValueKind != JsonValueKind.Null)
        {
            if (switched.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return LibraryChange<ApiInboxRules>.Fail(ChangeStatus.Invalid, Text.T("Inbox.Error.Json"), "imageModel");
            }

            var set = await Images.ImageEmbeddings.SetAsync(db, userId, storageId, switched.GetBoolean(), ct);
            if (!set.Ok)
            {
                return LibraryChange<ApiInboxRules>.Fail(set.Status, set.Message, set.Field);
            }
        }

        if (!body.TryGetProperty("rules", out var list))
        {
            return body.TryGetProperty("imageModel", out _) && await InboxRulesAsync(db, model, userId, storageId, ct) is { } current
                ? LibraryChange<ApiInboxRules>.Success(current)
                : LibraryChange<ApiInboxRules>.Fail(ChangeStatus.Invalid, Text.T("Inbox.Error.Json"), "rules");
        }

        IReadOnlyList<InboxRule>? rules = null;
        if (list.ValueKind != JsonValueKind.Null)
        {
            var (parsed, error, field) = InboxRules.Parse(list);
            if (parsed is null)
            {
                return LibraryChange<ApiInboxRules>.Fail(ChangeStatus.Invalid, error, field);
            }

            rules = parsed;
        }

        var saved = await InboxRuleService.SaveAsync(db, userId, storageId, rules, ct);
        return saved.Ok
            ? LibraryChange<ApiInboxRules>.Success(ToApi(saved.Value!) with { ImageModel = await ModelOfAsync(db, model, userId, storageId, ct) })
            : LibraryChange<ApiInboxRules>.Fail(saved.Status, saved.Message, saved.Field);
    }

    private static ApiInboxRules ToApi(InboxRuleSet set) => new(1, set.Rules.Select(r => new ApiInboxRule(r.Name, r.Enabled,
        new ApiInboxWhen(r.Kinds, r.Sources, r.Cameras, r.Aspects, r.From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            r.To?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), r.Contents, r.Similar), InboxRules.ActionName(r.Then))).ToList(), set.Custom, set.CanChange);
}
