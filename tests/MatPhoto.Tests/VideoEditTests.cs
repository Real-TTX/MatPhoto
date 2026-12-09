using System.Text.Json;
using System.Xml.Linq;
using MatPhoto.Data;
using MatPhoto.Services.Library;

namespace MatPhoto.Tests;

/// <summary>
/// What is set on a video (ThixPhoto's FORMAT.md "Videos"): the strict reader of the times (the table ThixPhoto tests the same way), the writer, both forms and
/// every description, a change of marks leaving the four properties as they are – byte for byte –, the range and the cover picture of the reading rules (the
/// same inputs as ThixPhoto's <c>VideoEdit</c>), the key of the tile, the merge of a change (left out keeps, null clears the end and the poster, the refusals),
/// the Adobe sidecar of a Live Photo and the arguments of the poster, the render and the strip.
/// </summary>
public sealed class VideoEditTests
{
    /// <summary>The shared table of the number reader (amendment 3): the text, the milliseconds or absent.</summary>
    public static TheoryData<string?, int?> Numbers => new()
    {
        { "1", 1000 },
        { "1.5", 1500 },
        { "0.033", 33 },
        { " 2.25 ", 2250 },
        { "45", 45000 },
        { "1.0005", 1001 },
        { "1.0004", 1000 },
        { "0.0004", 0 },
        { "0", 0 },
        { "007.5", 7500 },
        { "86400", 86_400_000 },
        { "86400.001", null },
        { "99999999999999999999", null },
        { "79228162514264337593543950335", null },
        { "99999.999999999", null },
        { "00001.5", 1500 },
        { "000001", null },
        { "123456", null },
        { "1.000000001", 1000 },
        { "1.0000000001", null },
        { "0.0005", 1 },
        { "00000.000000000", 0 },
        { "1" + new string('0', 100), null },
        { "1." + new string('5', 10_000), null },
        { "+1", null },
        { "-1", null },
        { "-0", null },
        { "1e3", null },
        { "1E3", null },
        { "NaN", null },
        { "Infinity", null },
        { "1,5", null },
        { "", null },
        { "   ", null },
        { null, null },
        { ".", null },
        { ".5", null },
        { "1.", null },
        { "1.2.3", null },
        { "0x10", null },
        { "١", null },
        { "1 2", null },
    };

    [Theory]
    [MemberData(nameof(Numbers))]
    public void A_time_of_a_sidecar_is_read_strictly(string? text, int? ms) => Assert.Equal(ms, XmpSidecar.ParseSeconds(text));

    [Theory]
    [InlineData(1200, "1.2")]
    [InlineData(45000, "45")]
    [InlineData(33, "0.033")]
    [InlineData(0, "0")]
    [InlineData(2500, "2.5")]
    [InlineData(86_400_000, "86400")]
    public void A_time_is_written_with_at_most_three_decimals_and_no_trailing_zeros(int ms, string text) => Assert.Equal(text, XmpSidecar.FormatSeconds(ms));

    private static readonly XNamespace Thix = XmpSidecar.Thix;

