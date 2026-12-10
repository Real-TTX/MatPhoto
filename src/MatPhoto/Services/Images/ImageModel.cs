using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ImageMagick;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MatPhoto.Services.Images;

/// <summary>
/// The image model of the inbox (docs/INBOX-RULES.md, step 4: "ähnlich wie abgelehnte Fotos" and "Inhalt"): CLIP ViT-B/32 of OpenAI (MIT, the int8 ONNX of
/// Xenova/clip-vit-base-patch32) makes 512 numbers of length 1 of a picture, and the multilingual text encoder of sentence-transformers
/// clip-ViT-B-32-multilingual-v1 (Apache-2.0: multilingual DistilBERT, mean of the tokens, a dense 768 → 512 without bias) the 512 numbers of German or
/// English words in the same space. CPU only (ONNX Runtime), loaded at the first use; without its files (<see cref="Files"/>) it is not available and
/// nothing asks it. Chosen by a test (10.12.2026): the int8 picture model stays at a cosine of 0.976 to the full one at a quarter of its size, 0.25 s a
/// picture on two cores of ve-docker-2.
/// </summary>
public sealed class ImageModel : IDisposable
{
    public const string VisionFile = "clip_vit_b32_vision_int8.onnx";
    public const string TextFile = "clip_multilingual_text_quint8.onnx";
    public const string DenseFile = "clip_multilingual_dense.safetensors";
    public const string VocabFile = "clip_multilingual_vocab.txt";

    /// <summary>The files the model needs, in <see cref="Folder"/>.</summary>
    public static readonly string[] Files = [VisionFile, TextFile, DenseFile, VocabFile];

    /// <summary>The length of an embedding.</summary>
    public const int Size = 512;

    private static readonly float[] Mean = [0.48145466f, 0.4578275f, 0.40821073f];
    private static readonly float[] Std = [0.26862954f, 0.26130258f, 0.27577711f];

    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, float[]> _words = new(StringComparer.Ordinal);
    private InferenceSession? _vision;
    private InferenceSession? _text;
    private float[]? _dense;
    private WordPiece? _tokenizer;

    public ImageModel(string folder)
    {
        Folder = folder;
        IsAvailable = Files.All(file => File.Exists(Path.Combine(folder, file)));
    }

    /// <summary>The folder the files are looked for in.</summary>
    public string Folder { get; }

    /// <summary>Every file of the model is there.</summary>
    public bool IsAvailable { get; }

    /// <summary>The embedding of a picture (a JPEG, upright: the preview of the cache): its shortest side 224 (bicubic), the middle 224 × 224, CLIP's mean and deviation.</summary>
    public float[] Embed(byte[] picture)
    {
        using var image = new MagickImage(picture);
        image.AutoOrient();
        var scale = 224.0 / Math.Min(image.Width, image.Height);
        image.FilterType = FilterType.Catrom;
        image.Resize(new MagickGeometry((uint)Math.Max(224, Math.Round(image.Width * scale)), (uint)Math.Max(224, Math.Round(image.Height * scale))) { IgnoreAspectRatio = true });
        image.Crop(new MagickGeometry((int)(image.Width - 224) / 2, (int)(image.Height - 224) / 2, 224, 224));
        image.ResetPage();
        var tensor = new DenseTensor<float>([1, 3, 224, 224]);
        using (var pixels = image.GetPixels())
        {
            var data = pixels.ToByteArray(PixelMapping.RGB)!;
            for (var row = 0; row < 224; row++)
            {
                for (var col = 0; col < 224; col++)
                {
                    var i = (row * 224 + col) * 3;
                    for (var c = 0; c < 3; c++)
                    {
                        tensor[0, c, row, col] = (data[i + c] / 255f - Mean[c]) / Std[c];
                    }
                }
            }
        }

        var vision = Vision();
        using var results = vision.Run([NamedOnnxValue.CreateFromTensor(vision.InputMetadata.Keys.First(), tensor)]);
        var output = results.FirstOrDefault(r => r.Name == "image_embeds") ?? results.First();
        return Normalize([.. output.AsEnumerable<float>()]);
    }

    /// <summary>The embedding of words (kept: a rule asks for the same words again and again).</summary>
    public float[] EmbedText(string text) => _words.GetOrAdd(text.Trim(), EmbedTextNow);

