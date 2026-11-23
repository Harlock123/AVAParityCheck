using System.Diagnostics;
using System.Text;

namespace AVAParityCheck.Engine;

/// <summary>
/// The comparison: reads both sides, lines up their columns (renames and ignored columns), pairs rows (by key, by
/// fuzzy similarity, or by position), compares each pair's values under the columns' rules, and puts every
/// difference in a class by its pattern. The same inputs always give the same result.
/// </summary>
public sealed class ParityEngine(IConnectionResolver? connections = null)
{
    /// <summary>How many differing rows (and rows on one side only) a result keeps to show.</summary>
    public const int MaxRowsKept = 5000;
    public const int MaxExamples = 5;

    /// <summary>Runs a check. Never throws for bad input: the result's <see cref="CheckResult.Error"/> says what went wrong.</summary>
    public CheckResult Run(CheckSpec check, CancellationToken cancel = default)
    {
        var clock = Stopwatch.StartNew();
        CheckResult result;
        try
        {
            if (check.Old.ResolvedKind == "folder" || check.New.ResolvedKind == "folder")
            {
                if (check.Old.ResolvedKind != check.New.ResolvedKind) throw new ArgumentException("A folder is compared with a folder: make both sides folders.");
                result = Folders.Compare(check, cancel);
            }
            else if (check.Old.ResolvedKind == "text" || check.New.ResolvedKind == "text")
            {
                if (check.Old.ResolvedKind != check.New.ResolvedKind) throw new ArgumentException("A text file is compared with a text file, line by line: make both sides text.");
                foreach (var side in new[] { check.Old, check.New })
                    if (side.Path is null || !File.Exists(side.Path)) throw new FileNotFoundException($"There's no file {side.Path}.");
                result = Lines.Compare(check.Name, check.Old.Path!, check.New.Path!, check);
                result.OldName = check.Old.Describe();
                result.NewName = check.New.Describe();
            }
            else
            {
                var old = Sources.Load(check.Old, connections);
                cancel.ThrowIfCancellationRequested();
                var @new = Sources.Load(check.New, connections);
                cancel.ThrowIfCancellationRequested();
                result = Compare(old, @new, check);
                result.OldName = check.Old.Describe();
                result.NewName = check.New.Describe();
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            result = new CheckResult { Name = check.Name, Error = Explain(e), Matching = check.Matching };
        }
        result.Seconds = Math.Round(clock.Elapsed.TotalSeconds, 2);
        result.Fingerprint = SuiteFile.Fingerprint(check);
        return result;
    }

    public List<CheckResult> RunAll(Suite suite, CancellationToken cancel = default) => suite.Checks.Select(c => Run(c, cancel)).ToList();

    internal static string Explain(Exception e) => e switch
    {
        System.Data.Common.DbException => $"The database said: {e.Message}",
        ArgumentException or InvalidOperationException or IOException or InvalidDataException or FormatException
            or NotSupportedException or UnauthorizedAccessException or KeyNotFoundException => e.Message,
        _ => $"{e.GetType().Name}: {e.Message}",
    };

    /// <summary>Compares two tables under a check's settings.</summary>
    public static CheckResult Compare(TextTable old, TextTable @new, CheckSpec check)
    {
        var result = new CheckResult
        {
            Name = check.Name, OldRows = old.Rows.Count, NewRows = @new.Rows.Count,
            OldColumns = [.. old.Columns], NewColumns = [.. @new.Columns], OldName = old.Name, NewName = @new.Name,
        };
        var ignored = new HashSet<string>(check.Ignored, StringComparer.OrdinalIgnoreCase);

        // Columns: each Old column with its New partner (renamed by the mapping), or on one side only.
        var oldIdx = new List<int>();
        var newIdx = new List<int>();
        var usedNew = new HashSet<int>();
        for (var i = 0; i < old.Columns.Count; i++)
        {
            var name = old.Columns[i];
            if (ignored.Contains(name)) continue;
            var target = check.Mapping.TryGetValue(name, out var mapped) ? mapped : name;
            var j = @new.IndexOf(target);
            if (j < 0 || usedNew.Contains(j) || ignored.Contains(@new.Columns[j]))
            {
                if (mapped != null && j < 0) result.Warnings.Add($"The mapping {name} → {mapped}: New has no column {mapped}.");
                result.ColumnsOnlyOld.Add(name);
                continue;
            }
            oldIdx.Add(i);
            newIdx.Add(j);
            usedNew.Add(j);
            result.Columns.Add(name);
        }
        for (var j = 0; j < @new.Columns.Count; j++)
            if (!usedNew.Contains(j) && !ignored.Contains(@new.Columns[j]))
                result.ColumnsOnlyNew.Add(@new.Columns[j]);
        foreach (var m in check.Mapping.Keys.Where(k => old.IndexOf(k) < 0))
            result.Warnings.Add($"The mapping {m} → {check.Mapping[m]}: Old has no column {m}.");

        var rules = result.Columns.Select(check.RuleFor).ToArray();

        // Rows: pairs of (old row, new row, fuzzy score), and the rows left over.
        var keyCols = new List<int>();
        foreach (var k in check.Keys)
        {
            var at = result.Columns.FindIndex(c => c.Equals(k, StringComparison.OrdinalIgnoreCase));
            if (at < 0)
                throw new ArgumentException(old.IndexOf(k) < 0
                    ? $"The key column {k} isn't in Old. Old's columns: {string.Join(", ", old.Columns)}."
                    : $"The key column {k} has no partner in New (map it, or check it isn't ignored).");
            keyCols.Add(at);
        }
        result.KeyColumns = keyCols.Select(k => result.Columns[k]).ToList();
        string OldKey(int r) => keyCols.Count > 0 ? string.Join(" | ", keyCols.Select(k => old.Rows[r][oldIdx[k]])) : $"row {r + 1}";
        string NewKey(int r) => keyCols.Count > 0 ? string.Join(" | ", keyCols.Select(k => @new.Rows[r][newIdx[k]])) : $"row {r + 1}";

        var pairs = new List<(int O, int N, double? Score)>();
        var leftOld = new List<int>();
        var leftNew = new List<int>();
        if (keyCols.Count > 0)
        {
            result.Matching = "key";
            string Canon(string[] row, List<int> idx) => string.Join("\u001f", keyCols.Select(k => Values.Canon(row[idx[k]], rules[k])));
            var byKey = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
            var dupNew = 0;
            for (var r = 0; r < @new.Rows.Count; r++)
            {
                var key = Canon(@new.Rows[r], newIdx);
                if (!byKey.TryGetValue(key, out var q)) byKey[key] = q = new Queue<int>();
                else dupNew++;
                q.Enqueue(r);
            }
            var seenOld = new HashSet<string>(StringComparer.Ordinal);
            var dupOld = 0;
            for (var r = 0; r < old.Rows.Count; r++)
            {
                var key = Canon(old.Rows[r], oldIdx);
                if (!seenOld.Add(key)) dupOld++;
                if (byKey.TryGetValue(key, out var q) && q.Count > 0) pairs.Add((r, q.Dequeue(), null));
                else leftOld.Add(r);
            }
            leftNew.AddRange(byKey.Values.SelectMany(q => q).Order());
            if (dupOld > 0) result.Warnings.Add($"{dupOld} Old row(s) repeat a key: repeats are paired in order. A fuller key would pair them surely.");
            if (dupNew > 0) result.Warnings.Add($"{dupNew} New row(s) repeat a key: repeats are paired in order.");
        }
        else if (check.Fuzzy is { Enabled: true } fuzzy)
        {
            result.Matching = "fuzzy";
            var cols = fuzzy.Columns.Count == 0 ? Enumerable.Range(0, result.Columns.Count).ToList()
                : fuzzy.Columns.Select(c => result.Columns.FindIndex(x => x.Equals(c, StringComparison.OrdinalIgnoreCase)) is var at && at >= 0 ? at
                    : throw new ArgumentException($"The fuzzy column {c} isn't compared (Old's compared columns: {string.Join(", ", result.Columns)}).")).ToList();
            var kinds = cols.Select(c => fuzzy.Kinds?.FirstOrDefault(k => k.Key.Equals(result.Columns[c], StringComparison.OrdinalIgnoreCase)).Value is { } k ? Vectorizer.ParseKind(k) : FieldKind.Text).ToList();
            var ov = old.Rows.Select(r => Vectorizer.Row(cols.Select(c => r[oldIdx[c]]).ToList(), kinds)).ToList();
            var nv = @new.Rows.Select(r => Vectorizer.Row(cols.Select(c => r[newIdx[c]]).ToList(), kinds)).ToList();
            var matches = FuzzyMatcher.Pair(ov, nv, fuzzy.Threshold);
            pairs.AddRange(matches.Select(m => (m.Old, m.New, (double?)m.Score)));
            var mo = matches.Select(m => m.Old).ToHashSet();
            var mn = matches.Select(m => m.New).ToHashSet();
            leftOld.AddRange(Enumerable.Range(0, old.Rows.Count).Where(r => !mo.Contains(r)));
            leftNew.AddRange(Enumerable.Range(0, @new.Rows.Count).Where(r => !mn.Contains(r)));
        }
        else
        {
            result.Matching = "position";
            var n = Math.Min(old.Rows.Count, @new.Rows.Count);
            for (var r = 0; r < n; r++) pairs.Add((r, r, null));
            leftOld.AddRange(Enumerable.Range(n, old.Rows.Count - n));
            leftNew.AddRange(Enumerable.Range(n, @new.Rows.Count - n));
        }

        string PairKey(int p) => keyCols.Count > 0 ? OldKey(pairs[p].O) : result.Matching == "fuzzy" ? $"row {pairs[p].O + 1} ↔ {pairs[p].N + 1}" : $"row {pairs[p].O + 1}";

        // Values: every differing cell, classified alone, then column by column.
        var diffs = new List<CellDiff>();
        var unchanged = result.Columns.Select(_ => new HashSet<string>(StringComparer.Ordinal)).ToArray();
        for (var p = 0; p < pairs.Count; p++)
        {
            var (o, n, _) = pairs[p];
            var key = PairKey(p);
            for (var c = 0; c < result.Columns.Count; c++)
            {
                var a = old.Rows[o][oldIdx[c]];
                var b = @new.Rows[n][newIdx[c]];
                if (Values.Equal(a, b, rules[c]))
                {
                    if (unchanged[c].Count < 100_000) unchanged[c].Add(a);
                    continue;
                }
                var d = new CellDiff(p, c, key, a, b);
                Classifier.Classify(d);
                diffs.Add(d);
            }
        }
        foreach (var column in diffs.GroupBy(d => d.Column))
        {
            int Widest(TextTable t, int i) => t.Rows.Count == 0 ? 0 : t.Rows.Max(r => r[i].Length);
            Classifier.ColumnWide(column, unchanged[column.Key], Widest(old, oldIdx[column.Key]), Widest(@new, newIdx[column.Key]));
        }

        Tally(result, check, diffs, pairs.Count, p =>
        {
            var (o, n, score) = pairs[p];
            return (PairKey(p),
                oldIdx.Select(i => old.Rows[o][i]).ToArray(), newIdx.Select(i => @new.Rows[n][i]).ToArray(), score);
        });
        result.OnlyOld = leftOld.Count;
        result.OnlyNew = leftNew.Count;
        result.OnlyOldRows = leftOld.Take(MaxRowsKept).Select(r => new RowRef { Key = OldKey(r), Values = old.Rows[r] }).ToList();
        result.OnlyNewRows = leftNew.Take(MaxRowsKept).Select(r => new RowRef { Key = NewKey(r), Values = @new.Rows[r] }).ToList();
        if (result.OldRows == 0 && result.NewRows == 0) result.Warnings.Add("Both sides are empty: there was nothing to compare.");
        return result;
    }

    /// <summary>Counts rows and cells, builds the classes and keeps the differing rows.</summary>
    internal static void Tally(CheckResult result, CheckSpec check, List<CellDiff> diffs, int pairCount, Func<int, (string Key, string[] Old, string[] New, double? Score)> row)
    {
        var accept = new HashSet<string>(check.Accept.Select(DiffKinds.Parse), StringComparer.Ordinal);
        var byPair = diffs.GroupBy(d => d.Pair).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var c in result.Columns) result.ColumnCounts[c] = 0;
        foreach (var d in diffs)
        {
            if (accept.Contains(d.Kind)) result.AcceptedCells++;
            else
            {
                result.DifferingCells++;
                result.ColumnCounts[result.Columns[d.Column]]++;
            }
        }
        for (var p = 0; p < pairCount; p++)
        {
            if (!byPair.TryGetValue(p, out var cells)) { result.Equal++; continue; }
            var real = cells.Where(d => !accept.Contains(d.Kind)).ToList();
            if (real.Count == 0)
            {
                result.Equal++;
                result.AcceptedRows++;
                continue;
            }
            result.Differing++;
            if (result.Rows.Count >= MaxRowsKept) continue;
            var (key, o, n, score) = row(p);
            result.Rows.Add(new RowDiff
            {
                Key = key, Old = o, New = n, Score = score,
                Changed = cells.Select(d => d.Column).Order().ToList(),
                Accepted = cells.Where(d => accept.Contains(d.Kind)).Select(d => d.Column).Order().ToList(),
            });
        }
        var classes = diffs.GroupBy(d => (d.Column, d.Kind, d.Parameter))
            .Select(g =>
            {
                var cls = new DiffClass { Column = result.Columns[g.Key.Column], Kind = g.Key.Kind, Parameter = g.Key.Parameter, Count = g.Count(), Accepted = accept.Contains(g.Key.Kind) };
                cls.Examples.AddRange(g.Take(MaxExamples).Select(d => new Example(d.Key, d.Old, d.New)));
                if (g.Key.Kind == DiffKinds.ValueMapping)
                    cls.Pairs.AddRange(g.GroupBy(d => (d.Old, d.New)).OrderByDescending(x => x.Count()).ThenBy(x => x.Key.Old, StringComparer.Ordinal)
                        .Take(50).Select(x => (x.Key.Old, x.Key.New, x.Count())));
                return (cls, g.Key.Column);
            })
            .OrderBy(x => x.cls.Accepted).ThenByDescending(x => x.cls.Count).ThenBy(x => x.Column).ThenBy(x => x.cls.Kind, StringComparer.Ordinal).ThenBy(x => x.cls.Parameter, StringComparer.Ordinal)
            .Select(x => x.cls).ToList();
        for (var i = 0; i < classes.Count; i++) classes[i].Id = "C" + (i + 1);
        result.Classes = classes;
    }
}

