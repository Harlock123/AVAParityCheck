using AVAParityCheck.Engine;

namespace AVAParityCheck.Tests;

/// <summary>The comparison engine: matching, rules, every difference class, folders, text files, suites and the sources.</summary>
public sealed class EngineTests
{
    /// <summary>Two tables of (id, v), the given values paired by id, compared under <paramref name="setup"/>.</summary>
    private static CheckResult Pairs(IReadOnlyList<(string Old, string New)> values, Action<CheckSpec>? setup = null)
    {
        var old = new TextTable("old", ["id", "v"], values.Select((p, i) => new[] { $"k{i}", p.Old }).ToList());
        var @new = new TextTable("new", ["id", "v"], values.Select((p, i) => new[] { $"k{i}", p.New }).ToList());
        var check = new CheckSpec { Name = "t", Keys = ["id"] };
        setup?.Invoke(check);
        return ParityEngine.Compare(old, @new, check);
    }

    private static DiffClass Only(CheckResult r) => Assert.Single(r.Classes);

    [Theory]
    [InlineData("12.345", "12.35", "rounding", "New rounded to 2 decimal places")]
    [InlineData("12.349", "12.34", "rounding", "New cut to 2 decimal places")]
    [InlineData("12.3", "12.35", "rounding", "Old cut to 1 decimal place")]
    [InlineData("Smith", "Smith  ", "whitespace", "New padded")]
    [InlineData("  Smith", "Smith", "whitespace", "New trimmed")]
    [InlineData("Ann  Lee", "Ann Lee", "whitespace", "spaces inside")]
    [InlineData("Glenwood", "GLENWOOD", "case", "New upper case")]
    [InlineData("2026-03-04", "03/04/2026", "date_format", "yyyy-MM-dd → MM/dd/yyyy")]
    [InlineData("2026-03-04", "4 Mar 2026", "date_format", "yyyy-MM-dd → d MMM yyyy")]
    [InlineData("1,234.50", "1234.5", "number_format", "separators or symbols")]
    [InlineData("120.00", "120", "number_format", "trailing zeros or notation")]
    [InlineData("(555) 010-1234", "555-010-1234", "punctuation", "")]
    [InlineData("NULL", "", "null_vs_empty", "Old NULL, New empty")]
    [InlineData("", "NULL", "null_vs_empty", "Old empty, New NULL")]
    [InlineData("45.10", "-45.10", "sign_flip", "")]
    [InlineData("Type 2 diabetes mellitus", "Type 2 diab", "truncation", "New cut to 11 characters")]
    [InlineData("Elena", "Annabel", "other", "")]
    public void Each_kind_of_difference_is_named_by_its_pattern(string a, string b, string kind, string parameter)
    {
        var c = Only(Pairs([(a, b)]));
        Assert.Equal(kind, c.Kind);
        Assert.Equal(parameter, c.Parameter);
        Assert.Equal("C1", c.Id);
        Assert.Equal(new Example("k0", a, b), c.Examples[0]);
    }

    [Fact]
    public void The_same_delta_twice_is_a_constant_offset_and_a_lone_one_is_other()
    {
        var r = Pairs([("100.00", "110.00"), ("25.50", "35.50"), ("7", "9.25"), ("2026-01-01", "2026-01-02"), ("2026-02-10", "2026-02-11")]);
        var offset = r.Classes.Single(c => c.Parameter == "+10");
        Assert.Equal(("constant_offset", 2), (offset.Kind, offset.Count));
        var days = r.Classes.Single(c => c.Parameter == "+1 day");
        Assert.Equal(("constant_offset", 2), (days.Kind, days.Count));
        Assert.Equal(1, r.Classes.Single(c => c.Kind == "other").Count);
    }

    [Fact]
    public void An_old_value_that_always_becomes_the_same_new_value_is_a_mapping_unless_it_is_also_kept()
    {
        var r = Pairs([("M", "Male"), ("F", "Female"), ("M", "Male"), ("F", "Female"), ("U", "Unknown")]);
        var mapping = r.Classes.Single(c => c.Kind == "value_mapping");
        Assert.Equal(4, mapping.Count);
        Assert.Contains(("M", "Male", 2), mapping.Pairs);
        Assert.Equal("other", r.Classes.Single(c => c.Column == "v" && c.Kind != "value_mapping").Kind);   // U seen once

        // A value some rows keep isn't mapped: these are corrections.
        var kept = Pairs([("Ann", "Anne"), ("Ann", "Anne"), ("Ann", "Ann")]);
        Assert.Equal("other", Only(kept).Kind);
    }

