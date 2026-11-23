using System.Globalization;
using System.Text;
using AVAParityCheck.Data;

namespace AVAParityCheck.Engine;

/// <summary>Rows as text, the way every side is compared: column names, then each row's values.</summary>
public sealed class TextTable(string name, List<string> columns, List<string[]> rows)
{
    public string Name { get; } = name;
    public List<string> Columns { get; } = columns;
    public List<string[]> Rows { get; } = rows;

    public int IndexOf(string column) => Columns.FindIndex(c => c.Equals(column, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Where sql sides find their databases: a saved connection by name.</summary>
public interface IConnectionResolver
{
    (DbEngine Engine, string ConnectionString) Resolve(string name);
}

/// <summary>Reads a side into a <see cref="TextTable"/> (or, for a folder, lists its files).</summary>
public static class Sources
{
    /// <summary>The most rows a side may have.</summary>
    public const int MaxRows = 2_000_000;

    public static TextTable Load(SideSpec side, IConnectionResolver? connections)
    {
        var kind = side.ResolvedKind;
        switch (kind)
        {
            case "csv":
                return Csv.Read(NeedFile(side));
            case "xlsx":
                return Xlsx.Read(NeedFile(side), side.Sheet);
            case "sql":
            {
                if (string.IsNullOrWhiteSpace(side.Sql)) throw new ArgumentException("A sql side needs its SELECT (sql).");
                var (engine, cs) = Database(side, connections, null);
                return Run(engine, cs, side.Sql, "query");
            }
            case "qry":
            {
                var path = NeedFile(side);
                var file = QueryFiles.Read(path);
                // A SQLite file named by a relative path is found beside the .qry, wherever the program runs from.
                if (file.Engine == DbEngine.Sqlite && file.ConnectionString.Length > 0)
                {
                    var csb = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(file.ConnectionString);
                    if (csb.DataSource.Length > 0 && !System.IO.Path.IsPathRooted(csb.DataSource) && csb.DataSource != ":memory:")
                    {
                        csb.DataSource = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, csb.DataSource));
                        file.ConnectionString = csb.ConnectionString;
                    }
                }
                var (engine, cs) = Database(side, connections, file);
                var sql = QueryFiles.Sql(file, engine);
                if (sql.Length == 0) throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} has no query in it (no base table).");
                return Run(engine, cs, sql, System.IO.Path.GetFileNameWithoutExtension(path));
            }
            case "folder" or "text":
                throw new InvalidOperationException(kind == "text" ? "A text file is compared line by line, not as a table." : "A folder is compared file by file, not as one table.");
            default:
                throw new ArgumentException($"\"{side.Kind}\" isn't a kind of side: csv, xlsx, text, folder, sql or qry.");
        }
    }

    private static TextTable Run(DbEngine engine, string cs, string sql, string name)
    {
        var rows = Db.RunReadOnly(engine, cs, sql, MaxRows, MaxRows);
        if (rows.More) throw new InvalidDataException($"The query returns more than {MaxRows:N0} rows: narrow it.");
        return new TextTable(name, [.. rows.Columns], [.. rows.Rows]);
    }

    /// <summary>A sql or qry side's database: a saved connection, a SQLite file, a connection string, or the .qry file's own.</summary>
    public static (DbEngine Engine, string ConnectionString) Database(SideSpec side, IConnectionResolver? connections, QueryFile? qry)
    {
        if (side.Connection is { Length: > 0 } name)
            return connections?.Resolve(name) ?? throw new ArgumentException($"There's no database connection \"{name}\" here.");
        if (side.ResolvedKind == "sql" && side.Path is { Length: > 0 } sqlite)
        {
            if (!File.Exists(sqlite)) throw new FileNotFoundException($"There's no SQLite file {sqlite}.");
            return (DbEngine.Sqlite, $"Data Source={sqlite};Pooling=False");
        }
        if (side.ConnectionString is { Length: > 0 } cs)
            return (Db.ParseEngine(side.Engine ?? "SQL Server"), cs);
        if (qry is { ConnectionString.Length: > 0 })
            return (qry.Engine, qry.ConnectionString);
        throw new ArgumentException("A sql side needs a database: a saved connection's name (connection), a SQLite file (path) or a connection string.");
    }

    private static string NeedFile(SideSpec side)
    {
        if (string.IsNullOrWhiteSpace(side.Path)) throw new ArgumentException($"A {side.ResolvedKind} side needs a file (path).");
        if (!File.Exists(side.Path)) throw new FileNotFoundException($"There's no file {side.Path}.");
        return side.Path;
    }
}