/// <summary>Folders compared file by file: paired by name (and sub-folder), CSV and .xlsx as tables, other text line by line.</summary>
internal static class Folders
{
    public static CheckResult Compare(CheckSpec check, CancellationToken cancel)
    {
        string Need(SideSpec s, string which) =>
            s.Path is { Length: > 0 } p && Directory.Exists(p) ? p : throw new DirectoryNotFoundException($"{which}'s folder {s.Path} doesn't exist.");
        var oldDir = Need(check.Old, "Old");
        var newDir = Need(check.New, "New");
        var cmp = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        Dictionary<string, string> Files(string dir) => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetFileName(f).StartsWith('.'))
            .ToDictionary(f => Path.GetRelativePath(dir, f).Replace('\\', '/'), f => f, StringComparer.OrdinalIgnoreCase);
        var a = Files(oldDir);
        var b = Files(newDir);
        var result = new CheckResult { Name = check.Name, Matching = "folder", OldName = check.Old.Describe(), NewName = check.New.Describe() };
        var allClasses = new List<DiffClass>();
        foreach (var name in a.Keys.Union(b.Keys, StringComparer.OrdinalIgnoreCase).Order(cmp))
        {
            cancel.ThrowIfCancellationRequested();
            if (!b.ContainsKey(name)) { result.Files.Add(new FileResult { Name = name, Status = "old only" }); continue; }
            if (!a.ContainsKey(name)) { result.Files.Add(new FileResult { Name = name, Status = "new only" }); continue; }
            var ext = Path.GetExtension(name).ToLowerInvariant();
            CheckResult sub;
            string mode;
            try
            {
                if (ext is ".csv" or ".tsv" or ".xlsx")
                {
                    mode = "table";
                    var ot = ext == ".xlsx" ? Xlsx.Read(a[name], null) : Csv.Read(a[name]);
                    var nt = ext == ".xlsx" ? Xlsx.Read(b[name], null) : Csv.Read(b[name]);
                    var spec = check.Clone();
                    spec.Name = name;
                    // A file without the key columns is paired some other way: fuzzy if that's on, else by position.
                    if (spec.Keys.Any(k => ot.IndexOf(k) < 0)) spec.Keys = [];
                    sub = ParityEngine.Compare(ot, nt, spec);
                }
                else
                {
                    mode = "lines";
                    sub = Lines.Compare(name, a[name], b[name], check);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                mode = "table";
                sub = new CheckResult { Name = name, Error = ParityEngine.Explain(e) };
            }
            result.Files.Add(new FileResult { Name = name, Mode = mode, Result = sub });
            result.OldRows += sub.OldRows;
            result.NewRows += sub.NewRows;
            result.Equal += sub.Equal;
            result.Differing += sub.Differing;
            result.OnlyOld += sub.OnlyOld;
            result.OnlyNew += sub.OnlyNew;
            result.AcceptedRows += sub.AcceptedRows;
            result.DifferingCells += sub.DifferingCells;
            result.AcceptedCells += sub.AcceptedCells;
            result.ColumnsOnlyOld.AddRange(sub.ColumnsOnlyOld.Select(c => $"{name}:{c}"));
            result.ColumnsOnlyNew.AddRange(sub.ColumnsOnlyNew.Select(c => $"{name}:{c}"));
            foreach (var (c, n) in sub.ColumnCounts) result.ColumnCounts[$"{name}:{c}"] = n;
            result.Warnings.AddRange(sub.Warnings.Select(w => $"{name}: {w}"));
            if (sub.Error != null) result.Warnings.Add($"{name}: {sub.Error}");
            foreach (var cls in sub.Classes)
            {
                var copy = new DiffClass { Column = $"{name}:{cls.Column}", Kind = cls.Kind, Parameter = cls.Parameter, Count = cls.Count, Accepted = cls.Accepted };
                copy.Examples.AddRange(cls.Examples.Select(x => x with { Key = $"{name} · {x.Key}" }));
                copy.Pairs.AddRange(cls.Pairs);
                allClasses.Add(copy);
            }
        }
        if (result.Files.Any(f => f.Result?.Error != null))
            result.Error = $"{result.Files.Count(f => f.Result?.Error != null)} file(s) couldn't be compared: " + string.Join("; ", result.Files.Where(f => f.Result?.Error != null).Select(f => $"{f.Name}: {f.Result!.Error}"));
        allClasses = allClasses.OrderBy(c => c.Accepted).ThenByDescending(c => c.Count).ThenBy(c => c.Column, StringComparer.Ordinal).ThenBy(c => c.Kind, StringComparer.Ordinal).ToList();
        for (var i = 0; i < allClasses.Count; i++) allClasses[i].Id = "C" + (i + 1);
        result.Classes = allClasses;
        return result;
    }
}

