using ImageMagick;
using MatPhoto.Data;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatPhoto.Tests;

/// <summary>The pieces of the library that need no database: names of albums, dates in names, places, scopes, the suggestion of the import, the picture hash.</summary>
public sealed class LibraryTests
{
    [Fact]
    public void The_edit_page_moves_an_album_only_when_lies_in_was_changed()
    {
        var album = new AlbumDetail(1, "Rom", "Rom", null, null, "Reisen  2019/Rom", 1, "NAS", 1, 1, null, null, null, true, false);
        Assert.Null(Pages.Albums.EditModel.ParentToSave(album, string.Empty, string.Empty)); // a form without the field (a page opened before it existed)
        Assert.Null(Pages.Albums.EditModel.ParentToSave(album, "Reisen  2019", "Reisen  2019")); // as shown: it stays, also when it was moved meanwhile
        Assert.Equal("Urlaube", Pages.Albums.EditModel.ParentToSave(album, "Urlaube", "Reisen  2019"));
        Assert.Equal(string.Empty, Pages.Albums.EditModel.ParentToSave(album, string.Empty, "Reisen  2019")); // emptied: the top of the storage
        Assert.Null(Pages.Albums.EditModel.ParentToSave(album with { Path = string.Empty }, "Urlaube", string.Empty)); // the top of a storage has no place
        Assert.Null(Pages.Albums.EditModel.ParentToSave(null, "Urlaube", string.Empty));
    }

    [Fact]
    public void A_save_keeps_the_name_of_the_folder_while_its_date_and_title_stay()
    {
        var day = new DateOnly(2023, 11, 9);
        Assert.Equal("2023-11-09", AlbumNames.NameFor("2023-11-09", day, string.Empty, day, string.Empty, "yyyy.MM.dd")); // a camera's day folder moves as it is
        Assert.Equal("2023-11-09", AlbumNames.NameFor("2023-11-09", day, string.Empty, day, null, "yyyy.MM.dd"));
        Assert.Equal("2023-11-09 Fest: Teil 1", AlbumNames.NameFor("2023-11-09 Fest: Teil 1", day, "Fest: Teil 1", day, " Fest: Teil 1 ", "yyyy.MM.dd"));
        Assert.Equal("2023.11.09 Feier", AlbumNames.NameFor("2023-11-09 Fest", day, "Fest", day, "Feier", "yyyy.MM.dd"));
        Assert.Equal("2023.11.10 Fest", AlbumNames.NameFor("2023-11-09 Fest", day, "Fest", day.AddDays(1), "Fest", "yyyy.MM.dd"));
        Assert.Equal(string.Empty, AlbumNames.NameFor("2023-11-09", day, string.Empty, null, string.Empty, "yyyy.MM.dd")); // no date, no title: no name
    }

    [Fact]
    public void A_path_of_the_apps_takes_a_dated_title_of_any_length_and_no_part_too_long_for_a_file_system()
    {
        var name = "2024.07.14 " + new string('x', 110);
        Assert.Equal($"2024/{name}", AlbumService.CleanPath($"2024/{name}"));
        Assert.Null(AlbumService.CleanPath("2024/a:b"));
        Assert.Null(AlbumService.CleanPath("2024/.versteckt"));

        // 255 bytes every file system takes; more characters none does (the request is wrong, not the storage)
        var longest = new string('a', 255);
        Assert.Equal($"2024/{longest}", AlbumService.CleanPath($"2024/{longest}"));
        Assert.Null(AlbumService.CleanPath("2024/" + new string('a', 256)));
        Assert.Null(AlbumService.CleanPath(new string('a', 300) + "/2024.07.14 Gardasee"));

        // more than 255 bytes in UTF-8 (ext4 refuses them) only within the 120 characters the apps' paths always took (NTFS and SMB count characters)
        Assert.Null(AlbumService.CleanPath("2024/" + new string('ü', 200)));
        var japanese = new string('日', 100);
        Assert.Equal($"2024/{japanese}", AlbumService.CleanPath($"2024/{japanese}"));
    }

    [Fact]
    public void The_line_of_an_album_in_the_suggestions_says_where_it_lies()
    {
        var card = new AlbumCard(1, "2024.07.14 Sommer", "Sommer", new DateOnly(2024, 7, 14), null, null, 3, 3, 1, 1, "NAS", "Urlaube/2024.07.14 Sommer", null, null, 0, "Urlaube");
        Assert.EndsWith(" · in Urlaube", AlbumText.Line(card), StringComparison.Ordinal);
        Assert.Equal(AlbumText.Dates(card.AlbumDate, null, null), AlbumText.Line(card with { Parent = null }));
        Assert.Equal("in Urlaube", AlbumText.Line(card with { AlbumDate = null }));
    }

    [Fact]
    public void The_card_of_an_album_says_how_many_photos_before_its_dates()
    {
        // an album with albums inside spans years: a phone's narrow card cuts the end of the line, and the number must not be what is cut
        var card = new AlbumCard(1, "Urlaube", "Urlaube", null, new DateTime(2005, 5, 12), new DateTime(2024, 8, 3), 0, 2345, 1, 1, "NAS", "Urlaube", null, null, 3);
        var count = MatPhoto.Localization.Text.T("Explore.Count", 2345.ToString("N0", System.Globalization.CultureInfo.CurrentCulture));
        Assert.Equal($"{count} · {AlbumText.Dates(null, card.StartDate, card.EndDate)}", AlbumText.Meta(card));
        Assert.Equal(count, AlbumText.Meta(card with { StartDate = null, EndDate = null }));
    }

