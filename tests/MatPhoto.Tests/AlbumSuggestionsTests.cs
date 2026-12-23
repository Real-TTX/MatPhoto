using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Library;

namespace MatPhoto.Tests;

/// <summary>The albums an import suggests for the backup of a phone (<see cref="AlbumSuggestions"/>), without a database.</summary>
public sealed class AlbumSuggestionsTests
{
    private sealed record Spot(string? City, string? Country, double? Lat, double? Lon);

    private static readonly Spot Home = new("Hamburg", "Germany", 53.5511, 9.9937);
    private static readonly Spot Near = new("Ahrensburg", "Germany", 53.6741, 10.2256); // about 20 km from home
    private static readonly Spot Siena = new("Siena", "Italy", 43.3188, 11.3308);
    private static readonly Spot Florence = new("Florence", "Italy", 43.7696, 11.2558);
    private static readonly Spot Pisa = new("Pisa", "Italy", 43.7167, 10.4);
    private static readonly Spot Rome = new("Rome", "Italy", 41.8919, 12.5113);
    private static readonly Spot Nowhere = new(null, null, null, null);

    private readonly LibraryOptions _options = new(null, ".cache", 480, 2048, 82, "yyyy.MM.dd", 8, 50, 6, 0);
    private readonly List<ImportItem> _items = [];
    private readonly List<Sight> _around = [];
    private readonly List<KnownAlbum> _albums = [];

    private List<ImportItem> Add(int month, int day, Spot spot, int count = 1, MediaTraits traits = MediaTraits.None, int hour = 12, int year = 2026)
    {
        var added = Enumerable.Range(0, count).Select(i => new ImportItem
        {
            Id = _items.Count + i + 1, State = ImportItemState.Ready, Type = MediaType.Photo, Traits = traits, DateSource = DateSource.Exif,
            FileName = $"IMG_{_items.Count + i + 1:0000}.HEIC", SourcePath = $"Imports/Backup/{year}/{year}.{month:00}/IMG_{_items.Count + i + 1:0000}.HEIC",
            TakenDate = new DateTime(year, month, day, hour, 0, 0).AddMinutes(i), City = spot.City, Country = spot.Country, Latitude = spot.Lat, Longitude = spot.Lon,
        }).ToList();
        _items.AddRange(added);
        return added;
    }

    /// <summary>The library knows where home is: a photo every third day of the year.</summary>
    private void LiveInHamburg()
    {
        for (var day = new DateOnly(2026, 1, 1); day.Year == 2026; day = day.AddDays(3))
        {
            _around.Add(new Sight(day, Home.Lat, Home.Lon));
        }
    }

    private KnownAlbum Album(string path, DateOnly? date, params (int Month, int Day, Spot Spot)[] photos)
    {
        var album = new KnownAlbum(_albums.Count + 1, path, AlbumNames.FolderName(path), date,
            [.. photos.Select(p => new Sight(new DateOnly(2026, p.Month, p.Day), p.Spot.Lat, p.Spot.Lon))]);
        _albums.Add(album);
        return album;
    }

    private List<(ImportGroup Group, List<ImportItem> Items)> Suggest(bool device = true, string language = "de", string target = "", LibraryOptions? options = null)
        => Languages.In(language, () => AlbumSuggestions.Suggest(_items, AlbumSuggestions.Mark(_items), device, options ?? _options, new DateOnly(2026, 12, 24), _around, _albums, target));

    private static IEnumerable<string> Show(List<(ImportGroup Group, List<ImportItem> Items)> groups)
        => groups.Select(g => $"{g.Group.Position} {g.Group.Reason} {g.Group.Name} {g.Group.ItemCount}" + (g.Group.ExistingAlbumId is { } id ? $" -> {id}" : ""));

    [Fact]
    public void A_phone_gets_its_trips_its_big_days_and_the_rest_of_each_month()
    {
        LiveInHamburg();
        Add(7, 3, Home, 4);
        Add(7, 12, Siena, 6);
        Add(7, 13, Florence, 6);
        Add(7, 16, Pisa, 3); // two days without photos before it
        Add(7, 20, Near, 5);
        Add(8, 2, Home, 35);
        Add(8, 9, Home, 3);
        Add(3, 1, Nowhere, 2, MediaTraits.Screenshot);
        Add(8, 1, Nowhere, 3, MediaTraits.Screenshot);
        Add(1, 5, Nowhere, 1, MediaTraits.Screenshot, year: 2025);
        Assert.Equal(["1 screenshots 2025 Bildschirmfotos 1", "2 screenshots 2026 Bildschirmfotos 5", "3 month 2026.07 Alltag 9", "4 trip 2026.07.12 Italien 15",
            "5 day 2026.08.02 Hamburg 35", "6 month 2026.08 Alltag 3"], Show(Suggest()));
    }

