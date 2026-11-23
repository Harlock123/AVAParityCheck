namespace AVAParityCheck.Data;

/// <summary>
/// The derivations an AVAQueryBuilder query may use, and their SQL: the static part of AVAQueryBuilder's
/// <c>DerivedFieldViewModel</c>, so its <see cref="QueryBuilder"/> runs here unchanged.
/// </summary>
public static class DerivedFieldViewModel
{
    public static readonly List<string> Derivations = new()
    {
        // String
        "UPPER CASE",
        "lower case",
        "Trim",
        "Length",
        "Left N Chars",
        "Right N Chars",
        "Reverse",
        // Date
        "Year Part",
        "Month Part",
        "Day Part",
        "Hour Part",
        "Month Name",
        "Day Name",
        "Date Only",
        "DATEDIFF (Days)",
        "DATEDIFF (Months)",
        "DATEDIFF (Years)",
        "DATEADD (Days)",
        "DATEADD (Months)",
        "DATEADD (Years)",
        // Null handling
        "ISNULL (Default)",
        "COALESCE (Fallback)",
        // Numeric
        "Absolute Value",
        "Round to N Decimals",
        "Ceiling",
        "Floor"
    };

    public static readonly HashSet<string> ParameterRequired = new()
    {
        "Left N Chars",
        "Right N Chars",
        "Round to N Decimals",
        "DATEDIFF (Days)",
        "DATEDIFF (Months)",
        "DATEDIFF (Years)",
        "DATEADD (Days)",
        "DATEADD (Months)",
        "DATEADD (Years)",
        "ISNULL (Default)",
        "COALESCE (Fallback)"
    };

    public static string ToSqlExpression(string field, string derivation, string parameter, DbEngine? engine = null) =>
        Dialect.Derive(engine ?? DbEngine.SqlServer, field, derivation, parameter);
}