/// <summary>Text files compared line by line: the longest common run of lines kept, the changed hunks paired up.</summary>
internal static class Lines
{
    private const long MaxCells = 4_000_000;

    public static CheckResult Compare(string name, string oldPath, string newPath, CheckSpec check)
    {
        var ob = File.ReadAllBytes(oldPath);
        var nb = File.ReadAllBytes(newPath);
        var result = new CheckResult { Name = name, Matching = "lines", Columns = ["line"], OldColumns = ["line"], NewColumns = ["line"] };
        if (ob.Take(8000).Contains((byte)0) || nb.Take(8000).Contains((byte)0))
        {
            // Binary: equal or not, as one row.
            result.OldRows = result.NewRows = 1;
            result.ColumnCounts["line"] = 0;
            if (ob.AsSpan().SequenceEqual(nb)) result.Equal = 1;
            else
            {
                result.Differing = 1;
                result.DifferingCells = 1;
                result.ColumnCounts["line"] = 1;
                result.Rows.Add(new RowDiff { Key = "(binary file)", Old = [$"{ob.Length} bytes"], New = [$"{nb.Length} bytes"], Changed = [0] });
                var cls = new DiffClass { Id = "C1", Column = "line", Kind = DiffKinds.Other, Parameter = "binary files differ", Count = 1 };
                cls.Examples.Add(new Example("(binary file)", $"{ob.Length} bytes", $"{nb.Length} bytes"));
                result.Classes.Add(cls);
            }
            return result;
        }
        var a = Split(Encoding.UTF8.GetString(ob));
        var b = Split(Encoding.UTF8.GetString(nb));
        result.OldRows = a.Length;
        result.NewRows = b.Length;
        var rule = check.RuleFor("line");
        var script = Diff(a, b, rule);
        var pairs = new List<(int O, int N)>();
        var diffs = new List<CellDiff>();
        var leftOld = new List<int>();
        var leftNew = new List<int>();
        var unchanged = new HashSet<string>(StringComparer.Ordinal);
        var i = 0;
        while (i < script.Count)
        {
            if (script[i].Op == '=')
            {
                result.Equal++;
                if (unchanged.Count < 100_000) unchanged.Add(a[script[i].O]);
                i++;
                continue;
            }
            var dels = new List<int>();
            var ins = new List<int>();
            while (i < script.Count && script[i].Op != '=')
            {
                if (script[i].Op == '-') dels.Add(script[i].O); else ins.Add(script[i].N);
                i++;
            }
            var n = Math.Min(dels.Count, ins.Count);
            for (var k = 0; k < n; k++)
            {
                var p = pairs.Count;
                pairs.Add((dels[k], ins[k]));
                var d = new CellDiff(p, 0, $"line {dels[k] + 1}", a[dels[k]], b[ins[k]]);
                Classifier.Classify(d);
                diffs.Add(d);
            }
            leftOld.AddRange(dels.Skip(n));
            leftNew.AddRange(ins.Skip(n));
        }
        Classifier.ColumnWide(diffs, unchanged);
        var equal = result.Equal;
        result.Equal = 0;
        Tally(result, check, diffs, pairs, a, b);
        result.Equal += equal;
        result.OnlyOld = leftOld.Count;
        result.OnlyNew = leftNew.Count;
        result.OnlyOldRows = leftOld.Take(ParityEngine.MaxRowsKept).Select(r => new RowRef { Key = $"line {r + 1}", Values = [a[r]] }).ToList();
        result.OnlyNewRows = leftNew.Take(ParityEngine.MaxRowsKept).Select(r => new RowRef { Key = $"line {r + 1}", Values = [b[r]] }).ToList();
        return result;
    }

