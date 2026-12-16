using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Compression;
using MatPhoto.Localization;

namespace MatPhoto.Services.Library;

/// <summary>
/// A place of the world: a town and the region and country it lies in, by the names of GeoNames – what MatPhoto stores (<c>Media.City</c>, the keys
/// <c>place:DE/Munich</c>) – and the German names GeoNames knows (<see cref="GermanCity"/> …, null where it knows none or they are the same). What is shown
/// follows the UI language: <see cref="GeoPlaces.CityName"/>, <see cref="GeoPlaces.RegionName"/>, <see cref="GeoPlaces.CountryName"/>.
/// </summary>
public sealed record Place(string City, string? Region, string CountryCode, string Country, double Latitude, double Longitude)
{
    /// <summary>The German name of the town ("München" of Munich), null where it is <see cref="City"/>.</summary>
    public string? GermanCity { get; init; }

    /// <summary>The German name of the region ("Bayern" of Bavaria), null where it is <see cref="Region"/>.</summary>
    public string? GermanRegion { get; init; }

    /// <summary>The German name of the country ("Deutschland" of Germany), null where it is <see cref="Country"/>.</summary>
    public string? GermanCountry { get; init; }
}

/// <summary>
/// The stored places whose German names hold a word of a search (<see cref="GeoPlaces.Matching"/>): the towns and regions as <c>CC/Name</c> (the stored
/// country code and name), the countries by their codes.
/// </summary>
public sealed record PlaceMatches(IReadOnlyList<string> Cities, IReadOnlyList<string> Regions, IReadOnlyList<string> Countries)
{
    public static readonly PlaceMatches None = new([], [], []);
}

/// <summary>
/// Finds the town nearest to a position, offline: the towns of 15,000 people or more of GeoNames (<c>Resources/Geo</c>, CC BY 4.0), about 32,000, kept in memory in
/// cells of one degree. Nothing is asked from another server, so the places of the photos never leave the installation. The names stored are those of
/// GeoNames (English or the town's own); the name shown is the German one GeoNames knows when the UI language is German (<see cref="Languages.IsGerman"/>),
/// looked up by the stored country code and name – a stored name two towns of one country share with two German names shows as it is.
/// </summary>
public static class GeoPlaces
{
    /// <summary>Further than this from any town counts as "nowhere" (the sea, the mountains): no place.</summary>
    public const double MaxDistanceKm = 60;

    /// <summary>The shortest word <see cref="Matching"/> looks for.</summary>
    public const int MinMatchLength = 2;

    private static readonly Lazy<Index> Data = new(Load);

    /// <summary>The town nearest to the position, or null when there is none within <see cref="MaxDistanceKm"/> (or the position is not on the earth).</summary>
    public static Place? Nearest(double latitude, double longitude)
    {
        if (double.IsNaN(latitude) || double.IsNaN(longitude) || latitude is < -90 or > 90 || longitude is < -180 or > 180 || (latitude == 0 && longitude == 0))
        {
            return null;
        }

        var index = Data.Value;
        Place? best = null;
        var bestKm = MaxDistanceKm;
        var row = (int)Math.Floor(latitude);
        var column = (int)Math.Floor(longitude);
        for (var dy = -1; dy <= 1; dy++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                var cx = column + dx;
                cx = cx < -180 ? cx + 360 : cx >= 180 ? cx - 360 : cx;
                if (!index.Cells.TryGetValue(Key(row + dy, cx), out var places))
                {
                    continue;
                }

                foreach (var place in places)
                {
                    var km = DistanceKm(latitude, longitude, place.Latitude, place.Longitude);
                    if (km < bestKm)
                    {
                        bestKm = km;
                        best = place;
                    }
                }
            }
        }

