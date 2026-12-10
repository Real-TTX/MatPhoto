using System.Collections.Concurrent;
using ImageMagick;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace MatPhoto.Services.Images;

/// <summary>
/// The image model of the inbox (docs/INBOX-RULES.md, step 4: "ähnlich wie abgelehnte Fotos" and "Inhalt"): Google's SigLIP 2 base (patch 16, 224 px,
/// Apache-2.0, the ONNX of onnx-community/siglip2-base-patch16-224-ONNX) makes 768 numbers of length 1 of a picture and of German or English words in the
/// same space, and says itself how likely a picture shows a word (its sigmoid, <see cref="Probability"/>). Chosen by the test of docs/INBOX-MODEL-TEST.md
/// (10.12.2026) over the first pair (CLIP ViT-B/32 + a multilingual text model), whose "Inhalt" fitted large parts of a library that held none of the word:
/// the picture model in fp16 (the same embeddings as fp32, 0.3 s a photo on ve-docker-2), the text model in q4f16 (cosine 0.996 to fp32), Gemma's
/// SentencePiece. CPU only (ONNX Runtime), loaded at the first use; without its files (<see cref="Files"/>) it is not available and nothing asks it. The text
/// model (about 0.9 GB while it runs) is let go a minute after the last word; the words stay known.
/// </summary>
public sealed class ImageModel : IDisposable
{
    /// <summary>The model and revision an embedding was made by (<c>Media.EmbeddingModel</c>): an embedding of another one is made again.</summary>
    public const string Name = "siglip2-b16-224@dedd1e35";

    public const string VisionFile = "siglip2_b16_224_vision_fp16.onnx";
    public const string TextFile = "siglip2_b16_224_text_q4f16.onnx";
    public const string TokenizerFile = "siglip2_tokenizer.model";

    /// <summary>The files the model needs, in <see cref="Folder"/>.</summary>
    public static readonly string[] Files = [VisionFile, TextFile, TokenizerFile];

    /// <summary>The length of an embedding.</summary>
    public const int Size = 768;

    /// <summary>The side of the picture the model sees (squashed, not cut).</summary>
    public const int Side = 224;

    /// <summary>The tokens of the text model: SigLIP pools the last position, so every text is padded to this length.</summary>
    public const int TextLength = 64;

    /// <summary><c>exp(logit_scale)</c> and <c>logit_bias</c> of google/siglip2-base-patch16-224: the probability that a picture shows a word.</summary>
    public const double LogitScale = 112.68;
    public const double LogitBias = -16.772;

    private static readonly TimeSpan TextIdle = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, float[]> _words = new(StringComparer.Ordinal);
    private InferenceSession? _vision;
    private InferenceSession? _text;
    private Tokenizer? _tokenizer;
    private Timer? _letGo;

    public ImageModel(string folder)
    {
        Folder = folder;
        IsAvailable = Files.All(file => File.Exists(Path.Combine(folder, file)));
    }

    /// <summary>The folder the files are looked for in.</summary>
    public string Folder { get; }

    /// <summary>Every file of the model is there.</summary>
    public bool IsAvailable { get; }

    /// <summary>How likely a picture shows a word, from the cosine of their embeddings (SigLIP's sigmoid).</summary>
    public static double Probability(float cosine) => 1 / (1 + Math.Exp(-(LogitScale * cosine + LogitBias)));

    /// <summary>The embedding of a picture (a JPEG: the preview of the cache): upright, squashed to 224 × 224 (bilinear), values −1 … 1.</summary>
    public float[] Embed(byte[] picture)
    {
        var settings = new MagickReadSettings();
        settings.SetDefine(MagickFormat.Jpeg, "size", "448x448");
        using var image = new MagickImage(picture, settings);
        image.AutoOrient();
        image.FilterType = FilterType.Triangle;
        image.Resize(new MagickGeometry(Side, Side) { IgnoreAspectRatio = true });
        var values = new float[3 * Side * Side];
        using (var pixels = image.GetPixels())
        {
            var data = pixels.ToByteArray(PixelMapping.RGB)!;
            for (var i = 0; i < Side * Side; i++)
            {
                for (var c = 0; c < 3; c++)
                {
                    values[c * Side * Side + i] = (data[i * 3 + c] / 255f - 0.5f) / 0.5f;
                }
            }
        }

        return EmbedPixels(Vision(), values);
    }