    [Fact]
    public void A_trip_has_the_name_of_the_town_most_days_were_spent_at_else_of_the_country()
    {
        LiveInHamburg();

        // three of five days in Rome, though most photos are of Pisa
        Add(5, 1, Pisa, 40);
        Add(5, 2, Rome, 2);
        Add(5, 3, Rome, 2);
        Add(5, 4, Florence, 2);
        Add(5, 5, Rome, 2);
        var trip = Assert.Single(Suggest(language: "en"));
        Assert.Equal(("2026.05.01 Rome", "Rome"), (trip.Group.Name, trip.Group.Place));
        Assert.Equal("2026.05.01 Rom", Assert.Single(Suggest()).Group.Name);
    }

    [Fact]
    public void Days_without_a_place_belong_to_the_trip_around_them_and_a_day_at_home_ends_it()
    {
        LiveInHamburg();
        Add(5, 1, Rome, 4);
        Add(5, 3, Nowhere, 2); // between two days away
        Add(5, 5, Rome, 4);
        Add(5, 6, Nowhere, 2); // after the trip: not known to be away
        Add(5, 7, Home, 1);
        Add(5, 8, Rome, 5); // there again, the day after a day at home
        Assert.Equal(["1 trip 2026.05.01 Rom 10", "2 month 2026.05 Alltag 3", "3 trip 2026.05.08 Rom 5"], Show(Suggest()));
    }

    [Fact]
    public void More_than_two_days_without_photos_end_a_trip_and_four_photos_are_none()
    {
        LiveInHamburg();
        Add(5, 1, Rome, 5);
        Add(5, 5, Rome, 5);
        Add(6, 5, Rome, 4);
        Assert.Equal(["1 trip 2026.05.01 Rom 5", "2 trip 2026.05.05 Rom 5", "3 month 2026.06 Alltag 4"], Show(Suggest()));
    }

    [Fact]
    public void Without_a_home_there_are_no_trips()
    {
        for (var day = 1; day <= 9; day++)
        {
            _around.Add(new Sight(new DateOnly(2026, 6, day), Home.Lat, Home.Lon));
        }

        Add(7, 12, Rome, 6);
        Assert.Equal(["1 month 2026.07 Alltag 6"], Show(Suggest()));
    }

    [Fact]
    public void A_long_holiday_is_no_home_and_a_move_makes_two()
    {
        // home on 20 days over the year, a holiday of 30 days with photos on each
        for (var i = 0; i < 20; i++)
        {
            _around.Add(new Sight(new DateOnly(2026, 1, 5).AddDays(i * 18), Home.Lat, Home.Lon));
        }

        for (var day = 1; day <= 30; day++)
        {
            Add(6, day, Rome, 1);
        }

        Assert.Equal("trip", Assert.Single(Suggest()).Group.Reason);

        // a person who lived in Rome and moved to Hamburg: the everyday of both is everyday
        _items.Clear();
        _around.Clear();
        for (var month = 0; month < 48; month++)
        {
            for (var day = 1; day <= 25; day += 6)
            {
                var spot = month < 24 ? Rome : Home;
                _around.Add(new Sight(new DateOnly(2022, 1, day).AddMonths(month), spot.Lat, spot.Lon));
            }
        }

        Add(3, 3, Rome, 6, year: 2022);
        Add(9, 3, Home, 6, year: 2025);
        Add(9, 20, Rome, 6, year: 2025);
        Assert.Equal(["1 month 2022.03 Alltag 6", "2 month 2025.09 Alltag 6", "3 trip 2025.09.20 Rom 6"], Show(Suggest()));
    }

    [Fact]
    public void How_many_photos_make_a_big_day_depends_on_the_person()
    {
        // a person who takes 45 photos on many days: 40 are no event
        for (var i = 0; i < 100; i++)
        {
            _around.Add(new Sight(new DateOnly(2026, 3, 1).AddDays(i), Home.Lat, Home.Lon, i % 5 == 0 ? 45 : 3));
        }

        Add(8, 1, Home, 40);
        Add(8, 9, Home, 45);
        Assert.Equal(["1 month 2026.08 Alltag 40", "2 day 2026.08.09 Hamburg 45"], Show(Suggest()));
    }

