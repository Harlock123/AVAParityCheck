using System.Globalization;

namespace AVAParityCheck.Engine;

/// <summary>The kinds of difference, by the deterministic pattern a pair of values shows.</summary>
public static class DiffKinds
{
    public const string Rounding = "rounding";
    public const string Whitespace = "whitespace";
    public const string Case = "case";
    public const string DateFormat = "date_format";
    public const string NumberFormat = "number_format";
    public const string NullVsEmpty = "null_vs_empty";
    public const string SignFlip = "sign_flip";
    public const string ConstantOffset = "constant_offset";
    public const string ValueMapping = "value_mapping";
    public const string Truncation = "truncation";
    public const string Punctuation = "punctuation";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All =
        [Rounding, Whitespace, Case, DateFormat, NumberFormat, Punctuation, NullVsEmpty, SignFlip, ConstantOffset, ValueMapping, Truncation, Other];

    public static string Parse(string kind)
    {
        var k = kind.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
        return All.FirstOrDefault(x => x == k) ?? throw new ArgumentException($"\"{kind}\" isn't a kind of difference. The kinds: {string.Join(", ", All)}.");
    }

    /// <summary>What a kind means, in a sentence.</summary>
    public static string Meaning(string kind) => kind switch
    {
        Rounding => "New has the same number rounded (or cut) to fewer decimal places than Old, or the other way round.",
        Whitespace => "The values differ only in spaces: leading, trailing, or several where one was.",
        Case => "The values differ only in upper and lower case.",
        DateFormat => "The same date (and time), written in another format.",
        NumberFormat => "The same number, written another way (1,234.50 and 1234.5, 12.0 and 12).",
        NullVsEmpty => "One side has NULL where the other has an empty value.",
        SignFlip => "The same number with the opposite sign.",
        ConstantOffset => "New differs from Old by the same amount every time (a number, or a number of days).",
        ValueMapping => "Each Old value has become one particular New value every time: a code mapped to a label, or to another code.",
        Truncation => "One side has the other's text cut short at a fixed length (the column's widest value).",
        Punctuation => "The same letters and digits with other punctuation: (555) 010-1234 and 555-010-1234.",
        _ => "A difference with no pattern the checker recognises: read the examples.",
    };

    /// <summary>What usually causes it in a rebuild, and what to do.</summary>
    public static string Advice(string kind) => kind switch
    {
        Rounding => "Usually a column's type or scale changed (DECIMAL(10,4) became DECIMAL(10,2)), or the new code rounds where the old one didn't. If it's acceptable, give the column a numeric tolerance (set_rule abs_tolerance, half a unit in the last kept place) or accept the kind; if not, fix the new system's scale.",
        Whitespace => "Usually CHAR padding, or the new system trims (or stops trimming). set_rule trim makes it equal if it doesn't matter downstream.",
        Case => "Usually the new system upper-cases (or stops). set_rule ignore_case if downstream doesn't care.",
        DateFormat => "The new system writes dates another way. set_rule date compares them as dates; check whatever reads the output expects the new format.",
        NumberFormat => "Formatting only (thousands separators, trailing zeros, currency signs). Accept the kind, or give a tolerance of 0, if consumers parse the numbers.",
        NullVsEmpty => "One system writes NULL, the other an empty string. set_rule null_equals_empty if they mean the same in this column.",
        SignFlip => "A real defect more often than not: debit and credit swapped, or a reversal posted the wrong way. Look at the examples' rows.",
        ConstantOffset => "Usually a time zone or day boundary (dates a day apart), a fee or base amount added in one system, or an off-by-one. Find the rule in the old system that explains it.",
        ValueMapping => "Usually a code table changed: the new system writes labels (Male) where the old wrote codes (M), or a recode. If the mapping is right, it's a translation to document; else a defect.",
        Truncation => "Usually a column got narrower in the new system (VARCHAR(50) became VARCHAR(20)). Data is lost: widen the column.",
        Punctuation => "The new system formats the value (phone numbers, ids with dashes) or stops formatting it. Accept the kind if consumers don't parse the punctuation.",
        _ => "Look at the examples side by side; if several share a pattern the checker didn't name, describe it to the person.",
    };
}

