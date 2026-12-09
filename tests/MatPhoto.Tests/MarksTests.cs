using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ImageMagick;
using ImageMagick.Drawing;
using MatPhoto.Data;
using MatPhoto.Services.Apps;
using MatPhoto.Services.Library;

namespace MatPhoto.Tests;

/// <summary>
/// The XMP sidecar with the property names of ThixPhoto's FORMAT.md (what ThixPhoto, Lightroom and Bridge read and write), the cleaning of marks, and the develop
/// pipeline of ThixPhoto on the pixels of ImageMagick.
/// </summary>
public sealed class MarksTests
{
    private static readonly PhotoMarks Marks = new()
    {
        Rating = 4,
        Flag = PhotoFlag.Pick,
        Label = ColorLabel.Green,
        Keywords = ["Familie|Julius", "Sommer"],
        Title = "Am See",
        Caption = "Julius springt ins Wasser",
        Creator = "Anna",
        Copyright = "© Anna",
    };

    [Fact]
    public void The_sidecar_carries_the_names_of_the_format()
    {
        var develop = new DevelopSettings { Exposure = 0.3, Contrast = 15, Vibrance = 25, Clarity = 12, Grayscale = true, Rotation = 1, FlipHorizontal = true, Angle = 2.5, CropLeft = 0.1, CropRight = 0.9 };
        var text = XmpSidecar.Write(null, Marks, develop);

        Assert.StartsWith("<?xpacket begin=", text, StringComparison.Ordinal);
        Assert.Contains("xmp:Rating=\"4\"", text, StringComparison.Ordinal);
        Assert.Contains("xmp:Label=\"Green\"", text, StringComparison.Ordinal);
        Assert.Contains("thixphoto:Flag=\"pick\"", text, StringComparison.Ordinal);
        Assert.Contains("https://thixphoto.de/ns/1.0/", text, StringComparison.Ordinal);
        Assert.Contains("crs:Exposure2012=\"+0.30\"", text, StringComparison.Ordinal);
        Assert.Contains("crs:Contrast2012=\"+15\"", text, StringComparison.Ordinal);
        Assert.Contains("crs:Vibrance=\"+25\"", text, StringComparison.Ordinal);
        Assert.Contains("crs:Clarity2012=\"+12\"", text, StringComparison.Ordinal);
        Assert.Contains("crs:ConvertToGrayscale=\"True\"", text, StringComparison.Ordinal);
        Assert.Contains("thixphoto:Rotation=\"1\"", text, StringComparison.Ordinal);
        Assert.Contains("thixphoto:FlipHorizontal=\"True\"", text, StringComparison.Ordinal);
        Assert.Contains("thixphoto:Angle=\"2.5\"", text, StringComparison.Ordinal);
        Assert.Contains("thixphoto:CropLeft=\"0.1\"", text, StringComparison.Ordinal);
        Assert.Contains("<lr:hierarchicalSubject>", text, StringComparison.Ordinal);
        Assert.Contains("<rdf:li>Julius</rdf:li>", text, StringComparison.Ordinal); // the flat list has every part
        Assert.Contains("xml:lang=\"x-default\">Am See<", text, StringComparison.Ordinal);

        var read = XmpSidecar.Read(text)!;
        Assert.Equal(Marks, read.Marks);
        Assert.Equal(develop, read.Develop);
    }

    [Fact]
    public void Properties_of_other_programs_stay_and_a_reject_is_minus_one()
    {
        const string lightroom = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/" x:xmptk="Adobe XMP Core 7.0">
             <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
              <rdf:Description rdf:about="" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmlns:crs="http://ns.adobe.com/camera-raw-settings/1.0/"
                 xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:lr="http://ns.adobe.com/lightroom/1.0/"
                 xmp:Rating="3" xmp:Label="Blue" crs:Exposure2012="-0.50" crs:ToneCurveName2012="Linear" crs:HasCrop="False">
               <dc:subject><rdf:Bag><rdf:li>Familie</rdf:li><rdf:li>Julius</rdf:li><rdf:li>Urlaub</rdf:li></rdf:Bag></dc:subject>
               <lr:hierarchicalSubject><rdf:Bag><rdf:li>Familie|Julius</rdf:li></rdf:Bag></lr:hierarchicalSubject>
              </rdf:Description>
             </rdf:RDF>
            </x:xmpmeta>
            """;
        var read = XmpSidecar.Read(lightroom)!;
        Assert.Equal(3, read.Marks.Rating);
        Assert.Equal(ColorLabel.Blue, read.Marks.Label);
        Assert.Equal(["Familie|Julius", "Urlaub"], read.Marks.Keywords); // a flat keyword that is a part of a hierarchical one is that one
        Assert.Equal(-0.5, read.Develop.Exposure);

        var written = XmpSidecar.Write(lightroom, new PhotoMarks { Flag = PhotoFlag.Reject }, DevelopSettings.Default);
        Assert.Contains("crs:ToneCurveName2012=\"Linear\"", written, StringComparison.Ordinal);
        Assert.Contains("crs:HasCrop=\"False\"", written, StringComparison.Ordinal);
        Assert.Contains("xmp:Rating=\"-1\"", written, StringComparison.Ordinal);
        Assert.DoesNotContain("Exposure2012", written, StringComparison.Ordinal);
        Assert.DoesNotContain("Familie", written, StringComparison.Ordinal);
        Assert.Equal(PhotoFlag.Reject, XmpSidecar.Read(written.Replace("thixphoto:Flag=\"reject\"", string.Empty, StringComparison.Ordinal))!.Marks.Flag);
    }

    [Fact]
    public void Face_regions_are_read_as_lightroom_writes_them_and_written_as_thixphoto_does()
    {
        // Lightroom: elements, the centre of the region; a pet region beside the face
        const string lightroom = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
             <rdf:Description rdf:about="" xmlns:mwg-rs="http://www.metadataworkinggroup.com/schemas/regions/" xmlns:stArea="http://ns.adobe.com/xmp/sType/Area#">
              <mwg-rs:Regions rdf:parseType="Resource"><mwg-rs:RegionList><rdf:Bag>
               <rdf:li rdf:parseType="Resource"><mwg-rs:Type>Face</mwg-rs:Type><mwg-rs:Name>Oma Hilde</mwg-rs:Name>
                <mwg-rs:Area rdf:parseType="Resource"><stArea:x>0.5</stArea:x><stArea:y>0.4</stArea:y><stArea:w>0.1</stArea:w><stArea:h>0.2</stArea:h><stArea:unit>normalized</stArea:unit></mwg-rs:Area></rdf:li>
               <rdf:li><rdf:Description mwg-rs:Type="Pet" mwg-rs:Name="Bello"><mwg-rs:Area stArea:x="0.8" stArea:y="0.8" stArea:w="0.1" stArea:h="0.1" stArea:unit="normalized"/></rdf:Description></rdf:li>
              </rdf:Bag></mwg-rs:RegionList></mwg-rs:Regions>
             </rdf:Description></rdf:RDF></x:xmpmeta>
            """;
        var read = XmpSidecar.Read(lightroom)!;
        var face = Assert.Single(read.Marks.Faces);
        Assert.Equal(("Oma Hilde", 0.45, 0.3, 0.1, 0.2), (face.Name, face.X, face.Y, face.Width, face.Height));

        // a star leaves the regions as they are; a name rewrites the faces with the centre, keeps the pet and says who a face is not
        Assert.Contains("<mwg-rs:Name>Oma Hilde</mwg-rs:Name>", XmpSidecar.Write(lightroom, read.Marks with { Rating = 4 }, read.Develop));
        var text = XmpSidecar.Write(lightroom, read.Marks with { Faces = [face with { Name = "Hilde" }, new FaceRegion { X = 0.1, Y = 0.1, Width = 0.2, Height = 0.2, NotNames = ["Hilde"] }] },
            read.Develop, (4000, 3000));
        Assert.Contains("mwg-rs:Name=\"Bello\"", text);
        Assert.Contains("stArea:x=\"0.5\"", text);
        Assert.Contains("stDim:w=\"4000\"", text);
        var again = XmpSidecar.Read(text)!.Marks.Faces;
        Assert.Equal(["Hilde", ""], again.Select(f => f.Name));
        Assert.Equal(["Hilde"], again[1].NotNames);
        Assert.True(XmpSidecar.ReaderVersion >= 3, "the reader learnt the faces: every sidecar is read again once");
    }

