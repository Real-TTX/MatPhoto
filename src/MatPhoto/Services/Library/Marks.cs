using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MatPhoto.Data;

namespace MatPhoto.Services.Library;

/// <summary>
/// What a person marks on a photo: stars, a flag, a colour, keywords, title, caption, creator and copyright. Written into the XMP sidecar beside the file (the
/// names of ThixPhoto's FORMAT.md, which Lightroom, Bridge and darktable read too) and kept as a copy on the record of the photo.
/// </summary>
public sealed record PhotoMarks
{
    public const int MaxKeywords = 200;
    public const int KeywordMax = 200;
    public const int TitleMax = 500;
    public const int CaptionMax = 4000;
    public const int CreatorMax = 200;
    public const int CopyrightMax = 500;

    public static readonly PhotoMarks Empty = new();

    /// <summary>0 (none) to 5 stars.</summary>
    public int Rating { get; init; }

    public PhotoFlag Flag { get; init; }

    /// <summary>
    /// When the photo was rejected (UTC, to the second; <c>thixphoto:RejectedAt</c>): only with <see cref="PhotoFlag.Reject"/> (<see cref="Normalized"/> drops it
    /// otherwise). <see cref="MarkService"/> sets it in the write that makes the flag reject and keeps it while the flag stays reject (<see cref="Stamped"/>); null
    /// for a reject without it (Lightroom's, or of before), which the timer of a library never trashes.
    /// </summary>
    public DateTime? RejectedAt { get; init; }

    public ColorLabel Label { get; init; }

    /// <summary>Keywords; a hierarchy is written with <c>|</c> (<c>Familie|Julius</c>).</summary>
    public IReadOnlyList<string> Keywords { get; init; } = [];

    public string Title { get; init; } = string.Empty;

    public string Caption { get; init; } = string.Empty;

    public string Creator { get; init; } = string.Empty;

    public string Copyright { get; init; } = string.Empty;

    /// <summary>
    /// The faces the sidecar names (MWG regions, <see cref="FaceRegion"/>): written by <see cref="Faces.PeopleSidecars"/> only – a change of marks by a person or an
    /// app keeps the faces the sidecar has.
    /// </summary>
    public IReadOnlyList<FaceRegion> Faces { get; init; } = [];

    public bool IsEmpty => Rating == 0 && Flag == PhotoFlag.None && Label == ColorLabel.None && Keywords.Count == 0 && Title.Length == 0 && Caption.Length == 0
        && Creator.Length == 0 && Copyright.Length == 0 && Faces.Count == 0;

    public bool Equals(PhotoMarks? other) =>
        other is not null && Rating == other.Rating && Flag == other.Flag && RejectedAt == other.RejectedAt && Label == other.Label && Title == other.Title && Caption == other.Caption
        && Creator == other.Creator && Copyright == other.Copyright && Keywords.SequenceEqual(other.Keywords, StringComparer.Ordinal) && Faces.SequenceEqual(other.Faces);

    public override int GetHashCode() => HashCode.Combine(Rating, Flag, Label, Title, Caption, Keywords.Count);

    /// <summary>The marks as the record of a photo holds them.</summary>
    public static PhotoMarks Of(Media m) => new()
    {
        Rating = m.Rating,
        Flag = m.Flag,
        RejectedAt = m.RejectedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
        Label = m.Label,
        Keywords = m.Keywords ?? [],
        Title = m.Title ?? string.Empty,
        Caption = m.Caption ?? string.Empty,
        Creator = m.Creator ?? string.Empty,
        Copyright = m.Copyright ?? string.Empty,
        Faces = FaceRegion.Parse(m.FaceRegions),
    };

    /// <summary>Copies the marks into the record of a photo.</summary>
    public void ApplyTo(Media m)
    {
        m.Rating = (short)Math.Clamp(Rating, 0, 5);
        m.Flag = Flag;
        m.RejectedAt = Flag == PhotoFlag.Reject ? RejectedAt : null;
        m.Label = Label;
        m.Keywords = [.. Keywords];
        m.Title = Title.Length == 0 ? null : Title;
        m.Caption = Caption.Length == 0 ? null : Caption;
        m.Creator = Creator.Length == 0 ? null : Creator;
        m.Copyright = Copyright.Length == 0 ? null : Copyright;
        m.FaceRegions = FaceRegion.Json(Faces);
    }