    [Fact]
    public void A_cut_shorter_than_the_column_s_widest_value_is_an_abbreviation_not_a_truncation()
    {
        var r = Pairs([("12 Oak Street", "12 Oak St"), ("Lakeside Junction", "Lakeside Jun"), ("Ashford", "Ashford")]);
        Assert.Equal(["other", "truncation"], r.Classes.Select(c => c.Kind).Order());
        Assert.Equal("Lakeside Junction", r.Classes.Single(c => c.Kind == "truncation").Examples[0].Old);
    }

    [Fact]
    public void Rules_make_values_equal_tolerances_absolute_and_relative()
    {
        Assert.True(Pairs([("10.004", "10.00")], c => c.Rules.Add(new ColumnRule { Column = "v", AbsTolerance = 0.005 })).Pass);
        Assert.False(Pairs([("10.006", "10.00")], c => c.Rules.Add(new ColumnRule { Column = "v", AbsTolerance = 0.005 })).Pass);
        Assert.True(Pairs([("1000", "1000.9")], c => c.Rules.Add(new ColumnRule { Column = "v", RelTolerance = 0.001 })).Pass);
        Assert.False(Pairs([("1000", "1002")], c => c.Rules.Add(new ColumnRule { Column = "v", RelTolerance = 0.001 })).Pass);
        Assert.True(Pairs([("$1,000.00", "1000")], c => c.Rules.Add(new ColumnRule { Column = "v", AbsTolerance = 0 })).Pass);
        Assert.True(Pairs([(" Ann  Lee ", "Ann Lee")], c => c.Rules.Add(new ColumnRule { Column = "v", Trim = true })).Pass);
        Assert.True(Pairs([("ann", "ANN")], c => c.Rules.Add(new ColumnRule { Column = "v", IgnoreCase = true })).Pass);
        Assert.True(Pairs([("2026-03-04", "03/04/2026"), ("2026-03-04T10:00:00", "2026-03-04 10:00:00")], c => c.Rules.Add(new ColumnRule { Column = "v", Date = true })).Pass);
        Assert.False(Pairs([("2026-03-04", "03/05/2026")], c => c.Rules.Add(new ColumnRule { Column = "v", Date = true })).Pass);
        Assert.True(Pairs([("NULL", ""), ("", "null")], c => c.Rules.Add(new ColumnRule { Column = "v", NullEqualsEmpty = true })).Pass);
        // "*" covers every column without a rule of its own.
        Assert.True(Pairs([("ann", "ANN")], c => c.Rules.Add(new ColumnRule { Column = "*", IgnoreCase = true })).Pass);
        Assert.False(Pairs([("ann", "ANN")], c => c.Rules.AddRange([new ColumnRule { Column = "*", IgnoreCase = true }, new ColumnRule { Column = "v" }])).Pass);
    }

    [Fact]
    public void Accepted_kinds_still_show_but_do_not_fail_the_check()
    {
        var r = Pairs([("Smith", "Smith "), ("2026-03-04", "03/04/2026"), ("a", "b")], c => c.Accept = ["whitespace", "date_format"]);
        Assert.False(r.Pass);
        Assert.Equal((1, 2, 1, 2), (r.Differing, r.AcceptedRows, r.DifferingCells, r.AcceptedCells));
        Assert.Equal(2, r.Classes.Count(c => c.Accepted));
        Assert.Equal(1, r.ColumnCounts["v"]);
        var only = Pairs([("Smith", "Smith ")], c => c.Accept = ["whitespace"]);
        Assert.True(only.Pass);
        Assert.Empty(only.Rows);
        Assert.Throws<ArgumentException>(() => Pairs([("a", "b")], c => c.Accept = ["typo"]));
    }

