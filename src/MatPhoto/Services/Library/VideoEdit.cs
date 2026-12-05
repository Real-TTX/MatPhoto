using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MatPhoto.Services.Library;

/// <summary>
/// What a person set on a video (the four video properties of the XMP sidecar, ThixPhoto's docs/FORMAT.md "Videos"): the range shown, the cover picture and
/// whether the sound is removed. The turn and the mirror live in <see cref="DevelopSettings.Rotation"/> / <see cref="DevelopSettings.FlipHorizontal"/>, as for
/// photos. Times are integer milliseconds from the first frame a player shows (the container's start time does not count). The reading rules are ThixPhoto's
/// (<c>ThixPhoto.Core.Models.VideoEdit</c>): the same inputs give the same range and the same poster in both apps (the tests share their table).
/// </summary>
public sealed record VideoEdit
{
    /// <summary>Below this a range counts as none (both ends are ignored), and a change that makes one is refused.</summary>
    public const int MinRangeMs = 100;

    /// <summary>A value above a day counts as absent (the strict reader of the sidecar; the API refuses it).</summary>
    public const int MaxMs = 86_400_000;

    public static readonly VideoEdit Empty = new();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Anfang (0: from the first frame).</summary>
    public int TrimStartMs { get; init; }

    /// <summary>Ende, exclusive (null: to the end of the video).</summary>
    public int? TrimEndMs { get; init; }

    /// <summary>Titelbild (null: automatic, <see cref="PosterMs"/>).</summary>
    public int? PosterTimeMs { get; init; }

    /// <summary>Ton entfernt.</summary>
    public bool Mute { get; init; }

    [JsonIgnore]
    public bool IsDefault => this == Empty;

    /// <summary>
    /// The range shown (reading rules 1 and 2): an end at or behind the duration means the duration, and a range shorter than <see cref="MinRangeMs"/> counts as
    /// none. A duration of 0 (not known) leaves the end open: <see cref="int.MaxValue"/>.
    /// </summary>
    public (int StartMs, int EndMs) Range(int durationMs)
    {
        var duration = durationMs > 0 ? durationMs : int.MaxValue;
        var end = TrimEndMs is { } trimEnd && trimEnd < duration ? trimEnd : duration;
        var start = Math.Max(0, TrimStartMs);
        return end - start < MinRangeMs ? (0, duration) : (start, end);
    }

    /// <summary>
    /// Whether the range shown is less than the whole video (a link then gets the edited render, never the whole file). With the duration not known (a WebM
    /// without one) an end set counts: it may cut what follows.
    /// </summary>
    public bool Trims(int durationMs)
    {
        var (start, end) = Range(durationMs);
        return start > 0 || end < (durationMs > 0 ? durationMs : int.MaxValue);
    }

    /// <summary>
    /// The poster that counts (reading rule 3): <see cref="PosterTimeMs"/> inside the range, else 1 s after the start when the range is longer than 2 s, else the
    /// start – untrimmed this is the rule of the tile of an unedited video (<see cref="VideoTools.FrameAsync"/>).
    /// </summary>
    public int PosterMs(int durationMs)
    {
        var (start, end) = Range(durationMs);
        if (PosterTimeMs is { } poster && poster >= start && poster < end)
        {
            return poster;
        }

        return (long)end - start > 2000 ? start + 1000 : start;
    }

    /// <summary>The length shown in milliseconds (the grid's badge); null when the duration is not known.</summary>
    public int? Length(int? durationMs)
    {
        if (durationMs is not > 0)
        {
            return durationMs;
        }

        var (start, end) = Range(durationMs.Value);
        return end - start;
    }

    /// <summary>The JSON of <see cref="Media.VideoEdit"/>; null when nothing is set.</summary>
    public string? ToJson() => IsDefault ? null : JsonSerializer.Serialize(this, Json);