/// <summary>CSV as RFC 4180 has it: quoted fields with commas, quotes and line breaks in them; the first row is the header.</summary>
public static class Csv
{
    public static TextTable Read(string path)
    {
        var text = File.ReadAllText(path);
        var delimiter = path.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : Sniff(text);
        var all = Parse(text, delimiter);
        if (all.Count == 0) return new TextTable(System.IO.Path.GetFileName(path), [], []);
        var header = all[0].Select((h, i) => h.Trim().Length == 0 ? $"Column{i + 1}" : h.Trim()).ToList();
        var rows = new List<string[]>(all.Count);
        for (var r = 1; r < all.Count; r++)
        {
            var row = all[r];
            if (row.Count == 1 && row[0].Length == 0) continue;   // a blank line
            var values = new string[header.Count];
            for (var c = 0; c < header.Count; c++) values[c] = c < row.Count ? row[c] : "";
            rows.Add(values);
        }
        return new TextTable(System.IO.Path.GetFileName(path), header, rows);
    }

    /// <summary>Comma, unless the first line has more semicolons or tabs.</summary>
    private static char Sniff(string text)
    {
        var end = text.IndexOf('\n');
        var first = end < 0 ? text : text[..end];
        int commas = first.Count(c => c == ','), semis = first.Count(c => c == ';'), tabs = first.Count(c => c == '\t');
        return tabs > commas && tabs >= semis ? '\t' : semis > commas ? ';' : ',';
    }

    public static List<List<string>> Parse(string text, char delimiter = ',')
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var i = 0;
        if (text.Length > 0 && text[0] == '﻿') i = 1;
        for (; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else quoted = false;
                }
                else field.Append(ch);
            }
            else if (ch == '"' && field.Length == 0) quoted = true;
            else if (ch == delimiter) { row.Add(field.ToString()); field.Clear(); }
            else if (ch == '\r') { }
            else if (ch == '\n')
            {
                row.Add(field.ToString());
                field.Clear();
                rows.Add(row);
                row = [];
            }
            else field.Append(ch);
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }
        return rows;
    }

    public static string Field(string v) =>
        v.IndexOfAny([',', '"', '\n', '\r']) >= 0 || v.StartsWith(' ') || v.EndsWith(' ') ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;

    public static void Write(string path, IReadOnlyList<string> columns, IEnumerable<IReadOnlyList<string>> rows)
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(false));
        w.Write(string.Join(",", columns.Select(Field)) + "\n");
        foreach (var row in rows) w.Write(string.Join(",", row.Select(Field)) + "\n");
    }
}

/// <summary>A sheet of an .xlsx workbook (ClosedXML): the first row is the header; dates as yyyy-MM-dd, numbers invariant.</summary>
public static class Xlsx
{
    public static TextTable Read(string path, string? sheetName)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var book = new ClosedXML.Excel.XLWorkbook(stream);
        var sheet = sheetName is { Length: > 0 }
            ? book.Worksheets.FirstOrDefault(w => w.Name.Equals(sheetName, StringComparison.OrdinalIgnoreCase))
              ?? throw new ArgumentException($"{System.IO.Path.GetFileName(path)} has no sheet \"{sheetName}\". Its sheets: {string.Join(", ", book.Worksheets.Select(w => w.Name))}.")
            : book.Worksheets.First();
        var used = sheet.RangeUsed();
        if (used is null) return new TextTable(sheet.Name, [], []);
        var firstRow = used.FirstRow().RowNumber();
        var lastRow = used.LastRow().RowNumber();
        var firstCol = used.FirstColumn().ColumnNumber();
        var lastCol = used.LastColumn().ColumnNumber();
        var columns = new List<string>();
        for (var c = firstCol; c <= lastCol; c++)
            columns.Add(Text(sheet.Cell(firstRow, c)).Trim() is { Length: > 0 } h ? h : $"Column{c - firstCol + 1}");
        var rows = new List<string[]>();
        for (var r = firstRow + 1; r <= lastRow; r++)
        {
            var values = new string[columns.Count];
            for (var c = firstCol; c <= lastCol; c++) values[c - firstCol] = Text(sheet.Cell(r, c));
            if (values.All(v => v.Length == 0)) continue;
            rows.Add(values);
        }
        return new TextTable(sheet.Name, columns, rows);
    }

    private static string Text(ClosedXML.Excel.IXLCell cell)
    {
        var v = cell.Value;
        if (v.IsBlank) return "";
        if (v.IsNumber) return v.GetNumber().ToString("R", CultureInfo.InvariantCulture);
        if (v.IsDateTime)
        {
            var d = v.GetDateTime();
            return d.TimeOfDay == TimeSpan.Zero ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : d.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        if (v.IsBoolean) return v.GetBoolean() ? "TRUE" : "FALSE";
        if (v.IsTimeSpan) return v.GetTimeSpan().ToString("c", CultureInfo.InvariantCulture);
        if (v.IsError) return "#" + v.GetError();
        return v.GetText();
    }
}