    [Fact]
    public void Columns_pair_by_name_renames_and_ignores_and_unpaired_ones_fail()
    {
        var old = new TextTable("old", ["id", "gender", "loaded_at", "dropped"], [["1", "M", "x", "y"]]);
        var @new = new TextTable("new", ["ID", "sex", "loaded_at", "added"], [["1", "M", "z", "w"]]);
        var r = ParityEngine.Compare(old, @new, new CheckSpec { Keys = ["id"], Mapping = new(StringComparer.OrdinalIgnoreCase) { ["gender"] = "sex" }, Ignored = ["loaded_at"] });
        Assert.Equal(["id", "gender"], r.Columns);
        Assert.Equal(["dropped"], r.ColumnsOnlyOld);
        Assert.Equal(["added"], r.ColumnsOnlyNew);
        Assert.Equal(1, r.Equal);
        Assert.False(r.Pass);
        var fixedUp = ParityEngine.Compare(old, @new, new CheckSpec { Keys = ["id"], Mapping = new(StringComparer.OrdinalIgnoreCase) { ["gender"] = "sex" }, Ignored = ["loaded_at", "dropped", "added"] });
        Assert.True(fixedUp.Pass);
        var badMap = ParityEngine.Compare(old, @new, new CheckSpec { Keys = ["id"], Mapping = new(StringComparer.OrdinalIgnoreCase) { ["gender"] = "nope" }, Ignored = ["loaded_at", "dropped", "added"] });
        Assert.Contains(badMap.Warnings, w => w.Contains("New has no column nope"));
        Assert.Throws<ArgumentException>(() => ParityEngine.Compare(old, @new, new CheckSpec { Keys = ["missing"] }));
    }

    [Fact]
    public void Composite_keys_pair_rows_and_repeated_keys_are_paired_in_order_with_a_warning()
    {
        var old = new TextTable("old", ["claim", "line", "amt"], [["C1", "1", "10"], ["C1", "2", "20"], ["C2", "1", "30"], ["C2", "1", "31"], ["C3", "1", "5"]]);
        var @new = new TextTable("new", ["claim", "line", "amt"], [["C2", "1", "30"], ["C1", "2", "20"], ["C1", "1", "11"], ["C2", "1", "31"], ["C4", "1", "5"]]);
        var r = ParityEngine.Compare(old, @new, new CheckSpec { Keys = ["claim", "line"] });
        Assert.Equal((3, 1, 1, 1), (r.Equal, r.Differing, r.OnlyOld, r.OnlyNew));
        Assert.Equal("C1 | 1", r.Rows[0].Key);
        Assert.Equal("C3 | 1", r.OnlyOldRows[0].Key);
        Assert.Equal("C4 | 1", r.OnlyNewRows[0].Key);
        Assert.Contains(r.Warnings, w => w.Contains("repeat a key"));
        // Keys compare as their column's rule has them: " c1 " with trim and ignore case meets "C1".
        var loose = ParityEngine.Compare(new TextTable("o", ["k", "v"], [[" c1 ", "a"]]), new TextTable("n", ["k", "v"], [["C1", "a"]]),
            new CheckSpec { Keys = ["k"], Rules = [new ColumnRule { Column = "k", Trim = true, IgnoreCase = true }] });
        Assert.Equal(1, loose.Equal);
    }

    [Fact]
    public void Without_keys_rows_pair_by_position()
    {
        var r = ParityEngine.Compare(new TextTable("o", ["v"], [["a"], ["b"], ["c"]]), new TextTable("n", ["v"], [["a"], ["x"]]), new CheckSpec());
        Assert.Equal("position", r.Matching);
        Assert.Equal((1, 1, 1, 0), (r.Equal, r.Differing, r.OnlyOld, r.OnlyNew));
        Assert.Equal("row 2", r.Rows[0].Key);
    }

    [Fact]
    public void Fuzzy_matching_pairs_alike_rows_one_to_one_above_the_threshold()
    {
        var old = new TextTable("o", ["name", "city"], [["Dr. Ana Ruiz", "Ashford"], ["Ben Chen", "Dunmore"], ["Carla Santos", "Glenwood"], ["Zed Unmatched", "Nowhere"]]);
        var @new = new TextTable("n", ["name", "city"], [["Chen, Ben", "Dunmore"], ["Carla Santos", "Glenwood"], ["Ana Ruiz", "Ashford"], ["Quite Different", "Elsewhere"]]);
        var check = new CheckSpec { Fuzzy = new FuzzySpec { Enabled = true, Columns = ["name", "city"], Threshold = 0.7, Kinds = new() { ["name"] = "name" } } };
        var r = ParityEngine.Compare(old, @new, check);
        Assert.Equal("fuzzy", r.Matching);
        Assert.Equal((1, 2, 1, 1), (r.Equal, r.Differing, r.OnlyOld, r.OnlyNew));
        Assert.All(r.Rows, d => Assert.InRange(d.Score!.Value, 0.7, 1));
        Assert.Contains(r.Rows, d => d.Old[0] == "Dr. Ana Ruiz" && d.New[0] == "Ana Ruiz");
        Assert.Contains(r.Rows, d => d.Old[0] == "Ben Chen" && d.New[0] == "Chen, Ben");
        // One to one: two identical Old rows can't both take the one New row.
        var twice = ParityEngine.Compare(new TextTable("o", ["v"], [["same text"], ["same text"]]), new TextTable("n", ["v"], [["same text"]]),
            new CheckSpec { Fuzzy = new FuzzySpec { Enabled = true } });
        Assert.Equal((1, 1), (twice.Equal, twice.OnlyOld));
        // A higher threshold matches fewer.
        check.Fuzzy.Threshold = 0.99;
        check.Fuzzy.Kinds = null;
        var strict = ParityEngine.Compare(old, @new, check);
        Assert.Equal((1, 0), (strict.Equal, strict.Differing));
    }

