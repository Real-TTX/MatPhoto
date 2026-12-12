using ImageMagick;
using ImageMagick.Drawing;

// The sample photos of the local stack: three events in album folders (a wedding in Hamburg, Lake Garda, a Christmas without GPS), an inbox for the import (a day
// in Munich, a day at the zoo in Berlin, screenshots, a photo that is in an album already), a resized copy (a similar photo) and a panorama. Every photo has the
// date, the camera and (most) the position in its EXIF, like a phone writes them.
//   dotnet run --project tools/SampleData [-- <folder> [--stock <folder of stock photos>]]        (default: ./sample-data)
// With --stock the pictures are real photos of picsum.photos (Unsplash License: free to use, https://unsplash.com/license), read from picsum-<id>.jpg in that
// folder and downloaded into it when missing; the README's screenshots are made with them. Without it every picture is drawn (no network).
var positional = new List<string>();
string? stock = null;
for (var a = 0; a < args.Length; a++)
{
    if (args[a] == "--stock" && a + 1 < args.Length)
    {
        stock = Path.GetFullPath(args[++a]);
    }
    else
    {
        positional.Add(args[a]);
    }
}

var root = Path.GetFullPath(positional.Count > 0 ? positional[0] : "sample-data");
Directory.CreateDirectory(root);
var random = new Random(42);
var made = 0;
using var http = new HttpClient();

// a stock photo by its id of picsum.photos, cut to the size asked for
MagickImage Stock(int id, int width, int height)
{
    Directory.CreateDirectory(stock!);
    var file = Path.Combine(stock!, $"picsum-{id}.jpg");
    if (!File.Exists(file))
    {
        var (w, h) = width >= height ? (Math.Max(1600, width), Math.Max(1067, height)) : (1067, 1600);
        File.WriteAllBytes(file, http.GetByteArrayAsync($"https://picsum.photos/id/{id}/{w}/{h}.jpg").GetAwaiter().GetResult());
    }

    var image = new MagickImage(file);
    image.Resize(new MagickGeometry((uint)width, (uint)height) { FillArea = true });
    image.Crop((uint)width, (uint)height, Gravity.Center);
    image.ResetPage();
    image.Strip();
    return image;
}

void Photo(string folder, string name, DateTime taken, (double Lat, double Lon)? where, int picture, string make = "Apple", string model = "iPhone 15 Pro",
    int width = 1600, int height = 1200, string? lens = null)
{
    var dir = Path.Combine(root, folder);
    Directory.CreateDirectory(dir);
    using var image = stock is not null ? Stock(picture, width, height) : new MagickImage($"plasma:{Colour()}-{Colour()}", (uint)width, (uint)height);
    if (stock is null)
    {
        image.Draw(new Drawables()
            .FontPointSize(Math.Max(28, height / 14))
            .FillColor(MagickColors.White)
            .StrokeColor(new MagickColor(0, 0, 0, 120))
            .StrokeWidth(2)
            .Gravity(Gravity.South)
            .Text(0, height / 12.0, $"{folder.Split('/').Last()} · {taken:yyyy-MM-dd HH:mm}"));
    }

    var exif = new ExifProfile();
    exif.SetValue(ExifTag.Make, make);
    exif.SetValue(ExifTag.Model, model);
    exif.SetValue(ExifTag.DateTimeOriginal, taken.ToString("yyyy:MM:dd HH:mm:ss"));
    exif.SetValue(ExifTag.DateTimeDigitized, taken.ToString("yyyy:MM:dd HH:mm:ss"));
    exif.SetValue(ExifTag.FNumber, new Rational(18, 10));
    exif.SetValue(ExifTag.ExposureTime, new Rational(1, (uint)random.Next(60, 1000)));
    exif.SetValue(ExifTag.ISOSpeedRatings, [(ushort)random.Next(50, 800)]);
    exif.SetValue(ExifTag.FocalLength, new Rational(686, 100));
    if (lens is not null)
    {
        exif.SetValue(ExifTag.LensModel, lens);
    }

    if (where is { } p)
    {
        exif.SetValue(ExifTag.GPSLatitudeRef, p.Lat >= 0 ? "N" : "S");
        exif.SetValue(ExifTag.GPSLatitude, Dms(Math.Abs(p.Lat)));
        exif.SetValue(ExifTag.GPSLongitudeRef, p.Lon >= 0 ? "E" : "W");
        exif.SetValue(ExifTag.GPSLongitude, Dms(Math.Abs(p.Lon)));
    }

    image.SetProfile(exif);
    image.Quality = 82;
    image.Write(Path.Combine(dir, name));
    made++;
}

// a screenshot of a phone: with stock photos the picture of a recipe app, else a drawn page
void Screenshot(string folder, string name, DateTime when, int picture, string title)
{
    var dir = Path.Combine(root, folder);
    Directory.CreateDirectory(dir);
    using var image = new MagickImage(new MagickColor("#f4f2ef"), 590, 1278);
    if (stock is not null)
    {
        using var photo = Stock(picture, 590, 760);
        image.Composite(photo, 0, 120, CompositeOperator.Over);
        image.Draw(new Drawables()
            .FillColor(MagickColors.White).Rectangle(0, 0, 590, 120)
            .FillColor(new MagickColor("#222")).FontPointSize(26).Text(30, 44, when.ToString("HH:mm"))
            .FillColor(new MagickColor("#222")).FontPointSize(38).Text(30, 100, title)
            .FillColor(new MagickColor("#222")).FontPointSize(34).Text(30, 950, title)
            .FillColor(new MagickColor("#777")).FontPointSize(24).Text(30, 1000, "25 Min. · 4 Portionen · einfach")
            .FillColor(new MagickColor("#b81f8a")).Rectangle(30, 1060, 560, 1140)
            .FillColor(MagickColors.White).FontPointSize(28).Text(180, 1112, "Zum Rezept"));
    }
    else
    {
        image.Draw(new Drawables()
            .FillColor(new MagickColor("#b81f8a")).Rectangle(0, 0, 590, 120)
            .FillColor(MagickColors.White).FontPointSize(40).Text(30, 80, "Screenshot")
            .FillColor(new MagickColor("#555")).FontPointSize(28).Text(30, 220, when.ToString("dd.MM.yyyy HH:mm")));
    }

    image.Write(Path.Combine(dir, name), MagickFormat.Png);
    made++;
}