    [Fact]
    public void A_broken_or_hostile_sidecar_is_not_read()
    {
        Assert.Null(XmpSidecar.Read("<x:xmpmeta"));
        Assert.Null(XmpSidecar.Read("""<?xml version="1.0"?><!DOCTYPE x [<!ENTITY e SYSTEM "file:///etc/passwd">]><x>&e;</x>"""));
        Assert.Contains("xmp:Rating=\"2\"", XmpSidecar.Write("not xml", new PhotoMarks { Rating = 2 }, DevelopSettings.Default), StringComparison.Ordinal);
    }

    [Fact]
    public void The_names_of_the_sidecars()
    {
        Assert.Equal("2024/Sommer/IMG_2041.JPG.xmp", XmpSidecar.SidecarOf("2024/Sommer/IMG_2041.JPG"));
        Assert.Equal("2024/Sommer/IMG_2041.xmp", XmpSidecar.AdobeSidecarOf("2024/Sommer/IMG_2041.CR2"));
        Assert.Equal("2024.07.14 x/IMG.xmp", XmpSidecar.AdobeSidecarOf("2024.07.14 x/IMG.JPG"));
        Assert.True(XmpSidecar.IsSidecar("IMG_2041.JPG.xmp"));
        Assert.False(XmpSidecar.IsSidecar(".IMG_2041.JPG.xmp.tmp-1"));
    }

    [Fact]
    public void Marks_are_cleaned()
    {
        var marks = new PhotoMarks { Rating = -1, Keywords = [" Familie | Julius ", "familie|julius", "", "Sommer"], Title = new string('x', 600) }.Normalized();
        Assert.Equal(0, marks.Rating);
        Assert.Equal(PhotoFlag.Reject, marks.Flag);
        Assert.Equal(["Familie|Julius", "Sommer"], marks.Keywords);
        Assert.Equal(PhotoMarks.TitleMax, marks.Title.Length);
        Assert.Equal(ColorLabel.Green, PhotoMarks.LabelOf("Grün"));
        Assert.Null(PhotoMarks.LabelOf("orange"));
        Assert.Null(PhotoMarks.FlagOf("maybe"));
    }

    [Fact]
    public void The_moment_of_a_rejection_goes_through_the_sidecar_and_leaves_with_the_reject()
    {
        // written beside the reject as ISO 8601 UTC to the second, read back the same
        var at = new DateTime(2026, 12, 9, 10, 15, 0, 123, DateTimeKind.Utc);
        var rejected = new PhotoMarks { Flag = PhotoFlag.Reject, RejectedAt = at, Rating = 2 }.Normalized();
        var text = XmpSidecar.Write(null, rejected, DevelopSettings.Default);
        Assert.Contains("thixphoto:RejectedAt=\"2026-12-09T10:15:00Z\"", text, StringComparison.Ordinal);
        var read = XmpSidecar.Read(text)!.Marks;
        Assert.Equal((PhotoFlag.Reject, new DateTime(2026, 12, 9, 10, 15, 0, DateTimeKind.Utc)), (read.Flag, read.RejectedAt));
        Assert.Equal(DateTimeKind.Utc, read.RejectedAt!.Value.Kind);
        Assert.Equal(read, XmpSidecar.Read(XmpSidecar.Write(text, read, DevelopSettings.Default))!.Marks);

        // another zone is read as its moment in UTC; what is no moment is none
        Assert.Equal(new DateTime(2026, 12, 9, 9, 15, 0, DateTimeKind.Utc), PhotoMarks.RejectedOf("2026-12-09T10:15:00+01:00"));
        Assert.Null(PhotoMarks.RejectedOf("gestern"));
        Assert.Null(PhotoMarks.RejectedOf("2026-12-09"));

        // the flag leaves reject: the moment goes from the record of the marks and from the file (a write replaces it, an owned property)
        var picked = read with { Flag = PhotoFlag.Pick };
        Assert.Null(picked.Normalized().RejectedAt);
        Assert.DoesNotContain("RejectedAt", XmpSidecar.Write(text, picked.Normalized(), DevelopSettings.Default), StringComparison.Ordinal);

        // a moment beside no reject is not read (another program took the flag away and left it)
        Assert.Null(XmpSidecar.Read(text.Replace("thixphoto:Flag=\"reject\"", "thixphoto:Flag=\"pick\"", StringComparison.Ordinal))!.Marks.RejectedAt);
    }

