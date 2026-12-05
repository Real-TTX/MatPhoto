using System.Globalization;
using MatPhoto.Data;
using MatPhoto.Services.Library;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatPhoto.Tests;

/// <summary>
/// A test that runs ffmpeg and ffprobe: skipped when they are not on the PATH – unless <c>MATPHOTO_REQUIRE_FFMPEG=1</c> (CI, which installs them), then it fails.
/// </summary>
public sealed class FfmpegFactAttribute : FactAttribute
{
    public FfmpegFactAttribute()
    {
        if (!VideoFixtures.Tools.IsAvailable && Environment.GetEnvironmentVariable("MATPHOTO_REQUIRE_FFMPEG") != "1")
        {
            Skip = "ffmpeg and ffprobe are not on the PATH (MATPHOTO_REQUIRE_FFMPEG=1 makes this a failure).";
        }
    }
}

/// <summary>The small synthetic videos of <c>Fixtures/Video</c> (made with ffmpeg; never a real video of anybody).</summary>
public static class VideoFixtures
{
    public static readonly VideoTools Tools = new(NullLogger<VideoTools>.Instance);

    public static string Path(string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "Video", name);
}

/// <summary>
/// The way of a video into the browser (<see cref="VideoPlayback"/>): decided by the codecs, the arguments of ffmpeg for each way, what a request gets; and with a
/// real ffmpeg the renditions of the fixtures – H.264 High 4:2:0, AAC, the index first, a key frame every 2 s, as long as the original, the first frame at 0, the
/// shape of the pixels kept – and an input that is a list of other files refused.
/// </summary>
public sealed class VideoTests
{
    private static VideoInfo Info(string? video, string format, string? audio = null, string? profile = null, string? pixels = "yuv420p", string? field = "progressive",
        int sarNum = 1, int sarDen = 1, string? tag = null, int level = 0, int channels = 1, int rate = 48000, string? audioProfile = null)
        => new(176, 144, 6000, video, null, null, null, null, null)
        {
            Format = format, CodedWidth = 176, CodedHeight = 144, Profile = profile, PixelFormat = video is null ? null : pixels, FieldOrder = video is null ? null : field,
            SarNum = sarNum, SarDen = sarDen, CodecTag = tag, Level = level, AudioCodec = audio, AudioChannels = audio is null ? 0 : channels, AudioSampleRate = rate,
            AudioProfile = audioProfile,
        };

    private const string Mov = "mov,mp4,m4a,3gp,3g2,mj2";

    public static TheoryData<string, VideoInfo, PlayMode> Ways => new()
    {
        { "3GP H.263 + AMR", Info("h263", Mov, "amr_nb"), PlayMode.Transcode },
        { "MOV H.264 + AAC", Info("h264", Mov, "aac", "High", level: 31, audioProfile: "LC"), PlayMode.Direct },
        { "3GP H.264 without sound", Info("h264", Mov, null, "Baseline"), PlayMode.Direct },
        { "MOV H.264 + PCM (Canon)", Info("h264", Mov, "pcm_s16le", "High"), PlayMode.Remux },
        { "3GP H.264 + AMR", Info("h264", Mov, "amr_nb", "Baseline"), PlayMode.Remux },
        { "MKV H.264 + AAC", Info("h264", "matroska,webm", "aac", "High"), PlayMode.Remux },
        { "MTS progressive H.264 + AC-3", Info("h264", "mpegts", "ac3", "High"), PlayMode.Remux },
        { "MTS interlaced H.264", Info("h264", "mpegts", "ac3", "High", field: "tt"), PlayMode.Transcode },
        { "H.264 High 10", Info("h264", Mov, "aac", "High 10", "yuv420p10le"), PlayMode.Transcode },
        { "H.264 4:2:2", Info("h264", Mov, "aac", "High 4:2:2", "yuv422p"), PlayMode.Transcode },
        { "AVI MJPEG 4:4:4 + PCM", Info("mjpeg", "avi", "pcm_u8", "Baseline", "yuvj444p", "unknown"), PlayMode.Transcode },
        { "HEVC hvc1 + AAC", Info("hevc", Mov, "aac", "Main", tag: "hvc1", level: 93), PlayMode.Browser },
        { "HEVC in MKV", Info("hevc", "matroska,webm", "aac", "Main"), PlayMode.Transcode },
        { "HEVC + PCM", Info("hevc", Mov, "pcm_s16le", "Main"), PlayMode.Transcode },
        { "VP9 profile 1", Info("vp9", "matroska,webm", "opus", "Profile 1", "gbrp"), PlayMode.Transcode },
        { "WMV2 + WMA", Info("wmv2", "asf", "wmav2"), PlayMode.Transcode },
        { "MPEG-4 part 2", Info("mpeg4", Mov, "aac", "Simple Profile"), PlayMode.Transcode },
        { "AMR alone (a voice memo)", Info(null, Mov, "amr_nb"), PlayMode.Transcode },
        { "AAC alone", Info(null, Mov, "aac"), PlayMode.Direct },
    };