    /// <summary>
    /// The marks as a person or an app sent them, cleaned: stars 0 to 5 (−1 = rejected, as Lightroom writes it), keywords trimmed (also each part of a hierarchy) and
    /// without doubles, texts trimmed and cut to their length.
    /// </summary>
    public PhotoMarks Normalized()
    {
        var flag = Flag;
        var rating = Rating;
        if (rating < 0)
        {
            rating = 0;
            flag = PhotoFlag.Reject;
        }

        var keywords = (Keywords ?? [])
            .Select(k => string.Join('|', (k ?? string.Empty).Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
            .Where(k => k.Length > 0)
            .Select(k => k.Length > KeywordMax ? k[..KeywordMax] : k)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxKeywords)
            .ToList();
        return this with
        {
            Rating = Math.Clamp(rating, 0, 5),
            Flag = flag,
            RejectedAt = flag == PhotoFlag.Reject && RejectedAt is { } at ? Second(at) : null,
            Keywords = keywords,
            Title = Cut(Title, TitleMax),
            Caption = Cut(Caption, CaptionMax),
            Creator = Cut(Creator, CreatorMax),
            Copyright = Cut(Copyright, CopyrightMax),
        };
    }

    /// <summary>A moment as the sidecar keeps it: UTC, to the second.</summary>
    public static DateTime Second(DateTime at)
    {
        var utc = at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc);
        return new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
    }

    /// <summary>
    /// The marks of a write: <paramref name="wanted"/> (what a person or an app sent) with the moment of the rejection as it follows from <paramref name="before"/>
    /// (what the sidecar says now): <paramref name="now"/> when the flag becomes reject, the moment it had while it stays reject (none for a reject without one –
    /// Lightroom's, or of before), none when it leaves reject. What a client sends as the moment never counts.
    /// </summary>
    public static PhotoMarks Stamped(PhotoMarks before, PhotoMarks wanted, DateTime now) => wanted with
    {
        RejectedAt = wanted.Flag != PhotoFlag.Reject ? null : before.Flag == PhotoFlag.Reject ? before.RejectedAt : Second(now),
    };

    /// <summary>The moment of a rejection as the sidecar and the API write it: <c>2026-12-09T10:15:00Z</c>.</summary>
    public static string? RejectedText(DateTime? at) => at is { } value ? Second(value).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) : null;

    /// <summary>The moment of a rejection from ISO 8601 text (<c>2026-12-09T10:15:00Z</c>, an offset, no zone = UTC); null for anything else.</summary>
    public static DateTime? RejectedOf(string? text)
    {
        var value = (text ?? string.Empty).Trim();
        return value.Length >= 19 && value[4] == '-' && value[10] == 'T'
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && at.Year >= 1900
                ? Second(at.UtcDateTime)
                : null;
    }

    public static string FlagName(PhotoFlag flag) => flag switch
    {
        PhotoFlag.Pick => "pick",
        PhotoFlag.Reject => "reject",
        _ => "none",
    };

    public static PhotoFlag? FlagOf(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        null or "" or "none" => PhotoFlag.None,
        "pick" or "picked" => PhotoFlag.Pick,
        "reject" or "rejected" => PhotoFlag.Reject,
        _ => null,
    };

    /// <summary>The name of a label on the wire (<c>green</c>); in the sidecar it is capitalised (<c>Green</c>).</summary>
    public static string LabelName(ColorLabel label) => label == ColorLabel.None ? "none" : label.ToString().ToLowerInvariant();

    /// <summary>A label by its name (English or German, as Lightroom and Bridge write them); null for a name that is none of them.</summary>
    public static ColorLabel? LabelOf(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        null or "" or "none" => ColorLabel.None,
        "red" or "rot" => ColorLabel.Red,
        "yellow" or "gelb" => ColorLabel.Yellow,
        "green" or "grün" or "gruen" => ColorLabel.Green,
        "blue" or "blau" => ColorLabel.Blue,
        "purple" or "violett" or "lila" => ColorLabel.Purple,
        _ => null,
    };

    private static string Cut(string? text, int max)
    {
        var value = (text ?? string.Empty).Trim();
        return value.Length > max ? value[..max] : value;
    }
}

