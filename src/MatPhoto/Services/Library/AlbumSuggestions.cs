using System.Text.RegularExpressions;
using MatPhoto.Data;
using MatPhoto.Localization;

namespace MatPhoto.Services.Library;

/// <summary>
/// So many photos were taken on a day at a place (rounded to about a kilometre; null: no place known). Of 0 photos: somebody was there, but how many they took is
/// not known here.
/// </summary>
public sealed record Sight(DateOnly Day, double? Latitude, double? Longitude, int Count = 1);

/// <summary>An album of the library the files go into, with the days and places of its photos.</summary>
public sealed record KnownAlbum(long Id, string Path, string Name, DateOnly? Date, IReadOnlyList<Sight> Sights);

/// <summary>
/// Which albums an import suggests. The backup of a device and every import over more than 60 days get the albums of a life with a phone: one per trip, one per
/// big day at home, the rest one per month ("2026.12 Alltag"), the screenshots one per year; every other import keeps the rule of
/// <see cref="ImportService.Suggest"/> (time and place). A folder with a name stays an album in both, a Live Photo is one thing in both, and an album that is
/// there already takes its files. Pure logic: what the library has comes in as <see cref="Sight"/>s and <see cref="KnownAlbum"/>s.
/// </summary>
public static partial class AlbumSuggestions
{
    /// <summary>An import over more days than this is sorted like the backup of a device.</summary>
    public const int LongImportDays = 60;

    /// <summary>How far around the days of an import the library says where home is.</summary>
    public const int HomeMonths = 6;

    /// <summary>Fewer days with a place at the best circle: no home is known, so no trips.</summary>
    public const int MinHomeDays = 10;

    /// <summary>The circle that is home, in kilometres.</summary>
    public const double HomeKm = 25;

    public const int MinTripFiles = 5;

    /// <summary>So many days without any photo a trip bridges; also how far beside its days an album of the trip may lie.</summary>
    public const int TripPauseDays = 2;

    /// <summary>Days with photos but no place belong to a trip when the days away around them are at most so far apart.</summary>
    public const int TripBlindDays = 5;

    /// <summary>An album of the same day is the album of a day only this near.</summary>
    public const double DayKm = 10;

    /// <summary>More new albums than this go into folders per year.</summary>
    public const int YearFolderAlbums = 12;

    /// <summary>Two albums no more than this apart are equally near: none is chosen.</summary>
    private const double TieKm = 1;

    // ---- Live Photos ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The videos of the Live Photos among the files, each with its photo. The files of a device say it themselves (<paramref name="assets"/>: the photo of the
    /// phone a file belongs to and whether it is its short video) – there a single video beside a single photo of the same name is never one. All others: the
    /// same name in the same folder (<paramref name="nameOf"/>, else where they lie), a video of at most five seconds (<see cref="MediaTraits.LiveVideo"/>,
    /// which the analysis gives it).
    /// </summary>
    public static Dictionary<ImportItem, ImportItem> Pairs(IReadOnlyList<ImportItem> items, IReadOnlyDictionary<ImportItem, (string Asset, bool Video)>? assets = null,
        Func<ImportItem, string>? nameOf = null)
    {
        nameOf ??= i => Path.ChangeExtension(i.SourcePath, null);
        var pairs = new Dictionary<ImportItem, ImportItem>();
        var known = assets ?? new Dictionary<ImportItem, (string Asset, bool Video)>();
        foreach (var asset in known.GroupBy(a => a.Value.Asset, StringComparer.Ordinal))
        {
            var photo = asset.Where(a => !a.Value.Video && a.Key.Type == MediaType.Photo).Select(a => a.Key).FirstOrDefault();
            var video = asset.Where(a => a.Value.Video).Select(a => a.Key).FirstOrDefault();
            if (photo is not null && video is not null)
            {
                pairs[video] = photo;
            }
        }

        foreach (var name in items.Where(i => !known.ContainsKey(i)).GroupBy(nameOf, StringComparer.OrdinalIgnoreCase))
        {
            var photo = name.FirstOrDefault(i => i.Type == MediaType.Photo && (i.Traits & MediaTraits.Raw) == 0) ?? name.FirstOrDefault(i => i.Type == MediaType.Photo);
            var video = name.FirstOrDefault(i => i.Type == MediaType.Video && (i.Traits & MediaTraits.LiveVideo) != 0);
            if (photo is not null && video is not null)
            {
                pairs[video] = photo;
            }
        }

        return pairs;
    }