    [Theory]
    [MemberData(nameof(Ways))]
    public void The_way_into_the_browser_follows_the_codecs_not_the_name(string what, VideoInfo info, PlayMode mode)
        => Assert.True(mode == VideoPlayback.Decide(info, what.Contains("MKV", StringComparison.Ordinal) ? "clip.mkv" : "clip.mp4").Mode, what);

    [Fact]
    public void WebM_and_Matroska_are_told_apart_by_the_name_and_nothing_readable_plays_nothing()
    {
        var vp9 = Info("vp9", "matroska,webm", "opus", "Profile 0");
        Assert.Equal(new PlayDecision(PlayMode.Browser, "vp9,opus"), VideoPlayback.Decide(vp9, "clip.webm"));
        Assert.Equal(PlayMode.Transcode, VideoPlayback.Decide(vp9, "clip.mkv").Mode);
        Assert.Equal(PlayMode.None, VideoPlayback.Decide(null, "clip.3gp").Mode);
        Assert.NotNull(VideoPlayback.Decide(null, "clip.3gp").Reason);
    }

    [Fact]
    public void The_codecs_are_named_as_a_browser_asks_for_them()
    {
        Assert.Equal("avc1.64001F,mp4a.40.2", VideoPlayback.Decide(Info("h264", Mov, "aac", "High", level: 31, audioProfile: "LC"), "a.mov").Codecs);
        Assert.Equal("avc1.42E01E", VideoPlayback.Codecs(Info("h264", Mov, null, "Constrained Baseline", level: 30)));
        Assert.Equal("hvc1.1.6.L93.B0,mp4a.40.2", VideoPlayback.Decide(Info("hevc", Mov, "aac", "Main", tag: "hvc1", level: 93), "a.mp4").Codecs);
        Assert.Equal("hev1.2.4.L120.B0", VideoPlayback.Codecs(Info("hevc", Mov, null, "Main 10", "yuv420p10le", tag: "hev1", level: 120)));
        Assert.Equal("vp09.00.41.08,opus", VideoPlayback.Codecs(Info("vp9", Mov, "opus", "Profile 0")));
    }

