using System.ComponentModel;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace AVAParityCheck.Agents.Mcp;

/// <summary>
/// Saved recipes, served as MCP prompts: short step-by-step plans for comparisons agents are often asked for, written
/// with the real tool names and arguments. Each step that calls a tool shows the call on a line of its own,
/// "→ tool {arguments}", so an agent can follow it as it is or adapt it (the tests run every recipe through the
/// server, call by call, against the samples folder, so a recipe that stops working fails the build). The defaults
/// name the samples' files (samples/): members_old.csv and members_new.csv, claims, providers, folders/old and
/// folders/new, legacy.db and rebuilt.db.
/// </summary>
[McpServerPromptType]
public static class Recipes
{
    /// <summary>The marker that starts a step's tool call in a recipe's text.</summary>
    public const string CallMarker = "→ ";

    [McpServerPrompt(Name = "compare_by_key", Title = "Compare two extracts by key")]
    [Description("Compares an old and a new extract (CSV or .xlsx) whose rows share a key: reads their columns, pairs renamed ones, runs the comparison and explains the biggest differences.")]
    public static string CompareByKey(
        [Description("The old system's file (default \"members_old.csv\").")] string? old_file = null,
        [Description("The new system's file (default \"members_new.csv\").")] string? new_file = null,
        [Description("The key column (default \"member_id\").")] string? key = null)
    {
        var o = Or(old_file, "members_old.csv");
        var n = Or(new_file, "members_new.csv");
        var k = Or(key, "member_id");
        var r = new Recipe($"Compare {o} (Old) with {n} (New), pairing rows by {k}.");
        r.Step("Add the check.", "add_check", new { name = "extract by key", old = new { path = o }, @new = new { path = n }, keys = new[] { k } });
        r.Step("Read both sides' columns and row counts (never their values).", "list_columns", new { check = "extract by key" });
        r.Step("Let the checker suggest renamed columns and confirm the key.", "suggest_setup", new { check = "extract by key" });
        r.Step("Pair the renamed columns it found (the samples' gender became sex; use what suggest_setup says for your files).", "set_mapping", new { check = "extract by key", mapping = new Dictionary<string, string> { ["gender"] = "sex" } });
        r.Step("Run it.", "run_check", new { check = "extract by key" });
        r.Step("The differences, grouped by pattern, biggest first.", "list_difference_classes", new { check = "extract by key" });
        r.Step("Explain the biggest class.", "explain_class", new { check = "extract by key", class_id = "C1" });
        r.Step("See what the person sees.", "render_view", new { check = "extract by key" });
        return r.Text("Tell the person the verdict and the counts (equal, differing, only in Old, only in New), then each of the top classes in a line: what changed, how many rows, and whether it looks like an intended change (a new code table, a new date format) or a defect (amounts flipped, text cut short). Offer to accept the intended ones (set_accepted or set_rule) and run it again.");
    }

