using ImageMagick;
using ImageMagick.Drawing;
using MatPhoto.Data;
using MatPhoto.Services.Images;
using MatPhoto.Services.Library;

namespace MatPhoto.Tests;

/// <summary>
/// Step 4 of docs/INBOX-RULES.md: the rules "ähnlich wie abgelehnte Fotos" and "Inhalt" (their JSON, the decision against examples and counter-examples with
/// SigLIP 2's thresholds, a word by SigLIP's own probability) with made embeddings, and the image model itself with its files (skipped without them:
/// <c>node scripts/models.js</c>).
/// </summary>
public sealed class ImageModelTests
{
    private static readonly string Models = Path.Combine(AppContext.BaseDirectory, "models");

    /// <summary>A vector of length 1 pointing mostly along <paramref name="axis"/>, a little along <paramref name="other"/>.</summary>
    private static float[] Vector(int axis, int other = -1, float lean = 0)
    {
        var v = new float[ImageModel.Size];
        v[axis] = 1;
        if (other >= 0)
        {
            v[other] = lean;
        }

        var norm = MathF.Sqrt(v.Sum(x => x * x));
        return [.. v.Select(x => x / norm)];
    }

    /// <summary>A vector of length 1 at the cosine <paramref name="cosine"/> to the axis <paramref name="axis"/> (the rest along <paramref name="other"/>).</summary>
    private static float[] At(float cosine, int axis, int other)
    {
        var v = new float[ImageModel.Size];
        v[axis] = cosine;
        v[other] = MathF.Sqrt(1 - cosine * cosine);
        return v;
    }

    private static InboxFacts Photo(float[]? embedding) =>
        new(MediaType.Photo, MediaTraits.None, new DateTime(2026, 12, 1), DateSource.Exif, true, "Imports/x", null, 4000, 3000, embedding);

    [Fact]
    public void The_json_has_similar_and_contents_and_refuses_another_strictness()
    {
        var (rules, error, _) = InboxRules.Parse("""[{"name":"Wegwerf","when":{"similar":"strict","contents":["Zähler","Heizung"]},"then":"discard"}]""");
        Assert.Null(error);
        var rule = Assert.Single(rules!);
        Assert.Equal(("strict", 2, true), (rule.Similar, rule.Contents.Count, rule.NeedsImageModel));
        Assert.Contains("\"similar\": \"strict\"", InboxRules.ToJson(rules!));
        Assert.Contains("\"contents\"", InboxRules.ToJson(rules!));
        Assert.Equal("rules[0].when.similar", InboxRules.Parse("""[{"when":{"similar":"sometimes"},"then":"reject"}]""").Field);
        Assert.Equal("rules[0].when.contents", InboxRules.Parse("""[{"when":{"contents":[""]},"then":"reject"}]""").Field);
        Assert.True(InboxRules.Parse("""[{"when":{"similar":"loose"},"then":"suggest"}]""").Rules![0].HasCondition);
    }

    [Fact]
    public void Similar_needs_an_example_near_enough_and_nearer_than_every_counter_example()
    {
        var receipt = Vector(1);
        var alike = Vector(1, 2, 0.3f);    // cosine 0.958
        var roughly = Vector(1, 2, 0.75f); // cosine 0.800
        var other = Vector(5);
        IReadOnlyList<InboxRule> rules = [new() { Similar = "normal", Then = InboxRuleAction.Discard }];
        var context = new InboxContext([receipt], [], null);

        Assert.Equal(0, InboxRules.Match(rules, Photo(alike), context)?.Index);
        Assert.Null(InboxRules.Match(rules, Photo(roughly), context));        // 0.800 < 0.82
        Assert.NotNull(InboxRules.Match([new() { Similar = "loose" }], Photo(roughly), context)); // ≥ 0.78
        Assert.Null(InboxRules.Match([new() { Similar = "strict" }], Photo(Vector(1, 2, 0.646f)), context)); // 0.840 < 0.86
        Assert.NotNull(InboxRules.Match([new() { Similar = "strict" }], Photo(Vector(1, 2, 0.55f)), context)); // 0.876
        Assert.Null(InboxRules.Match(rules, Photo(other), context));

        // a counter-example nearer than every example: kept
        Assert.Null(InboxRules.Match(rules, Photo(alike), new InboxContext([receipt], [Vector(1, 2, 0.31f)], null)));

        // no examples, no embedding, no context: never
        Assert.Null(InboxRules.Match(rules, Photo(alike), new InboxContext([], [], null)));
        Assert.Null(InboxRules.Match(rules, Photo(null), context));
        Assert.Null(InboxRules.Match(rules, Photo(alike)));

        // the conditions of before still work without a context; a rule of the image model is passed over for the next
        Assert.Equal(1, InboxRules.Match([rules[0], new InboxRule { Aspects = ["landscape"] }], Photo(null))?.Index);
    }