    [Fact]
    public void The_four_properties_go_round_and_are_read_in_both_forms_from_any_description()
    {
        var edit = new VideoEdit { TrimStartMs = 1000, TrimEndMs = 4000, PosterTimeMs = 2500, Mute = true };
        var text = XmpSidecar.Write(null, PhotoMarks.Empty, DevelopSettings.Default with { Rotation = 1 }, null, edit);
        Assert.Contains("thixphoto:TrimStart=\"1\"", text);
        Assert.Contains("thixphoto:TrimEnd=\"4\"", text);
        Assert.Contains("thixphoto:PosterTime=\"2.5\"", text);
        Assert.Contains("thixphoto:Mute=\"True\"", text);
        var read = XmpSidecar.Read(text)!;
        Assert.Equal(edit, read.Video);
        Assert.Equal(1, read.Develop.Rotation);

        // element form, in a second description (as other programs write it); a value the strict reader refuses is absent
        const string elements = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
              <rdf:Description rdf:about="" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmp:Rating="3"/>
              <rdf:Description rdf:about="" xmlns:thixphoto="https://thixphoto.de/ns/1.0/">
                <thixphoto:TrimStart>0.5</thixphoto:TrimStart><thixphoto:TrimEnd>-3</thixphoto:TrimEnd><thixphoto:PosterTime>1.25</thixphoto:PosterTime>
                <thixphoto:Mute>true</thixphoto:Mute>
              </rdf:Description></rdf:RDF></x:xmpmeta>
            """;
        Assert.Equal(new VideoEdit { TrimStartMs = 500, TrimEndMs = null, PosterTimeMs = 1250, Mute = true }, XmpSidecar.Read(elements)!.Video);

        // a video edit replaces them in every form and every description
        var rewritten = XmpSidecar.UpdateVideo(XmpSidecar.Parse(elements), new VideoEdit { TrimStartMs = 2000 });
        var all = rewritten.Descendants(XmpSidecar.Rdf + "Description").ToList();
        Assert.DoesNotContain(all.SelectMany(d => d.Elements()), e => e.Name.Namespace == Thix);
        Assert.Equal("2", all[0].Attribute(Thix + "TrimStart")?.Value);
        Assert.All(new[] { "TrimEnd", "PosterTime", "Mute" }, name => Assert.Null(all[0].Attribute(Thix + name)));
        Assert.Equal(VideoEdit.Empty, XmpSidecar.Read(XmpSidecar.Write(text, PhotoMarks.Empty, DevelopSettings.Default, null, VideoEdit.Empty))!.Video);
    }

    [Fact]
    public void A_change_of_marks_or_of_the_development_leaves_the_video_properties_as_they_are()
    {
        // written by another program in its own way: 1.50, an element form – a star keeps every byte of them
        const string text = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
              <rdf:Description rdf:about="" xmlns:thixphoto="https://thixphoto.de/ns/1.0/" thixphoto:TrimStart="1.50" thixphoto:Rotation="1"><thixphoto:PosterTime>02.000</thixphoto:PosterTime></rdf:Description>
            </rdf:RDF></x:xmpmeta>
            """;
        var starred = XmpSidecar.Write(text, PhotoMarks.Empty with { Rating = 4, Keywords = ["Urlaub"] }, DevelopSettings.Default with { Rotation = 1 });
        Assert.Contains("thixphoto:TrimStart=\"1.50\"", starred);
        Assert.Contains("<thixphoto:PosterTime>02.000</thixphoto:PosterTime>", starred);
        Assert.Equal(new VideoEdit { TrimStartMs = 1500, PosterTimeMs = 2000 }, XmpSidecar.Read(starred)!.Video);
        Assert.Equal(4, XmpSidecar.Read(starred)!.Marks.Rating);
    }

    [Fact]
    public void A_photo_ignores_the_video_properties_and_keeps_them()
    {
        var text = XmpSidecar.Write(null, PhotoMarks.Empty, DevelopSettings.Default, null, new VideoEdit { TrimStartMs = 1000, Mute = true });
        var media = new Media { Type = MediaType.Photo, ContentHash = new string('a', 64), DurationMs = null };
        MarkService.ApplySidecar(media, new Services.Storages.StorageEntry("x.jpg.xmp", "x.jpg.xmp", false, text.Length, DateTime.UtcNow), XmpSidecar.Read(text));
        Assert.Null(media.VideoEdit);
        Assert.Null(media.DevelopHash);
        var video = new Media { Type = MediaType.Video, ContentHash = new string('a', 64), DurationMs = 6000 };
        MarkService.ApplySidecar(video, new Services.Storages.StorageEntry("x.mov.xmp", "x.mov.xmp", false, text.Length, DateTime.UtcNow), XmpSidecar.Read(text));
        Assert.Equal(new VideoEdit { TrimStartMs = 1000, Mute = true }, VideoEdit.FromJson(video.VideoEdit));
        Assert.True(XmpSidecar.ReaderVersion >= 4, "the reader learnt the video properties: every sidecar is read again once");
    }

    /// <summary>The reading rules, the same inputs as ThixPhoto's tests of <c>VideoEdit.Range</c> and <c>PosterMs</c>: duration, start, end, poster → range and poster.</summary>
    public static TheoryData<int, int, int?, int?, int, int, int> Rules => new()
    {
        { 6000, 0, null, null, 0, 6000, 1000 },
        { 1500, 0, null, null, 0, 1500, 0 },
        { 2000, 0, null, null, 0, 2000, 0 },
        { 2001, 0, null, null, 0, 2001, 1000 },
        { 6000, 1000, 4000, 2500, 1000, 4000, 2500 },
        { 6000, 1000, 4000, 500, 1000, 4000, 2000 },
        { 6000, 1000, 4000, 4000, 1000, 4000, 2000 },
        { 6000, 1000, 2500, null, 1000, 2500, 1000 },
        { 6000, 1000, 9000, null, 1000, 6000, 2000 },
        { 6000, 1000, 1099, 1050, 0, 6000, 1050 },
        { 6000, 1000, 1100, 1050, 1000, 1100, 1050 },
        { 6000, 5950, null, null, 0, 6000, 1000 },
        { 6000, 7000, null, 3000, 0, 6000, 3000 },
        { 0, 1000, 4000, null, 1000, 4000, 2000 },
        { 0, 0, null, null, 0, int.MaxValue, 1000 },
    };

