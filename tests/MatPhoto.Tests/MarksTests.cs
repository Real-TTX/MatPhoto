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
    internal static string KeyBefore(string contentHash, DevelopSettings d)
    {
        object[] values = ["develop-1", contentHash, d.Exposure, d.Contrast, d.Highlights, d.Shadows, d.Whites, d.Blacks, d.Temperature, d.Tint, d.Vibrance, d.Saturation,
            d.Clarity, d.Dehaze, d.Sharpness, d.Vignette, d.Grayscale, d.Rotation, d.FlipHorizontal, d.Angle, d.CropLeft, d.CropTop, d.CropRight, d.CropBottom];
        var text = string.Join('|', values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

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
            body with { ColorNoiseReduction = 20 },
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
        DevelopEngine.ApplyNoiseReduction(pixels, width, height, 0.8, 0.8);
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
        const int width = 400, height = 300;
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
        const int width = 240, height = 160;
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