    private static void Tally(CheckResult result, CheckSpec check, List<CellDiff> diffs, List<(int O, int N)> pairs, string[] a, string[] b) =>
        ParityEngine.Tally(result, check, diffs, pairs.Count, p => ($"line {pairs[p].O + 1}", [a[pairs[p].O]], [b[pairs[p].N]], null));

    private static string[] Split(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        return lines.Length > 0 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    /// <summary>An edit script: '=' kept, '-' only in Old, '+' only in New, by the longest common subsequence.</summary>
    internal static List<(char Op, int O, int N)> Diff(string[] a, string[] b, ColumnRule rule)
    {
        var script = new List<(char, int, int)>();
        int start = 0, endA = a.Length, endB = b.Length;
        while (start < endA && start < endB && Values.Equal(a[start], b[start], rule)) script.Add(('=', start, start++));
        var tail = new List<(char, int, int)>();
        while (endA > start && endB > start && Values.Equal(a[endA - 1], b[endB - 1], rule)) tail.Add(('=', --endA, --endB));
        int n = endA - start, m = endB - start;
        if ((long)n * m <= MaxCells)
        {
            var lcs = new int[n + 1, m + 1];
            for (var x = n - 1; x >= 0; x--)
                for (var y = m - 1; y >= 0; y--)
                    lcs[x, y] = Values.Equal(a[start + x], b[start + y], rule) ? lcs[x + 1, y + 1] + 1 : Math.Max(lcs[x + 1, y], lcs[x, y + 1]);
            int i = 0, j = 0;
            while (i < n && j < m)
            {
                if (Values.Equal(a[start + i], b[start + j], rule)) { script.Add(('=', start + i, start + j)); i++; j++; }
                else if (lcs[i + 1, j] >= lcs[i, j + 1]) { script.Add(('-', start + i, -1)); i++; }
                else { script.Add(('+', -1, start + j)); j++; }
            }
            for (; i < n; i++) script.Add(('-', start + i, -1));
            for (; j < m; j++) script.Add(('+', -1, start + j));
        }
        else
        {
            // Too big for the table: line by line in order.
            for (var k = 0; k < Math.Max(n, m); k++)
            {
                if (k < n && k < m && Values.Equal(a[start + k], b[start + k], rule)) { script.Add(('=', start + k, start + k)); continue; }
                if (k < n) script.Add(('-', start + k, -1));
                if (k < m) script.Add(('+', -1, start + k));
            }
        }
        tail.Reverse();
        script.AddRange(tail);
        return script;
    }
}
