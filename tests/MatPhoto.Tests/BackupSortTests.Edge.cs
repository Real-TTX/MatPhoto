using ImageMagick;
using MatPhoto.Services.Library;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Tests;

/// <summary>A trip on the edge of two portions of the automatic sorting: the newer days come first, the days it began with a portion later.</summary>
public sealed partial class BackupSortTests
{
    private static readonly (double Latitude, double Longitude) Hamburg = (53.55, 9.99);
    private static readonly (double Latitude, double Longitude) Cuxhaven = (53.86, 8.69);

    private byte[] JpegAt(DateTime taken, (double Latitude, double Longitude) place)
    {
        using var image = new MagickImage(Jpeg(taken, dated: true));
        var exif = image.GetExifProfile()!;
        exif.SetValue(ExifTag.GPSLatitudeRef, "N");
        exif.SetValue(ExifTag.GPSLatitude, [new Rational(place.Latitude), new Rational(0, 1), new Rational(0, 1)]);
        exif.SetValue(ExifTag.GPSLongitudeRef, "E");
        exif.SetValue(ExifTag.GPSLongitude, [new Rational(place.Longitude), new Rational(0, 1), new Rational(0, 1)]);
        image.SetProfile(exif);
        return image.ToByteArray();
    }

    /// <summary>Home is Hamburg, the library has folders of the years; the phone was in Cuxhaven from the 29th of December to the 2nd of January, December is still coming in.</summary>
    private async Task NewYearAsync()
    {
        Directory.CreateDirectory(Path.Combine(Photos, "2025", "2025.10.01 Garten"));
        for (var day = 1; day <= 12; day++)
        {
            var taken = new DateTime(2025, 10, day, 12, 0, 0);
            await File.WriteAllBytesAsync(Path.Combine(Photos, "2025", "2025.10.01 Garten", $"G{day}.JPG"), JpegAt(taken, Hamburg));
        }

        await ScanAsync();
        for (var n = 0; n < 15; n++)
        {
            var taken = new DateTime(2025, 12, 29, 10, 0, 0).AddDays(n / 3).AddMinutes(n);
            await StoreAsync("t" + n, "photo", $"IMG_{n + 1:0000}.JPG", taken, JpegAt(taken, Cuxhaven));
        }

        await UploadedAsync(TimeSpan.FromHours(2));
        await UploadedAsync(TimeSpan.FromMinutes(5), "2025.12");
        Assert.Equal(6, (await PortionAsync(Now)).Count);
        Assert.Equal(6, In("2026/2026.01.01 Cuxhaven"));
    }

    private int In(string folder) => Files().Count(f => f.StartsWith(folder + "/", StringComparison.Ordinal));

    [DbFact]
    public async Task A_trip_that_began_in_the_older_portion_gets_the_day_it_began()
    {
        await NewYearAsync();
        var album = await DbAsync(db => db.Albums.Where(a => a.Path == "2026/2026.01.01 Cuxhaven").Select(a => a.Id).SingleAsync());
        Assert.Equal(9, (await PortionAsync(Now.AddMinutes(40))).Count);
        Assert.Equal((15, 0), (In("2025/2025.12.29 Cuxhaven"), In("2026")));

        // it is the same album: a share of it, its cover and what is written about it stay
        Assert.Equal((album, 15), await DbAsync(db => db.Albums.Where(a => a.Path == "2025/2025.12.29 Cuxhaven").Select(a => new ValueTuple<long, int>(a.Id, a.MediaCount)).SingleAsync()));
    }

    [DbFact]
    public async Task An_album_a_person_named_keeps_its_name_when_the_beginning_of_the_trip_comes()
    {
        await NewYearAsync();
        Assert.True((await DbAsync(db => AlbumService.RenameAtAsync(db, Connections, _anna.Id, _storage.Id, "2026/2026.01.01 Cuxhaven", "2026/2026.01.01 Silvester am Meer"))).Ok);
        Assert.Equal(9, (await PortionAsync(Now.AddMinutes(40))).Count);
        Assert.Equal(15, In("2026/2026.01.01 Silvester am Meer"));
    }
}