/// <summary>
/// How a photo is developed – never in the file (non-destructive): the settings live in the photo's XMP sidecar with the names of Adobe Camera Raw
/// (<c>crs:Exposure2012</c> …) and ThixPhoto's geometry (<c>thixphoto:Rotation</c>, crop). MatPhoto applies them when it makes the thumbnails, the preview and a
/// developed download (<see cref="DevelopEngine"/>, the same pipeline as ThixPhoto).
/// </summary>
public sealed record DevelopSettings
{
    public static readonly DevelopSettings Default = new();

    /// <summary>
    /// Lightroom's colour noise reduction of raw data: Lightroom and Camera Raw write <c>crs:ColorNoiseReduction="25"</c> into the sidecar of every RAW they saw.
    /// It is the zero line of <see cref="ColorNoiseReduction"/>: 0 to 25 draw nothing, above it the amount grows to the full one at 100.
    /// </summary>
    public const double AdobeRawColorNoiseReduction = 25;

    /// <summary>At most so many names in a change of the development (<see cref="Merge"/>; the development has about 40): a body with more is refused.</summary>
    public const int MaxChangeFields = 200;

    /// <summary>
    /// The engine draws the noise reduction, the grain and the foliage otherwise than when the new tools came (radii by the long edge of the photo with
    /// Lightroom's 25 as the zero of the colour noise, cells of 1/1600 of the long edge, foliage fading out at yellow): the key of a development that uses one of
    /// them carries this, so its cached pictures are made again; every other key stays.
    /// </summary>
    private const string EngineRevision = "engine-2";

    /// <summary>
    /// The revision of <see cref="CacheKey"/>: when it differs from the one the installation stored (<c>SystemSetting.DevelopKeys</c>), the start makes the key
    /// of every development again from what the record has (<see cref="MarkService.RekeyAsync"/>, also of photos in the trash), apart from the sidecars read
    /// again. Raise it (or <see cref="EngineRevision"/>) whenever a development stored before gets another key. <c>video-1</c>: videos have a key of their own
    /// (<see cref="VideoEdit.KeyOf"/>: the turn, the mirror and the cover picture).
    /// </summary>
    public const string KeyRevision = "develop-1/" + EngineRevision + "/video-1";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { NumberHandling = JsonNumberHandling.AllowReadingFromString };

    /// <summary>The names of the fields on the wire (<c>exposure</c>, <c>colorNoiseReduction</c> …), found in any case.</summary>
    private static readonly FrozenSet<string> FieldNames =
        JsonSerializer.SerializeToNode(Default, Json)!.AsObject().Select(property => property.Key).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Exposure in stops, −5 to +5.</summary>
    public double Exposure { get; init; }

    /// <summary>−100 to +100 (the same for every slider below unless it says otherwise).</summary>
    public double Contrast { get; init; }

    public double Highlights { get; init; }

    public double Shadows { get; init; }

    public double Whites { get; init; }

    public double Blacks { get; init; }

    public double Temperature { get; init; }

    public double Tint { get; init; }

    public double Vibrance { get; init; }

    public double Saturation { get; init; }

    public double Clarity { get; init; }

    public double Dehaze { get; init; }

    /// <summary>0 to 150.</summary>
    public double Sharpness { get; init; }

    public double Vignette { get; init; }

    public bool Grayscale { get; init; }

    /// <summary>Verstärken: the light, colour and detail the photo needs, found by the analysis of the photo, with one slider (0 to 100).</summary>
    public double Enhance { get; init; }

    /// <summary>Struktur: fine detail – Lightroom's Texture (<c>crs:Texture</c>).</summary>
    public double Texture { get; init; }