    [Theory]
    [InlineData(0, 30)] // a person with few photos: 30 are something
    [InlineData(2, 30)]
    [InlineData(4, 50)] // more than one day in 40 with 50 photos: that many are needed
    public void A_big_day_is_one_in_forty(int days, int needed)
    {
        for (var i = 0; i < 100; i++)
        {
            _around.Add(new Sight(new DateOnly(2026, 3, 1).AddDays(i), Home.Lat, Home.Lon, i < days ? 50 : 3));
        }

        Add(8, 1, Home, needed - 1);
        Assert.Equal([$"1 month 2026.08 Alltag {needed - 1}"], Show(Suggest()));
        Add(8, 9, Home, needed);
        Assert.Equal(["1 month 2026.08 Alltag " + (needed - 1), $"2 day 2026.08.09 Hamburg {needed}"], Show(Suggest()));
    }

    [Fact]
    public void Photos_past_midnight_belong_to_the_day_before()
    {
        LiveInHamburg();
        Add(8, 1, Home, 15, hour: 22);
        Add(8, 2, Home, 15, hour: 1);
        Assert.Equal(["1 day 2026.08.01 Hamburg 30"], Show(Suggest()));
    }

    [Fact]
    public void A_live_photo_is_one_thing()
    {
        LiveInHamburg();
        var photos = Add(5, 1, Rome, 4);
        foreach (var photo in photos)
        {
            // the video says another day (a clock in UTC) and has no place
            _items.Add(new ImportItem
            {
                Id = 100 + photo.Id, State = ImportItemState.Ready, Type = MediaType.Video, Traits = MediaTraits.LiveVideo, DateSource = DateSource.Exif,
                FileName = Path.ChangeExtension(photo.FileName, "MOV"), SourcePath = Path.ChangeExtension(photo.SourcePath, "mov"), TakenDate = photo.TakenDate!.Value.AddDays(2),
            });
        }

        // eight files, but four photos: no trip
        var group = Assert.Single(Suggest());
        Assert.Equal(("month", 4, 8), (group.Group.Reason, group.Group.ItemCount, group.Items.Count));
        Assert.Equal(4, _items.Count(i => (i.Traits & MediaTraits.LivePhoto) != 0));

        // the plain rule keeps them together, too
        group = Assert.Single(Suggest(device: false));
        Assert.Equal((4, 8), (group.Group.ItemCount, group.Items.Count));

        // a video whose photo is in the library already is a video
        photos[0].DuplicateOfMediaId = 7;
        group = Assert.Single(Suggest(device: false), g => g.Items.Count == 1);
        Assert.Equal((MediaType.Video, 1), (group.Items[0].Type, group.Group.ItemCount));
    }

    [Fact]
    public void A_phone_says_itself_what_a_live_photo_is()
    {
        ImportItem File(string path, MediaType type, MediaTraits traits = MediaTraits.None)
            => new() { SourcePath = path, Type = type, Traits = traits };
        var live = File("a/IMG_1.HEIC", MediaType.Photo);
        var its = File("a/IMG_1 (2).MOV", MediaType.Video); // renamed on the way: it is its video all the same
        var single = File("a/IMG_2.HEIC", MediaType.Photo);
        var film = File("a/IMG_2.MOV", MediaType.Video, MediaTraits.LiveVideo); // three seconds long, but a film of its own
        var card = File("b/DSC_1.JPG", MediaType.Photo);
        var raw = File("b/DSC_1.NEF", MediaType.Photo, MediaTraits.Raw);
        var clip = File("b/dsc_1.MOV", MediaType.Video, MediaTraits.LiveVideo);
        var assets = new Dictionary<ImportItem, (string, bool)> { [live] = ("A", false), [its] = ("A", true), [single] = ("B", false), [film] = ("C", false) };
        var pairs = AlbumSuggestions.Mark([raw, live, its, single, film, card, clip], assets);
        Assert.Equal([(its, live), (clip, card)], pairs.Select(p => (p.Key, p.Value)));
        Assert.Equal([MediaTraits.LivePhoto, MediaTraits.LiveVideo, MediaTraits.None, MediaTraits.None], new[] { live, its, single, film }.Select(i => i.Traits));
    }

