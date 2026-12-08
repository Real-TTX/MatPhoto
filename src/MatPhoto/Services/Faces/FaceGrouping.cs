using System.Numerics;

namespace MatPhoto.Services.Faces;

/// <summary>
/// A face as the grouping sees it: its person (if any), its features, whether a person decided about it (then it stays as it is), how sure the detector was and how
/// far its five points lay from a face looking straight ahead (<see cref="FaceEngine.AlignError"/>; null for a face found before it was measured).
/// </summary>
public sealed record GroupFace(long Id, long? PersonId, float[] Embedding, bool Confirmed = false, bool Ignored = false, float Score = 1, float? AlignError = null)
{
    /// <summary>Looking ahead and found surely: it may start a person and counts fully for its centre.</summary>
    public bool Clear => (AlignError ?? 0) <= FaceGrouping.ClearAlignError && Score >= FaceGrouping.ClearScore;
}

/// <summary>A person as the grouping sees it: a name (two named people are never joined) and hidden (never joined at all).</summary>
public sealed record GroupPerson(long Id, bool Named, bool Hidden = false);

/// <summary>
/// What the grouping changes: faces to a person (an existing one, or a new one – a negative number, the same for the faces of one new person), faces that leave
/// their person, and people joined into another (their faces are in <see cref="Assigned"/>).
/// </summary>
public sealed record Grouping(IReadOnlyDictionary<long, long> Assigned, IReadOnlySet<long> Released, IReadOnlyDictionary<long, long> Merged)
{
    public bool IsEmpty => Assigned.Count == 0 && Released.Count == 0 && Merged.Count == 0;
}

/// <summary>
/// Groups faces into people by the centres of the people (the mean of their features, made of length 1) – never by one alike face, which chains two people into
/// one over a face between them:
/// <list type="number">
/// <item>a face that decided nobody and lies far from the centre of its person leaves it (<see cref="Release"/>);</item>
/// <item>a face without a person joins the person whose centre is most alike – <see cref="Join"/> or more, a face turned aside or found unsurely
/// <see cref="JoinUnclear"/> or more – and clearly more alike than to the next person (<see cref="Margin"/>); never a person it is "not";</item>
/// <item>clear faces left over that are alike among themselves (<see cref="Together"/>, at least <see cref="MinFaces"/>) become a new person without a name;</item>
/// <item>people whose centres are alike (<see cref="Merge"/>) become one – never two named ones, never a hidden one, never when a face of one is "not" the other.</item>
/// </list>
/// The numbers suit SFace (OpenCV says two faces of 0.363 or more may be one person); a centre is surer than any face of it, so a person stays one person and the
/// faces of two people do not meet. Tried on a library of 3,000 photos: a person of 386 faces was two women, and a woman was two people – both no more.
/// </summary>
public static class FaceGrouping
{
    /// <summary>A face this alike to the centre of a person is that person.</summary>
    public const float Join = 0.55f;

    /// <summary>A face turned aside, looking down or half hidden (or found unsurely) needs this much: its features are less sure.</summary>
    public const float JoinUnclear = 0.62f;

    /// <summary>The person a face joins is this much more alike than the next.</summary>
    public const float Margin = 0.05f;

    /// <summary>Faces without a person this alike (to the centre of the ones gathered) form a new person.</summary>
    public const float Together = 0.55f;

    /// <summary>A new person needs this many faces.</summary>
    public const int MinFaces = 3;

    /// <summary>People whose centres are this alike are one.</summary>
    public const float Merge = 0.6f;

    /// <summary>A face nobody decided about that is less alike to the centre of its person leaves it.</summary>
    public const float Release = 0.45f;

    /// <summary>A face whose five points lie this far from the template (pixels of 112) or less looks ahead.</summary>
    public const float ClearAlignError = 8f;

    /// <summary>A face the detector is this sure of or more is clear.</summary>
    public const float ClearScore = 0.86f;

    /// <summary>
    /// The revision of the grouping: a higher one makes the worker look at the faces of before once more (their align error) and group the people without a decision
    /// anew (<see cref="FaceWorker"/>).
    /// </summary>
    public const int Revision = 2;

