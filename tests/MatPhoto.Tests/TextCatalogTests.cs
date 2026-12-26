using System.Text.RegularExpressions;
using MatPhoto.Localization;

namespace MatPhoto.Tests;

/// <summary>The catalog of the interface texts: complete in English and German, one place per key, and every key the code asks for is there.</summary>
public sealed partial class TextCatalogTests
{
    [Fact]
    public void Every_key_has_english_and_german()
    {
        var missing = TextCatalog.Files()
            .Where(f => Languages.Codes.Any(code => !f.Texts.TryGetValue(code, out var text) || string.IsNullOrWhiteSpace(text)))
            .Select(f => $"{f.File}: {f.Key}")
            .ToList();
        Assert.Empty(missing);
    }

    [Fact]
    public void Every_key_lives_in_one_file()
    {
        var twice = TextCatalog.Files().GroupBy(f => f.Key).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.Empty(twice);
    }

    [Fact]
    public void Placeholders_are_the_same_in_both_languages()
    {
        var wrong = TextCatalog.Files()
            .Where(f => Placeholders(f.Texts["en"]) != Placeholders(f.Texts["de"]))
            .Select(f => f.Key)
            .ToList();
        Assert.Empty(wrong);
    }

    [Fact]
    public void Every_key_of_the_code_is_in_the_catalog()
    {
        var source = Path.Combine(FindRoot(), "src", "MatPhoto");
        var files = Directory.EnumerateFiles(source, "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".cshtml", StringComparison.Ordinal))
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains("matui", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}lib{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        var used = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (Match m in KeyRegex().Matches(text))
            {
                used.Add(m.Groups["key"].Value);
            }
        }

        var missing = used.Where(k => !k.EndsWith('.') && !TextCatalog.Entries.ContainsKey(k)).ToList();
        Assert.Empty(missing);
    }

    /// <summary>The scripts ask for their texts without the prefix: t('Grid.Selected') is the key Js.Grid.Selected.</summary>
    [Fact]
    public void Every_key_of_the_scripts_is_in_the_catalog()
    {
        var folder = Path.Combine(FindRoot(), "src", "MatPhoto", "wwwroot", "js");
        var used = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(folder, "*.js", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}lib{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            foreach (Match m in EditorKeyRegex().Matches(File.ReadAllText(file)))
            {
                used.Add("Js." + m.Groups["key"].Value);
            }
        }

        Assert.NotEmpty(used);
        var missing = used.Where(k => !k.EndsWith('.') && !TextCatalog.Entries.ContainsKey(k)).ToList();
        Assert.Empty(missing);
    }

    /// <summary>A text with a number (<c>Text.N</c>, <c>L.N</c>, <c>tn</c> of the scripts) has its singular: "1 Datei", never "1 Dateien".</summary>
    [Fact]
    public void Every_counted_key_has_its_singular()
    {
        var source = Path.Combine(FindRoot(), "src", "MatPhoto");
        var used = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(source, "*.*", SearchOption.AllDirectories)
                     .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".cshtml", StringComparison.Ordinal) || f.EndsWith(".js", StringComparison.Ordinal))
                                 && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                                 && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                                 && !f.Contains("matui", StringComparison.Ordinal)))
        {
            var script = file.EndsWith(".js", StringComparison.Ordinal);
            foreach (Match m in (script ? CountedScriptRegex() : CountedRegex()).Matches(File.ReadAllText(file)))
            {
                used.Add((script ? "Js." : string.Empty) + m.Groups["key"].Value);
            }
        }

        Assert.Contains("Import.Files", used);
        Assert.Contains("Js.Import.Skipped", used);
        var missing = used.Where(k => !TextCatalog.Entries.ContainsKey(k) || !TextCatalog.Entries.ContainsKey(k + ".One")).ToList();
        Assert.Empty(missing);
        Assert.Equal(("1 Datei", "2 Dateien", "1.234 Dateien"), Languages.In("de", () => (Text.N("Import.Files", 1), Text.N("Import.Files", 2), Text.N("Import.Files", 1234))));
        Assert.Equal(("1 still waiting", "1,234 still waiting"), Languages.In("en", () => (Text.N("Import.StillWaiting", 1), Text.N("Import.StillWaiting", 1234))));
    }

    [Theory]
    [InlineData("Errors.NotFound.Title")]
    [InlineData("Explore.Type.screenshots")]
    [InlineData("Viewer.Trait.LivePhoto")]
    [InlineData("Viewer.DateSource.Folder")]
    [InlineData("Viewer.Look.dramatic-sky")]
    [InlineData("Import.Reason.screenshots")]
    [InlineData("Import.State.Review")]
    [InlineData("Scan.Phase.indexing")]
    [InlineData("Storages.Kind.WebDav")]
    [InlineData("System.Tab.thumbnails")]
    [InlineData("Duplicates.Kind.similar")]
    [InlineData("Roles.Editor")]
    [InlineData("Activity.Action.import")]
    [InlineData("About.Channel.Nightly")]
    public void Keys_built_at_run_time_exist(string key) => Assert.True(TextCatalog.Entries.ContainsKey(key), key);

    [Fact]
    public void The_language_changes_the_text()
    {
        Assert.Equal("Favourites", Languages.In("en", () => Text.T("Favorites.Title")));
        Assert.Equal("Favoriten", Languages.In("de", () => Text.T("Favorites.Title")));
        Assert.Equal("Mindestens 10 Zeichen.", Languages.In("de", () => Text.T("Account.Password.Hint", 10)));
    }

    private static string Placeholders(string text)
        => string.Join(',', PlaceholderRegex().Matches(text).Select(m => m.Value).Distinct().Order(StringComparer.Ordinal));

    // L["Key"], L["Key", ...], Text.T("Key"), t('Js.Key'), and the keys written as plain strings in a ternary (L[x ? "A.B" : "C.D"]): every quoted Area.Thing of the catalog's areas
    [GeneratedRegex("""["'](?<key>(Common|Shell|Settings|Password|Admin|Account|Roles|About|Users|System|Lists|Landing|Errors|Connections|Activity|Storages|Data|Photos|Grid|Viewer|Explore|Favorites|Search|Duplicates|Trash|Albums|Import|Scan|Scans|Apps|Api|Marks|Devices|Js)\.[A-Za-z0-9.]+)["']""")]
    private static partial Regex KeyRegex();

    // the quoted keys of the areas of the scripts: t('Drive.Close'), t(x ? 'Drive.Moved' : 'Drive.Copied')
    [GeneratedRegex("""'(?<key>(Grid|Viewer|Lists|Albums|Import|Common)\.[A-Za-z0-9.-]+)'""")]
    private static partial Regex EditorKeyRegex();

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex PlaceholderRegex();

    // Text.N("Import.Files", n), L.N("Albums.Count", n)
    [GeneratedRegex("""\bN\("(?<key>[A-Za-z0-9.]+)"[,)]""")]
    private static partial Regex CountedRegex();

    // tn('Import.Skipped', n)
    [GeneratedRegex("""\btn\('(?<key>[A-Za-z0-9.]+)'[,)]""")]
    private static partial Regex CountedScriptRegex();

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MatPhoto.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("MatPhoto.slnx not found.");
    }
}
