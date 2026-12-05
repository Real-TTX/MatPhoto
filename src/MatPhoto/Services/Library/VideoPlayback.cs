using System.Globalization;
using MatPhoto.Data;

namespace MatPhoto.Services.Library;

/// <summary>How a video is played and what ffmpeg makes for it (<see cref="VideoPlayback.Decide"/>).</summary>
public sealed record PlayDecision(PlayMode Mode, string? Codecs, string? Reason = null);

/// <summary>
/// The way of a video into the browser, decided by its codecs – never by the name of the file (a <c>.3gp</c> holds H.263 or H.264, a <c>.mov</c> AAC or PCM): the
/// original as it is (<see cref="PlayMode.Direct"/>, <see cref="PlayMode.Browser"/> where the browser knows the codec), or a rendition – an MP4 with H.264 and AAC
/// every browser plays, the video copied (<see cref="PlayMode.Remux"/>) or converted (<see cref="PlayMode.Transcode"/>). The arguments of ffmpeg for a rendition are
/// built here from the facts, so a test sees them. A rendition keeps the timing of the original 1:1 (second 0 is the first frame shown, nothing cut), its size
/// (never larger, at most 1920 on the long side) and the shape of its pixels (written into the H.264 stream, not resampled).
/// </summary>
public static class VideoPlayback
{
    /// <summary>Raise when the renditions are made otherwise: every one is made again (it is part of their key, <see cref="VideoCache.KeyOf"/>).</summary>
    public const int EncoderRevision = 1;

    /// <summary>A rendition is at most this large on its long side.</summary>
    public const int MaxEdge = 1920;

    /// <summary>Whether a video of this mode needs a rendition before any browser plays it (an unknown one is probed first by the worker).</summary>
    public static bool NeedsRendition(PlayMode mode) => mode is PlayMode.Unknown or PlayMode.Remux or PlayMode.Transcode;

    /// <summary>The demuxers whose files are the MP4 family (MP4, MOV, 3GP): a browser opens them as <c>video/mp4</c>.</summary>
    private static bool IsMp4Family(string format) => format.Split(',').Contains("mov");

    private static bool IsWebm(VideoInfo info, string fileName)
        => info.Format.Split(',').Contains("matroska") && Path.GetExtension(fileName).Equals(".webm", StringComparison.OrdinalIgnoreCase);

    /// <summary>The sound every browser plays in an MP4 (none is fine too).</summary>
    private static bool BrowserSound(string? audio) => audio is null or "aac" or "mp3";

    /// <summary>Decides the way of a video from its facts (<paramref name="fileName"/> only tells WebM from Matroska, which ffprobe names alike).</summary>
    public static PlayDecision Decide(VideoInfo? info, string fileName)
    {
        if (info is null)
        {
            return new PlayDecision(PlayMode.None, null, "ffprobe could not read the file.");
        }

        var mp4 = IsMp4Family(info.Format);
        if (!info.HasVideo)
        {
            // sound alone (a voice memo of a phone): an MP4 with AAC or MP3 plays as it is, anything else is converted to AAC
            return info.AudioCodec is null ? new PlayDecision(PlayMode.None, null, "The file has no video and no sound.")
                : mp4 && BrowserSound(info.AudioCodec) ? new PlayDecision(PlayMode.Direct, AudioCodecs(info))
                : new PlayDecision(PlayMode.Transcode, null);
        }

        var codec = info.Codec;
        if (codec == "h264")
        {
            var plain = Is8Bit420(info.PixelFormat) && !info.Interlaced && info.Profile is null or "Baseline" or "Constrained Baseline" or "Main" or "High" or "Extended";
            if (!plain)
            {
                return new PlayDecision(PlayMode.Transcode, null);
            }

            return mp4 && BrowserSound(info.AudioCodec) ? new PlayDecision(PlayMode.Direct, Codecs(info)) : new PlayDecision(PlayMode.Remux, null);
        }

        if (codec is "hevc" or "vp8" or "vp9" or "av1")
        {
            var container = mp4 || IsWebm(info, fileName);
            var sound = info.AudioCodec is null or "aac" or "mp3" or "opus" or "vorbis" or "flac";
            var profile = codec != "vp9" || info.Profile is null or "Profile 0" or "Profile 2";
            var pixels = codec != "vp9" || info.PixelFormat is null || info.PixelFormat.StartsWith("yuv420p", StringComparison.Ordinal);
            if (container && sound && profile && pixels && !info.Interlaced)
            {
                return new PlayDecision(PlayMode.Browser, Codecs(info));
            }
        }

        return new PlayDecision(PlayMode.Transcode, null);
    }

