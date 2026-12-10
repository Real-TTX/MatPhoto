using System.Globalization;
using MatPhoto.Controls;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;
using Microsoft.AspNetCore.Mvc;

namespace MatPhoto.Pages.Import;

/// <summary>
/// The rules of the inbox of a library (docs/INBOX-RULES.md, step 3): a list of rules, each "when → then", applied in order. Everybody who sees the library sees
/// them; an Editor of the library or an administrator changes them (add, remove, move up, back to the default). The tab Import of a storage links here.
/// </summary>
public sealed class RulesModel(AppDbContext db, Services.Images.ImageModel model, Services.Images.ImageEmbeddingWorker worker) : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long Id { get; set; }

    [BindProperty] public List<RuleInput> Rules { get; set; } = [];

    public InboxRuleSet Set { get; private set; } = null!;

    /// <summary>The image model of the library (step 4): on, there, how far.</summary>
    public Services.Images.ImageModelState? Model { get; private set; }

    public sealed class RuleInput
    {
        public string Name { get; set; } = string.Empty;

        public bool Enabled { get; set; } = true;

        public List<string> Kinds { get; set; } = [];

        public string Sources { get; set; } = string.Empty;

        public string Cameras { get; set; } = string.Empty;

        public List<string> Aspects { get; set; } = [];

        public string From { get; set; } = string.Empty;

        public string To { get; set; } = string.Empty;

        public string Then { get; set; } = "suggest";

        /// <summary>"ähnlich wie abgelehnte Fotos": empty (no), loose, normal, strict.</summary>
        public string Similar { get; set; } = string.Empty;

        /// <summary>"Inhalt": words separated by commas.</summary>
        public string Contents { get; set; } = string.Empty;
    }

    public static List<Choice> SimilarOptions() => [new(string.Empty, Text.T("Inbox.Similar.off")), .. InboxRules.SimilarKinds.Select(k => new Choice(k, Text.T("Inbox.Similar." + k)))];

    public static List<Choice> ThenOptions() => [.. new[] { "suggest", "reject", "discard" }.Select(t => new Choice(t, Text.T("Inbox.Then." + t)))];

    public async Task<IActionResult> OnGetAsync()
    {
        if (await InboxRuleService.GetAsync(db, UserId, Id, HttpContext.RequestAborted) is not { } set)
        {
            return NotFound();
        }

        Set = set;
        Rules = [.. set.Rules.Select(Input)];
        Model = await Services.Images.ImageEmbeddings.StateAsync(db, model, UserId, Id, HttpContext.RequestAborted);
        return Page();
    }

    /// <summary>The switch of the image model of the library.</summary>
    public async Task<IActionResult> OnPostModelAsync(bool on)
    {
        var saved = await Services.Images.ImageEmbeddings.SetAsync(db, UserId, Id, on, HttpContext.RequestAborted);
        if (!saved.Ok)
        {
            return NotFound();
        }

        if (on)
        {
            worker.Wake();
        }

        Flash(Text.T("Inbox.Model.Saved"));
        return LocalRedirect($"/Import/Rules/{Id}");
    }

    public Task<IActionResult> OnPostAsync() => SaveAsync();

    public Task<IActionResult> OnPostAddAsync() => ShowAsync(rules => rules.Add(new RuleInput { Kinds = ["screenshots"] }));

    public Task<IActionResult> OnPostRemoveAsync(int index) => ShowAsync(rules =>
    {
        if (index >= 0 && index < rules.Count)
        {
            rules.RemoveAt(index);
        }
    });

    public Task<IActionResult> OnPostUpAsync(int index) => ShowAsync(rules =>
    {
        if (index > 0 && index < rules.Count)
        {
            (rules[index - 1], rules[index]) = (rules[index], rules[index - 1]);
        }
    });

    public async Task<IActionResult> OnPostResetAsync()
    {
        var saved = await InboxRuleService.SaveAsync(db, UserId, Id, null, HttpContext.RequestAborted);
        if (!saved.Ok)
        {
            return NotFound();
        }

        Flash(Text.T("Inbox.Saved"));
        return LocalRedirect($"/Import/Rules/{Id}");
    }

    /// <summary>A change of the list that is not saved yet (a rule added, removed, moved): the page again, with what was typed.</summary>
    private async Task<IActionResult> ShowAsync(Action<List<RuleInput>> change)
    {
        if (await InboxRuleService.GetAsync(db, UserId, Id, HttpContext.RequestAborted) is not { CanChange: true } set)
        {
            return NotFound();
        }

        Set = set;
        change(Rules);
        ModelState.Clear();
        Model = await Services.Images.ImageEmbeddings.StateAsync(db, model, UserId, Id, HttpContext.RequestAborted);
        return Page();
    }

    private async Task<IActionResult> SaveAsync()
    {
        if (await InboxRuleService.GetAsync(db, UserId, Id, HttpContext.RequestAborted) is not { CanChange: true } set)
        {
            return NotFound();
        }

        // the inputs as the JSON of the rules: one reader for the web, the API and ThixPhoto's file
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            rules = Rules.Select(r => new
            {
                name = r.Name ?? string.Empty,
                enabled = r.Enabled,
                when = new
                {
                    kinds = r.Kinds,
                    sources = Words(r.Sources),
                    cameras = Words(r.Cameras),
                    aspects = r.Aspects,
                    from = string.IsNullOrWhiteSpace(r.From) ? null : r.From.Trim(),
                    to = string.IsNullOrWhiteSpace(r.To) ? null : r.To.Trim(),
                    contents = Words(r.Contents),
                    similar = string.IsNullOrWhiteSpace(r.Similar) ? null : r.Similar,
                },
                then = r.Then,
            }),
        });
        var (rules, error, field) = InboxRules.Parse(json);
        if (rules is null)
        {
            Set = set;
            Model = await Services.Images.ImageEmbeddings.StateAsync(db, model, UserId, Id, HttpContext.RequestAborted);
            ModelState.AddModelError(FieldOf(field), error!);
            return Page();
        }

        await InboxRuleService.SaveAsync(db, UserId, Id, rules, HttpContext.RequestAborted);
        Flash(Text.T("Inbox.Saved"));
        return LocalRedirect($"/Import/Rules/{Id}");
    }

    private static List<string> Words(string? text) =>
        [.. (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    /// <summary><c>rules[2].when.kinds</c> → <c>Rules[2].Kinds</c> (the field of the page).</summary>
    private static string FieldOf(string? field)
    {
        if (field is null || !field.StartsWith("rules[", StringComparison.Ordinal) || field.IndexOf(']') is not (> 6 and var end))
        {
            return string.Empty;
        }

        var name = field[(end + 1)..].Split('.', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
        var property = name switch { "kinds" => "Kinds", "sources" => "Sources", "cameras" => "Cameras", "aspects" => "Aspects", "from" => "From", "to" => "To", "name" => "Name", "then" => "Then", "similar" => "Similar", "contents" => "Contents", _ => "Kinds" };
        return $"Rules[{field[6..end]}].{property}";
    }

    private static RuleInput Input(InboxRule rule) => new()
    {
        Name = rule.Name,
        Enabled = rule.Enabled,
        Kinds = [.. rule.Kinds],
        Sources = string.Join(", ", rule.Sources),
        Cameras = string.Join(", ", rule.Cameras),
        Aspects = [.. rule.Aspects],
        From = rule.From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
        To = rule.To?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
        Then = InboxRules.ActionName(rule.Then),
        Similar = rule.Similar ?? string.Empty,
        Contents = string.Join(", ", rule.Contents),
    };
}