    [Fact]
    public void Vectors_are_the_same_for_the_same_text_and_unit_length()
    {
        var a = Vectorizer.Row(["Robert Smith"], [FieldKind.Name]);
        var b = Vectorizer.Row(["Smith, Bob"], [FieldKind.Name]);   // a nickname and "Last, First", cleaned up first
        Assert.Equal(1, a.Dot(b), 3);
        Assert.Equal(1, a.Dot(a), 3);
        Assert.InRange(Vectorizer.Row(["Robert Smith"], [FieldKind.Text]).Dot(Vectorizer.Row(["Rachel Jones"], [FieldKind.Text])), 0, 0.4);
        Assert.True(Vectorizer.Row([""], [FieldKind.Text]).IsEmpty);
    }

    [Fact]
    public void Text_files_compare_line_by_line_and_an_inserted_line_shifts_nothing()
    {
        var dir = Directory.CreateTempSubdirectory("apc-lines-").FullName;
        File.WriteAllText(Path.Combine(dir, "a.txt"), "one\ntwo\nthree\nfour\n");
        File.WriteAllText(Path.Combine(dir, "b.txt"), "one\ntwo\ninserted\nthree\nFOUR\n");
        var check = new CheckSpec { Name = "t", Old = new SideSpec { Path = Path.Combine(dir, "a.txt") }, New = new SideSpec { Path = Path.Combine(dir, "b.txt") } };
        Assert.Equal("text", check.Old.ResolvedKind);
        var r = new ParityEngine().Run(check, TestContext.Current.CancellationToken);
        Assert.Null(r.Error);
        Assert.Equal("lines", r.Matching);
        Assert.Equal((3, 1, 0, 1), (r.Equal, r.Differing, r.OnlyOld, r.OnlyNew));
        Assert.Equal("case", r.Classes.Single().Kind);
        Assert.Equal("line 4", r.Rows[0].Key);
        Assert.Equal("inserted", r.OnlyNewRows[0].Values[0]);
    }

    [Fact]
    public void Folders_pair_files_by_name_tables_by_key_and_text_by_line()
    {
        var r = new ParityEngine().Run(new CheckSpec
        {
            Name = "folders", Old = new SideSpec { Path = Samples.File("folders/old") }, New = new SideSpec { Path = Samples.File("folders/new") }, Keys = ["plan_code"],
        }, TestContext.Current.CancellationToken);
        Assert.Null(r.Error);
        Assert.Equal("folder", r.Matching);
        Assert.Equal(["legacy_audit.txt", "load_stats.txt", "plans.csv", "summary.txt"], r.Files.Select(f => f.Name));
        Assert.Equal(["old only", "new only", "both", "both"], r.Files.Select(f => f.Status));
        Assert.Equal(("table", "key"), (r.Files[2].Mode, r.Files[2].Result!.Matching));
        Assert.Equal(("lines", 2, 1), (r.Files[3].Mode, r.Files[3].Result!.Differing, r.Files[3].Result!.OnlyNew));
        Assert.Contains(r.Classes, c => c.Column == "plans.csv:base_premium" && c.Kind == "number_format");
        Assert.Contains(r.Classes, c => c.Column == "summary.txt:line" && c.Kind == "whitespace");
        Assert.Equal((1, 1), (r.FilesOnlyOld, r.FilesOnlyNew));
        Assert.False(r.Pass);
    }