    [Fact]
    public void The_phones_date_counts_and_a_file_without_any_date_waits_for_the_person()
    {
        LiveInHamburg();
        foreach (var item in Add(5, 1, Rome, 5))
        {
            item.DateSource = DateSource.Device;
        }

        Add(5, 9, Nowhere)[0].DateSource = DateSource.FileDate;
        Assert.Equal(["1 trip 2026.05.01 Rom 5", "2 nodate 2026.12.24 Ohne Datum 1"], Show(Suggest()));
    }

    [Fact]
    public void An_import_over_more_than_sixty_days_is_sorted_like_a_phone_the_others_as_before()
    {
        LiveInHamburg();
        Add(5, 1, Home, 2);
        Add(5, 9, Home, 2);
        Assert.Equal(["1 place 2026.05.01 Hamburg 2", "2 place 2026.05.09 Hamburg 2"], Show(Suggest(device: false)));

        // a folder with a name is an album in both, and does not make the import long
        foreach (var item in Add(1, 9, Home, 2))
        {
            item.SourceFolder = "Fasching";
        }

        Assert.Equal(["1 folder 2026.01.09 Fasching 2", "2 place 2026.05.01 Hamburg 2", "3 place 2026.05.09 Hamburg 2"], Show(Suggest(device: false)));
        Add(7, 9, Home, 2);
        Assert.Equal(["1 folder 2026.01.09 Fasching 2", "2 month 2026.05 Alltag 4", "3 month 2026.07 Alltag 2"], Show(Suggest(device: false)));
    }

    [Fact]
    public void The_months_and_the_screenshots_go_into_their_album_in_either_language()
    {
        LiveInHamburg();
        Add(5, 9, Home, 2);
        Add(6, 9, Home, 2);
        Add(6, 9, Nowhere, 2, MediaTraits.Screenshot);
        Album("2026/2026.05 Everyday", null, (5, 1, Home));
        Album("2026 Bildschirmfotos", null, (2, 1, Nowhere));

        // twice the same name: the one where the new album would be made
        Album("Alt/2026.06 Alltag", null, (6, 1, Home));
        Album("2026.06 Alltag", null, (6, 1, Home));
        Assert.Equal(["1 month 2026.05 Alltag 2 -> 1", "2 screenshots 2026 Bildschirmfotos 2 -> 2", "3 month 2026.06 Alltag 2 -> 4"], Show(Suggest()));
        Assert.Equal([1L, 2, 4], Suggest(language: "en").Select(g => g.Group.ExistingAlbumId));

        // none of them is where it would be made: a new one
        Assert.Null(Suggest(target: "Handy")[2].Group.ExistingAlbumId);
    }