    /// <summary>Himmel: a deeper, richer sky; the sky is found by its place, brightness, colour and smoothness (0 to 100).</summary>
    public double Sky { get; init; }

    /// <summary>Goldene Stunde: the warm light of the evening on the mid tones and the lights (0 to 100).</summary>
    public double GoldenHour { get; init; }

    /// <summary>Laub und Grün: fresher, richer greens and yellow-greens (0 to 100).</summary>
    public double Foliage { get; init; }

    /// <summary>Leuchten: a soft glow of the lights, the Orton effect (0 to 100).</summary>
    public double Glow { get; init; }

    /// <summary>Farbstimmung of the shadows (Lightroom's split toning): the hue, 0 to 360.</summary>
    public double ShadowHue { get; init; }

    /// <summary>0 to 100.</summary>
    public double ShadowSaturation { get; init; }

    /// <summary>Farbstimmung of the lights: the hue, 0 to 360.</summary>
    public double HighlightHue { get; init; }

    /// <summary>0 to 100.</summary>
    public double HighlightSaturation { get; init; }

    /// <summary>More of the shadows' colour (−) or of the lights' (+).</summary>
    public double ToningBalance { get; init; }

    /// <summary>Filmkorn, 0 to 100.</summary>
    public double Grain { get; init; }

    /// <summary>Rauschen entfernen: the noise of the brightness, 0 to 100 (<c>crs:LuminanceSmoothing</c>).</summary>
    public double NoiseReduction { get; init; }

    /// <summary>
    /// Farbrauschen entfernen, 0 to 100 (<c>crs:ColorNoiseReduction</c>), read and written as it is (Lightroom keeps its 25); drawn only above
    /// <see cref="AdobeRawColorNoiseReduction"/> (<see cref="ColorNoiseAmount"/>), and only then a photo is developed by it – as ThixPhoto.
    /// </summary>
    public double ColorNoiseReduction { get; init; }

    /// <summary>How much colour noise the engine removes, 0 to 1: <see cref="ColorNoiseReduction"/> above <see cref="AdobeRawColorNoiseReduction"/>, over the rest of the range.</summary>
    [JsonIgnore]
    public double ColorNoiseAmount => Math.Max(0, ColorNoiseReduction - AdobeRawColorNoiseReduction) / (100 - AdobeRawColorNoiseReduction);

    /// <summary>Quarter turns to the right (0 to 3).</summary>
    public int Rotation { get; init; }

    public bool FlipHorizontal { get; init; }

    /// <summary>Straightening in degrees, −45 to +45.</summary>
    public double Angle { get; init; }

    /// <summary>The crop as a share of the turned photo (0 to 1); the whole photo is 0, 0, 1, 1.</summary>
    public double CropLeft { get; init; }

    public double CropTop { get; init; }

    public double CropRight { get; init; } = 1;

    public double CropBottom { get; init; } = 1;

    [JsonIgnore]
    public bool HasCrop => CropLeft > 0.0001 || CropTop > 0.0001 || CropRight < 0.9999 || CropBottom < 0.9999 || Math.Abs(Angle) > 0.001;

    [JsonIgnore]
    public bool HasGeometry => HasCrop || Rotation != 0 || FlipHorizontal;

    [JsonIgnore]
    public bool HasTone => Exposure != 0 || Contrast != 0 || Highlights != 0 || Shadows != 0 || Whites != 0 || Blacks != 0 || Temperature != 0 || Tint != 0
        || Vibrance != 0 || Saturation != 0 || Clarity != 0 || Dehaze != 0 || Sharpness != 0 || Vignette != 0 || Grayscale || HasCreativeTone;

    /// <summary>
    /// One of the tools beyond Lightroom's basic panel is used (Verstärken, Himmel, Farbstimmung, Korn, Rauschen …). A colour noise reduction counts only above
    /// Lightroom's 25: a RAW whose sidecar has nothing else is not developed (no key, no development for the apps), as ThixPhoto.
    /// </summary>
    [JsonIgnore]
    public bool HasCreativeTone => Enhance != 0 || Texture != 0 || Sky != 0 || GoldenHour != 0 || Foliage != 0 || Glow != 0 || ShadowSaturation != 0
        || HighlightSaturation != 0 || Grain != 0 || NoiseReduction != 0 || ColorNoiseAmount > 0;