    private float[] EmbedTextNow(string text)
    {
        var (session, dense, tokenizer) = Text();
        var ids = tokenizer.Encode(text, 128);
        var length = ids.Length;
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids.Select(i => (long)i).ToArray(), [1, length])),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(Enumerable.Repeat(1L, length).ToArray(), [1, length])),
        };
        using var results = session.Run(inputs);
        var hidden = results.First().AsTensor<float>();
        var pooled = new float[768];
        for (var t = 0; t < length; t++)
        {
            for (var d = 0; d < 768; d++)
            {
                pooled[d] += hidden[0, t, d] / length;
            }
        }

        var projected = new float[Size];
        for (var o = 0; o < Size; o++)
        {
            float sum = 0;
            for (var d = 0; d < 768; d++)
            {
                sum += dense[o * 768 + d] * pooled[d];
            }

            projected[o] = sum;
        }

        return Normalize(projected);
    }

    public static float Cosine(float[] a, float[] b)
    {
        float sum = 0;
        for (var i = 0; i < a.Length && i < b.Length; i++)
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

    private (InferenceSession, float[], WordPiece) Text()
    {
        lock (_gate)
        {
            _text ??= new InferenceSession(Path.Combine(Folder, TextFile), Options());
            _dense ??= ReadSafetensor(Path.Combine(Folder, DenseFile));
            _tokenizer ??= new WordPiece(File.ReadAllLines(Path.Combine(Folder, VocabFile)));
            return (_text, _dense, _tokenizer);
        }
    }

    private static Microsoft.ML.OnnxRuntime.SessionOptions Options() => new()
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

    /// <summary>The one tensor of a safetensors file (float32): the length of the JSON header, the header, then the data.</summary>
    public static float[] ReadSafetensor(string file)
    {
        var bytes = File.ReadAllBytes(file);
        var headerLength = (int)BitConverter.ToUInt64(bytes, 0);
        using var header = JsonDocument.Parse(Encoding.UTF8.GetString(bytes, 8, headerLength));
        var tensor = header.RootElement.EnumerateObject().First(p => p.Name != "__metadata__").Value;
        var offsets = tensor.GetProperty("data_offsets").EnumerateArray().Select(e => e.GetInt64()).ToArray();
        var count = (int)(offsets[1] - offsets[0]) / 4;
        var values = new float[count];
        Buffer.BlockCopy(bytes, 8 + headerLength + (int)offsets[0], values, 0, count * 4);
        return values;
    }

    public void Dispose()
    {
        _vision?.Dispose();
        _text?.Dispose();
    }
}

/// <summary>BERT's tokenizer (cased, multilingual): split on spaces and punctuation (CJK apart), then WordPiece with <c>##</c>, between [CLS] and [SEP].</summary>
public sealed class WordPiece
{
    private readonly Dictionary<string, int> _vocab = new(StringComparer.Ordinal);

    public WordPiece(string[] lines)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            _vocab.TryAdd(lines[i], i);
        }
    }

    public int[] Encode(string text, int max)
    {
        var ids = new List<int> { _vocab["[CLS]"] };
        foreach (var word in Basic(text))
        {
            ids.AddRange(Pieces(word));
        }

        if (ids.Count > max - 1)
        {
            ids = ids[..(max - 1)];
        }

        ids.Add(_vocab["[SEP]"]);
        return [.. ids];
    }

    private IEnumerable<int> Pieces(string word)
    {
        if (word.Length > 100)
        {
            return [_vocab["[UNK]"]];
        }

        var pieces = new List<int>();
        var start = 0;
        while (start < word.Length)
        {
            var end = word.Length;
            int? found = null;
            while (start < end)
            {
                if (_vocab.TryGetValue((start > 0 ? "##" : string.Empty) + word[start..end], out var id))
                {
                    found = id;
                    break;
                }

                end--;
            }

            if (found is null)
            {
                return [_vocab["[UNK]"]];
            }

            pieces.Add(found.Value);
            start = end;
        }

        return pieces;
    }

    private static IEnumerable<string> Basic(string text)
    {
        var word = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormC))
        {
            if (c == 0 || c == 0xFFFD || (char.IsControl(c) && c is not ('\t' or '\n' or '\r')))
            {
                continue;
            }

            if (char.IsWhiteSpace(c) || IsPunctuation(c) || IsCjk(c))
            {
                if (word.Length > 0)
                {
                    yield return word.ToString();
                    word.Clear();
                }

                if (!char.IsWhiteSpace(c))
                {
                    yield return c.ToString();
                }
            }
            else
            {
                word.Append(c);
            }
        }

        if (word.Length > 0)
        {
            yield return word.ToString();
        }
    }

    private static bool IsPunctuation(char c) =>
        c is (>= '!' and <= '/') or (>= ':' and <= '@') or (>= '[' and <= '`') or (>= '{' and <= '~') || char.GetUnicodeCategory(c) is UnicodeCategory.ConnectorPunctuation
            or UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation
            or UnicodeCategory.FinalQuotePunctuation or UnicodeCategory.OtherPunctuation;

    private static bool IsCjk(char c) => c is (>= '一' and <= '鿿') or (>= '㐀' and <= '䶿') or (>= '豈' and <= '﫿');
}