    [Fact]
    public void The_facts_give_the_size_as_shown_the_pixels_made_square_and_the_file_turned()
    {
        const string json = """
            { "streams": [
                { "codec_type": "video", "codec_name": "mjpeg", "width": 600, "height": 600, "disposition": { "attached_pic": 1 } },
                { "codec_type": "video", "codec_name": "h263", "width": 176, "height": 144, "sample_aspect_ratio": "12:11", "pix_fmt": "yuv420p",
                  "avg_frame_rate": "30000/1001", "level": -99, "profile": "unknown", "codec_tag_string": "s263" },
                { "codec_type": "audio", "codec_name": "amr_nb", "channels": 1, "sample_rate": "8000" } ],
              "format": { "format_name": "mov,mp4,m4a,3gp,3g2,mj2", "duration": "6.013000", "tags": { "creation_time": "2008-05-01T10:00:00.000000Z" } } }
            """;
        var info = VideoTools.Parse(json)!;
        Assert.Equal((192, 144, 176, 144, 12, 11), (info.Width, info.Height, info.CodedWidth, info.CodedHeight, info.SarNum, info.SarDen));
        Assert.Equal(("h263", "amr_nb", 6013, 29.97), (info.Codec, info.AudioCodec, info.DurationMs, info.FrameRate));
        Assert.Null(info.Profile);
        Assert.Equal(0, info.Level);

        const string portrait = """
            { "streams": [ { "codec_type": "video", "codec_name": "h264", "width": 1280, "height": 720, "sample_aspect_ratio": "1:1",
                "side_data_list": [ { "side_data_type": "Display Matrix", "rotation": -90 } ] } ], "format": { "format_name": "mov,mp4,m4a,3gp,3g2,mj2" } }
            """;
        var turned = VideoTools.Parse(portrait)!;
        Assert.Equal((720, 1280, -90), (turned.Width, turned.Height, turned.Rotation));
        Assert.Null(VideoTools.Parse("""{ "streams": [], "format": {} }"""));
    }

    [Fact]
    public void A_conversion_keeps_size_timing_and_pixel_shape_and_reads_only_files_of_known_containers()
    {
        var args = VideoPlayback.Arguments(Info("h263", Mov, "amr_nb", sarNum: 12, sarDen: 11), PlayMode.Transcode, "/data/tmp/video/x.part", "/data/tmp/video/y.part", 0, "libx264");
        var line = string.Join(' ', args);
        Assert.Contains("-protocol_whitelist file -format_whitelist mov,mp4,m4a,3gp,3g2,mj2,avi,matroska,webm,asf,mpegts -i file:/data/tmp/video/x.part", line);
        Assert.Contains("-map 0:v:0 -map 0:a:0? -map_metadata 0 -sn -dn", line);
        Assert.Contains("-vf scale=w='min(1920,iw)':h='min(1920,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2:out_range=tv,setsar=12/11,format=yuv420p", line);
        Assert.Contains("-fps_mode vfr -enc_time_base:v 1/90000 -c:v libx264 -preset veryfast -crf 23 -profile:v high -threads 0 -force_key_frames expr:gte(t,n_forced*2)", line);
        Assert.Contains("-c:a aac -ac 1 -ar 48000 -b:a 64k -af aresample=async=1:first_pts=0", line);
        Assert.EndsWith("-movflags +faststart -f mp4 /data/tmp/video/y.part", line);
        Assert.DoesNotContain("bwdif", line);
        Assert.DoesNotContain("-ss", line);

        // interlaced: woven; in the background two threads; an encoder without a quality scale gets a bitrate
        var interlaced = string.Join(' ', VideoPlayback.Arguments(Info("h264", "mpegts", "ac3", "High", field: "tt", channels: 6), PlayMode.Transcode, "a", "b", 2, "libopenh264"));
        Assert.Contains("-vf bwdif=mode=send_frame:parity=auto:deint=interlaced,scale=", interlaced);
        Assert.Contains("setsar=1,format=yuv420p", interlaced);
        Assert.Contains("-threads 2", interlaced);
        Assert.Contains("-c:v libopenh264 -b:v", interlaced);
        Assert.Contains("-c:a aac -ac 2 -ar 48000 -b:a 128k", interlaced);
    }

