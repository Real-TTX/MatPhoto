using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using MatPhoto.Data;

namespace MatPhoto.Services.Library;

/// <summary>What a sidecar says about its photo or video (<see cref="Video"/>: the four video properties; a photo ignores them).</summary>
public sealed record SidecarContent(PhotoMarks Marks, DevelopSettings Develop, VideoEdit? Video = null);

/// <summary>
/// The XMP sidecar of a photo (<c>IMG_0001.JPG.xmp</c>): plain XML that Lightroom, Bridge, darktable, digiKam and ThixPhoto read. MatPhoto writes only the
/// properties of ThixPhoto's FORMAT.md and keeps everything else in the file as it was (a sidecar of Lightroom keeps its tone curve, its masks, its history):
/// <list type="bullet">
/// <item><c>xmp:Rating</c> (0–5; −1 = rejected), <c>xmp:Label</c> (Red, Yellow, Green, Blue, Purple), <c>thixphoto:Flag</c> (pick, reject),
/// <c>thixphoto:RejectedAt</c> (the moment of the rejection, ISO 8601 UTC: only beside a reject)</item>
/// <item><c>dc:subject</c> and <c>lr:hierarchicalSubject</c> (keywords, <c>Familie|Julius</c>), <c>dc:title</c>, <c>dc:description</c>, <c>dc:creator</c>, <c>dc:rights</c></item>
/// <item><c>crs:Exposure2012</c>, <c>crs:Contrast2012</c>, <c>crs:Highlights2012</c>, <c>crs:Shadows2012</c>, <c>crs:Whites2012</c>, <c>crs:Blacks2012</c>,
/// <c>crs:IncrementalTemperature</c>, <c>crs:IncrementalTint</c>, <c>crs:Vibrance</c>, <c>crs:Saturation</c>, <c>crs:Clarity2012</c>, <c>crs:Dehaze</c>,
/// <c>crs:Sharpness</c>, <c>crs:PostCropVignetteAmount</c>, <c>crs:ConvertToGrayscale</c>, <c>crs:Texture</c>, <c>crs:GrainAmount</c>, <c>crs:LuminanceSmoothing</c>,
/// <c>crs:ColorNoiseReduction</c>, <c>crs:SplitToningShadowHue|ShadowSaturation|HighlightHue|HighlightSaturation|Balance</c></item>
/// <item><c>thixphoto:Enhance</c>, <c>thixphoto:Sky</c>, <c>thixphoto:GoldenHour</c>, <c>thixphoto:Foliage</c>, <c>thixphoto:Glow</c> (ThixPhoto's own tools)</item>
/// <item><c>thixphoto:Rotation</c>, <c>thixphoto:FlipHorizontal</c>, <c>thixphoto:Angle</c>, <c>thixphoto:CropLeft|Top|Right|Bottom</c></item>
/// <item><c>mwg-rs:Regions</c>: the face regions (MWG, as ThixPhoto, Lightroom and digiKam write them) with <c>mwg-rs:Name</c> and ThixPhoto's
/// <c>thixphoto:NotNames</c>; only the regions of type <c>Face</c> are MatPhoto's – other regions stay, and the element is only written again when the faces
/// changed</item>
/// </list>
/// A sidecar of Adobe (<c>IMG_0001.xmp</c>) is read when there is no own one; MatPhoto always writes its own name.
/// </summary>
public static class XmpSidecar
{
    /// <summary>A sidecar larger than this is not read (not a sidecar).</summary>
    public const long MaxBytes = 4L * 1024 * 1024;

    /// <summary>
    /// The version of what <see cref="Read"/> understands. Raise it whenever the sidecar owns more properties (<see cref="OwnedProperties"/>): a record keeps the
    /// version that read its sidecar (<see cref="Media.SidecarReader"/>) and the next scan reads every sidecar an older version read again – else the record of an
    /// unchanged sidecar keeps a development without the new properties (rendered without them, sent to the apps without them, written back without them).
    /// 1: marks, Lightroom's basic panel, ThixPhoto's geometry; 2: texture, grain, noise reduction, split toning and ThixPhoto's own tools; 3: the face regions
    /// (<c>mwg-rs:Regions</c>); 4: the video properties (<c>thixphoto:TrimStart</c>, <c>TrimEnd</c>, <c>PosterTime</c>, <c>Mute</c>), owned by a video edit only;
    /// 5: the moment of a rejection (<c>thixphoto:RejectedAt</c>, the timer of a library).
    /// </summary>
    public const int ReaderVersion = 5;

