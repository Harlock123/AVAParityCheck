using System.Text.Json;
using System.Text.Json.Serialization;

namespace AVAParityCheck.Engine;

/// <summary>
/// One side of a check, Old or New: a CSV file, a sheet of an .xlsx workbook, a folder of files, or a query on a
/// database (raw SQL, or an AVAQueryBuilder <c>.qry</c> file). Paths are absolute in memory; a <c>.parity</c> file
/// keeps them relative to its own folder (<see cref="SuiteFile"/>).
/// </summary>
public sealed class SideSpec
{
    /// <summary>csv, xlsx, text (line by line), folder, sql or qry. Worked out from the path when left out.</summary>
    [JsonPropertyName("kind")] public string? Kind { get; set; }

    /// <summary>The file or folder (csv, xlsx, folder, qry), or the SQLite file of a sql side.</summary>
    [JsonPropertyName("path")] public string? Path { get; set; }

    /// <summary>An .xlsx side's sheet (default: the first).</summary>
    [JsonPropertyName("sheet")] public string? Sheet { get; set; }

    /// <summary>A sql side's saved connection, by name (AI › Database Connections).</summary>
    [JsonPropertyName("connection")] public string? Connection { get; set; }

    /// <summary>A sql side's engine when it gives a connection string (SQL Server, PostgreSQL or SQLite).</summary>
    [JsonPropertyName("engine")] public string? Engine { get; set; }

    /// <summary>A sql side's connection string, when it isn't a saved connection or a SQLite file. Kept in the file as given.</summary>
    [JsonPropertyName("connection_string")] public string? ConnectionString { get; set; }

    /// <summary>A sql side's SELECT.</summary>
    [JsonPropertyName("sql")] public string? Sql { get; set; }

    [JsonIgnore]
    public string ResolvedKind => (Kind ?? "").Trim().ToLowerInvariant() is { Length: > 0 } k ? k : Guess();

    private string Guess()
    {
        if (!string.IsNullOrWhiteSpace(Sql)) return "sql";
        var ext = System.IO.Path.GetExtension(Path ?? "").ToLowerInvariant();
        return ext switch
        {
            ".xlsx" => "xlsx",
            ".qry" => "qry",
            ".csv" or ".tsv" => "csv",
            _ when Path is { Length: > 0 } && Directory.Exists(Path) => "folder",
            "" when Path is { Length: > 0 } && !File.Exists(Path) => "folder",
            _ => "text",
        };
    }

    /// <summary>A line saying what it is: "csv old/members.csv", "sql on clinic".</summary>
    public string Describe(string? root = null)
    {
        string Rel(string? p) => p is null ? "" : root is null ? p : System.IO.Path.GetRelativePath(root, p).Replace('\\', '/');
        return ResolvedKind switch
        {
            "sql" => $"sql on {(Connection ?? (Path != null ? Rel(Path) : null) ?? (Engine ?? "a database"))}",
            "xlsx" => $"xlsx {Rel(Path)}{(Sheet is { Length: > 0 } s ? $" [{s}]" : "")}",
            var k => $"{k} {Rel(Path)}",
        };
    }

    public SideSpec Clone() => (SideSpec)MemberwiseClone();
}

/// <summary>
/// How two values of a column are compared. A rule with column "*" applies to every column that has no rule of its own.
/// </summary>
public sealed class ColumnRule
{
    /// <summary>The column (its Old name), or "*" for every column.</summary>
    [JsonPropertyName("column")] public string Column { get; set; } = "*";

