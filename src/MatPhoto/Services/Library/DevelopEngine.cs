using ImageMagick;

namespace MatPhoto.Services.Library;

/// <summary>
/// Develops a photo with its <see cref="DevelopSettings"/> – never the file, always a copy in memory (thumbnail, preview, download). The pipeline of ThixPhoto
/// (<c>ThixPhoto.Core/Imaging/DevelopEngine</c>) with the same constants on the pixels of ImageMagick (RGB bytes), so a photo looks the same in the app and in the
/// browser. The order is Lightroom's: turn, mirror, straighten and crop; noise reduction; then white balance and exposure (linear light); then the tone curve on the
/// brightness (whites, blacks, highlights, shadows, contrast), colour (vibrance, saturation, foliage, sky, black and white, golden hour, split toning) and the
/// vignette; then texture and clarity (local contrast), glow, sharpening and grain. Verstärken adds what the analysis of the photo asks for to the sliders before the
/// tone.
/// </summary>
public static class DevelopEngine
{
    private const int CurveSteps = 4096;
    private const float CurveRange = 1.5f;
    private const int MaskEdge = 192;

    /// <summary>
    /// The long edge the radii of the noise reduction are made for (a 12-megapixel photo): a render of another size gets radii in proportion, so a thumbnail,
    /// the preview, the full size and a download are smoothed alike. It is the long edge of the whole picture of that render (before it is turned and cropped): the
    /// noise has the size of the pixels of the photo, however much of it a crop keeps.
    /// </summary>
    private const float NoiseEdge = 4000f;

    /// <summary>The grain has cells of 1/<see cref="GrainCells"/> of the long edge of what is shown (after the crop): the same grain at every size.</summary>
    private const float GrainCells = 1600f;

    /// <summary>Below this sigma a blur changes no pixel visibly (its neighbours weigh less than 0.4 %).</summary>
    private const float SmallestBlur = 0.3f;

    /// <summary>Up to this sigma <see cref="ExactBlur"/> computes the blur itself; from here on <see cref="Blur"/> is close enough.</summary>
    private const float ExactBlurLimit = 3f;

    private static readonly float[] SrgbToLinear = BuildSrgbToLinear();
    private static readonly byte[] LinearToSrgb = BuildLinearToSrgb();