    [JsonIgnore]
    public bool IsDefault => !HasTone && !HasGeometry;

    /// <summary>Every value in its range (what an app sends is never trusted).</summary>
    public DevelopSettings Clamped()
    {
        static double C(double value, double min, double max) => double.IsFinite(value) ? Math.Clamp(value, min, max) : 0;
        var left = C(CropLeft, 0, 1);
        var top = C(CropTop, 0, 1);
        var right = double.IsFinite(CropRight) ? Math.Clamp(CropRight, 0, 1) : 1;
        var bottom = double.IsFinite(CropBottom) ? Math.Clamp(CropBottom, 0, 1) : 1;
        if (right <= left)
        {
            (left, right) = (0, 1);
        }

        if (bottom <= top)
        {
            (top, bottom) = (0, 1);
        }

        return this with
        {
            Exposure = C(Exposure, -5, 5),
            Contrast = C(Contrast, -100, 100),
            Highlights = C(Highlights, -100, 100),
            Shadows = C(Shadows, -100, 100),
            Whites = C(Whites, -100, 100),
            Blacks = C(Blacks, -100, 100),
            Temperature = C(Temperature, -100, 100),
            Tint = C(Tint, -100, 100),
            Vibrance = C(Vibrance, -100, 100),
            Saturation = C(Saturation, -100, 100),
            Clarity = C(Clarity, -100, 100),
            Dehaze = C(Dehaze, -100, 100),
            Sharpness = C(Sharpness, 0, 150),
            Vignette = C(Vignette, -100, 100),
            Enhance = C(Enhance, 0, 100),
            Texture = C(Texture, -100, 100),
            Sky = C(Sky, 0, 100),
            GoldenHour = C(GoldenHour, 0, 100),
            Foliage = C(Foliage, 0, 100),
            Glow = C(Glow, 0, 100),
            ShadowHue = C(ShadowHue, 0, 360),
            ShadowSaturation = C(ShadowSaturation, 0, 100),
            HighlightHue = C(HighlightHue, 0, 360),
            HighlightSaturation = C(HighlightSaturation, 0, 100),
            ToningBalance = C(ToningBalance, -100, 100),
            Grain = C(Grain, 0, 100),
            NoiseReduction = C(NoiseReduction, 0, 100),
            ColorNoiseReduction = C(ColorNoiseReduction, 0, 100),
            Rotation = ((Rotation % 4) + 4) % 4,
            Angle = C(Angle, -45, 45),
            CropLeft = left,
            CropTop = top,
            CropRight = right,
            CropBottom = bottom,
        };
    }

    /// <summary>The tone and colour of these settings without crop and turn (what a look carries).</summary>
    public DevelopSettings ToneOnly() => this with { Rotation = 0, FlipHorizontal = false, Angle = 0, CropLeft = 0, CropTop = 0, CropRight = 1, CropBottom = 1 };

    /// <summary>The tone of <paramref name="tone"/> on the geometry of these settings.</summary>
    public DevelopSettings WithToneOf(DevelopSettings tone) => tone with
    {
        Rotation = Rotation,
        FlipHorizontal = FlipHorizontal,
        Angle = Angle,
        CropLeft = CropLeft,
        CropTop = CropTop,
        CropRight = CropRight,
        CropBottom = CropBottom,
    };

    /// <summary>The settings as the record keeps them (null for none).</summary>
    public string? ToJson() => IsDefault ? null : JsonSerializer.Serialize(this, Json);

