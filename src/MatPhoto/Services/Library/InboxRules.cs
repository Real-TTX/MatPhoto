using System.Globalization;
using System.Text;
using System.Text.Json;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Accounts;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>What a rule of the inbox does with a file it fits (<c>then</c>).</summary>
public enum InboxRuleAction
{
    /// <summary>Into the group "Aufräumen?" of the review; the person decides (the automatic sorting imports it as usual).</summary>
    Suggest = 0,

    /// <summary>Imported, but rejected: into its album and out of the memories (the timer of the library counts).</summary>
    Reject = 1,

    /// <summary>Into the trash, never imported (a device never uploads it again).</summary>
    Discard = 2,
}

/// <summary>
/// A rule of the inbox of a library (docs/INBOX-RULES.md, step 3: the rules without AI): when a file fits every condition it names (a list fits when one of its
/// entries fits), <see cref="Then"/> happens. The rules of a library are applied in order; the first that fits wins. ThixPhoto keeps the same JSON in
/// <c>.thixphoto/inbox-rules.json</c>.
/// </summary>
public sealed record InboxRule
{
    /// <summary>The words the review shows as the reason ("Kassenzettel"); empty: the conditions say it.</summary>
    public string Name { get; init; } = string.Empty;

    public bool Enabled { get; init; } = true;

    /// <summary>MatPhoto's type kinds (<see cref="MediaScope.TypeKinds"/>): <c>screenshots</c>, <c>videos</c>, <c>selfies</c> …</summary>
    public IReadOnlyList<string> Kinds { get; init; } = [];

    /// <summary>Words of the folder the file came from (a folder of an upload, the folder of a device's backup), compared without the case.</summary>
    public IReadOnlyList<string> Sources { get; init; } = [];

    /// <summary>Words of the camera model, compared without the case.</summary>
    public IReadOnlyList<string> Cameras { get; init; } = [];

    /// <summary>The shapes (<see cref="InboxRules.AspectKinds"/>): <c>square</c>, <c>portrait</c>, <c>landscape</c>, <c>tall</c>, <c>wide</c>.</summary>
    public IReadOnlyList<string> Aspects { get; init; } = [];

    /// <summary>The first day it may have been taken on (inclusive).</summary>
    public DateOnly? From { get; init; }

    /// <summary>The last day it may have been taken on (inclusive).</summary>
    public DateOnly? To { get; init; }

    public InboxRuleAction Then { get; init; }

    /// <summary>
    /// Step 4: alike the photos rejected or discarded in this library (the image model): <c>loose</c>, <c>normal</c> or <c>strict</c> (<see cref="InboxRules.SimilarKinds"/>);
    /// null = no such condition.
    /// </summary>
    public string? Similar { get; init; }

    /// <summary>Step 4: words of what the picture shows (the image model: "Zähler", "Kassenzettel", "Typenschild"), German or English.</summary>
    public IReadOnlyList<string> Contents { get; init; } = [];

    /// <summary>The rule asks the image model (a file without an embedding fits none of it).</summary>
    public bool NeedsImageModel => Similar is not null || Contents.Count > 0;

    /// <summary>A rule needs at least one condition: one without would take every file.</summary>
    public bool HasCondition => Kinds.Count > 0 || Sources.Count > 0 || Cameras.Count > 0 || Aspects.Count > 0 || From is not null || To is not null || NeedsImageModel;
}

/// <summary>
/// What the image model needs to decide a rule of step 4 for the files of an import: the embeddings of the examples (photos of the library rejected, files of
/// its imports discarded), of the counter-examples (files taken back out of "Aufräumen?") and the model for the words.
/// </summary>
public sealed class InboxContext(IReadOnlyList<float[]> examples, IReadOnlyList<float[]> counters, Func<string, float[]>? words)
{
    /// <summary>The cosine a file must reach to the nearest example: <c>strict</c> 0.93, <c>normal</c> 0.90, <c>loose</c> 0.86 (a test of 10.12.2026: two
    /// different waterfalls 0.88, two receipts 0.99, two screenshots of one app 1.0).</summary>
    public static float Threshold(string strictness) => strictness switch { "strict" => 0.93f, "loose" => 0.86f, _ => 0.90f };

