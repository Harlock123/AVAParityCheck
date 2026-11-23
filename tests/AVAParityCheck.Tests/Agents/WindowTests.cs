using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AVAParityCheck.Agents.Chat;
using AVAParityCheck.Agents.Mcp;
using AVAParityCheck.Engine;
using Microsoft.Data.Sqlite;
using static AVAParityCheck.Tests.Agents.FakeModelServer;

namespace AVAParityCheck.Tests.Agents;

/// <summary>The window: its own editor and buttons, and agents working in it, on the one history.</summary>
public sealed class WindowTests
{
    internal static MainWindow Open(string root, int width = 1360, int height = 860)
    {
        var window = new MainWindow { Width = width, Height = height, AgentPipe = "avaparitycheck-test-" + Guid.NewGuid().ToString("N") };
        window.AgentSettings.WorkingFolder = root;
        window.ChatKeys = (new ApiKeyStore(null, null), new ApiKeyStore(null, null));
        // An earlier test window may have left the chat open in the (isolated) settings: tests open it themselves.
        window.AgentSettings.ChatOpen = false;
        window.Show();
        window.Agents.Connections = new ConnectionStore(null);
        return window;
    }

    internal static void Close(MainWindow window)
    {
        window.History.MarkSaved();
        window.Close();
        SqliteConnection.ClearAllPools();
    }

    internal static void Settle(int times = 20)
    {
        for (var i = 0; i < times; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
    }

    private static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Fact]
    public void The_person_sets_up_a_check_in_the_editor_runs_it_and_undoes_it() => HeadlessApp.Run(() =>
    {
        var root = Samples.Copy("apc-window-");
        var w = Open(root);
        try
        {
            Click(w.cmdAddCheck);
            Assert.Equal("Check 1", w.txtName.Text);
            w.txtName.Text = "members";
            w.txtOldPath.Text = "members_old.csv";
            w.txtNewPath.Text = "members_new.csv";
            w.txtKeys.Text = "member_id";
            w.txtMapping.Text = "gender → sex";
            w.txtRules.Text = "monthly_premium: ± 0.05";
            w.txtAccept.Text = "date_format, value_mapping";
            Click(w.cmdApply);
            var c = w.History.Current.Checks.Single();
            Assert.Equal(("members", "sex", 0.05), (c.Name, c.Mapping["gender"], c.Rules[0].AbsTolerance!.Value));
            Assert.Equal(Path.Combine(root, "members_old.csv"), c.Old.Path);
            Assert.Equal("Edit members", w.History.UndoLabel);

            w.txtRules.Text = "monthly_premium: sometimes";
            Click(w.cmdApply);
            Assert.Contains("isn't a rule setting", w.txtSetupProblem.Text);
            Assert.Equal("Edit members", w.History.UndoLabel);

            Samples.Wait(w.RunCheckAsync());
            var r = w.Results["members"];
            Assert.Equal(82, r.Differing);   // cut and upper-cased cities, padded names, NULL phones, two corrections
            Assert.Contains("✗", ((IEnumerable<string>)w.lstChecks.ItemsSource!).First());
            Assert.Equal($"Differences ({r.Differing:N0})", w.tabDifferences.Header);
            Assert.Equal(r.Differing, w.Differences.RowsShown);

            // Ctrl+Z (not in a text box, which takes its own) undoes the person's edit.
            w.FocusManager!.ClearFocus();
            w.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Z, KeyModifiers = KeyModifiers.Control });
            Assert.Equal("Check 1", w.History.Current.Checks.Single().Name);
            Click(w.cmdRedo);
            Assert.Equal("members", w.txtName.Text);

            // Save and open again: paths relative to the file.
            Directory.CreateDirectory(Path.Combine(root, "suites"));
            w.SaveTo(Path.Combine(root, "suites", "m.parity"));
            Assert.False(w.History.IsDirty);
            Assert.StartsWith("m.parity - ", w.Title);
            var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "suites", "m.parity"))).RootElement;
            Assert.Equal("../members_old.csv", saved.GetProperty("checks")[0].GetProperty("old").GetProperty("path").GetString());
            Assert.Equal("members_old.csv", w.txtOldPath.Text);   // the editor shows paths relative to the suite's folder… or the working folder
            Click(w.cmdRemoveCheck);
            Assert.Empty(w.History.Current.Checks);
            Assert.True(w.OpenSuite(Path.Combine(root, "suites", "m.parity")));
            Assert.Single(w.History.Current.Checks);
            Assert.False(w.History.CanUndo);
        }
        finally
        {
            Close(w);
        }
    });

    [Fact]
    public void Agents_work_in_the_open_window_and_the_person_undoes_their_steps() => HeadlessApp.Run(() =>
    {
        var root = Samples.Copy("apc-window-");
        var w = Open(root);
        var bridge = Samples.Wait(McpToolBridge.StartAsync(w.Agents.ChatHost(root, () => "Claude")));
        try
        {
            ToolOutcome Call(string tool, object args) =>
                Samples.Wait(bridge.CallAsync(tool, JsonSerializer.SerializeToElement(args).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())));
            var added = Call("add_check", new { name = "claims", old = new { path = "claims_old.csv" }, @new = new { path = "claims_new.csv" }, keys = new[] { "claim_id", "line_no" } });
            Assert.False(added.IsError, added.Text);
            Assert.Equal("claims", w.txtName.Text);
            Assert.Equal("claim_id, line_no", w.txtKeys.Text);
            var run = Call("run_check", new { });
            Assert.False(run.IsError, run.Text);
            Assert.True(w.Results.ContainsKey("claims"));
            Assert.Same(w.tabSummary, w.tabsResults.SelectedItem);

            // The person's Ctrl+Z takes the agent's step back.
            w.Focus();
            w.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Z, KeyModifiers = KeyModifiers.Control });
            Assert.Empty(w.History.Current.Checks);
            Assert.Equal("", w.txtName.Text);

            // Values stay out of reach until the person allows them.
            Assert.False(JsonDocument.Parse(Call("get_suite", new { }).Text).RootElement.GetProperty("agents_see_values").GetBoolean());
            w.SetAgentsSeeValues(true);
            Assert.True(JsonDocument.Parse(Call("get_suite", new { }).Text).RootElement.GetProperty("agents_see_values").GetBoolean());
            Assert.True(w.SeeValuesMenuItem.IsChecked);
            w.SetAgentsSeeValues(false);
        }
        finally
        {
            Samples.Wait(bridge.DisposeAsync().AsTask().ContinueWith(_ => true));
            Close(w);
        }
    });
}