    [Fact]
    public void A_reject_of_lightroom_has_no_moment_and_keeps_none()
    {
        // Lightroom rejects with xmp:Rating -1 and writes no moment: rejected all the same, never trashed by the timer
        const string lightroom = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
             <rdf:Description rdf:about="" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmp:Rating="-1"/>
            </rdf:RDF></x:xmpmeta>
            """;
        var read = XmpSidecar.Read(lightroom)!.Marks;
        Assert.Equal((PhotoFlag.Reject, (DateTime?)null), (read.Flag, read.RejectedAt));

        // a write keeps it without one while it stays rejected (a star, a keyword), and a new rejection gets the moment of now
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        Assert.Null(PhotoMarks.Stamped(read, read with { Keywords = ["Zähler"] }, now).RejectedAt);
        var none = read with { Flag = PhotoFlag.None };
        var again = PhotoMarks.Stamped(none, none with { Flag = PhotoFlag.Reject }, now);
        Assert.Equal(now, again.RejectedAt);
        Assert.Equal(now, PhotoMarks.Stamped(again, again with { Rating = 3, RejectedAt = null }, now.AddDays(5)).RejectedAt); // kept while it stays reject
        Assert.Equal(now, PhotoMarks.Stamped(again, again with { RejectedAt = now.AddYears(-3) }, now.AddDays(5)).RejectedAt); // what a client sends never counts
        Assert.Null(PhotoMarks.Stamped(again, again with { Flag = PhotoFlag.None }, now).RejectedAt);
        Assert.Contains("xmp:Rating=\"-1\"", XmpSidecar.Write(lightroom, read, DevelopSettings.Default), StringComparison.Ordinal);
        Assert.DoesNotContain("RejectedAt", XmpSidecar.Write(lightroom, read, DevelopSettings.Default), StringComparison.Ordinal);
    }

    [Fact]
    public void The_key_of_a_development_is_the_same_in_every_culture()
    {
        var hash = new string('a', 64);
        var develop = new DevelopSettings { Exposure = 0.25, CropRight = 0.75 };
        var english = Localization.Languages.In("en", () => develop.CacheKey(hash));
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal(english, develop.CacheKey(hash));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        Assert.Null(DevelopSettings.Default.CacheKey(hash));
        Assert.NotEqual(english, (develop with { Exposure = 0.3 }).CacheKey(hash));
        Assert.Equal(develop, DevelopSettings.FromJson(develop.ToJson()));
        Assert.Null(DevelopSettings.Default.ToJson());
    }

    [Fact]
    public void Turning_and_cropping_change_the_size()
    {
        using var source = new MagickImage(MagickColors.SkyBlue, 400, 200);
        using var turned = DevelopEngine.Develop(source.Clone() as MagickImage ?? throw new InvalidOperationException(), new DevelopSettings { Rotation = 1 });
        Assert.Equal((200u, 400u), (turned.Width, turned.Height));

        using var cropped = DevelopEngine.Develop((MagickImage)source.Clone(), new DevelopSettings { CropLeft = 0.25, CropRight = 0.75, CropTop = 0.5 });
        Assert.Equal((200u, 100u), (cropped.Width, cropped.Height));
    }

    [Fact]
    public void Straightening_turns_clockwise_like_ThixPhoto()
    {
        // a black line across the middle of a white picture: turned clockwise (y downwards), its right end goes down
        using var source = new MagickImage(MagickColors.White, 400, 400);
        new Drawables().StrokeColor(MagickColors.Black).StrokeWidth(6).Line(0, 200, 400, 200).Draw(source);
        using var turned = DevelopEngine.Develop((MagickImage)source.Clone(), new DevelopSettings { Angle = 20 });
        using var pixels = turned.GetPixels();
        var below = pixels.GetPixel(320, 200 + (int)Math.Round(120 * Math.Tan(20 * Math.PI / 180)))!.ToColor()!;
        var above = pixels.GetPixel(320, 200 - (int)Math.Round(120 * Math.Tan(20 * Math.PI / 180)))!.ToColor()!;
        Assert.True(below.R < 100, $"below: {below}");
        Assert.True(above.R > 200, $"above: {above}");
    }

    [Fact]
    public void Exposure_brightens_and_black_and_white_has_no_colour()
    {
        using var source = new MagickImage(new MagickColor("#806040"), 64, 64);
        using var brighter = DevelopEngine.Develop((MagickImage)source.Clone(), new DevelopSettings { Exposure = 1 });
        using var grey = DevelopEngine.Develop((MagickImage)source.Clone(), new DevelopSettings { Grayscale = true });
        using var p1 = brighter.GetPixels();
        using var p2 = grey.GetPixels();
        var bright = p1.GetPixel(32, 32)!.ToColor()!;
        var gray = p2.GetPixel(32, 32)!.ToColor()!;
        Assert.True(bright.R > 0x80 && bright.G > 0x60, bright.ToString());
        Assert.Equal(gray.R, gray.G);
        Assert.Equal(gray.G, gray.B);

        // clarity and sharpening run on a real size without failing
        using var big = new MagickImage("plasma:#ff8040-#2040a0", 300, 200);
        using var crisp = DevelopEngine.Develop(big, new DevelopSettings { Clarity = 40, Dehaze = 20, Sharpness = 80, Vignette = -30, Vibrance = 30 });
        Assert.Equal((300u, 200u), (crisp.Width, crisp.Height));
    }

    // ---- the tools that came later (ThixPhoto: Verstärken, Struktur, Himmel, Goldene Stunde, Laub, Leuchten, Farbstimmung, Korn, Rauschen) ---------------

    /// <summary>Every new tool at once, as ThixPhoto would send it.</summary>
    private static readonly DevelopSettings Creative = new()
    {
        Exposure = 0.3,
        Enhance = 50,
        Texture = -20,
        Sky = 60,
        GoldenHour = 40,
        Foliage = 35,
        Glow = 25,
        ShadowHue = 220,
        ShadowSaturation = 30,
        HighlightHue = 45,
        HighlightSaturation = 20,
        ToningBalance = -10,
        Grain = 30,
        NoiseReduction = 40,
        ColorNoiseReduction = 25,
    };

    /// <summary>The key of the developed thumbnails as MatPhoto made it before the new tools (the code of then): a development of then must keep it.</summary>
    internal static string KeyBefore(string contentHash, DevelopSettings d) => Key(BasicValues(contentHash, d));

    /// <summary>
    /// The key as MatPhoto made it when the new tools came (9b25815, before the engine drew noise reduction, grain and foliage otherwise): a development without
    /// those three keeps it.
    /// </summary>
    internal static string KeyOfTheFirstTools(string contentHash, DevelopSettings d)
    {
        var values = BasicValues(contentHash, d);
        if (d.Enhance != 0 || d.Texture != 0 || d.Sky != 0 || d.GoldenHour != 0 || d.Foliage != 0 || d.Glow != 0 || d.ShadowSaturation != 0 || d.HighlightSaturation != 0
            || d.Grain != 0 || d.NoiseReduction != 0 || d.ColorNoiseReduction != 0 || d.ShadowHue != 0 || d.HighlightHue != 0 || d.ToningBalance != 0)
        {
            values.AddRange([d.Enhance, d.Texture, d.Sky, d.GoldenHour, d.Foliage, d.Glow, d.ShadowHue, d.ShadowSaturation, d.HighlightHue, d.HighlightSaturation,
                d.ToningBalance, d.Grain, d.NoiseReduction, d.ColorNoiseReduction]);
        }

        return Key(values);
    }

    private static List<object> BasicValues(string contentHash, DevelopSettings d) =>
        ["develop-1", contentHash, d.Exposure, d.Contrast, d.Highlights, d.Shadows, d.Whites, d.Blacks, d.Temperature, d.Tint, d.Vibrance, d.Saturation,
            d.Clarity, d.Dehaze, d.Sharpness, d.Vignette, d.Grayscale, d.Rotation, d.FlipHorizontal, d.Angle, d.CropLeft, d.CropTop, d.CropRight, d.CropBottom];

    private static string Key(IEnumerable<object> values)
    {
        var text = string.Join('|', values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>A body of <c>PUT …/develop</c> as the endpoint reads it.</summary>
    private static JsonElement Change(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    [Fact]
    public void The_new_tools_carry_the_names_of_Adobe_and_ThixPhoto_in_the_sidecar()
    {
        var text = XmpSidecar.Write(null, Marks, Creative);

        // Adobe's names; what cannot be negative is written without a sign
        Assert.Contains("crs:Texture=\"-20\"", text, StringComparison.Ordinal);
        Assert.Contains("crs:GrainAmount=\"30\"", text, StringComparison.Ordinal);
        Assert.Contains("crs:LuminanceSmoothing=\"40\"", text, StringComparison.Ordinal);
        Assert.Contains("crs:ColorNoiseReduction=\"25\"", text, StringComparison.Ordinal);
        Assert.Contains("crs:SplitToningShadowHue=\"220\"", text, StringComparison.Ordinal);
        Assert.Contains("crs:SplitToningShadowSaturation=\"30\"", text, StringComparison.Ordinal);
        Assert.Contains("crs:SplitToningHighlightHue=\"45\"", text, StringComparison.Ordinal);
        Assert.Contains("crs:SplitToningHighlightSaturation=\"20\"", text, StringComparison.Ordinal);
        Assert.Contains("crs:SplitToningBalance=\"-10\"", text, StringComparison.Ordinal);

        // ThixPhoto's own tools in its namespace, without a sign
        Assert.Contains("thixphoto:Enhance=\"50\"", text, StringComparison.Ordinal);
        Assert.Contains("thixphoto:Sky=\"60\"", text, StringComparison.Ordinal);
        Assert.Contains("thixphoto:GoldenHour=\"40\"", text, StringComparison.Ordinal);
        Assert.Contains("thixphoto:Foliage=\"35\"", text, StringComparison.Ordinal);
        Assert.Contains("thixphoto:Glow=\"25\"", text, StringComparison.Ordinal);
        Assert.Contains("crs:Exposure2012=\"+0.30\"", text, StringComparison.Ordinal);
        Assert.DoesNotMatch("(GrainAmount|LuminanceSmoothing|ColorNoiseReduction|SplitToning(Shadow|Highlight)(Hue|Saturation)|Enhance|Sky|GoldenHour|Foliage|Glow)=\"[+-]", text);

        var read = XmpSidecar.Read(text)!;
        Assert.Equal(Creative, read.Develop);
        Assert.True(read.Develop.HasCreativeTone);

        // positive texture and balance keep their sign like the other sliders
        var positive = XmpSidecar.Write(null, PhotoMarks.Empty, new DevelopSettings { Texture = 15, ToningBalance = 30, HighlightSaturation = 10 });
        Assert.Contains("crs:Texture=\"+15\"", positive, StringComparison.Ordinal);
        Assert.Contains("crs:SplitToningBalance=\"+30\"", positive, StringComparison.Ordinal);
        Assert.Equal((15, 30, 10), (XmpSidecar.Read(positive)!.Develop.Texture, XmpSidecar.Read(positive)!.Develop.ToningBalance, XmpSidecar.Read(positive)!.Develop.HighlightSaturation));
    }

    [Fact]
    public void A_sidecar_of_Lightroom_gives_its_new_tools_and_keeps_the_foreign_ones()
    {
        const string lightroom = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/" x:xmptk="Adobe XMP Core 7.0">
             <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
              <rdf:Description rdf:about="" xmlns:crs="http://ns.adobe.com/camera-raw-settings/1.0/" xmlns:thixphoto="https://thixphoto.de/ns/1.0/"
                 crs:Texture="+12" crs:GrainAmount="25" crs:GrainSize="25" crs:GrainFrequency="50" crs:LuminanceSmoothing="10" crs:ColorNoiseReduction="25"
                 crs:SplitToningShadowHue="210" crs:SplitToningShadowSaturation="15" crs:SplitToningHighlightHue="50" crs:SplitToningHighlightSaturation="12"
                 crs:SplitToningBalance="+20" thixphoto:Glow="300" thixphoto:Sky="45"/>
             </rdf:RDF>
            </x:xmpmeta>
            """;
        var read = XmpSidecar.Read(lightroom)!.Develop;
        Assert.Equal((12, 25, 10, 25), (read.Texture, read.Grain, read.NoiseReduction, read.ColorNoiseReduction));
        Assert.Equal((210, 15, 50, 12, 20), (read.ShadowHue, read.ShadowSaturation, read.HighlightHue, read.HighlightSaturation, read.ToningBalance));
        Assert.Equal((100, 45), (read.Glow, read.Sky)); // out of range is brought back

        // what MatPhoto owns is rewritten (gone when it is 0), what Lightroom has beyond it stays
        var written = XmpSidecar.Write(lightroom, PhotoMarks.Empty, read with { Grain = 0, Glow = 0, Sky = 70 });
        Assert.Contains("crs:GrainSize=\"25\"", written, StringComparison.Ordinal);
        Assert.Contains("crs:GrainFrequency=\"50\"", written, StringComparison.Ordinal);
        Assert.DoesNotContain("GrainAmount", written, StringComparison.Ordinal);
        Assert.DoesNotContain("Glow", written, StringComparison.Ordinal);
        Assert.Contains("thixphoto:Sky=\"70\"", written, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(written, "SplitToningBalance"));
    }