/// <summary>One differing cell, before and after the column-wide pass that finds offsets and mappings.</summary>
internal sealed class CellDiff(int pair, int column, string key, string oldValue, string newValue)
{
    public int Pair { get; } = pair;
    public int Column { get; } = column;
    public string Key { get; } = key;
    public string Old { get; } = oldValue;
    public string New { get; } = newValue;
    public string Kind { get; set; } = DiffKinds.Other;
    public string Parameter { get; set; } = "";

    /// <summary>For other numbers: the difference, new − old; for other dates: the days between.</summary>
    public decimal? Delta { get; set; }
    public bool DeltaInDays { get; set; }

    /// <summary>For a truncation: which side was cut (New: true) and to how many characters.</summary>
    public (bool New, int Length)? CutTo { get; set; }
}

/// <summary>
/// Puts each difference in a class by a fixed pattern, in a fixed order, so the same data always gives the same
/// classes: null vs empty, whitespace, case, numbers (format, sign, rounding), dates (format), truncation, then
/// column-wide: a constant offset (the same delta at least twice) and a value mapping (an Old value always becoming
/// the same New value), and the rest is other.
/// </summary>
internal static class Classifier
{
    public static void Classify(CellDiff d)
    {
        string a = d.Old, b = d.New;
        if ((Values.IsNullToken(a) && Values.IsBlank(b)) || (Values.IsNullToken(b) && Values.IsBlank(a)))
        {
            d.Kind = DiffKinds.NullVsEmpty;
            d.Parameter = Values.IsNullToken(a) ? "Old NULL, New empty" : "Old empty, New NULL";
            return;
        }
        var ca = Values.Collapse(a);
        var cb = Values.Collapse(b);
        if (ca == cb)
        {
            d.Kind = DiffKinds.Whitespace;
            d.Parameter = a.Trim() != b.Trim() ? "spaces inside" : a.Length > b.Length ? "New trimmed" : "New padded";
            return;
        }
        if (string.Equals(ca, cb, StringComparison.OrdinalIgnoreCase))
        {
            d.Kind = DiffKinds.Case;
            d.Parameter = cb == cb.ToUpperInvariant() ? "New upper case" : cb == cb.ToLowerInvariant() ? "New lower case" : "mixed";
            return;
        }
        var plainA = Values.TryNumber(a, out var na);
        var plainB = Values.TryNumber(b, out var nb);
        if (!(plainA && plainB) && Values.TryLooseNumber(a, out var la) && Values.TryLooseNumber(b, out var lb) && (plainA || plainB || la == lb))
        {
            (na, nb, plainA, plainB) = (la, lb, true, true);
            if (la == lb)
            {
                d.Kind = DiffKinds.NumberFormat;
                d.Parameter = "separators or symbols";
                return;
            }
        }
        if (plainA && plainB)
        {
            Number(d, a, b, na, nb);
            return;
        }
        if (Values.TryDate(a, out var da, out var fa) && Values.TryDate(b, out var db, out var fb))
        {
            if (da == db)
            {
                d.Kind = DiffKinds.DateFormat;
                d.Parameter = $"{fa} → {fb}";
                return;
            }
            if (fa == fb || da.TimeOfDay == db.TimeOfDay)
            {
                d.Delta = (decimal)Math.Round((db - da).TotalDays, 6);
                d.DeltaInDays = true;
            }
            return;
        }
        if (LettersAndDigits(a) is { Length: > 0 } la2 && la2 == LettersAndDigits(b))
        {
            d.Kind = DiffKinds.Punctuation;
            return;
        }
        // Text cut short: at least a few characters kept (M and Male is a code and its label, not a cut). The
        // column-wide pass keeps it only when the cut is at the column's widest value.
        if (b.Length >= MinKept && b.Length < a.Length && a.StartsWith(b, StringComparison.Ordinal))
        {
            d.Kind = DiffKinds.Truncation;
            d.Parameter = $"New cut to {b.Length} characters";
            d.CutTo = (true, b.Length);
            return;
        }
        if (a.Length >= MinKept && a.Length < b.Length && b.StartsWith(a, StringComparison.Ordinal))
        {
            d.Kind = DiffKinds.Truncation;
            d.Parameter = $"Old cut to {a.Length} characters";
            d.CutTo = (false, a.Length);
        }
    }

