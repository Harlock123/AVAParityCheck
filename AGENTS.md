# AGENTS.md

Notes for anyone, human or AI agent, changing this code. `README.md` covers the features, the difference classes
and the command line; this file covers how the code is put together and the rules that keep it working.

## What this is

A golden-master comparison tool in C# on .NET 10 and Avalonia 11.3: it compares an old system's output with its
rebuild's (CSV, .xlsx, text files, folders, SQL or AVA Query Builder `.qry` queries on SQL Server, PostgreSQL or
SQLite), pairs rows by key, fuzzily or by position, compares values under per-column rules, and classes every
difference by its pattern. Checks are kept as a suite (`.parity`) and run in the window, by `--run` in CI, or by AI
agents through its AI Chat (F12) and MCP server (`--mcp`). It runs on Windows, macOS and Linux.

## Commands

```bash
dotnet build AVAParityCheck.sln
dotnet test AVAParityCheck.sln > /tmp/test.txt 2>&1; grep -E "FAIL|Passed!|Failed!" /tmp/test.txt   # don't pipe dotnet test into head
dotnet run --project AVAParityCheck                                    # the window
dotnet run --project AVAParityCheck -- --run samples/some.parity       # a suite for CI: exit 0 pass, 1 fail, 2 bad input
dotnet run --project AVAParityCheck -- --mcp      # the MCP server on stdio, no window (--attach: the open window;
                                                  # --http [ADDRESS:]PORT: over the network, port 8772, with a token; --values)
APC_SHOTS=$PWD/Screenshots dotnet test --filter Screenshots                                        # the README's pictures
APC_LIVE_SERVER=http://localhost:11434 APC_LIVE_MODEL=qwen3:1.7b dotnet test --filter LiveModelTests   # a real model, both APIs
dotnet run --project AVAParityCheck -- install-desktop  # Linux: add it to the app launcher (no window)
python3 samples/make_samples.py                    # rebuild the samples (deterministic; the tests count their differences)
```

## Layout

- `AVAParityCheck/AVAParityCheck.csproj`: the app (`net10.0`, nullable on, compiled bindings).
- `AVAParityCheck/Engine/`: everything that compares, with no Avalonia in it.
  - `Spec.cs`: `Suite` → `CheckSpec` (two `SideSpec`s, keys, mapping, ignored, `ColumnRule`s, `FuzzySpec`, accepted
    kinds) and `SuiteFile` (`.parity` JSON; paths absolute in memory, relative to the file on disk).
  - `Sources.cs`: reads a side into a `TextTable` (every value text): `Csv`, `Xlsx`, and SQL through `Db.RunReadOnly`.
  - `Comparer.cs`: `ParityEngine.Run`/`Compare`: columns paired, rows matched, values compared, then `Tally` (counts,
    rows kept, classes). `Folders` (file by file) and `Lines` (an LCS line diff) feed the same `Tally`.
  - `Classifier.cs`: `DiffKinds` (names, meanings, advice) and `Classifier`: each cell alone (`Classify`), then each
    column (`ColumnWide`: constant offsets, value mappings, truncations that aren't at the column's width).
  - `Values.cs`: numbers, dates, nulls, and `Equal` under a rule. `Fuzzy.cs`: `Vectorizer` (trigram vectors,
    adapted from VectorMatchEngine's keyed encoding) and `FuzzyMatcher` (one-to-one, best first).
    `FieldCleaner.cs`, `FieldKind.cs`, `SparseVector.cs` are VectorMatchEngine's, namespace apart.
  - `Results.cs`, `Reports.cs` (`Mask`, text/xlsx/html), `Setup.cs` (suggestions), `SetupText.cs` (the editor's
    text forms), `SuiteHistory.cs` (undo), `CommandLine.cs` (`--run`).
- `AVAParityCheck/Data/`: AVA Query Builder's `Database.cs` (`Db`, `DbEngine`), `Dialect.cs`, `QueryBuilder.cs`,
  `QueryFile.cs` and the `*Result.cs` entity classes, copied so `.qry` files run here; `QueryFiles.cs` reads one and
  makes its SQL; `Derivations.cs` is the static half of its `DerivedFieldViewModel`.
- `AVAParityCheck/Views/`: `ResultsView` (the Summary tab, and the picture agents get) and `DiffGrid` (rows side by
  side, drawn directly; LAWgrid 1.0.2 has no per-cell colours).
- `AVAParityCheck/MainWindow.axaml(.cs)`: the window. The editor's Apply and the list's buttons change a copy of the
  suite and `Commit` it as one undo step; `ShowSuite` draws the history's current suite (never name a method `Show`:
  it hides `Window.Show`). Selecting a check `Amend`s the current step (no step of its own). `MainWindow.Agents.cs`
  is the AI menu, the chat's place, Connect an Agent and Database Connections.
