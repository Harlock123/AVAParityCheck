using System.Data;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using AVAParityCheck.Agents;
using AVAParityCheck.Engine;

namespace AVAParityCheck;

/// <summary>
/// The window: the suite's checks on the left, the selected check's setup above, its results below (a summary, the
/// differing rows side by side, the difference classes, the rows on one side only and a folder check's files). Every
/// edit to the setup is one step in the suite's undo history, which agents share (Ctrl+Z undoes theirs too).
/// </summary>
public partial class MainWindow : Window
{
    private static readonly string[] Kinds = ["csv", "xlsx", "text", "folder", "sql", "qry"];

    /// <summary>The suite's undo history: every step is the whole suite after it (the person's edits and agents').</summary>
    private readonly SuiteHistory _history = new(new Suite());

    /// <summary>The .parity file the suite was opened from or saved to, or null.</summary>
    private string? _filePath;

    /// <summary>Set while the window closes after the person agreed to lose unsaved changes.</summary>
    private bool _closing;

    /// <summary>Each check's last result, by name.</summary>
    internal Dictionary<string, CheckResult> Results { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Set while the list or the editor is being filled, so their events don't count as the person's edits.</summary>
    private bool _filling;

    /// <summary>A check is running.</summary>
    internal Task Running { get; private set; } = Task.CompletedTask;

    public MainWindow()
    {
        InitializeComponent();
        cboOldKind.ItemsSource = Kinds;
        cboNewKind.ItemsSource = Kinds;
        cboOldKind.SelectionChanged += (_, _) => ShowSideFields(cboOldKind, txtOldSheet, txtOldConnection, txtOldSql);
        cboNewKind.SelectionChanged += (_, _) => ShowSideFields(cboNewKind, txtNewSheet, txtNewConnection, txtNewSql);
        lstChecks.SelectionChanged += OnCheckSelected;
        _history.Changed += UpdateHistoryState;
        KeyDown += OnWindowKeyDown;
        Closing += OnClosing;
        SetUpAgents();
        ShowSuite();
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        // A text box takes its own Ctrl+Z (its text); everywhere else Ctrl+Z undoes a change to the suite.
        if (FocusManager?.GetFocusedElement() is TextBox && e.Key is Key.Z or Key.Y && ctrl) return;
        switch (e.Key)
        {
            case Key.F12: ToggleChat(); e.Handled = true; break;
            case Key.F5: _ = RunCheckAsync(); e.Handled = true; break;
            case Key.F6: _ = RunAllAsync(); e.Handled = true; break;
            case Key.Z when ctrl && !shift: Undo(); e.Handled = true; break;
            case Key.Y when ctrl:
            case Key.Z when ctrl && shift: Redo(); e.Handled = true; break;
            case Key.N when ctrl: OnNewClick(null, new RoutedEventArgs()); e.Handled = true; break;
            case Key.O when ctrl: OnOpenClick(null, new RoutedEventArgs()); e.Handled = true; break;
            case Key.S when ctrl: OnSaveClick(null, new RoutedEventArgs()); e.Handled = true; break;
        }
    }

    // ───────────────────────────── the suite and its history ─────────────────────────────

    /// <summary>The suite as it is now: a copy to change and commit.</summary>
    internal Suite Snapshot() => _history.Current;

    internal SuiteHistory History => _history;

    internal string? CurrentFilePath => _filePath;

    /// <summary>Makes <paramref name="suite"/> the suite as one undo step, and shows it.</summary>
    internal void Commit(Suite suite, string label)
    {
        _history.Commit(suite, label);
        ShowSuite();
    }

    /// <summary>Starts again from <paramref name="suite"/> (new, opened): nothing to undo, no results.</summary>
    internal void Adopt(Suite suite, string? path)
    {
        _history.Reset(suite);
        Results.Clear();
        _filePath = path;
        ShowSuite();
    }

    /// <summary>Shows the history's current suite: the list of checks, the selected one's setup and its results.</summary>
    internal void ShowSuite()
    {
        var doc = _history.Current;
        var current = doc.Current;
        _filling = true;
        try
        {
            lstChecks.ItemsSource = doc.Checks.Select(c => Results.TryGetValue(c.Name, out var r)
                ? $"{(r.Error != null ? "⚠" : r.Pass ? "✓" : "✗")}  {c.Name}{(r.Fingerprint != SuiteFile.Fingerprint(c) ? " (changed)" : "")}"
                : $"·  {c.Name}").ToList();
            lstChecks.SelectedIndex = current is null ? -1 : doc.Checks.IndexOf(current);
            FillEditor(current);
        }
        finally
        {
            _filling = false;
        }
        ShowResults(current);
        var ran = doc.Checks.Where(c => Results.ContainsKey(c.Name)).Select(c => Results[c.Name]).ToList();
        txtSuiteVerdict.Text = ran.Count == 0 ? $"{doc.Checks.Count} check{(doc.Checks.Count == 1 ? "" : "s")}, none run yet."
            : $"{ran.Count(r => r.Pass)} of {doc.Checks.Count} passed{(ran.Count < doc.Checks.Count ? $" ({doc.Checks.Count - ran.Count} not run)" : "")}.";
        cmdRemoveCheck.IsEnabled = current != null;
        cmdRunCheck.IsEnabled = current != null;
        cmdRunAll.IsEnabled = doc.Checks.Count > 0;
        SetupPanel.IsEnabled = current != null;
        UpdateTitle();
    }

    /// <summary>A check ran (an agent's run): show its results.</summary>
    internal void ShowCheckResult(string check)
    {
        var doc = _history.Current;
        if (doc.Find(check) is { } c && !c.Name.Equals(doc.Current?.Name, StringComparison.OrdinalIgnoreCase))
        {
            doc.Selected = c.Name;
            _history.Amend(doc);
        }
        ShowSuite();
        tabsResults.SelectedItem = tabSummary;
    }

    private void OnCheckSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_filling || lstChecks.SelectedIndex < 0) return;
        var doc = _history.Current;
        if (lstChecks.SelectedIndex >= doc.Checks.Count) return;
        var name = doc.Checks[lstChecks.SelectedIndex].Name;
        if (name == doc.Current?.Name) return;
        // What's selected isn't an edit: it rides on the current step.
        doc.Selected = name;
        _history.Amend(doc);
        ShowSuite();
    }

    private void UpdateHistoryState()
    {
        cmdUndo.IsEnabled = UndoMenuItem.IsEnabled = _history.CanUndo;
        cmdRedo.IsEnabled = RedoMenuItem.IsEnabled = _history.CanRedo;
        ToolTip.SetTip(cmdUndo, _history.UndoLabel is { } u ? $"Undo {u} (Ctrl+Z)" : "Undo (Ctrl+Z)");
        ToolTip.SetTip(cmdRedo, _history.RedoLabel is { } r ? $"Redo {r} (Ctrl+Y)" : "Redo (Ctrl+Y)");
        UpdateTitle();
    }

    private void UpdateTitle() =>
        Title = $"{(_filePath is null ? "Untitled" : Path.GetFileName(_filePath))}{(_history.IsDirty ? " *" : "")} - AVA Parity Check";

    private void Undo()
    {
        if (!_history.CanUndo) return;
        var what = _history.UndoLabel;
        _history.Undo();
        ShowSuite();
        Say($"Undid: {what}");
    }

    private void Redo()
    {
        if (!_history.CanRedo) return;
        var what = _history.RedoLabel;
        _history.Redo();
        ShowSuite();
        Say($"Redid: {what}");
    }

    private void OnUndoClick(object? sender, RoutedEventArgs e) => Undo();

    private void OnRedoClick(object? sender, RoutedEventArgs e) => Redo();

    // ───────────────────────────── the setup editor ─────────────────────────────

    private void FillEditor(CheckSpec? c)
    {
        txtSetupProblem.Text = "";
        txtName.Text = c?.Name ?? "";
        FillSide(c?.Old, cboOldKind, txtOldPath, txtOldSheet, txtOldConnection, txtOldSql);
        FillSide(c?.New, cboNewKind, txtNewPath, txtNewSheet, txtNewConnection, txtNewSql);
        txtKeys.Text = c is null ? "" : SetupText.List(c.Keys);
        txtMapping.Text = c is null ? "" : SetupText.Mapping(c.Mapping);
        txtIgnored.Text = c is null ? "" : SetupText.List(c.Ignored);
        txtRules.Text = c is null ? "" : SetupText.Rules(c.Rules);
        txtAccept.Text = c is null ? "" : SetupText.List(c.Accept);
        chkFuzzy.IsChecked = c?.Fuzzy?.Enabled == true;
        txtFuzzyColumns.Text = c?.Fuzzy is { } f ? SetupText.List(f.Columns) : "";
        txtThreshold.Text = (c?.Fuzzy?.Threshold ?? 0.8).ToString("0.##", CultureInfo.InvariantCulture);
    }

    private void FillSide(SideSpec? side, ComboBox kind, TextBox path, TextBox sheet, TextBox connection, TextBox sql)
    {
        kind.SelectedIndex = side is null ? 0 : Math.Max(0, Array.IndexOf(Kinds, side.ResolvedKind));
        path.Text = side?.Path is { } p ? Shown(p) : "";
        sheet.Text = side?.Sheet ?? "";
        connection.Text = side?.Connection ?? "";
        sql.Text = side?.Sql ?? "";
        ShowSideFields(kind, sheet, connection, sql);
    }

    /// <summary>A path as the editor shows it: relative to the suite's folder when it's inside it.</summary>
    private string Shown(string path)
    {
        var folder = BaseFolder;
        var rel = Path.GetRelativePath(folder, path);
        return Path.IsPathRooted(rel) ? path : rel.Replace('\\', '/');
    }

    /// <summary>The folder relative paths in the editor start from: the suite's, else the agents' working folder.</summary>
    private string BaseFolder => _filePath is { } f && Path.GetDirectoryName(f) is { Length: > 0 } d ? d : AgentRoot;

    /// <summary>Only the fields a side's kind uses: a sheet for .xlsx, a connection and SQL for a query.</summary>
    private static void ShowSideFields(ComboBox kind, TextBox sheet, TextBox connection, TextBox sql)
    {
        var k = Kinds[Math.Max(0, kind.SelectedIndex)];
        sheet.IsVisible = k == "xlsx";
        connection.IsVisible = k is "sql" or "qry";
        sql.IsVisible = k == "sql";
    }

    private SideSpec ReadSide(ComboBox kind, TextBox path, TextBox sheet, TextBox connection, TextBox sql)
    {
        var p = path.Text?.Trim() ?? "";
        return new SideSpec
        {
            Kind = Kinds[Math.Max(0, kind.SelectedIndex)],
            Path = p.Length == 0 ? null : Path.GetFullPath(Path.Combine(BaseFolder, p)),
            Sheet = sheet.IsVisible ? Blank(sheet.Text ?? "") : null,
            Connection = connection.IsVisible ? Blank(connection.Text ?? "") : null,
            Sql = sql.IsVisible ? Blank(sql.Text ?? "") : null,
        };
    }

    /// <summary>The editor's fields as the selected check, committed as one undo step.</summary>
    internal bool ApplyEditor()
    {
        var doc = _history.Current;
        if (doc.Current is not { } c) return false;
        var i = doc.Checks.IndexOf(c);
        try
        {
            var name = txtName.Text?.Trim() ?? "";
            if (name.Length == 0) throw new FormatException("The check needs a name.");
            if (doc.Checks.Any(x => x != c && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new FormatException($"There's already a check \"{name}\".");
            var edited = c.Clone();
            edited.Name = name;
            edited.Old = ReadSide(cboOldKind, txtOldPath, txtOldSheet, txtOldConnection, txtOldSql);
            edited.New = ReadSide(cboNewKind, txtNewPath, txtNewSheet, txtNewConnection, txtNewSql);
            edited.Keys = SetupText.ParseList(txtKeys.Text);
            edited.Mapping = SetupText.ParseMapping(txtMapping.Text);
            edited.Ignored = SetupText.ParseList(txtIgnored.Text);
            edited.Rules = SetupText.ParseRules(txtRules.Text);
            edited.Accept = SetupText.ParseList(txtAccept.Text).Select(DiffKinds.Parse).ToList();
            if (!double.TryParse(txtThreshold.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold) || threshold is < 0.5 or > 1)
                throw new FormatException("The fuzzy threshold is a number from 0.5 to 1.");
            var fuzzyColumns = SetupText.ParseList(txtFuzzyColumns.Text);
            edited.Fuzzy = chkFuzzy.IsChecked == true || c.Fuzzy != null || fuzzyColumns.Count > 0
                ? new FuzzySpec { Enabled = chkFuzzy.IsChecked == true, Columns = fuzzyColumns, Threshold = threshold, Kinds = c.Fuzzy?.Kinds }
                : null;
            doc.Checks[i] = edited;
            if (!name.Equals(c.Name, StringComparison.Ordinal))
            {
                doc.Selected = name;
                if (Results.Remove(c.Name, out var r)) Results[name] = r;
            }
            if (SuiteFile.ToJson(doc) == SuiteFile.ToJson(_history.Current))
            {
                Say("Nothing changed.");
                return false;
            }
            Commit(doc, $"Edit {name}");
            Say($"Changed {name}. Run Check (F5) to compare again.");
            return true;
        }
        catch (Exception e) when (e is FormatException or ArgumentException)
        {
            txtSetupProblem.Text = e.Message;
            return false;
        }
    }

    private void OnApplyClick(object? sender, RoutedEventArgs e) => ApplyEditor();

    private void OnRevertClick(object? sender, RoutedEventArgs e) => ShowSuite();

    private async void OnBrowseOldClick(object? sender, RoutedEventArgs e) => await Browse(cboOldKind, txtOldPath);

    private async void OnBrowseNewClick(object? sender, RoutedEventArgs e) => await Browse(cboNewKind, txtNewPath);

    private async Task Browse(ComboBox kind, TextBox path)
    {
        string? chosen;
        if (Kinds[Math.Max(0, kind.SelectedIndex)] == "folder")
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "The side's folder", AllowMultiple = false });
            chosen = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        }
        else
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "The side's file", AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Extracts and queries") { Patterns = ["*.csv", "*.tsv", "*.xlsx", "*.txt", "*.qry", "*.db", "*.sqlite"] },
                    FilePickerFileTypes.All,
                ],
            });
            chosen = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        }
        if (chosen is null) return;
        path.Text = Shown(chosen);
        var guess = new SideSpec { Path = chosen }.ResolvedKind;
        if (Path.GetExtension(chosen).ToLowerInvariant() is ".db" or ".sqlite" or ".sqlite3") guess = "sql";
        kind.SelectedIndex = Array.IndexOf(Kinds, guess);
    }

    // ───────────────────────────── checks ─────────────────────────────

    private void OnAddCheckClick(object? sender, RoutedEventArgs e) => AddCheck();

    /// <summary>Adds an empty check and selects it, for the person to fill in.</summary>
    internal void AddCheck()
    {
        var doc = _history.Current;
        var n = 1;
        while (doc.Find($"Check {n}") != null) n++;
        var c = new CheckSpec { Name = $"Check {n}", Old = new SideSpec { Kind = "csv" }, New = new SideSpec { Kind = "csv" } };
        doc.Checks.Add(c);
        doc.Selected = c.Name;
        Commit(doc, $"Add {c.Name}");
        Say("Added a check: give it its Old and New sides, then Apply Changes.");
        txtName.Focus();
    }

    private void OnRemoveCheckClick(object? sender, RoutedEventArgs e)
    {
        var doc = _history.Current;
        if (doc.Current is not { } c) return;
        doc.Checks.Remove(doc.Checks.First(x => x.Name == c.Name));
        doc.Selected = doc.Checks.FirstOrDefault()?.Name;
        Commit(doc, $"Remove {c.Name}");
        Say($"Removed {c.Name}. Ctrl+Z brings it back.");
    }

    private void OnRunCheckClick(object? sender, RoutedEventArgs e) => _ = RunCheckAsync();

    private void OnRunAllClick(object? sender, RoutedEventArgs e) => _ = RunAllAsync();

    /// <summary>Runs the selected check off the window's thread and shows its results.</summary>
    internal Task RunCheckAsync()
    {
        if (!Running.IsCompleted) return Running;
        var doc = _history.Current;
        if (doc.Current is not { } c) return Task.CompletedTask;
        return Running = RunChecks([c]);
    }

    internal Task RunAllAsync()
    {
        if (!Running.IsCompleted) return Running;
        var doc = _history.Current;
        return doc.Checks.Count == 0 ? Task.CompletedTask : Running = RunChecks(doc.Checks);
    }

    private async Task RunChecks(List<CheckSpec> checks)
    {
        cmdRunCheck.IsEnabled = cmdRunAll.IsEnabled = false;
        Say(checks.Count == 1 ? $"Running {checks[0].Name}…" : $"Running {checks.Count} checks…");
        var engine = new Engine.ParityEngine(Agents.Connections);
        var results = await Task.Run(() => checks.Select(c => engine.Run(c)).ToList());
        foreach (var r in results) Results[r.Name] = r;
        ShowSuite();
        tabsResults.SelectedItem = tabSummary;
        Say(results.Count == 1 ? $"{results[0].Name}: {results[0].Line()}" : $"{results.Count(r => r.Pass)} of {results.Count} checks passed.");
    }

    // ───────────────────────────── results ─────────────────────────────

    private void ShowResults(CheckSpec? check)
    {
        CheckResult? r = null;
        if (check != null) Results.TryGetValue(check.Name, out r);
        ResultsPanel.Present(check, r, showValues: true, diffRows: 0, root: BaseFolder);
        Differences.Present(r, showValues: true);
        tabDifferences.Header = r is null ? "Differences" : $"Differences ({r.Differing:N0})";
        tabClasses.Header = r is null ? "Difference Classes" : $"Difference Classes ({r.Classes.Count})";
        tabOnlyOld.Header = r is null ? "Only in Old" : $"Only in Old ({r.OnlyOld:N0})";
        tabOnlyNew.Header = r is null ? "Only in New" : $"Only in New ({r.OnlyNew:N0})";
        tabFiles.IsVisible = r?.Files.Count > 0;

        var classes = new DataTable();
        foreach (var h in new[] { "Id", "Column", "Kind", "Pattern", "Count", "Accepted", "Example key", "Old", "New" }) classes.Columns.Add(h, typeof(string));
        foreach (var c in r?.Classes ?? [])
            foreach (var x in c.Examples.DefaultIfEmpty(new Example("", "", "")).Take(3))
                classes.Rows.Add(c.Id, c.Column, c.Kind.Replace('_', ' '), c.Parameter, c.Count.ToString("N0"), c.Accepted ? "yes" : "", x.Key, x.Old, x.New);
        ClassesGrid.PopulateFromDataTable(classes);
        OnlyOldGrid.PopulateFromDataTable(Rows(r?.OldColumns, r?.OnlyOldRows));
        OnlyNewGrid.PopulateFromDataTable(Rows(r?.NewColumns, r?.OnlyNewRows));
        var files = new DataTable();
        foreach (var h in new[] { "File", "Paired", "Compared as", "Result" }) files.Columns.Add(h, typeof(string));
        foreach (var f in r?.Files ?? []) files.Rows.Add(f.Name, f.Status, f.Result != null ? f.Mode : "", f.Result?.Line() ?? "");
        FilesGrid.PopulateFromDataTable(files);
    }

    private static DataTable Rows(List<string>? columns, List<RowRef>? rows)
    {
        var table = new DataTable();
        if (columns is null || rows is null) return table;
        table.Columns.Add("Key", typeof(string));
        foreach (var c in columns)
        {
            var unique = c;
            for (var n = 2; table.Columns.Contains(unique); n++) unique = $"{c}_{n}";
            table.Columns.Add(unique, typeof(string));
        }
        foreach (var row in rows.Take(10_000))
            table.Rows.Add([row.Key, .. row.Values.Take(columns.Count).Cast<object>()]);
        return table;
    }

    // ───────────────────────────── files ─────────────────────────────

    private async void OnNewClick(object? sender, RoutedEventArgs e)
    {
        if (_history.IsDirty && !await Ask("The suite has unsaved changes. Start a new one anyway?")) return;
        Adopt(new Suite(), null);
        Say("A new suite.");
    }

    private async void OnOpenClick(object? sender, RoutedEventArgs e)
    {
        if (_history.IsDirty && !await Ask("The suite has unsaved changes. Open another anyway?")) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open a suite", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Parity suites") { Patterns = ["*.parity"] }, FilePickerFileTypes.All],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        OpenSuite(path);
    }

    /// <summary>Opens a .parity file.</summary>
    internal bool OpenSuite(string path)
    {
        try
        {
            Adopt(SuiteFile.Load(path), path);
            Say($"Opened {Path.GetFileName(path)}: {_history.Current.Checks.Count} checks. Run All (F6) runs them.");
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            Say($"Couldn't open {Path.GetFileName(path)}: {ex.Message}");
            return false;
        }
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_filePath is null) await SaveAs();
        else SaveTo(_filePath);
    }

    private async void OnSaveAsClick(object? sender, RoutedEventArgs e) => await SaveAs();

    private async Task SaveAs()
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save the suite", DefaultExtension = "parity", SuggestedFileName = _filePath is null ? "suite.parity" : Path.GetFileName(_filePath),
            FileTypeChoices = [new FilePickerFileType("Parity suite") { Patterns = ["*.parity"] }],
        });
        if (file?.TryGetLocalPath() is { } path) SaveTo(path);
    }

    /// <summary>Saves the suite to <paramref name="path"/>, its paths relative to the file.</summary>
    internal void SaveTo(string path)
    {
        try
        {
            SuiteFile.Save(_history.Current, path);
            _filePath = path;
            _history.MarkSaved();
            UpdateTitle();
            Say($"Saved {Path.GetFileName(path)}. In CI: AVAParityCheck --run {Path.GetFileName(path)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Say($"Couldn't save: {ex.Message}");
        }
    }

    private async void OnExportClick(object? sender, RoutedEventArgs e)
    {
        var doc = _history.Current;
        var results = doc.Checks.Where(c => Results.ContainsKey(c.Name)).Select(c => Results[c.Name]).ToList();
        if (results.Count == 0) { Say("Run the checks first (Run All, F6): the report is their results."); return; }
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export the report", DefaultExtension = "xlsx", SuggestedFileName = "parity-report.xlsx",
            FileTypeChoices = [new FilePickerFileType("Excel workbook") { Patterns = ["*.xlsx"] }, new FilePickerFileType("Web page") { Patterns = ["*.html"] }],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        try
        {
            Report.Write(path, results, _filePath is null ? "AVA Parity Check report" : Path.GetFileNameWithoutExtension(_filePath));
            Say($"Exported the report to {path}.");
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
        {
            Say($"Couldn't export: {ex.Message}");
        }
    }

    private void OnExitClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closing || !_history.IsDirty) return;
        e.Cancel = true;
        if (await Ask("The suite has unsaved changes. Close without saving them?"))
        {
            _closing = true;
            Close();
        }
    }

    /// <summary>A yes-or-no question in a small dialog.</summary>
    private async Task<bool> Ask(string question)
    {
        var answer = false;
        var dialog = new Window { Title = "AVA Parity Check", Width = 420, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var yes = new Button { Content = "Yes", MinWidth = 80 };
        var no = new Button { Content = "No", MinWidth = 80 };
        yes.Click += (_, _) => { answer = true; dialog.Close(); };
        no.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(20), Spacing = 16,
            Children =
            {
                new TextBlock { Text = question, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { yes, no } },
            },
        };
        await ChatLook.ShowModal(dialog, this);
        return answer;
    }
}