    [Fact]
    public void A_trip_goes_into_the_album_of_its_days_and_places()
    {
        LiveInHamburg();
        Add(7, 14, Siena, 2);
        Album("Toskana", null, (7, 10, Florence), (7, 12, Siena)); // ends two days before; two photos are enough to join it
        Album("2026.07.13 Rom", new DateOnly(2026, 7, 13), (7, 13, Rome)); // more than 100 km away
        Album("2026.07.14 Hamburg", new DateOnly(2026, 7, 14), (7, 14, Home)); // somebody stayed at home
        Album("2026.07 Alltag", null, (7, 14, Siena)); // collects the rest: no album of a trip
        Album("Alles", null, (3, 1, Home), (7, 14, Siena), (11, 1, Home)); // half the library
        Assert.Equal(["1 trip 2026.07.14 Siena 2 -> 1"], Show(Suggest()));

        // a second album as near: which one it is cannot be told, and two photos are no trip of their own
        Album("Toskana Anna", null, (7, 13, Siena), (7, 14, Siena));
        Assert.Equal(["1 month 2026.07 Alltag 2 -> 4"], Show(Suggest()));
        _albums.RemoveAt(5);
        _albums[0] = _albums[0] with { Sights = [new Sight(new DateOnly(2026, 7, 11), Siena.Lat, Siena.Lon)] }; // three days before
        Add(7, 14, Siena, 3, hour: 15);
        Assert.Equal(["1 trip 2026.07.14 Siena 5"], Show(Suggest()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_album_of_the_same_day_takes_the_photos_only_near_it(bool device)
    {
        LiveInHamburg();
        Add(8, 2, Home, 30);
        Album("2026.08.02 Straßenfest", new DateOnly(2026, 8, 2), (8, 2, Near)); // 20 km away
        Assert.Null(Assert.Single(Suggest(device)).Group.ExistingAlbumId);

        // an album without places may be it, one near it is
        Album("2026.08.02", new DateOnly(2026, 8, 2));
        Assert.Equal(2, Assert.Single(Suggest(device)).Group.ExistingAlbumId);
        Album("Geburtstag", null, (8, 2, Home)); // no date in its name, all its photos are of that day
        Assert.Equal(3, Assert.Single(Suggest(device)).Group.ExistingAlbumId);

        // two as near: none
        Album("2026.08.02 Hamburg", new DateOnly(2026, 8, 2), (8, 2, Home));
        Assert.Null(Assert.Single(Suggest(device)).Group.ExistingAlbumId);
    }

    [Fact]
    public void A_few_photos_of_a_day_that_has_its_album_go_there()
    {
        LiveInHamburg();
        Add(8, 2, Home, 3);
        Add(8, 5, Home, 3);
        Album("2026.08.02 Straßenfest", new DateOnly(2026, 8, 2), (8, 2, Home));
        Album("2026.08.05", new DateOnly(2026, 8, 5)); // no place known: too little to go by for a few photos
        Assert.Equal(["1 day 2026.08.02 Hamburg 3 -> 1", "2 month 2026.08 Alltag 3"], Show(Suggest()));
    }

    [Theory]
    [InlineData("yyyy.MM.dd", "2026.12 Alltag")]
    [InlineData("yyyy-MM-dd", "2026-12 Alltag")]
    [InlineData("dd.MM.yyyy", "12.2026 Alltag")]
    [InlineData("yyyyMMdd", "202612 Alltag")]
    [InlineData("yyyy", "2026.12 Alltag")]
    public void A_month_has_the_date_of_the_installation_without_its_day(string format, string name)
        => Assert.Equal(name, Languages.In("de", () => AlbumSuggestions.MonthName(new DateOnly(2026, 12, 1), _options with { AlbumDateFormat = format })));

    [Fact]
    public void New_albums_go_into_the_folder_of_their_year()
    {
        var start = new DateTime(2025, 12, 31);
        Assert.Equal("Fotos/2026/2026.01.01 Neujahr", AlbumSuggestions.FolderFor("Fotos/{year}", "2026.01.01 Neujahr", start));
        Assert.Equal("2026/2026.12 Alltag", AlbumSuggestions.FolderFor("{year}", "2026.12 Alltag", start));
        Assert.Equal("2026/2026 Bildschirmfotos", AlbumSuggestions.FolderFor("{year}", "2026 Bildschirmfotos", start));
        Assert.Equal("2025/Silvester", AlbumSuggestions.FolderFor("{year}", "Silvester", start));
        Assert.Equal("Fotos/Silvester", AlbumSuggestions.FolderFor("Fotos/{year}", "Silvester", null));
        Assert.Equal("Fotos/Silvester", AlbumSuggestions.FolderFor("Fotos", "Silvester", start));
        Assert.Equal("Silvester", AlbumSuggestions.FolderFor("", "Silvester", start));
        foreach (var folder in new[] { "", "Fotos", "Fotos/2026" })
        {
            Assert.Equal((folder, true), AlbumSuggestions.SplitYears(AlbumSuggestions.WithYears(folder, true)));
            Assert.Equal((folder, false), AlbumSuggestions.SplitYears(AlbumSuggestions.WithYears(folder, false)));
        }

        // as the library has it, else by the number of new albums
        Assert.False(AlbumSuggestions.UseYears([], "", 12));
        Assert.True(AlbumSuggestions.UseYears([], "", 13));
        Assert.True(AlbumSuggestions.UseYears(["2024/2024.07.14 Sommer am See", "2025/2025.05.03 Harz"], "", 1));
        Assert.False(AlbumSuggestions.UseYears(["2024/2024.07.14 Sommer am See"], "Fotos", 1));
        Assert.True(AlbumSuggestions.UseYears(["Fotos/2024/2024.07.14 Sommer am See"], "Fotos", 1));
        Assert.False(AlbumSuggestions.UseYears(["2024.07.14 Sommer am See", "2025.05.03 Harz", "2025/Reste"], "", 1));
    }
}