    [McpServerPrompt(Name = "compare_without_key", Title = "Compare two extracts with no shared key")]
    [Description("Compares extracts whose rows have no shared key (the new system made new ids): rows are matched by how alike they are, with character-trigram vectors, one to one above a threshold.")]
    public static string CompareWithoutKey(
        [Description("The old system's file (default \"providers_old.csv\").")] string? old_file = null,
        [Description("The new system's file (default \"providers_new.csv\").")] string? new_file = null)
    {
        var o = Or(old_file, "providers_old.csv");
        var n = Or(new_file, "providers_new.csv");
        var r = new Recipe($"Compare {o} with {n}, which share no key.");
        r.Step("Add the check without keys.", "add_check", new { name = "no key", old = new { path = o }, @new = new { path = n } });
        r.Step("Columns, and what the checker suggests: no key is unique and shared, so it suggests fuzzy matching.", "suggest_setup", new { check = "no key" });
        r.Step("Pair renamed columns, and leave out the new system's own id (the samples' provider_name became name; provider_ref is new).", "set_mapping", new { check = "no key", mapping = new Dictionary<string, string> { ["provider_name"] = "name" } });
        r.Step(null, "set_ignored", new { check = "no key", columns = new[] { "provider_ref" } });
        r.Step("Match fuzzily on the columns that describe a row; name cleans names up first (titles, \"Last, First\").", "set_fuzzy", new
        {
            check = "no key", enabled = true, columns = new[] { "provider_name", "specialty", "city" }, threshold = 0.6,
            kinds = new Dictionary<string, string> { ["provider_name"] = "name" },
        });
        r.Step("Run it.", "run_check", new { check = "no key" });
        r.Step("Rows that found no partner: dropped or added by the new system, or too different to match.", "list_unmatched", new { check = "no key", side = "old" });
        r.Step(null, "list_unmatched", new { check = "no key", side = "new" });
        r.Step("What differs in the matched rows.", "list_difference_classes", new { check = "no key" });
        return r.Text("Say how many rows matched and with what similarity (the Differences tab shows each pair's score), how many found no partner on each side, and what differs in the matched ones. If good pairs were missed, lower the threshold a little (set_fuzzy threshold) or choose fewer, steadier columns; if wrong pairs were made, raise it.");
    }

    [McpServerPrompt(Name = "explain_top_differences", Title = "Explain the top differences")]
    [Description("Runs the selected check and explains its biggest difference classes in plain words: what each pattern is, how much of the differences it is, its likely cause, and what would accept it if it's expected.")]
    public static string ExplainTopDifferences(
        [Description("The check (default: the selected one).")] string? check = null)
    {
        var r = new Recipe(check is null ? "Explain the selected check's differences." : $"Explain {check}'s differences.");
        r.Step("Which checks there are, and which is selected.", "get_suite", new { });
        r.Step("Run it (again, if its setup changed).", "run_check", Args(check));
        r.Step("The classes, biggest first.", "list_difference_classes", Args(check));
        r.Step("Explain the first few.", "explain_class", Args(check, ("class_id", "C1")));
        r.Step(null, "explain_class", Args(check, ("class_id", "C2")));
        r.Step("A few more examples of the biggest (masked unless the person allows values).", "show_examples", Args(check, ("class_id", "C1"), ("max", 8)));
        return r.Text("Explain the classes as you would to the person signing off the cutover: for each, the column, the pattern (rounded to 1 place, dates a day late, M became Male), how many rows, the likely cause, and whether it blocks cutover. Group the expected ones and the suspicious ones. Offer the calls in each explanation's if_expected to accept the expected ones.");
    }

    [McpServerPrompt(Name = "suite_from_folders", Title = "A golden-master suite from a folder pair")]
    [Description("Builds a suite with one check per file found in both an old and a new output folder (tables by key where the key is there, text files line by line), runs it, and saves it for CI.")]
    public static string SuiteFromFolders(
        [Description("The old system's output folder (default \"folders/old\").")] string? old_folder = null,
        [Description("The new system's output folder (default \"folders/new\").")] string? new_folder = null,
        [Description("A key for the table files that have it (default \"plan_code\").")] string? key = null)
    {
        var o = Or(old_folder, "folders/old");
        var n = Or(new_folder, "folders/new");
        var k = Or(key, "plan_code");
        var r = new Recipe($"Build a golden-master suite from {o} and {n}.");
        r.Step("Start a fresh suite (ask the person first if the open one has unsaved changes).", "new_suite", new { discard_changes = true });
        r.Step("One check per file in both folders; files in only one are listed.", "add_folder_checks", new { old_folder = o, new_folder = n, keys = new[] { k } });
        r.Step("Run them all.", "run_all", new { });
        r.Step("Look at each failing check (the samples' summary.txt is compared line by line).", "get_summary", new { check = "summary.txt" });
        r.Step(null, "list_difference_classes", new { check = "summary.txt" });
        r.Step("Save the suite so CI can run it: AVAParityCheck --run suites/golden.parity exits 1 when a check fails.", "save_suite", new { path = "suites/golden.parity", overwrite = true });
        return r.Text("Tell the person which files are in only one folder (a report the new system no longer writes, or a new one), which checks pass and which fail and why, and how to run the suite in CI.");
    }