    /// <summary>The MIME type a browser opens the original of a mode with: the MP4 family as <c>video/mp4</c> (Firefox reads a MOV so), WebM as <c>video/webm</c>.</summary>
    public static string OriginalMime(string format, string mime) => IsMp4Family(format) ? "video/mp4" : mime;

    private static bool Is8Bit420(string? pixels) => pixels is null or "yuv420p" or "yuvj420p";

    /// <summary>The codecs of the original as RFC 6381 names them (what <c>canPlayType</c> asks for), the video and the sound.</summary>
    public static string? Codecs(VideoInfo info)
    {
        var video = info.Codec switch
        {
            "h264" => "avc1." + (info.Profile switch
            {
                "Constrained Baseline" => "42E0",
                "Baseline" => "4200",
                "Main" => "4D40",
                "Extended" => "5800",
                _ => "6400",
            }) + Math.Clamp(info.Level is > 0 ? info.Level : 31, 0, 255).ToString("X2", CultureInfo.InvariantCulture),
            "hevc" => (info.CodecTag == "hev1" ? "hev1" : "hvc1") + (info.Profile == "Main 10" ? ".2.4" : ".1.6") + ".L" + (info.Level is > 0 ? info.Level : 93).ToString(CultureInfo.InvariantCulture) + ".B0",
            "vp8" => "vp8",
            "vp9" => info.Format.Contains("matroska", StringComparison.Ordinal) ? "vp9"
                : "vp09." + (info.Profile == "Profile 2" ? "02" : "00") + ".41." + (info.PixelFormat?.Contains("10", StringComparison.Ordinal) == true ? "10" : "08"),
            "av1" => "av01.0.08M." + (info.PixelFormat?.Contains("10", StringComparison.Ordinal) == true ? "10" : "08"),
            _ => null,
        };
        if (video is null)
        {
            return null;
        }

        return AudioCodecs(info) is { } audio ? video + "," + audio : video;
    }

    private static string? AudioCodecs(VideoInfo info) => info.AudioCodec switch
    {
        "aac" => info.AudioProfile switch { "HE-AAC" => "mp4a.40.5", "HE-AACv2" => "mp4a.40.29", _ => "mp4a.40.2" },
        "mp3" => "mp4a.69",
        "opus" => "opus",
        "vorbis" => "vorbis",
        "flac" => "flac",
        _ => null,
    };

