using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace MatPhoto.Services.Library;

/// <summary>
/// What ffprobe says about a video. <see cref="Width"/> and <see cref="Height"/> are the size as shown: the shape of a pixel applied (an H.263 phone video of
/// 176 × 144 with pixels of 12:11 is 192 × 144), then the turn of the file; <see cref="CodedWidth"/>/<see cref="CodedHeight"/> are the size of its frames.
/// </summary>
public sealed record VideoInfo(int Width, int Height, int? DurationMs, string? Codec, DateTime? TakenDate, double? Latitude, double? Longitude, string? Make, string? Model)
{
    /// <summary>The demuxer ffprobe took (<c>mov,mp4,m4a,3gp,3g2,mj2</c>, <c>avi</c>, <c>matroska,webm</c>, <c>asf</c>, <c>mpegts</c>).</summary>
    public string Format { get; init; } = string.Empty;

    public bool HasVideo => Codec is not null;

    public int CodedWidth { get; init; }

    public int CodedHeight { get; init; }

    /// <summary>The shape of a pixel (sample aspect ratio), 1:1 when the file says nothing.</summary>
    public int SarNum { get; init; } = 1;

    public int SarDen { get; init; } = 1;

    public bool SquarePixels => SarNum == SarDen;

    /// <summary>The turn of the file (its display matrix or <c>rotate</c>), in degrees as ffprobe says it.</summary>
    public int Rotation { get; init; }

    public string? Profile { get; init; }

    /// <summary>The level as ffprobe gives it (31 for H.264 3.1, 93 for HEVC 3.1); 0 when unknown.</summary>
    public int Level { get; init; }

    public string? PixelFormat { get; init; }

    /// <summary><c>progressive</c>, <c>tt</c>, <c>bb</c>, <c>tb</c>, <c>bt</c> or unknown.</summary>
    public string? FieldOrder { get; init; }

    /// <summary>The tag of the video in its container (<c>avc1</c>, <c>hvc1</c>, <c>hev1</c>).</summary>
    public string? CodecTag { get; init; }

    public double? FrameRate { get; init; }

    public string? AudioCodec { get; init; }

    public string? AudioProfile { get; init; }

    public int AudioChannels { get; init; }

    public int AudioSampleRate { get; init; }

    public bool Interlaced => FieldOrder is "tt" or "bb" or "tb" or "bt";
}