    [McpServerPrompt(Name = "migration_row_counts", Title = "Check a migration's row counts by table")]
    [Description("Compares the number of rows in every table of an old database and its migrated copy: a check keyed by table name, whose differing rows are the tables whose counts don't match.")]
    public static string MigrationRowCounts(
        [Description("The old database: a saved connection's name or a SQLite file (default \"legacy.db\").")] string? old_database = null,
        [Description("The new database, the same way (default \"rebuilt.db\").")] string? new_database = null)
    {
        var o = Or(old_database, "legacy.db");
        var n = Or(new_database, "rebuilt.db");
        var r = new Recipe($"Check that every table of {o} arrived in {n} with all its rows.");
        r.Step("If the databases are servers, find their saved connections.", "list_connections", new { });
        r.Step("A check of every table's row count, Old against New.", "add_count_check", new { name = "row counts", old_database = o, new_database = n });
        r.Step(null, "run_check", new { check = "row counts" });
        r.Step("Tables whose counts differ are differing rows; a table missing in New is only in Old.", "show_examples", new { check = "row counts", column = "row_count", max = 20 });
        r.Step(null, "list_unmatched", new { check = "row counts", side = "old" });
        return r.Text("List the tables whose counts differ, with Old's and New's counts and the difference, and any table missing in New. Row counts only prove rows arrived, not that they're right: offer a check per important table that compares the rows themselves (add_check with a sql side on each database).");
    }

    [McpServerPrompt(Name = "triage_failing_suite", Title = "Triage a failing suite")]
    [Description("Opens a suite, runs every check, and for each failing one finds the biggest difference classes and their likely causes, then writes a report for the person.")]
    public static string TriageFailingSuite(
        [Description("The .parity file (default \"suites/sample.parity\").")] string? suite = null)
    {
        var s = Or(suite, "suites/sample.parity");
        var r = new Recipe($"Find out why {s} fails.");
        r.Step("Open it (ask the person first if the open suite has unsaved changes).", "open_suite", new { path = s, discard_changes = true });
        r.Step("Run every check.", "run_all", new { });
        r.Step("For each failing check (here the selected one), its counts and classes.", "get_summary", new { });
        r.Step(null, "list_difference_classes", new { });
        r.Step("The biggest class's likely cause.", "explain_class", new { class_id = "C1" });
        r.Step("Rows on one side only, if any.", "list_unmatched", new { side = "old" });
        r.Step("A report for the person, with the real values (you can't read it unless they allow values).", "export_report", new { path = "reports/triage.html", overwrite = true });
        return r.Text("Give the person a short triage: which checks fail, and for each the one or two classes that explain most of it, with a cause and a next step (a defect to fix in the new system, or a setting to accept an intended change). Point them to the report.");
    }

    [McpServerPrompt(Name = "compare_database_query", Title = "A database query against its rebuild")]
    [Description("Compares a query on the old database (an AVAQueryBuilder .qry, or SQL) with the same query on the new one, run read-only, by key.")]
    public static string CompareDatabaseQuery(
        [Description("The old side's AVAQueryBuilder query (default \"legacy-members.qry\").")] string? qry = null,
        [Description("The new database: a SQLite file or a saved connection's name (default \"rebuilt.db\").")] string? new_database = null,
        [Description("The key column (default \"member_id\").")] string? key = null)
    {
        var q = Or(qry, "legacy-members.qry");
        var n = Or(new_database, "rebuilt.db");
        var k = Or(key, "member_id");
        var sqlite = n.EndsWith(".db", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase);
        var r = new Recipe($"Compare {q} on the old database with the same query on {n}.");
        r.Step("Add the check: Old runs the saved query; New runs the same SELECT on the new database (read-only, rolled back).", "add_check", new
        {
            name = "members query",
            old = new { kind = "qry", path = q },
            @new = sqlite
                ? (object)new { kind = "sql", path = n, sql = "SELECT member_id, first_name, last_name, plan_code, monthly_premium FROM members" }
                : new { kind = "sql", connection = n, sql = "SELECT member_id, first_name, last_name, plan_code, monthly_premium FROM members" },
            keys = new[] { k },
        });
        r.Step(null, "list_columns", new { check = "members query" });
        r.Step(null, "run_check", new { check = "members query" });
        r.Step(null, "list_difference_classes", new { check = "members query" });
        return r.Text("Say whether the query gives the same rows on both databases. Small amount differences usually mean a type or rounding change in the migration: explain_class says which.");
    }

