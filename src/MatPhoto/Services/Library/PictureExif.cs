using System.Buffers.Binary;
using System.Globalization;
using ImageMagick;
using MatPhoto.Data;

namespace MatPhoto.Services.Library;

/// <summary>
/// The EXIF of a copy an editor made: the date, the camera and the place of the original, put into the file without encoding the picture again (an APP1 segment of a
/// JPEG, the <c>eXIf</c> chunk of a PNG). The pixels are as shown (orientation 1) and there is no embedded thumbnail; an EXIF the file has is replaced.
/// </summary>
public static class PictureExif
{
    private static readonly byte[] Header = [(byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0];
    private static readonly byte[] PngSignature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>What is read first of a file to see what it is (<see cref="ExtensionOf"/>).</summary>
    public const int SniffBytes = 12;

    /// <summary>What the first bytes of a file say it is: <c>.jpg</c>, <c>.png</c> or <c>.webp</c>; null for anything else (also a HEIC named .jpg).</summary>
    public static string? ExtensionOf(ReadOnlySpan<byte> start)
        => start.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? ".jpg"
        : start.StartsWith(PngSignature) ? ".png"
        : start.Length >= 12 && start[..4].SequenceEqual("RIFF"u8) && start[8..12].SequenceEqual("WEBP"u8) ? ".webp"
        : null;

    /// <summary>The EXIF block (TIFF, without the <c>Exif</c> header) with what the record of a photo knows of the shot.</summary>
    public static byte[] Of(Media photo)
    {
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Orientation, (ushort)1);

        // a photo without a date of its own keeps its place in the album by the date it is sorted by
        exif.SetValue(ExifTag.DateTimeOriginal, (photo.TakenDate ?? photo.SortDate).ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture));
        if (photo.CameraMake is { } make)
        {
            exif.SetValue(ExifTag.Make, make);
        }

        if (photo.CameraModel is { } model)
        {
            exif.SetValue(ExifTag.Model, model);
        }

        if (photo.LensModel is { } lens)
        {
            exif.SetValue(ExifTag.LensModel, lens);
        }

        if (photo.FNumber is > 0 and { } aperture)
        {
            exif.SetValue(ExifTag.FNumber, new Rational(aperture, true));
        }

        if (photo.ExposureTime is > 0 and { } exposure)
        {
            exif.SetValue(ExifTag.ExposureTime, new Rational(exposure, true));
        }

        if (photo.Iso is > 0 and <= ushort.MaxValue and { } iso)
        {
            exif.SetValue(ExifTag.ISOSpeedRatings, [(ushort)iso]);
        }

        if (photo.FocalLength is > 0 and { } focal)
        {
            exif.SetValue(ExifTag.FocalLength, new Rational(focal, true));
        }

        if (photo is { Latitude: { } latitude, Longitude: { } longitude })
        {
            exif.SetValue(ExifTag.GPSLatitudeRef, latitude < 0 ? "S" : "N");
            exif.SetValue(ExifTag.GPSLatitude, Degrees(latitude));
            exif.SetValue(ExifTag.GPSLongitudeRef, longitude < 0 ? "W" : "E");
            exif.SetValue(ExifTag.GPSLongitude, Degrees(longitude));
            if (photo.Altitude is { } altitude)
            {
                exif.SetValue(ExifTag.GPSAltitudeRef, (byte)(altitude < 0 ? 1 : 0));
                exif.SetValue(ExifTag.GPSAltitude, new Rational((uint)Math.Round(Math.Abs(altitude) * 10), 10));
            }
        }

        var bytes = exif.ToByteArray() ?? [];
        return bytes.AsSpan().StartsWith(Header) ? bytes[Header.Length..] : bytes;
    }

    /// <summary>Degrees, minutes and seconds (to a hundred-thousandth: a millimetre).</summary>
    private static Rational[] Degrees(double value)
    {
        const uint Parts = 100_000;
        var total = (long)Math.Round(Math.Abs(value) * 3600 * Parts);
        return [new Rational((uint)(total / (3600L * Parts))), new Rational((uint)(total / (60L * Parts) % 60)), new Rational((uint)(total % (60L * Parts)), Parts)];
    }

    /// <summary>
    /// Copies a JPEG or PNG (<paramref name="extension"/>) with this EXIF block in it; every other byte of the picture stays. <see cref="InvalidDataException"/> or
    /// <see cref="EndOfStreamException"/> for a file that is none.
    /// </summary>
    public static async Task CopyAsync(string source, string target, string extension, byte[] exif, CancellationToken ct)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await (extension == ".png" ? PngAsync(input, output, exif, ct) : JpegAsync(input, output, exif, ct));
    }

    private static async Task JpegAsync(Stream input, Stream output, byte[] exif, CancellationToken ct)
    {
        var start = new byte[2];
        await input.ReadExactlyAsync(start, ct);
        await output.WriteAsync(start, ct);
        for (var written = false; ;)
        {
            var head = new byte[4];
            await input.ReadExactlyAsync(head, ct);
            var application = head[0] == 0xFF && head[1] is >= 0xE0 and <= 0xEF;

            // after the JFIF segment, which is the first one when there is one
            if (!written && !(application && head[1] == 0xE0))
            {
                var length = new byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)(2 + Header.Length + exif.Length)));
                await output.WriteAsync((byte[])[0xFF, 0xE1, .. length, .. Header, .. exif], ct);
                written = true;
            }

            if (!application)
            {
                await output.WriteAsync(head, ct);
                await input.CopyToAsync(output, ct);
                return;
            }

            var size = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(2)) - 2;
            var segment = size >= 0 ? new byte[size] : throw new InvalidDataException();
            await input.ReadExactlyAsync(segment, ct);
            if (head[1] != 0xE1 || !segment.AsSpan().StartsWith(Header))
            {
                await output.WriteAsync(head, ct);
                await output.WriteAsync(segment, ct);
            }
        }
    }

    private static async Task PngAsync(Stream input, Stream output, byte[] exif, CancellationToken ct)
    {
        var start = new byte[PngSignature.Length];
        await input.ReadExactlyAsync(start, ct);
        await output.WriteAsync(start, ct);
        for (var written = false; ;)
        {
            var head = new byte[8];
            await input.ReadExactlyAsync(head, ct);
            var left = BinaryPrimitives.ReadUInt32BigEndian(head) + 4L; // with its checksum
            var type = head.AsMemory(4);
            if (!written && type.Span.SequenceEqual("IDAT"u8))
            {
                await output.WriteAsync(Chunk("eXIf"u8, exif), ct);
                written = true;
            }

            var keep = !type.Span.SequenceEqual("eXIf"u8);
            if (keep)
            {
                await output.WriteAsync(head, ct);
            }

            var buffer = new byte[81920];
            while (left > 0)
            {
                var part = buffer.AsMemory(0, (int)Math.Min(buffer.Length, left));
                await input.ReadExactlyAsync(part, ct);
                if (keep)
                {
                    await output.WriteAsync(part, ct);
                }

                left -= part.Length;
            }

            if (type.Span.SequenceEqual("IEND"u8))
            {
                return;
            }
        }
    }

    private static byte[] Chunk(ReadOnlySpan<byte> type, byte[] data)
    {
        var chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
        type.CopyTo(chunk.AsSpan(4));
        data.CopyTo(chunk.AsSpan(8));
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), Crc(chunk.AsSpan(4, 4 + data.Length)));
        return chunk;
    }

    /// <summary>The CRC-32 of a PNG chunk (its type and its data).</summary>
    private static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
        }

        return ~crc;
    }
}
