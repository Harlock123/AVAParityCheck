using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AVAParityCheck.Data;
using AVAParityCheck.Engine;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AVAParityCheck.Agents.Mcp;

/// <summary>One side of a check, as an agent gives it.</summary>
public sealed class SideArg
{
    [JsonPropertyName("kind"), Description("csv, xlsx, text (compared line by line), folder, sql or qry. Optional: worked out from the path (.csv, .xlsx, .qry, a folder, any other file is text) or from sql.")]
    public string? Kind { get; set; }

    [JsonPropertyName("path"), Description("The file or folder, relative to the working folder: a .csv, an .xlsx, a folder of files, an AVAQueryBuilder .qry, or for sql a SQLite database file.")]
    public string? Path { get; set; }

    [JsonPropertyName("sheet"), Description("An .xlsx side's sheet. Default: the first.")]
    public string? Sheet { get; set; }

    [JsonPropertyName("connection"), Description("For sql (or to run a .qry elsewhere): a saved database connection's name (list_connections).")]
    public string? Connection { get; set; }

    [JsonPropertyName("sql"), Description("For sql: the SELECT to run. It runs read-only, in a transaction that is rolled back.")]
    public string? Sql { get; set; }
}

/// <summary>
/// The MCP tools: what an agent can do with AVA Parity Check. Each handler reaches the suite only through
/// <see cref="IParityHost.RunAsync{T}"/>, and reads files and databases off that thread. Every change to the setup is
/// one undo step, a call that fails changes nothing, and failures come back as tool errors that say what to do instead.
/// Values compared are masked in everything an agent gets unless the person lets agents see them.
/// </summary>
/// <remarks>The parameter names are the JSON names agents see, hence snake_case.</remarks>
public sealed partial class ParityTools(IParityHost host)
{
    private readonly Workspace _files = new(host.Root);

    /// <summary>Reports export_report wrote while agents may not see values: read_file won't give them back.</summary>
    private readonly HashSet<string> _hiddenExports = new(StringComparer.Ordinal);

    public const int MaxExamplesToAgent = 20;

    private const string CheckHelp = "The check's name (get_suite lists them). Default: the selected check.";

    // ───────────────────────────── the suite ─────────────────────────────

    [McpServerTool(Name = "get_suite", ReadOnly = true, Idempotent = true)]
    [Description("The open suite: its file, whether it has unsaved changes, whether agents may see values, the selected check, and each check (its sides, how rows are matched, and its last result: PASS or FAIL with counts, or stale if its setup changed since). Start here.")]
    public Task<string> GetSuite(CancellationToken cancel = default) =>
        Read("read the suite", s =>
        {
            var doc = s.Document;
            var info = Summary(s);
            info["selected"] = doc.Current?.Name;
            info["checks"] = new JsonArray(doc.Checks.Select(c => (JsonNode)CheckLine(s, c)).ToArray());
            return info;
        }, cancel);

    [McpServerTool(Name = "new_suite")]
    [Description("Starts a new, empty suite. Fails if the open suite has unsaved changes, unless discard_changes is true.")]
    public Task<string> NewSuite(
        [Description("Throw away unsaved changes to the open suite. Default false.")] bool discard_changes = false,
        CancellationToken cancel = default) =>
        Read("started a new suite", s =>
        {
            Discardable(s, discard_changes);
            s.Replace(new Suite(), null);
            s.Refresh();
            return Summary(s);
        }, cancel);

    [McpServerTool(Name = "open_suite")]
    [Description("Opens a saved suite (.parity) from the working folder, replacing the open one. Fails if the open suite has unsaved changes, unless discard_changes is true.")]
    public async Task<string> OpenSuite(
        [Description("The .parity file, relative to the working folder.")] string path,
        [Description("Throw away unsaved changes to the open suite. Default false.")] bool discard_changes = false,
        CancellationToken cancel = default)
    {
        var full = _files.Resolve(path, "A suite", SuiteFile.Extension);
        if (!File.Exists(full)) throw new McpException($"There's no {path} in the working folder. list_files shows what is there.");
        var suite = Wrap(() => SuiteFile.Load(full));
        return await Read("opened a suite", s =>
        {
            Discardable(s, discard_changes);
            s.Replace(suite, full);
            s.Refresh();
            var info = Summary(s);
            info["checks"] = new JsonArray(suite.Checks.Select(c => (JsonNode)CheckLine(s, c)).ToArray());
            return info;
        }, cancel).ConfigureAwait(false);
    }

    [McpServerTool(Name = "save_suite")]
    [Description("Saves the suite as a .parity file in the working folder, its paths relative to the file (so the suite moves with its data). Won't write over a file it didn't write unless overwrite is true.")]
    public Task<string> SaveSuite(
        [Description("The file, relative to the working folder (.parity is added if missing). Default: the file it was opened from or last saved to.")] string? path = null,
        [Description("Write over an existing file. Default false.")] bool overwrite = false,
        CancellationToken cancel = default) =>
        Read("saved the suite", s =>
        {
            var target = path is { Length: > 0 } p ? _files.Resolve(p.EndsWith(SuiteFile.Extension, StringComparison.OrdinalIgnoreCase) ? p : p + SuiteFile.Extension)
                : s.FilePath ?? throw new ArgumentException("The suite has no file yet: give a path such as \"suites/claims.parity\".");
            _files.Resolve(Relative(target));
            if (target != s.FilePath) _files.CheckWritable(target, overwrite);
            var doc = s.Document;
            SuiteFile.Save(doc, target);
            _files.Wrote(target);
            s.Saved(target);
            return new JsonObject
            {
                ["saved"] = Relative(target), ["checks"] = doc.Checks.Count,
                ["run_in_ci"] = $"AVAParityCheck --run {Relative(target)}   (exits 1 when a check fails)",
            };
        }, cancel);

    // ───────────────────────────── checks ─────────────────────────────

    [McpServerTool(Name = "add_check")]
    [Description("Adds a check comparing an Old side with a New side, and selects it. Each side is a .csv, an .xlsx sheet, a folder of files, a SQL query on a database, or an AVAQueryBuilder .qry. Give keys if a column (or several together) identifies a row on both sides; otherwise rows are matched by position, or fuzzily after set_fuzzy.")]
    public Task<string> AddCheck(
        [Description("A name for the check, unique in the suite: \"members extract\".")] string name,
        [Description("The old system's output.")] SideArg old,
        [Description("The new system's output.")] SideArg @new,
        [Description("The key column(s), by Old's names, that pair rows: [\"member_id\"]. Optional.")] List<string>? keys = null,
        [Description("What the check is for, in a sentence. Optional.")] string? note = null,
        CancellationToken cancel = default) =>
        Edit($"added check {name}", (s, doc) =>
        {
            var n = name.Trim();
            if (n.Length == 0) throw new ArgumentException("Give the check a name.");
            if (doc.Find(n) != null) throw new ArgumentException($"There's already a check \"{n}\". Pick another name, or change that one (set_side, set_keys).");
            var check = new CheckSpec { Name = n, Old = MakeSide(old, "old"), New = MakeSide(@new, "new"), Keys = Names(keys), Note = note };
            if ((check.Old.ResolvedKind == "folder") != (check.New.ResolvedKind == "folder"))
                throw new ArgumentException("A folder is compared with a folder: make both sides folders (or use add_folder_checks for one check per file).");
            doc.Checks.Add(check);
            doc.Selected = check.Name;
            return new JsonObject { ["added"] = n, ["old"] = check.Old.Describe(host.Root), ["new"] = check.New.Describe(host.Root), ["matching"] = check.Matching, ["next"] = "list_columns (or suggest_setup), then run_check." };
        }, cancel);

