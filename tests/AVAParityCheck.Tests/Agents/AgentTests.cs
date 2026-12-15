using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using AVAParityCheck.Agents;
using AVAParityCheck.Agents.Chat;
using AVAParityCheck.Agents.Mcp;
using AVAParityCheck.Engine;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Server;
using static AVAParityCheck.Tests.Agents.FakeModelServer;

namespace AVAParityCheck.Tests.Agents;

/// <summary>
/// The MCP server and the AI Chat, driven as agents drive them: through an in-process MCP client over the real server,
/// on Avalonia's headless platform, against a copy of the samples. The chat's models are scripted fakes of both APIs;
/// no real model, key or database server is ever used.
/// </summary>
public sealed class AgentTests
{
    /// <summary>Every tool the server offers. A new tool goes here, with descriptions on it and its arguments.</summary>
    internal static readonly string[] ToolNames =
    [
        "get_suite", "new_suite", "open_suite", "save_suite", "add_check", "add_folder_checks", "add_count_check", "remove_check",
        "select_check", "get_check", "set_check", "set_side", "list_columns", "suggest_setup", "set_keys", "set_mapping",
        "set_ignored", "set_rule", "set_fuzzy", "set_accepted", "run_check", "run_all", "get_summary", "list_difference_classes",
        "show_examples", "explain_class", "list_unmatched", "export_report", "render_view", "list_connections", "add_connection",
        "list_files", "read_file", "undo", "redo", "batch", "get_recording", "save_steps", "run_steps", "checkpoint", "diff",
        "render_checkpoint", "restore_checkpoint",
    ];

    /// <summary>A server on a suite of its own, in a temporary copy of the samples.</summary>
    internal sealed class Rig : IDisposable
    {
        private readonly Window _window;

        public HeadlessDesk Desk { get; }
        public string Root { get; } = Samples.Copy("apc-agent-");
        public ConnectionStore Connections { get; } = new(null);
        public McpToolBridge Bridge { get; }
        public HeadlessSession Session => (HeadlessSession)Desk.Session;

        public Rig(bool seeValues = false)
        {
            Desk = new HeadlessDesk(null, seeValues);
            Connections.Put(new DataConnection { Name = "legacy", Provider = "sqlite", ConnectionString = $"Data Source={Path.Combine(Root, "legacy.db")};Pooling=False" }, save: false);
            Connections.Put(new DataConnection { Name = "rebuilt", Provider = "sqlite", ConnectionString = $"Data Source={Path.Combine(Root, "rebuilt.db")};Pooling=False", Note = "the migration" }, save: false);
            var stage = new Panel();
            _window = new Window { Width = 20, Height = 20, Content = stage };
            _window.Show();
            Bridge = Samples.Wait(McpToolBridge.StartAsync(new ParityHost(new AvaloniaThread(), Desk, new ParityLibrary(stage), Root, Connections)));
        }

        public ToolOutcome Call(string tool, object? args = null) =>
            Samples.Wait(Bridge.CallAsync(tool, JsonSerializer.SerializeToElement(args ?? new { }).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())));

        public JsonElement Ok(string tool, object? args = null)
        {
            var o = Call(tool, args);
            Assert.False(o.IsError, $"{tool} failed: {o.Text}");
            return o.Text.StartsWith('{') ? JsonDocument.Parse(o.Text).RootElement.Clone() : default;
        }

        public string Error(string tool, object? args = null)
        {
            var o = Call(tool, args);
            Assert.True(o.IsError, $"{tool} should have failed: {o.Text}");
            return o.Text;
        }

        /// <summary>The members check, set up as the recipes and the person would.</summary>
        public void Members(bool run = true)
        {
            Ok("add_check", new { name = "members", old = new { path = "members_old.csv" }, @new = new { path = "members_new.csv" }, keys = new[] { "member_id" } });
            Ok("set_mapping", new { check = "members", mapping = new Dictionary<string, string> { ["gender"] = "sex" } });
            if (run) Ok("run_check", new { check = "members" });
        }