    public static readonly XNamespace X = "adobe:ns:meta/";
    public static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    public static readonly XNamespace Xmp = "http://ns.adobe.com/xap/1.0/";
    public static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    public static readonly XNamespace Lr = "http://ns.adobe.com/lightroom/1.0/";
    public static readonly XNamespace Crs = "http://ns.adobe.com/camera-raw-settings/1.0/";
    public static readonly XNamespace Thix = "https://thixphoto.de/ns/1.0/";
    public static readonly XNamespace MwgRs = "http://www.metadataworkinggroup.com/schemas/regions/";
    public static readonly XNamespace StArea = "http://ns.adobe.com/xmp/sType/Area#";
    public static readonly XNamespace StDim = "http://ns.adobe.com/xap/1.0/sType/Dimensions#";
    private static readonly XNamespace XmlNs = XNamespace.Xml;

    private static readonly (string Name, Func<DevelopSettings, double> Get, Func<DevelopSettings, double, DevelopSettings> Set, double Min, double Max)[] ToneProperties =
    [
        ("Exposure2012", s => s.Exposure, (s, v) => s with { Exposure = v }, -5, 5),
        ("Contrast2012", s => s.Contrast, (s, v) => s with { Contrast = v }, -100, 100),
        ("Highlights2012", s => s.Highlights, (s, v) => s with { Highlights = v }, -100, 100),
        ("Shadows2012", s => s.Shadows, (s, v) => s with { Shadows = v }, -100, 100),
        ("Whites2012", s => s.Whites, (s, v) => s with { Whites = v }, -100, 100),
        ("Blacks2012", s => s.Blacks, (s, v) => s with { Blacks = v }, -100, 100),
        ("IncrementalTemperature", s => s.Temperature, (s, v) => s with { Temperature = v }, -100, 100),
        ("IncrementalTint", s => s.Tint, (s, v) => s with { Tint = v }, -100, 100),
        ("Vibrance", s => s.Vibrance, (s, v) => s with { Vibrance = v }, -100, 100),
        ("Saturation", s => s.Saturation, (s, v) => s with { Saturation = v }, -100, 100),
        ("Clarity2012", s => s.Clarity, (s, v) => s with { Clarity = v }, -100, 100),
        ("Dehaze", s => s.Dehaze, (s, v) => s with { Dehaze = v }, -100, 100),
        ("Sharpness", s => s.Sharpness, (s, v) => s with { Sharpness = v }, 0, 150),
        ("PostCropVignetteAmount", s => s.Vignette, (s, v) => s with { Vignette = v }, -100, 100),
        ("Texture", s => s.Texture, (s, v) => s with { Texture = v }, -100, 100),
        ("GrainAmount", s => s.Grain, (s, v) => s with { Grain = v }, 0, 100),
        ("LuminanceSmoothing", s => s.NoiseReduction, (s, v) => s with { NoiseReduction = v }, 0, 100),
        ("ColorNoiseReduction", s => s.ColorNoiseReduction, (s, v) => s with { ColorNoiseReduction = v }, 0, 100),
        ("SplitToningShadowHue", s => s.ShadowHue, (s, v) => s with { ShadowHue = v }, 0, 360),
        ("SplitToningShadowSaturation", s => s.ShadowSaturation, (s, v) => s with { ShadowSaturation = v }, 0, 100),
        ("SplitToningHighlightHue", s => s.HighlightHue, (s, v) => s with { HighlightHue = v }, 0, 360),
        ("SplitToningHighlightSaturation", s => s.HighlightSaturation, (s, v) => s with { HighlightSaturation = v }, 0, 100),
        ("SplitToningBalance", s => s.ToningBalance, (s, v) => s with { ToningBalance = v }, -100, 100),
    ];

    /// <summary>ThixPhoto's own tools (Lightroom has none of them; it keeps them in the file and ignores them).</summary>
    private static readonly (string Name, Func<DevelopSettings, double> Get, Func<DevelopSettings, double, DevelopSettings> Set, double Min, double Max)[] OwnToneProperties =
    [
        ("Enhance", s => s.Enhance, (s, v) => s with { Enhance = v }, 0, 100),
        ("Sky", s => s.Sky, (s, v) => s with { Sky = v }, 0, 100),
        ("GoldenHour", s => s.GoldenHour, (s, v) => s with { GoldenHour = v }, 0, 100),
        ("Foliage", s => s.Foliage, (s, v) => s with { Foliage = v }, 0, 100),
        ("Glow", s => s.Glow, (s, v) => s with { Glow = v }, 0, 100),
    ];

