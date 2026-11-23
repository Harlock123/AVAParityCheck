using System.Globalization;
using System.Text;

namespace AVAParityCheck.Engine;

/// <summary>Reading values as numbers, dates and nulls, and comparing two of them under a column's rule.</summary>
public static class Values
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static readonly HashSet<string> NullTokens = new(StringComparer.OrdinalIgnoreCase) { "NULL", "(null)", "\\N", "None", "nil", "<null>" };

    public static bool IsNullToken(string v) => NullTokens.Contains(v.Trim());

    public static bool IsBlank(string v) => v.Trim().Length == 0;

    public static bool Nullish(string v) => IsBlank(v) || IsNullToken(v);

    /// <summary>Trimmed, and every run of white space one space.</summary>
    public static string Collapse(string v)
    {
        var sb = new StringBuilder(v.Length);
        var space = false;
        foreach (var ch in v.AsSpan().Trim())
        {
            if (char.IsWhiteSpace(ch)) { space = true; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>A plain number: 12, -3.50, 1e3 (no thousands separators or currency).</summary>
    public static bool TryNumber(string v, out decimal d)
    {
        v = v.Trim();
        if (v.Length == 0 || v.Length > 40) { d = 0; return false; }
        return decimal.TryParse(v, NumberStyles.Float, Inv, out d);
    }

    /// <summary>A number written any common way: 1,234.50, $12.00, (45.00) for −45, 12 %.</summary>
    public static bool TryLooseNumber(string v, out decimal d)
    {
        if (TryNumber(v, out d)) return true;
        var t = v.Trim();
        if (t.Length == 0 || t.Length > 40) return false;
        var negative = false;
        if (t.StartsWith('(') && t.EndsWith(')')) { negative = true; t = t[1..^1]; }
        t = t.Replace(",", "").Replace(" ", "").Trim('$', '€', '£', '%');
        if (!decimal.TryParse(t, NumberStyles.Float, Inv, out d)) return false;
        if (negative) d = -d;
        return true;
    }

    /// <summary>The number of decimal places a number is written with ("12.50" has 2).</summary>
    public static int Places(string v)
    {
        var t = v.Trim();
        var e = t.IndexOfAny(['e', 'E']);
        if (e >= 0) t = t[..e];
        var dot = t.IndexOf('.');
        return dot < 0 ? 0 : t.Length - dot - 1;
    }

    /// <summary>The date formats recognised, each with the name a difference class shows.</summary>
    private static readonly string[] DateFormats =
    [
        "yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.fff", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.fff",
        "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm:ssZ", "yyyy-MM-ddTHH:mm:ss.fffZ", "yyyy-MM-ddTHH:mm:ss.fffffff",
        "MM/dd/yyyy", "M/d/yyyy", "MM/dd/yyyy HH:mm:ss", "M/d/yyyy H:mm", "M/d/yyyy h:mm:ss tt", "MM/dd/yy", "M/d/yy",
        "yyyy/MM/dd", "yyyyMMdd", "dd-MMM-yyyy", "d-MMM-yyyy", "dd-MMM-yy", "d MMM yyyy", "dd MMM yyyy", "MMM d, yyyy",
        "MMMM d, yyyy", "MMM dd yyyy", "dd.MM.yyyy",
    ];

    /// <summary>A date (or date and time) in one of the common formats; <paramref name="format"/> names the one it was in.</summary>
    public static bool TryDate(string v, out DateTime date, out string format)
    {
        var t = v.Trim();
        format = "";
        date = default;
        if (t.Length is < 6 or > 32) return false;
        if (!t.Any(char.IsDigit)) return false;
        foreach (var f in DateFormats)
            if (DateTime.TryParseExact(t, f, Inv, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out date))
            {
                format = f;
                return true;
            }
        return false;
    }

    /// <summary>Whether <paramref name="a"/> and <paramref name="b"/> count as equal under <paramref name="rule"/>.</summary>
    public static bool Equal(string a, string b, ColumnRule rule)
    {
        if (string.Equals(a, b, StringComparison.Ordinal)) return true;
        if (rule.NullEqualsEmpty && Nullish(a) && Nullish(b)) return true;
        var x = rule.Trim ? Collapse(a) : a;
        var y = rule.Trim ? Collapse(b) : b;
        if (string.Equals(x, y, rule.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return true;
        if ((rule.AbsTolerance is not null || rule.RelTolerance is not null) && TryLooseNumber(a, out var m) && TryLooseNumber(b, out var n))
        {
            var diff = Math.Abs((double)(m - n));
            if (rule.AbsTolerance is { } abs && diff <= abs + 1e-12) return true;
            if (rule.RelTolerance is { } rel && diff <= rel * Math.Max(Math.Abs((double)m), Math.Abs((double)n)) + 1e-12) return true;
        }
        if (rule.Date && TryDate(a, out var d1, out _) && TryDate(b, out var d2, out _) && d1 == d2) return true;
        return false;
    }

    /// <summary>A key value as matching uses it: the column's rule applied (trimmed, folded, a date as yyyy-MM-dd, a number plainly).</summary>
    public static string Canon(string v, ColumnRule rule)
    {
        var t = v.Trim();
        if (rule.NullEqualsEmpty && IsNullToken(t)) return "";
        if (rule.Trim) t = Collapse(t);
        if (rule.IgnoreCase) t = t.ToUpperInvariant();
        if (rule.Date && TryDate(t, out var d, out _)) return d.ToString("yyyy-MM-ddTHH:mm:ss", Inv);
        if (TryNumber(t, out var n)) return n.ToString("G29", Inv) is var s && s.Contains('.') ? s.TrimEnd('0').TrimEnd('.') : s;
        return t;
    }

    /// <summary>A number as a difference class shows it: "+10", "−0.5".</summary>
    public static string Signed(decimal d)
    {
        var s = Math.Abs(d).ToString("G29", Inv);
        if (s.Contains('.')) s = s.TrimEnd('0').TrimEnd('.');
        return (d < 0 ? "-" : "+") + s;
    }
}
