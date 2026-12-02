using System.Globalization;
using ImageMagick;
using ImageMagick.Drawing;
using MatPhoto.Data;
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
}