    /// <summary>The values Adobe writes without a sign (they cannot be negative).</summary>
    private static readonly HashSet<string> UnsignedProperties =
    [
        "Sharpness", "GrainAmount", "LuminanceSmoothing", "ColorNoiseReduction", "SplitToningShadowHue", "SplitToningShadowSaturation", "SplitToningHighlightHue",
        "SplitToningHighlightSaturation", "Enhance", "Sky", "GoldenHour", "Foliage", "Glow",
    ];

    private static readonly (string Name, Func<DevelopSettings, double> Get, Func<DevelopSettings, double, DevelopSettings> Set, double Min, double Max, double Default)[] GeometryProperties =
    [
        ("Angle", s => s.Angle, (s, v) => s with { Angle = v }, -45, 45, 0),
        ("CropLeft", s => s.CropLeft, (s, v) => s with { CropLeft = v }, 0, 1, 0),
        ("CropTop", s => s.CropTop, (s, v) => s with { CropTop = v }, 0, 1, 0),
        ("CropRight", s => s.CropRight, (s, v) => s with { CropRight = v }, 0, 1, 1),
        ("CropBottom", s => s.CropBottom, (s, v) => s with { CropBottom = v }, 0, 1, 1),
    ];

    /// <summary>The properties MatPhoto owns: it reads them, and replaces them when it writes (every other one stays). More of them: raise <see cref="ReaderVersion"/>.</summary>
    public static IReadOnlyList<XName> OwnedProperties { get; } =
    [
        Xmp + "Rating", Xmp + "Label", Dc + "subject", Lr + "hierarchicalSubject", Dc + "title", Dc + "description", Dc + "creator", Dc + "rights",
        Crs + "ConvertToGrayscale", Thix + "Flag", Thix + "RejectedAt", Thix + "Rotation", Thix + "FlipHorizontal",
        .. ToneProperties.Select(property => Crs + property.Name),
        .. OwnToneProperties.Select(property => Thix + property.Name),
        .. GeometryProperties.Select(property => Thix + property.Name),
    ];

    /// <summary>The sidecar MatPhoto writes for a file: <c>IMG_0001.JPG.xmp</c>.</summary>
    public static string SidecarOf(string path) => path + ".xmp";

    /// <summary>The sidecar Lightroom writes for a file: <c>IMG_0001.xmp</c> (read when there is no own one).</summary>
    public static string AdobeSidecarOf(string path)
    {
        var slash = path.LastIndexOf('/');
        var dot = path.LastIndexOf('.');
        return (dot > slash ? path[..dot] : path) + ".xmp";
    }

    /// <summary>
    /// Whether a photo of the same name lies beside a video (<paramref name="names"/>: the files of its folder): then Adobe's <c>IMG_0001.xmp</c> belongs to the
    /// photo – a Live Photo <c>IMG_0001.HEIC</c> + <c>IMG_0001.MOV</c> – and the video never reads, takes along or writes from it. False for a photo.
    /// </summary>
    public static bool PhotoBeside(string path, IEnumerable<string> names)
    {
        if (MediaFormats.Of(path) is not { Type: MediaType.Video })
        {
            return false;
        }

        var name = path[(path.LastIndexOf('/') + 1)..];
        var stem = Path.GetFileNameWithoutExtension(name);
        return names.Any(other => !other.Equals(name, StringComparison.OrdinalIgnoreCase)
            && Path.GetFileNameWithoutExtension(other).Equals(stem, StringComparison.OrdinalIgnoreCase) && MediaFormats.Of(other) is { Type: MediaType.Photo });
    }