    [Fact]
    public void A_word_fits_by_siglips_own_probability()
    {
        // SigLIP's sigmoid: 0.1 at a cosine of 0.129 (docs/INBOX-MODEL-TEST.md)
        Assert.InRange(ImageModel.Probability(0.129f), 0.09, 0.11);
        Assert.True(ImageModel.Probability(0.3f) > 0.99);
        Assert.True(ImageModel.Probability(0f) < 0.001);

        // "Zähler" along 7, every other word along 9; the pictures at a cosine to "Zähler"
        float[] Words(string text) => text == "zähler" || text == "Zähler" ? Vector(7) : Vector(9);
        IReadOnlyList<InboxRule> rules = [new() { Contents = ["Heizung", "Zähler"], Then = InboxRuleAction.Reject }];
        var context = new InboxContext([], [], Words);
        Assert.NotNull(InboxRules.Match(rules, Photo(At(0.16f, 7, 3)), context));   // p 0.85
        Assert.NotNull(InboxRules.Match(rules, Photo(At(0.135f, 7, 3)), context));  // p 0.17
        Assert.Null(InboxRules.Match(rules, Photo(At(0.12f, 7, 3)), context));      // p 0.04
        Assert.Null(InboxRules.Match(rules, Photo(At(0.16f, 7, 3)), new InboxContext([], [], null)));
        Assert.Contains("Zähler", InboxRules.Reason(rules[0]));
    }

    /// <summary>Gemma's SentencePiece (the model's file): an end token, padded with 0 to 64, a long text cut keeping its end token.</summary>
    [Fact]
    public void The_tokenizer_pads_and_cuts_to_64_with_the_end_token()
    {
        var file = Path.Combine(Models, ImageModel.TokenizerFile);
        if (!File.Exists(file))
        {
            return; // without the files of the model: skipped
        }

        var tokenizer = ImageModel.Tokenizer(file);
        var ids = ImageModel.Ids(tokenizer, "zähler");
        Assert.Equal(ImageModel.TextLength, ids.Length);
        var used = ids.TakeWhile(id => id != 0).ToArray();
        Assert.InRange(used.Length, 2, 6);
        Assert.Equal(1, used[^1]); // Gemma's </s>
        Assert.All(ids.Skip(used.Length), id => Assert.Equal(0, id));

        var cut = ImageModel.Ids(tokenizer, string.Join(' ', Enumerable.Repeat("kassenzettel", 80)));
        Assert.Equal(ImageModel.TextLength, cut.Length);
        Assert.Equal(1, cut[^1]);
    }

    /// <summary>The model itself (its files from <c>node scripts/models.js</c>): two receipts alike, a receipt and a colourful picture not; the word "Kassenzettel" nearer the receipt.</summary>
    [Fact]
    public void The_model_sees_two_receipts_alike_and_reads_german_words()
    {
        using var model = new ImageModel(Models);
        if (!model.IsAvailable)
        {
            return; // without the files of the model (CI downloads none): skipped
        }

        var one = model.Embed(Receipt(0));
        var two = model.Embed(Receipt(1));
        var colours = model.Embed(Plasma());
        Assert.Equal(ImageModel.Size, one.Length);
        Assert.InRange(MathF.Sqrt(one.Sum(x => x * x)), 0.999f, 1.001f);
        Assert.True(ImageModel.Cosine(one, two) > InboxContext.Threshold("strict"), $"two receipts {ImageModel.Cosine(one, two)}");
        Assert.True(ImageModel.Cosine(one, colours) < InboxContext.Threshold("loose"), $"a receipt and colours {ImageModel.Cosine(one, colours)}");
        var word = model.EmbedText("Kassenzettel");
        Assert.True(ImageModel.Cosine(word, one) > ImageModel.Cosine(word, colours));
        Assert.Same(word, model.EmbedText("Kassenzettel"));
    }

    /// <summary>A receipt as a phone photographs it: a light tall paper with lines of text and prices.</summary>
    internal static byte[] Receipt(int seed)
    {
        using var image = new MagickImage(new MagickColor("#faf8f0"), 600, 1500);
        var draw = new Drawables().FillColor(new MagickColor("#3c3c3c")).Rectangle(60, 40, 540, 80).FillColor(new MagickColor("#787878"));
        for (var y = 120; y < 1380; y += 46)
        {
            var width = 200 + ((y * 7 + seed * 53) % 300);
            draw = draw.Rectangle(60, y, 60 + width, y + 14).Rectangle(470, y, 540, y + 14);
        }

        draw.Draw(image);
        image.Format = MagickFormat.Jpeg;
        return image.ToByteArray();
    }

    internal static byte[] Plasma()
    {
        using var image = new MagickImage("plasma:#e08020-#2080e0", 800, 600);
        image.Format = MagickFormat.Jpeg;
        return image.ToByteArray();
    }
}