    [Fact]
    public async Task A_scan_keeps_the_places_changes_touched_while_it_runs_however_long_it_reads()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql($"Host=localhost;Database=changes-{Guid.NewGuid():N}").Options);
        using (var before = await LibraryChanges.BeginAsync(db, 1, CancellationToken.None))
        {
            before.Touch("vorher");
        }

        // a scan begins to list; a change moves an album; then the scan reads for days while hundreds of changes end – it still knows the album moved
        var watch = LibraryChanges.Watch(db, 1);
        using (var change = await LibraryChanges.BeginAsync(db, 1, CancellationToken.None))
        {
            change.Touch("2023/Fest");
        }

        for (var i = 0; i < 300; i++)
        {
            using var later = await LibraryChanges.BeginAsync(db, 1, CancellationToken.None);
            later.Touch($"x/{i}");
        }

        using (var held = await watch.CompareAsync(CancellationToken.None))
        {
            Assert.True(held.Covers("2023/Fest/IMG_1.jpg"));
            Assert.True(held.Covers("x/299"));
            Assert.False(held.Covers("vorher"));
            watch.Advance(); // compared: from here on only what changes touch now
        }

        using (var change = await LibraryChanges.BeginAsync(db, 1, CancellationToken.None))
        {
            change.Touch("2024/Neu");
        }

        // an upload into an album of the NAS: its record may be new, the photos copied there stay the scan's – only the file it wrote is left out
        using (var change = await LibraryChanges.BeginAsync(db, 1, CancellationToken.None))
        {
            change.TouchAlbum("2024/Gardasee");
            change.Touch("2024/Gardasee/UP.jpg");
        }

        using (var held = await watch.CompareAsync(CancellationToken.None))
        {
            Assert.False(held.Covers("2023/Fest/IMG_1.jpg"));
            Assert.True(held.Covers("2024/Neu/IMG_2.jpg"));
            Assert.True(held.Covers("2024/Gardasee/UP.jpg"));
            Assert.False(held.Covers("2024/Gardasee/NAS_1.jpg"));
            Assert.False(held.Covers("2024/Gardasee"));
            Assert.True(held.CoversAlbum("2024/Gardasee"));
            Assert.True(held.CoversAlbum("2024/Neu/Tag 1"));
            Assert.False(held.CoversAlbum("2024/Gardasee/Tag 2"));
        }

        // a second scan beside it watches from its own start; the first one ending leaves the second its places
        var second = LibraryChanges.Watch(db, 1);
        using (var change = await LibraryChanges.BeginAsync(db, 1, CancellationToken.None))
        {
            change.Touch("2025/Party");
        }

        watch.Dispose();
        using (var held = await second.CompareAsync(CancellationToken.None))
        {
            Assert.True(held.Covers("2025/Party"));
            Assert.False(held.Covers("2024/Neu"));
        }

        second.Dispose();
    }

    [Theory]
    [InlineData("2023.11.09 Hochzeit Julius", 2023, 11, 9, "Hochzeit Julius")]
    [InlineData("2023-11-09 Hochzeit", 2023, 11, 9, "Hochzeit")]
    [InlineData("20231109_Hochzeit", 2023, 11, 9, "Hochzeit")]
    [InlineData("2023.11.09-12 Gardasee", 2023, 11, 9, "Gardasee")]
    [InlineData("2023.11.09", 2023, 11, 9, "")]
    public void The_date_and_the_title_of_an_album_folder_are_read(string name, int year, int month, int day, string title)
    {
        var (date, parsed) = AlbumNames.Parse(name);
        Assert.Equal(new DateOnly(year, month, day), date);
        Assert.Equal(title, parsed);
    }

    [Theory]
    [InlineData("Urlaub")]
    [InlineData("2023 Rückblick")]
    [InlineData("2023.02.30 Kein Tag")]
    public void A_name_without_a_date_is_all_title(string name)
    {
        var (date, title) = AlbumNames.Parse(name);
        Assert.Null(date);
        Assert.Equal(name, title);
    }

    [Fact]
    public void A_new_album_is_named_in_the_pattern_and_cleaned()
    {
        Assert.Equal("2023.11.09 Hochzeit Julius", AlbumNames.Compose(new DateOnly(2023, 11, 9), "Hochzeit Julius", "yyyy.MM.dd"));
        Assert.Equal("2023-11-09 A B", AlbumNames.Compose(new DateOnly(2023, 11, 9), "A/B", "yyyy-MM-dd"));
        Assert.Equal("Ohne Datum", AlbumNames.Compose(null, " Ohne  Datum. ", "yyyy.MM.dd"));
        Assert.Equal("a b", AlbumNames.Clean("a:b"));
        Assert.Equal("2023/x", AlbumNames.ParentOf("2023/x/IMG.jpg"));
        Assert.Equal("x", AlbumNames.FolderName("2023/x"));
    }

    [Theory]
    [InlineData("IMG_20231109_142233", 2023, 11, 9, 14, 22, 33)]
    [InlineData("PXL_20231109_142233123", 2023, 11, 9, 14, 22, 33)]
    [InlineData("Screenshot_20231109-142233", 2023, 11, 9, 14, 22, 33)]
    [InlineData("2023-11-09 14.22.33", 2023, 11, 9, 14, 22, 33)]
    [InlineData("IMG-20231109-WA0001", 2023, 11, 9, 0, 0, 0)]
    public void The_date_in_a_file_name_is_read(string name, int y, int mo, int d, int h, int mi, int s)
        => Assert.Equal(new DateTime(y, mo, d, h, mi, s), MetadataReader.DateFromName(name));

    [Theory]
    [InlineData("DSC01234")]
    [InlineData("IMG_1234")]
    [InlineData("20231399_x")]
    public void A_name_without_a_date_has_none(string name) => Assert.Null(MetadataReader.DateFromName(name));

    [Theory]
    [InlineData("Screenshot_20231109-142233.png", true)]
    [InlineData("Bildschirmfoto 2023-11-09 um 14.22.33.png", true)]
    [InlineData("IMG_1234.PNG", false)]
    public void Screenshots_are_known_by_their_name(string name, bool screenshot) => Assert.Equal(screenshot, MetadataReader.IsScreenshotName(name));

    [Fact]
    public void A_position_of_a_video_is_read() => Assert.Equal((52.52, 13.405), MetadataReader.ParseIso6709("+52.5200+013.4050+034.000/"));

    [Fact]
    public void The_nearest_town_is_found_offline()
    {
        var hamburg = GeoPlaces.Nearest(53.5511, 9.9937);
        Assert.NotNull(hamburg);
        Assert.Equal("DE", hamburg.CountryCode);
        Assert.Contains("Hamburg", hamburg.City, StringComparison.Ordinal);
        Assert.Null(GeoPlaces.Nearest(0, -30)); // the Atlantic
        Assert.Null(GeoPlaces.Nearest(0, 0));
    }

    [Fact]
    public void A_place_keeps_the_names_of_GeoNames_and_knows_its_German_ones()
    {
        // what is stored: the names of GeoNames; beside them the German ones
        var munich = GeoPlaces.Nearest(48.1374, 11.5755);
        Assert.NotNull(munich);
        Assert.Equal(("Munich", "Bavaria", "DE", "Germany"), (munich.City, munich.Region, munich.CountryCode, munich.Country));
        Assert.Equal(("München", "Bayern", "Deutschland"), (munich.GermanCity, munich.GermanRegion, munich.GermanCountry));

        // a town GeoNames knows no German name of keeps its own (Bussolengo near Verona), in a region and country that have one
        var bussolengo = GeoPlaces.Nearest(45.4690, 10.8537);
        Assert.NotNull(bussolengo);
        Assert.Equal(("Bussolengo", null, "Venetien", "Italien"), (bussolengo.City, bussolengo.GermanCity, bussolengo.GermanRegion, bussolengo.GermanCountry));
        Assert.Null(GeoPlaces.Nearest(52.5244, 13.4105)!.GermanCity); // Berlin is Berlin
    }

    [Fact]
    public void The_name_of_a_place_follows_the_language_of_the_interface()
    {
        // German: the German names of GeoNames, looked up by the stored code and name
        Localization.Languages.In("de", () =>
        {
            Assert.Equal("München", GeoPlaces.CityName("DE", "Munich"));
            Assert.Equal("Mailand", GeoPlaces.CityName("IT", "Milan"));
            Assert.Equal("Bussolengo", GeoPlaces.CityName("IT", "Bussolengo"));
            Assert.Equal("Rome", GeoPlaces.CityName("US", "Rome")); // Rome, Georgia is no "Rom"
            Assert.Equal("Springfield", GeoPlaces.CityName("US", "Springfield")); // a stored name of two towns with two German names: as stored
            Assert.Equal("Atlantis", GeoPlaces.CityName("DE", "Atlantis")); // what GeoNames does not know (an older dump): as stored
            Assert.Null(GeoPlaces.CityName("DE", null));
            Assert.Equal("Munich", GeoPlaces.CityName(null, "Munich"));
            Assert.Equal("Bayern", GeoPlaces.RegionName("DE", "Bavaria"));
            Assert.Equal("Deutschland", GeoPlaces.CountryName("DE", "Germany"));
            Assert.Equal("Vereinigte Staaten", GeoPlaces.CountryName("us"));
            Assert.Equal("Andorra", GeoPlaces.CountryName("AD")); // the same in German
            Assert.Equal("Absurdistan", GeoPlaces.CountryName("XX", "Absurdistan"));
            Assert.Equal("XX", GeoPlaces.CountryName("XX"));
            Assert.Equal(("München", "Deutschland"), GeoPlaces.Shown("Munich", "Germany"));
            Assert.Equal(((string?)null, "Italien"), GeoPlaces.Shown(null, "Italy"));
            Assert.Equal(("Munich", (string?)null), GeoPlaces.Shown("Munich", null)); // no country, no code to look the town up by
            Assert.Equal("München", LibraryService.TitleOf(MediaScope.Parse("place:DE/Munich")));
            Assert.Equal("Deutschland", LibraryService.TitleOf(MediaScope.Parse("place:DE")));
            return true;
        });

        // English (and any other language): the names as stored – no more "Germany" of the culture data of the system
        Localization.Languages.In("en", () =>
        {
            Assert.Equal("Munich", GeoPlaces.CityName("DE", "Munich"));
            Assert.Equal("Bavaria", GeoPlaces.RegionName("DE", "Bavaria"));
            Assert.Equal("Germany", GeoPlaces.CountryName("DE", "Deutschland"));
            Assert.Equal(("Munich", "Germany"), GeoPlaces.Shown("Munich", "Germany"));
            Assert.Equal("Munich", LibraryService.TitleOf(MediaScope.Parse("place:DE/Munich")));
            Assert.Equal("Germany", LibraryService.TitleOf(MediaScope.Parse("place:DE")));
            return true;
        });
        Assert.Equal("DE", GeoPlaces.CodeOf(" germany "));
        Assert.Null(GeoPlaces.CodeOf("Deutschland"));
    }

    [Fact]
    public void A_German_name_finds_the_stored_place()
    {
        var munich = GeoPlaces.Matching("münchen");
        Assert.Contains("DE/Munich", munich.Cities);
        Assert.Equal(munich.Cities, GeoPlaces.Matching(" MÜNCHEN ").Cities); // any case
        Assert.Contains("DE/Munich", GeoPlaces.Matching("münch").Cities); // a part
        Assert.Contains("IT/Milan", GeoPlaces.Matching("Mailand").Cities);
        Assert.Contains("DE/Bavaria", GeoPlaces.Matching("bayern").Regions);
        Assert.Contains("DE", GeoPlaces.Matching("Deutschland").Countries);
        Assert.Contains("AT", GeoPlaces.Matching("österreich").Countries);

        // only German names other than the stored one, words of two letters or more
        Assert.DoesNotContain("DE/Berlin", GeoPlaces.Matching("Berlin").Cities);
        Assert.Same(PlaceMatches.None, GeoPlaces.Matching("m"));
        Assert.Same(PlaceMatches.None, GeoPlaces.Matching("Bussolengo"));
        Assert.Same(PlaceMatches.None, GeoPlaces.Matching(null));
    }

    [Fact]
    public void A_German_name_is_the_one_of_today_and_never_a_poorer_spelling()
    {
        // GeoNames knows the stored name as a German one too: it stays, not the old exonym GeoNames lists before it ("Reichenberg", "Gran")
        var liberec = GeoPlaces.Nearest(50.7671, 15.0562);
        Assert.Equal(("Liberec", (string?)null), (liberec!.City, liberec.GermanCity));
        var esztergom = GeoPlaces.Nearest(47.7928, 18.7415);
        Assert.Equal(("Esztergom", (string?)null), (esztergom!.City, esztergom.GermanCity));
        Assert.DoesNotContain("CZ/Liberec", GeoPlaces.Matching("Reichenberg").Cities);
        Localization.Languages.In("de", () =>
        {
            Assert.Equal("Liberec", GeoPlaces.CityName("CZ", "Liberec"));
            Assert.Equal("Esztergom", GeoPlaces.CityName("HU", "Esztergom"));
            Assert.Equal("Olomouc", GeoPlaces.CityName("CZ", "Olomouc"));
            Assert.Equal("Pskow", GeoPlaces.CityName("RU", "Pskov")); // the latest of the German names, not "Pleskau"
            Assert.Equal("Kastilien und León", GeoPlaces.RegionName("ES", "Castille and León")); // not "Nordkastilien"
            Assert.Equal("Niedersachsen", GeoPlaces.RegionName("DE", "Lower Saxony")); // not "Land Niedersachsen"

            // never the name in plain letters ("Lanus", "Mayaguez"); the stored name with the letters it lacks only where they are German ones
            Assert.Equal("Lanús", GeoPlaces.CityName("AR", "Lanús"));
            Assert.Equal("Mayagüez", GeoPlaces.RegionName("PR", "Mayagüez"));
            Assert.Equal("Meißen", GeoPlaces.CityName("DE", "Meissen"));
            Assert.Equal("Ibbenbüren", GeoPlaces.CityName("DE", "Ibbenbueren"));
            Assert.Equal("Ukmerge", GeoPlaces.CityName("LT", "Ukmerge")); // not "Ukmergė", the Lithuanian spelling
            Assert.Equal("Quebec", GeoPlaces.RegionName("CA", "Quebec")); // not "Québec"

            // what GeoNames gets wrong (scripts/geonames-de-fixes.tsv)
            Assert.Equal("Holubivka", GeoPlaces.CityName("UA", "Holubivka")); // not the Soviet "Kirowsk"
            Assert.Equal("Haltern am See", GeoPlaces.CityName("DE", "Haltern am See")); // not the name before 2001
            Assert.Equal("Sankt Augustin", GeoPlaces.CityName("DE", "Sankt Augustin"));
            Assert.Equal("Nouvelle-Aquitaine", GeoPlaces.RegionName("FR", "New Aquitaine")); // not "Neuguitanien"
            return true;
        });
    }

    [Fact]
    public void A_German_name_is_no_word_of_an_administration()
    {
        Localization.Languages.In("de", () =>
        {
            // the stored name with the word of its administration before or after it is the stored name
            Assert.Equal("Rødovre", GeoPlaces.CityName("DK", "Rødovre")); // not "Rødovre Kommune"
            Assert.Equal("Iloilo", GeoPlaces.CityName("PH", "Iloilo")); // not "Iloilo City"
            Assert.Equal("Macerata", GeoPlaces.CityName("IT", "Macerata")); // not "Provinz Macerata"
            Assert.Equal("Ibiza", GeoPlaces.CityName("ES", "Ibiza")); // not "Ibiza-Stadt"
            Assert.Equal("East Brunswick", GeoPlaces.CityName("US", "East Brunswick")); // not "East Brunswick Township"
            Assert.Equal("Mexiko-Stadt", GeoPlaces.CityName("MX", "Mexico City")); // a German name of its own

            // a region by its plain name, none where that is the stored one; the word kept where another region of the country has that plain name
            Assert.Equal("Wien", GeoPlaces.RegionName("AT", "Vienna")); // not "Bundesland Wien"
            Assert.Equal("Lissabon", GeoPlaces.RegionName("PT", "Lisbon")); // not "Distrikt Lissabon"
            Assert.Equal("Berlin", GeoPlaces.RegionName("DE", "State of Berlin")); // not "Land Berlin"
            Assert.Equal("Aichi", GeoPlaces.RegionName("JP", "Aichi")); // not "Präfektur Aichi"
            Assert.Equal("Antioquia", GeoPlaces.RegionName("CO", "Antioquia")); // not "Departamento de Antioquia"
            Assert.Equal("Thimphu", GeoPlaces.RegionName("BT", "Thimphu District")); // not "Thimphu-Distrikt"
            Assert.Equal("Machakos", GeoPlaces.RegionName("KE", "Machakos County")); // not "Machakos District"
            Assert.Equal("Nghệ An Province", GeoPlaces.RegionName("VN", "Nghệ An Province")); // a region of Vietnam: as stored, not "Nghe An"
            Assert.Equal("Karlsbader Region", GeoPlaces.RegionName("CZ", "Carlsbad Region")); // a word that says which before it
            Assert.Equal("Oblast Kiew", GeoPlaces.RegionName("UA", "Kyiv Oblast"));
            Assert.Equal("Stadt Kiew", GeoPlaces.RegionName("UA", "Kyiv City"));
            Assert.Equal("Oblast Moskau", GeoPlaces.RegionName("RU", "Moscow Oblast")); // beside the city Moscow, "Moskau"
            return true;
        });
    }

    [Fact]
    public void A_German_name_is_no_ancient_name_and_no_other_place()
    {
        // scripts/geonames-de-fixes.tsv: what GeoNames lists as German but is the ancient city, the town a place is a part of or one beside it
        Localization.Languages.In("de", () =>
        {
            Assert.Equal("Akhisar", GeoPlaces.CityName("TR", "Akhisar")); // not "Thyatira"
            Assert.Equal("Aydın", GeoPlaces.CityName("TR", "Aydın")); // not "Tralleis"
            Assert.Equal("Xincheng", GeoPlaces.CityName("CN", "Xincheng")); // not "Kuqa"
            Assert.Equal("Qingnian", GeoPlaces.CityName("CN", "Qingnian")); // not "Linqing"
            Assert.Equal("Gubin", GeoPlaces.CityName("PL", "Gubin")); // not "Guben", the German town across the Neisse
            Assert.Equal("Siwa", GeoPlaces.CityName("EG", "Sīwah")); // not "Oase Siwa"
            return true;
        });
    }

    [Fact]
    public void A_German_name_is_no_other_punctuation_of_the_stored_name()
    {
        // scripts/geonames.js, rule 1: apostrophes, a hyphen or a space, "St." or "Saint" say the stored name; "Sankt" is German
        Localization.Languages.In("de", () =>
        {
            Assert.Equal("Saint-Louis", GeoPlaces.CityName("FR", "Saint-Louis")); // not "St. Louis"
            Assert.Equal("King's Lynn", GeoPlaces.CityName("GB", "King's Lynn")); // not "King’s Lynn"
            Assert.Equal("Lee's Summit", GeoPlaces.CityName("US", "Lee's Summit")); // not "Lee’s Summit"
            Assert.Equal("Sharm el-Sheikh", GeoPlaces.CityName("EG", "Sharm el-Sheikh")); // not "Sharm el Sheikh"
            Assert.Equal("Montecatini-Terme", GeoPlaces.CityName("IT", "Montecatini-Terme")); // not "Montecatini Terme"
            Assert.Equal("Sankt Petersburg", GeoPlaces.CityName("RU", "Saint Petersburg"));
            Assert.Equal("St. Pölten", GeoPlaces.CityName("AT", "Sankt Pölten"));
            Assert.Equal("St. Gallen", GeoPlaces.RegionName("CH", "Saint Gallen")); // the canton's name (a fix)
            return true;
        });
    }

    [Fact]
    public void A_German_name_is_not_the_stored_name_with_more_words()
    {
        // rule 2: a German name that holds the stored name and more is none; a shorter one the stored name holds stays
        Localization.Languages.In("de", () =>
        {
            Assert.Equal("Sutton Coldfield", GeoPlaces.CityName("GB", "Sutton Coldfield")); // not "Royal Sutton Coldfield"
            Assert.Equal("Uccle", GeoPlaces.CityName("BE", "Uccle")); // not "Uccle/Ukkel"
            Assert.Equal("Wil", GeoPlaces.CityName("CH", "Wil")); // not "Wil SG"
            Assert.Equal("Montreuil", GeoPlaces.CityName("FR", "Montreuil")); // not "Montreuil-sous-Bois"
            Assert.Equal("Palma", GeoPlaces.CityName("ES", "Palma")); // not "Palma de Mallorca"
            Assert.Equal("Mestre", GeoPlaces.CityName("IT", "Mestre")); // not "Mestre bei Venedig"
            Assert.Equal("Kushiro", GeoPlaces.CityName("JP", "Kushiro")); // not "Kushiro-shi"
            Assert.Equal("Hamburg", GeoPlaces.RegionName("DE", "Hamburg")); // not "Freie und Hansestadt Hamburg"
            Assert.Equal("Biel", GeoPlaces.CityName("CH", "Biel/Bienne"));
            Assert.Equal("Vitoria", GeoPlaces.CityName("ES", "Gasteiz / Vitoria"));
            return true;
        });
    }

    [Fact]
    public void A_German_name_adds_no_letters_but_German_ones()
    {
        // rule 3: a German name that differs only in the marks of its letters stays where they are ä ö ü ß
        Localization.Languages.In("de", () =>
        {
            Assert.Equal("Osaka", GeoPlaces.CityName("JP", "Osaka")); // not "Ōsaka"
            Assert.Equal("Kyoto", GeoPlaces.CityName("JP", "Kyoto")); // not "Kyōto"
            Assert.Equal("Kyoto", GeoPlaces.RegionName("JP", "Kyoto"));
            Assert.Equal("Cadiz", GeoPlaces.CityName("ES", "Cadiz")); // not "Cádiz"
            Assert.Equal("Lankaran", GeoPlaces.CityName("AZ", "Lankaran")); // not "Lənkəran"
            Assert.Equal("Ciriè", GeoPlaces.CityName("IT", "Ciriè")); // not "Cirié"
            Assert.Equal("Chisinau", GeoPlaces.CityName("MD", "Chisinau")); // not "Chișinău"
            Assert.Equal("Brügge", GeoPlaces.CityName("BE", "Brugge"));
            Assert.Equal("Namür", GeoPlaces.CityName("BE", "Namur"));
            Assert.Equal("Meißen", GeoPlaces.CityName("DE", "Meissen"));
            return true;
        });
    }

    [Fact]
    public void The_towns_of_a_country_German_does_not_rename_are_shown_as_stored()
    {
        // rule 4: US, GB, IN, VN, MX, CA, AU, NZ, IE – their towns and regions as stored but for the real German names of the fixes
        Localization.Languages.In("de", () =>
        {
            Assert.Equal("Meerut", GeoPlaces.CityName("IN", "Meerut")); // not "Merath"
            Assert.Equal("Hoi An", GeoPlaces.CityName("VN", "Hoi An")); // not "Hội An"
            Assert.Equal("Kaneohe", GeoPlaces.CityName("US", "Kaneohe")); // not "Kāne‘ohe"
            Assert.Equal("Taxco de Alarcón", GeoPlaces.CityName("MX", "Taxco de Alarcón")); // not "Taxco"
            Assert.Equal("Acapulco", GeoPlaces.CityName("MX", "Acapulco de Juárez")); // the short name German uses, a fix
            Assert.Equal("Kalgoorlie", GeoPlaces.CityName("AU", "Kalgoorlie")); // not "Kalgoorlie-Boulder"
            Assert.Equal("Waikato Region", GeoPlaces.RegionName("NZ", "Waikato Region")); // not "Waikato"
            Assert.Equal("Neu-Delhi", GeoPlaces.CityName("IN", "New Delhi"));
            Assert.Equal("Mexiko-Stadt", GeoPlaces.CityName("MX", "Mexico City"));
            Assert.Equal("Ho-Chi-Minh-Stadt", GeoPlaces.CityName("VN", "Ho Chi Minh City"));
            Assert.Equal("Kalifornien", GeoPlaces.RegionName("US", "California"));
            Assert.Equal("Schottland", GeoPlaces.RegionName("GB", "Scotland"));
            Assert.Equal("Neufundland und Labrador", GeoPlaces.RegionName("CA", "Newfoundland and Labrador")); // not the island, "Neufundland"
            return true;
        });
    }

    [Fact]
    public void A_doubtful_German_name_is_fixed()
    {
        // rule 5, scripts/geonames-de-fixes.tsv: the name of a German camp or of a time before 1946, a transcription nobody uses, an English region
        Localization.Languages.In("de", () =>
        {
            Assert.Equal("Oświęcim", GeoPlaces.CityName("PL", "Oświęcim")); // never "Auschwitz" for the town
            Assert.Equal("Baltiysk", GeoPlaces.CityName("RU", "Baltiysk")); // not "Pillau"
            Assert.Equal("Zelenogradsk", GeoPlaces.CityName("RU", "Zelenogradsk")); // not "Cranz"
            Assert.Equal("Lüshun", GeoPlaces.CityName("CN", "Lüshun")); // not "Lüshunkou"
            Assert.Equal("Samarkand", GeoPlaces.CityName("UZ", "Samarkand")); // not "Samarqand"
            Assert.Equal("Bengasi", GeoPlaces.CityName("LY", "Benghazi")); // not "Banghazi"
            Assert.Equal("Homyel’ Voblasc’", GeoPlaces.RegionName("BY", "Homyel’ Voblasc’")); // not "Gomel Oblast"
            Assert.Equal("Nairobi County", GeoPlaces.RegionName("KE", "Nairobi County")); // not "Nairobi City County"
            Assert.Equal("Zhetysu Region", GeoPlaces.RegionName("KZ", "Zhetysu Region")); // not "Jetisu Region"
            Assert.Equal("Zentraljava", GeoPlaces.RegionName("ID", "Central Java")); // not "Jawa Tengah"
            return true;
        });
        Assert.DoesNotContain("PL/Oświęcim", GeoPlaces.Matching("Auschwitz").Cities);
    }

    [Theory]
    [InlineData("DE", "Munich", "München")]
    [InlineData("IT", "Milan", "Mailand")]
    [InlineData("IT", "Rome", "Rom")]
    [InlineData("BE", "Liège", "Lüttich")]
    [InlineData("BE", "Brugge", "Brügge")]
    [InlineData("CH", "Geneva", "Genf")]
    [InlineData("CH", "Neuchâtel", "Neuenburg")]
    [InlineData("CH", "Sierre", "Siders")]
    [InlineData("FR", "Strasbourg", "Straßburg")]
    [InlineData("FR", "Nice", "Nizza")]
    [InlineData("IR", "Tehran", "Teheran")]
    [InlineData("IR", "Tabriz", "Täbris")]
    [InlineData("JP", "Tokyo", "Tokio")]
    [InlineData("EG", "Cairo", "Kairo")]
    [InlineData("IQ", "Baghdad", "Bagdad")]
    [InlineData("RU", "Yaroslavl", "Jaroslawl")]
    [InlineData("UA", "Zhytomyr", "Schytomyr")]
    [InlineData("IL", "Petaẖ Tiqva", "Petach Tikwa")]
    [InlineData("RU", "Saint Petersburg", "Sankt Petersburg")]
    [InlineData("MX", "Mexico City", "Mexiko-Stadt")]
    [InlineData("IN", "New Delhi", "Neu-Delhi")]
    [InlineData("VN", "Ho Chi Minh City", "Ho-Chi-Minh-Stadt")]
    [InlineData("AM", "Vagharshapat", "Etschmiadsin")]
    [InlineData("SY", "Tadmur", "Palmyra")]
    [InlineData("TR", "Gelibolu", "Gallipoli")]
    public void A_German_name_German_really_says_stays(string code, string stored, string german)
    {
        Assert.Equal(german, Localization.Languages.In("de", () => GeoPlaces.CityName(code, stored)));
    }

    [Fact]
    public void A_newer_dump_of_GeoNames_changes_none_of_the_towns_MatPhoto_stores()
    {
        // Bludenz has fewer than 15,000 people in the dump of 16.12.2026, Vitebsk is "Viciebsk" there: both stay as before, Vitebsk with its German name
        var bludenz = GeoPlaces.Nearest(47.1548, 9.8225);
        Assert.Equal(("Bludenz", "Vorarlberg", "AT"), (bludenz!.City, bludenz.Region, bludenz.CountryCode));
        var vitebsk = GeoPlaces.Nearest(55.1904, 30.2049);
        Assert.Equal(("Vitebsk", "Wizebsk"), (vitebsk!.City, vitebsk.GermanCity));
        Assert.Equal("Wizebsk", Localization.Languages.In("de", () => GeoPlaces.CityName("BY", "Vitebsk")));
    }

    [Fact]
    public void The_line_of_a_place_leaves_out_a_region_named_as_its_town_in_either_language()
    {
        string In(string language, string? code, string? city, string? region, string? country) => Localization.Languages.In(language, () => GeoPlaces.Line(code, city, region, country));

        // a region named as its town is left out by the stored names, whatever their German names: Varna is "Warna" as a town and has none as a region
        Assert.Equal("Vienna, Austria", In("en", "AT", "Vienna", "Vienna", "Austria"));
        Assert.Equal("Wien, Österreich", In("de", "AT", "Vienna", "Vienna", "Austria"));
        Assert.Equal("Warna, Bulgarien", In("de", "BG", "Varna", "Varna", "Bulgaria"));
        Assert.Equal("Genf, Schweiz", In("de", "CH", "Geneva", "Geneva", "Switzerland"));
        Assert.Equal("Luxemburg", In("de", "LU", "Luxembourg", "Luxembourg", "Luxembourg"));
        Assert.Equal("Luxembourg", In("en", "LU", "Luxembourg", "Luxembourg", "Luxembourg"));

        // the three parts otherwise; the country only with its code
        Assert.Equal("München, Bayern, Deutschland", In("de", "DE", "Munich", "Bavaria", "Germany"));
        Assert.Equal("Munich, Bavaria, Germany", In("en", "DE", "Munich", "Bavaria", "Germany"));
        Assert.Equal("Bussolengo, Italien", In("de", "IT", "Bussolengo", null, "Italy"));
        Assert.Equal("Deutschland", In("de", "DE", null, null, "Germany"));
        Assert.Equal("Munich, Bavaria", In("de", null, "Munich", "Bavaria", "Germany"));
        Assert.Equal(string.Empty, In("de", null, null, null, null));
    }

    [Theory]
    [InlineData("album:12", "album", 12L, null)]
    [InlineData("list:4", "list", 4L, null)]
    [InlineData("place:DE/Berlin", "place", null, "DE/Berlin")]
    [InlineData("search:hochzeit 2023", "search", null, "hochzeit 2023")]
    [InlineData("videos", "videos", null, null)]
    [InlineData("album:x", "all", null, null)]
    [InlineData("drop table", "all", null, null)]
    public void A_scope_is_read_from_its_text(string text, string kind, long? id, string? value)
    {
        var scope = MediaScope.Parse(text);
        Assert.Equal((kind, id, value), (scope.Kind, scope.Id, scope.Value));
    }

    [Fact]
    public void Photos_and_folders_are_recognised()
    {
        Assert.True(MediaFormats.IsMedia("IMG_1.HEIC"));
        Assert.True(MediaFormats.IsMedia("clip.MOV"));
        Assert.False(MediaFormats.IsMedia("._IMG_1.jpg"));
        Assert.False(MediaFormats.IsMedia("notes.txt"));
        Assert.False(MediaFormats.IsScanned("@eaDir"));
        Assert.False(MediaFormats.IsScanned(MediaFormats.TrashFolder));
        Assert.False(MediaFormats.IsScanned("Backup", MediaFormats.ParseExcluded("Backup; tmp")));
        Assert.True(MediaFormats.IsScanned("2023"));
    }

    [Fact]
    public void An_album_choice_of_the_review_says_where_it_lies_when_another_one_has_its_name()
    {
        var labels = ImportService.AlbumLabels([
            new AlbumChoice(1, "2023.11.09 Hochzeit", 10, null, "2023/2023.11.09 Hochzeit", "NAS"),
            new AlbumChoice(2, "Urlaub", 10, null, "2022/Urlaub", "NAS"),
            new AlbumChoice(3, "Urlaub", 10, null, "2023/Urlaub", "NAS"),
            new AlbumChoice(4, "Sommer", 10, null, "Sommer", "NAS"),
            new AlbumChoice(5, "Sommer", 11, null, "Sommer", "Familie"),
        ]);
        Assert.Equal("2023.11.09 Hochzeit", labels[1]);
        Assert.Equal(("2022/Urlaub", "2023/Urlaub"), (labels[2], labels[3]));
        Assert.Equal(("NAS / Sommer", "Familie / Sommer"), (labels[4], labels[5]));
    }

    [Fact]
    public void A_file_skipped_is_neither_imported_nor_discarded_and_a_file_discarded_or_imported_by_the_person_acts_in_a_group_switched_off()
    {
        var on = new ImportGroup { Include = true, Fate = ImportFate.Import };
        var off = new ImportGroup { Include = false, Fate = ImportFate.Import };
        var discarding = new ImportGroup { Include = true, Fate = ImportFate.Discard };
        IReadOnlyList<InboxRule> none = [];
        Assert.Equal((true, false), (ImportService.Imports(new ImportItem(), on, none), ImportService.Discards(new ImportItem(), on)));
        Assert.Equal((false, false), (ImportService.Imports(new ImportItem { Fate = ImportFate.Skip }, on, none), ImportService.Discards(new ImportItem { Fate = ImportFate.Skip }, on)));
        Assert.Equal((false, false), (ImportService.Imports(new ImportItem { Fate = ImportFate.Skip }, discarding, none),
            ImportService.Discards(new ImportItem { Fate = ImportFate.Skip }, discarding)));
        Assert.Equal((true, false), (ImportService.Imports(new ImportItem { Fate = ImportFate.Reject }, discarding, none),
            ImportService.Discards(new ImportItem { Fate = ImportFate.Reject }, discarding)));
        Assert.Equal((false, false), (ImportService.Imports(new ImportItem(), off, none), ImportService.Discards(new ImportItem(), off)));
        Assert.Equal((false, true), (ImportService.Imports(new ImportItem { Fate = ImportFate.Discard }, off, none), ImportService.Discards(new ImportItem { Fate = ImportFate.Discard }, off)));

        // an album skipped: a photo the person imports (or rejects) out of it is imported, one a rule rejected waits with the album
        Assert.True(ImportService.Imports(new ImportItem { Fate = ImportFate.Import }, off, none));
        Assert.True(ImportService.Imports(new ImportItem { Fate = ImportFate.Reject }, off, none));
        IReadOnlyList<InboxRule> rules = [new InboxRule { Kinds = ["screenshots"], Then = InboxRuleAction.Reject }, new InboxRule { Kinds = ["videos"], Then = InboxRuleAction.Suggest }];
        var byRule = new ImportItem { Fate = ImportFate.Reject, RuleIndex = 0 };
        Assert.Equal((true, false, true), (ImportService.RuleGave(byRule, rules), ImportService.Imports(byRule, off, rules), ImportService.Imports(byRule, on, rules)));
        var kept = new ImportItem { Fate = ImportFate.Reject, RuleIndex = 0, RuleDismissed = true };
        var suggested = new ImportItem { Fate = ImportFate.Reject, RuleIndex = 1 };
        Assert.Equal((false, true, false, true), (ImportService.RuleGave(kept, rules), ImportService.Imports(kept, off, rules), ImportService.RuleGave(suggested, rules),
            ImportService.Imports(suggested, off, rules)));
        Assert.False(ImportService.CanSkip(new ImportSession { Source = ImportSource.Upload }));
        Assert.True(ImportService.CanSkip(new ImportSession { Source = ImportSource.Upload, SourceStorageId = 1 }));
        Assert.True(ImportService.CanSkip(new ImportSession { Source = ImportSource.Storage, SourceStorageId = 1 }));
    }

    [Fact]
    public void The_card_of_a_done_import_names_the_album_its_files_went_into()
    {
        ImportItemView File(long id, ImportItemState state, string? target) => new(id, $"IMG_{id}.JPG", $"Imports/Kamera/IMG_{id}.JPG", 1, MediaType.Photo, MediaTraits.None,
            null, DateSource.None, null, null, null, string.Empty, false, null, null, state, null, target, 0, 0);
        ImportGroupView Group(params ImportItemView[] items) => new(1, 1, "2026.05.03 Munich", null, null, null, "time", true, null, items);

        // an album chosen in the review: the folder the files went into, not the name the analysis suggested
        Assert.Equal("2026.05 Urlaub", Pages.Import.ReviewModel.DoneTitle(Group(File(1, ImportItemState.Failed, null), File(2, ImportItemState.Imported, "Reisen/2026.05 Urlaub/IMG_2.JPG"))));
        Assert.Equal("2026.05.03 Ausflug", Pages.Import.ReviewModel.DoneTitle(Group(File(1, ImportItemState.Imported, "2026.05.03 Ausflug/IMG_1.JPG"))));

        // nothing imported, or into the top of the library (no folder to name): the name of the review
        Assert.Equal("2026.05.03 Munich", Pages.Import.ReviewModel.DoneTitle(Group(File(1, ImportItemState.Discarded, null))));
        Assert.Equal("2026.05.03 Munich", Pages.Import.ReviewModel.DoneTitle(Group(File(1, ImportItemState.Imported, "IMG_1.JPG"))));
    }

    [Fact]
    public void The_import_suggests_albums_by_time_place_and_type()
    {
        var options = new LibraryOptions(null, ".cache", 480, 2048, 82, "yyyy.MM.dd", 8, 50, 6, 0);
        var hamburg = (53.5511, 9.9937);
        var munich = (48.1374, 11.5755);
        var items = new List<ImportItem>();
        void Add(DateTime? taken, (double, double)? where, MediaTraits traits = MediaTraits.None, string? city = null, string? folder = null)
            => items.Add(new ImportItem
            {
                Id = items.Count + 1, State = ImportItemState.Ready, TakenDate = taken, DateSource = taken is null ? DateSource.FileDate : DateSource.Exif,
                Latitude = where?.Item1, Longitude = where?.Item2, Traits = traits, City = city, SourceFolder = folder,
            });

        for (var i = 0; i < 5; i++)
        {
            Add(new DateTime(2023, 11, 9, 13, 0, 0).AddMinutes(i * 30), hamburg, city: "Hamburg");
        }

        for (var i = 0; i < 3; i++)
        {
            Add(new DateTime(2023, 11, 9, 20, 0, 0).AddMinutes(i * 10), munich, city: "Munich"); // the same day, far away: another album
        }

        Add(new DateTime(2023, 11, 20, 9, 0, 0), null, MediaTraits.Screenshot);
        Add(null, null);
        items.Add(new ImportItem { Id = 99, State = ImportItemState.Ready, TakenDate = new DateTime(2023, 11, 9), DuplicateOfMediaId = 7 });

        var groups = ImportService.Suggest(items, options, new DateOnly(2026, 1, 1));
        Assert.Equal(["2023.11.09 Hamburg", "2023.11.09 Munich", "2023.11.01 Screenshots", "2026.01.01 Undated"],
            groups.Select(g => Languages(g.Group.Name)));
        Assert.Equal([5, 3, 1, 1], groups.Select(g => g.Items.Count));
        Assert.DoesNotContain(groups.SelectMany(g => g.Items), i => i.Id == 99);
        Assert.Equal("place", groups[0].Group.Reason);

        static string Languages(string name) => name.Replace("Bildschirmfotos", "Screenshots").Replace("Ohne Datum", "Undated");
    }

    [Fact]
    public void The_import_names_its_albums_by_the_town_in_the_language_it_works_in()
    {
        var options = new LibraryOptions(null, ".cache", 480, 2048, 82, "yyyy.MM.dd", 8, 50, 6, 0);
        var items = new List<ImportItem>();
        void Add(DateTime taken, (double, double) where, string? city, string country)
            => items.Add(new ImportItem
            {
                Id = items.Count + 1, State = ImportItemState.Ready, TakenDate = taken, DateSource = DateSource.Exif, Latitude = where.Item1, Longitude = where.Item2,
                City = city, Country = country,
            });
        for (var i = 0; i < 3; i++)
        {
            Add(new DateTime(2026, 5, 3, 10, 0, 0).AddMinutes(i * 20), (48.1374, 11.5755), "Munich", "Germany");
        }

        Add(new DateTime(2026, 5, 20, 10, 0, 0), (45.4690, 10.8537), "Bussolengo", "Italy");
        Add(new DateTime(2026, 6, 9, 10, 0, 0), (43.0, 12.0), null, "Italy"); // no town near: the country names it

        // German: "2026.05.03 München"; what is stored stays the name of GeoNames – the place of the group as its files'
        var german = Localization.Languages.In("de", () => ImportService.Suggest(items, options, new DateOnly(2026, 12, 16)));
        Assert.Equal(["2026.05.03 München", "2026.05.20 Bussolengo", "2026.06.09 Italien"], german.Select(g => g.Group.Name));
        Assert.Equal(["Munich", "Bussolengo", "Italy"], german.Select(g => g.Group.Place));
        Assert.All(items, i => Assert.True(i.City is null or "Munich" or "Bussolengo"));
        Assert.Equal("München", Localization.Languages.In("de", () => ImportService.PlaceName("Munich", items.Select(i => (i.City, i.Country)))));
        Assert.Equal("Italien", Localization.Languages.In("de", () => ImportService.PlaceName("Italy", items.Select(i => (i.City, i.Country)))));

        // English: as stored
        var english = Localization.Languages.In("en", () => ImportService.Suggest(items, options, new DateOnly(2026, 12, 16)));
        Assert.Equal(["2026.05.03 Munich", "2026.05.20 Bussolengo", "2026.06.09 Italy"], english.Select(g => g.Group.Name));
        Assert.Null(ImportService.PlaceName(null, []));
    }

    [Fact]
    public void The_name_of_a_source_folder_names_its_album()
    {
        var options = new LibraryOptions(null, ".cache", 480, 2048, 82, "yyyy.MM.dd", 8, 50, 6, 0);
        var items = Enumerable.Range(0, 3).Select(i => new ImportItem
        {
            Id = i + 1, State = ImportItemState.Ready, TakenDate = new DateTime(2024, 7, 14, 10, i, 0), DateSource = DateSource.Exif, SourceFolder = "Fotos/Gardasee mit Oma",
        }).ToList();
        var group = Assert.Single(ImportService.Suggest(items, options, new DateOnly(2026, 1, 1)));
        Assert.Equal("2024.07.14 Gardasee mit Oma", group.Group.Name);
        Assert.Equal("folder", group.Group.Reason);
    }

    [Fact]
    public void A_folder_a_person_made_is_one_album_whatever_the_camera_clock_says()
    {
        var options = new LibraryOptions(null, ".cache", 480, 2048, 82, "yyyy.MM.dd", 8, 50, 6, 0);
        var items = new List<ImportItem>();
        void Add(string folder, DateTime? taken, string? name = null)
            => items.Add(new ImportItem
            {
                Id = items.Count + 1, State = ImportItemState.Ready, TakenDate = taken, DateSource = taken is null ? DateSource.FileDate : DateSource.Exif,
                SourceFolder = folder, FileName = name ?? $"IMG_{items.Count + 1:0000}.jpg",
            });

        // two folders of a camera that was never set: the same night, taken in turns
        var night = new DateTime(2006, 1, 2, 0, 1, 0);
        for (var i = 0; i < 6; i++)
        {
            Add(i % 2 == 0 ? "2008 Familie Olleck" : "2008 Klassenkameraden", night.AddMinutes(i * 7));
        }

        // a holiday in day folders, a festival with one video a month later, a photo without a date
        Add("2010 Urlaub Berlin/20100127", new DateTime(2010, 1, 27, 23, 0, 0));
        Add("2010 Urlaub Berlin/20100131", new DateTime(2010, 1, 31, 12, 0, 0));
        Add("2007 Wacken", new DateTime(2007, 7, 5, 21, 0, 0));
        Add("2007 Wacken", new DateTime(2007, 8, 4, 21, 0, 0));
        Add("2009 Weihnachten", new DateTime(2009, 12, 24, 13, 0, 0));
        Add("2009 Weihnachten", null, "Bild 015.jpg");

        // the folders of a phone name no album: they go by time
        Add("DCIM/100APPLE", new DateTime(2024, 5, 1, 10, 0, 0));
        Add("DCIM/100APPLE", new DateTime(2024, 5, 9, 10, 0, 0));

        var groups = ImportService.Suggest(items, options, new DateOnly(2026, 1, 1));
        Assert.Equal(
            ["2008 Familie Olleck", "2008 Klassenkameraden", "2007.07.05 Wacken", "2009.12.24 Weihnachten", "2010.01.27 Urlaub Berlin", "2024.05.01", "2024.05.09"],
            groups.Select(g => g.Group.Name));
        Assert.Equal([3, 3, 2, 2, 2, 1, 1], groups.Select(g => g.Items.Count));
        Assert.Equal(["folder", "folder", "folder", "folder", "folder", "time", "time"], groups.Select(g => g.Group.Reason));
    }

    [Fact]
    public void The_places_of_a_group_read_as_towns_and_their_country()
    {
        (string?, string?) P(string? city, string? country) => (city, country);
        Localization.Languages.In("en", () =>
        {
            Assert.Null(AlbumText.Places([P(null, null), P(null, null)]));
            Assert.Equal("Berlin, Potsdam · Germany", AlbumText.Places([P("Potsdam", "Germany"), P("Berlin", "Germany"), P("Berlin", "Germany"), P(null, null)]));
            Assert.Equal("Munich, Salzburg", AlbumText.Places([P("Munich", "Germany"), P("Munich", "Germany"), P("Salzburg", "Austria")]));
            Assert.Equal("A, B, C +1 · Italy", AlbumText.Places([P("A", "Italy"), P("B", "Italy"), P("C", "Italy"), P("D", "Italy")]));
            Assert.Equal("Germany", AlbumText.Places([P(null, "Germany")]));
            return true;
        });

        // in German the names GeoNames has in German (stored are the others)
        Localization.Languages.In("de", () =>
        {
            Assert.Equal("Berlin, Potsdam · Deutschland", AlbumText.Places([P("Potsdam", "Germany"), P("Berlin", "Germany"), P("Berlin", "Germany")]));
            Assert.Equal("München, Salzburg", AlbumText.Places([P("Munich", "Germany"), P("Munich", "Germany"), P("Salzburg", "Austria")]));
            Assert.Equal("Mailand, Bussolengo · Italien", AlbumText.Places([P("Milan", "Italy"), P("Milan", "Italy"), P("Bussolengo", "Italy")]));
            Assert.Equal("Deutschland", AlbumText.Places([P(null, "Germany")]));
            return true;
        });
    }

    [Theory]
    [InlineData("2010 Urlaub Berlin/20100127", "2010 Urlaub Berlin")]
    [InlineData("Reise/2010-01-27", "Reise")]
    [InlineData("Fotos/Gardasee mit Oma", "Fotos/Gardasee mit Oma")]
    [InlineData("DCIM/100CANON", null)]
    [InlineData("WhatsApp Images", null)]
    [InlineData("Fotos/2010", null)]
    [InlineData("20100127", null)]
    [InlineData(null, null)]
    public void The_album_folder_of_an_import_leaves_out_days_and_the_folders_of_devices(string? source, string? expected)
        => Assert.Equal(expected, AlbumNames.AlbumFolderOf(source));

    [Fact]
    public void Similar_pictures_have_close_hashes_and_different_ones_do_not()
    {
        using var a = new MagickImage("plasma:#ff8040-#2040a0", 400, 300);
        using var b = a.Clone();
        b.Resize(200, 150);
        b.Quality = 40;
        using var c = new MagickImage("plasma:#20a040-#a02080", 400, 300);
        var ha = ImageRenderer.DifferenceHash(a);
        var hb = ImageRenderer.DifferenceHash(b);
        var hc = ImageRenderer.DifferenceHash(c);
        Assert.True(ImageRenderer.Distance(ha, hb) <= 6, $"{ImageRenderer.Distance(ha, hb)}");
        Assert.True(ImageRenderer.Distance(ha, hc) > 12, $"{ImageRenderer.Distance(ha, hc)}");
    }

    [Fact]
    public async Task A_photo_is_read_with_its_date_camera_place_and_thumbnails()
    {
        using var folder = new TempFolder();
        var file = Path.Combine(folder.Root, "IMG_0001.jpg");
        using (var image = new MagickImage("plasma:#ff8040-#2040a0", 1200, 900))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Make, "Apple");
            exif.SetValue(ExifTag.Model, "iPhone 15 Pro");
            exif.SetValue(ExifTag.DateTimeOriginal, "2023:11:09 14:22:33");
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            exif.SetValue(ExifTag.GPSLatitudeRef, "N");
            exif.SetValue(ExifTag.GPSLatitude, [new Rational(53, 1), new Rational(33, 1), new Rational(4, 1)]);
            exif.SetValue(ExifTag.GPSLongitudeRef, "E");
            exif.SetValue(ExifTag.GPSLongitude, [new Rational(9, 1), new Rational(59, 1), new Rational(37, 1)]);
            image.SetProfile(exif);
            image.Orientation = Orientation.RightTop;
            image.Write(file);
        }

        var data = Path.Combine(folder.Root, "data");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["DataDirectory"] = data, ["StorageRoot"] = folder.Root }).Build();
        var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(configuration).AddDataProtection().Services.AddHttpClient().BuildServiceProvider();
        var settings = new LibrarySettings(services.GetRequiredService<IServiceScopeFactory>());
        settings.Reload(new SystemSetting());
        var connections = new StorageConnections(services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(), services.GetRequiredService<IHttpClientFactory>(), configuration);
        var cache = new ThumbnailCache(settings, connections, services.GetRequiredService<IServiceScopeFactory>(), configuration, NullLogger<ThumbnailCache>.Instance);
        var indexer = new MediaIndexer(cache, new VideoTools(NullLogger<VideoTools>.Instance), settings, configuration, NullLogger<MediaIndexer>.Instance);

        var provider = new LocalProvider(folder.Root, data);
        var facts = await indexer.IndexAsync(provider, "IMG_0001.jpg", new FileInfo(file).Length, File.GetLastWriteTimeUtc(file), null, CancellationToken.None);

        Assert.Equal(new DateTime(2023, 11, 9, 14, 22, 33), facts.TakenDate);
        Assert.Equal(DateSource.Exif, facts.DateSource);
        Assert.Equal("iPhone 15 Pro", facts.CameraModel);
        Assert.Equal((900, 1200), (facts.Width, facts.Height)); // turned by the orientation of the camera
        Assert.Equal("DE", facts.Place?.CountryCode);
        Assert.True(facts.ThumbReady);
        Assert.Equal(64, facts.ContentHash.Length);
        var thumb = await cache.ReadAsync(facts.ContentHash, ThumbKind.Thumb, CancellationToken.None);
        Assert.NotNull(thumb);
        using var tile = new MagickImage(thumb);
        Assert.Equal(480u, tile.Height);
        Assert.Equal(360u, tile.Width);
    }
}