    /// <summary>The Live Photos among the files (<see cref="Pairs"/>), marked as such: from now on only the video of one is a <see cref="MediaTraits.LiveVideo"/>.</summary>
    public static Dictionary<ImportItem, ImportItem> Mark(IReadOnlyList<ImportItem> items, IReadOnlyDictionary<ImportItem, (string Asset, bool Video)>? assets = null,
        Func<ImportItem, string>? nameOf = null)
    {
        var pairs = Pairs(items, assets, nameOf);
        foreach (var item in items)
        {
            item.Traits &= ~(MediaTraits.LivePhoto | MediaTraits.LiveVideo);
        }

        foreach (var (video, photo) in pairs)
        {
            video.Traits |= MediaTraits.LiveVideo;
            photo.Traits |= MediaTraits.LivePhoto;
        }

        return pairs;
    }

    // ---- the suggestion ------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The albums for the files of an import, by date, each with the album of the library it goes into when there is one. <paramref name="videos"/>: the videos of
    /// the Live Photos (<see cref="Pairs"/>); <paramref name="around"/>: the photos the person sees half a year around the files; <paramref name="albums"/>: those
    /// of the library the files go into; <paramref name="targetFolder"/>: where new albums go.
    /// </summary>
    public static List<(ImportGroup Group, List<ImportItem> Items)> Suggest(IReadOnlyList<ImportItem> items, IReadOnlyDictionary<ImportItem, ImportItem> videos, bool device,
        LibraryOptions options, DateOnly today, IReadOnlyList<Sight> around, IReadOnlyList<KnownAlbum> albums, string targetFolder = "")
    {
        bool Usable(ImportItem item) => item.State == ImportItemState.Ready && item.DuplicateOfMediaId is null && item.DuplicateOfItemId is null;
        var usable = items.Where(Usable).ToList();

        // the video of a Live Photo is counted nowhere and comes to its photo at the end: whatever becomes of one, both go the same way
        var followers = usable.Where(i => videos.TryGetValue(i, out var photo) && Usable(photo)).ToLookup(i => videos[i]);
        var leads = usable.Where(i => !(videos.TryGetValue(i, out var photo) && Usable(photo))).ToList();

        var homes = new Homes([.. around, .. leads.Where(i => IsDated(i) && !IsScreenshot(i)).Select(SightOf)]);
        var matcher = new Matcher(albums, homes, options, targetFolder);
        var result = device || IsLong(leads) ? ByLife(leads, options, today, around, homes, matcher) : ImportService.Suggest(leads, options, today);
        foreach (var (group, members) in result)
        {
            // the albums of the same day of the plain rule, too: only near it (two events on one day are two albums)
            if (group is { Reason: "time" or "place", StartDate: { } start })
            {
                group.ExistingAlbumId = matcher.Day(DateOnly.FromDateTime(start), members)?.Id;
            }

            members.AddRange(members.ToList().SelectMany(m => followers[m]));
        }

        return result;
    }

    /// <summary>Whether the files that no named folder holds together were taken over more than <see cref="LongImportDays"/>.</summary>
    private static bool IsLong(IReadOnlyList<ImportItem> items)
    {
        var dates = items.Where(i => IsDated(i) && AlbumNames.AlbumFolderOf(i.SourceFolder) is null).Select(i => i.TakenDate!.Value).ToList();
        return dates.Count > 1 && dates.Max() - dates.Min() > TimeSpan.FromDays(LongImportDays);
    }