    /// <summary>The captions a word competes with: it fits when CLIP finds it more likely than all of them together (softmax with its scale 100).</summary>
    public static readonly string[] Neutral = ["ein Foto", "ein Foto von Menschen", "ein Foto einer Landschaft", "ein Foto eines Tieres", "ein Foto eines Gebäudes", "ein Foto von Essen"];

    public IReadOnlyList<float[]> Examples { get; } = examples;

    public IReadOnlyList<float[]> Counters { get; } = counters;

    /// <summary>Alike the examples: the nearest example at least the threshold and nearer than the nearest counter-example.</summary>
    public bool IsSimilar(float[] embedding, string strictness)
    {
        if (Examples.Count == 0)
        {
            return false;
        }

        var best = Examples.Max(e => Images.ImageModel.Cosine(embedding, e));
        var counter = Counters.Count == 0 ? -1f : Counters.Max(c => Images.ImageModel.Cosine(embedding, c));
        return best >= Threshold(strictness) && best > counter;
    }

    /// <summary>The picture shows one of the words: the word more likely than the neutral captions together (p ≥ 0.5 at CLIP's scale of 100).</summary>
    public bool Shows(float[] embedding, IReadOnlyList<string> contents)
    {
        if (words is null)
        {
            return false;
        }

        var neutral = Neutral.Sum(n => Math.Exp(100 * Images.ImageModel.Cosine(embedding, words(n))));
        return contents.Any(word =>
        {
            var score = Math.Exp(100 * Images.ImageModel.Cosine(embedding, words(word)));
            return score / (score + neutral) >= 0.5;
        });
    }
}

/// <summary>What a rule looks at of a file: its type, traits and date, whether it has a place, the folder it came from, the camera and its shape as shown.</summary>
public sealed record InboxFacts(MediaType Type, MediaTraits Traits, DateTime? Taken, DateSource DateSource, bool HasPlace, string Folder, string? Camera, int Width, int Height,
    float[]? Embedding = null)
{
    public static InboxFacts Of(ImportItem item) => new(item.Type, item.Traits, item.TakenDate, item.DateSource, item.Latitude is not null || item.City is not null,
        AlbumNames.ParentOf(item.SourcePath) is { Length: > 0 } parent ? $"{parent}/{item.SourceFolder}" : item.SourceFolder ?? string.Empty, item.CameraModel, item.Width,
        item.Height, item.ImageEmbedding);
}

/// <summary>
/// The rules of the inbox: their JSON (the API's and ThixPhoto's file, <see cref="Parse"/>/<see cref="ToJson"/>), which rule fits a file (<see cref="Match"/>)
/// and the words of its reason (<see cref="Reason"/>). A library without rules of its own has <see cref="Default"/>: screenshots are suggested.
/// </summary>
public static class InboxRules
{
    public const int MaxRules = 50;

    public const int MaxEntries = 20;

    public const int MaxText = 100;

    /// <summary>The shapes a rule may name, by the ratio of width to height as shown.</summary>
    public static readonly string[] AspectKinds = ["square", "portrait", "landscape", "tall", "wide"];

    /// <summary>The rules of a library that has none of its own: screenshots into "Aufräumen?".</summary>
    public static IReadOnlyList<InboxRule> Default { get; } = [new InboxRule { Kinds = ["screenshots"], Then = InboxRuleAction.Suggest }];

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    /// <summary>The rules of a library (its own, else <see cref="Default"/>; a stored text that cannot be read counts as none).</summary>
    public static IReadOnlyList<InboxRule> Of(Storage storage) => storage.InboxRules is { } json && Parse(json).Rules is { } rules ? rules : Default;

    /// <summary>The strictness of "ähnlich wie abgelehnte Fotos".</summary>
    public static readonly string[] SimilarKinds = ["loose", "normal", "strict"];