    [Fact]
    public void A_development_of_before_keeps_its_key_and_every_new_tool_changes_it()
    {
        var hash = new string('b', 64);

        // the JSON an older client sends (and the record of a photo developed before keeps): the new tools are missing, so they are 0
        const string old = """{"exposure":0.3,"contrast":15,"vibrance":25,"rotation":1,"cropRight":0.5}""";
        var body = MarkService.Stored(JsonSerializer.Deserialize<DevelopSettings>(old, AppApiEndpoints.Json)!.Clamped());
        Assert.Equal(new DevelopSettings { Exposure = 0.3, Contrast = 15, Vibrance = 25, Rotation = 1, CropRight = 0.5 }, body);
        Assert.Equal(body, DevelopSettings.FromJson(old));
        Assert.False(body.HasCreativeTone);
        Assert.Equal(KeyBefore(hash, body), body.CacheKey(hash));
        Assert.Equal(KeyBefore(hash, new DevelopSettings { Grayscale = true }), new DevelopSettings { Grayscale = true }.CacheKey(hash));

        // every new tool makes another key – a hue or the balance alone too, like ThixPhoto's stamp
        DevelopSettings[] changed =
        [
            body with { Enhance = 40 }, body with { Texture = -10 }, body with { Sky = 30 }, body with { GoldenHour = 30 }, body with { Foliage = 30 },
            body with { Glow = 30 }, body with { ShadowHue = 200 }, body with { ShadowSaturation = 20 }, body with { HighlightHue = 40 },
            body with { HighlightSaturation = 20 }, body with { ToningBalance = 10 }, body with { Grain = 20 }, body with { NoiseReduction = 20 },
            body with { ColorNoiseReduction = 40 },
        ];
        var keys = new HashSet<string>(StringComparer.Ordinal) { body.CacheKey(hash)! };
        foreach (var settings in changed)
        {
            Assert.True(keys.Add(settings.CacheKey(hash)!), settings.ToString());
        }

        // a new tool alone is a development
        Assert.False(new DevelopSettings { Grain = 10 }.IsDefault);
        Assert.NotNull(new DevelopSettings { NoiseReduction = 10 }.ToJson());
        Assert.Equal(Creative, DevelopSettings.FromJson(Creative.ToJson()));
    }

    [Fact]
    public void The_new_tools_are_brought_into_their_range_and_rounded_like_ThixPhoto()
    {
        var wild = new DevelopSettings
        {
            Enhance = 150, Texture = -130, Sky = -5, GoldenHour = 100.4, Foliage = 33.4, Glow = double.NaN, ShadowHue = 400, ShadowSaturation = 7.6,
            HighlightHue = 39.6, HighlightSaturation = -3, ToningBalance = 133, Grain = 12.4, NoiseReduction = 101, ColorNoiseReduction = double.PositiveInfinity,
        };
        var stored = MarkService.Stored(wild);
        Assert.Equal((100, -100, 0, 100, 33, 0), (stored.Enhance, stored.Texture, stored.Sky, stored.GoldenHour, stored.Foliage, stored.Glow));
        Assert.Equal((360, 8, 40, 0, 100), (stored.ShadowHue, stored.ShadowSaturation, stored.HighlightHue, stored.HighlightSaturation, stored.ToningBalance));
        Assert.Equal((12, 100, 0), (stored.Grain, stored.NoiseReduction, stored.ColorNoiseReduction));
    }

    [Fact]
    public void The_crop_and_the_straightening_are_kept_to_five_decimals_like_ThixPhoto()
    {
        // ThixPhoto's DevelopService.Validate: what it sends comes back as it was, so it never takes MatPhoto for one that kept less
        var stored = MarkService.Stored(new DevelopSettings { Angle = 1.234567891, CropLeft = 0.1234567891, CropTop = 0.05, CropRight = 0.9000000000000001, CropBottom = 0.95 });
        Assert.Equal((1.23457, 0.12346, 0.05, 0.9, 0.95), (stored.Angle, stored.CropLeft, stored.CropTop, stored.CropRight, stored.CropBottom));
        Assert.Equal(stored, MarkService.Stored(stored));
        Assert.Equal(stored, XmpSidecar.Read(XmpSidecar.Write(null, PhotoMarks.Empty, stored))!.Develop);
    }