    private const int MinKept = 4;

    private static string LettersAndDigits(string v) => new(v.Where(char.IsLetterOrDigit).ToArray());

    private static void Number(CellDiff d, string a, string b, decimal na, decimal nb)
    {
        if (na == nb)
        {
            d.Kind = DiffKinds.NumberFormat;
            d.Parameter = "trailing zeros or notation";
            return;
        }
        if (na == -nb)
        {
            d.Kind = DiffKinds.SignFlip;
            return;
        }
        int pa = Values.Places(a), pb = Values.Places(b);
        if (pb < pa && Rounds(na, nb, pb, out var how))
        {
            d.Kind = DiffKinds.Rounding;
            d.Parameter = $"New {how} to {pb} decimal place{(pb == 1 ? "" : "s")}";
            return;
        }
        if (pa < pb && Rounds(nb, na, pa, out how))
        {
            d.Kind = DiffKinds.Rounding;
            d.Parameter = $"Old {how} to {pa} decimal place{(pa == 1 ? "" : "s")}";
            return;
        }
        d.Delta = nb - na;
    }

    private static bool Rounds(decimal full, decimal shorter, int places, out string how)
    {
        how = "rounded";
        if (Math.Round(full, places, MidpointRounding.AwayFromZero) == shorter || Math.Round(full, places, MidpointRounding.ToEven) == shorter) return true;
        how = "cut";
        var factor = (decimal)Math.Pow(10, places);
        return decimal.Truncate(full * factor) / factor == shorter;
    }

    /// <summary>
    /// The column-wide pass over what's still "other": the same delta at least twice in a column is a constant offset;
    /// an Old value that always becomes the same New value (seen at least twice) is a value mapping.
    /// </summary>
    public static void ColumnWide(IEnumerable<CellDiff> column, ISet<string>? unchanged = null, int? oldWidth = null, int? newWidth = null)
    {
        var all = column.ToList();
        // A cut that isn't at the column's widest value is a shortening (Street and St), not a column that's too narrow.
        foreach (var c in all.Where(c => c.Kind == DiffKinds.Truncation && c.CutTo is { } cut && (cut.New ? newWidth : oldWidth) is { } width && cut.Length != width))
        {
            c.Kind = DiffKinds.Other;
            c.Parameter = "";
        }
        var rest = all.Where(c => c.Kind == DiffKinds.Other).ToList();
        foreach (var group in rest.Where(c => c.Delta is not null).GroupBy(c => (c.Delta!.Value, c.DeltaInDays)).Where(g => g.Count() >= 2))
            foreach (var c in group)
            {
                c.Kind = DiffKinds.ConstantOffset;
                c.Parameter = c.DeltaInDays ? $"{Values.Signed(c.Delta!.Value)} day{(Math.Abs(c.Delta!.Value) == 1 ? "" : "s")}" : Values.Signed(c.Delta!.Value);
            }
        rest = rest.Where(c => c.Kind == DiffKinds.Other).ToList();
        var byOld = rest.GroupBy(c => c.Old, StringComparer.Ordinal).ToList();
        var consistent = byOld.Where(g => g.Select(c => c.New).Distinct(StringComparer.Ordinal).Count() == 1 && unchanged?.Contains(g.Key) != true).ToList();
        // A value that some rows keep and others change isn't a mapping: it must change every time it's compared here.
        var mapped = consistent.Where(g => g.Count() >= 2).ToList();
        if (mapped.Count == 0) return;
        foreach (var g in mapped)
            foreach (var c in g)
            {
                c.Kind = DiffKinds.ValueMapping;
                c.Parameter = "";
            }
    }

    /// <summary>A class's label: "amount: rounding (New rounded to 2 decimal places)".</summary>
    public static string Label(string column, string kind, string parameter) =>
        $"{column}: {kind.Replace('_', ' ')}{(parameter.Length > 0 ? $" ({parameter})" : "")}";

    public static string Format(decimal d) => d.ToString("G29", CultureInfo.InvariantCulture);
}
