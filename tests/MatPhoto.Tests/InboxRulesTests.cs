using MatPhoto.Data;
using MatPhoto.Services.Library;

namespace MatPhoto.Tests;

/// <summary>The rules of the inbox (docs/INBOX-RULES.md, step 3): their JSON – the same as ThixPhoto's .thixphoto/inbox-rules.json –, which rule fits a file, the reasons.</summary>
public sealed class InboxRulesTests
{
    private static InboxFacts Photo(int width = 4000, int height = 3000, MediaTraits traits = MediaTraits.None, string folder = "Imports/Backup Anna iPhone/2026/2026.12",
        string? camera = "iPhone 17 Pro", DateTime? taken = null, MediaType type = MediaType.Photo, bool place = true) =>
        new(type, traits, taken ?? new DateTime(2026, 12, 1, 10, 0, 0), DateSource.Exif, place, folder, camera, width, height);

    [Fact]
    public void The_json_is_read_and_written_the_same_way_both_ways()
    {
        const string json = """
            { "version": 1, "rules": [
              { "name": "Kassenzettel", "enabled": true, "when": { "aspects": ["tall"], "sources": ["WhatsApp"] }, "then": "discard" },
              { "when": { "kinds": ["screenshots", "videos"], "cameras": ["Nokia"], "from": "2026-01-01", "to": "2026-03-31" }, "then": "reject", "future": 1 }
            ] }
            """;
        var (rules, error, _) = InboxRules.Parse(json);
        Assert.Null(error);
        Assert.Equal(2, rules!.Count);
        Assert.Equal(("Kassenzettel", InboxRuleAction.Discard, true), (rules[0].Name, rules[0].Then, rules[0].Enabled));
        Assert.Equal(["tall"], rules[0].Aspects);
        Assert.Equal((new DateOnly(2026, 1, 1), new DateOnly(2026, 3, 31)), (rules[1].From!.Value, rules[1].To!.Value));
        var again = InboxRules.Parse(InboxRules.ToJson(rules)).Rules!;
        Assert.Equal(InboxRules.ToJson(rules), InboxRules.ToJson(again));
        Assert.Contains("\"then\": \"discard\"", InboxRules.ToJson(rules));

        // the list alone is read too (the API's body without its object)
        Assert.Single(InboxRules.Parse("""[{"when":{"kinds":["raw"]},"then":"suggest"}]""").Rules!);
    }

    [Theory]
    [InlineData("""{"rules":{}}""", "rules")]
    [InlineData("""not json""", "rules")]
    [InlineData("""{"rules":[{"when":{"kinds":["receipts"]},"then":"reject"}]}""", "rules[0].when.kinds")]
    [InlineData("""{"rules":[{"when":{"aspects":["round"]},"then":"reject"}]}""", "rules[0].when.aspects")]
    [InlineData("""{"rules":[{"when":{"sources":[""]},"then":"reject"}]}""", "rules[0].when.sources")]
    [InlineData("""{"rules":[{"when":{"cameras":"Nokia"},"then":"reject"}]}""", "rules[0].when.cameras")]
    [InlineData("""{"rules":[{"when":{"from":"1.1.2026"},"then":"reject"}]}""", "rules[0].when.from")]
    [InlineData("""{"rules":[{"when":{"from":"2026-02-01","to":"2026-01-01"},"then":"reject"}]}""", "rules[0].when.to")]
    [InlineData("""{"rules":[{"when":{},"then":"reject"}]}""", "rules[0].when")]
    [InlineData("""{"rules":[{"then":"reject"}]}""", "rules[0].when")]
    [InlineData("""{"rules":[{"when":{"kinds":["raw"]},"then":"keep"}]}""", "rules[0].then")]
    [InlineData("""{"rules":[{"when":{"kinds":["raw"]}}]}""", "rules[0].then")]
    [InlineData("""{"rules":[{"when":{"kinds":["raw"]},"then":"reject","enabled":"yes"}]}""", "rules[0].enabled")]
    [InlineData("""{"rules":[{"when":{"kinds":["raw"]},"then":"reject"},{"name":7,"when":{"kinds":["raw"]},"then":"reject"}]}""", "rules[1].name")]
    public void A_rule_that_cannot_be_read_is_refused_on_its_field(string json, string field)
    {
        var (rules, error, at) = InboxRules.Parse(json);
        Assert.Null(rules);
        Assert.NotNull(error);
        Assert.Equal(field, at);
    }