    [Fact]
    public void Lightrooms_colour_noise_reduction_of_a_raw_is_the_zero_line()
    {
        // Lightroom writes crs:ColorNoiseReduction="25" into the sidecar of every RAW: read again by the new reader, the photo keeps the key of before; 0 to 25
        // draw nothing and have one key (with the other tools too), above it the amount grows to the full one at 100
        const string raw = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description rdf:about="" xmlns:crs="http://ns.adobe.com/camera-raw-settings/1.0/" crs:Exposure2012="+0.35" crs:Sharpness="40"
              crs:ColorNoiseReduction="25" crs:ColorNoiseReductionDetail="50" crs:LuminanceSmoothing="0"/></rdf:RDF></x:xmpmeta>
            """;
        var hash = new string('c', 64);
        var develop = XmpSidecar.Read(raw)!.Develop;
        Assert.Equal(DevelopSettings.AdobeRawColorNoiseReduction, develop.ColorNoiseReduction);
        var before = develop with { ColorNoiseReduction = 0 };
        Assert.Equal(KeyBefore(hash, before), develop.CacheKey(hash));
        foreach (var amount in new[] { 0, 10, 25 })
        {
            Assert.Equal(before.CacheKey(hash), (develop with { ColorNoiseReduction = amount }).CacheKey(hash));
            Assert.Equal((before with { Texture = 20 }).CacheKey(hash), (before with { Texture = 20, ColorNoiseReduction = amount }).CacheKey(hash));
            Assert.Equal((before with { Grain = 10 }).CacheKey(hash), (before with { Grain = 10, ColorNoiseReduction = amount }).CacheKey(hash));
        }

        Assert.NotEqual(develop.CacheKey(hash), (develop with { ColorNoiseReduction = 26 }).CacheKey(hash));
        Assert.NotEqual((develop with { ColorNoiseReduction = 26 }).CacheKey(hash), (develop with { ColorNoiseReduction = 30 }).CacheKey(hash));

        // alone it is no development (as ThixPhoto, as before MatPhoto read it): no key, nothing for the record or the apps; above 25 it is one
        foreach (var amount in new[] { 1, 10, 25 })
        {
            var alone = new DevelopSettings { ColorNoiseReduction = amount };
            Assert.Equal((true, false, 0d), (alone.IsDefault, alone.HasCreativeTone, alone.ColorNoiseAmount));
            Assert.Null(alone.CacheKey(hash));
            Assert.Null(alone.ToJson());
        }

        var above = new DevelopSettings { ColorNoiseReduction = 26 };
        Assert.Equal((false, true, 1 / 75d), (above.IsDefault, above.HasCreativeTone, above.ColorNoiseAmount));
        Assert.NotNull(above.CacheKey(hash));
        Assert.Equal(above, DevelopSettings.FromJson(above.ToJson()));
        var random = new Random(11);
        var noisy = Fill(800, 600, (_, _) => (128 + random.Next(-20, 21), 128 + random.Next(-20, 21), 128 + random.Next(-20, 21)));
        byte[] Developed(double colourNoise)
        {
            var pixels = (byte[])noisy.Clone();
            DevelopEngine.Develop(pixels, 800, 600, before with { ColorNoiseReduction = colourNoise });
            return pixels;
        }

        var none = Developed(0);
        Assert.Equal(none, Developed(10));
        Assert.Equal(none, Developed(25));
        Assert.NotEqual(none, Developed(40));

        // 62.5 is half of the full amount: (62.5 − 25) / 75
        var half = (byte[])noisy.Clone();
        DevelopEngine.ApplyNoiseReduction(half, 800, 600, 0, 0.5, 800 / 4000f);
        DevelopEngine.Develop(half, 800, 600, before);
        Assert.Equal(half, Developed(62.5));
    }

    [Fact]
    public void A_development_with_noise_reduction_grain_or_foliage_gets_a_new_key_and_the_others_keep_theirs()
    {
        // the engine draws these three otherwise than when the new tools came: the pictures cached then are made again, every other one stays
        var hash = new string('e', 64);
        var creative = new DevelopSettings { Exposure = 0.3, Enhance = 50, Texture = 20, Sky = 40, GoldenHour = 30, Glow = 25, ShadowHue = 220, ShadowSaturation = 30 };
        Assert.Equal(KeyOfTheFirstTools(hash, creative), creative.CacheKey(hash));
        Assert.Equal(KeyOfTheFirstTools(hash, creative with { HighlightHue = 40 }), (creative with { HighlightHue = 40 }).CacheKey(hash));
        Assert.Equal(KeyBefore(hash, new DevelopSettings { Exposure = 0.3, Clarity = 20 }), new DevelopSettings { Exposure = 0.3, Clarity = 20 }.CacheKey(hash));

        DevelopSettings[] redrawn =
        [
            creative with { Grain = 20 }, creative with { Foliage = 30 }, creative with { NoiseReduction = 40 }, creative with { ColorNoiseReduction = 60 },
            new DevelopSettings { Grain = 20 }, new DevelopSettings { Exposure = 0.3, Foliage = 30 }, new DevelopSettings { NoiseReduction = 10, Rotation = 1 },
            new DevelopSettings { ColorNoiseReduction = 100 },
        ];
        foreach (var settings in redrawn)
        {
            Assert.NotEqual(KeyOfTheFirstTools(hash, settings), settings.CacheKey(hash));
        }

        // still a key of its own for every value
        Assert.NotEqual((creative with { Grain = 20 }).CacheKey(hash), (creative with { Grain = 21 }).CacheKey(hash));
        Assert.NotEqual((creative with { Foliage = 30 }).CacheKey(hash), (creative with { Grain = 30 }).CacheKey(hash));
    }

    [Fact]
    public void A_reader_that_reads_more_has_another_version()
    {
        // The sidecar owns these properties. Another one: raise XmpSidecar.ReaderVersion (the next scan reads every sidecar again, else the records of unchanged
        // sidecars never get it, and a write drops it from the file) and write the new list here. 3: mwg-rs:Regions (the faces) – read with the marks, written
        // only when the faces change (PeopleSidecars), so it is no owned property. 4: the video properties (thixphoto:TrimStart, TrimEnd, PosterTime, Mute) – owned
        // by a video edit only (XmpSidecar.VideoProperties), a change of marks leaves them. 5: thixphoto:RejectedAt, the moment of a rejection (the timer of a library).
        var owned = string.Join(' ', XmpSidecar.OwnedProperties.Select(name => $"{(name.Namespace == XmpSidecar.Thix ? "thixphoto" : name.Namespace == XmpSidecar.Crs ? "crs" : "other")}:{name.LocalName}"));
        Assert.Equal((5, "other:Rating other:Label other:subject other:hierarchicalSubject other:title other:description other:creator other:rights crs:ConvertToGrayscale "
            + "thixphoto:Flag thixphoto:RejectedAt thixphoto:Rotation thixphoto:FlipHorizontal crs:Exposure2012 crs:Contrast2012 crs:Highlights2012 crs:Shadows2012 crs:Whites2012 "
            + "crs:Blacks2012 crs:IncrementalTemperature crs:IncrementalTint crs:Vibrance crs:Saturation crs:Clarity2012 crs:Dehaze crs:Sharpness "
            + "crs:PostCropVignetteAmount crs:Texture crs:GrainAmount crs:LuminanceSmoothing crs:ColorNoiseReduction crs:SplitToningShadowHue "
            + "crs:SplitToningShadowSaturation crs:SplitToningHighlightHue crs:SplitToningHighlightSaturation crs:SplitToningBalance thixphoto:Enhance thixphoto:Sky "
            + "thixphoto:GoldenHour thixphoto:Foliage thixphoto:Glow thixphoto:Angle thixphoto:CropLeft thixphoto:CropTop thixphoto:CropRight thixphoto:CropBottom"),
            (XmpSidecar.ReaderVersion, owned));
        Assert.Equal("TrimStart TrimEnd PosterTime Mute", string.Join(' ', XmpSidecar.VideoProperties.Select(name => name.LocalName)));
    }

    [Fact]
    public void A_change_of_the_development_keeps_what_it_leaves_out()
    {
        // what an older client sends (it knows no new tools): only its fields change, the sky, the glow, the texture … stay
        var current = Creative with { Contrast = 10, Rotation = 1, CropRight = 0.8 };
        var older = Change("""{"exposure":0.5,"contrast":15,"vibrance":0,"rotation":1,"cropLeft":0,"cropRight":0.8}""");
        var merged = DevelopSettings.Merge(current, older);
        Assert.Equal(current with { Exposure = 0.5, Contrast = 15, Vibrance = 0 }, merged);

        // a photo without a development starts from 0 and the whole photo; names in any case; a null is left out; nothing is no change
        Assert.Equal(new DevelopSettings { Exposure = 0.3, Sky = 40 }, DevelopSettings.Merge(DevelopSettings.Default, Change("""{"Exposure":0.3,"SKY":40,"glow":null}""")));
        Assert.Equal(current, DevelopSettings.Merge(current, Change("{}")));
        Assert.Equal(current with { Glow = 0 }, DevelopSettings.Merge(current, Change("""{"glow":0}""")));

        // a value of the wrong kind is refused (with the field), so is a body that is no object
        Assert.Equal("$.sky", Assert.Throws<JsonException>(() => DevelopSettings.Merge(current, Change("""{"sky":"viel"}"""))).Path);
        Assert.Throws<JsonException>(() => DevelopSettings.Merge(current, Change("""{"grayscale":{"on":true}}""")));
        Assert.Throws<JsonException>(() => DevelopSettings.Merge(current, Change("[1,2]")));
        Assert.Throws<JsonException>(() => DevelopSettings.Merge(current, Change("null")));

        // Lightroom's texture and grain in the sidecar stay when an older client changes the exposure
        const string lightroom = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description rdf:about="" xmlns:crs="http://ns.adobe.com/camera-raw-settings/1.0/" crs:Exposure2012="+0.20" crs:Texture="+30" crs:GrainAmount="20"/>
            </rdf:RDF></x:xmpmeta>
            """;
        var file = XmpSidecar.Read(lightroom)!.Develop;
        var written = XmpSidecar.Write(lightroom, PhotoMarks.Empty, MarkService.Stored(DevelopSettings.Merge(file, Change("""{"exposure":0.5,"contrast":0}"""))));
        Assert.Contains("crs:Texture=\"+30\"", written, StringComparison.Ordinal);
        Assert.Contains("crs:GrainAmount=\"20\"", written, StringComparison.Ordinal);
        Assert.Contains("crs:Exposure2012=\"+0.50\"", written, StringComparison.Ordinal);
    }