/// <summary>
/// The README's pictures (opt-in: APC_SHOTS names the folder): the main window with a comparison run, its
/// Differences tab, and the AI Chat comparing on a scripted local model, and its setup.
/// </summary>
public sealed class Screenshots
{
    [Fact]
    public void Pictures() => HeadlessApp.Run(() =>
    {
        var dir = Environment.GetEnvironmentVariable("APC_SHOTS");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var root = Samples.Copy("apc-shot-");
        void Save(Window w, string name)
        {
            WindowTests.Settle();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            WindowTests.Settle(5);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            var frame = w.CaptureRenderedFrame();
            Assert.NotNull(frame);
            frame.Save(Path.Combine(dir, name));
        }

        // The main window: a suite of three checks, run, the claims check showing.
        var w = WindowTests.Open(root, 1500, 920);
        var suite = new Suite
        {
            Checks =
            [
                new CheckSpec { Name = "members", Old = new SideSpec { Path = Path.Combine(root, "members_old.csv") }, New = new SideSpec { Path = Path.Combine(root, "members_new.csv") }, Keys = ["member_id"], Mapping = new(StringComparer.OrdinalIgnoreCase) { ["gender"] = "sex" }, Accept = ["value_mapping", "date_format"] },
                new CheckSpec { Name = "claims", Old = new SideSpec { Path = Path.Combine(root, "claims_old.csv") }, New = new SideSpec { Path = Path.Combine(root, "claims_new.csv") }, Keys = ["claim_id", "line_no"], Rules = [new ColumnRule { Column = "paid_amount", AbsTolerance = 0 }] },
                new CheckSpec { Name = "plans", Old = new SideSpec { Path = Path.Combine(root, "folders/old/plans.csv") }, New = new SideSpec { Path = Path.Combine(root, "folders/old/plans.csv") }, Keys = ["plan_code"] },
            ],
            Selected = "claims",
        };
        Directory.CreateDirectory(Path.Combine(root, "suites"));
        SuiteFile.Save(suite, Path.Combine(root, "suites", "golden-master.parity"));
        w.OpenSuite(Path.Combine(root, "suites", "golden-master.parity"));
        Samples.Wait(w.RunAllAsync());
        Save(w, "main-window.png");
        w.tabsResults.SelectedItem = w.tabDifferences;
        Save(w, "differences.png");
        w.tabsResults.SelectedItem = w.tabClasses;
        Save(w, "classes.png");
        // What render_view gives an agent: the same view, values masked.
        w.ShowCheckResult("members");
        var library = new AVAParityCheck.Agents.ParityLibrary(w.AgentStage);
        File.WriteAllBytes(Path.Combine(dir, "agent-view.png"), library.Picture(w.History.Current, "members", w.Results["members"], showValues: false, scale: 1, root: root));
        WindowTests.Close(w);

        // Setup: Claude's Messages API on a local server (LM Studio), with the core tools.
        var setup = WindowTests.Open(root, 1500, 920);
        setup.AgentSettings.ChatProvider = "Anthropic";
        setup.AgentSettings.ChatAnthropicUrl = "http://localhost:1234";
        setup.AgentSettings.ChatAnthropicModel = "qwen/qwen3-8b";
        if (!setup.ChatHolder.IsVisible) setup.ToggleChat();
        setup.Chat!.SetupOpen = true;
        Save(setup, "ai-chat-setup.png");
        WindowTests.Close(setup);

        // The AI Chat setting up and explaining a check on a scripted local model.
        var chat = WindowTests.Open(root, 1500, 920);
        chat.AgentSettings.ChatProvider = "OpenAICompatible";
        chat.AgentSettings.ChatServerUrl = "http://localhost:1234/v1";
        chat.AgentSettings.ChatServerModel = "qwen3-8b";
        if (!chat.ChatHolder.IsVisible) chat.ToggleChat();
        var server = new FakeModelServer("http://localhost:1234/v1")
            .Reply(Say("I'll compare the two members extracts by member_id."), Call("c1", "add_check", new { name = "members", old = new { path = "members_old.csv" }, @new = new { path = "members_new.csv" }, keys = new[] { "member_id" } }))
            .Reply(Call("c2", "suggest_setup", new { }))
            .Reply(Say("gender was renamed sex in the new system; pairing them."), Call("c3", "set_mapping", new { mapping = new Dictionary<string, string> { ["gender"] = "sex" } }))
            .Reply(Call("c4", "run_check", new { }))
            .Reply(Call("c5", "list_difference_classes", new { }))
            .Reply(Say("FAIL: 297 of 297 paired members differ, 3 are only in Old and 2 only in New. Most of it is expected: gender codes became labels (M → Male, 297 rows) and enrolled_on is now MM/dd/yyyy (297). The real defects: 60 cities are cut to 12 characters (the column got narrower), 30 premiums are rounded to 1 decimal place, and 8 NULL phones became empty. Shall I accept the code mapping and the date format so the check shows only the defects?"));
        var panel = chat.Chat!;
        panel.ServerFactory = (_, key) => server.Client(key);
        panel.Input.Text = "Compare members_old.csv with members_new.csv and tell me what differs.";
        panel.Send();
        Samples.Wait(panel.Running);
        Save(chat, "ai-chat.png");
        WindowTests.Close(chat);

    });
}
