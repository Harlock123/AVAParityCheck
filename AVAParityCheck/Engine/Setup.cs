namespace AVAParityCheck.Engine;

/// <summary>What a look at both sides suggests: renamed columns, a key, and which columns hold numbers or dates.</summary>
public sealed class SetupSuggestion
{
    public Dictionary<string, string> Mapping { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Keys { get; set; } = [];
    public string KeyReason { get; set; } = "";
    public List<string> FuzzyColumns { get; set; } = [];
    public List<string> NumericColumns { get; } = [];
    public List<string> DateColumns { get; } = [];
    public List<string> Notes { get; } = [];
}

/// <summary>Suggests a check's setup from its two tables (deterministically: the same tables, the same suggestion).</summary>
public static class Setup
{
    public static SetupSuggestion Suggest(TextTable old, TextTable @new, CheckSpec? current = null)
    {
        var s = new SetupSuggestion();
        var mapping = new Dictionary<string, string>(current?.Mapping ?? [], StringComparer.OrdinalIgnoreCase);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in old.Columns)
        {
            var target = mapping.TryGetValue(c, out var m) ? m : c;
            if (@new.IndexOf(target) >= 0) taken.Add(target);
        }
        // Renamed columns: same name but for case, spaces and underscores; else the best by name words, by what the
        // values look like, and by place (the same position in both).
        foreach (var c in old.Columns.Where(c => @new.IndexOf(mapping.TryGetValue(c, out var m) ? m : c) < 0))
        {
            var oi = old.IndexOf(c);
            var oldProfile = Profile(old, oi);
            string? best = null;
            double bestScore = 0;
            foreach (var n in @new.Columns.Where(n => !taken.Contains(n)))
            {
                var ni = @new.IndexOf(n);
                var score = Squash(n) == Squash(c) ? 2 : Math.Max(Math.Max(Words(c, n), oldProfile.Dot(Profile(@new, ni)) * 0.9), ni == oi ? 0.55 : 0);
                if (score > bestScore + 1e-9) { best = n; bestScore = score; }
            }
            if (best != null && bestScore >= 0.5)
            {
                s.Mapping[c] = best;
                taken.Add(best);
            }
        }
        foreach (var (k, v) in mapping) s.Mapping.TryAdd(k, v);