    /// <summary>
    /// The arguments of ffmpeg that make the rendition of a video into <paramref name="output"/> (an MP4 with its index at the start). <paramref name="mode"/> is
    /// <see cref="PlayMode.Remux"/> (the video copied) or anything else (converted: a Direct or Browser video a browser could not play after all is converted too).
    /// <paramref name="threads"/> 0 = as many as there are; <paramref name="encoder"/> is <see cref="VideoTools.Encoder"/>.
    /// </summary>
    public static List<string> Arguments(VideoInfo info, PlayMode mode, string input, string output, int threads, string encoder)
    {
        var t = threads.ToString(CultureInfo.InvariantCulture);
        List<string> args = ["-hide_banner", "-nostdin", "-loglevel", "error", "-progress", "pipe:1", "-nostats", "-y", "-threads", t];
        if (mode == PlayMode.Remux)
        {
            // an AVI or a stream of a camera may have frames without a time
            args.AddRange(["-fflags", "+genpts"]);
        }

        args.AddRange(VideoTools.InputArguments(input));
        if (!info.HasVideo)
        {
            args.AddRange(["-map", "0:a:0", "-vn", "-map_metadata", "0", "-sn", "-dn"]);
            args.AddRange(Audio(info));
            args.AddRange(["-movflags", "+faststart", "-f", "mp4", output]);
            return args;
        }

        args.AddRange(["-map", "0:v:0", "-map", "0:a:0?", "-map_metadata", "0", "-sn", "-dn"]);
        if (mode == PlayMode.Remux)
        {
            args.AddRange(["-c:v", "copy", "-tag:v", info.Codec == "hevc" ? "hvc1" : "avc1"]);
        }
        else
        {
            args.AddRange(["-filter_threads", "1", "-vf", Filter(info)]);

            // the frames keep their times (a phone records with a frame rate that changes): no frame doubled or dropped to an even rate, times exact to 1/90000 s
            args.AddRange(["-fps_mode", "vfr", "-enc_time_base:v", "1/90000", "-c:v", encoder]);
            if (encoder == "libx264")
            {
                args.AddRange(["-preset", "veryfast", "-crf", "23"]);
            }
            else
            {
                args.AddRange(["-b:v", Bitrate(info)]);
            }

            args.AddRange(["-profile:v", "high", "-threads", t, "-force_key_frames", "expr:gte(t,n_forced*2)"]);
        }

        args.AddRange(Audio(info));
        args.AddRange(["-movflags", "+faststart", "-f", "mp4", output]);
        return args;
    }

    /// <summary>
    /// The filter of a conversion: interlaced fields woven into frames (bwdif), at most <see cref="MaxEdge"/> on the long side and never larger, the range of a
    /// television (MJPEG has the full one), the shape of the pixels kept (<c>setsar</c>: 176 × 144 with 12:11 stays 176 × 144 and is shown 192 × 144), 4:2:0.
    /// </summary>
    public static string Filter(VideoInfo info)
    {
        var sar = info.SquarePixels ? "1" : $"{info.SarNum}/{info.SarDen}";
        return (info.Interlaced ? "bwdif=mode=send_frame:parity=auto:deint=interlaced," : string.Empty)
            + $"scale=w='min({MaxEdge},iw)':h='min({MaxEdge},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2:out_range=tv,setsar={sar},format=yuv420p";
    }

    /// <summary>
    /// The sound: copied when it is AAC-LC with at most two channels (no filter then: ffmpeg cannot filter what it copies), else AAC at the rate of the source
    /// (44.1 kHz when it has it, else 48 kHz), mono 64k or stereo 128k, its gaps filled so it stays with the picture. Nothing when there is no sound.
    /// </summary>
    public static IEnumerable<string> Audio(VideoInfo info)
    {
        if (info.AudioCodec is null)
        {
            return [];
        }

        if (info.AudioCodec == "aac" && info.AudioProfile is null or "LC" && info.AudioChannels is > 0 and <= 2)
        {
            return ["-c:a", "copy"];
        }

        var channels = Math.Clamp(info.AudioChannels, 1, 2);
        return ["-c:a", "aac", "-ac", channels.ToString(CultureInfo.InvariantCulture), "-ar", info.AudioSampleRate == 44100 ? "44100" : "48000",
            "-b:a", channels == 1 ? "64k" : "128k", "-af", "aresample=async=1:first_pts=0"];
    }