    /// <summary>The first enabled rule that fits the file (its place in the list and the rule), or null. A rule of the image model fits only with <paramref name="context"/>.</summary>
    public static (int Index, InboxRule Rule)? Match(IReadOnlyList<InboxRule> rules, InboxFacts facts, InboxContext? context = null)
    {
        for (var i = 0; i < rules.Count; i++)
        {
            if (rules[i].Enabled && rules[i].HasCondition && Fits(rules[i], facts, context))
            {
                return (i, rules[i]);
            }
        }

        return null;
    }

    public static bool Fits(InboxRule rule, InboxFacts facts, InboxContext? context = null)
    {
        if (rule.NeedsImageModel && (context is null || facts.Embedding is null))
        {
            return false;
        }

        if (rule.Similar is { } strictness && !context!.IsSimilar(facts.Embedding!, strictness))
        {
            return false;
        }

        if (rule.Contents.Count > 0 && !context!.Shows(facts.Embedding!, rule.Contents))
        {
            return false;
        }

        if (rule.Kinds.Count > 0 && !rule.Kinds.Any(kind => IsKind(kind, facts)))
        {
            return false;
        }

        if (rule.Sources.Count > 0 && !rule.Sources.Any(word => facts.Folder.Contains(word, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (rule.Cameras.Count > 0 && (facts.Camera is not { Length: > 0 } camera || !rule.Cameras.Any(word => camera.Contains(word, StringComparison.OrdinalIgnoreCase))))
        {
            return false;
        }

        if (rule.Aspects.Count > 0 && !rule.Aspects.Any(aspect => IsAspect(aspect, facts.Width, facts.Height)))
        {
            return false;
        }

        if (rule.From is not null || rule.To is not null)
        {
            if (facts.Taken is not { } taken || facts.DateSource == DateSource.FileDate)
            {
                return false;
            }

            var day = DateOnly.FromDateTime(taken);
            if ((rule.From is { } from && day < from) || (rule.To is { } to && day > to))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A type kind as Explore counts it (<see cref="LibraryService"/>'s scopes).</summary>
    public static bool IsKind(string kind, InboxFacts facts) => kind switch
    {
        "videos" => facts.Type == MediaType.Video,
        "screenshots" => (facts.Traits & MediaTraits.Screenshot) != 0,
        "selfies" => (facts.Traits & MediaTraits.Selfie) != 0,
        "panoramas" => (facts.Traits & MediaTraits.Panorama) != 0,
        "live" => (facts.Traits & MediaTraits.LivePhoto) != 0,
        "animated" => (facts.Traits & MediaTraits.Animated) != 0,
        "raw" => (facts.Traits & MediaTraits.Raw) != 0,
        "nodate" => facts.Taken is null || facts.DateSource == DateSource.FileDate,
        "noplace" => !facts.HasPlace && facts.Type == MediaType.Photo && (facts.Traits & MediaTraits.Screenshot) == 0,
        _ => false,
    };

    /// <summary>
    /// A shape by the ratio of width to height: <c>square</c> 0.9 to 1/0.9, <c>portrait</c> below 0.9, <c>landscape</c> above 1/0.9, <c>tall</c> 1:2 or taller
    /// (a phone's screenshot, a receipt), <c>wide</c> 2:1 or wider. A file of unknown size has none.
    /// </summary>
    public static bool IsAspect(string aspect, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        var ratio = (double)width / height;
        return aspect switch
        {
            "square" => ratio >= 0.9 && ratio <= 1 / 0.9,
            "portrait" => ratio < 0.9,
            "landscape" => ratio > 1 / 0.9,
            "tall" => ratio <= 0.5,
            "wide" => ratio >= 2,
            _ => false,
        };
    }

    /// <summary>The words of the reason of a rule: its name, else its conditions ("Bildschirmfotos · aus „WhatsApp“").</summary>
    public static string Reason(InboxRule rule)
    {
        if (rule.Name.Length > 0)
        {
            return rule.Name;
        }

        var parts = new List<string>();
        if (rule.Kinds.Count > 0)
        {
            parts.Add(string.Join(" / ", rule.Kinds.Select(k => Text.T("Explore.Type." + k))));
        }

        if (rule.Sources.Count > 0)
        {
            parts.Add(Text.T("Inbox.Reason.Source", string.Join(" / ", rule.Sources)));
        }

        if (rule.Cameras.Count > 0)
        {
            parts.Add(Text.T("Inbox.Reason.Camera", string.Join(" / ", rule.Cameras)));
        }

        if (rule.Aspects.Count > 0)
        {
            parts.Add(string.Join(" / ", rule.Aspects.Select(a => Text.T("Inbox.Aspect." + a))));
        }

        if (rule.Similar is { } strictness)
        {
            parts.Add(Text.T("Inbox.Reason.Similar." + strictness));
        }

        if (rule.Contents.Count > 0)
        {
            parts.Add(string.Join(" / ", rule.Contents));
        }

        if (rule.From is not null || rule.To is not null)
        {
            var culture = CultureInfo.CurrentUICulture;
            parts.Add(rule.From is { } from && rule.To is { } to ? $"{from.ToString("d", culture)} – {to.ToString("d", culture)}"
                : rule.From is { } start ? Text.T("Inbox.Reason.From", start.ToString("d", culture))
                : Text.T("Inbox.Reason.To", rule.To!.Value.ToString("d", culture)));
        }

        return string.Join(" · ", parts);
    }

    public static string ActionName(InboxRuleAction action) => action switch
    {
        InboxRuleAction.Reject => "reject",
        InboxRuleAction.Discard => "discard",
        _ => "suggest",
    };

    // ---- JSON ------------------------------------------------------------------------------------------------------------------------------

    /// <summary>The rules as their JSON: <c>{ "version": 1, "rules": [{ "name", "enabled", "when": { … }, "then" }] }</c> (only the conditions a rule has).</summary>
    public static string ToJson(IReadOnlyList<InboxRule> rules)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WritePropertyName("rules");
            WriteRules(writer, rules);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Writes the list of the rules (the API answers it inside its own object).</summary>
    public static void WriteRules(Utf8JsonWriter writer, IReadOnlyList<InboxRule> rules)
    {
        writer.WriteStartArray();
        foreach (var rule in rules)
        {
            writer.WriteStartObject();
            writer.WriteString("name", rule.Name);
            writer.WriteBoolean("enabled", rule.Enabled);
            writer.WritePropertyName("when");
            writer.WriteStartObject();
            Strings(writer, "kinds", rule.Kinds);
            Strings(writer, "sources", rule.Sources);
            Strings(writer, "cameras", rule.Cameras);
            Strings(writer, "aspects", rule.Aspects);
            Strings(writer, "contents", rule.Contents);
            if (rule.Similar is { } similar)
            {
                writer.WriteString("similar", similar);
            }

            if (rule.From is { } from)
            {
                writer.WriteString("from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            }

            if (rule.To is { } to)
            {
                writer.WriteString("to", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            }

            writer.WriteEndObject();
            writer.WriteString("then", ActionName(rule.Then));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void Strings(Utf8JsonWriter writer, string name, IReadOnlyList<string> values)
    {
        if (values.Count == 0)
        {
            return;
        }

        writer.WritePropertyName(name);
        writer.WriteStartArray();
        foreach (var value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    /// <summary>
    /// Reads the rules of their JSON: the whole file (<c>{ "rules": [...] }</c>) or the list alone. Answers the rules, or the first error in words and its field
    /// (<c>rules[2].when.kinds</c>): not JSON, more than <see cref="MaxRules"/> rules or <see cref="MaxEntries"/> entries, a text longer than
    /// <see cref="MaxText"/>, a kind, shape or action not known, a day not <c>YYYY-MM-DD</c> or after the last one, a rule without a condition. Unknown
    /// properties are left alone (a later version may add some).
    /// </summary>
    public static (IReadOnlyList<InboxRule>? Rules, string? Error, string? Field) Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            return Parse(document.RootElement);
        }
        catch (JsonException)
        {
            return (null, Text.T("Inbox.Error.Json"), "rules");
        }
    }

    public static (IReadOnlyList<InboxRule>? Rules, string? Error, string? Field) Parse(JsonElement root)
    {
        var list = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("rules", out var inner) ? inner : root;
        if (list.ValueKind != JsonValueKind.Array)
        {
            return (null, Text.T("Inbox.Error.Json"), "rules");
        }

        if (list.GetArrayLength() > MaxRules)
        {
            return (null, Text.T("Inbox.Error.TooMany", MaxRules), "rules");
        }

        var rules = new List<InboxRule>();
        var index = 0;
        foreach (var element in list.EnumerateArray())
        {
            var field = $"rules[{index}]";
            if (element.ValueKind != JsonValueKind.Object)
            {
                return (null, Text.T("Inbox.Error.Json"), field);
            }

            var name = string.Empty;
            if (element.TryGetProperty("name", out var nameElement) && nameElement.ValueKind != JsonValueKind.Null)
            {
                if (nameElement.ValueKind != JsonValueKind.String || (name = nameElement.GetString()!.Trim()).Length > MaxText)
                {
                    return (null, Text.T("Inbox.Error.Text", MaxText), field + ".name");
                }
            }

            var enabled = true;
            if (element.TryGetProperty("enabled", out var enabledElement) && enabledElement.ValueKind != JsonValueKind.Null)
            {
                if (enabledElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return (null, Text.T("Inbox.Error.Json"), field + ".enabled");
                }

                enabled = enabledElement.GetBoolean();
            }

            if (!element.TryGetProperty("then", out var thenElement) || thenElement.ValueKind != JsonValueKind.String
                || ActionOf(thenElement.GetString()) is not { } then)
            {
                return (null, Text.T("Inbox.Error.Then"), field + ".then");
            }

            var when = element.TryGetProperty("when", out var whenElement) && whenElement.ValueKind == JsonValueKind.Object ? whenElement : default;
            var rule = new InboxRule { Name = name, Enabled = enabled, Then = then };
            if (when.ValueKind == JsonValueKind.Object)
            {
                foreach (var (key, allowed) in new (string, string[]?)[] { ("kinds", MediaScope.TypeKinds), ("sources", null), ("cameras", null), ("aspects", AspectKinds), ("contents", null) })
                {
                    var (values, error) = ReadStrings(when, key, allowed);
                    if (error is not null)
                    {
                        return (null, error, $"{field}.when.{key}");
                    }

                    rule = key switch
                    {
                        "kinds" => rule with { Kinds = values },
                        "sources" => rule with { Sources = values },
                        "cameras" => rule with { Cameras = values },
                        "aspects" => rule with { Aspects = values },
                        _ => rule with { Contents = values },
                    };
                }

                if (when.TryGetProperty("similar", out var similar) && similar.ValueKind != JsonValueKind.Null)
                {
                    if (similar.ValueKind != JsonValueKind.String || !SimilarKinds.Contains(similar.GetString()))
                    {
                        return (null, Text.T("Inbox.Error.Similar"), field + ".when.similar");
                    }

                    rule = rule with { Similar = similar.GetString() };
                }

                foreach (var key in new[] { "from", "to" })
                {
                    if (when.TryGetProperty(key, out var day) && day.ValueKind != JsonValueKind.Null)
                    {
                        if (day.ValueKind != JsonValueKind.String
                            || !DateOnly.TryParseExact(day.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
                        {
                            return (null, Text.T("Inbox.Error.Date"), $"{field}.when.{key}");
                        }

                        rule = key == "from" ? rule with { From = value } : rule with { To = value };
                    }
                }
            }

            if (rule.From is { } first && rule.To is { } last && first > last)
            {
                return (null, Text.T("Inbox.Error.Range"), field + ".when.to");
            }

            if (!rule.HasCondition)
            {
                return (null, Text.T("Inbox.Error.Empty"), field + ".when");
            }

            rules.Add(rule);
            index++;
        }

        return (rules, null, null);
    }

    public static InboxRuleAction? ActionOf(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "suggest" => InboxRuleAction.Suggest,
        "reject" => InboxRuleAction.Reject,
        "discard" => InboxRuleAction.Discard,
        _ => null,
    };

    private static (IReadOnlyList<string> Values, string? Error) ReadStrings(JsonElement when, string key, string[]? allowed)
    {
        if (!when.TryGetProperty(key, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return ([], null);
        }

        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() > MaxEntries)
        {
            return ([], Text.T("Inbox.Error.List", MaxEntries));
        }

        var values = new List<string>();
        foreach (var entry in element.EnumerateArray())
        {
            var value = entry.ValueKind == JsonValueKind.String ? entry.GetString()!.Trim() : null;
            if (value is null || value.Length == 0 || value.Length > MaxText)
            {
                return ([], Text.T("Inbox.Error.Text", MaxText));
            }

            if (allowed is not null && !allowed.Contains(value))
            {
                return ([], Text.T(key == "kinds" ? "Inbox.Error.Kind" : "Inbox.Error.Aspect", value));
            }

            if (!values.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                values.Add(value);
            }
        }

        return (values, null);
    }
}

/// <summary>The rules of a library as a person sees them: its own (<see cref="Custom"/>) or the default, and whether they may change them.</summary>
public sealed record InboxRuleSet(long StorageId, string Name, IReadOnlyList<InboxRule> Rules, bool Custom, bool CanChange);

/// <summary>Reads and saves the rules of the inbox of a library (web and API): to read them a person sees the library, to change them they are its Editor or an administrator.</summary>
public static class InboxRuleService
{
    /// <summary>The rules of a library the person sees; null when it is none or they may not see it (404).</summary>
    public static async Task<InboxRuleSet?> GetAsync(AppDbContext db, long userId, long storageId, CancellationToken ct = default)
    {
        var admin = await UserAdmin.IsAdminAsync(db, userId, ct);
        var found = await StorageAccess.FindAsync(db, userId, storageId, ct: ct);
        var storage = found?.Storage ?? (admin ? await db.Storages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == storageId, ct) : null);
        if (storage is null || !storage.IsLibrary)
        {
            return null;
        }

        var canChange = !storage.IsReadOnly && (admin || found?.Role >= AccessRole.Editor);
        return new InboxRuleSet(storage.Id, storage.Name, InboxRules.Of(storage), storage.InboxRules is not null, canChange);
    }

    /// <summary>
    /// Saves the rules of a library (null: back to the default). Not found when the person does not see it; forbidden when they may not change it (a Viewer, a
    /// read-only library).
    /// </summary>
    public static async Task<LibraryChange<InboxRuleSet>> SaveAsync(AppDbContext db, long userId, long storageId, IReadOnlyList<InboxRule>? rules, CancellationToken ct = default)
    {
        if (await GetAsync(db, userId, storageId, ct) is not { } current)
        {
            return LibraryChange<InboxRuleSet>.Fail(ChangeStatus.NotFound);
        }

        if (!current.CanChange)
        {
            return LibraryChange<InboxRuleSet>.Fail(ChangeStatus.Forbidden, Text.T("Inbox.Error.Forbidden"));
        }

        var storage = await db.Storages.FirstAsync(s => s.Id == storageId, ct);
        storage.InboxRules = rules is null ? null : InboxRules.ToJson(rules);
        ActivityLog.Add(db, userId, "setting", Text.T("Inbox.Title"), rules is null ? $"{storage.Name}: default" : $"{storage.Name}: {rules.Count} rules", storageId: storage.Id);
        await db.SaveChangesAsync(ct);
        return LibraryChange<InboxRuleSet>.Success(current with { Rules = rules ?? InboxRules.Default, Custom = rules is not null });
    }
}