        // Columns paired after the mapping, with each side's values.
        var pairs = old.Columns.Select(c => (Old: c, New: s.Mapping.TryGetValue(c, out var m) ? m : c))
            .Where(p => @new.IndexOf(p.New) >= 0).ToList();
        bool Unique(TextTable t, IReadOnlyList<int> idx) =>
            t.Rows.Count > 0 && t.Rows.All(r => idx.All(i => r[i].Trim().Length > 0))
            && t.Rows.Select(r => string.Join("\u001f", idx.Select(i => r[i].Trim()))).Distinct(StringComparer.Ordinal).Count() == t.Rows.Count;
        static int Preference(string name)
        {
            var n = name.ToLowerInvariant();
            return n == "id" || n.EndsWith("_id") || n.EndsWith("id") ? 0 : n.Contains("key") || n.Contains("number") || n.EndsWith("_no") || n.Contains("code") ? 1 : 2;
        }
        var singles = pairs.Where(p => Unique(old, [old.IndexOf(p.Old)]) && Unique(@new, [@new.IndexOf(p.New)]))
            .OrderBy(p => Preference(p.Old)).ThenBy(p => old.IndexOf(p.Old)).ToList();
        // A key also has to pair rows up: most Old values should turn up in New.
        foreach (var p in singles)
        {
            var oi = old.IndexOf(p.Old);
            var ni = @new.IndexOf(p.New);
            var nv = @new.Rows.Select(r => r[ni].Trim()).ToHashSet(StringComparer.Ordinal);
            var found = old.Rows.Count(r => nv.Contains(r[oi].Trim()));
            // An id-like name needs half its values to meet; any other column nearly all (a phone that changed format isn't a key).
            if (found >= old.Rows.Count * (Preference(p.Old) < 2 ? 0.5 : 0.9))
            {
                s.Keys = [p.Old];
                s.KeyReason = $"{p.Old} is filled and unique on both sides, and {found} of Old's {old.Rows.Count} values are in New.";
                break;
            }
        }
        int Meet(params (string Old, string New)[] cols)
        {
            var ni = cols.Select(c => @new.IndexOf(c.New)).ToList();
            var oi = cols.Select(c => old.IndexOf(c.Old)).ToList();
            var nv = @new.Rows.Select(r => string.Join("\u001f", ni.Select(i => r[i].Trim()))).ToHashSet(StringComparer.Ordinal);
            return old.Rows.Count(r => nv.Contains(string.Join("\u001f", oi.Select(i => r[i].Trim()))));
        }
        if (s.Keys.Count == 0)
        {
            var candidates = pairs.Take(12).ToList();
            for (var i = 0; i < candidates.Count && s.Keys.Count == 0; i++)
                for (var j = i + 1; j < candidates.Count && s.Keys.Count == 0; j++)
                    if (Unique(old, [old.IndexOf(candidates[i].Old), old.IndexOf(candidates[j].Old)]) && Unique(@new, [@new.IndexOf(candidates[i].New), @new.IndexOf(candidates[j].New)])
                        && Meet(candidates[i], candidates[j]) >= old.Rows.Count * 0.9)
                    {
                        s.Keys = [candidates[i].Old, candidates[j].Old];
                        s.KeyReason = $"No column is unique alone; {candidates[i].Old} and {candidates[j].Old} are unique together on both sides. Check that they really identify a row, and that they don't change between the systems.";
                    }
        }
        if (s.Keys.Count == 0)
        {
            s.FuzzyColumns = pairs.Where(p =>
            {
                var oi = old.IndexOf(p.Old);
                var texty = old.Rows.Take(500).Count(r => r[oi].Any(char.IsLetter));
                return texty >= Math.Min(old.Rows.Count, 500) * 0.6;
            }).Select(p => p.Old).Take(4).ToList();
            s.KeyReason = "No column (or pair) is unique on both sides and shared: match rows fuzzily on the columns that describe them" + (s.FuzzyColumns.Count > 0 ? $" ({string.Join(", ", s.FuzzyColumns)})" : "") + ".";
        }

        foreach (var p in pairs)
        {
            var oi = old.IndexOf(p.Old);
            var sample = old.Rows.Take(500).Select(r => r[oi]).Where(v => v.Trim().Length > 0).ToList();
            if (sample.Count == 0) continue;
            if (sample.Count(v => Values.TryLooseNumber(v, out _)) >= sample.Count * 0.9) s.NumericColumns.Add(p.Old);
            else if (sample.Count(v => Values.TryDate(v, out _, out _)) >= sample.Count * 0.9) s.DateColumns.Add(p.Old);
        }
        var onlyNew = @new.Columns.Where(n => !pairs.Any(p => p.New.Equals(n, StringComparison.OrdinalIgnoreCase))).ToList();
        var onlyOld = old.Columns.Where(c => !pairs.Any(p => p.Old.Equals(c, StringComparison.OrdinalIgnoreCase))).ToList();
        if (onlyOld.Count > 0) s.Notes.Add($"Old's {string.Join(", ", onlyOld)} have no partner in New: map them, or ignore them if the new system dropped them on purpose.");
        if (onlyNew.Count > 0) s.Notes.Add($"New's {string.Join(", ", onlyNew)} have no partner in Old: ignore them if they are new on purpose.");
        return s;
    }

    private static string Squash(string name) => new(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>How alike two column names are by their words: provider_name and name share one of two.</summary>
    private static double Words(string a, string b)
    {
        static HashSet<string> Split(string s) => s.ToLowerInvariant().Split(['_', ' ', '-', '.'], StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var (x, y) = (Split(a), Split(b));
        var union = x.Union(y).Count();
        return union == 0 ? 0 : (double)x.Intersect(y).Count() / union;
    }

    /// <summary>What a column's values look like: one trigram vector of its first few hundred values.</summary>
    private static SparseVector Profile(TextTable t, int column) =>
        Vectorizer.Row([string.Join(" ", t.Rows.Take(300).Select(r => r[column]))], [FieldKind.Text]);
}