    [Theory]
    [MemberData(nameof(Rules))]
    public void The_range_and_the_cover_picture_follow_the_reading_rules(int duration, int start, int? end, int? poster, int rangeStart, int rangeEnd, int posterMs)
    {
        var edit = new VideoEdit { TrimStartMs = start, TrimEndMs = end, PosterTimeMs = poster };
        Assert.Equal((rangeStart, rangeEnd), edit.Range(duration));
        Assert.Equal(posterMs, edit.PosterMs(duration));
    }

    [Fact]
    public void An_end_counts_as_a_trim_of_a_video_whose_length_is_not_known()
    {
        Assert.True(new VideoEdit { TrimEndMs = 3000 }.Trims(0));
        Assert.True(new VideoEdit { TrimStartMs = 500 }.Trims(0));
        Assert.False(new VideoEdit { Mute = true }.Trims(0));
        Assert.False(new VideoEdit { TrimEndMs = 6000 }.Trims(6000));
        Assert.True(new VideoEdit { TrimEndMs = 5000 }.Trims(6000));
    }

    [Fact]
    public void A_sidecar_with_a_time_too_long_for_any_number_is_read_without_it()
    {
        var text = XmpSidecar.Write(null, PhotoMarks.Empty with { Rating = 4 }, DevelopSettings.Default, null, new VideoEdit { TrimStartMs = 1000 })
            .Replace("thixphoto:TrimStart=\"1\"", "thixphoto:TrimStart=\"79228162514264337593543950335\" thixphoto:TrimEnd=\"99999.9999999995\"", StringComparison.Ordinal);
        var read = XmpSidecar.Read(text)!;
        Assert.Equal((4, VideoEdit.Empty), (read.Marks.Rating, read.Video));
    }

