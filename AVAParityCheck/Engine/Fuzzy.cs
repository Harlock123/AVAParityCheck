using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AVAParityCheck.Engine;

/// <summary>
/// Character-trigram vectors for rows, adapted from VectorMatchEngine's <c>VectorizationService</c> (its keyed
/// encoding, with no key and no sounds-alike columns, so no ML.NET): each column's value cleaned up by what it holds
/// (<see cref="FieldCleaner"/>), the values joined, normalised (lower case, no accents or punctuation), cut into
/// marker-wrapped trigrams, each trigram hashed into 512 buckets (HMAC-SHA256 under an empty key), counted and
/// L2-normalised (<see cref="SparseVector"/>). Two rows' similarity is their vectors' cosine.
/// </summary>
public static class Vectorizer
{
    public const int Dimensions = 512;
    private const int NgramLength = 3;

    private static readonly Dictionary<string, int> Buckets = new(StringComparer.Ordinal);
    private static readonly Lock BucketLock = new();

    public static SparseVector Row(IReadOnlyList<string> values, IReadOnlyList<FieldKind> kinds)
    {
        var text = new StringBuilder();
        for (var i = 0; i < values.Count; i++)
        {
            var v = FieldCleaner.Clean(i < kinds.Count ? kinds[i] : FieldKind.Text, values[i]);
            if (v.Length == 0) continue;
            if (text.Length > 0) text.Append(' ');
            text.Append(v);
        }
        var vector = new float[Dimensions];
        foreach (var gram in Trigrams(Normalize(text.ToString())))
            vector[Bucket("t|" + gram)]++;
        var length = Math.Sqrt(vector.Sum(x => (double)x * x));
        if (length > 0)
            for (var d = 0; d < vector.Length; d++) vector[d] = (float)(vector[d] / length);
        return SparseVector.FromDense(vector);
    }

    private static int Bucket(string feature)
    {
        lock (BucketLock)
        {
            if (Buckets.TryGetValue(feature, out var b)) return b;
            var hash = HMACSHA256.HashData(Array.Empty<byte>(), Encoding.UTF8.GetBytes(feature));
            b = (int)(BinaryPrimitives.ReadUInt32LittleEndian(hash) % Dimensions);
            if (Buckets.Count < 200_000) Buckets[feature] = b;
            return b;
        }
    }

    /// <summary>Lower case, accents and punctuation dropped, whitespace collapsed.</summary>
    public static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        var space = false;
        foreach (var ch in text.Normalize(NormalizationForm.FormD))
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsWhiteSpace(ch)) { space = sb.Length > 0; continue; }
            if (!char.IsLetterOrDigit(ch)) continue;
            if (space) { sb.Append(' '); space = false; }
            sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    private static IEnumerable<string> Trigrams(string text)
    {
        if (text.Length == 0) yield break;
        var marked = "\u0002" + text + "\u0003";
        for (var i = 0; i + NgramLength <= marked.Length; i++) yield return marked.Substring(i, NgramLength);
    }

    public static FieldKind ParseKind(string kind) => kind.Trim().ToLowerInvariant().Replace(' ', '_') switch
    {
        "text" or "" => FieldKind.Text,
        "name" or "person" or "person_name" => FieldKind.Name,
        "company" => FieldKind.Company,
        "address" => FieldKind.Address,
        "date" or "date_month_first" => FieldKind.DateMonthFirst,
        "date_day_first" => FieldKind.DateDayFirst,
        "phone" => FieldKind.Phone,
        "postal_code" or "zip" => FieldKind.PostalCode,
        "code" or "id" => FieldKind.Code,
        _ => throw new ArgumentException($"\"{kind}\" isn't a kind of column: text, name, company, address, date_month_first, date_day_first, phone, postal_code or code."),
    };
}

/// <summary>Pairs rows with no shared key: every pair scoring at least the threshold, best first, each row used once.</summary>
public static class FuzzyMatcher
{
    public sealed record Match(int Old, int New, double Score);

    public static List<Match> Pair(IReadOnlyList<SparseVector> old, IReadOnlyList<SparseVector> @new, double threshold)
    {
        // An inverted index on Old's buckets: each New row's dot products come from the buckets it shares.
        var postings = new List<(int Row, float Weight)>[Vectorizer.Dimensions];
        for (var r = 0; r < old.Count; r++)
            for (var k = 0; k < old[r].Indices.Length; k++)
                (postings[old[r].Indices[k]] ??= []).Add((r, old[r].Values[k]));
        var candidates = new List<Match>();
        var scores = new double[old.Count];
        var touched = new List<int>();
        for (var n = 0; n < @new.Count; n++)
        {
            var v = @new[n];
            for (var k = 0; k < v.Indices.Length; k++)
                if (postings[v.Indices[k]] is { } list)
                    foreach (var (row, w) in list)
                    {
                        if (scores[row] == 0) touched.Add(row);
                        scores[row] += w * v.Values[k];
                    }
            foreach (var row in touched)
            {
                var s = Math.Min(1, scores[row]);
                if (s >= threshold - 1e-9) candidates.Add(new Match(row, n, Math.Round(s, 6)));
                scores[row] = 0;
            }
            touched.Clear();
        }
        candidates.Sort((a, b) => b.Score != a.Score ? b.Score.CompareTo(a.Score) : a.Old != b.Old ? a.Old.CompareTo(b.Old) : a.New.CompareTo(b.New));
        var usedOld = new bool[old.Count];
        var usedNew = new bool[@new.Count];
        var matches = new List<Match>();
        foreach (var c in candidates)
        {
            if (usedOld[c.Old] || usedNew[c.New]) continue;
            usedOld[c.Old] = usedNew[c.New] = true;
            matches.Add(c);
        }
        matches.Sort((a, b) => a.Old.CompareTo(b.Old));
        return matches;
    }
}