    private static List<(ImportGroup Group, List<ImportItem> Items)> ByLife(IReadOnlyList<ImportItem> leads, LibraryOptions options, DateOnly today, IReadOnlyList<Sight> around,
        Homes homes, Matcher matcher)
    {
        // a folder a person named is an album, a file without any date waits in "Ohne Datum": the plain rule makes both
        var apart = leads.Where(i => AlbumNames.AlbumFolderOf(i.SourceFolder) is not null || (!IsDated(i) && !(IsScreenshot(i) && i.TakenDate is not null))).ToHashSet();
        var plain = ImportService.Suggest([.. apart], options, today);
        var result = plain.Where(g => g.Group.Reason != "nodate").ToList();
        var rest = leads.Where(i => !apart.Contains(i)).ToList();

        // ---- the screenshots of a year
        foreach (var year in rest.Where(IsScreenshot).GroupBy(i => i.TakenDate!.Value.Year))
        {
            var group = ImportService.Describe([.. year], "screenshots", options);
            group.Name = ScreenshotsName(year.Key);
            group.ExistingAlbumId = matcher.Named(InEveryLanguage(() => ScreenshotsName(year.Key)), group)?.Id;
            result.Add((group, [.. year.OrderBy(i => i.TakenDate)]));
        }

        // ---- the days, each at home, away or without a place
        var days = rest.Where(i => !IsScreenshot(i)).GroupBy(DayOf).OrderBy(d => d.Key)
            .Select(d => new Day(d.Key, [.. d.OrderBy(i => i.TakenDate)], homes.IsAway(d.Key, d.Select(SightOf), options.ImportDistanceKm))).ToList();
        var home = new List<ImportItem>();
        foreach (var part in Trips(days))
        {
            var files = part.Days.SelectMany(d => d.Items).ToList();
            if (part.Trip && matcher.Trip(files) is var album && (album is not null || files.Count >= MinTripFiles))
            {
                var group = ImportService.Describe(files, "trip", options);
                group.Place = PlaceOf(part.Days);
                group.Name = NameOf(group, files, options);
                group.ExistingAlbumId = album?.Id;
                result.Add((group, files));
            }
            else
            {
                home.AddRange(files);
            }
        }

        // ---- the big days at home, and the files of a day whose album is there
        var many = BigDay(around, days, homes, options.ImportDistanceKm);
        var everyday = new List<ImportItem>();
        foreach (var run in ImportService.Runs([.. home.OrderBy(i => i.TakenDate)], options))
        {
            var album = matcher.Day(DayOf(run[0]), run, sure: run.Count < many);
            if (album is not null && result.FirstOrDefault(r => r.Group.Reason == "day" && r.Group.ExistingAlbumId == album.Id) is { Items: { } same })
            {
                same.AddRange(run);
                ImportService.Recount(result.First(r => r.Items == same).Group, same);
            }
            else if (album is not null || run.Count >= many)
            {
                var group = ImportService.Describe(run, "day", options);
                group.ExistingAlbumId = album?.Id;
                result.Add((group, run));
            }
            else
            {
                everyday.AddRange(run);
            }
        }

        // ---- the rest of a month
        foreach (var month in everyday.GroupBy(i => new DateOnly(i.TakenDate!.Value.Year, i.TakenDate.Value.Month, 1)))
        {
            var files = month.OrderBy(i => i.TakenDate).ToList();
            var group = ImportService.Describe(files, "month", options);
            group.Name = MonthName(month.Key, options);
            group.ExistingAlbumId = matcher.Named(InEveryLanguage(() => MonthName(month.Key, options)), group)?.Id;
            result.Add((group, files));
        }

        result = [.. result.OrderBy(r => r.Group.StartDate ?? DateTime.MaxValue).ThenBy(r => r.Group.Name, StringComparer.OrdinalIgnoreCase),
            .. plain.Where(g => g.Group.Reason == "nodate")];
        for (var i = 0; i < result.Count; i++)
        {
            result[i].Group.Position = i + 1;
        }

        return result;
    }