    [McpServerTool(Name = "add_folder_checks")]
    [Description("Builds a golden-master suite from a pair of folders: one check per file found in both (paired by name, through sub-folders), CSV and .xlsx files as tables and other text files line by line. Files in only one folder are listed. Optionally the same keys for every table that has those columns.")]
    public Task<string> AddFolderChecks(
        [Description("The old system's folder, relative to the working folder.")] string old_folder,
        [Description("The new system's folder, relative to the working folder.")] string new_folder,
        [Description("Key column(s) to use for every table file that has them. Optional.")] List<string>? keys = null,
        [Description("Text put before each check's name (the file's name). Optional.")] string? prefix = null,
        CancellationToken cancel = default) =>
        Edit("added checks from a folder pair", (s, doc) =>
        {
            var a = _files.Resolve(old_folder);
            var b = _files.Resolve(new_folder);
            if (!Directory.Exists(a)) throw new DirectoryNotFoundException($"There's no folder {old_folder} in the working folder.");
            if (!Directory.Exists(b)) throw new DirectoryNotFoundException($"There's no folder {new_folder} in the working folder.");
            Dictionary<string, string> List(string dir) => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Where(f => !System.IO.Path.GetFileName(f).StartsWith('.'))
                .ToDictionary(f => System.IO.Path.GetRelativePath(dir, f).Replace('\\', '/'), f => f, StringComparer.OrdinalIgnoreCase);
            var oldFiles = List(a);
            var newFiles = List(b);
            var added = new JsonArray();
            foreach (var rel in oldFiles.Keys.Where(newFiles.ContainsKey).Order(StringComparer.OrdinalIgnoreCase))
            {
                var name = (prefix ?? "") + rel;
                if (doc.Find(name) != null) throw new ArgumentException($"There's already a check \"{name}\": give a prefix.");
                var ext = System.IO.Path.GetExtension(rel).ToLowerInvariant();
                var table = ext is ".csv" or ".tsv" or ".xlsx";
                var kind = ext == ".xlsx" ? "xlsx" : table ? "csv" : "text";
                var check = new CheckSpec { Name = name, Old = new SideSpec { Kind = kind, Path = oldFiles[rel] }, New = new SideSpec { Kind = kind, Path = newFiles[rel] } };
                if (table && keys is { Count: > 0 })
                {
                    var header = ext == ".xlsx" ? Xlsx.Read(oldFiles[rel], null).Columns : Csv.Read(oldFiles[rel]).Columns;
                    if (keys.All(k => header.Contains(k, StringComparer.OrdinalIgnoreCase))) check.Keys = Names(keys);
                }
                doc.Checks.Add(check);
                added.Add(new JsonObject { ["name"] = name, ["keys"] = new JsonArray(check.Keys.Select(k => (JsonNode)k).ToArray()), ["matching"] = check.Matching, ["compared_as"] = table ? "table" : "lines" });
            }
            if (added.Count == 0) throw new InvalidOperationException($"No file is in both {old_folder} and {new_folder}.");
            doc.Selected ??= added[0]!["name"]!.GetValue<string>();
            return new JsonObject
            {
                ["added"] = added,
                ["only_in_old"] = new JsonArray(oldFiles.Keys.Where(k => !newFiles.ContainsKey(k)).Order().Select(k => (JsonNode)k).ToArray()),
                ["only_in_new"] = new JsonArray(newFiles.Keys.Where(k => !oldFiles.ContainsKey(k)).Order().Select(k => (JsonNode)k).ToArray()),
                ["next"] = "set_keys on any table check matched by position, then run_all.",
            };
        }, cancel);

