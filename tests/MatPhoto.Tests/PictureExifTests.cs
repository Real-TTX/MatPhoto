using ImageMagick;
using MatPhoto.Data;
using MatPhoto.Services.Library;

namespace MatPhoto.Tests;

/// <summary>The EXIF a copy of an editor gets: read back by MatPhoto's own reader, with every byte of the picture as it was.</summary>
public sealed class PictureExifTests : IDisposable
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "matphoto-tests", "exif-" + Guid.NewGuid().ToString("N")[..12])).FullName;

    private static Media Photo => new()
    {
        TakenDate = new DateTime(2024, 7, 14, 10, 12, 5),
        SortDate = new DateTime(2024, 7, 14, 10, 12, 5),
        CameraMake = "Canon",
        CameraModel = "Canon EOS R6",
        LensModel = "RF 24-105mm F4 L",
        FNumber = 5.6,
        ExposureTime = 1 / 250.0,
        Iso = 400,
        FocalLength = 35,
        Latitude = -33.856784,
        Longitude = 151.215297,
        Altitude = -3.4,
    };

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData(".jpg", false)]
    [InlineData(".jpg", true)]
    [InlineData(".png", false)]
    [InlineData(".png", true)]
    public async Task The_copy_says_when_where_and_with_what_the_photo_was_taken(string extension, bool withExif)
    {
        var made = await MadeAsync(extension, withExif);
        var copy = Path.Combine(_folder, "copy" + extension);
        await PictureExif.CopyAsync(made, copy, extension, PictureExif.Of(Photo), CancellationToken.None);

        await using (var stream = File.OpenRead(copy))
        {
            var meta = MetadataReader.Read(stream, MediaFormats.Of(copy)!);
            Assert.Equal((Photo.TakenDate, DateSource.Exif), (meta.TakenDate, meta.DateSource));
            Assert.Equal(("Canon", "Canon EOS R6", "RF 24-105mm F4 L"), (meta.CameraMake, meta.CameraModel, meta.LensModel));
            Assert.Equal((5.6, 400, 35.0, 1), (meta.FNumber!.Value, meta.Iso!.Value, meta.FocalLength!.Value, meta.Orientation));
            Assert.Equal(1 / 250.0, meta.ExposureTime!.Value, 9);
            Assert.Equal(-33.856784, meta.Latitude!.Value, 6);
            Assert.Equal(151.215297, meta.Longitude!.Value, 6);
            Assert.Equal(-3.4, meta.Altitude!.Value, 3);
        }

        // the same pixels, one EXIF, no thumbnail of the picture before
        using var before = new MagickImage(made);
        using var after = new MagickImage(copy);
        Assert.Equal(0, before.Compare(after, ErrorMetric.Absolute));
        Assert.Equal((before.Width, before.Height), (after.Width, after.Height));
        Assert.Null(after.GetExifProfile()!.CreateThumbnail());
        Assert.Null(after.GetExifProfile()!.GetValue(ExifTag.Software));
        Assert.Equal(1, Count(await File.ReadAllBytesAsync(copy), extension == ".png" ? "eXIf"u8.ToArray() : "Exif\0\0"u8.ToArray()));
    }

    [Fact]
    public async Task A_picture_without_an_end_is_refused_and_a_date_alone_is_enough()
    {
        var png = await MadeAsync(".png", false);
        var cut = Path.Combine(_folder, "cut.png");
        var bytes = await File.ReadAllBytesAsync(png);
        await File.WriteAllBytesAsync(cut, bytes[..(bytes.Length / 2)]);
        var exif = PictureExif.Of(new Media { SortDate = new DateTime(2001, 2, 3, 4, 5, 6) });
        await Assert.ThrowsAsync<EndOfStreamException>(() => PictureExif.CopyAsync(cut, Path.Combine(_folder, "never.png"), ".png", exif, CancellationToken.None));

        var copy = Path.Combine(_folder, "date.png");
        await PictureExif.CopyAsync(png, copy, ".png", exif, CancellationToken.None);
        await using var stream = File.OpenRead(copy);
        var meta = MetadataReader.Read(stream, MediaFormats.Of(copy)!);
        Assert.Equal((new DateTime(2001, 2, 3, 4, 5, 6), (string?)null, (double?)null), (meta.TakenDate!.Value, meta.CameraMake, meta.Latitude));
    }

    [Fact]
    public void The_bytes_say_what_a_file_is()
    {
        Assert.Equal(".jpg", PictureExif.ExtensionOf([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Equal(".png", PictureExif.ExtensionOf([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0]));
        Assert.Equal(".webp", PictureExif.ExtensionOf("RIFF\x01\x02\x03\x04WEBP"u8));
        Assert.Null(PictureExif.ExtensionOf("RIFF\x01\x02\x03\x04WAVE"u8));
        Assert.Null(PictureExif.ExtensionOf("\0\0\0 ftypheic"u8));
        Assert.Null(PictureExif.ExtensionOf([]));
    }

    private async Task<string> MadeAsync(string extension, bool withExif)
    {
        using var image = new MagickImage("plasma:#ff8040-#2040a0", 320, 240);
        if (withExif)
        {
            // what an editor may leave in its file: another date, turned, a word about itself
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.DateTimeOriginal, "1999:01:01 00:00:00");
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            exif.SetValue(ExifTag.Software, "Some editor");
            image.SetProfile(exif);
        }

        var file = Path.Combine(_folder, "made" + extension);
        await image.WriteAsync(file);
        return file;
    }

    private static int Count(byte[] data, byte[] what)
    {
        var count = 0;
        for (var at = data.AsSpan().IndexOf(what); at >= 0;)
        {
            count++;
            var next = data.AsSpan(at + what.Length).IndexOf(what);
            at = next < 0 ? -1 : at + what.Length + next;
        }

        return count;
    }
}