/// <summary>
/// ffmpeg and ffprobe (installed in the image): the facts of a video, a frame for its thumbnail, and the runs of the <see cref="VideoWorker"/>. Without them (a
/// development machine) a video gets the facts MetadataExtractor reads and a thumbnail of its own (<see cref="IsAvailable"/> is false); nothing fails because of it.
/// Every input is read only through the <c>file</c> protocol and only by the demuxers of the containers MatPhoto knows (<see cref="InputArguments"/>): a file
/// that is a playlist or a list of other files (HLS, ffconcat) under the name of a video is refused, so ffmpeg never reads another file than the one it was given.
/// </summary>
public sealed class VideoTools(ILogger<VideoTools> log)
{
    /// <summary>The demuxers an input may be read with: MP4/MOV/3GP, AVI, Matroska/WebM, ASF (WMV), MPEG-TS (MTS).</summary>
    public const string Demuxers = "mov,mp4,m4a,3gp,3g2,mj2,avi,matroska,webm,asf,mpegts";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);
    private readonly Lock _gate = new();
    private bool? _available;
    private (string? Value, bool Known) _encoder;

    /// <summary>
    /// Whether ffprobe and ffmpeg are there: asked once and kept – unless they did not answer in time (a machine busy at the start), then asked again next time
    /// (meanwhile false).
    /// </summary>
    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                if (_available is null && Probe("ffprobe") is { } ffprobe)
                {
                    _available = ffprobe ? Probe("ffmpeg") : false;
                }

                return _available ?? false;
            }
        }
    }

    /// <summary>
    /// The H.264 encoder of the ffmpeg there is: <c>libx264</c> (the image), else <c>libopenh264</c> (an LGPL build on a development machine); null when it has none
    /// (kept like <see cref="IsAvailable"/>).
    /// </summary>
    public string? Encoder
    {
        get
        {
            if (!IsAvailable)
            {
                return null;
            }

            lock (_gate)
            {
                if (!_encoder.Known)
                {
                    _encoder = FindEncoder();
                }

                return _encoder.Value;
            }
        }
    }

    /// <summary>The arguments before a file ffmpeg or ffprobe reads: only the file protocol, only the demuxers of <see cref="Demuxers"/>.</summary>
    public static IEnumerable<string> InputArguments(string file) => ["-protocol_whitelist", "file", "-format_whitelist", Demuxers, "-i", "file:" + file];

    /// <summary>The facts of the video file (null when ffprobe is missing or cannot read it).</summary>
    public async Task<VideoInfo?> InfoAsync(string file, CancellationToken ct)
    {
        if (!IsAvailable)
        {
            return null;
        }

        var run = await RunAsync("ffprobe", ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", .. InputArguments(file)], ct);
        if (run.Code != 0 || run.Output.Length == 0)
        {
            log.LogDebug("ffprobe could not read {File}: {Error}", file, run.LastError);
            return null;
        }

        try
        {
            return Parse(run.Output);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            log.LogDebug(ex, "ffprobe answered something that is not JSON.");
            return null;
        }
    }

    /// <summary>The facts in the JSON of <c>ffprobe -show_format -show_streams</c> (null when it holds neither a video nor a sound).</summary>
    public static VideoInfo? Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var streams = root.TryGetProperty("streams", out var s) && s.ValueKind == JsonValueKind.Array ? s.EnumerateArray().ToList() : [];
        var video = streams.FirstOrDefault(x => Text(x, "codec_type") == "video" && !(x.TryGetProperty("disposition", out var d) && Int(d, "attached_pic") == 1));
        var audio = streams.FirstOrDefault(x => Text(x, "codec_type") == "audio");
        var hasVideo = video.ValueKind == JsonValueKind.Object;
        var hasAudio = audio.ValueKind == JsonValueKind.Object;
        if (!hasVideo && !hasAudio)
        {
            return null;
        }

        int coded = 0, codedHeight = 0, width = 0, height = 0, sarNum = 1, sarDen = 1, rotation = 0;
        if (hasVideo)
        {
            coded = Int(video, "width");
            codedHeight = Int(video, "height");
            if (Ratio(Text(video, "sample_aspect_ratio")) is { } sar && sar.Num > 0 && sar.Den > 0)
            {
                var divisor = (long)System.Numerics.BigInteger.GreatestCommonDivisor(sar.Num, sar.Den);
                (sarNum, sarDen) = ((int)Math.Min(sar.Num / divisor, 65535), (int)Math.Min(sar.Den / divisor, 65535));
            }

            rotation = Rotation(video);
            width = sarNum == sarDen ? coded : (int)Math.Round(coded * (double)sarNum / sarDen);
            height = codedHeight;
            if (rotation is 90 or 270 or -90 or -270)
            {
                (width, height) = (height, width);
            }
        }

        int? duration = null;
        DateTime? taken = null;
        double? lat = null, lon = null;
        string? make = null, model = null;
        var format = string.Empty;
        if (root.TryGetProperty("format", out var f))
        {
            format = Text(f, "format_name") ?? string.Empty;
            if (double.TryParse(Text(f, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and < int.MaxValue / 1000.0)
            {
                duration = (int)Math.Round(seconds * 1000);
            }

            if (f.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
            {
                foreach (var tag in tags.EnumerateObject())
                {
                    var value = tag.Value.ValueKind == JsonValueKind.String ? tag.Value.GetString() : null;
                    switch (tag.Name.ToLowerInvariant())
                    {
                        case "com.apple.quicktime.creationdate" when DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local):
                            taken = local.DateTime;
                            break;
                        case "creation_time" when taken is null && DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc) && utc.Year > 1971:
                            taken = MetadataReader.ToLocal(utc);
                            break;
                        case "location" or "com.apple.quicktime.location.iso6709" or "location-eng" when MetadataReader.ParseIso6709(value) is { } position:
                            (lat, lon) = position;
                            break;
                        case "com.apple.quicktime.make" or "make":
                            make = value;
                            break;
                        case "com.apple.quicktime.model" or "model":
                            model = value;
                            break;
                    }
                }
            }
        }

        double? rate = null;
        if (hasVideo && Ratio(Text(video, "avg_frame_rate")) is { Num: > 0, Den: > 0 } fps)
        {
            rate = Math.Round(fps.Num / (double)fps.Den, 3);
        }

        return new VideoInfo(width, height, duration, hasVideo ? Text(video, "codec_name") : null, taken is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Unspecified) : null,
            lat, lon, make, model)
        {
            Format = format,
            CodedWidth = coded,
            CodedHeight = codedHeight,
            SarNum = sarNum,
            SarDen = sarDen,
            Rotation = rotation,
            Profile = hasVideo ? Known(Text(video, "profile")) : null,
            Level = hasVideo ? Math.Max(0, Int(video, "level")) : 0,
            PixelFormat = hasVideo ? Text(video, "pix_fmt") : null,
            FieldOrder = hasVideo ? Text(video, "field_order") : null,
            CodecTag = hasVideo ? Text(video, "codec_tag_string") : null,
            FrameRate = rate,
            AudioCodec = hasAudio ? Text(audio, "codec_name") : null,
            AudioProfile = hasAudio ? Known(Text(audio, "profile")) : null,
            AudioChannels = hasAudio ? Int(audio, "channels") : 0,
            AudioSampleRate = hasAudio && int.TryParse(Text(audio, "sample_rate"), NumberStyles.None, CultureInfo.InvariantCulture, out var rateHz) ? rateHz : 0,
        };
    }

    /// <summary>
    /// One frame of the video as a JPEG (at one second, or at the start of a shorter video), in the shape it is shown (its pixels made square, turned as the file
    /// says); null when ffmpeg is missing or fails.
    /// </summary>
    public async Task<byte[]?> FrameAsync(string file, int? durationMs, CancellationToken ct, VideoInfo? info = null)
    {
        if (!IsAvailable)
        {
            return null;
        }

        var at = durationMs is > 2000 ? "1" : "0";
        var output = Path.Combine(Path.GetTempPath(), $"matphoto-frame-{Guid.NewGuid():n}.jpg");
        try
        {
            List<string> arguments = ["-hide_banner", "-nostdin", "-loglevel", "error", "-ss", at, .. InputArguments(file), "-frames:v", "1"];
            if (info is { SquarePixels: false })
            {
                arguments.AddRange(["-vf", "scale=w='trunc(iw*sar/2)*2':h=ih,setsar=1"]);
            }

            arguments.AddRange(["-q:v", "3", "-y", output]);
            var run = await RunAsync("ffmpeg", arguments, ct);
            return run.Code == 0 && File.Exists(output) ? await File.ReadAllBytesAsync(output, ct) : null;
        }
        finally
        {
            File.Delete(output);
        }
    }

    /// <summary>The end of a run: the exit code, what it wrote to its output and the last line it wrote as an error.</summary>
    public sealed record Run(int Code, string Output, string? LastError);

    /// <summary>
    /// Runs ffmpeg or ffprobe. <paramref name="timeout"/> (90 s unless given) kills it; <paramref name="background"/> runs it below normal priority (a conversion
    /// in the background must not slow the pages down); <paramref name="line"/> gets every line of its output as it comes (the progress of <c>-progress pipe:1</c>).
    /// A run that takes longer than its time throws <see cref="FfmpegTimeoutException"/>.
    /// </summary>
    public async Task<Run> RunAsync(string tool, IEnumerable<string> arguments, CancellationToken ct, TimeSpan? timeout = null, bool background = false,
        Action<string>? line = null)
    {
        var info = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException($"{tool} did not start.");
        if (background)
        {
            try
            {
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
            {
                // it has ended already, or the system does not let it
            }
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout ?? Timeout);
        var output = new System.Text.StringBuilder();
        string? lastError = null;
        var reading = Task.Run(async () =>
        {
            while (await process.StandardOutput.ReadLineAsync(limit.Token) is { } text)
            {
                if (line is null)
                {
                    output.AppendLine(text);
                }
                else
                {
                    line(text);
                }
            }
        }, CancellationToken.None);
        var errors = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(limit.Token) is { } text)
            {
                if (!string.IsNullOrWhiteSpace(text))
                {
                    lastError = text.Trim();
                }
            }
        }, CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(limit.Token);
            await Task.WhenAll(reading, errors);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // it ended meanwhile
            }

            if (!ct.IsCancellationRequested)
            {
                throw new FfmpegTimeoutException($"{tool} took longer than {(timeout ?? Timeout).TotalMinutes:0.#} minutes.");
            }

            throw;
        }

        return new Run(process.ExitCode, output.ToString(), lastError);
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        } : null;

    private static int Int(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i) ? i
            : int.TryParse(Text(element, name), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

    /// <summary>"unknown" of ffprobe is nothing.</summary>
    private static string? Known(string? value) => value is null or "unknown" ? null : value;

    private static (long Num, long Den)? Ratio(string? text)
    {
        var parts = (text ?? string.Empty).Split(':', '/');
        return parts.Length == 2 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var num)
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var den) ? (num, den) : null;
    }

    private static int Rotation(JsonElement stream)
    {
        if (stream.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty("rotate", out var rotate)
            && int.TryParse(rotate.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var r))
        {
            return r;
        }

        if (stream.TryGetProperty("side_data_list", out var side) && side.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in side.EnumerateArray())
            {
                if (item.TryGetProperty("rotation", out var rotation) && rotation.TryGetInt32(out var value))
                {
                    return value;
                }
            }
        }

        return 0;
    }

    private static bool? Probe(string tool) => Ask(tool, "-version") is { } answer ? answer.Code == 0 : null;

    private static (string? Encoder, bool Known) FindEncoder()
    {
        if (Ask("ffmpeg", "-hide_banner -encoders") is not { } answer)
        {
            return (null, false);
        }

        var text = answer.Output;
        return (text.Contains(" libx264 ", StringComparison.Ordinal) ? "libx264" : text.Contains(" libopenh264 ", StringComparison.Ordinal) ? "libopenh264" : null, true);
    }

    /// <summary>
    /// Runs a tool once and reads all it writes (an output left unread fills its pipe and the tool waits for ever); null when it did not end within 30 s (a
    /// busy machine: asked again next time), the code 127 when it is not there.
    /// </summary>
    private static (int Code, string Output)? Ask(string tool, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(tool, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
            if (process is null)
            {
                return (127, string.Empty);
            }

            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // ended meanwhile
                }

                return null;
            }

            process.WaitForExit();
            Task.WaitAll(output, error);
            return (process.ExitCode, output.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (127, string.Empty);
        }
    }
}

/// <summary>ffmpeg or ffprobe ran longer than it may (its own time ran out, not a storage's): the file is the cause, not the moment.</summary>
public sealed class FfmpegTimeoutException(string message) : Exception(message);