    public static VideoEdit FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Empty;
        }

        try
        {
            return JsonSerializer.Deserialize<VideoEdit>(json, Json) ?? Empty;
        }
        catch (JsonException)
        {
            return Empty;
        }
    }

    /// <summary>
    /// The key of the tile and the preview of a video (<c>Media.DevelopHash</c>): SHA-256 of <c>video-1|content|rotation|flip|poster</c>, null when it
    /// shows what the tile of the unedited video shows (no turn, no mirror, the automatic poster of the whole video). Mute and a trim that leaves the poster do
    /// not change the picture.
    /// </summary>
    public static string? KeyOf(string contentHash, int rotation, bool flip, VideoEdit edit, int durationMs)
    {
        var quarters = ((rotation % 4) + 4) % 4;
        var poster = edit.PosterMs(durationMs);
        if (quarters == 0 && !flip && poster == Empty.PosterMs(durationMs))
        {
            return null;
        }

        var text = string.Join('|', "video-1", contentHash, quarters.ToString(CultureInfo.InvariantCulture), flip ? "1" : "0", poster.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}

/// <summary>A change of a video as an app or the web sends it (what is left out keeps its value; <c>null</c> clears the end and the poster).</summary>
public sealed record VideoChange(VideoEdit Edit, int Rotation, bool FlipHorizontal);

/// <summary>A change of a video that cannot be taken: what is wrong (in the language of the request; the API's errors are German) and the field.</summary>
public sealed class VideoChangeException(string message, string field) : Exception(message)
{
    public string Field { get; } = field;
}

/// <summary>The merge of a change of a video (the body of <c>PUT …/video</c> and of the edit mode of the web) onto what it has.</summary>
public static class VideoChanges
{
    private static readonly HashSet<string> Names = new(StringComparer.Ordinal) { "trimStartMs", "trimEndMs", "posterTimeMs", "mute", "rotation", "flipHorizontal" };

    /// <summary>
    /// Merges <paramref name="change"/> onto <paramref name="current"/>: a field left out keeps its value; <c>null</c> clears <c>trimEndMs</c> (to the end) and
    /// <c>posterTimeMs</c> (automatic) and is refused for every other field; a field named twice, a value of the wrong kind, a time below 0 or above a day, a turn
    /// outside 0–3 and a range shorter than 0.1 s (checked on the merged edit) are refused with their field (<see cref="VideoChangeException"/>). Unknown fields
    /// are left (a newer client).
    /// </summary>
    public static VideoChange Merge(VideoChange current, JsonElement change)
    {
        if (change.ValueKind != JsonValueKind.Object)
        {
            throw new VideoChangeException(Localization.Text.T("Api.Error.VideoBody"), "video");
        }

        var edit = current.Edit;
        var rotation = current.Rotation;
        var flip = current.FlipHorizontal;
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in change.EnumerateObject())
        {
            string name;
            try
            {
                name = property.Name;
            }
            catch (InvalidOperationException)
            {
                throw new VideoChangeException(Localization.Text.T("Api.Error.VideoName"), "video");
            }

            if (!Names.Contains(name))
            {
                continue;
            }

            if (!named.Add(name))
            {
                throw new VideoChangeException(Localization.Text.T("Api.Error.VideoTwice", name), name);
            }

            var value = property.Value;
            if (value.ValueKind == JsonValueKind.Null)
            {
                edit = name switch
                {
                    "trimEndMs" => edit with { TrimEndMs = null },
                    "posterTimeMs" => edit with { PosterTimeMs = null },
                    _ => throw new VideoChangeException(Localization.Text.T("Api.Error.VideoNull", name), name),
                };
                continue;
            }

            switch (name)
            {
                case "trimStartMs":
                    edit = edit with { TrimStartMs = Time(value, name) };
                    break;
                case "trimEndMs":
                    edit = edit with { TrimEndMs = Time(value, name) };
                    break;
                case "posterTimeMs":
                    edit = edit with { PosterTimeMs = Time(value, name) };
                    break;
                case "mute":
                    edit = edit with { Mute = Bool(value, name) };
                    break;
                case "flipHorizontal":
                    flip = Bool(value, name);
                    break;
                case "rotation":
                    rotation = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var r) && r is >= 0 and <= 3
                        ? r : throw new VideoChangeException(Localization.Text.T("Api.Error.VideoRotation"), name);
                    break;
            }
        }

        if (edit.TrimEndMs is { } end && end < edit.TrimStartMs + VideoEdit.MinRangeMs)
        {
            throw new VideoChangeException(Localization.Text.T("Api.Error.VideoRange"), "trimEndMs");
        }

        return new VideoChange(edit, rotation, flip);
    }

    private static int Time(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var ms) && ms is >= 0 and <= VideoEdit.MaxMs
            ? (int)ms : throw new VideoChangeException(Localization.Text.T("Api.Error.VideoTime", name), name);

    private static bool Bool(JsonElement value, string name) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new VideoChangeException(Localization.Text.T("Api.Error.VideoBool", name), name),
    };
}
