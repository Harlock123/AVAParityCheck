using System.Globalization;

namespace AVAParityCheck.Engine;

/// <summary>
/// The setup editor's text forms, read and written: lists ("a, b"), the mapping ("old → new, …") and rules, one a line
/// ("monthly_premium: ± 0.05, trim"). What <see cref="ColumnRule.Describe"/> writes reads back the same.
/// </summary>
public static class SetupText
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string List(IEnumerable<string> items) => string.Join(", ", items);

    public static List<string> ParseList(string? text) =>
        (text ?? "").Split([',', '\n', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static string Mapping(IReadOnlyDictionary<string, string> mapping) => string.Join(", ", mapping.Select(m => $"{m.Key} → {m.Value}"));

    public static Dictionary<string, string> ParseMapping(string? text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in (text ?? "").Split([',', '\n', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var bits = part.Split(["→", "->", "=>", "="], 2, StringSplitOptions.TrimEntries);
            if (bits.Length != 2 || bits[0].Length == 0 || bits[1].Length == 0)
                throw new FormatException($"\"{part}\" isn't old → new (or old = new).");
            map[bits[0]] = bits[1];
        }
        return map;
    }

    public static string Rules(IEnumerable<ColumnRule> rules) => string.Join("\n", rules.Select(r => $"{r.Column}: {r.Describe()}"));

    public static List<ColumnRule> ParseRules(string? text)
    {
        var rules = new List<ColumnRule>();
        foreach (var raw in (text ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = raw.IndexOf(':');
            if (colon <= 0) throw new FormatException($"\"{raw}\" isn't column: settings (for example \"amount: ± 0.01, trim\").");
            var rule = new ColumnRule { Column = raw[..colon].Trim() };
            foreach (var setting in raw[(colon + 1)..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var s = setting.ToLowerInvariant().Replace(" ", "");
                if (s is "exact") continue;
                if (s is "trim") rule.Trim = true;
                else if (s is "ignorecase" or "case" or "nocase") rule.IgnoreCase = true;
                else if (s is "date" or "dates") rule.Date = true;
                else if (s is "null=empty" or "null" or "nullequalsempty") rule.NullEqualsEmpty = true;
                else if (Number(s, out var value, out var relative))
                {
                    if (relative) rule.RelTolerance = value;
                    else rule.AbsTolerance = value;
                }
                else throw new FormatException($"\"{setting}\" isn't a rule setting: ± 0.01 (absolute), ± 0.1% (relative), trim, ignore case, date or null = empty.");
            }
            rules.Add(rule);
        }
        return rules;
    }

    private static bool Number(string s, out double value, out bool relative)
    {
        relative = false;
        value = 0;
        foreach (var prefix in new[] { "±", "+-", "abs=", "tolerance", "tol=", "rel=" })
            if (s.StartsWith(prefix, StringComparison.Ordinal))
            {
                if (prefix == "rel=") relative = true;
                s = s[prefix.Length..];
                break;
            }
        if (s.EndsWith('%'))
        {
            relative = true;
            if (!double.TryParse(s[..^1], NumberStyles.Float, Inv, out value)) return false;
            value /= 100;
            return value >= 0;
        }
        return double.TryParse(s, NumberStyles.Float, Inv, out value) && value >= 0;
    }
}
