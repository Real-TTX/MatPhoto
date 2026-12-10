using System.Globalization;
using System.Text.Json;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;

namespace MatPhoto.Services.Apps;

// The rules of the inbox of a library (docs/INBOX-RULES.md, step 3), the shapes on the wire: the JSON ThixPhoto keeps in .thixphoto/inbox-rules.json.

/// <summary>The rules of a library: <c>custom</c> false = it has none of its own (the default is answered), <c>canChange</c>: the account may save them.</summary>
public sealed record ApiInboxRules(int Version, IReadOnlyList<ApiInboxRule> Rules, bool Custom, bool CanChange);

/// <summary>One rule: when every condition it names fits (a list when one of its entries does), <c>then</c> (<c>suggest</c>, <c>reject</c>, <c>discard</c>).</summary>
public sealed record ApiInboxRule(string Name, bool Enabled, ApiInboxWhen When, string Then);

/// <summary>The conditions of a rule (empty lists and null days name none).</summary>
public sealed record ApiInboxWhen(IReadOnlyList<string> Kinds, IReadOnlyList<string> Sources, IReadOnlyList<string> Cameras, IReadOnlyList<string> Aspects, string? From,
    string? To);

public static partial class AppLibrary
{
    /// <summary>The rules of the inbox of a library the account sees (null: 404).</summary>
    public static async Task<ApiInboxRules?> InboxRulesAsync(AppDbContext db, long userId, long storageId, CancellationToken ct = default)
        => await InboxRuleService.GetAsync(db, userId, storageId, ct) is { } set ? ToApi(set) : null;

    /// <summary>
    /// Saves the rules of a library from the body <c>{ "rules": [...] }</c> (<c>"rules": null</c>: back to the default): 400 with the first error and its field
    /// (<c>rules[2].when.kinds</c>), 403 for a Viewer or a read-only library, 404 for a library the account does not see.
    /// </summary>
    public static async Task<LibraryChange<ApiInboxRules>> SaveInboxRulesAsync(AppDbContext db, long userId, long storageId, JsonElement body, CancellationToken ct = default)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("rules", out var list))
        {
            return LibraryChange<ApiInboxRules>.Fail(ChangeStatus.Invalid, Text.T("Inbox.Error.Json"), "rules");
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
        return saved.Ok ? LibraryChange<ApiInboxRules>.Success(ToApi(saved.Value!)) : LibraryChange<ApiInboxRules>.Fail(saved.Status, saved.Message, saved.Field);
    }

    private static ApiInboxRules ToApi(InboxRuleSet set) => new(1, set.Rules.Select(r => new ApiInboxRule(r.Name, r.Enabled,
        new ApiInboxWhen(r.Kinds, r.Sources, r.Cameras, r.Aspects, r.From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            r.To?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), InboxRules.ActionName(r.Then))).ToList(), set.Custom, set.CanChange);
}