    [Fact]
    public void The_samples_give_the_differences_they_were_seeded_with()
    {
        var engine = new ParityEngine();
        var members = engine.Run(new CheckSpec
        {
            Name = "members", Old = new SideSpec { Path = Samples.File("members_old.csv") }, New = new SideSpec { Path = Samples.File("members_new.csv") },
            Keys = ["member_id"], Mapping = new(StringComparer.OrdinalIgnoreCase) { ["gender"] = "sex" },
        }, TestContext.Current.CancellationToken);
        Assert.Null(members.Error);
        Assert.Equal((300, 299, 297, 3, 2), (members.OldRows, members.NewRows, members.Differing, members.OnlyOld, members.OnlyNew));
        Assert.Equal(["M1298", "M1299", "M1300"], members.OnlyOldRows.Select(r => r.Key));
        var byKind = members.Classes.ToDictionary(c => (c.Column, c.Kind), c => c.Count);
        Assert.Equal(297, byKind[("gender", "value_mapping")]);
        Assert.Equal(297, byKind[("enrolled_on", "date_format")]);
        Assert.Equal(60, byKind[("city", "truncation")]);
        Assert.Equal(30, byKind[("monthly_premium", "rounding")]);
        Assert.Equal(10, byKind[("city", "case")]);
        Assert.Equal(8, byKind[("phone", "null_vs_empty")]);
        Assert.Equal(6, byKind[("last_name", "whitespace")]);
        Assert.Equal(2, byKind[("first_name", "other")]);

        var claims = engine.Run(new CheckSpec
        {
            Name = "claims", Old = new SideSpec { Path = Samples.File("claims_old.csv") }, New = new SideSpec { Path = Samples.File("claims_new.csv") },
            Keys = ["claim_id", "line_no"],
        }, TestContext.Current.CancellationToken);
        Assert.Equal((2, 1), (claims.OnlyOld, claims.OnlyNew));
        var c = claims.Classes.ToDictionary(x => (x.Column, x.Kind, x.Parameter), x => x.Count);
        Assert.Equal(192, c[("diagnosis", "truncation", "New cut to 30 characters")]);
        Assert.Equal(38, c[("paid_amount", "sign_flip", "")]);
        Assert.Equal(17, c[("billed_amount", "constant_offset", "+10")]);
        Assert.Equal(7, c[("service_date", "constant_offset", "+1 day")]);
        Assert.Equal(6, c[("paid_amount", "number_format", "trailing zeros or notation")]);

        var providers = engine.Run(new CheckSpec
        {
            Name = "providers", Old = new SideSpec { Path = Samples.File("providers_old.csv") }, New = new SideSpec { Path = Samples.File("providers_new.csv") },
            Mapping = new(StringComparer.OrdinalIgnoreCase) { ["provider_name"] = "name" }, Ignored = ["provider_ref"],
            Fuzzy = new FuzzySpec { Enabled = true, Columns = ["provider_name", "specialty", "city"], Threshold = 0.6, Kinds = new() { ["provider_name"] = "name" } },
        }, TestContext.Current.CancellationToken);
        Assert.Equal((58, 2, 1), (providers.Equal + providers.Differing, providers.OnlyOld, providers.OnlyNew));
        Assert.Equal(15, providers.Classes.Single(x => x.Kind == "punctuation").Count);
    }

