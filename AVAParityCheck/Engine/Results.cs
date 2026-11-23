namespace AVAParityCheck.Engine;

/// <summary>A pair of rows that differ: their key, both rows' compared values, and which columns changed.</summary>
public sealed class RowDiff
{
    public string Key { get; init; } = "";
    public string[] Old { get; init; } = [];
    public string[] New { get; init; } = [];
    /// <summary>Indexes into <see cref="CheckResult.Columns"/> of the cells that differ (accepted ones too).</summary>
    public List<int> Changed { get; init; } = [];
    /// <summary>Of <see cref="Changed"/>, those whose class is accepted.</summary>
    public List<int> Accepted { get; init; } = [];
    /// <summary>The fuzzy match's similarity, 0 to 1 (null when matched by key or position).</summary>
    public double? Score { get; init; }
}

/// <summary>A row on one side only: its key and its values (that side's columns).</summary>
public sealed class RowRef
{
    public string Key { get; init; } = "";
    public string[] Values { get; init; } = [];
}

/// <summary>An example of a difference class: the row's key and the two values.</summary>
public sealed record Example(string Key, string Old, string New);

/// <summary>Differences that share one pattern in one column.</summary>
public sealed class DiffClass
{
    public string Id { get; set; } = "";
    public string Column { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Parameter { get; init; } = "";
    public int Count { get; set; }
    public bool Accepted { get; init; }
    public List<Example> Examples { get; } = [];
    /// <summary>For a value mapping: each Old value and what it became, with how often.</summary>
    public List<(string Old, string New, int Count)> Pairs { get; } = [];

    public string Label => Classifier.Label(Column, Kind, Parameter);
}

/// <summary>A folder check's file: how it paired, and its own result.</summary>
public sealed class FileResult
{
    public string Name { get; init; } = "";
    /// <summary>"both", "old only" or "new only".</summary>
    public string Status { get; init; } = "both";
    /// <summary>"table" (CSV compared as a table) or "lines".</summary>
    public string Mode { get; init; } = "table";
    public CheckResult? Result { get; init; }
}

/// <summary>What a comparison found.</summary>
public sealed class CheckResult
{
    public string Name { get; init; } = "";
    /// <summary>key, fuzzy, position, lines (a text file) or folder.</summary>
    public string Matching { get; set; } = "";
    public string OldName { get; set; } = "";
    public string NewName { get; set; } = "";
    public int OldRows { get; set; }
    public int NewRows { get; set; }
    public int Equal { get; set; }
    public int Differing { get; set; }
    public int OnlyOld { get; set; }
    public int OnlyNew { get; set; }
    /// <summary>Rows that differ only in accepted classes (counted in <see cref="Equal"/>).</summary>
    public int AcceptedRows { get; set; }
    public int DifferingCells { get; set; }
    public int AcceptedCells { get; set; }

    /// <summary>The compared columns, as "old" or "old → new" when renamed.</summary>
    public List<string> Columns { get; set; } = [];
    public List<string> OldColumns { get; set; } = [];
    public List<string> NewColumns { get; set; } = [];
    public List<string> ColumnsOnlyOld { get; set; } = [];
    public List<string> ColumnsOnlyNew { get; set; } = [];
    public List<string> KeyColumns { get; set; } = [];

    /// <summary>Differing (unaccepted) cells per compared column.</summary>
    public Dictionary<string, int> ColumnCounts { get; set; } = [];
    public List<DiffClass> Classes { get; set; } = [];
    public List<RowDiff> Rows { get; set; } = [];
    public List<RowRef> OnlyOldRows { get; set; } = [];
    public List<RowRef> OnlyNewRows { get; set; } = [];
    public List<FileResult> Files { get; set; } = [];
    public List<string> Warnings { get; set; } = [];

    /// <summary>Why it couldn't run (a file missing, a database refusing), or null.</summary>
    public string? Error { get; set; }
    public double Seconds { get; set; }
    public DateTime RanAt { get; set; } = DateTime.Now;

    /// <summary>The check's settings when it ran (<see cref="SuiteFile.Fingerprint"/>), to tell a stale result.</summary>
    public string Fingerprint { get; set; } = "";

    public int FilesOnlyOld => Files.Count(f => f.Status == "old only");
    public int FilesOnlyNew => Files.Count(f => f.Status == "new only");

    public bool Pass => Error is null && Differing == 0 && OnlyOld == 0 && OnlyNew == 0
                        && ColumnsOnlyOld.Count == 0 && ColumnsOnlyNew.Count == 0 && FilesOnlyOld == 0 && FilesOnlyNew == 0;

    public string Verdict => Error != null ? "ERROR" : Pass ? "PASS" : "FAIL";

    /// <summary>"PASS: 300 equal" or "FAIL: 12 differ, 2 only in Old, 1 only in New".</summary>
    public string Line()
    {
        if (Error != null) return $"ERROR: {Error}";
        var parts = new List<string> { $"{Equal} equal" };
        if (Differing > 0) parts.Add($"{Differing} differ");
        if (OnlyOld > 0) parts.Add($"{OnlyOld} only in Old");
        if (OnlyNew > 0) parts.Add($"{OnlyNew} only in New");
        if (AcceptedRows > 0) parts.Add($"{AcceptedRows} with accepted differences");
        if (ColumnsOnlyOld.Count > 0) parts.Add($"columns missing in New: {string.Join(", ", ColumnsOnlyOld)}");
        if (ColumnsOnlyNew.Count > 0) parts.Add($"columns new in New: {string.Join(", ", ColumnsOnlyNew)}");
        if (FilesOnlyOld > 0) parts.Add($"{FilesOnlyOld} file(s) only in Old");
        if (FilesOnlyNew > 0) parts.Add($"{FilesOnlyNew} file(s) only in New");
        return $"{Verdict}: {string.Join(", ", parts)}";
    }
}