    [McpServerTool(Name = "add_count_check")]
    [Description("Adds a check of a migration's row counts: the number of rows in each table, Old database against New, keyed by table name. Tables default to every table in the Old database; New's are found by the same name (any schema).")]
    public async Task<string> AddCountCheck(
        [Description("A name for the check: \"row counts\".")] string name,
        [Description("The old database: a saved connection's name, or a SQLite file relative to the working folder (.db, .sqlite).")] string old_database,
        [Description("The new database, the same way.")] string new_database,
        [Description("The tables to count (Old's names, \"patients\" or \"dbo.Patients\"). Default: every table in Old.")] List<string>? tables = null,
        CancellationToken cancel = default)
    {
        var oldSide = DatabaseSide(old_database);
        var newSide = DatabaseSide(new_database);
        var (oe, ocs) = Wrap(() => Sources.Database(oldSide, host.Connections, null));
        var (ne, ncs) = Wrap(() => Sources.Database(newSide, host.Connections, null));
        var (oldTables, newTables) = await Task.Run(() => Wrap(() => (Db.ListTables(oe, ocs).Where(t => !t.IsView).ToList(), Db.ListTables(ne, ncs).Where(t => !t.IsView).ToList())), cancel).ConfigureAwait(false);
        var chosen = tables is { Count: > 0 }
            ? tables.Select(t => oldTables.FirstOrDefault(x => x.FullName.Equals(t.Trim(), StringComparison.OrdinalIgnoreCase) || x.Name.Equals(t.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new McpException($"The old database has no table \"{t}\". Its tables: {string.Join(", ", oldTables.Select(x => x.FullName).Take(60))}.")).ToList()
            : oldTables;
        if (chosen.Count == 0) throw new McpException("The old database has no tables.");
        string Union(DbEngine engine, IEnumerable<(string Label, string? Table)> list) => string.Join("\nUNION ALL\n", list.Select(x =>
            x.Table is null ? $"SELECT {QueryBuilder.Literal(x.Label)} AS table_name, NULL AS row_count" + (engine == DbEngine.SqlServer ? "" : "")
                : $"SELECT {QueryBuilder.Literal(x.Label)} AS table_name, COUNT(*) AS row_count FROM {Quote(engine, x.Table)}"));
        var missing = new List<string>();
        var newList = chosen.Select(t =>
        {
            var match = newTables.FirstOrDefault(x => x.Name.Equals(t.Name, StringComparison.OrdinalIgnoreCase));
            if (match is null) missing.Add(t.Name);
            return (t.Name.ToLowerInvariant(), match?.FullName);
        }).Where(x => x.FullName != null).ToList();
        oldSide.Sql = Union(oe, chosen.Select(t => (t.Name.ToLowerInvariant(), (string?)t.FullName)));
        newSide.Sql = newList.Count > 0 ? Union(ne, newList) : "SELECT 'none' AS table_name, 0 AS row_count WHERE 1 = 0";
        return await Edit($"added check {name}", (s, doc) =>
        {
            var n = name.Trim();
            if (n.Length == 0) throw new ArgumentException("Give the check a name.");
            if (doc.Find(n) != null) throw new ArgumentException($"There's already a check \"{n}\".");
            doc.Checks.Add(new CheckSpec { Name = n, Old = oldSide, New = newSide, Keys = ["table_name"], Rules = [new ColumnRule { Column = "row_count", AbsTolerance = 0 }], Note = "Row counts per table, Old against New." });
            doc.Selected = n;
            return new JsonObject
            {
                ["added"] = n, ["tables"] = chosen.Count,
                ["missing_in_new"] = missing.Count > 0 ? new JsonArray(missing.Select(m => (JsonNode)m).ToArray()) : null,
                ["next"] = "run_check: tables whose counts differ show as differing rows; a table missing in New shows as only in Old.",
            };
        }, cancel).ConfigureAwait(false);

        static string Quote(DbEngine engine, string full) => string.Join(".", full.Split('.').Select(p => Guard.Name(p) switch
        {
            var x when engine == DbEngine.SqlServer => $"[{x}]",
            var x => $"\"{x}\"",
        }));
    }

    private SideSpec DatabaseSide(string database)
    {
        var d = database.Trim();
        var ext = System.IO.Path.GetExtension(d).ToLowerInvariant();
        if (ext is ".db" or ".sqlite" or ".sqlite3")
        {
            var full = _files.Resolve(d);
            if (!File.Exists(full)) throw new McpException($"There's no {d} in the working folder.");
            return new SideSpec { Kind = "sql", Path = full };
        }
        Wrap(() => host.Connections.Get(d));
        return new SideSpec { Kind = "sql", Connection = d };
    }

    [McpServerTool(Name = "remove_check", Destructive = true)]
    [Description("Removes a check from the suite (one undo step). In the open window the person is asked first.")]
    public async Task<string> RemoveCheck(
        McpServer server,
        [Description("The check's name.")] string check,
        CancellationToken cancel = default)
    {
        var name = await Run("read the suite", s => CheckIn(s.Document, check).Name, cancel).ConfigureAwait(false);
        if (host.Live) await Confirm(server, $"Remove the check \"{name}\" from the suite? Go ahead?", cancel).ConfigureAwait(false);
        return await Edit($"removed check {name}", (s, doc) =>
        {
            doc.Checks.Remove(CheckIn(doc, name));
            if (doc.Selected?.Equals(name, StringComparison.OrdinalIgnoreCase) == true) doc.Selected = doc.Checks.FirstOrDefault()?.Name;
            return new JsonObject { ["removed"] = name, ["checks"] = doc.Checks.Count };
        }, cancel).ConfigureAwait(false);
    }

    [McpServerTool(Name = "select_check")]
    [Description("Selects a check: the window shows it, and calls that leave out check use it.")]
    public Task<string> SelectCheck(
        [Description("The check's name.")] string check,
        CancellationToken cancel = default) =>
        Edit("selected a check", (s, doc) =>
        {
            doc.Selected = CheckIn(doc, check).Name;
            return new JsonObject { ["selected"] = doc.Selected };
        }, cancel);

    [McpServerTool(Name = "get_check", ReadOnly = true, Idempotent = true)]
    [Description("A check's whole setup: its two sides, keys, column mapping (renames), ignored columns, comparison rules, fuzzy matching and accepted difference kinds.")]
    public Task<string> GetCheck(
        [Description(CheckHelp)] string? check = null,
        CancellationToken cancel = default) =>
        Read("read a check", s => Setup(s, CheckIn(s.Document, check)), cancel);

    [McpServerTool(Name = "set_check")]
    [Description("Renames a check or changes its note.")]
    public Task<string> SetCheck(
        [Description(CheckHelp)] string? check = null,
        [Description("Its new name. Optional.")] string? name = null,
        [Description("Its new note. Optional.")] string? note = null,
        CancellationToken cancel = default) =>
        Edit("changed a check", (s, doc) =>
        {
            var c = CheckIn(doc, check);
            var was = c.Name;
            if (name is { Length: > 0 } n && !n.Trim().Equals(was, StringComparison.Ordinal))
            {
                if (doc.Find(n) is { } other && other != c) throw new ArgumentException($"There's already a check \"{n.Trim()}\".");
                c.Name = n.Trim();
                if (doc.Selected?.Equals(was, StringComparison.OrdinalIgnoreCase) == true) doc.Selected = c.Name;
                if (s.Results.Remove(was, out var r)) s.Results[c.Name] = r;
            }
            if (note != null) c.Note = note.Length == 0 ? null : note;
            return new JsonObject { ["check"] = c.Name, ["note"] = c.Note };
        }, cancel);

    [McpServerTool(Name = "set_side")]
    [Description("Changes one side of a check: what Old or New reads (a file, an .xlsx sheet, a folder, a SQL query, a .qry).")]
    public Task<string> SetSide(
        [Description("old or new.")] string side,
        [Description("What it reads now.")] SideArg source,
        [Description(CheckHelp)] string? check = null,
        CancellationToken cancel = default) =>
        Edit($"changed the {side} side", (s, doc) =>
        {
            var c = CheckIn(doc, check);
            var spec = MakeSide(source, side);
            switch (side.Trim().ToLowerInvariant())
            {
                case "old": c.Old = spec; break;
                case "new": c.New = spec; break;
                default: throw new ArgumentException("side is old or new.");
            }
            if ((c.Old.ResolvedKind == "folder") != (c.New.ResolvedKind == "folder"))
                throw new ArgumentException("A folder is compared with a folder: make both sides folders.");
            return new JsonObject { ["check"] = c.Name, ["old"] = c.Old.Describe(host.Root), ["new"] = c.New.Describe(host.Root) };
        }, cancel);

    [McpServerTool(Name = "list_columns", ReadOnly = true)]
    [Description("Reads both sides of a check and gives their columns and row counts (never their values): which columns pair up (after the mapping), which are on one side only, and which hold numbers or dates. Use it before setting keys, mapping and rules.")]
    public async Task<string> ListColumns(
        [Description(CheckHelp)] string? check = null,
        CancellationToken cancel = default)
    {
        var c = await Run("read a check", s => CheckIn(s.Document, check).Clone(), cancel).ConfigureAwait(false);
        if (c.Old.ResolvedKind is "folder" or "text") throw new McpException(c.Old.ResolvedKind == "text" ? "This check compares text files line by line: it has no columns." : "This check compares folders file by file; add_folder_checks makes a check per file, whose columns list_columns can read.");
        var (old, @new) = await Load(c, cancel).ConfigureAwait(false);
        var hint = Engine.Setup.Suggest(old, @new, c);
        var pairs = new JsonArray();
        var ignored = new HashSet<string>(c.Ignored, StringComparer.OrdinalIgnoreCase);
        foreach (var o in old.Columns)
        {
            var target = c.Mapping.TryGetValue(o, out var m) ? m : o;
            var n = @new.IndexOf(target) is var j && j >= 0 ? @new.Columns[j] : null;
            pairs.Add(new JsonObject
            {
                ["old"] = o, ["new"] = n,
                ["ignored"] = ignored.Contains(o) ? true : null,
                ["holds"] = hint.NumericColumns.Contains(o) ? "numbers" : hint.DateColumns.Contains(o) ? "dates" : null,
                ["key"] = c.Keys.Contains(o, StringComparer.OrdinalIgnoreCase) ? true : null,
            });
        }
        var paired = pairs.Select(p => (string?)p!["new"]).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new JsonObject
        {
            ["check"] = c.Name,
            ["old_rows"] = old.Rows.Count, ["new_rows"] = @new.Rows.Count,
            ["columns"] = pairs,
            ["only_in_new"] = new JsonArray(@new.Columns.Where(n => !paired.Contains(n)).Select(n => (JsonNode)n).ToArray()),
        }.ToJsonString(Json.Options);
    }

    [McpServerTool(Name = "suggest_setup", ReadOnly = true)]
    [Description("Looks at both sides and suggests a setup: renamed columns (by name and shared values), a key (columns filled and unique on both sides whose values meet), or fuzzy matching columns when there's no key, and which columns hold numbers or dates. Changes nothing: apply what fits with set_mapping, set_keys, set_fuzzy and set_rule.")]
    public async Task<string> SuggestSetup(
        [Description(CheckHelp)] string? check = null,
        CancellationToken cancel = default)
    {
        var c = await Run("read a check", s => CheckIn(s.Document, check).Clone(), cancel).ConfigureAwait(false);
        if (c.Old.ResolvedKind is "folder" or "text") throw new McpException("This check compares folders or text files: there are no columns to set up.");
        var (old, @new) = await Load(c, cancel).ConfigureAwait(false);
        var hint = Engine.Setup.Suggest(old, @new, c);
        var calls = new JsonArray();
        if (hint.Mapping.Count > 0 && hint.Mapping.Any(m => !c.Mapping.ContainsKey(m.Key)))
            calls.Add(Call("set_mapping", new JsonObject { ["check"] = c.Name, ["mapping"] = JsonSerializer.SerializeToNode(hint.Mapping.Where(m => !c.Mapping.ContainsKey(m.Key)).ToDictionary()) }));
        if (hint.Keys.Count > 0 && !hint.Keys.SequenceEqual(c.Keys, StringComparer.OrdinalIgnoreCase))
            calls.Add(Call("set_keys", new JsonObject { ["check"] = c.Name, ["keys"] = new JsonArray(hint.Keys.Select(k => (JsonNode)k).ToArray()) }));
        if (hint.Keys.Count == 0)
            calls.Add(Call("set_fuzzy", new JsonObject { ["check"] = c.Name, ["enabled"] = true, ["columns"] = new JsonArray(hint.FuzzyColumns.Select(k => (JsonNode)k).ToArray()), ["threshold"] = 0.8 }));
        return new JsonObject
        {
            ["check"] = c.Name,
            ["mapping"] = JsonSerializer.SerializeToNode(hint.Mapping),
            ["keys"] = new JsonArray(hint.Keys.Select(k => (JsonNode)k).ToArray()),
            ["why"] = hint.KeyReason,
            ["fuzzy_columns"] = hint.Keys.Count == 0 ? new JsonArray(hint.FuzzyColumns.Select(k => (JsonNode)k).ToArray()) : null,
            ["numeric_columns"] = new JsonArray(hint.NumericColumns.Select(k => (JsonNode)k).ToArray()),
            ["date_columns"] = new JsonArray(hint.DateColumns.Select(k => (JsonNode)k).ToArray()),
            ["notes"] = new JsonArray(hint.Notes.Select(k => (JsonNode)k).ToArray()),
            ["suggested_calls"] = calls,
        }.ToJsonString(Json.Options);
    }

    [McpServerTool(Name = "set_keys")]
    [Description("Sets the key column(s) that pair Old's rows with New's (by Old's names; several make a composite key). An empty list matches rows by position, or fuzzily if set_fuzzy is on.")]
    public Task<string> SetKeys(
        [Description("The key columns: [\"member_id\"], or [\"claim_id\", \"line_no\"]. Empty for none.")] List<string> keys,
        [Description(CheckHelp)] string? check = null,
        CancellationToken cancel = default) =>
        Edit("set the keys", (s, doc) =>
        {
            var c = CheckIn(doc, check);
            c.Keys = Names(keys).Select(k => Known(s, c, k)).ToList();
            return new JsonObject { ["check"] = c.Name, ["keys"] = new JsonArray(c.Keys.Select(k => (JsonNode)k).ToArray()), ["matching"] = c.Matching };
        }, cancel);

    [McpServerTool(Name = "set_mapping")]
    [Description("Pairs renamed columns: Old's name → New's name ({\"dob\": \"birth_date\"}). Added to the mapping there is, unless replace is true; a New name of \"\" removes that column's mapping.")]
    public Task<string> SetMapping(
        [Description("Old column → New column: {\"gender\": \"sex\", \"amt\": \"amount\"}.")] Dictionary<string, string> mapping,
        [Description("Replace the whole mapping instead of adding to it. Default false.")] bool replace = false,
        [Description(CheckHelp)] string? check = null,
        CancellationToken cancel = default) =>
        Edit("set the column mapping", (s, doc) =>
        {
            var c = CheckIn(doc, check);
            if (replace) c.Mapping.Clear();
            foreach (var (o, n) in mapping)
            {
                var old = Known(s, c, o);
                if (string.IsNullOrWhiteSpace(n)) c.Mapping.Remove(old);
                else c.Mapping[old] = n.Trim();
            }
            return new JsonObject { ["check"] = c.Name, ["mapping"] = JsonSerializer.SerializeToNode(c.Mapping) };
        }, cancel);

    [McpServerTool(Name = "set_ignored")]
    [Description("Sets the columns left out of the comparison (either side's names): audit timestamps, surrogate ids that differ by design. Replaces the list; an empty list compares every column.")]
    public Task<string> SetIgnored(
        [Description("The columns to leave out: [\"loaded_at\", \"row_guid\"].")] List<string> columns,
        [Description(CheckHelp)] string? check = null,
        CancellationToken cancel = default) =>
        Edit("set the ignored columns", (s, doc) =>
        {
            var c = CheckIn(doc, check);
            c.Ignored = Names(columns);
            return new JsonObject { ["check"] = c.Name, ["ignored"] = new JsonArray(c.Ignored.Select(k => (JsonNode)k).ToArray()) };
        }, cancel);

    [McpServerTool(Name = "set_rule")]
    [Description("Sets how a column's values are compared (or every column's, with column \"*\"): a numeric tolerance (absolute or relative), trim, ignore case, dates compared as dates across formats, NULL equal to empty. Only the settings given change; remove takes the column's rule away.")]
    public Task<string> SetRule(
        [Description("The column (Old's name), or \"*\" for every column without a rule of its own.")] string column,
        [Description("Numbers this close are equal: 0.005 accepts rounding to 2 places. Optional.")] double? abs_tolerance = null,
        [Description("Numbers this close relative to the larger are equal: 0.001 is 0.1%. Optional.")] double? rel_tolerance = null,
        [Description("Ignore leading, trailing and repeated spaces. Optional.")] bool? trim = null,
        [Description("Ignore upper and lower case. Optional.")] bool? ignore_case = null,
        [Description("Compare as dates: the same date in another format is equal. Optional.")] bool? date = null,
        [Description("NULL and an empty value are equal. Optional.")] bool? null_equals_empty = null,
        [Description("Take the column's rule away (back to exact). Default false.")] bool remove = false,
        [Description(CheckHelp)] string? check = null,
        CancellationToken cancel = default) =>
        Edit($"set the rule for {column}", (s, doc) =>
        {
            var c = CheckIn(doc, check);
            var col = column.Trim() == "*" ? "*" : Known(s, c, column);
            var existing = c.Rules.FirstOrDefault(r => r.Column.Equals(col, StringComparison.OrdinalIgnoreCase));
            if (remove)
            {
                if (existing is null) throw new ArgumentException($"{col} has no rule to remove.");
                c.Rules.Remove(existing);
                return new JsonObject { ["check"] = c.Name, ["column"] = col, ["rule"] = "exact" };
            }
            if (abs_tolerance is < 0 || rel_tolerance is < 0) throw new ArgumentException("A tolerance is 0 or more.");
            var rule = existing ?? new ColumnRule { Column = col };
            if (abs_tolerance != null) rule.AbsTolerance = abs_tolerance;
            if (rel_tolerance != null) rule.RelTolerance = rel_tolerance;
            if (trim != null) rule.Trim = trim.Value;
            if (ignore_case != null) rule.IgnoreCase = ignore_case.Value;
            if (date != null) rule.Date = date.Value;
            if (null_equals_empty != null) rule.NullEqualsEmpty = null_equals_empty.Value;
            if (existing is null) c.Rules.Add(rule);
            return new JsonObject { ["check"] = c.Name, ["column"] = col, ["rule"] = rule.Describe() };
        }, cancel);

    [McpServerTool(Name = "set_fuzzy")]
    [Description("Matches rows with no shared key by how alike they are: each row's chosen columns become a character-trigram vector, and pairs scoring at least threshold (cosine 0 to 1) are matched one to one, best first. Used when the check has no keys.")]
    public Task<string> SetFuzzy(
        [Description("Turn fuzzy matching on or off.")] bool enabled,
        [Description("The (Old) columns that describe a row: [\"last_name\", \"first_name\", \"birth_date\"]. Default: every compared column.")] List<string>? columns = null,
        [Description("The lowest similarity matched, 0.5 to 1. Default 0.8.")] double? threshold = null,
        [Description("What columns hold, to clean them up first: {\"name\": \"name\", \"phone\": \"phone\"} (text, name, company, address, date_month_first, date_day_first, phone, postal_code, code). Optional.")] Dictionary<string, string>? kinds = null,
        [Description(CheckHelp)] string? check = null,
        CancellationToken cancel = default) =>
        Edit("set fuzzy matching", (s, doc) =>
        {
            var c = CheckIn(doc, check);
            var f = c.Fuzzy?.Clone() ?? new FuzzySpec();
            f.Enabled = enabled;
            if (columns != null) f.Columns = Names(columns).Select(x => Known(s, c, x)).ToList();
            if (threshold is { } t)
            {
                if (t is < 0.5 or > 1) throw new ArgumentException("threshold is from 0.5 to 1.");
                f.Threshold = t;
            }
            if (kinds != null)
            {
                foreach (var k in kinds.Values) Vectorizer.ParseKind(k);
                f.Kinds = kinds.Count == 0 ? null : kinds.ToDictionary(k => Known(s, c, k.Key), k => k.Value.Trim().ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);
            }
            c.Fuzzy = f;
            return new JsonObject
            {
                ["check"] = c.Name, ["fuzzy"] = f.Enabled, ["threshold"] = f.Threshold, ["matching"] = c.Matching,
                ["note"] = f.Enabled && c.Keys.Count > 0 ? "The check has keys, which win: set_keys [] to match fuzzily." : null,
            };
        }, cancel);

    [McpServerTool(Name = "set_accepted")]
    [Description("Sets the kinds of difference that are expected and don't fail the check (they still show, marked accepted): rounding, whitespace, case, date_format, number_format, punctuation, null_vs_empty, sign_flip, constant_offset, value_mapping, truncation, other. Replaces the list.")]
    public Task<string> SetAccepted(
        [Description("The kinds to accept: [\"whitespace\", \"date_format\"]. Empty for none.")] List<string> kinds,
        [Description(CheckHelp)] string? check = null,
        CancellationToken cancel = default) =>
        Edit("set the accepted differences", (s, doc) =>
        {
            var c = CheckIn(doc, check);
            c.Accept = kinds.Select(DiffKinds.Parse).Distinct().ToList();
            return new JsonObject { ["check"] = c.Name, ["accepted"] = new JsonArray(c.Accept.Select(k => (JsonNode)k).ToArray()) };
        }, cancel);

    // ───────────────────────────── running and results ─────────────────────────────

    [McpServerTool(Name = "run_check")]
    [Description("Runs a check: reads both sides, pairs the rows, compares every value and classes the differences. Gives the verdict (PASS or FAIL), the counts (equal, differing, only in Old, only in New), differences per column and the top difference classes; the person sees the full results in the window. Values are never in it unless the person allows.")]
    public async Task<string> RunCheck(
        [Description(CheckHelp)] string? check = null,
        CancellationToken cancel = default)
    {
        var c = await Run("read a check", s => CheckIn(s.Document, check).Clone(), cancel).ConfigureAwait(false);
        var result = await Task.Run(() => new ParityEngine(host.Connections).Run(c, cancel), cancel).ConfigureAwait(false);
        return await Run($"ran {c.Name}", s =>
        {
            s.Results[c.Name] = result;
            s.ShowResult(c.Name);
            return Brief(result, s.AgentsSeeValues, classes: 10).ToJsonString(Json.Options);
        }, cancel).ConfigureAwait(false);
    }

    [McpServerTool(Name = "run_all")]
    [Description("Runs every check in the suite (Run All): each check's verdict and counts, and whether the whole suite passes, as AVAParityCheck --run does in CI.")]
    public async Task<string> RunAll(CancellationToken cancel = default)
    {
        var checks = await Run("read the suite", s => s.Document.Checks.Select(c => c.Clone()).ToList(), cancel).ConfigureAwait(false);
        if (checks.Count == 0) throw new McpException("The suite has no checks yet: add_check or add_folder_checks first.");
        var engine = new ParityEngine(host.Connections);
        var results = await Task.Run(() => checks.Select(c => engine.Run(c, cancel)).ToList(), cancel).ConfigureAwait(false);
        return await Run("ran every check", s =>
        {
            foreach (var r in results) s.Results[r.Name] = r;
            s.ShowResult(s.Document.Current?.Name ?? results[0].Name);
            return new JsonObject
            {
                ["pass"] = results.All(r => r.Pass),
                ["passed"] = results.Count(r => r.Pass),
                ["failed"] = results.Count(r => !r.Pass),
                ["checks"] = new JsonArray(results.Select(r => (JsonNode)new JsonObject { ["check"] = r.Name, ["verdict"] = r.Verdict, ["result"] = r.Line(), ["classes"] = r.Classes.Count }).ToArray()),
            }.ToJsonString(Json.Options);
        }, cancel).ConfigureAwait(false);
    }

    [McpServerTool(Name = "get_summary", ReadOnly = true, Idempotent = true)]
    [Description("A check's last result: the verdict, counts, differences per column, the difference classes (top 20), warnings, and for folder checks each file's result. stale is true when the setup changed since it ran.")]
    public Task<string> GetSummary(
        [Description(CheckHelp)] string? check = null,
        CancellationToken cancel = default) =>
        Read("read a result", s =>
        {
            var (c, r) = ResultOf(s, check);
            var info = Brief(r, s.AgentsSeeValues, classes: 20);
            info["stale"] = r.Fingerprint != SuiteFile.Fingerprint(c) ? true : null;
            if (r.Files.Count > 0)
                info["files"] = new JsonArray(r.Files.Take(200).Select(f => (JsonNode)new JsonObject { ["file"] = f.Name, ["paired"] = f.Status, ["compared_as"] = f.Result != null ? f.Mode : null, ["result"] = f.Result?.Line() }).ToArray());
            return info;
        }, cancel);

    [McpServerTool(Name = "list_difference_classes", ReadOnly = true, Idempotent = true)]
    [Description("The last run's difference classes: differences grouped by column and pattern (rounding of N places, whitespace, case, date format, number format, punctuation, null vs empty, sign flip, constant offset, value mapping, truncation, other), each with its id, count and one example (masked unless values may be seen). Unaccepted ones first, most common first.")]
    public Task<string> ListDifferenceClasses(
        [Description(CheckHelp)] string? check = null,
        [Description("Only this column's classes. Optional.")] string? column = null,
        [Description("Only this kind (rounding, case…). Optional.")] string? kind = null,
        CancellationToken cancel = default) =>
        Read("listed difference classes", s =>
        {
            var (_, r) = ResultOf(s, check);
            var see = s.AgentsSeeValues;
            var k = kind is null ? null : DiffKinds.Parse(kind);
            var list = r.Classes.Where(c => (column is null || c.Column.Equals(column.Trim(), StringComparison.OrdinalIgnoreCase) || c.Column.EndsWith(":" + column.Trim(), StringComparison.OrdinalIgnoreCase)) && (k is null || c.Kind == k)).ToList();
            return new JsonObject
            {
                ["check"] = r.Name,
                ["classes"] = new JsonArray(list.Take(200).Select(c => (JsonNode)ClassJson(c, see, examples: 1)).ToArray()),
                ["more"] = list.Count > 200 ? $"{list.Count - 200} more: narrow it by column or kind." : null,
                ["values"] = see ? "shown" : "masked",
            };
        }, cancel);

    [McpServerTool(Name = "show_examples", ReadOnly = true, Idempotent = true)]
    [Description("Examples of differences: a class's examples (by its id), or a column's differing rows (key, Old value, New value). Values are masked (\"J*** S****\", digits as #) unless the person lets AI agents see values.")]
    public Task<string> ShowExamples(
        [Description("A difference class's id from list_difference_classes (\"C3\"). Or give column.")] string? class_id = null,
        [Description("A column: its differing rows. Or give class_id.")] string? column = null,
        [Description("How many, 1 to 20. Default 5.")] int max = 5,
        [Description(CheckHelp)] string? check = null,
        CancellationToken cancel = default) =>
        Read("read examples", s =>
        {
            if (max is < 1 or > MaxExamplesToAgent) throw new ArgumentException($"max is from 1 to {MaxExamplesToAgent}.");
            if ((class_id is null) == (column is null)) throw new ArgumentException("Give class_id or column, one of them.");
            var (_, r) = ResultOf(s, check);
            var see = s.AgentsSeeValues;
            var rows = new JsonArray();
            if (class_id != null)
            {
                var c = ClassIn(r, class_id);
                foreach (var x in c.Examples.Take(max)) rows.Add(Ex(x, see));
                // A class keeps a few examples; more come from the differing rows.
                if (rows.Count < max && r.Columns.IndexOf(c.Column) is var ci && ci >= 0)
                    foreach (var d in r.Rows.Where(d => d.Changed.Contains(ci) && c.Examples.All(e => e.Key != d.Key)))
                    {
                        if (rows.Count >= max) break;
                        if (Classify(d.Old[ci], d.New[ci], c)) rows.Add(Ex(new Example(d.Key, d.Old[ci], d.New[ci]), see));
                    }
                return new JsonObject { ["class"] = c.Id, ["label"] = c.Label, ["count"] = c.Count, ["examples"] = rows, ["values"] = see ? "shown" : "masked" };
            }
            var col = r.Columns.FindIndex(x => x.Equals(column!.Trim(), StringComparison.OrdinalIgnoreCase));
            if (col < 0) throw new ArgumentException($"{column} isn't a compared column. The columns: {string.Join(", ", r.Columns)}.");
            foreach (var d in r.Rows.Where(d => d.Changed.Contains(col)).Take(max)) rows.Add(Ex(new Example(d.Key, d.Old[col], d.New[col]), see));
            return new JsonObject { ["column"] = r.Columns[col], ["differing"] = r.ColumnCounts.GetValueOrDefault(r.Columns[col]), ["examples"] = rows, ["values"] = see ? "shown" : "masked" };
        }, cancel);

    [McpServerTool(Name = "explain_class", ReadOnly = true, Idempotent = true)]
    [Description("Explains a difference class in plain words: what the pattern is, how much of the check's differences it is, what usually causes it in a rebuild, the calls that would accept it if it's expected (a rule or set_accepted), and masked examples (and, for a value mapping, the mapping table).")]
    public Task<string> ExplainClass(
        [Description("The class's id from list_difference_classes (\"C1\").")] string class_id,
        [Description(CheckHelp)] string? check = null,
        CancellationToken cancel = default) =>
        Read("explained a class", s =>
        {
            var (spec, r) = ResultOf(s, check);
            var c = ClassIn(r, class_id);
            var see = s.AgentsSeeValues;
            var total = r.Classes.Sum(x => x.Count);
            var fixes = new JsonArray();
            var column = c.Column.Contains(':') ? c.Column[(c.Column.LastIndexOf(':') + 1)..] : c.Column;
            switch (c.Kind)
            {
                case DiffKinds.Rounding when System.Text.RegularExpressions.Regex.Match(c.Parameter, @"to (\d+) decimal") is { Success: true } m:
                    var places = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                    fixes.Add(Call("set_rule", new JsonObject { ["check"] = spec.Name, ["column"] = column, ["abs_tolerance"] = Math.Round(Math.Pow(10, -places) / 2 + Math.Pow(10, -places - 3), places + 3) }));
                    break;
                case DiffKinds.Whitespace: fixes.Add(Call("set_rule", new JsonObject { ["check"] = spec.Name, ["column"] = column, ["trim"] = true })); break;
                case DiffKinds.Case: fixes.Add(Call("set_rule", new JsonObject { ["check"] = spec.Name, ["column"] = column, ["ignore_case"] = true })); break;
                case DiffKinds.DateFormat: fixes.Add(Call("set_rule", new JsonObject { ["check"] = spec.Name, ["column"] = column, ["date"] = true })); break;
                case DiffKinds.NullVsEmpty: fixes.Add(Call("set_rule", new JsonObject { ["check"] = spec.Name, ["column"] = column, ["null_equals_empty"] = true })); break;
                case DiffKinds.NumberFormat: fixes.Add(Call("set_rule", new JsonObject { ["check"] = spec.Name, ["column"] = column, ["abs_tolerance"] = 0 })); break;
            }
            if (!c.Accepted)
                fixes.Add(Call("set_accepted", new JsonObject { ["check"] = spec.Name, ["kinds"] = new JsonArray([.. spec.Accept.Append(c.Kind).Distinct().Select(k => (JsonNode)k)]) }));
            var info = ClassJson(c, see, examples: 5);
            info["meaning"] = DiffKinds.Meaning(c.Kind);
            info["share"] = total == 0 ? null : $"{Math.Round(100.0 * c.Count / total, 1)}% of the check's {total} differing cells";
            info["column_differences"] = r.ColumnCounts.GetValueOrDefault(c.Column);
            info["likely_cause"] = DiffKinds.Advice(c.Kind);
            info["if_expected"] = fixes;
            if (c.Pairs.Count > 0)
                info["mapping"] = new JsonArray(c.Pairs.Take(20).Select(p => (JsonNode)new JsonObject { ["old"] = Mask.Show(p.Old, see), ["new"] = Mask.Show(p.New, see), ["count"] = p.Count }).ToArray());
            return info;
        }, cancel);

    [McpServerTool(Name = "list_unmatched", ReadOnly = true, Idempotent = true)]
    [Description("The rows found on one side only (no partner on the other): how many, and the first few keys (masked unless values may be seen). Rows only in Old are usually dropped by the new system; rows only in New, added by it (or a key that changed).")]
    public Task<string> ListUnmatched(
        [Description("old (rows only in Old) or new (rows only in New).")] string side,
        [Description("How many keys, 1 to 20. Default 10.")] int max = 10,
        [Description(CheckHelp)] string? check = null,
        CancellationToken cancel = default) =>
        Read("listed unmatched rows", s =>
        {
            if (max is < 1 or > MaxExamplesToAgent) throw new ArgumentException($"max is from 1 to {MaxExamplesToAgent}.");
            var (_, r) = ResultOf(s, check);
            var (count, rows) = side.Trim().ToLowerInvariant() switch
            {
                "old" => (r.OnlyOld, r.OnlyOldRows),
                "new" => (r.OnlyNew, r.OnlyNewRows),
                _ => throw new ArgumentException("side is old or new."),
            };
            return new JsonObject
            {
                ["side"] = side.Trim().ToLowerInvariant(), ["count"] = count,
                ["keys"] = new JsonArray(rows.Take(max).Select(x => (JsonNode)Mask.Show(x.Key, s.AgentsSeeValues)).ToArray()),
                ["values"] = s.AgentsSeeValues ? "shown" : "masked",
            };
        }, cancel);

    [McpServerTool(Name = "export_report")]
    [Description("Writes the last results as a report in the working folder: .xlsx (a summary sheet and a sheet per check, changed cells shaded) or .html. The report holds the real values, for the person: if they haven't let AI agents see values, read_file won't open it for you. Won't write over a file it didn't write unless overwrite is true.")]
    public Task<string> ExportReport(
        [Description("The file, relative to the working folder: \"reports/parity.xlsx\" or \"reports/parity.html\".")] string path,
        [Description("The checks to include. Default: every check that has run.")] List<string>? checks = null,
        [Description("Write over an existing file. Default false.")] bool overwrite = false,
        CancellationToken cancel = default) =>
        Read("exported a report", s =>
        {
            var full = _files.Resolve(path, "A report", ".xlsx", ".html");
            _files.CheckWritable(full, overwrite);
            var doc = s.Document;
            var names = checks is { Count: > 0 } ? checks.Select(n => CheckIn(doc, n).Name).ToList() : doc.Checks.Select(c => c.Name).Where(s.Results.ContainsKey).ToList();
            var results = names.Select(n => s.Results.TryGetValue(n, out var r) ? r : throw new InvalidOperationException($"{n} hasn't run yet: run_check or run_all first.")).ToList();
            if (results.Count == 0) throw new InvalidOperationException("No check has run yet: run_all first.");
            Report.Write(full, results, s.FilePath is { } f ? System.IO.Path.GetFileNameWithoutExtension(f) : "AVA Parity Check report");
            _files.Wrote(full);
            if (!s.AgentsSeeValues) lock (_hiddenExports) _hiddenExports.Add(full);
            return new JsonObject { ["exported"] = Relative(full), ["checks"] = results.Count, ["passed"] = results.Count(r => r.Pass) };
        }, cancel);

    [McpServerTool(Name = "render_view", ReadOnly = true, Idempotent = true)]
    [Description("A picture of a check's results as the window shows them: the verdict and counts, differences per column, the difference classes and the first differing rows side by side with the changed cells highlighted (values masked unless the person allows), with a text summary beside it. Look at it to check what you report.")]
    public async Task<CallToolResult> RenderView(
        [Description(CheckHelp)] string? check = null,
        [Description("Scale, from 0.3 to 2. Default 1.")] double scale = 1,
        CancellationToken cancel = default)
    {
        if (scale is < 0.3 or > 2) throw new McpException("scale is from 0.3 to 2.");
        var (png, text) = await Run("looked at the results", s =>
        {
            var doc = s.Document;
            var c = CheckIn(doc, check);
            s.Results.TryGetValue(c.Name, out var r);
            return (host.Library.Picture(doc, c.Name, r, s.AgentsSeeValues, scale, host.Root), r is null ? $"{c.Name}: not run yet (run_check)." : $"{c.Name}: {r.Line()}");
        }, cancel).ConfigureAwait(false);
        return new CallToolResult { Content = [ImageContentBlock.FromBytes(png, "image/png"), new TextContentBlock { Text = text }] };
    }

    // ───────────────────────────── databases ─────────────────────────────

    [McpServerTool(Name = "list_connections", ReadOnly = true, Idempotent = true)]
    [Description("The database connections the person has saved, by name (engine and server, never passwords), for sql sides and add_count_check.")]
    public Task<string> ListConnections(CancellationToken cancel = default) =>
        Read("listed connections", _ => new JsonObject
        {
            ["saved"] = new JsonArray(host.Connections.All.Select(c => (JsonNode)new JsonObject
            {
                ["name"] = c.Name,
                ["engine"] = Db.DisplayName(c.Engine),
                ["connection"] = c.Redacted,
                ["note"] = c.Note,
            }).ToArray()),
        }, cancel);

    [McpServerTool(Name = "add_connection")]
    [Description("Adds a database connection by name for this session (save keeps it for next time too), for sql sides to name. Its connection string is never shown again, only the server and database.")]
    public async Task<string> AddConnection(
        [Description("A name for it: \"legacy\".")] string name,
        [Description("SQL Server, PostgreSQL or SQLite.")] string engine,
        [Description("The ADO.NET connection string: \"Server=db1;Database=Claims;Integrated Security=true;TrustServerCertificate=true\", \"Host=db1;Database=claims;Username=reader;Password=…\", \"Data Source=claims.db\".")] string connection_string,
        [Description("Keep it in the person's connections for next time. Default false.")] bool save = false,
        [Description("A note on what it is. Optional.")] string? note = null,
        CancellationToken cancel = default)
    {
        var e = Wrap(() => Db.ParseEngine(engine));
        try
        {
            await Task.Run(() => Db.Test(e, connection_string), cancel).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or ArgumentException or InvalidOperationException)
        {
            throw new McpException($"Couldn't connect to the {Db.DisplayName(e)} database: {ex.Message}");
        }
        var c = new DataConnection { Name = name, Provider = e.ToString(), ConnectionString = connection_string, Note = note };
        Wrap(() => { host.Connections.Put(c, save); return true; });
        return new JsonObject { ["added"] = c.Name, ["engine"] = Db.DisplayName(e), ["connection"] = c.Redacted, ["saved"] = save }.ToJsonString(Json.Options);
    }

    // ───────────────────────────── files ─────────────────────────────

    [McpServerTool(Name = "list_files", ReadOnly = true, Idempotent = true)]
    [Description("Lists files in the working folder (or a folder inside it): extracts (.csv, .xlsx), suites (.parity), SQLite databases, queries (.qry). Optionally only those matching a pattern such as \"*.csv\", and through sub-folders. Names and sizes only.")]
    public Task<string> ListFiles(
        [Description("A folder inside the working folder. Default: the working folder.")] string folder = ".",
        [Description("A file name pattern, such as \"*.csv\" or \"*.parity\". Default: every file.")] string pattern = "*",
        [Description("Look through sub-folders too. Default false.")] bool recursive = false,
        CancellationToken cancel = default) =>
        Read("listed files", _ =>
        {
            var full = folder is "." or "" ? _files.Root : _files.Resolve(folder);
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"There's no folder {folder} in the working folder.");
            var skip = new[] { "bin", "obj", "node_modules", ".git", ".vs", ".idea" };
            var files = Directory.EnumerateFiles(full, pattern, new EnumerationOptions { RecurseSubdirectories = recursive, IgnoreInaccessible = true })
                .Where(f => !System.IO.Path.GetRelativePath(full, f).Split(System.IO.Path.DirectorySeparatorChar).Any(part => skip.Contains(part, StringComparer.OrdinalIgnoreCase)))
                .Order(StringComparer.Ordinal).Take(501).ToList();
            var folders = recursive ? [] : Directory.EnumerateDirectories(full).Select(System.IO.Path.GetFileName).Where(n => n is not null && !skip.Contains(n, StringComparer.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).Take(200).ToList();
            return new JsonObject
            {
                ["folder"] = System.IO.Path.GetRelativePath(_files.Root, full).Replace('\\', '/'),
                ["folders"] = new JsonArray(folders.Select(f => (JsonNode)f!).ToArray()),
                ["files"] = new JsonArray(files.Take(500).Select(f => (JsonNode)new JsonObject { ["path"] = System.IO.Path.GetRelativePath(_files.Root, f).Replace('\\', '/'), ["bytes"] = new FileInfo(f).Length }).ToArray()),
                ["more"] = files.Count > 500 ? "More than 500: narrow it with a pattern or a folder." : null,
            };
        }, cancel);

    /// <summary>How many characters read_file returns at most in one call.</summary>
    internal const int ReadLimit = 60_000;

    /// <summary>Files that hold compared data: read_file keeps them from agents unless values may be seen.</summary>
    private static readonly string[] DataExtensions = [".csv", ".tsv", ".xlsx", ".xls", ".db", ".sqlite", ".sqlite3", ".json", ".txt", ".dat"];

    [McpServerTool(Name = "read_file", ReadOnly = true, Idempotent = true)]
    [Description("Reads a text file in the working folder (a spec, notes on what the systems should produce, a suite), with its lines numbered. Data files (extracts, any file a check compares, reports) are only readable when the person lets AI agents see values. A long file comes in pieces: give start_line to read on.")]
    public Task<string> ReadFile(
        [Description("The file, relative to the working folder.")] string path,
        [Description("The first line to read, from 1. Default 1.")] int start_line = 1,
        [Description("At most this many lines. Default 600.")] int max_lines = 600,
        CancellationToken cancel = default) =>
        Read("read a file", s =>
        {
            var full = _files.Resolve(path);
            if (!File.Exists(full)) throw new FileNotFoundException($"There's no {path} in the working folder. list_files shows what is there.");
            if (!s.AgentsSeeValues)
            {
                lock (_hiddenExports)
                    if (_hiddenExports.Contains(full))
                        throw new UnauthorizedAccessException($"{path} is a report with the compared values in it, which the person hasn't let AI agents see.");
                var compared = s.Document.Checks.SelectMany(c => new[] { c.Old.Path, c.New.Path }).OfType<string>()
                    .Any(p => string.Equals(p, full, StringComparison.Ordinal) || full.StartsWith(p.TrimEnd('/', '\\') + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal));
                if (compared || DataExtensions.Contains(System.IO.Path.GetExtension(full).ToLowerInvariant()))
                    throw new UnauthorizedAccessException($"{path} holds data that may be about people, which the person hasn't let AI agents see (AI › Let AI Agents See Values). list_columns gives its columns and row count; the classes and masked examples explain the differences.");
            }
            var info = new FileInfo(full);
            if (info.Length > 20_000_000) throw new IOException($"{path} is {info.Length / 1_000_000} MB: too big to read here.");
            var bytes = File.ReadAllBytes(full);
            if (bytes.Take(8000).Any(b => b == 0)) throw new NotSupportedException($"{path} isn't text (it has binary data in it).");
            var all = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n").Split('\n');
            if (start_line < 1 || start_line > Math.Max(1, all.Length)) throw new ArgumentException($"start_line is from 1 to {all.Length}.");
            var take = Math.Clamp(max_lines, 1, 5000);
            var text = new StringBuilder();
            var last = start_line - 1;
            for (var i = start_line - 1; i < all.Length && i < start_line - 1 + take; i++)
            {
                var line = $"{i + 1,5}  {all[i]}\n";
                if (text.Length + line.Length > ReadLimit && text.Length > 0) break;
                text.Append(line);
                last = i + 1;
            }
            return new JsonObject
            {
                ["path"] = System.IO.Path.GetRelativePath(_files.Root, full).Replace('\\', '/'),
                ["lines"] = all.Length, ["from"] = start_line, ["to"] = last,
                ["text"] = text.ToString(),
                ["more"] = last < all.Length ? $"Lines {last + 1} to {all.Length} remain: call again with start_line {last + 1}." : null,
            };
        }, cancel);

    // ───────────────────────────── history ─────────────────────────────

    [McpServerTool(Name = "undo")]
    [Description("Takes back the last change to the suite's setup (anyone's: the person's or an agent's), as Ctrl+Z does.")]
    public Task<string> Undo(CancellationToken cancel = default) =>
        Read("undid a change", s =>
        {
            if (!s.History.CanUndo) throw new InvalidOperationException("There's nothing to undo.");
            var what = s.History.UndoLabel;
            s.History.Undo();
            s.Refresh();
            return new JsonObject { ["undone"] = what, ["checks"] = s.Document.Checks.Count };
        }, cancel);

    [McpServerTool(Name = "redo")]
    [Description("Puts back the change undo last took back.")]
    public Task<string> Redo(CancellationToken cancel = default) =>
        Read("redid a change", s =>
        {
            if (!s.History.CanRedo) throw new InvalidOperationException("There's nothing to redo.");
            var what = s.History.RedoLabel;
            s.History.Redo();
            s.Refresh();
            return new JsonObject { ["redone"] = what, ["checks"] = s.Document.Checks.Count };
        }, cancel);

    // ───────────────────────────── helpers ─────────────────────────────

    private static string Matching(CheckSpec c) => c.Old.ResolvedKind switch { "folder" => "folder", "text" => "lines", _ => c.Matching };

    private static JsonObject Call(string tool, JsonObject args) => new() { ["tool"] = tool, ["args"] = args };

    private string Relative(string full) => System.IO.Path.GetRelativePath(host.Root, full).Replace('\\', '/');

    private JsonObject Summary(IParitySession s) => new()
    {
        ["file"] = s.FilePath is { } f ? Relative(f) : null,
        ["changed"] = s.History.IsDirty,
        ["agents_see_values"] = s.AgentsSeeValues,
    };

    private JsonObject CheckLine(IParitySession s, CheckSpec c)
    {
        var o = new JsonObject
        {
            ["name"] = c.Name,
            ["old"] = c.Old.Describe(host.Root),
            ["new"] = c.New.Describe(host.Root),
            ["matching"] = Matching(c),
        };
        if (c.Keys.Count > 0) o["keys"] = new JsonArray(c.Keys.Select(k => (JsonNode)k).ToArray());
        if (s.Results.TryGetValue(c.Name, out var r))
            o["last"] = new JsonObject { ["verdict"] = r.Verdict, ["result"] = r.Line(), ["stale"] = r.Fingerprint != SuiteFile.Fingerprint(c) ? true : null };
        return o;
    }

    private JsonObject Setup(IParitySession s, CheckSpec c) => new()
    {
        ["name"] = c.Name,
        ["note"] = c.Note,
        ["old"] = SideJson(c.Old),
        ["new"] = SideJson(c.New),
        ["matching"] = Matching(c),
        ["keys"] = new JsonArray(c.Keys.Select(k => (JsonNode)k).ToArray()),
        ["mapping"] = JsonSerializer.SerializeToNode(c.Mapping),
        ["ignored"] = new JsonArray(c.Ignored.Select(k => (JsonNode)k).ToArray()),
        ["rules"] = new JsonArray(c.Rules.Select(r => (JsonNode)new JsonObject { ["column"] = r.Column, ["rule"] = r.Describe() }).ToArray()),
        ["fuzzy"] = c.Fuzzy is { } f ? new JsonObject { ["enabled"] = f.Enabled, ["columns"] = new JsonArray(f.Columns.Select(k => (JsonNode)k).ToArray()), ["threshold"] = f.Threshold } : null,
        ["accepted"] = new JsonArray(c.Accept.Select(k => (JsonNode)k).ToArray()),
        ["last"] = s.Results.TryGetValue(c.Name, out var r) ? r.Line() : null,
    };

    private JsonObject SideJson(SideSpec side) => new()
    {
        ["kind"] = side.ResolvedKind,
        ["path"] = side.Path is { } p ? Relative(p) : null,
        ["sheet"] = side.Sheet,
        ["connection"] = side.Connection,
        ["sql"] = side.Sql,
    };

    /// <summary>A result as run_check and get_summary give it: counts, per-column differences and the top classes.</summary>
    private static JsonObject Brief(CheckResult r, bool see, int classes) => new()
    {
        ["check"] = r.Name,
        ["verdict"] = r.Verdict,
        ["pass"] = r.Pass,
        ["result"] = r.Line(),
        ["error"] = r.Error,
        ["matching"] = r.Matching,
        ["old_rows"] = r.OldRows,
        ["new_rows"] = r.NewRows,
        ["equal"] = r.Equal,
        ["differing"] = r.Differing,
        ["only_in_old"] = r.OnlyOld,
        ["only_in_new"] = r.OnlyNew,
        ["accepted_rows"] = r.AcceptedRows > 0 ? r.AcceptedRows : null,
        ["columns_only_in_old"] = r.ColumnsOnlyOld.Count > 0 ? new JsonArray(r.ColumnsOnlyOld.Select(c => (JsonNode)c).ToArray()) : null,
        ["columns_only_in_new"] = r.ColumnsOnlyNew.Count > 0 ? new JsonArray(r.ColumnsOnlyNew.Select(c => (JsonNode)c).ToArray()) : null,
        ["column_differences"] = new JsonObject(r.ColumnCounts.Where(x => x.Value > 0).OrderByDescending(x => x.Value).Take(100).Select(x => KeyValuePair.Create(x.Key, (JsonNode?)x.Value))),
        ["classes"] = new JsonArray(r.Classes.Take(classes).Select(c => (JsonNode)new JsonObject { ["id"] = c.Id, ["label"] = c.Label, ["count"] = c.Count, ["accepted"] = c.Accepted ? true : null }).ToArray()),
        ["more_classes"] = r.Classes.Count > classes ? r.Classes.Count - classes : null,
        ["warnings"] = r.Warnings.Count > 0 ? new JsonArray(r.Warnings.Take(10).Select(w => (JsonNode)w).ToArray()) : null,
        ["seconds"] = r.Seconds,
    };

    private static JsonObject ClassJson(DiffClass c, bool see, int examples) => new()
    {
        ["id"] = c.Id,
        ["column"] = c.Column,
        ["kind"] = c.Kind,
        ["pattern"] = c.Parameter.Length > 0 ? c.Parameter : null,
        ["label"] = c.Label,
        ["count"] = c.Count,
        ["accepted"] = c.Accepted ? true : null,
        ["examples"] = new JsonArray(c.Examples.Take(examples).Select(x => (JsonNode)Ex(x, see)).ToArray()),
    };

    private static JsonObject Ex(Example x, bool see) => new() { ["key"] = Mask.Show(x.Key, see), ["old"] = Mask.Show(x.Old, see), ["new"] = Mask.Show(x.New, see) };

    /// <summary>Whether a pair of values falls in <paramref name="c"/>'s class, alone (offsets and mappings need the column: they're taken as they are).</summary>
    private static bool Classify(string a, string b, DiffClass c)
    {
        var d = new CellDiff(0, 0, "", a, b);
        Classifier.Classify(d);
        return d.Kind == c.Kind && d.Parameter == c.Parameter || c.Kind is DiffKinds.ConstantOffset or DiffKinds.ValueMapping or DiffKinds.Other && d.Kind == DiffKinds.Other;
    }

    private static DiffClass ClassIn(CheckResult r, string id) =>
        r.Classes.FirstOrDefault(c => c.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException(r.Classes.Count == 0 ? $"{r.Name} has no difference classes." : $"There's no class \"{id}\" in {r.Name}: its classes are C1 to C{r.Classes.Count} (list_difference_classes).");

    private static (CheckSpec Check, CheckResult Result) ResultOf(IParitySession s, string? check)
    {
        var c = CheckIn(s.Document, check);
        return s.Results.TryGetValue(c.Name, out var r) ? (c, r) : throw new InvalidOperationException($"{c.Name} hasn't run yet: run_check first.");
    }

    private static CheckSpec CheckIn(Suite doc, string? name)
    {
        if (name is null)
            return doc.Current ?? throw new InvalidOperationException("The suite has no checks yet: add_check (or add_folder_checks) first.");
        return doc.Find(name) ?? throw new ArgumentException(doc.Checks.Count == 0
            ? $"There's no check \"{name}\": the suite has none yet."
            : $"There's no check \"{name}\". The checks: {string.Join(", ", doc.Checks.Select(c => c.Name))}.");
    }

    /// <summary>A column named by an agent, spelled as Old spells it when the last run knows Old's columns.</summary>
    private static string Known(IParitySession s, CheckSpec c, string column)
    {
        var name = column.Trim();
        if (name.Length == 0) throw new ArgumentException("A column name is empty.");
        if (s.Results.TryGetValue(c.Name, out var r) && r.OldColumns.Count > 0 && r.Files.Count == 0)
        {
            var hit = r.OldColumns.FirstOrDefault(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
            if (r.NewColumns.Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return name;
            throw new ArgumentException($"Neither side has a column \"{name}\". Old's columns: {string.Join(", ", r.OldColumns)}.");
        }
        return name;
    }

    private static List<string> Names(IEnumerable<string>? names) =>
        (names ?? []).Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>A side from an agent's description: paths inside the working folder, made absolute; the kind checked.</summary>
    private SideSpec MakeSide(SideArg a, string which)
    {
        var side = new SideSpec { Kind = a.Kind?.Trim().ToLowerInvariant(), Sheet = a.Sheet, Connection = a.Connection?.Trim(), Sql = a.Sql };
        if (a.Path is { Length: > 0 } p) side.Path = _files.Resolve(p);
        var kind = side.ResolvedKind;
        if (kind is not ("csv" or "xlsx" or "text" or "folder" or "sql" or "qry")) throw new ArgumentException($"The {which} side's kind \"{a.Kind}\" isn't one of csv, xlsx, text, folder, sql, qry.");
        switch (kind)
        {
            case "folder":
                if (side.Path is null || !Directory.Exists(side.Path)) throw new DirectoryNotFoundException($"The {which} side's folder {a.Path} isn't in the working folder.");
                break;
            case "sql":
                if (string.IsNullOrWhiteSpace(side.Sql)) throw new ArgumentException($"The {which} side is sql: give its SELECT (sql).");
                if (side.Connection is null && side.Path is null) throw new ArgumentException($"The {which} side is sql: give a saved connection's name (connection) or a SQLite file (path).");
                if (side.Connection is { } name) host.Connections.Get(name);
                else if (!File.Exists(side.Path)) throw new FileNotFoundException($"The {which} side's database {a.Path} isn't in the working folder.");
                break;
            default:
                if (side.Path is null) throw new ArgumentException($"The {which} side needs a path.");
                if (!File.Exists(side.Path)) throw new FileNotFoundException($"The {which} side's file {a.Path} isn't in the working folder. list_files shows what is there.");
                if (side.Connection is { } c) host.Connections.Get(c);
                break;
        }
        return side;
    }

    /// <summary>Both sides read into tables, off the window's thread.</summary>
    private async Task<(TextTable Old, TextTable New)> Load(CheckSpec c, CancellationToken cancel)
    {
        try
        {
            return await Task.Run(() => (Sources.Load(c.Old, host.Connections), Sources.Load(c.New, host.Connections)), cancel).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new McpException(ParityEngine.Explain(e), e);
        }
    }

    private static void Discardable(IParitySession s, bool discard)
    {
        if (s.History.IsDirty && !discard)
            throw new InvalidOperationException("The open suite has changes that haven't been saved. Save it first (save_suite), or call again with discard_changes true to throw them away.");
    }

    private static T Wrap<T>(Func<T> work)
    {
        try
        {
            return work();
        }
        catch (Exception e) when (e is not McpException and not OperationCanceledException)
        {
            throw new McpException(Explain(e), e);
        }
    }

    /// <summary>Runs a call that changes nothing (or replaces the suite wholesale) and answers in JSON.</summary>
    private Task<string> Read(string action, Func<IParitySession, JsonObject> work, CancellationToken cancel) =>
        Run(action, s => work(s).ToJsonString(Json.Options), cancel);

    /// <summary>
    /// Runs a change as one undo step: the work changes a copy of the suite, and only if it succeeds does the copy
    /// become the suite. A call that fails leaves the suite as it was.
    /// </summary>
    private Task<string> Edit(string label, Func<IParitySession, Suite, JsonObject> work, CancellationToken cancel) =>
        Run(label, s =>
        {
            var before = SuiteFile.ToJson(s.Document);
            var doc = s.Document;
            var result = work(s, doc);
            if (SuiteFile.ToJson(doc) == before)
            {
                result["unchanged"] = true;
                return result.ToJsonString(Json.Options);
            }
            s.Apply(doc, "AI: " + label);
            s.Refresh();
            return result.ToJsonString(Json.Options);
        }, cancel);

    private async Task<T> Run<T>(string action, Func<IParitySession, T> work, CancellationToken cancel)
    {
        try
        {
            return await host.RunAsync(action, work, cancel).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not McpException and not OperationCanceledException)
        {
            throw new McpException(Explain(e), e);
        }
    }

    /// <summary>Asks the person (MCP elicitation; the in-app chat shows buttons). Throws if they say no or can't be asked.</summary>
    private static async Task Confirm(McpServer server, string question, CancellationToken cancel)
    {
        ElicitResult answer;
        try
        {
            answer = await server.ElicitAsync(new ElicitRequestParams
            {
                Message = question,
                RequestedSchema = new ElicitRequestParams.RequestSchema { Properties = { } },
            }, cancel).ConfigureAwait(false);
        }
        catch (Exception e) when (e is McpException or InvalidOperationException or NotSupportedException)
        {
            throw new McpException($"{question} The person couldn't be asked ({e.Message}), so nothing was changed.");
        }
        if (answer.Action != "accept")
            throw new McpException($"The person said no: {question.Replace(" Go ahead?", "", StringComparison.Ordinal)}. Nothing was changed. Ask them what they want.");
    }

    internal static string Explain(Exception e) => e switch
    {
        ArgumentException or InvalidOperationException or FormatException or NotSupportedException or IOException
            or UnauthorizedAccessException or ParityBusyException or JsonException or InvalidDataException or KeyNotFoundException => e.Message,
        System.Data.Common.DbException => $"The database said: {e.Message}",
        _ => $"Something went wrong ({e.GetType().Name}): {e.Message}",
    };
}

/// <summary>Names that go into SQL as written (tables in add_count_check) must be plain names.</summary>
internal static class Guard
{
    public static string Name(string name)
    {
        var n = name.Trim();
        if (n.Length == 0 || n.Length > 128 || !n.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or ' ' or '$' or '#'))
            throw new ArgumentException($"\"{name}\" isn't a plain table name.");
        return n;
    }
}