        public void Dispose()
        {
            Samples.Wait(Bridge.DisposeAsync().AsTask().ContinueWith(_ => true));
            _window.Close();
            SqliteConnection.ClearAllPools();
        }
    }

    private static void WithRig(Action<Rig> test, bool seeValues = false) => HeadlessApp.Run(() =>
    {
        using var rig = new Rig(seeValues);
        test(rig);
    });

    private static List<string?> Strings(JsonElement array) => array.EnumerateArray().Select(x => x.GetString()).ToList();

    [Fact]
    public void The_tools_are_the_ones_listed_and_each_says_what_it_and_its_arguments_are() => WithRig(rig =>
    {
        var tools = Samples.Wait(rig.Bridge.ListToolsAsync());
        Assert.Equal(ToolNames.Order(), tools.Select(t => t.Name).Order());
        foreach (var t in tools)
        {
            Assert.False(string.IsNullOrWhiteSpace(t.Description), $"{t.Name} has no description");
            if (t.InputSchema.TryGetProperty("properties", out var props))
                foreach (var p in props.EnumerateObject())
                {
                    Assert.True(p.Value.TryGetProperty("description", out _), $"{t.Name}.{p.Name} has no description");
                    Assert.Matches("^[a-z][a-z0-9_]*$", p.Name);
                }
        }
        foreach (var name in ChatTools.Core) Assert.Contains(name, ToolNames);
        Assert.Contains("has no argument \"colour\"", rig.Error("get_suite", new { colour = "red" }));
        Assert.Contains("needs name", rig.Error("add_check", new { old = new { path = "a.csv" }, @new = new { path = "b.csv" } }));
    });

    [Fact]
    public void A_check_is_set_up_in_steps_each_one_undo_step_and_a_failed_call_changes_nothing() => WithRig(rig =>
    {
        var added = rig.Ok("add_check", new { name = "members", old = new { path = "members_old.csv" }, @new = new { path = "members_new.csv" }, keys = new[] { "member_id" } });
        Assert.Equal("key", added.GetProperty("matching").GetString());
        Assert.Equal(1, rig.Session.History.Index);
        var check = rig.Session.Document.Checks.Single();
        Assert.Equal(Path.Combine(rig.Root, "members_old.csv"), check.Old.Path);

        Assert.Contains("isn't in the working folder", rig.Error("add_check", new { name = "x", old = new { path = "nope.csv" }, @new = new { path = "members_new.csv" } }));
        Assert.Contains("outside the working folder", rig.Error("add_check", new { name = "x", old = new { path = "../../etc/passwd" }, @new = new { path = "members_new.csv" } }));
        Assert.Contains("already a check", rig.Error("add_check", new { name = "MEMBERS", old = new { path = "members_old.csv" }, @new = new { path = "members_new.csv" } }));
        Assert.Equal(1, rig.Session.History.Index);

        var cols = rig.Ok("list_columns");
        Assert.Equal((300, 299), (cols.GetProperty("old_rows").GetInt32(), cols.GetProperty("new_rows").GetInt32()));
        Assert.Equal(["sex"], Strings(cols.GetProperty("only_in_new")));
        var gender = cols.GetProperty("columns").EnumerateArray().Single(c => c.GetProperty("old").GetString() == "gender");
        Assert.Equal(JsonValueKind.Null, gender.GetProperty("new").ValueKind);
        Assert.Equal("numbers", cols.GetProperty("columns").EnumerateArray().Single(c => c.GetProperty("old").GetString() == "monthly_premium").GetProperty("holds").GetString());

        var hint = rig.Ok("suggest_setup");
        Assert.Equal("sex", hint.GetProperty("mapping").GetProperty("gender").GetString());
        Assert.Equal("set_mapping", hint.GetProperty("suggested_calls")[0].GetProperty("tool").GetString());
        Assert.Equal(1, rig.Session.History.Index);   // suggestions change nothing

        rig.Ok("set_mapping", new { mapping = new Dictionary<string, string> { ["gender"] = "sex" } });
        var run = rig.Ok("run_check");
        Assert.Equal("FAIL", run.GetProperty("verdict").GetString());
        Assert.Equal((297, 3, 2), (run.GetProperty("differing").GetInt32(), run.GetProperty("only_in_old").GetInt32(), run.GetProperty("only_in_new").GetInt32()));
        Assert.Equal(297, run.GetProperty("column_differences").GetProperty("gender").GetInt32());
        Assert.Equal(2, rig.Session.History.Index);   // running isn't a step

        // Rules, accepted kinds and ignored columns, each a step; then it passes but for the real defects.
        rig.Ok("set_accepted", new { kinds = new[] { "value_mapping", "date_format" } });
        rig.Ok("set_rule", new { column = "monthly_premium", abs_tolerance = 0.05 });
        rig.Ok("set_rule", new { column = "last_name", trim = true });
        rig.Ok("set_rule", new { column = "*", null_equals_empty = true });
        rig.Ok("set_rule", new { column = "city", ignore_case = true });
        Assert.Contains("isn't a kind", rig.Error("set_accepted", new { kinds = new[] { "typos" } }));
        Assert.Contains("Neither side has a column \"citty\"", rig.Error("set_rule", new { column = "citty", trim = true }));
        Assert.Equal(7, rig.Session.History.Index);
        var again = rig.Ok("run_check");
        Assert.Equal(62, again.GetProperty("differing").GetInt32());   // 60 cut cities and 2 corrected first names
        Assert.Equal("city: truncation (New cut to 12 characters)", again.GetProperty("classes")[0].GetProperty("label").GetString());

        var setup = rig.Ok("get_check");
        Assert.Equal(["value_mapping", "date_format"], Strings(setup.GetProperty("accepted")));
        Assert.Equal("± 0.05", setup.GetProperty("rules")[0].GetProperty("rule").GetString());

        rig.Ok("set_rule", new { column = "city", remove = true });
        Assert.Contains("no rule to remove", rig.Error("set_rule", new { column = "city", remove = true }));
        rig.Ok("undo");
        Assert.Contains(rig.Session.Document.Current!.Rules, r => r.Column == "city");
        rig.Ok("redo");
        Assert.DoesNotContain(rig.Session.Document.Current!.Rules, r => r.Column == "city");
        Assert.True(rig.Ok("get_summary").GetProperty("stale").GetBoolean());
    });

    [Fact]
    public void Values_are_masked_for_agents_unless_the_person_allows_them() => WithRig(rig =>
    {
        rig.Members();
        var classes = rig.Ok("list_difference_classes");
        Assert.Equal("masked", classes.GetProperty("values").GetString());
        var first = classes.GetProperty("classes")[0];
        Assert.Equal("value_mapping", first.GetProperty("kind").GetString());
        Assert.Equal("F*****", first.GetProperty("examples")[0].GetProperty("new").GetString());
        Assert.Equal("M####", first.GetProperty("examples")[0].GetProperty("key").GetString());

        var ex = rig.Ok("show_examples", new { column = "first_name" });
        Assert.All(ex.GetProperty("examples").EnumerateArray(), e => Assert.DoesNotMatch("[a-z]{2}", e.GetProperty("old").GetString()!));
        var keys = rig.Ok("list_unmatched", new { side = "old" });
        Assert.Equal(3, keys.GetProperty("count").GetInt32());
        Assert.Equal(["M####", "M####", "M####"], Strings(keys.GetProperty("keys")));
        var explained = rig.Ok("explain_class", new { class_id = "C1" });
        Assert.Equal("F*****", explained.GetProperty("mapping").EnumerateArray().First(m => m.GetProperty("old").GetString() == "F").GetProperty("new").GetString());

        // Data files stay closed: extracts, the sides' files, and a report written while values are hidden.
        Assert.Contains("hasn't let AI agents see", rig.Error("read_file", new { path = "members_old.csv" }));
        Assert.Contains("hasn't let AI agents see", rig.Error("read_file", new { path = "members_new.csv" }));
        rig.Ok("export_report", new { path = "reports/members.html" });
        Assert.Contains("is a report", rig.Error("read_file", new { path = "reports/members.html" }));
        rig.Ok("save_suite", new { path = "suites/members.parity" });
        Assert.Contains("members_old.csv", rig.Ok("read_file", new { path = "suites/members.parity" }).GetProperty("text").GetString());

        rig.Session.AgentsSeeValues = true;
        Assert.Equal("Female", rig.Ok("list_difference_classes").GetProperty("classes")[0].GetProperty("examples")[0].GetProperty("new").GetString());
        Assert.Equal("M1298", rig.Ok("list_unmatched", new { side = "old", max = 1 }).GetProperty("keys")[0].GetString());
        Assert.Contains("member_id,first_name", rig.Ok("read_file", new { path = "members_old.csv", max_lines = 2 }).GetProperty("text").GetString());
    });

    [Fact]
    public void Explaining_a_class_says_what_it_is_its_cause_and_the_calls_that_would_accept_it() => WithRig(rig =>
    {
        rig.Members();
        var classes = rig.Ok("list_difference_classes", new { kind = "rounding" }).GetProperty("classes");
        var id = classes[0].GetProperty("id").GetString();
        var e = rig.Ok("explain_class", new { class_id = id });
        Assert.Equal("rounding", e.GetProperty("kind").GetString());
        Assert.Contains("decimal places", e.GetProperty("meaning").GetString());
        Assert.Contains("scale", e.GetProperty("likely_cause").GetString());
        var fix = e.GetProperty("if_expected")[0];
        Assert.Equal("set_rule", fix.GetProperty("tool").GetString());
        Assert.Equal(0.0501, fix.GetProperty("args").GetProperty("abs_tolerance").GetDouble(), 4);   // rounded to 1 place
        Assert.Contains("of the check's", e.GetProperty("share").GetString());
        // The suggested call works and takes the class away.
        rig.Ok(fix.GetProperty("tool").GetString()!, JsonSerializer.Deserialize<Dictionary<string, object>>(fix.GetProperty("args").GetRawText()));
        rig.Ok("run_check");
        Assert.Empty(rig.Ok("list_difference_classes", new { kind = "rounding" }).GetProperty("classes").EnumerateArray());
        Assert.Contains("no class \"C99\"", rig.Error("explain_class", new { class_id = "C99" }));
        rig.Ok("add_check", new { name = "later", old = new { path = "claims_old.csv" }, @new = new { path = "claims_new.csv" } });
        Assert.Contains("later hasn't run yet", rig.Error("get_summary", new { check = "later" }));
    });

    [Fact]
    public void Checks_are_selected_renamed_changed_and_removed() => WithRig(rig =>
    {
        rig.Members();
        rig.Ok("add_check", new { name = "claims", old = new { path = "claims_old.csv" }, @new = new { path = "claims_new.csv" }, keys = new[] { "claim_id", "line_no" } });
        Assert.Equal("claims", rig.Ok("get_suite").GetProperty("selected").GetString());
        rig.Ok("select_check", new { check = "members" });
        Assert.Equal("members", rig.Session.Document.Selected);
        rig.Ok("set_check", new { check = "members", name = "members extract", note = "October" });
        Assert.True(rig.Session.Results.ContainsKey("members extract"));
        Assert.Equal("FAIL", rig.Ok("get_suite").GetProperty("checks")[0].GetProperty("last").GetProperty("verdict").GetString());
        rig.Ok("set_side", new { check = "claims", side = "new", source = new { path = "claims_old.csv" } });
        Assert.True(rig.Ok("run_check", new { check = "claims" }).GetProperty("pass").GetBoolean());
        Assert.Contains("side is old or new", rig.Error("set_side", new { side = "middle", source = new { path = "claims_old.csv" } }));
        Assert.Contains("folder is compared with a folder", rig.Error("set_side", new { check = "claims", side = "old", source = new { path = "folders/old" } }));
        rig.Ok("set_keys", new { check = "claims", keys = Array.Empty<string>() });
        Assert.Equal("position", rig.Ok("get_check", new { check = "claims" }).GetProperty("matching").GetString());
        rig.Ok("set_ignored", new { check = "claims", columns = new[] { "diagnosis" } });
        Assert.Equal(["diagnosis"], rig.Session.Document.Find("claims")!.Ignored);
        rig.Ok("remove_check", new { check = "claims" });
        Assert.Single(rig.Session.Document.Checks);
        Assert.Equal("members extract", rig.Session.Document.Selected);
        rig.Ok("undo");
        Assert.Equal(2, rig.Session.Document.Checks.Count);
        Assert.Contains("There's no check \"nope\"", rig.Error("select_check", new { check = "nope" }));
    });

    [Fact]
    public void Rows_with_no_shared_key_are_matched_fuzzily() => WithRig(rig =>
    {
        rig.Ok("add_check", new { name = "providers", old = new { path = "providers_old.csv" }, @new = new { path = "providers_new.csv" } });
        var hint = rig.Ok("suggest_setup");
        Assert.Empty(hint.GetProperty("keys").EnumerateArray());
        Assert.Equal("set_fuzzy", hint.GetProperty("suggested_calls").EnumerateArray().Last().GetProperty("tool").GetString());
        rig.Ok("set_mapping", new { mapping = new Dictionary<string, string> { ["provider_name"] = "name" } });
        rig.Ok("set_ignored", new { columns = new[] { "provider_ref" } });
        rig.Ok("set_fuzzy", new { enabled = true, columns = new[] { "provider_name", "specialty", "city" }, threshold = 0.6, kinds = new Dictionary<string, string> { ["provider_name"] = "name" } });
        Assert.Contains("threshold is from 0.5 to 1", rig.Error("set_fuzzy", new { enabled = true, threshold = 0.2 }));
        Assert.Contains("isn't a kind of column", rig.Error("set_fuzzy", new { enabled = true, kinds = new Dictionary<string, string> { ["city"] = "planet" } }));
        var run = rig.Ok("run_check");
        Assert.Equal("fuzzy", run.GetProperty("matching").GetString());
        Assert.Equal((2, 1), (run.GetProperty("only_in_old").GetInt32(), run.GetProperty("only_in_new").GetInt32()));
        Assert.Equal(58, run.GetProperty("equal").GetInt32() + run.GetProperty("differing").GetInt32());
    });

    [Fact]
    public void A_folder_pair_becomes_a_suite_that_runs_and_saves_for_ci() => WithRig(rig =>
    {
        var added = rig.Ok("add_folder_checks", new { old_folder = "folders/old", new_folder = "folders/new", keys = new[] { "plan_code" } });
        Assert.Equal(["plans.csv", "summary.txt"], added.GetProperty("added").EnumerateArray().Select(a => a.GetProperty("name").GetString()));
        Assert.Equal("lines", added.GetProperty("added")[1].GetProperty("compared_as").GetString());
        Assert.Equal(["legacy_audit.txt"], Strings(added.GetProperty("only_in_old")));
        Assert.Equal(1, rig.Session.History.Index);
        var all = rig.Ok("run_all");
        Assert.False(all.GetProperty("pass").GetBoolean());
        Assert.Equal(2, all.GetProperty("failed").GetInt32());
        var summary = rig.Ok("get_summary", new { check = "summary.txt" });
        Assert.Equal(("lines", 2, 1), (summary.GetProperty("matching").GetString(), summary.GetProperty("differing").GetInt32(), summary.GetProperty("only_in_new").GetInt32()));
        Assert.Contains("no columns", rig.Error("list_columns", new { check = "summary.txt" }));
        var saved = rig.Ok("save_suite", new { path = "suites/golden" });
        Assert.Equal("suites/golden.parity", saved.GetProperty("saved").GetString());
        Assert.Contains("--run suites/golden.parity", saved.GetProperty("run_in_ci").GetString());
        var o = new StringWriter();
        Assert.Equal(1, CommandLine.Run(["--run", Path.Combine(rig.Root, "suites/golden.parity")], o, new StringWriter(), null));
        Assert.Contains("FAIL  summary.txt", o.ToString());

        // A whole folder as one check, file by file.
        rig.Ok("add_check", new { name = "whole folder", old = new { path = "folders/old" }, @new = new { path = "folders/new" }, keys = new[] { "plan_code" } });
        var folder = rig.Ok("run_check", new { check = "whole folder" });
        Assert.Equal("folder", folder.GetProperty("matching").GetString());
        Assert.Equal(4, rig.Ok("get_summary", new { check = "whole folder" }).GetProperty("files").GetArrayLength());
    });

    [Fact]
    public void A_migration_s_row_counts_are_checked_table_by_table() => WithRig(rig =>
    {
        rig.Ok("add_count_check", new { name = "row counts", old_database = "legacy.db", new_database = "rebuilt" });
        var run = rig.Ok("run_check", new { check = "row counts" });
        Assert.Equal((2, 2), (run.GetProperty("equal").GetInt32(), run.GetProperty("differing").GetInt32()));
        rig.Session.AgentsSeeValues = true;
        var rows = rig.Ok("show_examples", new { check = "row counts", column = "row_count" }).GetProperty("examples");
        Assert.Equal(["claims", "providers"], rows.EnumerateArray().Select(r => r.GetProperty("key").GetString()).Order());
        Assert.Contains(rows.EnumerateArray(), r => r.GetProperty("old").GetString() == "150" && r.GetProperty("new").GetString() == "148");
        Assert.Contains("no table \"nope\"", rig.Error("add_count_check", new { name = "x", old_database = "legacy", new_database = "rebuilt", tables = new[] { "nope" } }));
        Assert.Contains("There's no database connection \"elsewhere\"", rig.Error("add_count_check", new { name = "x", old_database = "elsewhere", new_database = "rebuilt" }));
    });

    [Fact]
    public void Database_sides_run_saved_queries_and_sql_read_only() => WithRig(rig =>
    {
        rig.Ok("add_check", new
        {
            name = "q", old = new { kind = "qry", path = "legacy-members.qry" },
            @new = new { kind = "sql", connection = "rebuilt", sql = "SELECT member_id, first_name, last_name, plan_code, monthly_premium FROM members" },
            keys = new[] { "member_id" },
        });
        var run = rig.Ok("run_check");
        Assert.Equal(3, run.GetProperty("differing").GetInt32());
        Assert.Contains("SELECT", rig.Error("add_check", new { name = "y", old = new { kind = "sql", connection = "legacy" }, @new = new { path = "members_new.csv" } }));
        rig.Ok("add_check", new { name = "w", old = new { kind = "sql", connection = "rebuilt", sql = "DELETE FROM members" }, @new = new { kind = "sql", connection = "rebuilt", sql = "SELECT 1" } });
        Assert.Equal("ERROR", rig.Ok("run_check", new { check = "w" }).GetProperty("verdict").GetString());
        var conns = rig.Ok("list_connections").GetProperty("saved");
        Assert.Equal(["legacy", "rebuilt"], conns.EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        Assert.DoesNotContain(conns.EnumerateArray(), c => c.GetProperty("connection").GetString()!.Contains("Password"));
        var added = rig.Ok("add_connection", new { name = "scratch", engine = "SQLite", connection_string = $"Data Source={Path.Combine(rig.Root, "legacy.db")};Pooling=False" });
        Assert.False(added.GetProperty("saved").GetBoolean());
        Assert.Contains("Couldn't connect", rig.Error("add_connection", new { name = "bad", engine = "PostgreSQL", connection_string = "Host=127.0.0.1;Port=1;Timeout=1;Username=x;Password=" + "secret" }));
    });

    [Fact]
    public void Suites_save_open_and_export_and_new_wants_unsaved_changes_dealt_with() => WithRig(rig =>
    {
        rig.Members();
        Assert.Contains("haven't been saved", rig.Error("new_suite"));
        rig.Ok("save_suite", new { path = "suites/one.parity" });
        Assert.False(rig.Session.History.IsDirty);
        File.WriteAllText(Path.Combine(rig.Root, "suites", "taken.parity"), "{}");
        Assert.Contains("already exists", rig.Error("save_suite", new { path = "suites/taken.parity" }));
        rig.Ok("new_suite");
        Assert.Empty(rig.Session.Document.Checks);
        Assert.Empty(rig.Session.Results);
        var opened = rig.Ok("open_suite", new { path = "suites/one.parity" });
        Assert.Equal("members", opened.GetProperty("checks")[0].GetProperty("name").GetString());
        Assert.Equal(Path.Combine(rig.Root, "members_old.csv"), rig.Session.Document.Checks[0].Old.Path);
        Assert.Contains("A suite is a .parity file", rig.Error("open_suite", new { path = "members_old.csv" }));

        Assert.Contains("hasn't run yet", rig.Error("export_report", new { path = "r.xlsx", checks = new[] { "members" } }));
        rig.Ok("run_all");
        var x = rig.Ok("export_report", new { path = "reports/r.xlsx" });
        Assert.Equal(1, x.GetProperty("checks").GetInt32());
        Assert.True(File.Exists(Path.Combine(rig.Root, "reports", "r.xlsx")));
        Assert.Contains("is one of .xlsx, .html", rig.Error("export_report", new { path = "r.pdf" }));
        var files = rig.Ok("list_files", new { pattern = "*.parity", recursive = true }).GetProperty("files");
        Assert.Equal(["suites/one.parity", "suites/taken.parity"], files.EnumerateArray().Select(f => f.GetProperty("path").GetString()).Order());
    });

    [Fact]
    public void Batches_are_one_step_or_nothing_and_checkpoints_compare_draw_and_restore() => WithRig(rig =>
    {
        rig.Members(run: false);
        rig.Ok("checkpoint", new { name = "start" });
        var depth = rig.Session.History.Index;
        var dry = rig.Ok("batch", new { dry_run = true, steps = new object[] { new { tool = "set_keys", args = new { keys = Array.Empty<string>() } }, new { tool = "add_check", args = new { name = "claims", old = new { path = "claims_old.csv" }, @new = new { path = "claims_new.csv" } } } } });
        Assert.Equal(["claims"], Strings(dry.GetProperty("would_change").GetProperty("added")));
        Assert.Equal(depth, rig.Session.History.Index);
        Assert.Single(rig.Session.Document.Checks);

        var failed = rig.Error("batch", new { steps = new object[] { new { tool = "set_keys", args = new { keys = Array.Empty<string>() } }, new { tool = "select_check", args = new { check = "nope" } } } });
        Assert.Contains("Step 2 (select_check) failed", failed);
        Assert.Equal(["member_id"], rig.Session.Document.Current!.Keys);
        Assert.Contains("can't be in a batch", rig.Error("batch", new { steps = new object[] { new { tool = "run_check", args = new { } } } }));

        rig.Ok("batch", new { steps = new object[] { new { tool = "set_rule", args = new { column = "city", trim = true } }, new { tool = "set_accepted", args = new { kinds = new[] { "case" } } } } });
        Assert.Equal(depth + 1, rig.Session.History.Index);
        var diff = rig.Ok("diff", new { since = "start" });
        Assert.Equal(["members"], Strings(diff.GetProperty("changed_elements")));
        var picture = rig.Call("render_checkpoint", new { name = "start" });
        Assert.False(picture.IsError, picture.Text);
        Assert.True(Assert.Single(picture.Images).Data.Length > 1000);
        rig.Ok("restore_checkpoint", new { name = "start" });
        Assert.Empty(rig.Session.Document.Current!.Rules);
        rig.Ok("undo");
        Assert.NotEmpty(rig.Session.Document.Current!.Rules);
        Assert.Contains("no checkpoint \"later\"", rig.Error("diff", new { since = "later" }));
    });

    [Fact]
    public void A_session_s_steps_are_kept_and_run_again_with_other_values() => WithRig(rig =>
    {
        rig.Members(run: false);
        var recording = rig.Ok("get_recording").GetProperty("steps");
        Assert.Equal(["add_check", "set_mapping"], recording.EnumerateArray().Select(s => s.GetProperty("tool").GetString()));
        rig.Ok("save_steps", new { path = "steps/members", parameters = new Dictionary<string, string>() });
        Assert.Contains("Give a default", rig.Error("save_steps", new { path = "steps/x", steps = new object[] { new { tool = "add_check", args = new { name = "${name}", old = new { path = "a.csv" }, @new = new { path = "b.csv" } } } } }));
        rig.Ok("save_steps", new
        {
            path = "steps/claims", overwrite = true,
            steps = new object[] { new { tool = "add_check", args = new { name = "${name}", old = new { path = "${old}" }, @new = new { path = "claims_new.csv" }, keys = new[] { "claim_id", "line_no" } } } },
            parameters = new Dictionary<string, string> { ["name"] = "claims", ["old"] = "claims_old.csv" },
        });
        var depth = rig.Session.History.Index;
        rig.Ok("run_steps", new { path = "steps/claims.avasteps.json", values = new Dictionary<string, string> { ["name"] = "claims again", ["old"] = "claims_new.csv" } });
        Assert.Equal(depth + 1, rig.Session.History.Index);
        Assert.True(rig.Ok("run_check", new { check = "claims again" }).GetProperty("pass").GetBoolean());
        Assert.Contains("has no parameter \"month\"", rig.Error("run_steps", new { path = "steps/claims.avasteps.json", values = new Dictionary<string, string> { ["month"] = "x" } }));
    });

    [Fact]
    public void The_results_view_is_drawn_for_the_agent_with_a_line_of_text() => WithRig(rig =>
    {
        rig.Members();
        var picture = rig.Call("render_view", new { scale = 0.5 });
        Assert.False(picture.IsError, picture.Text);
        var png = Assert.Single(picture.Images);
        Assert.Equal("image/png", png.MediaType);
        Assert.True(png.Data.Length > 2000);
        Assert.StartsWith("members: FAIL", picture.Text);
        Assert.Contains("scale is from 0.3 to 2", rig.Error("render_view", new { scale = 5 }));
    });

    [Fact]
    public void Every_recipe_runs_call_by_call() => HeadlessApp.Run(() =>
    {
        var recipes = typeof(Recipes).GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.GetCustomAttribute<McpServerPromptAttribute>() != null).ToList();
        Assert.Equal(8, recipes.Count);
        foreach (var recipe in recipes)
        {
            using var rig = new Rig();
            // explain_top_differences works on the selected check; triage_failing_suite opens a saved suite.
            rig.Members(run: false);
            rig.Ok("save_suite", new { path = "suites/sample.parity" });
            var text = (string)recipe.Invoke(null, recipe.GetParameters().Select(_ => (object?)null).ToArray())!;
            var calls = text.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith(Recipes.CallMarker, StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(calls);
            foreach (var call in calls)
            {
                var rest = call[Recipes.CallMarker.Length..];
                var space = rest.IndexOf(' ');
                var tool = rest[..space];
                var args = JsonDocument.Parse(rest[(space + 1)..]).RootElement;
                var outcome = Samples.Wait(rig.Bridge.CallAsync(tool, args.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())));
                Assert.False(outcome.IsError, $"{recipe.Name}: {tool} failed: {outcome.Text}");
            }
        }
    });

    // ───────────────────────────── the chat ─────────────────────────────

    [Fact]
    public void A_chat_on_a_local_openai_compatible_model_compares_two_files_and_its_reply_can_be_undone() => WithRig(rig =>
    {
        var server = new FakeModelServer("http://localhost:1234/v1")
            .Reply(Say("I'll compare the claims files by claim and line."), Call("c1", "add_check", new
            {
                name = "claims", old = new { path = "claims_old.csv" }, @new = new { path = "claims_new.csv" }, keys = new[] { "claim_id", "line_no" },
            }))
            .Reply(Call("c2", "run_check", new { }))
            .Reply(Call("c3", "list_difference_classes", new { }))
            .Reply(Say("Done: 192 diagnoses are cut to 30 characters, and 38 adjustments have the wrong sign."));
        var chat = new ChatSession(rig.Bridge) { Provider = ChatProvider.OpenAICompatible, Server = server.Client(), ServerModel = "qwen/qwen3-8b" };
        Samples.Wait(chat.SendAsync("compare the claims files"));

        Assert.Equal(["add_check", "run_check", "list_difference_classes"], chat.Entries.OfType<ToolEntry>().Select(t => t.Name));
        Assert.All(chat.Entries.OfType<ToolEntry>(), t => Assert.False(t.IsError, t.Result));
        Assert.Contains("AVA Parity Check", (string?)server.Requests[0]["messages"]![0]!["content"]);
        Assert.Contains("masked", (string?)server.Requests[0]["messages"]![0]!["content"]);
        Assert.Single(rig.Session.Document.Checks);

        var undo = Assert.Single(chat.Entries.OfType<ReplyUndoEntry>());
        Assert.Contains("+1 check", undo.Summary);
        Assert.True(Samples.Wait(chat.UndoReplyAsync(undo)));
        Assert.Empty(rig.Session.Document.Checks);
    });

    [Fact]
    public void A_chat_on_a_local_server_that_speaks_the_messages_api_sets_up_a_check() => WithRig(rig =>
    {
        var claude = new FakeMessagesServer()
            .Reply(new FakeMessagesServer.ToolUse("t1", "add_check", new { name = "members", old = new { path = "members_old.csv" }, @new = new { path = "members_new.csv" }, keys = new[] { "member_id" } }))
            .Reply(new FakeMessagesServer.ToolUse("t2", "run_check", new { }))
            .Reply(new FakeMessagesServer.Words("The members check fails: gender became sex, so map it."));
        var client = new Anthropic.AnthropicClient { ApiKey = "local", BaseUrl = "http://localhost:1234", HttpClient = new HttpClient(claude) };
        var chat = new ChatSession(rig.Bridge) { Provider = ChatProvider.Anthropic, Client = client, Model = "qwen/qwen3-8b", ClaudeServer = "localhost:1234", ClaudeCoreToolsOnly = true, ClaudeSeesPictures = false };
        Samples.Wait(chat.SendAsync("compare the members files"));

        Assert.Equal("http://localhost:1234/v1/messages", claude.Urls[0]);
        Assert.Equal("qwen/qwen3-8b", (string?)claude.Requests[0]["model"]);
        var offered = claude.Requests[0]["tools"]!.AsArray().Select(t => (string?)t!["name"]).ToList();
        Assert.Equal(ChatTools.Core.Order(), offered.Order());
        Assert.Contains("core set", (string?)claude.Requests[0]["system"]![0]!["text"]);
        Assert.True(rig.Session.Results.ContainsKey("members"));
        Assert.Equal("The model", chat.Who);
        Assert.Null(chat.Price);
    });
}