        return best;
    }

    /// <summary>The name of a stored town in the UI language: the German one of GeoNames for German ("München" of <c>DE</c>, "Munich"), else as stored.</summary>
    [return: NotNullIfNotNull(nameof(city))]
    public static string? CityName(string? countryCode, string? city)
        => city is not null && Languages.IsGerman && !string.IsNullOrEmpty(countryCode) && Data.Value.Towns.TryGetValue(PlaceKey(countryCode, city), out var german)
            && german.Length > 0 ? german : city;

    /// <summary>The name of a stored region in the UI language: the German one of GeoNames for German ("Bayern" of <c>DE</c>, "Bavaria"), else as stored.</summary>
    [return: NotNullIfNotNull(nameof(region))]
    public static string? RegionName(string? countryCode, string? region)
        => region is not null && Languages.IsGerman && !string.IsNullOrEmpty(countryCode) && Data.Value.Regions.TryGetValue(PlaceKey(countryCode, region), out var german)
            && german.Length > 0 ? german : region;

    /// <summary>
    /// The name of a country in the UI language by its code: the German one of GeoNames for German ("Deutschland"), else its name of GeoNames ("Germany");
    /// <paramref name="fallback"/> (the stored name), else the code, for a code GeoNames does not know.
    /// </summary>
    public static string CountryName(string? code, string? fallback = null)
    {
        if (string.IsNullOrEmpty(code))
        {
            return fallback ?? string.Empty;
        }

        return Data.Value.Countries.TryGetValue(code, out var country)
            ? Languages.IsGerman && country.German is { } german ? german : country.Name
            : fallback ?? code;
    }

    /// <summary>
    /// The line of a stored place in the UI language: town, region, country ("München, Bayern, Deutschland"; the country only with its code). A part named as
    /// one before it is left out by the names STORED, not by those shown, so both languages show as many parts: "Vienna, Austria" and "Wien, Österreich",
    /// "Varna, Bulgaria" and "Warna, Bulgarien" – not "Warna, Varna, Bulgarien", the region Varna having no German name of its own.
    /// </summary>
    public static string Line(string? countryCode, string? city, string? region, string? country)
    {
        var parts = new List<(string Stored, string Shown)>();
        void Add(string? stored, string? shown)
        {
            var key = (stored ?? shown)?.Trim();
            if (!string.IsNullOrWhiteSpace(shown) && !string.IsNullOrEmpty(key)
                && !parts.Any(p => string.Equals(p.Stored, key, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Shown, shown, StringComparison.Ordinal)))
            {
                parts.Add((key, shown));
            }
        }

        Add(city, CityName(countryCode, city));
        Add(region, RegionName(countryCode, region));
        if (!string.IsNullOrEmpty(countryCode))
        {
            Add(country, CountryName(countryCode, country));
        }

        return string.Join(", ", parts.Select(p => p.Shown));
    }

    /// <summary>The code of a country by its stored name ("Germany" → <c>DE</c>; the files of an import keep the name alone), null when GeoNames has none of that name.</summary>
    public static string? CodeOf(string? country)
        => country is null ? null : Data.Value.CountryCodes.GetValueOrDefault(country.Trim());

    /// <summary>
    /// A stored town and country without a code (the files of an import) in the UI language: the country by its name (<see cref="CodeOf"/>), the town in it;
    /// what GeoNames does not know stays as stored.
    /// </summary>
    public static (string? City, string? Country) Shown(string? city, string? country)
    {
        var code = CodeOf(country);
        return code is null ? (city, country) : (CityName(code, city), CountryName(code, country));
    }

    /// <summary>
    /// The stored towns, regions and countries whose German name holds <paramref name="word"/>, whatever its case (the search finds "München" by "münch"; the
    /// names stored are looked for by the search itself) – nothing for a word shorter than <see cref="MinMatchLength"/>.
    /// </summary>
    public static PlaceMatches Matching(string? word)
    {
        var text = (word ?? string.Empty).Trim();
        if (text.Length < MinMatchLength)
        {
            return PlaceMatches.None;
        }

        var index = Data.Value;
        List<string> Find(IReadOnlyList<(string German, string Key)> names)
            => [.. names.Where(n => n.German.Contains(text, StringComparison.OrdinalIgnoreCase)).Select(n => n.Key).Distinct(StringComparer.Ordinal)];
        var matches = new PlaceMatches(Find(index.GermanTowns), Find(index.GermanRegions), Find(index.GermanCountries));
        return matches.Cities.Count + matches.Regions.Count + matches.Countries.Count == 0 ? PlaceMatches.None : matches;
    }

    /// <summary>The key of a stored town or region of a country as <see cref="PlaceMatches"/> names it: <c>DE/Munich</c>.</summary>
    public static string PlaceKey(string countryCode, string name) => countryCode + "/" + name;

    /// <summary>The great-circle distance in kilometres.</summary>
    public static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371;
        var dLat = (lat2 - lat1) * Math.PI / 180;
        var dLon = (lon2 - lon1) * Math.PI / 180;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * R * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    private static int Key(int row, int column) => (row + 90) * 360 + column + 180;

    private sealed record Country(string Name, string? German);

    /// <summary>
    /// The towns in their cells; the German names of the stored towns and regions by <see cref="PlaceKey"/> (empty: none – also where towns of one stored name
    /// have two); the countries by code and by name; the German names to search.
    /// </summary>
    private sealed record Index(
        Dictionary<int, List<Place>> Cells,
        Dictionary<string, Country> Countries,
        Dictionary<string, string> CountryCodes,
        Dictionary<string, string> Towns,
        Dictionary<string, string> Regions,
        IReadOnlyList<(string German, string Key)> GermanTowns,
        IReadOnlyList<(string German, string Key)> GermanRegions,
        IReadOnlyList<(string German, string Key)> GermanCountries);

    private static Index Load()
    {
        var assembly = typeof(GeoPlaces).Assembly;
        var countries = new Dictionary<string, Country>(StringComparer.OrdinalIgnoreCase);
        var codes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var stream = assembly.GetManifestResourceStream("MatPhoto.Resources.Geo.countries.tsv"))
        {
            if (stream is not null)
            {
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    var parts = line.Split('\t');
                    if (parts.Length >= 2)
                    {
                        countries[parts[0]] = new Country(parts[1], Column(parts, 2));
                        codes.TryAdd(parts[1].Trim(), parts[0]);
                    }
                }
            }
        }

        var cells = new Dictionary<int, List<Place>>();
        var towns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var regions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var stream = assembly.GetManifestResourceStream("MatPhoto.Resources.Geo.cities.tsv.gz"))
        {
            if (stream is not null)
            {
                using var gzip = new GZipStream(stream, CompressionMode.Decompress);
                using var reader = new StreamReader(gzip);
                while (reader.ReadLine() is { } line)
                {
                    var p = line.Split('\t');
                    if (p.Length < 5 || !double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
                        || !double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon))
                    {
                        continue;
                    }

                    var country = countries.GetValueOrDefault(p[3]);
                    var place = new Place(p[0], p[4].Length == 0 ? null : p[4], p[3], country?.Name ?? p[3], lat, lon)
                    {
                        GermanCity = Column(p, 5),
                        GermanRegion = p[4].Length == 0 ? null : Column(p, 6),
                        GermanCountry = country?.German,
                    };
                    var key = Key((int)Math.Floor(lat), (int)Math.Floor(lon));
                    if (!cells.TryGetValue(key, out var list))
                    {
                        cells[key] = list = [];
                    }

                    list.Add(place);
                    Name(towns, PlaceKey(place.CountryCode, place.City), place.GermanCity);
                    if (place.Region is { } region)
                    {
                        Name(regions, PlaceKey(place.CountryCode, region), place.GermanRegion);
                    }
                }
            }
        }

        static List<(string, string)> Searchable(Dictionary<string, string> names) => [.. names.Where(n => n.Value.Length > 0).Select(n => (n.Value, n.Key))];
        return new Index(cells, countries, codes, towns, regions, Searchable(towns), Searchable(regions),
            [.. countries.Where(c => c.Value.German is not null).Select(c => (c.Value.German!, c.Key))]);

        // the German name of a stored name, none (empty) where two places of that stored name have two different ones
        static void Name(Dictionary<string, string> names, string key, string? german)
        {
            if (!names.TryGetValue(key, out var known))
            {
                names[key] = german ?? string.Empty;
            }
            else if (known != (german ?? string.Empty))
            {
                names[key] = string.Empty;
            }
        }
    }

    private static string? Column(string[] parts, int index) => parts.Length > index && parts[index].Trim() is { Length: > 0 } text ? text : null;
}