    [Fact]
    public void Sound_that_is_copied_is_never_filtered()
    {
        // ffmpeg refuses a filter on a stream it copies: a remux or a conversion of a video with AAC copies it without -af
        foreach (var mode in new[] { PlayMode.Remux, PlayMode.Transcode })
        {
            var line = string.Join(' ', VideoPlayback.Arguments(Info("h264", "matroska,webm", "aac", "High", audioProfile: "LC", channels: 2, rate: 44100), mode, "a", "b", 0, "libx264"));
            Assert.Contains("-c:a copy", line);
            Assert.DoesNotContain("-af", line);
        }

        var remux = string.Join(' ', VideoPlayback.Arguments(Info("h264", Mov, "pcm_s16le", "High", channels: 2, rate: 44100), PlayMode.Remux, "a", "b", 0, "libx264"));
        Assert.Contains("-fflags +genpts", remux);
        Assert.Contains("-c:v copy -tag:v avc1", remux);
        Assert.Contains("-c:a aac -ac 2 -ar 44100 -b:a 128k -af aresample=async=1:first_pts=0", remux);
        Assert.DoesNotContain("-vf", remux);

        // AAC with six channels is made stereo; sound alone has no video
        Assert.Contains("-c:a aac -ac 2", string.Join(' ', VideoPlayback.Audio(Info("h264", Mov, "aac", channels: 6))));
        var alone = string.Join(' ', VideoPlayback.Arguments(Info(null, Mov, "amr_nb"), PlayMode.Transcode, "a", "b", 0, "libx264"));
        Assert.Contains("-map 0:a:0 -vn", alone);
        Assert.DoesNotContain("libx264", alone);
    }

    [Theory]
    [InlineData(PlayMode.Direct, PlayState.None, false, PlayChoice.Original)]
    [InlineData(PlayMode.Browser, PlayState.None, false, PlayChoice.Original)]
    [InlineData(PlayMode.Browser, PlayState.None, true, PlayChoice.Prepare)]
    [InlineData(PlayMode.Browser, PlayState.Ready, true, PlayChoice.Rendition)]
    [InlineData(PlayMode.Direct, PlayState.Failed, false, PlayChoice.Original)]
    [InlineData(PlayMode.Direct, PlayState.Failed, true, PlayChoice.Failed)]
    [InlineData(PlayMode.Transcode, PlayState.Pending, false, PlayChoice.Prepare)]
    [InlineData(PlayMode.Transcode, PlayState.None, false, PlayChoice.Prepare)]
    [InlineData(PlayMode.Remux, PlayState.Ready, false, PlayChoice.Rendition)]
    [InlineData(PlayMode.Transcode, PlayState.Failed, false, PlayChoice.Failed)]
    [InlineData(PlayMode.Unknown, PlayState.Pending, false, PlayChoice.Prepare)]
    [InlineData(PlayMode.Transcode, PlayState.Evicted, false, PlayChoice.Prepare)]
    [InlineData(PlayMode.None, PlayState.Failed, false, PlayChoice.Failed)]
    public void A_request_to_play_gets_the_original_the_rendition_a_wait_or_the_failure(PlayMode mode, PlayState state, bool rendition, PlayChoice expected)
    {
        var media = new Media { Type = MediaType.Video, PlayMode = mode, PlayState = state };
        Assert.Equal(expected, VideoService.Choose(media, rendition, toolsAvailable: true));
        Assert.Equal(PlayChoice.Original, VideoService.Choose(media, rendition, toolsAvailable: false));
    }

    [Fact]
    public void A_rendition_is_keyed_by_the_content_the_size_and_the_time_of_its_file()
    {
        var at = new DateTime(2024, 5, 1, 10, 0, 0, DateTimeKind.Utc);
        var key = VideoCache.KeyOf(new string('a', 64), 1000, at);
        Assert.True(ThumbnailCache.IsHash(key));
        Assert.Equal(key, VideoCache.KeyOf(new string('a', 64), 1000, DateTime.SpecifyKind(at, DateTimeKind.Unspecified)));
        Assert.NotEqual(key, VideoCache.KeyOf(new string('a', 64), 1001, at));
        Assert.NotEqual(key, VideoCache.KeyOf(new string('a', 64), 1000, at.AddSeconds(1)));
        Assert.NotEqual(key, VideoCache.KeyOf(new string('b', 64), 1000, at));
    }