    /// <summary>Whether a file name is a sidecar (<c>.xmp</c>).</summary>
    public static bool IsSidecar(string fileName) => fileName.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase) && !fileName.StartsWith('.');

    /// <summary>Reads the text of a sidecar; null when it is no XMP (broken, or not XML).</summary>
    public static SidecarContent? Read(string text)
    {
        try
        {
            var document = Parse(text);
            return new SidecarContent(ReadMarks(document), ReadDevelop(document), ReadVideo(document));
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// The text of a sidecar with these marks and this development: the properties of FORMAT.md are replaced, every other one of <paramref name="existing"/> stays.
    /// <paramref name="video"/> (a video edit only) replaces the four video properties too; without it they stay as they are, byte for byte.
    /// </summary>
    public static string Write(string? existing, PhotoMarks marks, DevelopSettings develop, (int Width, int Height)? size = null, VideoEdit? video = null)
    {
        XDocument? document = null;
        if (!string.IsNullOrWhiteSpace(existing))
        {
            try
            {
                document = Parse(existing);
            }
            catch (XmlException)
            {
                // a broken file is replaced
            }
        }

        var updated = Update(document, marks, develop, size);
        return Serialize(video is null ? updated : UpdateVideo(updated, video));
    }

    /// <summary>Reads XMP text (a sidecar or the packet of a file). A DTD is refused (no entities from outside).</summary>
    public static XDocument Parse(string text)
    {
        var start = text.IndexOf('<');
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxBytes * 2 };
        using var reader = XmlReader.Create(new StringReader(start > 0 ? text[start..] : text), settings);
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    public static PhotoMarks ReadMarks(XDocument document)
    {
        var descriptions = Descriptions(document).ToList();
        var ratingText = Simple(descriptions, Xmp + "Rating");
        var rating = double.TryParse(ratingText, NumberStyles.Float, CultureInfo.InvariantCulture, out var stars) ? (int)Math.Round(stars) : 0;
        var flag = Simple(descriptions, Thix + "Flag") switch
        {
            "pick" => PhotoFlag.Pick,
            "reject" => PhotoFlag.Reject,
            "none" => PhotoFlag.None,
            _ => rating < 0 ? PhotoFlag.Reject : PhotoFlag.None,
        };

        var hierarchical = Array(descriptions, Lr + "hierarchicalSubject");
        var flat = Array(descriptions, Dc + "subject");
        var keywords = new List<string>(hierarchical);

        // a flat keyword that is a part of a hierarchical one is that one (Lightroom writes both)
        foreach (var keyword in flat)
        {
            if (!keywords.Any(known => known.Split('|').Contains(keyword, StringComparer.OrdinalIgnoreCase)))
            {
                keywords.Add(keyword);
            }
        }

        return new PhotoMarks
        {
            Rating = Math.Clamp(rating, 0, 5),
            Flag = flag,
            RejectedAt = flag == PhotoFlag.Reject ? PhotoMarks.RejectedOf(Simple(descriptions, Thix + "RejectedAt")) : null,
            Label = PhotoMarks.LabelOf(Simple(descriptions, Xmp + "Label")) ?? ColorLabel.None,
            Keywords = [.. keywords.Where(keyword => keyword.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)],
            Title = Array(descriptions, Dc + "title").FirstOrDefault() ?? string.Empty,
            Caption = Array(descriptions, Dc + "description").FirstOrDefault() ?? string.Empty,
            Creator = Array(descriptions, Dc + "creator").FirstOrDefault() ?? string.Empty,
            Copyright = Array(descriptions, Dc + "rights").FirstOrDefault() ?? string.Empty,
            Faces = ReadFaces(descriptions),
        }.Normalized();
    }

    public static DevelopSettings ReadDevelop(XDocument document)
    {
        var descriptions = Descriptions(document).ToList();
        var settings = DevelopSettings.Default;
        foreach (var (name, _, set, min, max) in ToneProperties)
        {
            if (Number(descriptions, Crs + name) is { } value)
            {
                settings = set(settings, Math.Clamp(value, min, max));
            }
        }

        foreach (var (name, _, set, min, max) in OwnToneProperties)
        {
            if (Number(descriptions, Thix + name) is { } value)
            {
                settings = set(settings, Math.Clamp(value, min, max));
            }
        }

        foreach (var (name, _, set, min, max, _) in GeometryProperties)
        {
            if (Number(descriptions, Thix + name) is { } value)
            {
                settings = set(settings, Math.Clamp(value, min, max));
            }
        }

        return (settings with
        {
            Grayscale = string.Equals(Simple(descriptions, Crs + "ConvertToGrayscale"), "True", StringComparison.OrdinalIgnoreCase),
            Rotation = (int)(Number(descriptions, Thix + "Rotation") ?? 0) & 3,
            FlipHorizontal = string.Equals(Simple(descriptions, Thix + "FlipHorizontal"), "True", StringComparison.OrdinalIgnoreCase),
        }).Clamped();
    }

    /// <summary>The sidecar with these marks and this development: the properties of FORMAT.md are replaced, every other one stays.</summary>
    public static XDocument Update(XDocument? existing, PhotoMarks marks, DevelopSettings develop, (int Width, int Height)? size = null)
    {
        var document = existing ?? NewDocument();
        var descriptions = Descriptions(document).ToList();
        if (descriptions.Count == 0)
        {
            var rdf = document.Descendants(Rdf + "RDF").FirstOrDefault();
            if (rdf is null)
            {
                document = NewDocument();
                rdf = document.Descendants(Rdf + "RDF").First();
            }

            rdf.Add(new XElement(Rdf + "Description", new XAttribute(Rdf + "about", string.Empty)));
            descriptions = Descriptions(document).ToList();
        }

        foreach (var description in descriptions)
        {
            foreach (var name in OwnedProperties)
            {
                description.Attribute(name)?.Remove();
                description.Elements(name).Remove();
            }
        }

        var target = descriptions[0];
        EnsureNamespace(target, "xmp", Xmp);
        EnsureNamespace(target, "dc", Dc);
        EnsureNamespace(target, "lr", Lr);
        EnsureNamespace(target, "crs", Crs);
        EnsureNamespace(target, "thixphoto", Thix);

        var rating = marks.Flag == PhotoFlag.Reject && marks.Rating == 0 ? -1 : marks.Rating;
        if (rating != 0)
        {
            target.SetAttributeValue(Xmp + "Rating", rating.ToString(CultureInfo.InvariantCulture));
        }

        if (marks.Label != ColorLabel.None)
        {
            target.SetAttributeValue(Xmp + "Label", marks.Label.ToString());
        }

        if (marks.Flag != PhotoFlag.None)
        {
            target.SetAttributeValue(Thix + "Flag", PhotoMarks.FlagName(marks.Flag));
        }

        if (marks.Flag == PhotoFlag.Reject && PhotoMarks.RejectedText(marks.RejectedAt) is { } rejected)
        {
            target.SetAttributeValue(Thix + "RejectedAt", rejected);
        }

        foreach (var (name, get, _, _, _) in ToneProperties)
        {
            var value = get(develop);
            if (value != 0)
            {
                target.SetAttributeValue(Crs + name, FormatNumber(Crs + name, value));
            }
        }

        foreach (var (name, get, _, _, _) in OwnToneProperties)
        {
            var value = get(develop);
            if (value != 0)
            {
                target.SetAttributeValue(Thix + name, FormatNumber(Thix + name, value));
            }
        }

        if (develop.Grayscale)
        {
            target.SetAttributeValue(Crs + "ConvertToGrayscale", "True");
        }

        if (develop.Rotation != 0)
        {
            target.SetAttributeValue(Thix + "Rotation", develop.Rotation.ToString(CultureInfo.InvariantCulture));
        }

        if (develop.FlipHorizontal)
        {
            target.SetAttributeValue(Thix + "FlipHorizontal", "True");
        }

        foreach (var (name, get, _, _, _, defaultValue) in GeometryProperties)
        {
            var value = get(develop);
            if (Math.Abs(value - defaultValue) > 0.00001)
            {
                target.SetAttributeValue(Thix + name, Math.Round(value, 5).ToString(CultureInfo.InvariantCulture));
            }
        }

        // keywords: the flat list for every program, the hierarchy for Lightroom
        if (marks.Keywords.Count > 0)
        {
            var flat = marks.Keywords.SelectMany(keyword => keyword.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            target.Add(ArrayElement(Dc + "subject", "Bag", flat));
            if (marks.Keywords.Any(keyword => keyword.Contains('|')))
            {
                target.Add(ArrayElement(Lr + "hierarchicalSubject", "Bag", marks.Keywords));
            }
        }

        AddAlternative(target, Dc + "title", marks.Title);
        AddAlternative(target, Dc + "description", marks.Caption);
        if (marks.Creator.Length > 0)
        {
            target.Add(ArrayElement(Dc + "creator", "Seq", [marks.Creator]));
        }

        AddAlternative(target, Dc + "rights", marks.Copyright);
        if (!ReadFaces(descriptions).SequenceEqual(marks.Faces))
        {
            WriteFaces(descriptions, target, marks.Faces, size);
        }

        return document;
    }

    // ---- Videos (ThixPhoto's FORMAT.md "Videos") ----------------------------------------------------------------------

    /// <summary>
    /// The four video properties: owned only by a video edit (<see cref="UpdateVideo"/>) – a change of marks or of the development leaves them as they are, byte
    /// for byte, also on a photo (whose reader ignores them).
    /// </summary>
    public static IReadOnlyList<XName> VideoProperties { get; } = [Thix + "TrimStart", Thix + "TrimEnd", Thix + "PosterTime", Thix + "Mute"];

    /// <summary>
    /// The four video properties of a sidecar, in attribute or element form, from any <c>rdf:Description</c>; a time the strict reader does not take
    /// (<see cref="ParseSeconds"/>) is absent.
    /// </summary>
    public static VideoEdit ReadVideo(XDocument document)
    {
        var descriptions = Descriptions(document).ToList();
        return new VideoEdit
        {
            TrimStartMs = ParseSeconds(Simple(descriptions, Thix + "TrimStart")) ?? 0,
            TrimEndMs = ParseSeconds(Simple(descriptions, Thix + "TrimEnd")),
            PosterTimeMs = ParseSeconds(Simple(descriptions, Thix + "PosterTime")),
            Mute = string.Equals(Simple(descriptions, Thix + "Mute"), "True", StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>
    /// Writes the four video properties: removed in every form from every description, then written as attributes of the first one – a value at its default
    /// (start 0, no end, the automatic poster, with sound) is not written.
    /// </summary>
    public static XDocument UpdateVideo(XDocument document, VideoEdit edit)
    {
        var descriptions = Descriptions(document).ToList();
        foreach (var description in descriptions)
        {
            foreach (var name in VideoProperties)
            {
                description.Attribute(name)?.Remove();
                description.Elements(name).Remove();
            }
        }

        var target = descriptions[0];
        EnsureNamespace(target, "thixphoto", Thix);
        if (edit.TrimStartMs > 0)
        {
            target.SetAttributeValue(Thix + "TrimStart", FormatSeconds(edit.TrimStartMs));
        }

        if (edit.TrimEndMs is { } end)
        {
            target.SetAttributeValue(Thix + "TrimEnd", FormatSeconds(end));
        }

        if (edit.PosterTimeMs is { } poster)
        {
            target.SetAttributeValue(Thix + "PosterTime", FormatSeconds(poster));
        }

        if (edit.Mute)
        {
            target.SetAttributeValue(Thix + "Mute", "True");
        }

        return document;
    }

    /// <summary>
    /// The strict reader of a time of the video properties (the same rule and table in ThixPhoto and MatPhoto): the text trimmed must be one to five digits,
    /// optionally a point and one to nine digits (<c>^[0-9]{1,5}(\.[0-9]{1,9})?$</c>; leading zeros count as digits), rounded half away from zero to the
    /// millisecond; anything else – a sign, an exponent, NaN, a comma, more digits, nothing – and a value above a day counts as absent, never an error.
    /// </summary>
    public static int? ParseSeconds(string? text)
    {
        var value = (text ?? string.Empty).Trim();
        var point = value.IndexOf('.', StringComparison.Ordinal);
        var whole = point < 0 ? value : value[..point];
        var fraction = point < 0 ? null : value[(point + 1)..];
        if (whole.Length is < 1 or > 5 || whole.AsSpan().ContainsAnyExcept(AsciiDigits)
            || (fraction is not null && (fraction.Length is < 1 or > 9 || fraction.AsSpan().ContainsAnyExcept(AsciiDigits))))
        {
            return null;
        }

        // at most 14 digits: exact in a decimal, the milliseconds below 10^8 – nothing overflows
        var seconds = decimal.Parse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        var ms = Math.Round(seconds * 1000, MidpointRounding.AwayFromZero);
        return ms > VideoEdit.MaxMs ? null : (int)ms;
    }

    private static readonly System.Buffers.SearchValues<char> AsciiDigits = System.Buffers.SearchValues.Create("0123456789");

    /// <summary>A time as the video properties write it: seconds, a point, at most three decimals, no trailing zeros (<c>1.2</c>, <c>45</c>, <c>0.033</c>).</summary>
    public static string FormatSeconds(int ms) => (Math.Max(0, ms) / 1000m).ToString("0.###", CultureInfo.InvariantCulture);

    // ---- Face regions (MWG) ----------------------------------------------------------------------------------------

    /// <summary>
    /// The face regions of a sidecar: <c>mwg-rs:Regions/mwg-rs:RegionList/rdf:Bag/rdf:li</c> of <c>mwg-rs:Type</c> Face whose <c>mwg-rs:Area</c> is normalized –
    /// its x and y are the centre of the region – turned into boxes from the top left. Properties may be attributes or elements (Lightroom writes both forms).
    /// The regions are taken relative to the photo upright (its EXIF orientation applied), as Lightroom and digiKam show them.
    /// </summary>
    public static IReadOnlyList<FaceRegion> ReadFaces(IEnumerable<XElement> descriptions)
    {
        var faces = new List<FaceRegion>();
        foreach (var item in RegionItems(descriptions))
        {
            if (!IsFace(item) || item.Element(MwgRs + "Area") is not { } area)
            {
                continue;
            }

            var unit = Value(area, StArea + "unit");
            if (unit is not null && !unit.Equals("normalized", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            double? Number(XName name) => double.TryParse(Value(area, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
            if (Number(StArea + "x") is not { } cx || Number(StArea + "y") is not { } cy || Number(StArea + "w") is not { } w || Number(StArea + "h") is not { } h
                || w <= 0 || h <= 0)
            {
                continue;
            }

            w = Math.Min(w, 1);
            h = Math.Min(h, 1);
            var notNames = item.Element(Thix + "NotNames")?.Descendants(Rdf + "li").Select(li => li.Value.Trim()).Where(name => name.Length > 0).ToList() ?? [];
            faces.Add(new FaceRegion
            {
                X = Math.Round(Math.Clamp(cx - w / 2, 0, 1 - w), 4),
                Y = Math.Round(Math.Clamp(cy - h / 2, 0, 1 - h), 4),
                Width = Math.Round(w, 4),
                Height = Math.Round(h, 4),
                Name = (Value(item, MwgRs + "Name") ?? "").Trim(),
                NotNames = notNames,
            });
        }

        return faces;
    }

    /// <summary>The regions of the sidecar: each <c>rdf:li</c>, as the element that holds its properties.</summary>
    private static IEnumerable<XElement> RegionItems(IEnumerable<XElement> descriptions) =>
        descriptions.Select(description => description.Element(MwgRs + "Regions")).OfType<XElement>()
            .SelectMany(regions => (regions.Element(Rdf + "Description") ?? regions).Elements(MwgRs + "RegionList"))
            .SelectMany(list => list.Elements().Elements(Rdf + "li"))
            .Select(li => li.Element(Rdf + "Description") ?? li);

    private static bool IsFace(XElement item) => string.Equals(Value(item, MwgRs + "Type"), "Face", StringComparison.OrdinalIgnoreCase);

    /// <summary>A property of a struct: an attribute or an element.</summary>
    private static string? Value(XElement element, XName name) => element.Attribute(name)?.Value ?? element.Element(name)?.Value;

    /// <summary>The face regions written anew: the regions of other types and the dimensions they were made for stay, the faces are these.</summary>
    private static void WriteFaces(List<XElement> descriptions, XElement target, IReadOnlyList<FaceRegion> faces, (int Width, int Height)? size)
    {
        var others = new List<XElement>();
        XElement? dimensions = null;
        foreach (var regions in descriptions.Select(description => description.Element(MwgRs + "Regions")).OfType<XElement>().ToList())
        {
            var holder = regions.Element(Rdf + "Description") ?? regions;
            dimensions ??= holder.Element(MwgRs + "AppliedToDimensions");
            others.AddRange(holder.Elements(MwgRs + "RegionList").SelectMany(list => list.Elements().Elements(Rdf + "li"))
                .Where(li => !IsFace(li.Element(Rdf + "Description") ?? li)));
            regions.Remove();
        }

        if (faces.Count == 0 && others.Count == 0)
        {
            return;
        }

        EnsureNamespace(target, "mwg-rs", MwgRs);
        EnsureNamespace(target, "stArea", StArea);
        EnsureNamespace(target, "stDim", StDim);
        if (size is { Width: > 0, Height: > 0 } known)
        {
            dimensions = new XElement(MwgRs + "AppliedToDimensions", new XAttribute(StDim + "w", known.Width), new XAttribute(StDim + "h", known.Height),
                new XAttribute(StDim + "unit", "pixel"));
        }

        static string Format(double value) => Math.Round(value, 4).ToString("0.####", CultureInfo.InvariantCulture);
        var items = others.Select(li => new XElement(li)).ToList();
        foreach (var face in faces)
        {
            var description = new XElement(Rdf + "Description");
            if (face.Name.Length > 0)
            {
                description.Add(new XAttribute(MwgRs + "Name", face.Name));
            }

            description.Add(new XAttribute(MwgRs + "Type", "Face"));
            description.Add(new XElement(MwgRs + "Area",
                new XAttribute(StArea + "x", Format(face.X + face.Width / 2)), new XAttribute(StArea + "y", Format(face.Y + face.Height / 2)),
                new XAttribute(StArea + "w", Format(face.Width)), new XAttribute(StArea + "h", Format(face.Height)), new XAttribute(StArea + "unit", "normalized")));
            if (face.NotNames.Count > 0)
            {
                description.Add(ArrayElement(Thix + "NotNames", "Bag", face.NotNames));
            }

            items.Add(new XElement(Rdf + "li", description));
        }

        target.Add(new XElement(MwgRs + "Regions", new XAttribute(Rdf + "parseType", "Resource"),
            dimensions is null ? null : new XElement(dimensions),
            new XElement(MwgRs + "RegionList", new XElement(Rdf + "Bag", items))));
    }


    /// <summary>The text of a sidecar, as Adobe writes it (an xpacket, indented).</summary>
    public static string Serialize(XDocument document)
    {
        var root = document.Root!;
        var settings = new XmlWriterSettings { OmitXmlDeclaration = true, Indent = true, IndentChars = " ", Encoding = new UTF8Encoding(false) };
        var builder = new StringBuilder();
        builder.Append("<?xpacket begin=\"﻿\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n");
        var clean = new XElement(root);
        foreach (var text in clean.DescendantNodes().OfType<XText>().Where(text => string.IsNullOrWhiteSpace(text.Value)).ToList())
        {
            text.Remove();
        }

        using (var writer = XmlWriter.Create(builder, settings))
        {
            clean.WriteTo(writer);
        }

        builder.Append("\n<?xpacket end=\"w\"?>\n");
        return builder.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static XDocument NewDocument() => new(
        new XElement(X + "xmpmeta",
            new XAttribute(XNamespace.Xmlns + "x", X),
            new XAttribute(X + "xmptk", "MatPhoto"),
            new XElement(Rdf + "RDF",
                new XAttribute(XNamespace.Xmlns + "rdf", Rdf),
                new XElement(Rdf + "Description", new XAttribute(Rdf + "about", string.Empty)))));

    private static IEnumerable<XElement> Descriptions(XDocument document) => document.Descendants(Rdf + "Description");

    private static void EnsureNamespace(XElement element, string prefix, XNamespace ns)
    {
        if (element.GetNamespaceOfPrefix(prefix) is null && element.GetPrefixOfNamespace(ns) is null)
        {
            element.SetAttributeValue(XNamespace.Xmlns + prefix, ns.NamespaceName);
        }
    }

    /// <summary>A simple property: an attribute or an element of a description.</summary>
    private static string? Simple(IEnumerable<XElement> descriptions, XName name)
    {
        foreach (var description in descriptions)
        {
            if (description.Attribute(name) is { } attribute)
            {
                return attribute.Value.Trim();
            }

            if (description.Element(name) is { } element && !element.HasElements)
            {
                return element.Value.Trim();
            }
        }

        return null;
    }

    private static double? Number(IEnumerable<XElement> descriptions, XName name) =>
        Simple(descriptions, name) is { } text && double.TryParse(text.TrimStart('+'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : null;

    /// <summary>The items of an array property (Bag, Seq, Alt), or a simple value as one item.</summary>
    private static List<string> Array(IEnumerable<XElement> descriptions, XName name)
    {
        foreach (var description in descriptions)
        {
            if (description.Element(name) is { } element)
            {
                var items = element.Descendants(Rdf + "li").Select(item => item.Value.Trim()).Where(item => item.Length > 0).ToList();
                if (items.Count == 0 && !element.HasElements && element.Value.Trim().Length > 0)
                {
                    items.Add(element.Value.Trim());
                }

                // an Alt: the default language first
                var alternative = element.Element(Rdf + "Alt")?.Elements(Rdf + "li").FirstOrDefault(item => (string?)item.Attribute(XmlNs + "lang") == "x-default");
                if (alternative is not null && alternative.Value.Trim().Length > 0)
                {
                    items.Remove(alternative.Value.Trim());
                    items.Insert(0, alternative.Value.Trim());
                }

                return items;
            }

            if (description.Attribute(name) is { } attribute && attribute.Value.Trim().Length > 0)
            {
                return [attribute.Value.Trim()];
            }
        }

        return [];
    }

    private static XElement ArrayElement(XName name, string kind, IEnumerable<string> items) =>
        new(name, new XElement(Rdf + kind, items.Select(item => new XElement(Rdf + "li", item))));

    private static void AddAlternative(XElement target, XName name, string value)
    {
        if (value.Length > 0)
        {
            target.Add(new XElement(name, new XElement(Rdf + "Alt", new XElement(Rdf + "li", new XAttribute(XmlNs + "lang", "x-default"), value))));
        }
    }

    /// <summary>
    /// Numbers as Adobe writes them: the exposure with a sign and two decimals, the sliders as whole numbers with a sign – those that cannot be negative
    /// (<see cref="UnsignedProperties"/>) without one.
    /// </summary>
    private static string FormatNumber(XName name, double value)
    {
        if (name == Crs + "Exposure2012")
        {
            return value.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture);
        }

        if (UnsignedProperties.Contains(name.LocalName))
        {
            return Math.Round(value).ToString(CultureInfo.InvariantCulture);
        }

        return Math.Round(value).ToString("+0;-0;0", CultureInfo.InvariantCulture);
    }
}