    private const int BigDayAtLeast = 30;

    private sealed record Day(DateOnly Date, List<ImportItem> Items, bool? Away);

    /// <summary>
    /// The days in a row that are a trip, and the others: days away with at most <see cref="TripPauseDays"/> without photos in between; days without any place
    /// between two days away at most <see cref="TripBlindDays"/> apart belong to it.
    /// </summary>
    private static List<(bool Trip, List<Day> Days)> Trips(List<Day> days)
    {
        var away = days.Select(d => d.Away == true).ToArray();
        for (var i = 0; i < days.Count; i++)
        {
            if (days[i].Away is null)
            {
                var before = days.FindLastIndex(i, i + 1, d => d.Away is not null);
                var after = days.FindIndex(i, d => d.Away is not null);
                away[i] = before >= 0 && after >= 0 && days[before].Away == true && days[after].Away == true
                    && days[after].Date.DayNumber - days[before].Date.DayNumber <= TripBlindDays;
            }
        }

        var parts = new List<(bool Trip, List<Day> Days)>();
        for (var i = 0; i < days.Count; i++)
        {
            var goesOn = parts.Count > 0 && parts[^1].Trip == away[i] && (!away[i] || days[i].Date.DayNumber - days[i - 1].Date.DayNumber <= TripPauseDays + 1);
            if (goesOn)
            {
                parts[^1].Days.Add(days[i]);
            }
            else
            {
                parts.Add((away[i], [days[i]]));
            }
        }

        return parts;
    }

    /// <summary>Where a trip was: the town most of its days were spent at when those are at least 40 % of them, else the country of most days (the stored names).</summary>
    private static string? PlaceOf(List<Day> days)
    {
        static string? Most(IEnumerable<string?> names) => names.Where(n => n is not null).GroupBy(n => n).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        var towns = days.Select(d => Most(d.Items.Select(i => i.City))).ToList();
        var town = Most(towns);
        return town is not null && towns.Count(t => t == town) * 10 >= towns.Count(t => t is not null) * 4 ? town : Most(days.Select(d => Most(d.Items.Select(i => i.Country)))) ?? town;
    }

    /// <summary>
    /// From how many files in a row a day at home is an album of its own: more than on 39 of 40 days at home (about one day in six weeks), at least 30, at most 60.
    /// </summary>
    private static int BigDay(IReadOnlyList<Sight> around, List<Day> days, Homes homes, double distanceKm)
    {
        var counts = around.Concat(days.SelectMany(d => d.Items).Select(SightOf)).GroupBy(s => s.Day)
            .Where(d => homes.IsAway(d.Key, d, distanceKm) != true).Select(d => d.Sum(s => s.Count)).Where(n => n > 0).Order().ToList();
        return counts.Count == 0 ? BigDayAtLeast : Math.Clamp(counts[(int)(0.975 * (counts.Count - 1))], BigDayAtLeast, 60);
    }

    private static DateOnly DayOf(ImportItem item) => DateOnly.FromDateTime(item.TakenDate!.Value);

    private static Sight SightOf(ImportItem item) => new(DayOf(item), item.Latitude, item.Longitude);

    private static bool IsDated(ImportItem item) => item.TakenDate is not null && item.DateSource != DateSource.FileDate;

    private static bool IsScreenshot(ImportItem item) => (item.Traits & MediaTraits.Screenshot) != 0;

    // ---- names ---------------------------------------------------------------------------------------------------------------------------------

    private static string NameOf(ImportGroup group, IReadOnlyList<ImportItem> files, LibraryOptions options)
        => AlbumNames.Compose(group.StartDate is { } start ? DateOnly.FromDateTime(start) : null,
            ImportService.PlaceName(group.Place, files.Select(i => (i.City, i.Country))), options.AlbumDateFormat);

    /// <summary>The album of the rest of a month: the date of the installation without its day, and the word ("2026.12 Alltag").</summary>
    public static string MonthName(DateOnly month, LibraryOptions options) => AlbumNames.Compose(month, Text.T("Import.Everyday"), MonthFormat(options.AlbumDateFormat));