    [Fact]
    public void The_index_of_an_MP4_is_found_before_or_after_its_data()
    {
        static byte[] Box(string type, int length)
        {
            var box = new byte[length];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(box, (uint)length);
            System.Text.Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
            return box;
        }

        var file = System.IO.Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(file, [.. Box("ftyp", 24), .. Box("moov", 100), .. Box("mdat", 300)]);
            Assert.True(VideoWorker.IndexFirst(file));
            File.WriteAllBytes(file, [.. Box("ftyp", 24), .. Box("mdat", 300), .. Box("moov", 100)]);
            Assert.False(VideoWorker.IndexFirst(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    // ---- with a real ffmpeg ---------------------------------------------------------------------------------------------------------------------

    private static async Task<VideoInfo> ProbeAsync(string file) => await VideoFixtures.Tools.InfoAsync(file, CancellationToken.None) ?? throw new InvalidOperationException(file);

    /// <summary>Makes the rendition of a fixture as the worker does; answers the file (deleted by the caller).</summary>
    private static async Task<(string File, VideoInfo Source)> RenditionAsync(string fixture, PlayMode? mode = null)
    {
        var input = VideoFixtures.Path(fixture);
        var source = await ProbeAsync(input);
        var output = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"matphoto-rendition-{Guid.NewGuid():n}.part");
        var tools = VideoFixtures.Tools;
        var run = await tools.RunAsync("ffmpeg", VideoPlayback.Arguments(source, mode ?? VideoPlayback.Decide(source, fixture).Mode, input, output, 0, tools.Encoder!),
            CancellationToken.None, TimeSpan.FromMinutes(2));
        Assert.True(run.Code == 0, run.LastError);
        return (output, source);
    }

    /// <summary>The times of the frames of the video of a file (only the key frames with <paramref name="keys"/>).</summary>
    private static async Task<double[]> FrameTimesAsync(string file, bool keys = false)
    {
        var run = await VideoFixtures.Tools.RunAsync("ffprobe", [.. keys ? new[] { "-skip_frame", "nokey" } : [], "-v", "error", "-select_streams", "v:0",
            "-show_entries", "frame=pts_time", "-of", "csv=p=0", .. VideoTools.InputArguments(file)], CancellationToken.None);
        return [.. run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => double.Parse(l.TrimEnd(','), CultureInfo.InvariantCulture))];
    }

    [FfmpegFact]
    public async Task The_facts_of_the_fixtures_decide_their_way()
    {
        var h263 = await ProbeAsync(VideoFixtures.Path("h263-amr.3gp"));
        Assert.Equal(("h263", "amr_nb", 176, 144), (h263.Codec, h263.AudioCodec, h263.Width, h263.Height));
        Assert.Equal(PlayMode.Transcode, VideoPlayback.Decide(h263, "CLIP0001.3GP").Mode);

        // an H.263 of an old phone has pixels of 12:11: shown 192 × 144
        var sar = await ProbeAsync(VideoFixtures.Path("h263v1-sar1211.3gp"));
        Assert.Equal((192, 144, 176, 12, 11), (sar.Width, sar.Height, sar.CodedWidth, sar.SarNum, sar.SarDen));

        var mov = await ProbeAsync(VideoFixtures.Path("h264-aac.mov"));
        Assert.Equal(PlayMode.Direct, VideoPlayback.Decide(mov, "MVI_0001.MOV").Mode);
        Assert.StartsWith("avc1.6400", VideoPlayback.Decide(mov, "MVI_0001.MOV").Codecs);
        Assert.Equal(PlayMode.Transcode, VideoPlayback.Decide(await ProbeAsync(VideoFixtures.Path("mjpeg-pcm.avi")), "MOV0001.AVI").Mode);
        Assert.Equal(PlayMode.Transcode, VideoPlayback.Decide(await ProbeAsync(VideoFixtures.Path("wmv2-wma2.wmv")), "clip.wmv").Mode);
    }

    [FfmpegFact]
    public async Task The_rendition_of_a_3GP_is_H264_with_AAC_its_index_first_a_key_frame_every_two_seconds_and_its_timing_kept()
    {
        var (file, source) = await RenditionAsync("h263-amr.3gp");
        try
        {
            var made = await ProbeAsync(file);
            Assert.Equal(("h264", "yuv420p", "aac"), (made.Codec, made.PixelFormat, made.AudioCodec));
            if (VideoFixtures.Tools.Encoder == "libx264")
            {
                Assert.Equal("High", made.Profile);
            }

            Assert.Equal((176, 144), (made.CodedWidth, made.CodedHeight));
            Assert.InRange(made.DurationMs!.Value, source.DurationMs!.Value - 100, source.DurationMs.Value + 100);
            Assert.True(VideoWorker.IndexFirst(file));
            var frames = await FrameTimesAsync(file);
            Assert.Equal(0, frames[0], 3);
            Assert.Equal((await FrameTimesAsync(VideoFixtures.Path("h263-amr.3gp"))).Length, frames.Length);
            var keys = await FrameTimesAsync(file, keys: true);
            Assert.Equal(0, keys[0], 3);
            var marks = keys.Append(frames[^1]).ToArray();
            Assert.All(marks.Zip(marks.Skip(1)), pair => Assert.True(pair.Second - pair.First <= 2.001, $"{pair.First} → {pair.Second}"));
            Assert.Null(await new VideoWorkerProbe().CheckAsync(file, source));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [FfmpegFact]
    public async Task A_rendition_keeps_the_shape_of_the_pixels_the_start_of_the_picture_and_the_times_of_a_phone()
    {
        // 176 × 144 with pixels of 12:11 stays so (not resampled) and is shown 4:3
        var (sar, _) = await RenditionAsync("h263v1-sar1211.3gp");
        try
        {
            var made = await ProbeAsync(sar);
            Assert.Equal((176, 144, 12, 11, 192), (made.CodedWidth, made.CodedHeight, made.SarNum, made.SarDen, made.Width));
        }
        finally
        {
            File.Delete(sar);
        }

        // the video of this WMV starts at 0.046 s: so does the rendition's
        var (wmv, _) = await RenditionAsync("wmv2-wma2.wmv");
        try
        {
            Assert.Equal(0.046, (await FrameTimesAsync(wmv))[0], 3);
        }
        finally
        {
            File.Delete(wmv);
        }

        // a phone's frame rate changes: every frame keeps its time (none doubled to an even rate)
        var (vfr, _) = await RenditionAsync("h264-vfr.mp4");
        try
        {
            var want = await FrameTimesAsync(VideoFixtures.Path("h264-vfr.mp4"));
            var got = await FrameTimesAsync(vfr);
            Assert.Equal(want.Length, got.Length);
            Assert.All(want.Zip(got), pair => Assert.Equal(pair.First, pair.Second, 3));
        }
        finally
        {
            File.Delete(vfr);
        }
    }

    [FfmpegFact]
    public async Task An_AVI_of_a_camera_and_a_MOV_with_AAC_are_made_into_MP4s_that_play()
    {
        var (avi, _) = await RenditionAsync("mjpeg-pcm.avi");
        try
        {
            var made = await ProbeAsync(avi);
            Assert.Equal(("h264", "yuv420p", "aac", 320, 180), (made.Codec, made.PixelFormat, made.AudioCodec, made.Width, made.Height));
        }
        finally
        {
            File.Delete(avi);
        }

        // AAC is copied: no filter on it (ffmpeg refuses that)
        foreach (var mode in new[] { PlayMode.Remux, PlayMode.Transcode })
        {
            var (mov, source) = await RenditionAsync("h264-aac.mov", mode);
            try
            {
                var made = await ProbeAsync(mov);
                Assert.Equal(("h264", "aac"), (made.Codec, made.AudioCodec));
                Assert.Null(await new VideoWorkerProbe().CheckAsync(mov, source));
            }
            finally
            {
                File.Delete(mov);
            }
        }
    }

    [FfmpegFact]
    public async Task A_file_that_lists_other_files_is_never_read_as_a_video()
    {
        // an ffconcat list under the name of a video would make ffmpeg read the file it names (of another person, another storage): refused
        var folder = Directory.CreateTempSubdirectory("matphoto-concat-").FullName;
        try
        {
            File.Copy(VideoFixtures.Path("h264-aac.mov"), System.IO.Path.Combine(folder, "secret.mov"));
            var list = System.IO.Path.Combine(folder, "clip.mp4");
            await File.WriteAllTextAsync(list, "ffconcat version 1.0\nfile secret.mov\n");
            Assert.Null(await VideoFixtures.Tools.InfoAsync(list, CancellationToken.None));
            Assert.Null(await VideoFixtures.Tools.FrameAsync(list, 2000, CancellationToken.None));

            var playlist = System.IO.Path.Combine(folder, "clip.3gp");
            await File.WriteAllTextAsync(playlist, "#EXTM3U\n#EXT-X-TARGETDURATION:10\n#EXTINF:10,\nsecret.mov\n#EXT-X-ENDLIST\n");
            Assert.Null(await VideoFixtures.Tools.InfoAsync(playlist, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [FfmpegFact]
    public async Task The_tile_of_a_video_with_pixels_of_12_11_is_shown_4_to_3()
    {
        var file = VideoFixtures.Path("h263v1-sar1211.3gp");
        var info = await ProbeAsync(file);
        var frame = await VideoFixtures.Tools.FrameAsync(file, info.DurationMs, CancellationToken.None, info);
        using var image = new ImageMagick.MagickImage(frame!);
        Assert.Equal((192u, 144u), (image.Width, image.Height));
    }

    [FfmpegFact]
    public async Task The_shared_fixtures_of_ThixPhoto_give_the_same_facts_and_ways()
    {
        // the file's own turn: shown upright, its sides swapped (ffprobe's display matrix: −90 is a quarter clockwise)
        var turned = await ProbeAsync(VideoFixtures.Path("h264-rot90.mp4"));
        Assert.Equal((180, 320, 90), (turned.Width, turned.Height, turned.Rotation));
        Assert.Equal((180, 320), ((await ProbeAsync(VideoFixtures.Path("h264-rot-90.mp4"))).Width, (await ProbeAsync(VideoFixtures.Path("h264-rot-90.mp4"))).Height));
        Assert.Equal((320, 180), ((await ProbeAsync(VideoFixtures.Path("h264-rot180.mp4"))).Width, (await ProbeAsync(VideoFixtures.Path("h264-rot180.mp4"))).Height));
        Assert.Equal(PlayMode.Direct, VideoPlayback.Decide(turned, "rot90.mp4").Mode);
        Assert.Equal(PlayMode.Direct, VideoPlayback.Decide(await ProbeAsync(VideoFixtures.Path("h264-noaudio.mp4")), "a.mp4").Mode);
        Assert.Equal(PlayMode.Transcode, VideoPlayback.Decide(await ProbeAsync(VideoFixtures.Path("h264-interlaced.mts")), "a.mts").Mode);
        Assert.Equal(PlayMode.Transcode, VideoPlayback.Decide(await ProbeAsync(VideoFixtures.Path("amr-audio-only.3gp")), "a.3gp").Mode);
        Assert.Equal(PlayMode.Browser, VideoPlayback.Decide(await ProbeAsync(VideoFixtures.Path("vp8-opus-noduration.webm")), "a.webm").Mode);
        Assert.Equal(PlayMode.None, VideoPlayback.Decide(await VideoFixtures.Tools.InfoAsync(VideoFixtures.Path("truncated.mov"), CancellationToken.None), "a.mov").Mode);
        Assert.Null(await VideoFixtures.Tools.InfoAsync(VideoFixtures.Path("empty.mp4"), CancellationToken.None));
    }

    [FfmpegFact]
    public async Task The_cover_picture_is_the_frame_at_its_time_turned_and_one_behind_the_end_is_the_last()
    {
        var input = VideoFixtures.Path("h263v1-sar1211.3gp");
        var info = await ProbeAsync(input);
        async Task<ImageMagick.MagickImage> PosterAsync(int ms, int rotation)
        {
            var output = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"matphoto-poster-{Guid.NewGuid():n}.jpg");
            var run = await VideoFixtures.Tools.RunAsync("ffmpeg", VideoPosters.Arguments(input, output, ms, VideoPosters.Filter(info, rotation, false)), CancellationToken.None);
            Assert.True(run.Code == 0 && File.Exists(output), run.LastError);
            var image = new ImageMagick.MagickImage(output);
            File.Delete(output);
            return image;
        }

        using var first = await PosterAsync(0, 0);
        using var later = await PosterAsync(1200, 0);
        Assert.Equal((192u, 144u), (first.Width, first.Height));
        Assert.True(first.Compare(later, ImageMagick.ErrorMetric.RootMeanSquared) > 0.01, "the picture at 1.2 s is another one");
        using var turnedPoster = await PosterAsync(1200, 1);
        Assert.Equal((144u, 192u), (turnedPoster.Width, turnedPoster.Height));

        // behind the last frame ffmpeg gives nothing: the last frame then
        var output = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"matphoto-poster-{Guid.NewGuid():n}.jpg");
        var behind = await VideoFixtures.Tools.RunAsync("ffmpeg", VideoPosters.Arguments(input, output, 5000, null), CancellationToken.None);
        Assert.False(behind.Code == 0 && File.Exists(output) && new FileInfo(output).Length > 0);
        File.Delete(output);
    }

    [FfmpegFact]
    public async Task The_edited_render_is_frame_exact_turned_and_silent_when_muted()
    {
        var input = VideoFixtures.Path("h264-aac.mov");
        var info = await ProbeAsync(input);
        var output = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"matphoto-render-{Guid.NewGuid():n}.part");
        try
        {
            var run = await VideoFixtures.Tools.RunAsync("ffmpeg", VideoPlayback.RenderArguments(info, 500, 1500, mute: true, rotation: 1, flip: false, input, output, 0,
                VideoFixtures.Tools.Encoder!), CancellationToken.None, TimeSpan.FromMinutes(2));
            Assert.True(run.Code == 0, run.LastError);
            var made = await ProbeAsync(output);
            Assert.Equal(("h264", (string?)null, 180, 320), (made.Codec, made.AudioCodec, made.Width, made.Height));
            Assert.InRange(made.DurationMs!.Value, 1000 - 40, 1000 + 40);
            var frames = await FrameTimesAsync(output);
            Assert.Equal(25, frames.Length);
            Assert.Equal(0, frames[0], 3);
            Assert.True(VideoWorker.IndexFirst(output));

            run = await VideoFixtures.Tools.RunAsync("ffmpeg", VideoPlayback.RenderArguments(info, 0, 3000, mute: false, rotation: 0, flip: false, input, output, 0,
                VideoFixtures.Tools.Encoder!), CancellationToken.None, TimeSpan.FromMinutes(2));
            Assert.True(run.Code == 0, run.LastError);
            Assert.Equal("aac", (await ProbeAsync(output)).AudioCodec);
        }
        finally
        {
            File.Delete(output);
        }
    }

    [FfmpegFact]
    public async Task The_pictures_of_the_timeline_are_ten_in_a_row_ninety_high_and_square()
    {
        var output = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"matphoto-strip-{Guid.NewGuid():n}.jpg");
        try
        {
            var run = await VideoFixtures.Tools.RunAsync("ffmpeg", VideoPlayback.StripArguments(VideoFixtures.Path("h263v1-sar1211.3gp"), output, 2000, keyFrames: false),
                CancellationToken.None);
            Assert.True(run.Code == 0, run.LastError);
            using var strip = new ImageMagick.MagickImage(output);
            Assert.Equal(((uint)(VideoPlayback.StripColumns * VideoPlayback.StripWidth(192, 144)), (uint)VideoPlayback.StripHeight), (strip.Width, strip.Height));
        }
        finally
        {
            File.Delete(output);
        }
    }

    /// <summary>The check of a rendition, as the worker makes it.</summary>
    private sealed class VideoWorkerProbe
    {
        private readonly VideoWorker _worker = new(null!, VideoFixtures.Tools, null!, null!, null!, NullLogger<VideoWorker>.Instance);

        public Task<string?> CheckAsync(string file, VideoInfo source) => _worker.CheckAsync(file, source, CancellationToken.None);
    }
}