    /// <summary>The people of all faces: what changes (<see cref="Grouping"/>).</summary>
    public static Grouping Group(IReadOnlyList<GroupFace> all, IReadOnlyCollection<GroupPerson> people, IReadOnlySet<(long FaceId, long PersonId)> rejected)
    {
        var info = people.ToDictionary(p => p.Id);
        var label = all.Select(f => f.Ignored ? null : f.PersonId).ToArray();
        var centres = new Centres(all, label);

        // 1. faces far from the centre of their person leave it
        for (var i = 0; i < all.Count; i++)
        {
            if (label[i] is { } p && !all[i].Confirmed && Dot(all[i].Embedding, centres.Of(p)) < Release)
            {
                centres.Remove(i, p);
                label[i] = null;
            }
        }

        // 2. faces without a person join the person most alike, the clear ones first
        JoinAll(all, label, centres, info, rejected);

        // 3. new people of the clear faces left over, by the mean likeness of every face to every face (average linkage: the sum of the features of a gathering
        // dotted with a face, divided by its number) – never by the centre made of length 1, which lies nearer to every face of it than they lie to each other
        // and so would join two people: each face joins the gathering it is most alike to on average, then the gatherings most alike on average join
        var gatherings = new List<(List<int> Faces, float[] Sum)>();
        foreach (var i in Enumerable.Range(0, all.Count).Where(i => label[i] is null && Free(all[i]) && all[i].Clear).OrderByDescending(i => all[i].Score).ThenBy(i => all[i].Id))
        {
            var best = -1;
            var bestSimilarity = Together;
            for (var g = 0; g < gatherings.Count; g++)
            {
                var similarity = Dot(all[i].Embedding, gatherings[g].Sum) / gatherings[g].Faces.Count;
                if (similarity >= bestSimilarity)
                {
                    bestSimilarity = similarity;
                    best = g;
                }
            }

            if (best < 0)
            {
                gatherings.Add(([i], (float[])all[i].Embedding.Clone()));
            }
            else
            {
                gatherings[best].Faces.Add(i);
                Add(gatherings[best].Sum, all[i].Embedding, 1);
            }
        }

        for (;;)
        {
            var (ba, bb, bs) = (-1, -1, Together);
            // a face alone found no gathering alike enough above: only gatherings of two or more join (and the number of pairs stays small)
            for (var a = 0; a < gatherings.Count; a++)
            {
                for (var b = a + 1; b < gatherings.Count; b++)
                {
                    if (gatherings[a].Faces.Count < 2 || gatherings[b].Faces.Count < 2)
                    {
                        continue;
                    }

                    var similarity = Dot(gatherings[a].Sum, gatherings[b].Sum) / (gatherings[a].Faces.Count * gatherings[b].Faces.Count);
                    if (similarity >= bs)
                    {
                        (ba, bb, bs) = (a, b, similarity);
                    }
                }
            }

            if (ba < 0)
            {
                break;
            }

            gatherings[ba].Faces.AddRange(gatherings[bb].Faces);
            Add(gatherings[ba].Sum, gatherings[bb].Sum, 1);
            gatherings.RemoveAt(bb);
        }

        var next = -1L;
        foreach (var gathering in gatherings.Where(g => g.Faces.Count >= MinFaces))
        {
            var created = next--;
            info[created] = new GroupPerson(created, false);
            foreach (var i in gathering.Faces)
            {
                label[i] = created;
                centres.Add(i, created);
            }
        }

        // the faces left (the unclear ones too) may join the new people
        if (next < -1)
        {
            JoinAll(all, label, centres, info, rejected);
        }

        // 4. people alike become one: the most alike first; a named person stays, else one that was there before (its address stays), else the larger one
        bool Stays(long a, long b) => Named(info, a) != Named(info, b) ? Named(info, a) : (a > 0) != (b > 0) ? a > 0 : centres.Count(a) >= centres.Count(b);
        var merged = new Dictionary<long, long>();
        var facesOf = new Dictionary<long, HashSet<long>>();
        for (var i = 0; i < all.Count; i++)
        {
            if (label[i] is { } p)
            {
                (facesOf.TryGetValue(p, out var set) ? set : facesOf[p] = []).Add(all[i].Id);
            }
        }

        for (;;)
        {
            var ids = centres.People.Where(p => !(info.TryGetValue(p, out var x) && x.Hidden)).ToList();
            (long A, long B, float Similarity) best = (0, 0, Merge);
            for (var a = 0; a < ids.Count; a++)
            {
                for (var b = a + 1; b < ids.Count; b++)
                {
                    if (Named(info, ids[a]) && Named(info, ids[b]))
                    {
                        continue;
                    }

                    var similarity = Dot(centres.Of(ids[a]), centres.Of(ids[b]));
                    if (similarity >= best.Similarity && !Conflict(ids[a], ids[b], facesOf, rejected))
                    {
                        best = (ids[a], ids[b], similarity);
                    }
                }
            }

            if (best.A == 0)
            {
                break;
            }

            var (keep, gone) = Stays(best.A, best.B) ? (best.A, best.B) : (best.B, best.A);
            for (var i = 0; i < all.Count; i++)
            {
                if (label[i] == gone)
                {
                    centres.Remove(i, gone);
                    label[i] = keep;
                    centres.Add(i, keep);
                }
            }

            facesOf[keep].UnionWith(facesOf[gone]);
            facesOf.Remove(gone);
            foreach (var (from, to) in merged.Where(m => m.Value == gone).ToList())
            {
                merged[from] = keep;
            }

            if (gone > 0)
            {
                merged[gone] = keep;
            }
        }

        // what changed
        var assigned = new Dictionary<long, long>();
        var released = new HashSet<long>();
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].Ignored || label[i] == all[i].PersonId)
            {
                continue;
            }

            if (label[i] is { } p)
            {
                assigned[all[i].Id] = p;
            }
            else
            {
                released.Add(all[i].Id);
            }
        }

        return new Grouping(assigned, released, merged);
    }

    /// <summary>Every face without a person joins the person whose centre is most alike (the clear faces first), when it is alike enough and clearly the one.</summary>
    private static void JoinAll(IReadOnlyList<GroupFace> all, long?[] label, Centres centres, Dictionary<long, GroupPerson> info, IReadOnlySet<(long, long)> rejected)
    {
        foreach (var i in Enumerable.Range(0, all.Count).Where(i => label[i] is null && Free(all[i])).OrderByDescending(i => all[i].Clear).ThenBy(i => all[i].Id))
        {
            long? bestPerson = null;
            var best = float.MinValue;
            var second = float.MinValue;
            foreach (var p in centres.People)
            {
                if (rejected.Contains((all[i].Id, p)))
                {
                    continue;
                }

                var similarity = Dot(all[i].Embedding, centres.Of(p));
                if (similarity > best)
                {
                    second = best;
                    best = similarity;
                    bestPerson = p;
                }
                else if (similarity > second)
                {
                    second = similarity;
                }
            }

            if (bestPerson is { } found && best >= (all[i].Clear ? Join : JoinUnclear) && best - second >= Margin)
            {
                label[i] = found;
                centres.Add(i, found);
            }
        }
    }

    /// <summary>A face the grouping may give a person: not forgotten, not put somewhere by a person.</summary>
    private static bool Free(GroupFace face) => !face.Ignored && !face.Confirmed;

    private static bool Named(Dictionary<long, GroupPerson> info, long person) => info.TryGetValue(person, out var p) && p.Named;

    /// <summary>A face of one of the two people is "not" the other.</summary>
    private static bool Conflict(long a, long b, Dictionary<long, HashSet<long>> facesOf, IReadOnlySet<(long FaceId, long PersonId)> rejected)
        => facesOf.GetValueOrDefault(a)?.Any(f => rejected.Contains((f, b))) == true || facesOf.GetValueOrDefault(b)?.Any(f => rejected.Contains((f, a))) == true;

    /// <summary>The weight of a face in the centre of its person: one put there by a person counts double, one turned aside little.</summary>
    private static float Weight(GroupFace face) => face.Confirmed ? 2f : face.Clear ? 1f : 0.3f;

    private static void Add(float[] sum, float[] vector, float weight)
    {
        for (var n = 0; n < sum.Length && n < vector.Length; n++)
        {
            sum[n] += vector[n] * weight;
        }
    }

    private static float Length(float[] vector) => MathF.Max(MathF.Sqrt(Dot(vector, vector)), 1e-9f);

    /// <summary>The weighted sums of the features of every person; the centre is the sum made of length 1.</summary>
    private sealed class Centres
    {
        private readonly IReadOnlyList<GroupFace> _faces;
        private readonly Dictionary<long, float[]> _sums = [];
        private readonly Dictionary<long, int> _counts = [];
        private readonly Dictionary<long, float[]> _centres = [];

        public Centres(IReadOnlyList<GroupFace> faces, long?[] label)
        {
            _faces = faces;
            for (var i = 0; i < faces.Count; i++)
            {
                if (label[i] is { } p)
                {
                    Add(i, p);
                }
            }
        }

        public IEnumerable<long> People => _counts.Where(c => c.Value > 0).Select(c => c.Key);

        public int Count(long person) => _counts.GetValueOrDefault(person);

        public void Add(int face, long person)
        {
            var sum = _sums.TryGetValue(person, out var s) ? s : _sums[person] = new float[_faces[face].Embedding.Length];
            FaceGrouping.Add(sum, _faces[face].Embedding, Weight(_faces[face]));
            _counts[person] = _counts.GetValueOrDefault(person) + 1;
            _centres.Remove(person);
        }

        public void Remove(int face, long person)
        {
            FaceGrouping.Add(_sums[person], _faces[face].Embedding, -Weight(_faces[face]));
            _counts[person]--;
            _centres.Remove(person);
        }

        public float[] Of(long person)
        {
            if (!_centres.TryGetValue(person, out var centre))
            {
                var sum = _sums[person];
                var length = Length(sum);
                centre = sum.Select(v => v / length).ToArray();
                _centres[person] = centre;
            }

            return centre;
        }
    }

    /// <summary>The dot product of two vectors of length 1: their cosine.</summary>
    public static float Dot(float[] a, float[] b)
    {
        var n = Math.Min(a.Length, b.Length);
        var sum = Vector<float>.Zero;
        var i = 0;
        for (; i <= n - Vector<float>.Count; i += Vector<float>.Count)
        {
            sum += new Vector<float>(a, i) * new Vector<float>(b, i);
        }

        var result = Vector.Dot(sum, Vector<float>.One);
        for (; i < n; i++)
        {
            result += a[i] * b[i];
        }

        return result;
    }
}