    [Fact]
    public void Too_many_rules_or_entries_are_refused()
    {
        var many = "[" + string.Join(',', Enumerable.Repeat("""{"when":{"kinds":["raw"]},"then":"reject"}""", InboxRules.MaxRules + 1)) + "]";
        Assert.Equal("rules", InboxRules.Parse(many).Field);
        var words = string.Join(',', Enumerable.Range(0, InboxRules.MaxEntries + 1).Select(i => $"\"w{i}\""));
        Assert.Equal("rules[0].when.sources", InboxRules.Parse($$"""[{"when":{"sources":[{{words}}]},"then":"reject"}]""").Field);
        Assert.Equal("rules[0].name", InboxRules.Parse($$"""[{"name":"{{new string('a', 101)}}","when":{"kinds":["raw"]},"then":"reject"}]""").Field);
    }

    [Fact]
    public void The_first_enabled_rule_that_fits_wins()
    {
        IReadOnlyList<InboxRule> rules =
        [
            new() { Kinds = ["videos"], Then = InboxRuleAction.Discard, Enabled = false },
            new() { Kinds = ["screenshots"], Then = InboxRuleAction.Suggest },
            new() { Sources = ["whatsapp"], Then = InboxRuleAction.Reject },
            new() { Sources = ["WhatsApp"], Aspects = ["tall"], Then = InboxRuleAction.Discard },
        ];
        Assert.Null(InboxRules.Match(rules, Photo(type: MediaType.Video)));
        Assert.Equal(1, InboxRules.Match(rules, Photo(traits: MediaTraits.Screenshot, folder: "Imports/x/WhatsApp Images"))!.Value.Index);
        Assert.Equal(2, InboxRules.Match(rules, Photo(1000, 2400, folder: "Imports/2026.12.10 Anna Web/WhatsApp Images"))!.Value.Index);
        Assert.Equal(1, InboxRules.Match([rules[0], rules[3]], Photo(1000, 2400, folder: "x/WhatsApp Images"))!.Value.Index);
        Assert.Null(InboxRules.Match(rules, Photo()));
        Assert.Null(InboxRules.Match([new InboxRule { Then = InboxRuleAction.Reject }], Photo()));
    }

    [Fact]
    public void Every_condition_must_fit_and_a_list_fits_with_one_entry()
    {
        var rule = new InboxRule { Kinds = ["screenshots", "selfies"], Cameras = ["iphone"], Aspects = ["portrait", "square"], From = new DateOnly(2026, 12, 1), To = new DateOnly(2026, 12, 31) };
        Assert.True(InboxRules.Fits(rule, Photo(1179, 2556, MediaTraits.Screenshot)));
        Assert.True(InboxRules.Fits(rule, Photo(3000, 3000, MediaTraits.Selfie)));
        Assert.False(InboxRules.Fits(rule, Photo(4000, 3000, MediaTraits.Selfie))); // landscape
        Assert.False(InboxRules.Fits(rule, Photo(3000, 3000, MediaTraits.Selfie, camera: null))); // no camera
        Assert.False(InboxRules.Fits(rule, Photo(3000, 3000, MediaTraits.Selfie, taken: new DateTime(2026, 11, 30, 23, 0, 0))));
        Assert.True(InboxRules.Fits(rule, Photo(3000, 3000, MediaTraits.Selfie, taken: new DateTime(2026, 12, 31, 23, 59, 0))));
        Assert.False(InboxRules.Fits(rule, Photo(3000, 3000, MediaTraits.Selfie) with { DateSource = DateSource.FileDate })); // a date of the file is no date
    }