    /// <summary>Runs the picture model on CHW values (float32 or, as the fp16 file may want, float16).</summary>
    public static float[] EmbedPixels(InferenceSession vision, float[] values)
    {
        var (name, meta) = vision.InputMetadata.First();
        var shape = new[] { 1, 3, Side, Side };
        NamedOnnxValue input = meta.ElementType == typeof(Float16)
            ? NamedOnnxValue.CreateFromTensor(name, new DenseTensor<Float16>(values.Select(v => (Float16)v).ToArray(), shape))
            : NamedOnnxValue.CreateFromTensor(name, new DenseTensor<float>(values, shape));
        using var results = vision.Run([input]);
        return Normalize(Pooled(results));
    }

    /// <summary>The embedding of words (kept: a rule asks for the same words again and again). Lower-cased, as the test asked them.</summary>
    public float[] EmbedText(string text) => _words.GetOrAdd(text.Trim().ToLowerInvariant(), EmbedTextNow);

    private float[] EmbedTextNow(string text)
    {
        lock (_gate)
        {
            _text ??= new InferenceSession(Path.Combine(Folder, TextFile), Options());
            _tokenizer ??= Tokenizer(Path.Combine(Folder, TokenizerFile));
            var ids = Ids(_tokenizer, text);
            var (name, meta) = _text.InputMetadata.First(input => input.Key == "input_ids");
            NamedOnnxValue input = meta.ElementType == typeof(int)
                ? NamedOnnxValue.CreateFromTensor(name, new DenseTensor<int>(ids, [1, TextLength]))
                : NamedOnnxValue.CreateFromTensor(name, new DenseTensor<long>(ids.Select(i => (long)i).ToArray(), [1, TextLength]));
            using var results = _text.Run([input]);
            var embedding = Normalize(Pooled(results));

            // the text model is large: let go a minute after the last word
            _letGo?.Dispose();
            _letGo = new Timer(_ => LetGoOfText(), null, TextIdle, Timeout.InfiniteTimeSpan);
            return embedding;
        }
    }

    /// <summary>Gemma's SentencePiece, an end token, no start token.</summary>
    public static Tokenizer Tokenizer(string file)
    {
        using var stream = File.OpenRead(file);
        return LlamaTokenizer.Create(stream, addBeginOfSentence: false, addEndOfSentence: true);
    }

    /// <summary>The ids of a text, cut or padded with 0 to <see cref="TextLength"/> (a cut text keeps its end token).</summary>
    public static int[] Ids(Tokenizer tokenizer, string text)
    {
        var ids = tokenizer.EncodeToIds(text).ToList();
        if (ids.Count > TextLength)
        {
            ids = [.. ids.Take(TextLength - 1), ids[^1]];
        }

        var padded = new int[TextLength];
        ids.CopyTo(padded);
        return padded;
    }

    private void LetGoOfText()
    {
        lock (_gate)
        {
            _text?.Dispose();
            _text = null;
            _letGo?.Dispose();
            _letGo = null;
        }
    }

    /// <summary><c>pooler_output</c> (or the first output), float32 or float16.</summary>
    private static float[] Pooled(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results)
    {
        var output = results.FirstOrDefault(r => r.Name == "pooler_output") ?? results.First();
        return output.Value is DenseTensor<Float16> half ? [.. half.Select(v => (float)v)] : [.. output.AsEnumerable<float>()];
    }

    public static float Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length)
        {
            return 0;
        }

        float sum = 0;
        for (var i = 0; i < a.Length; i++)
        {
            sum += a[i] * b[i];
        }

        return sum;
    }

    private InferenceSession Vision()
    {
        lock (_gate)
        {
            return _vision ??= new InferenceSession(Path.Combine(Folder, VisionFile), Options());
        }
    }

    public static Microsoft.ML.OnnxRuntime.SessionOptions Options() => new()
    {
        LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 4, 1, 2),
    };

    private static float[] Normalize(float[] v)
    {
        var norm = MathF.Sqrt(v.Sum(x => x * x));
        return norm == 0 ? v : [.. v.Select(x => x / norm)];
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _letGo?.Dispose();
            _vision?.Dispose();
            _text?.Dispose();
        }
    }
}