    [Fact]
    public async Task A_file_of_the_cache_held_a_moment_is_put_in_its_place_all_the_same()
    {
        var folder = Directory.CreateTempSubdirectory("matphoto-move-").FullName;
        try
        {
            var target = Path.Combine(folder, "a.jpg");
            var source = Path.Combine(folder, "a.jpg.part");
            await File.WriteAllTextAsync(target, "old");
            await File.WriteAllTextAsync(source, "new");
            var held = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            _ = Task.Delay(300).ContinueWith(_ => held.Dispose(), TaskScheduler.Default);
            await ThumbnailCache.MoveIntoAsync(source, target);
            Assert.Equal("new", await File.ReadAllTextAsync(target));
            Assert.False(File.Exists(source));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void The_key_of_the_tile_follows_the_turn_the_mirror_and_the_cover_picture_never_the_sound()
    {
        var hash = new string('c', 64);
        Assert.Null(VideoEdit.KeyOf(hash, 0, false, VideoEdit.Empty, 6000));
        Assert.Null(VideoEdit.KeyOf(hash, 0, false, new VideoEdit { Mute = true }, 6000));
        Assert.Null(VideoEdit.KeyOf(hash, 0, false, new VideoEdit { TrimEndMs = 5000 }, 6000));
        Assert.Null(VideoEdit.KeyOf(hash, 4, false, new VideoEdit { PosterTimeMs = 1000 }, 6000));
        var turned = VideoEdit.KeyOf(hash, 1, false, VideoEdit.Empty, 6000);
        Assert.True(ThumbnailCache.IsHash(turned));
        Assert.Equal(turned, VideoEdit.KeyOf(hash, 1, false, new VideoEdit { Mute = true }, 6000));
        Assert.NotEqual(turned, VideoEdit.KeyOf(hash, 1, true, VideoEdit.Empty, 6000));
        Assert.NotEqual(turned, VideoEdit.KeyOf(hash, 2, false, VideoEdit.Empty, 6000));
        Assert.NotNull(VideoEdit.KeyOf(hash, 0, false, new VideoEdit { PosterTimeMs = 2500 }, 6000));
        Assert.NotNull(VideoEdit.KeyOf(hash, 0, false, new VideoEdit { TrimStartMs = 2000 }, 6000));
        Assert.Contains("video-1", DevelopSettings.KeyRevision);

        // through the one place every writer asks
        var media = new Media { Type = MediaType.Video, ContentHash = hash, DurationMs = 6000, Develop = (DevelopSettings.Default with { Rotation = 1 }).ToJson() };
        Assert.Equal(turned, MarkService.KeyOf(media));
    }

    private static VideoChange Merge(string json, VideoChange? current = null)
        => VideoChanges.Merge(current ?? new VideoChange(new VideoEdit { TrimStartMs = 1000, TrimEndMs = 4000, PosterTimeMs = 2500 }, 1, false),
            JsonDocument.Parse(json).RootElement);

    [Fact]
    public void A_change_keeps_what_it_leaves_out_and_null_clears_only_the_end_and_the_poster()
    {
        Assert.Equal(new VideoChange(new VideoEdit { TrimStartMs = 1000, TrimEndMs = 4000, PosterTimeMs = 2500, Mute = true }, 1, false), Merge("""{ "mute": true }"""));
        Assert.Equal(new VideoChange(new VideoEdit { TrimStartMs = 1000 }, 3, true),
            Merge("""{ "trimEndMs": null, "posterTimeMs": null, "rotation": 3, "flipHorizontal": true, "unknownOfANewerClient": 7 }"""));
        Assert.Equal(new VideoChange(new VideoEdit { TrimStartMs = 1000, TrimEndMs = 1100, PosterTimeMs = 2500 }, 1, false), Merge("""{ "trimEndMs": 1100 }"""));
    }

    [Theory]
    [InlineData("""{ "trimStartMs": null }""", "trimStartMs")]
    [InlineData("""{ "mute": null }""", "mute")]
    [InlineData("""{ "rotation": null }""", "rotation")]
    [InlineData("""{ "flipHorizontal": null }""", "flipHorizontal")]
    [InlineData("""{ "trimEndMs": 1099 }""", "trimEndMs")]
    [InlineData("""{ "trimStartMs": 3950 }""", "trimEndMs")]
    [InlineData("""{ "trimStartMs": -1 }""", "trimStartMs")]
    [InlineData("""{ "posterTimeMs": -5 }""", "posterTimeMs")]
    [InlineData("""{ "posterTimeMs": 86400001 }""", "posterTimeMs")]
    [InlineData("""{ "trimStartMs": 1.5 }""", "trimStartMs")]
    [InlineData("""{ "trimStartMs": "1000" }""", "trimStartMs")]
    [InlineData("""{ "rotation": 4 }""", "rotation")]
    [InlineData("""{ "mute": 1 }""", "mute")]
    [InlineData("""{ "mute": true, "mute": false }""", "mute")]
    [InlineData("""[1, 2]""", "video")]
    public void A_wrong_change_is_refused_with_its_field(string json, string field)
        => Assert.Equal(field, Assert.Throws<VideoChangeException>(() => Merge(json)).Field);

    [Fact]
    public void Adobes_sidecar_of_a_Live_Photo_belongs_to_the_photo()
    {
        Assert.True(XmpSidecar.PhotoBeside("Urlaub/IMG_0001.MOV", ["IMG_0001.HEIC", "IMG_0001.MOV", "IMG_0001.xmp"]));
        Assert.True(XmpSidecar.PhotoBeside("IMG_0001.mov", ["img_0001.jpg"]));
        Assert.False(XmpSidecar.PhotoBeside("Urlaub/IMG_0001.MOV", ["IMG_0001.MOV", "IMG_0001.xmp", "IMG_0002.HEIC"]));
        Assert.False(XmpSidecar.PhotoBeside("Urlaub/IMG_0001.HEIC", ["IMG_0001.HEIC", "IMG_0001.MOV"]));
        Assert.False(XmpSidecar.PhotoBeside("Urlaub/CLIP.3GP", ["CLIP.3GP", "CLIP.MP4"]));
    }

    [Fact]
    public void The_render_key_changes_with_every_value_of_the_file_and_the_sound()
    {
        Media Video(string? edit, int rotation = 0) => new()
        {
            Type = MediaType.Video, ContentHash = new string('d', 64), Size = 1000, FileModified = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), DurationMs = 6000,
            VideoEdit = edit, Develop = (DevelopSettings.Default with { Rotation = rotation }).ToJson(),
        };
        var plain = VideoPlayback.RenderKeyOf(Video(null));
        Assert.True(ThumbnailCache.IsHash(plain));
        Assert.NotEqual(plain, VideoPlayback.RenderKeyOf(Video(new VideoEdit { Mute = true }.ToJson())));
        Assert.NotEqual(plain, VideoPlayback.RenderKeyOf(Video(new VideoEdit { TrimStartMs = 1000 }.ToJson())));
        Assert.NotEqual(plain, VideoPlayback.RenderKeyOf(Video(null, 1)));
        Assert.Equal(plain, VideoPlayback.RenderKeyOf(Video(new VideoEdit { PosterTimeMs = 3000 }.ToJson())));
        Assert.Equal(plain, VideoPlayback.RenderKeyOf(Video(new VideoEdit { TrimEndMs = 9000 }.ToJson())));
    }

    [Fact]
    public void The_arguments_of_the_cover_the_render_and_the_strip()
    {
        var info = new VideoInfo(192, 144, 6000, "h263", null, null, null, null, null)
        {
            Format = "mov,mp4,m4a,3gp,3g2,mj2", CodedWidth = 176, CodedHeight = 144, SarNum = 12, SarDen = 11, AudioCodec = "amr_nb", AudioChannels = 1,
        };
        Assert.Equal("scale=w='trunc(iw*sar/2)*2':h=ih,setsar=1,transpose=clock,hflip", VideoPosters.Filter(info, 1, true));
        Assert.Null(VideoPosters.Filter(info with { SarNum = 1, SarDen = 1 }, 0, false));
        Assert.Equal("hflip,vflip", VideoPosters.Filter(info with { SarNum = 1, SarDen = 1 }, 2, false));
        Assert.Equal("transpose=cclock", VideoPosters.Filter(info with { SarNum = 1, SarDen = 1 }, 3, false));
        Assert.Contains("-ss 1.249 -protocol_whitelist file", string.Join(' ', VideoPosters.Arguments("in", "out.jpg", 1250, null)));
        Assert.Contains("-ss 0 -protocol_whitelist", string.Join(' ', VideoPosters.Arguments("in", "out.jpg", 0, null)));

        // the render: from a millisecond before the start, as long as the range, turned, without sound when muted
        var render = string.Join(' ', VideoPlayback.RenderArguments(info, 500, 1500, mute: true, rotation: 1, flip: false, "in", "out", 0, "libx264"));
        Assert.Contains("-ss 0.499 -protocol_whitelist file", render);
        Assert.Contains("-t 1 -map 0:v:0 -an -map_metadata 0", render);
        Assert.Contains("-vf setpts=PTS-STARTPTS,transpose=clock,scale=", render);
        Assert.Contains("-preset medium -crf 20", render);
        Assert.Contains("+faststart+use_metadata_tags", render);
        var sound = string.Join(' ', VideoPlayback.RenderArguments(info, 0, 6000, mute: false, rotation: 0, flip: false, "in", "out", 0, "libx264"));
        Assert.DoesNotContain("-ss", sound);
        Assert.Contains("-map 0:a:0? -map_metadata 0", sound);
        Assert.Contains("-c:a aac -ac 1 -b:a 96k", sound);

        // the strip: one picture every 2 s (more for a video over two minutes), ten in a row, 90 high
        Assert.Equal((2000, 3, 1), VideoPlayback.StripPlan(6000));
        Assert.Equal((3000, 60, 6), VideoPlayback.StripPlan(180_000));
        Assert.Equal(120, VideoPlayback.StripWidth(192, 144));

        // as ffmpeg rounds the width of a tile: down to an even number (16:9 at 90 high is 160, 1.42:1 is 127.8 -> 126, never 128; 9:16 is 50.6 -> 50)
        Assert.Equal((160, 126, 50, 2), (VideoPlayback.StripWidth(1920, 1080), VideoPlayback.StripWidth(142, 100), VideoPlayback.StripWidth(1080, 1920), VideoPlayback.StripWidth(1, 1000)));
        Assert.Contains("fps=1/2,scale=w='trunc(90*dar/2)*2':h=90,setsar=1,tile=10x1", string.Join(' ', VideoPlayback.StripArguments("in", "out.jpg", 6000, keyFrames: true)));
        Assert.StartsWith("-hide_banner -nostdin -loglevel error -skip_frame nokey", string.Join(' ', VideoPlayback.StripArguments("in", "out.jpg", 6000, keyFrames: true)));
    }
}