    [McpServerPrompt(Name = "rerun_with_steps", Title = "A comparison kept as steps, run again on new files")]
    [Description("Keeps a check's setup as a steps file with ${parameters} for the files, then builds the same check for another month's extracts with run_steps.")]
    public static string RerunWithSteps(
        [Description("This month's old file (default \"claims_old.csv\").")] string? old_file = null,
        [Description("This month's new file (default \"claims_new.csv\").")] string? new_file = null)
    {
        var o = Or(old_file, "claims_old.csv");
        var n = Or(new_file, "claims_new.csv");
        var r = new Recipe($"Keep the claims comparison as steps, and run it on {o} and {n}.");
        r.Step("Save the setup as a steps file: the files and the check's name are parameters.", "save_steps", new
        {
            path = "steps/claims-check",
            overwrite = true,
            description = "Claims extract, old against new, by claim and line",
            steps = new object[]
            {
                new { tool = "add_check", args = new { name = "${name}", old = new { path = "${old}" }, @new = new { path = "${new}" }, keys = new[] { "claim_id", "line_no" } } },
                new { tool = "set_rule", args = new { check = "${name}", column = "diagnosis", trim = true } },
                new { tool = "set_accepted", args = new { check = "${name}", kinds = new[] { "number_format" } } },
            },
            parameters = new Dictionary<string, string> { ["name"] = "claims", ["old"] = o, ["new"] = n },
        });
        r.Step("Run the steps with this month's files: one undo step.", "run_steps", new { path = "steps/claims-check.avasteps.json", values = new Dictionary<string, string> { ["name"] = "claims this month", ["old"] = o, ["new"] = n } });
        r.Step(null, "run_check", new { check = "claims this month" });
        r.Step(null, "list_difference_classes", new { check = "claims this month" });
        return r.Text("Say what the run found, and that run_steps with path \"steps/claims-check.avasteps.json\" and next month's files builds the same check again.");
    }

    private static string Or(string? given, string fallback) => string.IsNullOrWhiteSpace(given) ? fallback : given.Trim();

    private static Dictionary<string, object> Args(string? check, params (string Key, object Value)[] more)
    {
        var d = new Dictionary<string, object>();
        if (check != null) d["check"] = check;
        foreach (var (k, v) in more) d[k] = v;
        return d;
    }

    private sealed class Recipe(string intro)
    {
        private readonly StringBuilder _text = new(intro + "\n\nFollow these steps in order. A line starting with \"" + CallMarker.Trim() + "\" is one tool call, with its arguments as JSON. If a step fails, read the error, fix the cause and carry on. File and column names in these calls are the samples': use the person's own.\n");
        private int _number;

        public void Step(string? says, string tool, object args)
        {
            _number++;
            _text.Append('\n').Append(_number).Append('.').Append(says != null ? " " : "");
            if (says != null) _text.Append(says);
            _text.Append("\n   ");
            _text.Append(CallMarker).Append(tool).Append(' ').Append(JsonSerializer.Serialize(args, Json.Options));
        }

        public string Text(string closing) => _text.Append("\n\n").Append(closing).ToString();
    }
}