    /// <summary>
    /// The key of the edited render of a video (an MP4 to download, and what a link plays of a trimmed or muted video):
    /// SHA-256 of <c>video-render-1|content|size|time|start|end|mute|rotation|flip|EncoderRevision</c> – every value that changes the file, the sound too (a muted
    /// render is another file than one with sound), the range as it counts (<see cref="VideoEdit.Range"/>).
    /// </summary>
    public static string RenderKeyOf(Media media)
    {
        var develop = DevelopSettings.FromJson(media.Develop);
        var edit = VideoEdit.FromJson(media.VideoEdit);
        var (start, end) = edit.Range(media.DurationMs ?? 0);
        var text = string.Join('|', "video-render-1", media.ContentHash, media.Size.ToString(CultureInfo.InvariantCulture),
            DateTime.SpecifyKind(media.FileModified, DateTimeKind.Utc).Ticks.ToString(CultureInfo.InvariantCulture), start.ToString(CultureInfo.InvariantCulture),
            end.ToString(CultureInfo.InvariantCulture), edit.Mute ? "1" : "0", (((develop.Rotation % 4) + 4) % 4).ToString(CultureInfo.InvariantCulture),
            develop.FlipHorizontal ? "1" : "0", EncoderRevision.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>
    /// The arguments of the edited render: frame exact from the original (never from a rendition: one loss only) – the first frame whose time is at least the start
    /// minus a millisecond, as long as the range –, the pixels' shape kept, turned and mirrored, H.264 of export quality (CRF 20, medium), AAC 96k mono or 160k
    /// stereo or no sound, the timing of the frames kept, the metadata of the source (its date) along.
    /// </summary>
    public static List<string> RenderArguments(VideoInfo info, int startMs, int endMs, bool mute, int rotation, bool flip, string input, string output, int threads,
        string encoder)
    {
        var t = threads.ToString(CultureInfo.InvariantCulture);
        List<string> args = ["-hide_banner", "-nostdin", "-loglevel", "error", "-progress", "pipe:1", "-nostats", "-y", "-threads", t];
        if (startMs > 0)
        {
            args.AddRange(["-ss", VideoPosters.Seconds(Math.Max(0, startMs - 1))]);
        }

        args.AddRange(VideoTools.InputArguments(input));
        args.AddRange(["-t", VideoPosters.Seconds(Math.Max(1, endMs - startMs))]);
        if (info.HasVideo)
        {
            args.AddRange(["-map", "0:v:0"]);
        }

        if (!mute && info.AudioCodec is not null)
        {
            args.AddRange(["-map", "0:a:0?"]);
        }
        else
        {
            args.Add("-an");
        }

        args.AddRange(["-map_metadata", "0", "-sn", "-dn"]);
        if (info.HasVideo)
        {
            var filters = new List<string>();
            if (info.Interlaced)
            {
                filters.Add("bwdif=mode=send_frame:parity=auto:deint=interlaced");
            }

            // the first frame of the range is the first of the file (at 0, as a player shows it)
            filters.Add("setpts=PTS-STARTPTS");
            filters.AddRange(VideoPosters.Geometry(rotation, flip));
            filters.Add($"scale=w='min({MaxEdge},iw)':h='min({MaxEdge},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2:out_range=tv,format=yuv420p");
            args.AddRange(["-filter_threads", "1", "-vf", string.Join(',', filters), "-fps_mode", "vfr", "-enc_time_base:v", "1/90000", "-c:v", encoder]);
            args.AddRange(encoder == "libx264" ? ["-preset", "medium", "-crf", "20"] : ["-b:v", Bitrate(info)]);
            args.AddRange(["-profile:v", "high", "-threads", t, "-force_key_frames", "expr:gte(t,n_forced*2)"]);
        }
        else
        {
            args.Add("-vn");
        }

        if (!mute && info.AudioCodec is not null)
        {
            var channels = Math.Clamp(info.AudioChannels, 1, 2);
            args.AddRange(["-c:a", "aac", "-ac", channels.ToString(CultureInfo.InvariantCulture), "-b:a", channels == 1 ? "96k" : "160k", "-af", "aresample=async=1:first_pts=0"]);
        }

        args.AddRange(["-movflags", "+faststart+use_metadata_tags", "-f", "mp4", output]);
        return args;
    }

    /// <summary>
    /// The plan of the pictures of a timeline: one every <c>Interval</c> (2 s, or more for a video of more than two minutes: at most about 60), in rows of
    /// <see cref="StripColumns"/>, 90 pixels high.
    /// </summary>
    public static (int IntervalMs, int Count, int Rows) StripPlan(int durationMs)
    {
        var seconds = Math.Max(2, (int)Math.Ceiling(durationMs / 60000.0));
        var count = Math.Max(1, (int)Math.Ceiling(durationMs / (seconds * 1000.0)));
        return (seconds * 1000, count, (int)Math.Ceiling(count / (double)StripColumns));
    }

    /// <summary>The pictures of a row of a timeline strip.</summary>
    public const int StripColumns = 10;

    /// <summary>The height of a picture of a timeline strip.</summary>
    public const int StripHeight = 90;

    /// <summary>
    /// The width of a picture of the strip of a video of this display size: ffmpeg's own <c>trunc(90*dar/2)*2</c> of <see cref="StripArguments"/> (even, its shape
    /// kept), so the tiles line up (the player also measures the JPEG it gets).
    /// </summary>
    public static int StripWidth(int width, int height) => height <= 0 || width <= 0 ? 160 : Math.Max(2, (int)Math.Truncate(StripHeight * (double)width / height / 2) * 2);

    /// <summary>
    /// The arguments of the strip: the frames every interval, made square and 90 pixels high, in one JPEG of 10 columns. <paramref name="keyFrames"/> decodes only
    /// key frames (a rendition has one every 2 s, a long original is read so in time).
    /// </summary>
    public static List<string> StripArguments(string input, string output, int durationMs, bool keyFrames)
    {
        var (interval, _, rows) = StripPlan(durationMs);
        List<string> args = ["-hide_banner", "-nostdin", "-loglevel", "error"];
        if (keyFrames)
        {
            args.AddRange(["-skip_frame", "nokey"]);
        }

        args.AddRange(VideoTools.InputArguments(input));
        args.AddRange(["-an", "-vf", $"fps=1/{interval / 1000},scale=w='trunc({StripHeight}*dar/2)*2':h={StripHeight},setsar=1,tile={StripColumns}x{rows}",
            "-frames:v", "1", "-q:v", "4", "-y", output]);
        return args;
    }

    /// <summary>A bitrate for an encoder without a quality scale (openh264): about what libx264 gives at CRF 23 for the size.</summary>
    private static string Bitrate(VideoInfo info)
    {
        var pixels = (double)Math.Min(MaxEdge, Math.Max(info.CodedWidth, 2)) * Math.Min(MaxEdge, Math.Max(info.CodedHeight, 2));
        var kbit = (int)Math.Clamp(pixels / 1000 * 2.5, 200, 8000);
        return kbit.ToString(CultureInfo.InvariantCulture) + "k";
    }

    /// <summary>The words of a codec in the info of the viewer (H.263, AMR-NB, …).</summary>
    public static string CodecName(string codec) => codec switch
    {
        "h263" => "H.263",
        "h264" => "H.264",
        "hevc" => "HEVC",
        "mpeg4" => "MPEG-4",
        "mjpeg" => "MJPEG",
        "msmpeg4v2" or "msmpeg4v3" or "msmpeg4" => "DivX",
        "mpeg1video" => "MPEG-1",
        "mpeg2video" => "MPEG-2",
        "vp8" => "VP8",
        "vp9" => "VP9",
        "av1" => "AV1",
        "amr_nb" => "AMR-NB",
        "amr_wb" => "AMR-WB",
        "aac" => "AAC",
        "mp3" => "MP3",
        "ac3" => "AC-3",
        "eac3" => "E-AC-3",
        "opus" => "Opus",
        "vorbis" => "Vorbis",
        "flac" => "FLAC",
        "wmav1" or "wmav2" or "wmapro" => "WMA",
        _ when codec.StartsWith("pcm_", StringComparison.Ordinal) => "PCM",
        _ => codec.ToUpperInvariant(),
    };
}