    /// <summary>
    /// Develops <paramref name="image"/> (sRGB, turned as the camera says, without alpha). It takes the picture over: the answer is the developed one (the same object
    /// when only the geometry changed, else a new one and the given one is disposed).
    /// </summary>
    public static MagickImage Develop(MagickImage image, DevelopSettings settings)
    {
        var sourceLongEdge = (int)Math.Max(image.Width, image.Height);
        ApplyGeometry(image, settings);
        if (!settings.HasTone)
        {
            return image;
        }

        var width = (int)image.Width;
        var height = (int)image.Height;
        byte[] pixels;
        using (var collection = image.GetPixelsUnsafe())
        {
            pixels = collection.ToByteArray(PixelMapping.RGB) ?? throw new InvalidOperationException("The pixels could not be read.");
        }

        image.Dispose();
        Develop(pixels, width, height, settings, sourceLongEdge);
        return new MagickImage(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGB));
    }

    /// <summary>Everything after the geometry, on RGB bytes in place, of pixels that are the whole picture (nothing cropped).</summary>
    public static void Develop(byte[] pixels, int width, int height, DevelopSettings settings) => Develop(pixels, width, height, settings, Math.Max(width, height));

    /// <summary>
    /// Everything after the geometry, on RGB bytes in place: noise reduction, Verstärken, the tone and colour, texture, clarity, glow, sharpening, grain.
    /// <paramref name="sourceLongEdge"/> is the long edge of the picture before it was turned and cropped (the radii of the noise reduction follow it).
    /// </summary>
    public static void Develop(byte[] pixels, int width, int height, DevelopSettings settings, int sourceLongEdge)
    {
        var longEdge = Math.Max(width, height);

        // Lightroom's colour noise reduction of a RAW (25, in the sidecar of every RAW it saw) is the zero line: up to it nothing, at 100 the full amount
        var colourNoise = Math.Max(0, settings.ColorNoiseReduction - DevelopSettings.AdobeRawColorNoiseReduction) / (100 - DevelopSettings.AdobeRawColorNoiseReduction);
        if (settings.NoiseReduction > 0.5 || colourNoise > 0)
        {
            ApplyNoiseReduction(pixels, width, height, settings.NoiseReduction / 100.0, colourNoise, sourceLongEdge / NoiseEdge);
        }

        var tone = settings.Enhance > 0.5 ? Enhanced(settings, Analyze(pixels, width, height)) : settings;
        var sky = tone.Sky > 0.5 ? SkyMask(pixels, width, height) : null;
        ApplyTone(pixels, width, height, tone, sky);
        if (Math.Abs(tone.Texture) > 0.5)
        {
            ApplyTexture(pixels, width, height, tone.Texture / 100.0, Math.Max(0.8f, longEdge / 500f));
        }

        if (Math.Abs(tone.Clarity) > 0.5 || Math.Abs(tone.Dehaze) > 0.5)
        {
            ApplyLocalContrast(pixels, width, height, tone.Clarity / 100.0 + Math.Max(0, tone.Dehaze) / 300.0, longEdge / 60f);
        }

        if (tone.Glow > 0.5)
        {
            ApplyGlow(pixels, width, height, tone.Glow / 100.0, longEdge / 45f);
        }

        if (tone.Sharpness > 0.5)
        {
            ApplySharpening(pixels, width, height, tone.Sharpness / 150.0 * 1.4, Math.Max(0.6f, longEdge / 2600f));
        }

        if (tone.Grain > 0.5)
        {
            // below 1600 px a pixel holds several cells: their mean is weaker, as when the photo is made smaller
            var cell = longEdge / GrainCells;
            ApplyGrain(pixels, width, height, tone.Grain / 100.0 * Math.Min(1, cell), Math.Max(1, cell));
        }
    }

    /// <summary>
    /// Looks at a photo: the brightness in steps, how much is very dark and very bright, how colourful it is and how much sky it has (a sample of up to about
    /// 60 000 pixels).
    /// </summary>
    public static ImageStatistics Analyze(byte[] pixels, int width, int height)
    {
        var histogram = new int[256];
        var step = Math.Max(1, (int)Math.Sqrt((double)width * height / 60_000));
        long count = 0, dark = 0, bright = 0;
        double saturation = 0;
        for (var y = 0; y < height; y += step)
        {
            var row = y * width * 3;
            for (var x = 0; x < width; x += step)
            {
                var pixel = row + x * 3;
                int r = pixels[pixel], g = pixels[pixel + 1], b = pixels[pixel + 2];
                var luma = (r * 54 + g * 183 + b * 19) >> 8;
                histogram[luma]++;
                count++;
                dark += luma < 30 ? 1 : 0;
                bright += luma > 250 ? 1 : 0;
                saturation += (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b))) / 255.0;
            }
        }

        double Percentile(double share)
        {
            var wanted = share * count;
            long sum = 0;
            for (var index = 0; index < 256; index++)
            {
                sum += histogram[index];
                if (sum >= wanted)
                {
                    return index / 255.0;
                }
            }

            return 1;
        }

        var mask = SkyMask(pixels, width, height);
        return new ImageStatistics(Percentile(0.5), Percentile(0.01), Percentile(0.1), Percentile(0.9), Percentile(0.99), (double)dark / count, (double)bright / count,
            saturation / count, mask.Values.Average());
    }

    /// <summary>
    /// Verstärken: what the analysis asks for, added to the sliders and scaled by <see cref="DevelopSettings.Enhance"/> – light towards a balanced middle, dark
    /// parts lifted and bright ones held back, the tones spread, more colour where there is little (vibrance spares what is colourful already, like skin), some
    /// texture and clarity.
    /// </summary>
    public static DevelopSettings Enhanced(DevelopSettings settings, ImageStatistics statistics)
    {
        var amount = Math.Clamp(settings.Enhance / 100.0, 0, 1);
        var median = Math.Max(0.01, SrgbToLinear[(int)Math.Round(statistics.Median * 255)]);
        // dark photos get brighter; bright ones (snow, a beach) stay bright and only lose light where it burns out
        var exposure = statistics.Median < 0.42
            ? Math.Clamp(Math.Log2(0.18 / median) * 0.45, 0, 0.9)
            : -Math.Clamp((statistics.BrightShare - 0.03) * 3, 0, 0.3);
        var shadows = 45 * Math.Clamp(statistics.DarkShare * 3 + Math.Max(0, 0.3 - statistics.Median) * 2, 0, 1);
        var highlights = -45 * Math.Clamp(statistics.BrightShare * 6 + Math.Max(0, statistics.P99 - 0.985) * 20, 0, 1);
        var whites = Math.Clamp((0.96 - statistics.P99) * 120, 0, 30);
        // deeper blacks only for a bright, flat (hazy) photo: a dark one needs its shadows
        var blacks = statistics.Median >= 0.3 ? -Math.Clamp((statistics.P01 - 0.03) * 150, 0, 25) : 0;
        var contrast = Math.Clamp((0.55 - (statistics.P90 - statistics.P10)) * 60, 0, 20);
        var vibrance = Math.Clamp(35 - statistics.Saturation * 100, 5, 35);
        return settings with
        {
            Exposure = Math.Clamp(settings.Exposure + exposure * amount, -5, 5),
            Shadows = Math.Clamp(settings.Shadows + shadows * amount, -100, 100),
            Highlights = Math.Clamp(settings.Highlights + highlights * amount, -100, 100),
            Whites = Math.Clamp(settings.Whites + whites * amount, -100, 100),
            Blacks = Math.Clamp(settings.Blacks + blacks * amount, -100, 100),
            Contrast = Math.Clamp(settings.Contrast + contrast * amount, -100, 100),
            Vibrance = Math.Clamp(settings.Vibrance + vibrance * amount, -100, 100),
            Texture = Math.Clamp(settings.Texture + 10 * amount, -100, 100),
            Clarity = Math.Clamp(settings.Clarity + 10 * amount, -100, 100),
        };
    }

    /// <summary>
    /// Where the sky is, 0 to 1, small (<see cref="MaskEdge"/> pixels on the long edge) and soft: bright, smooth parts in the upper half, blue ones most – the
    /// evening sky too, not the sea below it.
    /// </summary>
    public static SkyArea SkyMask(byte[] pixels, int width, int height)
    {
        var scale = Math.Min(1.0, (double)MaskEdge / Math.Max(width, height));
        var maskWidth = Math.Max(2, (int)Math.Round(width * scale));
        var maskHeight = Math.Max(2, (int)Math.Round(height * scale));
        var small = Shrink(pixels, width, height, maskWidth, maskHeight);
        var luma = new float[maskWidth * maskHeight];
        var blue = new float[maskWidth * maskHeight];
        for (var index = 0; index < luma.Length; index++)
        {
            float r = small[index * 3], g = small[index * 3 + 1], b = small[index * 3 + 2];
            luma[index] = (r * 0.2126f + g * 0.7152f + b * 0.0722f) / 255f;
            blue[index] = (b - r) / 255f;
        }

        var mask = new float[maskWidth * maskHeight];
        for (var y = 0; y < maskHeight; y++)
        {
            var place = 1 - (float)SmoothStep(0.3, 0.72, (double)y / maskHeight);
            for (var x = 0; x < maskWidth; x++)
            {
                var index = y * maskWidth + x;
                var gradient = Math.Abs(luma[y * maskWidth + Math.Min(maskWidth - 1, x + 1)] - luma[y * maskWidth + Math.Max(0, x - 1)])
                    + Math.Abs(luma[Math.Min(maskHeight - 1, y + 1) * maskWidth + x] - luma[Math.Max(0, y - 1) * maskWidth + x]);
                var smooth = 1 - (float)SmoothStep(0.03, 0.14, gradient);
                var lightness = (float)SmoothStep(0.18, 0.5, luma[index]);
                var colour = Math.Clamp(blue[index] * 4 + 0.45f, 0.45f, 1f);
                mask[index] = place * smooth * lightness * colour;
            }
        }

        BoxBlur(mask, maskWidth, maskHeight, 3);
        BoxBlur(mask, maskWidth, maskHeight, 3);
        return new SkyArea(mask, maskWidth, maskHeight);
    }

    /// <summary>
    /// Rauschen entfernen: brightness noise smoothed where the photo has no edge, colour noise taken from a wide blur (the brightness stays). The radii are
    /// 0.6 to 2 and 2 to 8 pixels times <paramref name="scale"/> (the long edge of the whole picture of the render / <see cref="NoiseEdge"/>);
    /// <paramref name="luminance"/> and <paramref name="colour"/> are the amounts, 0 to 1.
    /// </summary>
    public static void ApplyNoiseReduction(byte[] pixels, int width, int height, double luminance, double colour, double scale)
    {
        var fineSigma = (float)((0.6 + 1.4 * luminance) * scale);
        var wideSigma = (float)((2 + 6 * colour) * scale);
        var fine = luminance > 0 && fineSigma >= SmallestBlur ? ExactBlur(pixels, width, height, fineSigma) : null;
        var wide = colour > 0 && wideSigma >= SmallestBlur ? ExactBlur(pixels, width, height, wideSigma) : null;
        if (fine is null && wide is null)
        {
            return;
        }

        var threshold = (float)(0.025 + 0.06 * luminance);
        var strength = (float)luminance;
        var chroma = (float)colour;
        Parallel.For(0, height, y =>
        {
            var row = y * width * 3;
            for (var x = 0; x < width; x++)
            {
                var pixel = row + x * 3;
                float r = pixels[pixel] / 255f, g = pixels[pixel + 1] / 255f, b = pixels[pixel + 2] / 255f;
                if (fine is not null)
                {
                    float br = fine[pixel] / 255f, bg = fine[pixel + 1] / 255f, bb = fine[pixel + 2] / 255f;
                    var difference = Math.Abs(0.2126f * (r - br) + 0.7152f * (g - bg) + 0.0722f * (b - bb));
                    var weight = strength * (1 - (float)SmoothStep(threshold, threshold * 2.5, difference));
                    r += (br - r) * weight;
                    g += (bg - g) * weight;
                    b += (bb - b) * weight;
                }

                if (wide is not null)
                {
                    float wr = wide[pixel] / 255f, wg = wide[pixel + 1] / 255f, wb = wide[pixel + 2] / 255f;
                    var luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                    var wideLuma = 0.2126f * wr + 0.7152f * wg + 0.0722f * wb;
                    r = luma + (r - luma) + ((wr - wideLuma) - (r - luma)) * chroma;
                    g = luma + (g - luma) + ((wg - wideLuma) - (g - luma)) * chroma;
                    b = luma + (b - luma) + ((wb - wideLuma) - (b - luma)) * chroma;
                }

                pixels[pixel] = ToByte(r);
                pixels[pixel + 1] = ToByte(g);
                pixels[pixel + 2] = ToByte(b);
            }
        });
    }

    /// <summary>Struktur: the fine detail (a small radius), spared in the deepest shadows and the brightest lights; below zero it softens.</summary>
    public static void ApplyTexture(byte[] pixels, int width, int height, double amount, float radius)
    {
        var blurred = Blur(pixels, width, height, radius);
        var strength = (float)(amount > 0 ? amount * 1.6 : amount * 0.9);
        Combine(pixels, blurred, width, height, (value, blur) =>
        {
            var centred = 2 * value - 1;
            return value + strength * (value - blur) * (1 - centred * centred * centred * centred);
        });
    }

    /// <summary>Local contrast: the difference to a wide blur, strongest in the mid tones (clarity; a little for dehaze).</summary>
    public static void ApplyLocalContrast(byte[] pixels, int width, int height, double amount, float radius)
    {
        var blurred = Blur(pixels, width, height, radius);
        var strength = (float)(amount * 0.9);
        Combine(pixels, blurred, width, height, (value, blur) =>
        {
            var centred = 2 * value - 1;
            return value + strength * (value - blur) * (1 - centred * centred) * 2;
        });
    }

    /// <summary>Leuchten: a wide, soft copy of the lights laid over the photo (screen), the Orton effect.</summary>
    public static void ApplyGlow(byte[] pixels, int width, int height, double amount, float radius)
    {
        var blurred = Blur(pixels, width, height, radius);
        var strength = (float)(amount * 0.55);
        Parallel.For(0, height, y =>
        {
            var row = y * width * 3;
            for (var x = 0; x < width; x++)
            {
                var pixel = row + x * 3;
                var light = (blurred[pixel] * 0.2126f + blurred[pixel + 1] * 0.7152f + blurred[pixel + 2] * 0.0722f) / 255f;
                var weight = strength * (0.35f + 0.65f * (float)SmoothStep(0.3, 1.0, light));
                for (var channel = 0; channel < 3; channel++)
                {
                    var value = pixels[pixel + channel] / 255f;
                    var glow = blurred[pixel + channel] / 255f * weight;
                    pixels[pixel + channel] = ToByte(1 - (1 - value) * (1 - glow));
                }
            }
        });
    }

    /// <summary>Unsharp masking with a small radius.</summary>
    public static void ApplySharpening(byte[] pixels, int width, int height, double amount, float radius)
    {
        var blurred = Blur(pixels, width, height, radius);
        var strength = (float)amount;
        Combine(pixels, blurred, width, height, (value, blur) => value + strength * (value - blur));
    }

    /// <summary>
    /// Filmkorn: the same grain for the same photo (no random numbers), strongest in the mid tones, cells of <paramref name="cell"/> pixels (at least 1; a
    /// fraction makes cells of the two whole sizes around it, so the cells sit at the same places of the photo at every size).
    /// </summary>
    public static void ApplyGrain(byte[] pixels, int width, int height, double amount, float cell)
    {
        cell = Math.Max(1, cell);
        var strength = (float)(amount * 0.09);
        Parallel.For(0, height, y =>
        {
            var row = y * width * 3;
            var cellY = (int)(y / cell);
            for (var x = 0; x < width; x++)
            {
                var pixel = row + x * 3;
                var luma = (pixels[pixel] * 0.2126f + pixels[pixel + 1] * 0.7152f + pixels[pixel + 2] * 0.0722f) / 255f;
                var cellX = (int)(x / cell);
                var noise = (Noise(cellX, cellY) + Noise(cellX + 7919, cellY + 104729)) * 0.5f;
                var delta = noise * strength * (0.35f + 2.6f * luma * (1 - luma)) * 255f;
                pixels[pixel] = (byte)Math.Clamp(pixels[pixel] + delta, 0, 255);
                pixels[pixel + 1] = (byte)Math.Clamp(pixels[pixel + 1] + delta, 0, 255);
                pixels[pixel + 2] = (byte)Math.Clamp(pixels[pixel + 2] + delta, 0, 255);
            }
        });
    }

    /// <summary>Turns, mirrors, straightens and crops in place (relative to the photo as the camera turned it).</summary>
    public static void ApplyGeometry(MagickImage image, DevelopSettings settings)
    {
        var quarter = settings.Rotation & 3;
        if (quarter != 0)
        {
            image.Rotate(90 * quarter);
        }

        if (settings.FlipHorizontal)
        {
            image.Flop();
        }

        var turnedWidth = (double)image.Width;
        var turnedHeight = (double)image.Height;
        if (Math.Abs(settings.Angle) > 0.001)
        {
            // straightened: turned about the middle and enlarged so that no corner is empty
            var radians = Math.Abs(settings.Angle) * Math.PI / 180;
            var cos = Math.Cos(radians);
            var sin = Math.Sin(radians);
            var fill = Math.Max((turnedWidth * cos + turnedHeight * sin) / turnedWidth, (turnedWidth * sin + turnedHeight * cos) / turnedHeight);
            image.VirtualPixelMethod = VirtualPixelMethod.Edge;
            image.Distort(DistortMethod.ScaleRotateTranslate, fill, settings.Angle);
            image.ResetPage();
        }

        if (!settings.HasCrop || (settings.CropLeft <= 0.0001 && settings.CropTop <= 0.0001 && settings.CropRight >= 0.9999 && settings.CropBottom >= 0.9999))
        {
            return;
        }

        var left = Math.Clamp(settings.CropLeft, 0, 1);
        var top = Math.Clamp(settings.CropTop, 0, 1);
        var right = Math.Clamp(settings.CropRight, left + 0.01, 1);
        var bottom = Math.Clamp(settings.CropBottom, top + 0.01, 1);
        var x = (int)Math.Round(left * turnedWidth);
        var y = (int)Math.Round(top * turnedHeight);
        var width = Math.Max(1, (int)Math.Round((right - left) * turnedWidth));
        var height = Math.Max(1, (int)Math.Round((bottom - top) * turnedHeight));
        image.Crop(new MagickGeometry(x, y, (uint)Math.Min(width, (int)turnedWidth - x), (uint)Math.Min(height, (int)turnedHeight - y)));
        image.ResetPage();
    }

    /// <summary>The tone curve on the brightness (0 to <see cref="CurveRange"/>), as a table.</summary>
    public static float[] BuildCurve(DevelopSettings settings)
    {
        var blackPoint = -settings.Blacks / 100.0 * 0.08;
        var whitePoint = 1 - settings.Whites / 100.0 * 0.15;
        var highlights = settings.Highlights / 100.0;
        var shadows = settings.Shadows / 100.0;
        var contrast = Math.Clamp(settings.Contrast / 100.0 * 0.5 + settings.Dehaze / 100.0 * 0.12, -0.5, 0.5);
        var shoulder = settings.Exposure > 0 || settings.Highlights < 0 || settings.Whites > 0;

        var curve = new float[(int)(CurveSteps * CurveRange) + 1];
        for (var index = 0; index < curve.Length; index++)
        {
            var value = index / (double)CurveSteps;
            value = (value - blackPoint) / (whitePoint - blackPoint);

            if (highlights != 0)
            {
                var weight = SmoothStep(0.45, 1.0, value);
                value += highlights < 0 ? highlights * 0.28 * weight * value : highlights * 0.25 * weight * Math.Max(0, 1.05 - value);
            }

            if (shadows != 0)
            {
                var weight = 1 - SmoothStep(0.0, 0.55, value);
                value += shadows > 0 ? shadows * 0.25 * weight * Math.Max(0, 1 - value) : shadows * 0.3 * weight * Math.Max(0, value);
            }

            if (shoulder && value > 0.9)
            {
                value = 0.9 + 0.1 * Math.Tanh((value - 0.9) / 0.1);
            }

            value = Math.Clamp(value, 0, 1);
            if (contrast != 0)
            {
                var centred = 2 * value - 1;
                value += contrast * (value - 0.5) * (1 - centred * centred);
            }

            curve[index] = (float)Math.Clamp(value, 0, 1);
        }

        return curve;
    }

    /// <summary>White balance, exposure, tone curve, colour (with foliage, sky, golden hour and split toning) and vignette on RGB bytes, in place.</summary>
    public static void ApplyTone(byte[] pixels, int width, int height, DevelopSettings settings, SkyArea? sky = null)
    {
        var curve = BuildCurve(settings);
        var exposure = (float)Math.Pow(2, settings.Exposure);
        var temperature = settings.Temperature / 100.0;
        var tint = settings.Tint / 100.0;
        var redGain = 1 + 0.25 * temperature + 0.05 * tint;
        var greenGain = 1 - 0.18 * tint;
        var blueGain = 1 - 0.25 * temperature + 0.05 * tint;
        var norm = 0.2126 * redGain + 0.7152 * greenGain + 0.0722 * blueGain;
        var red = (float)(redGain / norm * exposure);
        var green = (float)(greenGain / norm * exposure);
        var blue = (float)(blueGain / norm * exposure);
        var haze = (float)(settings.Dehaze / 100.0 * 0.05);
        var saturation = (float)Math.Max(0, 1 + settings.Saturation / 100.0 + Math.Max(0, settings.Dehaze) / 100.0 * 0.2);
        var vibrance = (float)(settings.Vibrance / 100.0);
        var grayscale = settings.Grayscale;
        var vignette = (float)(settings.Vignette / 100.0 * 0.8);
        var foliage = (float)(settings.Foliage / 100.0);
        var skyAmount = sky is null ? 0f : (float)(settings.Sky / 100.0);
        var golden = (float)(settings.GoldenHour / 100.0);
        var shadowTint = HueTint(settings.ShadowHue);
        var highlightTint = HueTint(settings.HighlightHue);
        var shadowToning = (float)(settings.ShadowSaturation / 100.0 * 0.22);
        var highlightToning = (float)(settings.HighlightSaturation / 100.0 * 0.22);
        var pivot = (float)(0.5 - 0.25 * settings.ToningBalance / 100.0);
        var centreX = width / 2f;
        var centreY = height / 2f;

        Parallel.For(0, height, y =>
        {
            var row = y * width * 3;
            var dy = (y - centreY) / centreY;
            for (var x = 0; x < width; x++)
            {
                var pixel = row + x * 3;
                var r = SrgbToLinear[pixels[pixel]] * red;
                var g = SrgbToLinear[pixels[pixel + 1]] * green;
                var b = SrgbToLinear[pixels[pixel + 2]] * blue;
                if (haze != 0)
                {
                    r = (r - haze) / (1 - haze);
                    g = (g - haze) / (1 - haze);
                    b = (b - haze) / (1 - haze);
                }

                var rs = ToSrgb(r);
                var gs = ToSrgb(g);
                var bs = ToSrgb(b);

                // the curve on the brightness keeps the hue
                var luminance = 0.2126f * rs + 0.7152f * gs + 0.0722f * bs;
                var curved = Curve(curve, luminance);
                if (luminance > 0.002f)
                {
                    var factor = curved / luminance;
                    rs *= factor;
                    gs *= factor;
                    bs *= factor;
                }
                else
                {
                    rs += curved - luminance;
                    gs += curved - luminance;
                    bs += curved - luminance;
                }

                var grey = 0.299f * rs + 0.587f * gs + 0.114f * bs;
                if (grayscale)
                {
                    rs = gs = bs = grey;
                }
                else if (saturation != 1 || vibrance != 0)
                {
                    var max = Math.Max(rs, Math.Max(gs, bs));
                    var min = Math.Min(rs, Math.Min(gs, bs));
                    var chroma = Math.Clamp(max - min, 0, 1);
                    var amount = Math.Max(0, saturation * (1 + vibrance * (1 - chroma) * (vibrance > 0 ? 1 - chroma : 1)));
                    rs = grey + (rs - grey) * amount;
                    gs = grey + (gs - grey) * amount;
                    bs = grey + (bs - grey) * amount;
                }

                if (foliage != 0 && !grayscale)
                {
                    // greens and yellow-greens (hue 60° to 165°, fully from 80° to 130°): more colour, a little lighter. The weight is 0 at 60°, where green stops
                    // being the largest channel, so yellows go over into oranges without an edge
                    var max = Math.Max(rs, Math.Max(gs, bs));
                    var min = Math.Min(rs, Math.Min(gs, bs));
                    var chroma = max - min;
                    if (chroma > 0.03f && max == gs)
                    {
                        var hue = 120f + 60f * (bs - rs) / chroma;
                        var weight = foliage * (float)(SmoothStep(60, 80, hue) * (1 - SmoothStep(130, 165, hue))) * (float)SmoothStep(0.03, 0.15, chroma);
                        var leaf = 0.299f * rs + 0.587f * gs + 0.114f * bs;
                        rs = leaf + (rs - leaf) * (1 + 0.65f * weight) + 0.035f * weight - 0.03f * weight * Math.Max(0, rs - bs);
                        gs = leaf + (gs - leaf) * (1 + 0.65f * weight) + 0.045f * weight;
                        bs = leaf + (bs - leaf) * (1 + 0.65f * weight) + 0.02f * weight;
                    }
                }

                if (skyAmount != 0)
                {
                    // the sky deeper and richer: more colour, a little darker where it is bright
                    var weight = sky!.Sample((float)x / width, (float)y / height) * skyAmount;
                    if (weight > 0.002f)
                    {
                        var air = 0.299f * rs + 0.587f * gs + 0.114f * bs;
                        var darken = 1 - 0.32f * weight * (float)SmoothStep(0.2, 0.95, air);
                        rs = (air + (rs - air) * (1 + 0.75f * weight)) * darken;
                        gs = (air + (gs - air) * (1 + 0.75f * weight)) * darken;
                        bs = (air + (bs - air) * (1 + 0.75f * weight)) * darken + 0.02f * weight * (bs > rs ? 1 : 0);
                    }
                }

                if (golden != 0)
                {
                    // the warm light of the evening: most in the mid tones and the lights
                    var light = 0.2126f * rs + 0.7152f * gs + 0.0722f * bs;
                    var weight = golden * (0.3f + 0.7f * (float)SmoothStep(0.1, 0.85, light));
                    rs += 0.09f * weight;
                    gs += 0.035f * weight;
                    bs -= 0.07f * weight;
                }

                if (shadowToning != 0 || highlightToning != 0)
                {
                    // split toning: the colour of the shadows below the pivot, the colour of the lights above it (also on black and white: sepia)
                    var light = 0.2126f * rs + 0.7152f * gs + 0.0722f * bs;
                    var shadowWeight = shadowToning * (1 - (float)SmoothStep(0.02, pivot + 0.3, light));
                    var highlightWeight = highlightToning * (float)SmoothStep(pivot - 0.3, 0.98, light);
                    rs += shadowTint.R * shadowWeight + highlightTint.R * highlightWeight;
                    gs += shadowTint.G * shadowWeight + highlightTint.G * highlightWeight;
                    bs += shadowTint.B * shadowWeight + highlightTint.B * highlightWeight;
                }

                if (vignette != 0)
                {
                    var dx = (x - centreX) / centreX;
                    var distance = MathF.Sqrt((dx * dx + dy * dy) / 2);
                    var weight = (float)SmoothStep(0.3, 1.0, distance) * vignette;
                    if (weight < 0)
                    {
                        rs *= 1 + weight;
                        gs *= 1 + weight;
                        bs *= 1 + weight;
                    }
                    else
                    {
                        rs += (1 - rs) * weight;
                        gs += (1 - gs) * weight;
                        bs += (1 - bs) * weight;
                    }
                }

                pixels[pixel] = ToByte(rs);
                pixels[pixel + 1] = ToByte(gs);
                pixels[pixel + 2] = ToByte(bs);
            }
        });
    }

    /// <summary>
    /// A Gaussian blur of RGB bytes (a wide one on a smaller copy: the same look, a fraction of the time). At the edges the photo goes on as it ends (the virtual
    /// pixels repeat the outermost ones, like ThixPhoto's padded blur): a blur that faded at the edges would draw a light frame with every tool that compares with it.
    /// </summary>
    private static byte[] Blur(byte[] pixels, int width, int height, float sigma)
    {
        using var image = new MagickImage(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGB));
        image.VirtualPixelMethod = VirtualPixelMethod.Edge;
        var factor = Math.Max(1, sigma / 3f);
        if (factor > 1.5f)
        {
            var small = new MagickGeometry((uint)Math.Max(1, width / factor), (uint)Math.Max(1, height / factor)) { IgnoreAspectRatio = true };
            image.Resize(small);
            image.Blur(0, sigma / factor);
            image.Resize(new MagickGeometry((uint)width, (uint)height) { IgnoreAspectRatio = true });
        }
        else
        {
            image.Blur(0, sigma);
        }

        using var collection = image.GetPixelsUnsafe();
        return collection.ToByteArray(PixelMapping.RGB) ?? throw new InvalidOperationException("The pixels could not be read.");
    }

    /// <summary>
    /// A blurred copy whose radius is exact also when it is small (ThixPhoto's: Skia leaves a sigma below 0.8 out and rounds the others in steps, so a radius that
    /// shrinks with the render would jump). Below <see cref="ExactBlurLimit"/> the Gaussian is computed here – rows, then columns, the edge pixels repeated, each
    /// pass rounded to bytes – and from there on <see cref="Blur"/> is close enough.
    /// </summary>
    private static byte[] ExactBlur(byte[] pixels, int width, int height, float sigma)
    {
        if (sigma >= ExactBlurLimit)
        {
            return Blur(pixels, width, height, sigma);
        }

        var radius = (int)Math.Ceiling(sigma * 3);
        var kernel = new float[2 * radius + 1];
        for (var k = -radius; k <= radius; k++)
        {
            kernel[k + radius] = MathF.Exp(-k * k / (2 * sigma * sigma));
        }

        var total = kernel.Sum();
        for (var index = 0; index < kernel.Length; index++)
        {
            kernel[index] /= total;
        }

        var rows = new byte[pixels.Length];
        var blurred = new byte[pixels.Length];
        Parallel.For(0, height, y =>
        {
            // the pixels each tap reads, from the first of the row (near the edges the first and the last pixel repeated)
            Span<int> inside = stackalloc int[kernel.Length];
            Span<int> edge = stackalloc int[kernel.Length];
            var row = y * width * 3;
            for (var tap = 0; tap < kernel.Length; tap++)
            {
                inside[tap] = row + (tap - radius) * 3;
            }

            for (var x = 0; x < width; x++)
            {
                if (x < radius || x >= width - radius)
                {
                    for (var tap = 0; tap < kernel.Length; tap++)
                    {
                        edge[tap] = row + Math.Clamp(x + tap - radius, 0, width - 1) * 3;
                    }

                    BlurPixel(pixels, edge, 0, kernel, rows, row + x * 3);
                }
                else
                {
                    BlurPixel(pixels, inside, x * 3, kernel, rows, row + x * 3);
                }
            }
        });
        Parallel.For(0, height, y =>
        {
            Span<int> sources = stackalloc int[kernel.Length];
            for (var tap = 0; tap < kernel.Length; tap++)
            {
                sources[tap] = Math.Clamp(y + tap - radius, 0, height - 1) * width * 3;
            }

            var row = y * width * 3;
            for (var x = 0; x < width; x++)
            {
                BlurPixel(rows, sources, x * 3, kernel, blurred, row + x * 3);
            }
        });
        return blurred;
    }

    /// <summary>One pixel of <see cref="ExactBlur"/>: the weighted sum of the pixels at <paramref name="sources"/> + <paramref name="offset"/>, rounded.</summary>
    private static void BlurPixel(byte[] input, ReadOnlySpan<int> sources, int offset, float[] kernel, byte[] output, int target)
    {
        float r = 0, g = 0, b = 0;
        for (var tap = 0; tap < kernel.Length; tap++)
        {
            var pixel = sources[tap] + offset;
            var weight = kernel[tap];
            r += input[pixel] * weight;
            g += input[pixel + 1] * weight;
            b += input[pixel + 2] * weight;
        }

        output[target] = (byte)Math.Min(255f, r + 0.5f);
        output[target + 1] = (byte)Math.Min(255f, g + 0.5f);
        output[target + 2] = (byte)Math.Min(255f, b + 0.5f);
    }

    /// <summary>Changes the brightness of every pixel by what <paramref name="combine"/> makes of it and of the blurred picture (the colour is kept).</summary>
    private static void Combine(byte[] pixels, byte[] blurred, int width, int height, Func<float, float, float> combine)
    {
        Parallel.For(0, height, y =>
        {
            var row = y * width * 3;
            for (var x = 0; x < width; x++)
            {
                var pixel = row + x * 3;
                var value = (pixels[pixel] * 0.2126f + pixels[pixel + 1] * 0.7152f + pixels[pixel + 2] * 0.0722f) / 255f;
                var blurValue = (blurred[pixel] * 0.2126f + blurred[pixel + 1] * 0.7152f + blurred[pixel + 2] * 0.0722f) / 255f;
                var delta = (combine(value, blurValue) - value) * 255f;
                pixels[pixel] = (byte)Math.Clamp(pixels[pixel] + delta, 0, 255);
                pixels[pixel + 1] = (byte)Math.Clamp(pixels[pixel + 1] + delta, 0, 255);
                pixels[pixel + 2] = (byte)Math.Clamp(pixels[pixel + 2] + delta, 0, 255);
            }
        });
    }

    /// <summary>The colour of a hue as offsets that leave the brightness about as it is (red, green, blue).</summary>
    private static (float R, float G, float B) HueTint(double hue)
    {
        var h = ((hue % 360) + 360) % 360 / 60.0;
        var x = (float)(1 - Math.Abs(h % 2 - 1));
        var (r, g, b) = (int)h switch
        {
            0 => (1f, x, 0f),
            1 => (x, 1f, 0f),
            2 => (0f, 1f, x),
            3 => (0f, x, 1f),
            4 => (x, 0f, 1f),
            _ => (1f, 0f, x),
        };
        var mean = 0.2126f * r + 0.7152f * g + 0.0722f * b;
        return (r - mean, g - mean, b - mean);
    }

    /// <summary>
    /// A small copy of RGB bytes as floats (0 to 255): every pixel of the copy is the mean of the pixels it covers (the size of the mask of the sky; ThixPhoto lets Skia
    /// resize).
    /// </summary>
    private static float[] Shrink(byte[] pixels, int width, int height, int targetWidth, int targetHeight)
    {
        var small = new float[targetWidth * targetHeight * 3];
        Parallel.For(0, targetHeight, ty =>
        {
            var y0 = Math.Min(height - 1, (int)((long)ty * height / targetHeight));
            var y1 = Math.Max(y0 + 1, Math.Min(height, (int)((long)(ty + 1) * height / targetHeight)));
            for (var tx = 0; tx < targetWidth; tx++)
            {
                var x0 = Math.Min(width - 1, (int)((long)tx * width / targetWidth));
                var x1 = Math.Max(x0 + 1, Math.Min(width, (int)((long)(tx + 1) * width / targetWidth)));
                double r = 0, g = 0, b = 0;
                for (var y = y0; y < y1; y++)
                {
                    var row = y * width * 3;
                    for (var x = x0; x < x1; x++)
                    {
                        var pixel = row + x * 3;
                        r += pixels[pixel];
                        g += pixels[pixel + 1];
                        b += pixels[pixel + 2];
                    }
                }

                var count = (double)(y1 - y0) * (x1 - x0);
                var target = (ty * targetWidth + tx) * 3;
                small[target] = (float)(r / count);
                small[target + 1] = (float)(g / count);
                small[target + 2] = (float)(b / count);
            }
        });
        return small;
    }

    /// <summary>A box blur of a small mask, in place (rows, then columns).</summary>
    private static void BoxBlur(float[] values, int width, int height, int radius)
    {
        var line = new float[Math.Max(width, height)];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                float sum = 0;
                var count = 0;
                for (var k = Math.Max(0, x - radius); k <= Math.Min(width - 1, x + radius); k++, count++)
                {
                    sum += values[y * width + k];
                }

                line[x] = sum / count;
            }

            Array.Copy(line, 0, values, y * width, width);
        }

        for (var x = 0; x < width; x++)
        {
            for (var y = 0; y < height; y++)
            {
                float sum = 0;
                var count = 0;
                for (var k = Math.Max(0, y - radius); k <= Math.Min(height - 1, y + radius); k++, count++)
                {
                    sum += values[k * width + x];
                }

                line[y] = sum / count;
            }

            for (var y = 0; y < height; y++)
            {
                values[y * width + x] = line[y];
            }
        }
    }

    /// <summary>A number from −1 to 1 for a place (a hash: the same place gives the same number, the same as ThixPhoto's).</summary>
    private static float Noise(int x, int y)
    {
        unchecked
        {
            var hash = (uint)(x * 374761393 + y * 668265263);
            hash = (hash ^ (hash >> 13)) * 1274126177;
            hash ^= hash >> 16;
            return (hash & 0xFFFF) / 32767.5f - 1;
        }
    }

    private static float Curve(float[] curve, float value)
    {
        if (value <= 0)
        {
            return curve[0];
        }

        var position = value * CurveSteps;
        var index = (int)position;
        if (index >= curve.Length - 1)
        {
            return curve[^1];
        }

        var fraction = position - index;
        return curve[index] + (curve[index + 1] - curve[index]) * fraction;
    }

    /// <summary>Linear light to sRGB (0 to 4 in steps of 1/4096; above 1 it goes on, the curve rolls it off).</summary>
    private static float ToSrgb(float linear)
    {
        if (linear <= 0)
        {
            return 0;
        }

        if (linear >= 1)
        {
            return 1.055f * MathF.Pow(linear, 1 / 2.4f) - 0.055f;
        }

        var position = linear * 4095;
        var index = (int)position;
        var fraction = index >= 4095 ? 0 : (LinearToSrgb[index + 1] - LinearToSrgb[index]) / 255f * (position - index);
        return LinearToSrgb[index] / 255f + fraction;
    }

    private static byte ToByte(float value) => (byte)Math.Clamp((int)(value * 255f + 0.5f), 0, 255);

    private static double SmoothStep(double edge0, double edge1, double value)
    {
        var t = Math.Clamp((value - edge0) / (edge1 - edge0), 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static float[] BuildSrgbToLinear()
    {
        var table = new float[256];
        for (var index = 0; index < 256; index++)
        {
            var value = index / 255.0;
            table[index] = (float)(value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4));
        }

        return table;
    }

    private static byte[] BuildLinearToSrgb()
    {
        var table = new byte[4096];
        for (var index = 0; index < table.Length; index++)
        {
            var value = index / 4095.0;
            var srgb = value <= 0.0031308 ? value * 12.92 : 1.055 * Math.Pow(value, 1 / 2.4) - 0.055;
            table[index] = (byte)Math.Clamp((int)Math.Round(srgb * 255), 0, 255);
        }

        return table;
    }
}