    [Fact]
    public void Database_sides_run_read_only_sql_and_a_saved_query_builder_query()
    {
        var root = Samples.Copy();
        var r = new ParityEngine().Run(new CheckSpec
        {
            Name = "db",
            Old = new SideSpec { Kind = "qry", Path = Path.Combine(root, "legacy-members.qry") },
            New = new SideSpec { Kind = "sql", Path = Path.Combine(root, "rebuilt.db"), Sql = "SELECT member_id, first_name, last_name, plan_code, monthly_premium FROM members" },
            Keys = ["member_id"],
        }, TestContext.Current.CancellationToken);
        Assert.Null(r.Error);
        Assert.Equal((120, 117, 3), (r.OldRows, r.Equal, r.Differing));
        Assert.Equal(("constant_offset", "+0.01", 3), (r.Classes[0].Kind, r.Classes[0].Parameter, r.Classes[0].Count));
        // Whatever the SQL says, nothing is written.
        var write = new ParityEngine().Run(new CheckSpec
        {
            Name = "w", Old = new SideSpec { Kind = "sql", Path = Path.Combine(root, "rebuilt.db"), Sql = "DELETE FROM members" },
            New = new SideSpec { Kind = "sql", Path = Path.Combine(root, "rebuilt.db"), Sql = "SELECT 1" },
        }, TestContext.Current.CancellationToken);
        Assert.NotNull(write.Error);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(root, "rebuilt.db")};Mode=ReadOnly;Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM members";
        Assert.Equal(120L, cmd.ExecuteScalar());
    }

    [Fact]
    public void A_check_that_cannot_run_says_why_instead_of_throwing()
    {
        var r = new ParityEngine().Run(new CheckSpec { Name = "x", Old = new SideSpec { Path = "/nowhere/a.csv" }, New = new SideSpec { Path = "/nowhere/b.csv" } }, TestContext.Current.CancellationToken);
        Assert.Equal("ERROR", r.Verdict);
        Assert.Contains("a.csv", r.Error);
        Assert.False(r.Pass);
        var mixed = new ParityEngine().Run(new CheckSpec { Name = "x", Old = new SideSpec { Path = Samples.File("folders/old") }, New = new SideSpec { Path = Samples.File("members_old.csv") } }, TestContext.Current.CancellationToken);
        Assert.Contains("folder is compared with a folder", mixed.Error);
    }

    [Fact]
    public void Csv_reads_quotes_commas_and_line_breaks_and_xlsx_reads_a_sheet()
    {
        var dir = Directory.CreateTempSubdirectory("apc-src-").FullName;
        var csv = Path.Combine(dir, "q.csv");
        File.WriteAllText(csv, "﻿id,note,amount\r\n1,\"Smith, Ann\",\"1,234.50\"\r\n2,\"said \"\"hi\"\"\nthen left\",7\r\n\r\n");
        var t = Csv.Read(csv);
        Assert.Equal(["id", "note", "amount"], t.Columns);
        Assert.Equal(2, t.Rows.Count);
        Assert.Equal("Smith, Ann", t.Rows[0][1]);
        Assert.Equal("said \"hi\"\nthen left", t.Rows[1][1]);
        Csv.Write(Path.Combine(dir, "back.csv"), t.Columns, t.Rows);
        Assert.Equal(t.Rows[1][1], Csv.Read(Path.Combine(dir, "back.csv")).Rows[1][1]);

        var xlsx = Path.Combine(dir, "w.xlsx");
        using (var book = new ClosedXML.Excel.XLWorkbook())
        {
            book.Worksheets.Add("Cover").Cell(1, 1).Value = "Not this one";
            var s = book.Worksheets.Add("Members");
            s.Cell(1, 1).Value = "member_id"; s.Cell(1, 2).Value = "joined"; s.Cell(1, 3).Value = "premium";
            s.Cell(2, 1).Value = "M1"; s.Cell(2, 2).Value = new DateTime(2026, 3, 4); s.Cell(2, 3).Value = 12.5;
            book.SaveAs(xlsx);
        }
        var x = Xlsx.Read(xlsx, "members");
        Assert.Equal(["member_id", "joined", "premium"], x.Columns);
        Assert.Equal(["M1", "2026-03-04", "12.5"], x.Rows[0]);
        Assert.Throws<ArgumentException>(() => Xlsx.Read(xlsx, "Nope"));
        Assert.Equal("Not this one", Xlsx.Read(xlsx, null).Columns[0]);
    }

    [Fact]
    public void A_suite_saves_its_paths_relative_to_itself_and_moves_with_its_data()
    {
        var root = Samples.Copy();
        var suite = new Suite
        {
            Checks = [new CheckSpec { Name = "members", Old = new SideSpec { Path = Path.Combine(root, "members_old.csv") }, New = new SideSpec { Path = Path.Combine(root, "members_new.csv") }, Keys = ["member_id"] }],
            Selected = "members",
        };
        Directory.CreateDirectory(Path.Combine(root, "suites"));
        var file = Path.Combine(root, "suites", "s.parity");
        SuiteFile.Save(suite, file);
        Assert.Contains("\"../members_old.csv\"", File.ReadAllText(file));
        var moved = Directory.CreateTempSubdirectory("apc-moved-").FullName;
        Directory.Move(root, Path.Combine(moved, "copy"));
        var back = SuiteFile.Load(Path.Combine(moved, "copy", "suites", "s.parity"));
        Assert.Equal(Path.Combine(moved, "copy", "members_old.csv"), back.Checks[0].Old.Path);
        Assert.Equal("members", back.Current!.Name);
        Assert.Throws<InvalidDataException>(() => SuiteFile.FromJson("{\"format\":\"something.else\",\"checks\":[]}"));
    }

    [Fact]
    public void The_history_undoes_redoes_squashes_and_amends_without_a_step()
    {
        var h = new SuiteHistory(new Suite());
        var s = h.Current;
        s.Checks.Add(new CheckSpec { Name = "a" });
        Assert.True(h.Commit(s, "add a"));
        Assert.False(h.Commit(h.Current, "nothing"));
        s = h.Current;
        s.Checks.Add(new CheckSpec { Name = "b" });
        h.Commit(s, "add b");
        Assert.True(h.IsDirty);
        h.Undo();
        Assert.Single(h.Current.Checks);
        h.Redo();
        Assert.Equal(2, h.Current.Checks.Count);
        h.Squash(2, "both");
        Assert.Equal(["both"], h.Steps);
        s = h.Current;
        s.Selected = "b";
        h.Amend(s);
        Assert.Equal(["both"], h.Steps);
        Assert.Equal("b", h.Current.Selected);
        h.MarkSaved();
        Assert.False(h.IsDirty);
    }

    [Fact]
    public void Masking_keeps_the_shape_and_hides_the_value()
    {
        Assert.Equal("J*** S****", Mask.Value("John Smith"));
        Assert.Equal("####-##-##", Mask.Value("1980-03-04"));
        Assert.Equal("M####", Mask.Value("M1001"));
        Assert.Equal("$#,###.##", Mask.Value("$1,234.50"));
        Assert.Equal("", Mask.Value(""));
        Assert.Equal("John", Mask.Show("John", true));
    }

    [Fact]
    public void The_setup_editor_s_text_reads_back_what_it_writes()
    {
        var rules = new List<ColumnRule>
        {
            new() { Column = "amount", AbsTolerance = 0.05, Trim = true },
            new() { Column = "rate", RelTolerance = 0.001 },
            new() { Column = "*", IgnoreCase = true, Date = true, NullEqualsEmpty = true },
        };
        var text = SetupText.Rules(rules);
        Assert.Equal("amount: ± 0.05, trim\nrate: ± 0.1%\n*: ignore case, date, null = empty", text);
        var back = SetupText.ParseRules(text);
        Assert.Equal(SetupText.Rules(back), text);
        Assert.Equal(0.001, back[1].RelTolerance!.Value, 6);
        Assert.Equal(0.02, SetupText.ParseRules("x: abs=0.02")[0].AbsTolerance);
        Assert.Throws<FormatException>(() => SetupText.ParseRules("x: sometimes"));
        Assert.Equal(new Dictionary<string, string> { ["gender"] = "sex", ["dob"] = "birth_date" }, SetupText.ParseMapping("gender → sex, dob = birth_date"));
        Assert.Throws<FormatException>(() => SetupText.ParseMapping("gender"));
        Assert.Equal(["a", "b"], SetupText.ParseList(" a, b ,a "));
    }

    [Fact]
    public void Suggestions_find_the_renamed_column_and_the_key_or_suggest_fuzzy_matching()
    {
        var members = Setup.Suggest(Csv.Read(Samples.File("members_old.csv")), Csv.Read(Samples.File("members_new.csv")));
        Assert.Equal("sex", members.Mapping["gender"]);
        Assert.Equal(["member_id"], members.Keys);
        Assert.Contains("monthly_premium", members.NumericColumns);
        Assert.Contains("birth_date", members.DateColumns);
        var providers = Setup.Suggest(Csv.Read(Samples.File("providers_old.csv")), Csv.Read(Samples.File("providers_new.csv")));
        Assert.Equal("name", providers.Mapping["provider_name"]);
        Assert.Empty(providers.Keys);
        Assert.NotEmpty(providers.FuzzyColumns);
        Assert.Contains(providers.Notes, n => n.Contains("provider_ref"));
    }

    [Fact]
    public void Reports_are_written_as_a_workbook_and_a_web_page()
    {
        var dir = Directory.CreateTempSubdirectory("apc-report-").FullName;
        var r = Pairs([("Smith", "Smith "), ("1", "2")]);
        Report.Write(Path.Combine(dir, "r.xlsx"), [r, Pairs([("a", "a")])], "Report");
        using (var book = new ClosedXML.Excel.XLWorkbook(Path.Combine(dir, "r.xlsx")))
        {
            Assert.Equal(["Summary", "t", "t 2"], book.Worksheets.Select(w => w.Name));
            Assert.Equal("FAIL", book.Worksheet("Summary").Cell(5, 2).GetString());
            Assert.Equal("PASS", book.Worksheet("Summary").Cell(6, 2).GetString());
        }
        Report.Write(Path.Combine(dir, "r.html"), [r], "Report <1>");
        var html = File.ReadAllText(Path.Combine(dir, "r.html"));
        Assert.Contains("Report &lt;1&gt;", html);
        Assert.Contains("class=d", html);
        Assert.Contains("prefers-color-scheme:dark", html);
        Assert.Throws<NotSupportedException>(() => Report.Write(Path.Combine(dir, "r.pdf"), [r], "x"));
        var text = Report.Text([r], values: false);
        Assert.Contains("FAIL  t", text);
        Assert.Contains("\"S****\"", text);
        Assert.DoesNotContain("Smith", text);
    }
}