    /// <summary>The album of the screenshots of a year ("2026 Bildschirmfotos").</summary>
    public static string ScreenshotsName(int year) => $"{year} {Text.T("Import.Screenshots")}";

    /// <summary><c>yyyy.MM.dd</c> → <c>yyyy.MM</c>, <c>dd.MM.yyyy</c> → <c>MM.yyyy</c>; a format without a month or a year: <c>yyyy.MM</c>.</summary>
    internal static string MonthFormat(string format)
    {
        var month = DayAfterRegex().Replace(DayBeforeRegex().Replace(format, string.Empty), string.Empty).Trim();
        return month.Contains('M') && month.Contains('y') ? month : "yyyy.MM";
    }

    [GeneratedRegex(@"^d+[.\-_ ]*")]
    private static partial Regex DayBeforeRegex();

    [GeneratedRegex(@"[.\-_ ]*d+")]
    private static partial Regex DayAfterRegex();

    private static List<string> InEveryLanguage(Func<string> name) => [.. Languages.Codes.Select(code => Languages.In(code, name)).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>An album that collects (the rest of a month, the screenshots): it is no album of a day or a trip, wherever its photos were taken.</summary>
    private static bool Collects(string name) => InEveryLanguage(() => Text.T("Import.Everyday")).Concat(InEveryLanguage(() => Text.T("Import.Screenshots")))
        .Any(word => name.EndsWith(" " + word, StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(name[0]));

    // ---- year folders --------------------------------------------------------------------------------------------------------------------------

    /// <summary>In <see cref="ImportSession.TargetFolder"/>: the year of an album (<c>Fotos/{year}</c>).</summary>
    public const string YearPart = "{year}";

    /// <summary>The folder new albums go into, without the part of the year, and whether there is one.</summary>
    public static (string Folder, bool Years) SplitYears(string targetFolder)
        => targetFolder == YearPart ? (string.Empty, true)
            : targetFolder.EndsWith("/" + YearPart, StringComparison.Ordinal) ? (targetFolder[..^(YearPart.Length + 1)], true)
            : (targetFolder, false);

    /// <summary><see cref="SplitYears"/> put together again.</summary>
    public static string WithYears(string folder, bool years) => !years ? folder : folder.Length == 0 ? YearPart : $"{folder}/{YearPart}";

    /// <summary>The folder a new album goes into: the year of its name (the person may have given it another), else of its first photo; without any year no year folder.</summary>
    public static string FolderFor(string targetFolder, string name, DateTime? start)
    {
        var (folder, years) = SplitYears(targetFolder);
        var year = !years ? null : AlbumNames.Parse(name).Date?.Year ?? (YearRegex().Match(name) is { Success: true } match ? int.Parse(match.Value, System.Globalization.CultureInfo.InvariantCulture) : start?.Year);
        return string.Join('/', new[] { folder, year?.ToString(System.Globalization.CultureInfo.InvariantCulture), name }.Where(part => !string.IsNullOrEmpty(part)));
    }

    [GeneratedRegex(@"^(?:19|20)\d{2}(?=$|[.\-_\s])")]
    private static partial Regex YearRegex();

    /// <summary>Whether a folder has albums in a folder per year.</summary>
    public static bool HasYears(IEnumerable<string> albumPaths, string targetFolder) => CountYears(albumPaths, targetFolder).InYears > 0;

    /// <summary>The albums of a folder that lie in a folder of their year, and the dated ones beside them.</summary>
    private static (int InYears, int Beside) CountYears(IEnumerable<string> albumPaths, string targetFolder)
    {
        var prefix = targetFolder.Length == 0 ? string.Empty : targetFolder + "/";
        int inYears = 0, beside = 0;
        foreach (var path in albumPaths.Where(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            var parts = path[prefix.Length..].Split('/');
            if (parts.Length > 1 && parts[0].Length == 4 && YearRegex().IsMatch(parts[0]))
            {
                inYears++;
            }
            else if (parts.Length == 1 && AlbumNames.Parse(parts[0]).Date is not null)
            {
                beside++;
            }
        }

        return (inYears, beside);
    }

    /// <summary>
    /// Whether the new albums go into a folder per year: when the library has them there already (at least as many albums in years as dated ones beside them), or
    /// the import makes more than <see cref="YearFolderAlbums"/>.
    /// </summary>
    public static bool UseYears(IEnumerable<string> albumPaths, string targetFolder, int newAlbums)
    {
        if (newAlbums > YearFolderAlbums)
        {
            return true;
        }

        var (inYears, beside) = CountYears(albumPaths, targetFolder);
        return inYears > 0 && inYears >= beside;
    }

    // ---- home ----------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Where home was at a time: the circle of <see cref="HomeKm"/> with photos on the most days, half a year around the month asked for (a person who moved has
    /// had two), else of all days known. Fewer than <see cref="MinHomeDays"/> days there: unknown.
    /// </summary>
    internal sealed class Homes
    {
        private readonly List<(double Lat, double Lon, int[] Days)> _circles = [];
        private readonly Dictionary<DateOnly, (double Lat, double Lon)?> _months = [];
        private readonly (double Lat, double Lon)? _overall;

        public Homes(IReadOnlyList<Sight> sights)
        {
            // one point per day and about five kilometres is enough to count days
            var points = sights.Where(s => s is { Latitude: not null, Longitude: not null })
                .GroupBy(s => (s.Day, Math.Round(s.Latitude!.Value * 20), Math.Round(s.Longitude!.Value * 20)))
                .Select(g => (g.Key.Day.DayNumber, Lat: g.First().Latitude!.Value, Lon: g.First().Longitude!.Value)).OrderBy(p => p.DayNumber).ToList();
            foreach (var point in points)
            {
                if (!_circles.Any(c => GeoPlaces.DistanceKm(c.Lat, c.Lon, point.Lat, point.Lon) < 10))
                {
                    _circles.Add((point.Lat, point.Lon,
                        [.. points.Where(p => GeoPlaces.DistanceKm(point.Lat, point.Lon, p.Lat, p.Lon) < HomeKm).Select(p => p.DayNumber).Distinct()]));
                }
            }

            _overall = Best(int.MinValue, int.MaxValue);
        }

        public (double Lat, double Lon)? At(DateOnly day)
        {
            var month = new DateOnly(day.Year, day.Month, 1);
            if (!_months.TryGetValue(month, out var home))
            {
                _months[month] = home = Best(month.AddMonths(-HomeMonths).DayNumber, month.AddMonths(HomeMonths + 1).DayNumber - 1) ?? _overall;
            }

            return home;
        }

        private (double Lat, double Lon)? Best(int from, int to)
        {
            var known = _circles.Select(c => (c.Lat, c.Lon, Days: c.Days.Where(d => d >= from && d <= to).ToList())).Where(c => c.Days.Count >= MinHomeDays)
                .OrderByDescending(c => c.Days.Count).ToList();
            if (known.Count == 0)
            {
                return null;
            }

            // five weeks in one place are a holiday, not a home, when there is a place the person kept coming back to
            static int Span(List<int> days) => days[^1] - days[0];
            var best = Span(known[0].Days) > 40 ? known[0] : known.FirstOrDefault(c => Span(c.Days) > LongImportDays, known[0]);
            return (best.Lat, best.Lon);
        }

        /// <summary>Whether at least half of the photos of a day that have a place were taken further from home; null: no place or no home known.</summary>
        public bool? IsAway(DateOnly day, IEnumerable<Sight> sights, double distanceKm)
        {
            int far = 0, near = 0;
            var home = At(day);
            foreach (var s in sights)
            {
                if (home is { } h && s is { Latitude: { } lat, Longitude: { } lon })
                {
                    if (GeoPlaces.DistanceKm(h.Lat, h.Lon, lat, lon) > distanceKm)
                    {
                        far += s.Count;
                    }
                    else
                    {
                        near += s.Count;
                    }
                }
            }

            return far + near == 0 ? null : far >= near;
        }
    }

    // ---- the albums that are there -------------------------------------------------------------------------------------------------------------

    private sealed class Matcher(IReadOnlyList<KnownAlbum> all, Homes homes, LibraryOptions options, string targetFolder)
    {
        private readonly List<KnownAlbum> _albums = [.. all.Where(a => !Collects(a.Name))];

        /// <summary>The album of one of the names: the one where the new one would be made, else the only one there is.</summary>
        public KnownAlbum? Named(List<string> names, ImportGroup group)
        {
            var found = all.Where(a => names.Contains(a.Name, StringComparer.OrdinalIgnoreCase)).ToList();
            var here = names.Prepend(group.Name).Select(name => FolderFor(targetFolder, name, group.StartDate)).ToList();
            return here.Select(path => found.FirstOrDefault(a => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(a => a is not null)
                ?? (found.Count == 1 ? found[0] : null);
        }

        /// <summary>
        /// The one album of a day within <see cref="DayKm"/> (or with no place to tell): its date, or without one all its photos, are of that day.
        /// <paramref name="sure"/>: only one whose place is known to be near.
        /// </summary>
        public KnownAlbum? Day(DateOnly day, IReadOnlyList<ImportItem> files, bool sure = false)
            => Nearest(_albums.Where(a => a.Date is { } date ? date == day : a.Sights.Count > 0 && a.Sights.All(s => s.Day == day)).Select(a => (a, Distance(files, a.Sights)))
                .Where(a => a.Item2 is { } km ? km <= DayKm : !sure));

        /// <summary>
        /// The one album of a trip: photos away from home, taken on its days or up to <see cref="TripPauseDays"/> beside them, within twice the distance that
        /// makes a trip. An album over more than two months is no album of a trip.
        /// </summary>
        public KnownAlbum? Trip(IReadOnlyList<ImportItem> files)
        {
            var (from, to) = (DayOf(files[0]).AddDays(-TripPauseDays), DayOf(files[^1]).AddDays(TripPauseDays));
            var near = new List<(KnownAlbum, double?)>();
            foreach (var album in _albums)
            {
                var beside = album.Sights.Where(s => s.Day >= from && s.Day <= to).ToList();
                if (beside.Count > 0 && album.Sights.Max(s => s.Day).DayNumber - album.Sights.Min(s => s.Day).DayNumber <= LongImportDays
                    && homes.IsAway(beside[0].Day, beside, options.ImportDistanceKm) == true && Distance(files, beside) is { } km && km <= 2 * options.ImportDistanceKm)
                {
                    near.Add((album, km));
                }
            }

            return Nearest(near);
        }

        /// <summary>The nearest one; two equally near, or several without a place: none (a wrong album is worse than a new one).</summary>
        private static KnownAlbum? Nearest(IEnumerable<(KnownAlbum Album, double? Km)> fitting)
        {
            var list = fitting.OrderBy(f => f.Km ?? double.MaxValue).Take(2).ToList();
            return list switch
            {
                [] => null,
                [var only] => only.Album,
                [{ Km: { } first } nearest, var next] when next.Km is not { } second || second - first > TieKm => nearest.Album,
                _ => null,
            };
        }

        private static double? Distance(IReadOnlyList<ImportItem> files, IReadOnlyList<Sight> sights)
        {
            var from = files.Where(i => i is { Latitude: not null, Longitude: not null }).Select(i => (Lat: Math.Round(i.Latitude!.Value, 2), Lon: Math.Round(i.Longitude!.Value, 2)))
                .Distinct().ToList();
            var to = sights.Where(s => s is { Latitude: not null, Longitude: not null }).ToList();
            return from.Count == 0 || to.Count == 0 ? null : from.Min(f => to.Min(t => GeoPlaces.DistanceKm(f.Lat, f.Lon, t.Latitude!.Value, t.Longitude!.Value)));
        }
    }
}