/// <summary>
/// What the analysis of a photo found (<see cref="DevelopEngine.Analyze"/>): the brightness in steps (sRGB, 0 to 1), the shares of very dark and of burnt-out pixels,
/// the mean colourfulness and the share of sky.
/// </summary>
public sealed record ImageStatistics(double Median, double P01, double P10, double P90, double P99, double DarkShare, double BrightShare, double Saturation, double SkyShare);

/// <summary>A soft mask of the sky (0 to 1), small; <see cref="Sample"/> reads it at a place of the photo given from 0 to 1.</summary>
public sealed record SkyArea(float[] Values, int Width, int Height)
{
    public float Sample(float u, float v)
    {
        var fx = Math.Clamp(u, 0, 1) * (Width - 1);
        var fy = Math.Clamp(v, 0, 1) * (Height - 1);
        var x0 = (int)fx;
        var y0 = (int)fy;
        var x1 = Math.Min(Width - 1, x0 + 1);
        var y1 = Math.Min(Height - 1, y0 + 1);
        var tx = fx - x0;
        var ty = fy - y0;
        var top = Values[y0 * Width + x0] + (Values[y0 * Width + x1] - Values[y0 * Width + x0]) * tx;
        var bottom = Values[y1 * Width + x0] + (Values[y1 * Width + x1] - Values[y1 * Width + x0]) * tx;
        return top + (bottom - top) * ty;
    }
}