/// <summary>AVAParityCheck --run: a suite for CI, printed, with an exit code.</summary>
public sealed class CommandLineTests
{
    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = CommandLine.Run(args, o, e, null);
        return (code, o.ToString(), e.ToString());
    }

    private static string Suite(string root, bool passing)
    {
        var s = new Suite
        {
            Checks =
            [
                new CheckSpec { Name = "plans", Old = new SideSpec { Path = Path.Combine(root, "folders/old/plans.csv") }, New = new SideSpec { Path = Path.Combine(root, "folders/old/plans.csv") }, Keys = ["plan_code"] },
            ],
        };
        if (!passing)
            s.Checks.Add(new CheckSpec { Name = "members", Old = new SideSpec { Path = Path.Combine(root, "members_old.csv") }, New = new SideSpec { Path = Path.Combine(root, "members_new.csv") }, Keys = ["member_id"], Mapping = new(StringComparer.OrdinalIgnoreCase) { ["gender"] = "sex" } });
        var file = Path.Combine(root, passing ? "pass.parity" : "fail.parity");
        SuiteFile.Save(s, file);
        return file;
    }

    [Fact]
    public void A_passing_suite_exits_0_and_a_failing_one_exits_1()
    {
        var root = Samples.Copy();
        var pass = Run("--run", Suite(root, true));
        Assert.Equal(0, pass.Code);
        Assert.Contains("PASS  plans", pass.Out);
        Assert.Contains("1 of 1 check passed.", pass.Out);
        var fail = Run("--run", Suite(root, false));
        Assert.Equal(1, fail.Code);
        Assert.Contains("FAIL  members", fail.Out);
        Assert.Contains("1 of 2 checks passed. 1 failed.", fail.Out);
        Assert.Equal(0, Run("--run", Suite(root, false), "--check", "plans").Code);
    }

    [Fact]
    public void Values_are_masked_in_the_printout_unless_asked_for_and_reports_are_written()
    {
        var root = Samples.Copy();
        var file = Suite(root, false);
        var masked = Run("--run", file, "--check", "members");
        Assert.Contains("\"F\" → \"F*****\"", masked.Out);
        Assert.DoesNotContain("Female", masked.Out);
        var shown = Run("--run", file, "--check", "members", "--values", "--report", Path.Combine(root, "r.html"), "--report", Path.Combine(root, "r.xlsx"));
        Assert.Contains("\"F\" → \"Female\"", shown.Out);
        Assert.True(File.Exists(Path.Combine(root, "r.html")));
        Assert.True(File.Exists(Path.Combine(root, "r.xlsx")));
    }

    [Fact]
    public void A_wrong_command_line_or_suite_exits_2()
    {
        var root = Samples.Copy();
        Assert.Equal(2, Run("--run").Code);
        Assert.Equal(2, Run("--run", Path.Combine(root, "missing.parity")).Code);
        Assert.Equal(2, Run("--run", Suite(root, true), "--check", "nope").Code);
        Assert.Equal(2, Run("--run", Suite(root, true), "--bogus").Code);
        File.WriteAllText(Path.Combine(root, "bad.parity"), "{ not json");
        Assert.Equal(2, Run("--run", Path.Combine(root, "bad.parity")).Code);
        Assert.Equal(2, Run("--run", Suite(root, true), "--report", Path.Combine(root, "r.pdf")).Code);
        Assert.True(CommandLine.Wanted(["--run", "x"]));
        Assert.False(CommandLine.Wanted(["--mcp"]));
    }
}