    public static DevelopSettings FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Default;
        }

        try
        {
            return JsonSerializer.Deserialize<DevelopSettings>(json, Json)?.Clamped() ?? Default;
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    /// <summary>
    /// A change of the development as an app sends it (the body of <c>PUT …/develop</c>) put on <paramref name="current"/>: only the fields it names change (their
    /// names in any case; a null is left out, so is a name the development does not have), every other one keeps its value – a client that knows fewer tools
    /// never erases the others. Not clamped yet. A <see cref="JsonException"/> (with the <see cref="JsonException.Path"/> of the field it is about) when the change
    /// is no object, has more than <see cref="MaxChangeFields"/> names, names a field twice (in any case), has a name that is no text (an escaped lone surrogate)
    /// or has a value of the wrong kind or no text. Linear in the size of the change.
    /// </summary>
    public static DevelopSettings Merge(DevelopSettings current, JsonElement change)
    {
        if (change.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("A change of the development is a JSON object.");
        }

        var merged = JsonSerializer.SerializeToNode(current, Json)!.AsObject();
        var named = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        foreach (var property in change.EnumerateObject())
        {
            if (++count > MaxChangeFields)
            {
                throw new JsonException($"A change of the development has at most {MaxChangeFields} names.");
            }

            if (!FieldNames.TryGetValue(Decoded(() => property.Name, "A name of the change is no text.", null), out var name))
            {
                continue; // a field the development does not have (of another program, of a newer client)
            }

            if (!named.Add(name))
            {
                throw new JsonException($"The field {name} is named twice.", "$." + name, null, null);
            }

            if (property.Value.ValueKind == JsonValueKind.String)
            {
                Decoded(property.Value.GetString, $"The field {name} is no text.", name); // a number written as text must be text
            }

            if (property.Value.ValueKind != JsonValueKind.Null)
            {
                merged[name] = JsonNode.Parse(property.Value.GetRawText());
            }
        }

        return Decoded(() => merged.Deserialize<DevelopSettings>(Json), "The change of the development cannot be read.", null) ?? current;
    }

    /// <summary>
    /// A part of a change decoded. JSON the parser takes but that is no text (an escaped lone surrogate: <c>"\uDC00"</c>) throws an
    /// <see cref="InvalidOperationException"/> only when it is decoded: here it is a <see cref="JsonException"/> about <paramref name="field"/>, like any other
    /// malformed change.
    /// </summary>
    private static T Decoded<T>(Func<T> decode, string message, string? field)
    {
        try
        {
            return decode();
        }
        catch (InvalidOperationException ex)
        {
            throw new JsonException(message, field is null ? null : "$." + field, null, null, ex);
        }
    }

    /// <summary>
    /// The key of the developed thumbnails of a photo in the cache: a hash of its content and of the settings (null when nothing is developed). The tools that came
    /// later (Verstärken, Struktur, Himmel, Farbstimmung, Korn, Rauschen …) are part of it only when one of them is used, like ThixPhoto's stamp: the keys – and the
    /// cached pictures – of photos developed before stay as they were. A colour noise reduction counts only above <see cref="AdobeRawColorNoiseReduction"/>
    /// (<see cref="ColorNoiseAmount"/>; 0 to 25 draw the same: Lightroom's RAWs keep the key they had before MatPhoto read it, and one with nothing else has none);
    /// one that uses a tool the engine draws otherwise now carries <see cref="EngineRevision"/>.
    /// </summary>
    public string? CacheKey(string contentHash)
    {
        if (IsDefault || !ThumbnailCache.IsHash(contentHash))
        {
            return null;
        }

        List<object> values = ["develop-1", contentHash, Exposure, Contrast, Highlights, Shadows, Whites, Blacks, Temperature, Tint, Vibrance, Saturation,
            Clarity, Dehaze, Sharpness, Vignette, Grayscale, Rotation, FlipHorizontal, Angle, CropLeft, CropTop, CropRight, CropBottom];
        if (HasCreativeTone || ShadowHue != 0 || HighlightHue != 0 || ToningBalance != 0)
        {
            var colourNoise = ColorNoiseAmount > 0 ? ColorNoiseReduction : 0;
            values.AddRange([Enhance, Texture, Sky, GoldenHour, Foliage, Glow, ShadowHue, ShadowSaturation, HighlightHue, HighlightSaturation, ToningBalance, Grain,
                NoiseReduction, colourNoise]);
            if (NoiseReduction != 0 || colourNoise != 0 || Grain != 0 || Foliage != 0)
            {
                values.Add(EngineRevision);
            }
        }

        var text = string.Join('|', values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}

/// <summary>
/// The filter of a smart list (ThixPhoto's smart collection): words in the name, album, keywords, title, caption or camera; at least so many stars; a flag; a colour;
/// a keyword (or a keyword below it); a camera; a time span. Null and empty mean "any".
/// </summary>
public sealed record MarkFilter
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public string Search { get; init; } = string.Empty;

    public int MinRating { get; init; }

    public PhotoFlag? Flag { get; init; }

    public ColorLabel? Label { get; init; }

    public string Keyword { get; init; } = string.Empty;

    public string Camera { get; init; } = string.Empty;

    public DateOnly? TakenFrom { get; init; }

    public DateOnly? TakenTo { get; init; }

    [JsonIgnore]
    public bool IsEmpty => Search.Length == 0 && MinRating == 0 && Flag is null && Label is null && Keyword.Length == 0 && Camera.Length == 0 && TakenFrom is null && TakenTo is null;

    public MarkFilter Normalized() => this with
    {
        Search = (Search ?? string.Empty).Trim(),
        MinRating = Math.Clamp(MinRating, 0, 5),
        Keyword = (Keyword ?? string.Empty).Trim(),
        Camera = (Camera ?? string.Empty).Trim(),
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static MarkFilter? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<MarkFilter>(json, Json)?.Normalized();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static JsonSerializerOptions JsonOptions => Json;
}

/// <summary>
/// A face on a photo as its sidecar keeps it (an MWG region, <c>mwg-rs:Regions</c>, which ThixPhoto, Lightroom and digiKam read and write): where it is – relative to
/// the photo upright (its EXIF orientation applied) and before any development, 0 to 1 from the top left (the sidecar keeps the centre) – who it is
/// (<see cref="Name"/>, empty: nobody named) and who it is not (<see cref="NotNames"/>, ThixPhoto's <c>thixphoto:NotNames</c>: "not this person" on every app).
/// The same record as ThixPhoto's <c>Models/People.cs</c>.
/// </summary>
public sealed record FaceRegion
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public double X { get; init; }

    public double Y { get; init; }

    public double Width { get; init; }

    public double Height { get; init; }

    public string Name { get; init; } = string.Empty;

    public IReadOnlyList<string> NotNames { get; init; } = [];

    public bool Equals(FaceRegion? other) =>
        other is not null && Same(X, other.X) && Same(Y, other.Y) && Same(Width, other.Width) && Same(Height, other.Height)
        && string.Equals(Name, other.Name, StringComparison.Ordinal) && NotNames.SequenceEqual(other.NotNames, StringComparer.Ordinal);

    public override int GetHashCode() => HashCode.Combine(Math.Round(X, 3), Math.Round(Y, 3), Name);

    /// <summary>How much two boxes overlap: their intersection over their union (0 to 1).</summary>
    public static double Overlap(double x1, double y1, double w1, double h1, double x2, double y2, double w2, double h2)
    {
        var w = Math.Min(x1 + w1, x2 + w2) - Math.Max(x1, x2);
        var h = Math.Min(y1 + h1, y2 + h2) - Math.Max(y1, y2);
        if (w <= 0 || h <= 0)
        {
            return 0;
        }

        var inter = w * h;
        return inter / (w1 * h1 + w2 * h2 - inter);
    }

    /// <summary>The regions as the record of a photo keeps them (null: none).</summary>
    public static string? Json(IReadOnlyList<FaceRegion> faces) => faces.Count == 0 ? null : JsonSerializer.Serialize(faces, Options);

    public static IReadOnlyList<FaceRegion> Parse(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<FaceRegion>>(json, Options) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // the sidecar keeps four decimals: a region read back is the same region
    private static bool Same(double a, double b) => Math.Abs(a - b) < 0.0002;
}
