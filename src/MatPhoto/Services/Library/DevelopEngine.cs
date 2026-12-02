using ImageMagick;

namespace MatPhoto.Services.Library;

/// <summary>
/// Develops a photo with its <see cref="DevelopSettings"/> â€“ never the file, always a copy in memory (thumbnail, preview, download). The pipeline of ThixPhoto
/// (<c>ThixPhoto.Core/Imaging/DevelopEngine</c>) on the pixels of ImageMagick, so a photo looks the same in the app and in the browser. The order is Lightroom's: turn,
/// mirror, straighten and crop; then white balance and exposure (linear light); then the tone curve on the brightness (whites, blacks, highlights, shadows, contrast),
/// colour (vibrance, saturation, black and white) and the vignette; then clarity (local contrast) and sharpening.
/// </summary>
public static class DevelopEngine
{
    private const int CurveSteps = 4096;
    private const float CurveRange = 1.5f;

    private static readonly float[] SrgbToLinear = BuildSrgbToLinear();
    private static readonly byte[] LinearToSrgb = BuildLinearToSrgb();

    /// <summary>
    /// Develops <paramref name="image"/> (sRGB, turned as the camera says, without alpha). It takes the picture over: the answer is the developed one (the same object
    /// when only the geometry changed, else a new one and the given one is disposed).
    /// </summary>
    public static MagickImage Develop(MagickImage image, DevelopSettings settings)
    {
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

        ApplyTone(pixels, width, height, settings);
        if (Math.Abs(settings.Clarity) > 0.5 || Math.Abs(settings.Dehaze) > 0.5)
        {
            var blurred = Blur(pixels, width, height, Math.Max(width, height) / 60f);
            var strength = (float)((settings.Clarity / 100.0 + Math.Max(0, settings.Dehaze) / 300.0) * 0.9);
            Combine(pixels, blurred, width, height, (value, blur) =>
            {
                var centred = 2 * value - 1;
                return value + strength * (value - blur) * (1 - centred * centred) * 2;
            });
        }

        if (settings.Sharpness > 0.5)
        {
            var blurred = Blur(pixels, width, height, Math.Max(0.6f, Math.Max(width, height) / 2600f));
            var strength = (float)(settings.Sharpness / 150.0 * 1.4);
            Combine(pixels, blurred, width, height, (value, blur) => value + strength * (value - blur));
        }

        return new MagickImage(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGB));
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

    /// <summary>White balance, exposure, tone curve, colour and vignette on RGB bytes, in place.</summary>
    public static void ApplyTone(byte[] pixels, int width, int height, DevelopSettings settings)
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

    /// <summary>A Gaussian blur of RGB bytes (a wide one on a smaller copy: the same look, a fraction of the time).</summary>
    private static byte[] Blur(byte[] pixels, int width, int height, float sigma)
    {
        using var image = new MagickImage(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGB));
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