    /// <summary>Numbers this close count as equal (|old − new| ≤ abs_tolerance).</summary>
    [JsonPropertyName("abs_tolerance"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? AbsTolerance { get; set; }

    /// <summary>Numbers this close relative to the larger count as equal (|old − new| ≤ rel_tolerance × max(|old|, |new|)).</summary>
    [JsonPropertyName("rel_tolerance"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? RelTolerance { get; set; }

    /// <summary>Leading and trailing spaces don't count, and runs of spaces count as one.</summary>
    [JsonPropertyName("trim"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Trim { get; set; }

    /// <summary>Upper and lower case count as the same.</summary>
    [JsonPropertyName("ignore_case"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IgnoreCase { get; set; }

    /// <summary>Values are dates: the same date written another way is equal (2026-03-04, 03/04/2026, 4 Mar 2026).</summary>
    [JsonPropertyName("date"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Date { get; set; }

    /// <summary>NULL and an empty value count as the same.</summary>
    [JsonPropertyName("null_equals_empty"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool NullEqualsEmpty { get; set; }

    public ColumnRule Clone() => (ColumnRule)MemberwiseClone();

    /// <summary>"tolerance 0.01, trim, ignore case".</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (AbsTolerance is { } a) parts.Add($"± {a.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        if (RelTolerance is { } r) parts.Add($"± {(r * 100).ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}%");
        if (Trim) parts.Add("trim");
        if (IgnoreCase) parts.Add("ignore case");
        if (Date) parts.Add("date");
        if (NullEqualsEmpty) parts.Add("null = empty");
        return parts.Count == 0 ? "exact" : string.Join(", ", parts);
    }
}

/// <summary>Matching rows with no shared key: character-trigram vectors and a similarity threshold, one to one.</summary>
public sealed class FuzzySpec
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }

    /// <summary>The (Old) columns the vectors are made from. Empty: every compared column.</summary>
    [JsonPropertyName("columns")] public List<string> Columns { get; set; } = [];

    /// <summary>Pairs scoring at least this (cosine, 0 to 1) may be matched. Default 0.8.</summary>
    [JsonPropertyName("threshold")] public double Threshold { get; set; } = 0.8;

    /// <summary>What some columns hold, cleaned up before they are vectorized (name, date_month_first, phone…).</summary>
    [JsonPropertyName("kinds"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? Kinds { get; set; }

    public FuzzySpec Clone() => new() { Enabled = Enabled, Columns = [.. Columns], Threshold = Threshold, Kinds = Kinds is null ? null : new(Kinds) };
}

/// <summary>One comparison: Old and New, how rows match, which columns go together and how values are compared.</summary>
public sealed class CheckSpec
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";

    [JsonPropertyName("old")] public SideSpec Old { get; set; } = new();

    [JsonPropertyName("new")] public SideSpec New { get; set; } = new();

    /// <summary>The key columns (Old names) that pair rows; several make a composite key. Empty: fuzzy, else by position.</summary>
    [JsonPropertyName("keys")] public List<string> Keys { get; set; } = [];

    /// <summary>Renamed columns: Old name → New name.</summary>
    [JsonPropertyName("mapping")] public Dictionary<string, string> Mapping { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Columns left out of the comparison (by either side's name).</summary>
    [JsonPropertyName("ignored")] public List<string> Ignored { get; set; } = [];

    [JsonPropertyName("rules")] public List<ColumnRule> Rules { get; set; } = [];

    [JsonPropertyName("fuzzy"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FuzzySpec? Fuzzy { get; set; }

    /// <summary>Difference classes that are expected and don't fail the check (whitespace, date_format…).</summary>
    [JsonPropertyName("accept")] public List<string> Accept { get; set; } = [];

    [JsonPropertyName("note"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Note { get; set; }

    [JsonIgnore]
    public string Matching => Keys.Count > 0 ? "key" : Fuzzy is { Enabled: true } ? "fuzzy" : "position";

    public ColumnRule RuleFor(string column) =>
        Rules.FirstOrDefault(r => r.Column.Equals(column, StringComparison.OrdinalIgnoreCase))
        ?? Rules.FirstOrDefault(r => r.Column == "*")
        ?? new ColumnRule { Column = column };

    public CheckSpec Clone() => SuiteFile.Clone(this);
}

/// <summary>A golden-master suite: the checks that must all pass before cutover. Saved as a <c>.parity</c> file.</summary>
public sealed class Suite
{
    [JsonPropertyName("format")] public string Format { get; set; } = SuiteFile.Format;

    [JsonPropertyName("version")] public int Version { get; set; } = 1;

    [JsonPropertyName("checks")] public List<CheckSpec> Checks { get; set; } = [];

    /// <summary>The check being looked at (the window's list, and the agents' default).</summary>
    [JsonPropertyName("selected"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Selected { get; set; }

    public CheckSpec? Find(string? name) =>
        name is null ? null : Checks.FirstOrDefault(c => c.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    public CheckSpec? Current => Find(Selected) ?? Checks.FirstOrDefault();
}

/// <summary>Reading and writing <c>.parity</c> files, and copies.</summary>
public static class SuiteFile
{
    public const string Format = "avaparitycheck.suite";
    public const string Extension = ".parity";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The suite as JSON, paths as they are (for the undo history and comparisons).</summary>
    public static string ToJson(Suite suite) => JsonSerializer.Serialize(suite, Compact);

    public static Suite FromJson(string json)
    {
        var suite = JsonSerializer.Deserialize<Suite>(json) ?? throw new InvalidDataException("That isn't a parity suite.");
        if (suite.Format != Format) throw new InvalidDataException($"That isn't an AVA Parity Check suite (its format is \"{suite.Format}\").");
        foreach (var c in suite.Checks)
            c.Mapping = new Dictionary<string, string>(c.Mapping ?? [], StringComparer.OrdinalIgnoreCase);
        return suite;
    }

    public static Suite Clone(Suite suite) => FromJson(ToJson(suite));

    public static CheckSpec Clone(CheckSpec check)
    {
        var c = JsonSerializer.Deserialize<CheckSpec>(JsonSerializer.Serialize(check, Compact))!;
        c.Mapping = new Dictionary<string, string>(c.Mapping, StringComparer.OrdinalIgnoreCase);
        return c;
    }

    /// <summary>A check's settings as JSON, to tell whether a result still belongs to it.</summary>
    public static string Fingerprint(CheckSpec check) => JsonSerializer.Serialize(check, Compact);

    /// <summary>Reads a .parity file: its relative paths become absolute, against the file's folder.</summary>
    public static Suite Load(string path)
    {
        var suite = FromJson(File.ReadAllText(path));
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Rebase(suite, p => Path.IsPathRooted(p) ? p : Path.GetFullPath(Path.Combine(folder, p)));
        return suite;
    }

    /// <summary>Writes a .parity file, its paths relative to the file's folder (so the suite moves with its data).</summary>
    public static void Save(Suite suite, string path)
    {
        var copy = Clone(suite);
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Rebase(copy, p => Path.IsPathRooted(p) ? Path.GetRelativePath(folder, p).Replace('\\', '/') : p);
        File.WriteAllText(path, JsonSerializer.Serialize(copy, Options));
    }

    private static void Rebase(Suite suite, Func<string, string> move)
    {
        foreach (var c in suite.Checks)
            foreach (var side in new[] { c.Old, c.New })
                if (side.Path is { Length: > 0 } p)
                    side.Path = move(p);
    }
}