    [Fact]
    public void A_change_names_each_field_once_and_far_too_many_names_are_refused_at_once()
    {
        // a field twice – in another case or the same – is refused with its name (it threw an ArgumentException: a 500 of the API)
        Assert.Equal("$.exposure", Assert.Throws<JsonException>(() => DevelopSettings.Merge(DevelopSettings.Default, Change("""{"exposure":0.5,"Exposure":0.7}"""))).Path);
        Assert.Equal("$.sky", Assert.Throws<JsonException>(() => DevelopSettings.Merge(DevelopSettings.Default, Change("""{"sky":10,"glow":5,"sky":20}"""))).Path);
        Assert.Equal("$.glow", Assert.Throws<JsonException>(() => DevelopSettings.Merge(DevelopSettings.Default, Change("""{"glow":null,"GLOW":5}"""))).Path);

        // names the development does not have are left out, as many as the limit has room for
        static string Names(int count, string last) => "{" + string.Join(',', Enumerable.Range(0, count).Select(i => $"\"k{i}\":{i}")) + "," + last + "}";
        Assert.Equal(new DevelopSettings { Glow = 30 }, DevelopSettings.Merge(DevelopSettings.Default, Change(Names(DevelopSettings.MaxChangeFields - 1, "\"glow\":30"))));
        Assert.Throws<JsonException>(() => DevelopSettings.Merge(DevelopSettings.Default, Change(Names(DevelopSettings.MaxChangeFields, "\"glow\":30"))));

        // a body of 100 000 names is refused at once (each was compared with every one before it: minutes of the server's time for one request)
        var huge = Change(Names(100_000, "\"glow\":30"));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<JsonException>(() => DevelopSettings.Merge(DevelopSettings.Default, huge));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), clock.Elapsed.ToString());
    }

    [Fact]
    public void A_change_that_is_no_text_is_refused_with_its_field()
    {
        // JSON the parser takes but that is no text – an escaped lone surrogate, in a name or in a number written as text – is a malformed change (it threw an
        // InvalidOperationException: a 500 of the API)
        Assert.Null(Assert.Throws<JsonException>(() => DevelopSettings.Merge(DevelopSettings.Default, Change("""{"\uDC00":0}"""))).Path);
        Assert.Equal("$.exposure", Assert.Throws<JsonException>(() => DevelopSettings.Merge(DevelopSettings.Default, Change("""{"exposure":"\uDC00"}"""))).Path);
        Assert.Equal("$.glow", Assert.Throws<JsonException>(() => DevelopSettings.Merge(DevelopSettings.Default, Change("""{"sky":10,"glow":"1\uD800"}"""))).Path);

        // a number written as text stays a number; a name the development does not have is left out, whatever its value
        Assert.Equal(new DevelopSettings { Exposure = 0.5 }, DevelopSettings.Merge(DevelopSettings.Default, Change("""{"exposure":"0.5","other":"\uDC00"}""")));
    }

    [Fact]
    public void The_api_shows_the_new_tools_in_camel_case()
    {
        var json = JsonSerializer.Serialize(Creative, AppApiEndpoints.Json);
        foreach (var name in new[] { "enhance", "texture", "sky", "goldenHour", "foliage", "glow", "shadowHue", "shadowSaturation", "highlightHue", "highlightSaturation",
            "toningBalance", "grain", "noiseReduction", "colorNoiseReduction" })
        {
            Assert.Contains($"\"{name}\":", json, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("hasCreativeTone", json, StringComparison.Ordinal);
        Assert.Equal(Creative, JsonSerializer.Deserialize<DevelopSettings>(json, AppApiEndpoints.Json));
    }

    // ---- the engine: each new tool in its direction ----------------------------------------------------------------------------------------

    private static byte[] Fill(int width, int height, Func<int, int, (int R, int G, int B)> colour)
    {
        var pixels = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (r, g, b) = colour(x, y);
                var index = (y * width + x) * 3;
                pixels[index] = (byte)Math.Clamp(r, 0, 255);
                pixels[index + 1] = (byte)Math.Clamp(g, 0, 255);
                pixels[index + 2] = (byte)Math.Clamp(b, 0, 255);
            }
        }

        return pixels;
    }

    private static (int R, int G, int B) Pixel(byte[] pixels, int width, int x, int y)
    {
        var index = (y * width + x) * 3;
        return (pixels[index], pixels[index + 1], pixels[index + 2]);
    }

    private static IEnumerable<double> Lumas(byte[] pixels)
    {
        for (var index = 0; index < pixels.Length; index += 3)
        {
            yield return 0.2126 * pixels[index] + 0.7152 * pixels[index + 1] + 0.0722 * pixels[index + 2];
        }
    }

    private static double Deviation(IEnumerable<double> values)
    {
        var list = values.ToList();
        var mean = list.Average();
        return Math.Sqrt(list.Sum(v => (v - mean) * (v - mean)) / list.Count);
    }

    private static IEnumerable<double> RedMinusGreen(byte[] pixels)
    {
        for (var index = 0; index < pixels.Length; index += 3)
        {
            yield return pixels[index] - pixels[index + 1];
        }
    }

    [Fact]
    public void The_local_tools_leave_a_flat_photo_flat_to_its_edges()
    {
        // a blur that faded at the edges drew a light frame with every tool that compares with it
        const int width = 200, height = 120;
        var pixels = Fill(width, height, (_, _) => (128, 128, 128));
        DevelopEngine.ApplyTexture(pixels, width, height, 0.8, 3);
        DevelopEngine.ApplyLocalContrast(pixels, width, height, 0.6, 20);
        DevelopEngine.ApplyGlow(pixels, width, height, 0.5, 15);

        // the radii of a photo of 4000 px: the fine blur is computed exactly, the wide one by ImageMagick
        DevelopEngine.ApplyNoiseReduction(pixels, width, height, 0.8, 0.8, 1);
        Assert.Equal(Pixel(pixels, width, 100, 60), Pixel(pixels, width, 0, 0));
        Assert.Equal(Pixel(pixels, width, 100, 60), Pixel(pixels, width, 199, 119));
        Assert.Single(Enumerable.Range(0, width * height).Select(i => Pixel(pixels, width, i % width, i / width)).Distinct());

        // the whole pipeline, with radii large enough for the blur on a smaller copy
        var image = new MagickImage(new MagickColor("#808080"), 900, 600);
        using var developed = DevelopEngine.Develop(image, new DevelopSettings
        {
            Texture = 60, Clarity = 50, Dehaze = 30, Glow = 60, NoiseReduction = 70, ColorNoiseReduction = 70, Sharpness = 60,
        });
        using var all = developed.GetPixelsUnsafe();
        var bytes = all.ToByteArray(PixelMapping.RGB)!;
        Assert.Single(Enumerable.Range(0, 900 * 600).Select(i => (bytes[i * 3], bytes[i * 3 + 1], bytes[i * 3 + 2])).Distinct());
    }

    [Fact]
    public void Golden_hour_warms_and_glow_brightens()
    {
        var warm = Fill(64, 64, (_, _) => (128, 128, 128));
        DevelopEngine.Develop(warm, 64, 64, new DevelopSettings { GoldenHour = 80 });
        var (r, g, b) = Pixel(warm, 64, 32, 32);
        Assert.True(r > 135 && b < 122 && g > 128, $"{r} {g} {b}");

        var glow = Fill(64, 64, (_, _) => (128, 128, 128));
        DevelopEngine.Develop(glow, 64, 64, new DevelopSettings { Glow = 60 });
        Assert.True(Pixel(glow, 64, 32, 32).R > 133, Pixel(glow, 64, 32, 32).ToString());
    }

    [Fact]
    public void The_sky_gets_deeper_and_the_ground_stays()
    {
        // a light blue sky above, a rough ground below
        const int width = 192, height = 128;
        (int, int, int) Scene(int x, int y) => y < height / 2 ? (135, 180, 232) : ((x / 2 + y / 2) % 2 == 0 ? (60, 80, 40) : (90, 110, 50));
        var pixels = Fill(width, height, Scene);
        var mask = DevelopEngine.SkyMask(pixels, width, height);
        Assert.True(mask.Sample(0.5f, 0.1f) > 0.8f, mask.Sample(0.5f, 0.1f).ToString(CultureInfo.InvariantCulture));
        Assert.True(mask.Sample(0.5f, 0.95f) < 0.01f);

        DevelopEngine.Develop(pixels, width, height, new DevelopSettings { Sky = 100 });
        var (r, g, b) = Pixel(pixels, width, 96, 16);
        Assert.True(b - r > (232 - 135) + 20, $"{r} {g} {b}"); // more colour
        Assert.True(0.2126 * r + 0.7152 * g + 0.0722 * b < 0.2126 * 135 + 0.7152 * 180 + 0.0722 * 232 - 10, $"{r} {g} {b}"); // a little darker
        foreach (var x in new[] { 10, 96, 181 })
        {
            var ground = Pixel(pixels, width, x, 120);
            var before = Scene(x, 120);
            Assert.True(Math.Abs(ground.R - before.Item1) <= 2 && Math.Abs(ground.G - before.Item2) <= 2 && Math.Abs(ground.B - before.Item3) <= 2, $"{ground} {before}");
        }
    }

    [Fact]
    public void Foliage_makes_green_richer()
    {
        var pixels = Fill(32, 32, (_, _) => (80, 140, 50));
        DevelopEngine.Develop(pixels, 32, 32, new DevelopSettings { Foliage = 100 });
        var (r, g, _) = Pixel(pixels, 32, 16, 16);
        Assert.True(g - r > 60 + 15, $"{r} {g}");
    }

    [Fact]
    public void Grain_adds_the_same_grain_every_time()
    {
        // 1600 px: grain of one pixel at its full strength
        const int width = 1600, height = 160;
        var first = Fill(width, height, (_, _) => (128, 128, 128));
        var second = Fill(width, height, (_, _) => (128, 128, 128));
        DevelopEngine.Develop(first, width, height, new DevelopSettings { Grain = 60 });
        DevelopEngine.Develop(second, width, height, new DevelopSettings { Grain = 60 });
        Assert.Equal(first, second);
        Assert.True(Deviation(Lumas(first)) > 3, Deviation(Lumas(first)).ToString(CultureInfo.InvariantCulture));
        Assert.InRange(Lumas(first).Average(), 125, 131); // grain, not light
    }

    [Fact]
    public void Noise_reduction_smooths_the_brightness_and_the_colour()
    {
        // 4000 px: the radii the noise reduction is made for
        const int width = 4000, height = 100;
        var random = new Random(7);
        var grey = new int[width * height];
        for (var i = 0; i < grey.Length; i++)
        {
            grey[i] = 128 + random.Next(-12, 13);
        }

        var luminance = Fill(width, height, (x, y) => (grey[y * width + x], grey[y * width + x], grey[y * width + x]));
        var before = Deviation(Lumas(luminance));
        DevelopEngine.Develop(luminance, width, height, new DevelopSettings { NoiseReduction = 80 });
        Assert.True(Deviation(Lumas(luminance)) < before * 0.6, $"{Deviation(Lumas(luminance))} of {before}");

        var colour = Fill(width, height, (_, _) => (128 + random.Next(-12, 13), 128 + random.Next(-12, 13), 128 + random.Next(-12, 13)));
        var chroma = Deviation(RedMinusGreen(colour));
        DevelopEngine.Develop(colour, width, height, new DevelopSettings { ColorNoiseReduction = 80 });
        Assert.True(Deviation(RedMinusGreen(colour)) < chroma * 0.5, $"{Deviation(RedMinusGreen(colour))} of {chroma}");
    }

    /// <summary>The picture made smaller by <paramref name="factor"/>: each pixel the mean of its block.</summary>
    private static byte[] Shrink(byte[] pixels, int width, int height, int factor)
    {
        var smallWidth = width / factor;
        return Fill(smallWidth, height / factor, (x, y) =>
        {
            int r = 0, g = 0, b = 0;
            for (var dy = 0; dy < factor; dy++)
            {
                for (var dx = 0; dx < factor; dx++)
                {
                    var (pr, pg, pb) = Pixel(pixels, width, x * factor + dx, y * factor + dy);
                    (r, g, b) = (r + pr, g + pg, b + pb);
                }
            }

            var count = factor * factor;
            return ((r + count / 2) / count, (g + count / 2) / count, (b + count / 2) / count);
        });
    }

    /// <summary>The standard deviation of the brightness in the middle (away from the edges).</summary>
    private static double Spread(byte[] pixels, int width, int height)
    {
        var values = new List<double>();
        for (var y = height / 4; y < height * 3 / 4; y++)
        {
            for (var x = width / 4; x < width * 3 / 4; x++)
            {
                var (r, g, b) = Pixel(pixels, width, x, y);
                values.Add(0.2126 * r + 0.7152 * g + 0.0722 * b);
            }
        }

        return Deviation(values);
    }

    [Fact]
    public void Noise_reduction_and_grain_look_the_same_at_every_size()
    {
        // a red jacket in front of green leaves, developed at 2000 px and made smaller, against the same developed at 500 px (a thumbnail): fixed radii of
        // 8 px let the red bleed into the green on the thumbnail
        (int, int, int) Scene(int x, int edge) => x < edge ? (200, 40, 40) : (40, 160, 40);
        var smoothing = new DevelopSettings { NoiseReduction = 100, ColorNoiseReduction = 100 };
        var large = Fill(2000, 1000, (x, _) => Scene(x, 1000));
        var small = Fill(500, 250, (x, _) => Scene(x, 250));
        Assert.Equal(Shrink(large, 2000, 1000, 4), small);
        DevelopEngine.Develop(large, 2000, 1000, smoothing);
        DevelopEngine.Develop(small, 500, 250, smoothing);
        var shrunk = Shrink(large, 2000, 1000, 4);
        for (var x = 230; x < 270; x++)
        {
            var expected = Pixel(shrunk, 500, x, 125);
            var actual = Pixel(small, 500, x, 125);
            Assert.True(Math.Abs(expected.R - actual.R) <= 12 && Math.Abs(expected.G - actual.G) <= 12 && Math.Abs(expected.B - actual.B) <= 12,
                $"x {x}: {expected} made smaller, {actual} developed small");
        }

        // grain: the cells sit at the same places of the photo at every size, and below 1600 px a pixel holds several of them, as when a photo is made smaller
        var grain = new DevelopSettings { Grain = 100 };
        var grey = Fill(3200, 320, (_, _) => (128, 128, 128));
        var greyHalf = Fill(1600, 160, (_, _) => (128, 128, 128));
        var greyQuarter = Fill(800, 80, (_, _) => (128, 128, 128));
        DevelopEngine.Develop(grey, 3200, 320, grain);
        DevelopEngine.Develop(greyHalf, 1600, 160, grain);
        DevelopEngine.Develop(greyQuarter, 800, 80, grain);
        var halved = Shrink(grey, 3200, 320, 2);
        var differences = Enumerable.Range(400, 800).Select(x => Math.Abs(Pixel(halved, 1600, x, 80).R - Pixel(greyHalf, 1600, x, 80).R)).ToList();
        Assert.True(differences.Average() < 1.5, $"the grain of 3200 px made smaller is the grain of 1600 px (mean difference {differences.Average():0.00})");
        var quartered = Shrink(grey, 3200, 320, 4);
        Assert.InRange(Spread(greyQuarter, 800, 80) / Spread(quartered, 800, 80), 0.75, 1.33);
    }

    [Fact]
    public void A_small_radius_of_the_noise_reduction_is_exact_and_one_too_small_to_see_is_left_out()
    {
        // a faint line on grey (below the threshold of an edge, so the fine blur weighs 0.8 everywhere), smoothed with the radii of a photo of 1000 px:
        // sigma 1.72 · 0.25 = 0.43, which a blur of fixed steps would leave out; the Gaussian of radius ceil(3 sigma), each pass rounded to whole levels
        const int width = 64, height = 9;
        static int Value(int x) => x == 32 ? 138 : 128;
        var pixels = Fill(width, height, (x, _) => (Value(x), Value(x), Value(x)));
        DevelopEngine.ApplyNoiseReduction(pixels, width, height, 0.8, 0, 1000 / 4000f);
        var sigma = (0.6 + 1.4 * 0.8) * 0.25;
        var radius = (int)Math.Ceiling(sigma * 3);
        var weights = Enumerable.Range(-radius, 2 * radius + 1).Select(k => Math.Exp(-k * k / (2 * sigma * sigma))).ToArray();
        for (var x = 28; x <= 36; x++)
        {
            var blurred = Math.Floor(Enumerable.Range(0, weights.Length).Sum(tap => weights[tap] * Value(x + tap - radius)) / weights.Sum() + 0.5);
            var expected = (int)(Value(x) + (blurred - Value(x)) * 0.8 + 0.5);
            Assert.Equal((expected, expected, expected), Pixel(pixels, width, x, 4));
        }

        Assert.Equal((137, 129), (Pixel(pixels, width, 32, 4).R, Pixel(pixels, width, 33, 4).R));

        // at the size of a small thumbnail both radii are below 0.3 px: nothing changes
        var line = Fill(width, height, (x, _) => (Value(x), Value(x) + 20, Value(x)));
        var before = (byte[])line.Clone();
        DevelopEngine.ApplyNoiseReduction(line, width, height, 0.8, 0.8, 120 / 4000f);
        Assert.Equal(before, line);
    }

    private static MagickImage Image(byte[] pixels, int width, int height) =>
        new(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGB));

    /// <summary>The RGB bytes of a picture, which is disposed.</summary>
    private static byte[] Bytes(MagickImage image)
    {
        using (image)
        {
            using var pixels = image.GetPixelsUnsafe();
            return pixels.ToByteArray(PixelMapping.RGB)!;
        }
    }

    [Fact]
    public void The_noise_reduction_follows_the_whole_picture_and_the_grain_the_part_that_is_shown()
    {
        // a crop keeps the noise as large as it was: the radii follow the long edge of the picture before it was cropped (2000 px), not of the part (1000 px) –
        // away from the edges of the crop (where the blur repeats the outermost pixels) the part is the part of the whole
        const int width = 2000, height = 1000;
        var random = new Random(5);
        var noisy = Fill(width, height, (_, _) => (128 + random.Next(-15, 16), 128 + random.Next(-15, 16), 128 + random.Next(-15, 16)));
        var smoothing = new DevelopSettings { NoiseReduction = 80, ColorNoiseReduction = 55 };
        var part = DevelopEngine.Develop(Image(noisy, width, height), smoothing with { CropLeft = 0.25, CropTop = 0.25, CropRight = 0.75, CropBottom = 0.75 });
        Assert.Equal((1000u, 500u), (part.Width, part.Height));
        var cropped = Bytes(part);
        var whole = Bytes(DevelopEngine.Develop(Image(noisy, width, height), smoothing));
        Assert.NotEqual(noisy, whole);
        for (var y = 20; y < 480; y += 3)
        {
            for (var x = 20; x < 980; x += 3)
            {
                Assert.Equal(Pixel(whole, width, 500 + x, 250 + y), Pixel(cropped, 1000, x, y));
            }
        }

        // the grain has cells of 1/1600 of what is shown: the left half of 3200 px is grained like a photo of 1600 px
        var grey = Fill(3200, 320, (_, _) => (128, 128, 128));
        var half = Bytes(DevelopEngine.Develop(Image(grey, 3200, 320), new DevelopSettings { Grain = 60, CropRight = 0.5 }));
        var small = Fill(1600, 320, (_, _) => (128, 128, 128));
        DevelopEngine.Develop(small, 1600, 320, new DevelopSettings { Grain = 60 });
        Assert.Equal(small, half);
    }

    [Fact]
    public void Foliage_goes_over_from_yellow_green_into_orange_without_an_edge()
    {
        // from yellow-green (hue about 85°) over yellow (60°, red as large as green) into orange: a step of the red never jumps (it was 23 levels in blue)
        var foliage = new DevelopSettings { Foliage = 100 };
        (int R, int G, int B) Developed(int red)
        {
            var pixels = Fill(4, 4, (_, _) => (red, 204, 38));
            DevelopEngine.Develop(pixels, 4, 4, foliage);
            return Pixel(pixels, 4, 2, 2);
        }

        var previous = Developed(130);
        for (var red = 131; red <= 230; red++)
        {
            var next = Developed(red);
            Assert.True(Math.Abs(next.R - previous.R) <= 4 && Math.Abs(next.G - previous.G) <= 4 && Math.Abs(next.B - previous.B) <= 4,
                $"red {red - 1} → {red}: {previous} → {next}");
            previous = next;
        }

        var orange = Developed(230);
        Assert.True(Math.Abs(orange.R - 230) <= 1 && Math.Abs(orange.G - 204) <= 1 && Math.Abs(orange.B - 38) <= 1, $"orange stays as it was: {orange}");
    }

    [Fact]
    public void Texture_raises_the_fine_contrast_and_softens_below_zero()
    {
        const int width = 200, height = 120;
        (int, int, int) Checker(int x, int y) => (x / 2 + y / 2) % 2 == 0 ? (110, 110, 110) : (146, 146, 146);
        var before = Deviation(Lumas(Fill(width, height, Checker)));
        var crisp = Fill(width, height, Checker);
        DevelopEngine.Develop(crisp, width, height, new DevelopSettings { Texture = 80 });
        var soft = Fill(width, height, Checker);
        DevelopEngine.Develop(soft, width, height, new DevelopSettings { Texture = -80 });
        Assert.True(Deviation(Lumas(crisp)) > before * 1.3, $"{Deviation(Lumas(crisp))} of {before}");
        Assert.True(Deviation(Lumas(soft)) < before * 0.8, $"{Deviation(Lumas(soft))} of {before}");
    }

    [Fact]
    public void Split_toning_tints_the_shadows_and_the_lights()
    {
        // dark on the left, light on the right: blue shadows, warm lights
        const int width = 100, height = 40;
        var pixels = Fill(width, height, (x, _) => x < width / 2 ? (50, 50, 50) : (210, 210, 210));
        DevelopEngine.Develop(pixels, width, height, new DevelopSettings { ShadowHue = 220, ShadowSaturation = 80, HighlightHue = 40, HighlightSaturation = 80 });
        var shadow = Pixel(pixels, width, 20, 20);
        var light = Pixel(pixels, width, 80, 20);
        Assert.True(shadow.B - shadow.R > 20, shadow.ToString());
        Assert.True(light.R - light.B > 20, light.ToString());

        // the balance: towards the lights (+) the middle takes more of the lights' colour
        int Warmth(double balance)
        {
            var middle = Fill(16, 16, (_, _) => (128, 128, 128));
            DevelopEngine.Develop(middle, 16, 16, new DevelopSettings { HighlightHue = 40, HighlightSaturation = 80, ToningBalance = balance });
            var (r, _, b) = Pixel(middle, 16, 8, 8);
            return r - b;
        }

        Assert.True(Warmth(100) > Warmth(-100) + 5, $"{Warmth(100)} {Warmth(-100)}");

        // also on black and white (sepia)
        var sepia = Fill(16, 16, (_, _) => (90, 140, 200));
        DevelopEngine.Develop(sepia, 16, 16, new DevelopSettings { Grayscale = true, ShadowHue = 35, ShadowSaturation = 60, HighlightHue = 35, HighlightSaturation = 60 });
        var tone = Pixel(sepia, 16, 8, 8);
        Assert.True(tone.R > tone.B + 10, tone.ToString());
    }

    [Fact]
    public void Enhance_brightens_a_dark_photo_and_leaves_a_balanced_one_about_as_it_is()
    {
        const int width = 200, height = 120;
        (int, int, int) Dark(int x, int y) => (10 + x / 4 + (y % 7), 12 + x / 4, 8 + x / 5);
        var dark = Fill(width, height, Dark);
        var statistics = DevelopEngine.Analyze(dark, width, height);
        Assert.True(statistics.Median < 0.25, statistics.ToString());
        var enhanced = DevelopEngine.Enhanced(new DevelopSettings { Enhance = 100 }, statistics);
        Assert.True(enhanced.Exposure > 0.5 && enhanced.Shadows >= 0 && enhanced.Vibrance > 0 && enhanced.Texture == 10 && enhanced.Clarity == 10, enhanced.ToString());
        Assert.Equal(0, DevelopEngine.Enhanced(new DevelopSettings { Enhance = 0 }, statistics).Exposure);

        var before = Lumas(dark).Average();
        DevelopEngine.Develop(dark, width, height, new DevelopSettings { Enhance = 100 });
        Assert.True(Lumas(dark).Average() > before + 20, $"{Lumas(dark).Average()} of {before}");

        // a photo with its light in the middle gets no more light
        var balanced = Fill(width, height, (x, y) => (40 + x, 50 + x, 60 + y));
        var middle = DevelopEngine.Enhanced(new DevelopSettings { Enhance = 100 }, DevelopEngine.Analyze(balanced, width, height));
        Assert.InRange(middle.Exposure, -0.3, 0.3);
    }
}