    [Theory]
    [InlineData("square", 1000, 1000, true)]
    [InlineData("square", 1000, 1110, true)]
    [InlineData("square", 1000, 1200, false)]
    [InlineData("portrait", 3000, 4000, true)]
    [InlineData("landscape", 4000, 3000, true)]
    [InlineData("tall", 1000, 2000, true)]
    [InlineData("tall", 1179, 2556, true)]
    [InlineData("tall", 3000, 4000, false)]
    [InlineData("wide", 8000, 2000, true)]
    [InlineData("wide", 4000, 3000, false)]
    [InlineData("portrait", 0, 0, false)]
    public void The_shapes_go_by_the_ratio_as_shown(string aspect, int width, int height, bool fits) =>
        Assert.Equal(fits, InboxRules.IsAspect(aspect, width, height));

    [Fact]
    public void The_kinds_are_those_of_explore()
    {
        Assert.True(InboxRules.IsKind("nodate", Photo() with { DateSource = DateSource.FileDate }));
        Assert.True(InboxRules.IsKind("noplace", Photo(place: false)));
        Assert.False(InboxRules.IsKind("noplace", Photo(place: false, traits: MediaTraits.Screenshot)));
        Assert.True(InboxRules.IsKind("live", Photo(traits: MediaTraits.LivePhoto)));
        Assert.True(InboxRules.IsKind("raw", Photo(traits: MediaTraits.Raw)));
        Assert.All(MediaScope.TypeKinds, kind => Assert.Null(InboxRules.Parse($$"""[{"when":{"kinds":["{{kind}}"]},"then":"suggest"}]""").Error));
    }

    [Fact]
    public void The_default_suggests_screenshots_and_a_library_keeps_its_own()
    {
        var storage = new Storage();
        Assert.Equal(InboxRules.Default, InboxRules.Of(storage));
        Assert.Equal(InboxRuleAction.Suggest, InboxRules.Match(InboxRules.Of(storage), Photo(traits: MediaTraits.Screenshot))!.Value.Rule.Then);
        storage.InboxRules = """{"version":1,"rules":[]}""";
        Assert.Empty(InboxRules.Of(storage));
        storage.InboxRules = "broken";
        Assert.Equal(InboxRules.Default, InboxRules.Of(storage));
    }

    [Fact]
    public void The_reason_is_the_name_or_the_conditions()
    {
        Assert.Equal("Kassenzettel", InboxRules.Reason(new InboxRule { Name = "Kassenzettel", Aspects = ["tall"] }));
        var reason = InboxRules.Reason(new InboxRule { Kinds = ["screenshots"], Sources = ["WhatsApp"] });
        Assert.Contains("WhatsApp", reason);
        Assert.Contains(" · ", reason);
    }

    [Fact]
    public void The_rules_give_files_of_the_suggestion_their_fate()
    {
        var items = new List<ImportItem>
        {
            new() { Id = 1, ImportGroupId = 1, State = ImportItemState.Ready, Traits = MediaTraits.Screenshot, Width = 1179, Height = 2556, FileName = "a" },
            new() { Id = 2, ImportGroupId = 1, State = ImportItemState.Ready, Width = 1000, Height = 2400, SourcePath = "Imports/x/WhatsApp Images/b.jpg", FileName = "b" },
            new() { Id = 3, ImportGroupId = 1, State = ImportItemState.Ready, Width = 4000, Height = 3000, FileName = "c" },
            new() { Id = 4, ImportGroupId = null, State = ImportItemState.Ready, Traits = MediaTraits.Screenshot, DuplicateOfMediaId = 9, FileName = "d" },
        };
        IReadOnlyList<InboxRule> rules = [new() { Kinds = ["screenshots"] }, new() { Sources = ["WhatsApp"], Then = InboxRuleAction.Discard }];
        Assert.Equal(2, ImportService.ApplyRules(items, rules));
        Assert.Equal([(0, null), (1, ImportFate.Discard), (null, null), (null, null)], items.Select(i => (i.RuleIndex, i.Fate)));
        Assert.Equal(ImportFate.Discard, ImportService.FateOf(items[1], new ImportGroup { Fate = ImportFate.Reject }));
        Assert.Equal(ImportFate.Reject, ImportService.FateOf(items[0], new ImportGroup { Fate = ImportFate.Reject }));
    }
}