- `AVAParityCheck/Agents/`: the AI side, a copy of AVA Query Builder's (by way of AVA Modeler and AVAUIDesigner).
  - `Mcp/ParityTools*.cs`: the 43 tools. `ParityServer.cs`: the instructions every agent is told, argument checks,
    recording. `Recipes.cs`: the 8 recipes, on `samples/`. `Hosting.cs`: `IParityHost`, `IParitySession`,
    `ParityHost` (calls on the UI thread, waiting while a dialog is open), `HeadlessSession`.
  - `LiveListener`, `LiveBridge`, `NetworkListener`, `McpCommandLine`, `Workspace`, `ConnectionStore`: the same files
    as the sibling apps', the names apart: fix them together. The pipe is `AVAPARITYCHECK_MCP_PIPE`, the token
    `AVAPARITYCHECK_MCP_TOKEN`, the port 8772, the settings folder `AVAParityCheck` under ApplicationData.
  - `Chat/`, `ChatPanel.cs`: the chat (both APIs, core tools, Undo this reply, Timeline, history, cost line), a copy of
    AVA Modeler's `AVAModeler.Chat` by way of AVA Query Builder: a fix there may be wanted here, and the other way.
  - `LiveAgents.cs` (`WindowSession`, the doors), `ParityLibrary.cs` (pictures, in the window's hidden `AgentStage`),
    `AgentMain.cs` (`--mcp`: Avalonia headless with Skia), `AgentSettings.cs` (`agents.json`).
- `samples/`: made-up extracts with known differences, a folder pair, `legacy.db`/`rebuilt.db` and a `.qry`, made by
  `make_samples.py`.
- `tests/AVAParityCheck.Tests/`: xUnit v3 with Avalonia.Headless (one app for the whole run). `EngineTests` and
  `CommandLineTests`; `Agents/` has `AgentTests` (every tool, recipes, both chat APIs), `WindowTests` (the editor,
  agents in the window, and the opt-in `Screenshots`), `LiveAgentTests` (pipe and network doors) and the opt-in
  `LiveModelTests`; `FakeModelServer` and `FakeMessagesServer` script the models.

## Rules that keep it working

- **The same data gives the same classes.** Classification is a fixed order of checks (`Classifier.Classify`) and
  a column-wide pass; classes sort unaccepted first, then by count, column, kind and pattern, and are numbered C1….
  Don't add randomness, hash-order iteration or culture-dependent parsing (everything is `InvariantCulture`).
  A new kind needs a constant in `DiffKinds` (and in `All`), a `Meaning`, an `Advice`, a row in the README's table,
  an `InlineData` in `EngineTests`, and the kind lists in `ParityServer.Instructions`, `set_accepted`'s description
  and the window's help line.
- **The samples are counted.** `EngineTests.The_samples_give_the_differences_they_were_seeded_with`, the agent and
  window tests count exact differences. Change `make_samples.py` and the counts together; never put real data there.
- **Every change to a suite goes through the history.** The window commits a copy (`Commit`), agents through
  `ParityTools.Edit` (the work changes a copy; only a call that succeeds becomes one undo step). A batch is several
  steps folded into one with `SuiteHistory.Squash`. Results aren't in the history: they're keyed by check name and
  stale when the check's `SuiteFile.Fingerprint` changes.
- **Agent tools.** A new tool needs a `[Description]` on it and on every parameter (snake_case names), a place in
  `AgentTests.ToolNames`, and a test. Setup tools change only the suite; reading files and databases happens off
  the UI thread (`Task.Run`), never inside `host.RunAsync`. Paths stay inside the working folder (`Workspace`). Every
  recipe is run call by call by `AgentTests.Every_recipe_runs_call_by_call`.
- **Agents never see values unless the person allows it.** Anything that carries a value or key to an agent goes
  through `Mask.Show(value, session.AgentsSeeValues)`: examples, keys, mapping pairs, the `render_view` picture.
  `read_file` refuses data files, any file a check compares, and reports written while values were hidden. The
  command line masks too unless `--values`. Reports for the person (`export_report`, `--report`) hold real values.
- **Databases are only read.** Sides run through `Db.RunReadOnly` (a transaction always rolled back; read-only on
  PostgreSQL and SQLite). Names that go into SQL as written (`add_count_check`'s tables) pass `Guard.Name`; values
  are quoted with `QueryBuilder.Literal`. A `.parity` file should name a saved connection, not hold a password.
- **A check never throws to its caller.** `ParityEngine.Run` turns a missing file, a bad key or a database error into
  `CheckResult.Error` (verdict ERROR), so Run All and CI report every check.
- **No real model, keys, server or user settings in tests.** `SettingsIsolation` points `AgentSettings.FolderOverride`
  at a temporary folder before any test; chat tests answer from the fake servers; test windows get key stores and
  pipes of their own (`WindowTests.Open`). Close windows after `History.MarkSaved()`, or the unsaved-changes
  question waits.
- **The icon** is drawn in `AVAParityCheck/Assets/Icon/AppIcon.svg` (and `AppIcon-small.svg` for 16 to 24 px); run
  `Assets/Icon/make-icons.sh` after changing either and commit the `.ico`, `.png` and `.icns` it writes. Every window
  gets the icon from a style in `App.axaml`, so new windows and dialogs need nothing. On macOS the build puts everything
  published in `AVAParityCheck.app/Contents/MacOS` with `packaging/macos/Info.plist` (no codesign step: the SDK signs
  the apphost ad hoc, even on Linux; keep its `CFBundleShortVersionString` with the csproj's `<Version>`); on Linux,
  `AVAParityCheck install-desktop` (`DesktopEntry.cs`, run by `Program` before `--run`, `--mcp` or any window) writes a
  desktop entry whose `StartupWMClass` is the window's X11 class, `AVAParityCheck`.
- **The custom controls come from NuGet.** LAWgrid is pinned in the `.csproj`; check it before moving Avalonia past
  11.3.x.

## Making a change

- Run `dotnet test` (write the output to a file and grep it; `dotnet test | head` stalls).
- For a change to the engine, run the samples through `--run` and read the classes: do they still name the pattern?
- Take the screenshots again (`APC_SHOTS=$PWD/Screenshots dotnet test --filter Screenshots`) and look at them if the
  window or the results view changed.
- Update `README.md` (features, kinds, tools and recipes counts, project structure) to match.