Rational[] Dms(double value)
{
    var degrees = Math.Floor(value);
    var minutes = Math.Floor((value - degrees) * 60);
    var seconds = (value - degrees - minutes / 60) * 3600;
    return [new Rational((uint)degrees, 1), new Rational((uint)minutes, 1), new Rational((uint)Math.Round(seconds * 100), 100)];
}

string Colour() => $"#{random.Next(0x202020, 0xEFEFEF):x6}";

// the pictures of picsum.photos (portraits are taken upright)
int[] weddingPictures = [838, 399, 129, 1027, 823, 64, 1005, 839];
int[] uprightPictures = [1027, 1005, 670];
int[] gardaPictures = [1011, 434, 429, 450, 575, 431, 916, 1051, 1080, 873];
int[] christmasPictures = [1025, 755, 1062, 691, 659];
int[] munichPictures = [437, 670, 690, 288, 405, 419];
int[] berlinPictures = [1074, 593, 1084, 433, 1024, 582];
(int Width, int Height) SizeOf(int picture) => stock is not null && uprightPictures.Contains(picture) ? (1200, 1600) : (1600, 1200);

// an album: a wedding in Hamburg (the fourth photo a selfie)
var hamburg = (53.5511, 9.9937);
var wedding = new DateTime(2024, 5, 18, 13, 30, 0);
for (var i = 0; i < weddingPictures.Length; i++)
{
    var (w, h) = SizeOf(weddingPictures[i]);
    Photo("2024.05.18 Hochzeit Julius", $"IMG_{4100 + i}.JPG", wedding.AddMinutes(i * 17), hamburg, weddingPictures[i], width: w, height: h,
        lens: i == 3 ? "iPhone 15 Pro front camera 2.69mm f/1.9" : null);
}

// an album below a year folder: Lake Garda, with a panorama and a resized copy of a photo (similar)
var garda = (45.6389, 10.7181);
var holiday = new DateTime(2025, 7, 14, 10, 0, 0);
for (var i = 0; i < gardaPictures.Length; i++)
{
    Photo("2025/2025.07.14 Gardasee", $"PXL_20250714_{100000 + i * 731:D6}.jpg", holiday.AddHours(i * 5), (garda.Item1 + i * 0.002, garda.Item2), gardaPictures[i],
        "Google", "Pixel 8");
}

Photo("2025/2025.07.14 Gardasee", "PANO_20250715_180000.jpg", holiday.AddDays(1).AddHours(8), garda, 1018, "Google", "Pixel 8", 3600, 1000);
using (var source = new MagickImage(Path.Combine(root, "2025/2025.07.14 Gardasee", "PXL_20250714_100000.jpg")))
{
    source.Resize(800, 600);
    source.Quality = 60;
    source.Write(Path.Combine(root, "2025/2025.07.14 Gardasee", "PXL_20250714_100000 (klein).jpg"));
    made++;
}

// an album without positions: Christmas
var christmas = new DateTime(2025, 12, 24, 17, 0, 0);
for (var i = 0; i < christmasPictures.Length; i++)
{
    Photo("2025.12.24 Weihnachten", $"DSC0{1200 + i}.JPG", christmas.AddMinutes(i * 25), null, christmasPictures[i], "SONY", "ILCE-7M3");
}

// the inbox: a day in Munich and one at the zoo in Berlin, screenshots, and a photo that is in an album already
var munich = (48.1374, 11.5755);
var berlin = (52.5079, 13.3377);
for (var i = 0; i < munichPictures.Length; i++)
{
    var (w, h) = SizeOf(munichPictures[i]);
    Photo("Inbox", $"IMG_20260503_{120000 + i * 1500:D6}.jpg", new DateTime(2026, 5, 3, 12, 0, 0).AddMinutes(i * 15), munich, munichPictures[i], "samsung", "Galaxy S24",
        w, h);
}

for (var i = 0; i < berlinPictures.Length; i++)
{
    Photo("Inbox", $"IMG_20260621_{140000 + i * 1000:D6}.jpg", new DateTime(2026, 6, 21, 14, 0, 0).AddMinutes(i * 10), berlin, berlinPictures[i], "samsung", "Galaxy S24");
}

Screenshot("Inbox", "Screenshot_20260504-091500.png", new DateTime(2026, 5, 4, 9, 15, 0), 292, "Gemüsepfanne");
Screenshot("Inbox", "Screenshot_20260622-221000.png", new DateTime(2026, 6, 22, 22, 10, 0), 835, "Mandelkekse");
File.Copy(Path.Combine(root, "2024.05.18 Hochzeit Julius", "IMG_4100.JPG"), Path.Combine(root, "Inbox", "IMG_4100 Kopie.JPG"), overwrite: true);
made++;

Console.WriteLine($"{made} sample files in {root}");
