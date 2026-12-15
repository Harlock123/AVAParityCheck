# AVA Parity Check

Compare the outputs of an old system and its rebuild, and explain every difference. Built with .NET 10 and
[Avalonia UI](https://avaloniaui.net/).

The white paper *A Case for Re-implementation* argues that a legacy system can be rebuilt safely with AI because
the rebuild is proved against **golden masters**: real inputs run through the old system and the new one, and an
automated comparison that must pass before cutover. AVA Parity Check is that comparison as a working program. Give
it the Old side and the New side (CSV extracts, Excel sheets, folders of output files, or queries on SQL Server,
PostgreSQL or SQLite), say how rows pair up, and it tells you what is equal, what differs, what is on one side only,
and *why*: every difference is put in a class by its pattern (rounded to 1 place, dates a day late, M became
Male, text cut to 30 characters, debits and credits flipped). Keep the checks as a suite and run it in CI.

It also has an **AI Chat** (F12) and an **MCP server**: ask "compare these two extracts and tell me what differs"
and watch Claude, or a model running on your own computer, set the check up, run it and explain the differences.
Agents see counts, columns and difference classes; example values reach them masked ("J*** S****"), unless you
allow otherwise. See [AI: the chat and agents](#ai-the-chat-and-agents).

![A golden-master suite of three checks, run: the claims check fails with 228 differing rows, and its differences are classed: 192 diagnoses cut to 30 characters, 38 amounts with the sign flipped, 17 billed amounts 10.00 higher, 7 service dates a day late](Screenshots/main-window.png)

## Download

Builds for Windows, macOS and Linux (Intel/AMD and ARM) are on the
[latest release](https://github.com/Harlock123/AVAParityCheck/releases/tag/latest). Unzip or untar, then:

- **Windows:** run `AVAParityCheck.exe`.
- **macOS:** open `AVAParityCheck.app` (drag it to Applications if you like). The builds aren't signed with a developer
  certificate, so the first time, right-click it and choose Open (or `xattr -dr com.apple.quarantine AVAParityCheck.app`).
  For `--run` and `--mcp`, the program is `AVAParityCheck.app/Contents/MacOS/AVAParityCheck`.
- **Linux:** run `./AVAParityCheck`. To put it in the app launcher (Omarchy's included) with its icon, run
  `./AVAParityCheck install-desktop` once; again if you move the program, and `./AVAParityCheck uninstall-desktop` takes
  it out. It writes `~/.local/share/applications/avaparitycheck.desktop` and the icon, and needs no root.

Nothing else needs installing.

## Features

### Two sides, Old and New

Each side of a check is one of:

| Kind | What it reads |
|---|---|
| **csv** | A CSV (or TSV) file. The first row is the header; quoted fields with commas, quotes and line breaks are read as RFC 4180 has them. Comma, semicolon or tab, worked out from the header. |
| **xlsx** | A sheet of an Excel workbook (the first, or one named). Dates come out as `yyyy-MM-dd`, numbers as written. |
| **text** | Any other text file, compared line by line (an inserted line doesn't shift the rest). |
| **folder** | A folder of files, compared file by file: paired by name (through sub-folders), CSV and .xlsx files as tables, other text line by line, binary files as equal or not. Files on one side only are listed. |
| **sql** | A SELECT on SQL Server, PostgreSQL or SQLite: a saved connection by name, or a SQLite file. |
| **qry** | A query saved by [AVA Query Builder](https://github.com/Harlock123/AVAQueryBuilder) (`.qry`), turned back into SQL for its engine and run against its own database (or another connection). |

Queries always run **read-only**, inside a transaction that is rolled back (and a read-only one on PostgreSQL and
SQLite), so a check can never change the database it reads. The database code is AVA Query Builder's.

### Matching rows

- **By key**: one or more key columns (a composite key such as `claim_id, line_no`). Keys compare under their
  column's rule, so ` m1001 ` meets `M1001` when the key is trimmed and case-insensitive. Repeated keys are paired in
  order, with a warning.
- **Fuzzy**, when the systems share no key (the new one made new ids): each row's chosen columns become a
  character-trigram vector (adapted from [VectorMatchEngine](https://github.com/Harlock123/VectorMatchEngine)), and
  pairs at or above a threshold are matched one to one, best first. Columns can be cleaned up first by what they
  hold: a person's name (titles dropped, "Last, First" turned round, Bob is Robert), a company, an address, a date,
  a phone number, a postal code or a code. The Differences tab shows each pair's similarity.
- **By position**, with neither.

### Columns and rules

- **Renamed columns**: `gender → sex`. **Ignored columns**: audit timestamps, surrogate ids that differ by design.
  A column on one side only fails the check until it's mapped or ignored.
- **Rules per column** (or `*` for every column): a numeric tolerance, absolute (`± 0.005`) or relative (`± 0.1%`);
  trim (leading, trailing and repeated spaces); ignore case; dates compared as dates whatever their format; NULL
  equal to empty.
- **Accepted differences**: kinds that are expected (`value_mapping`, `date_format`…) still show, marked accepted,
  but don't fail the check.

### Difference classes

Every differing value is put in a class by a deterministic pattern: the same data always gives the same classes.

| Kind | Pattern |
|---|---|
| `rounding` | The same number to fewer decimal places, rounded or cut ("New rounded to 1 decimal place"). |
| `whitespace` | Only spaces differ: padded, trimmed, or spaces inside. |
| `case` | Only upper and lower case differ. |
| `date_format` | The same date or time in another format (`yyyy-MM-dd → MM/dd/yyyy`). |
| `number_format` | The same number written another way (`1,234.50` and `1234.5`, `120.00` and `120`). |
| `punctuation` | The same letters and digits, other punctuation (`(555) 010-1234` and `555-010-1234`). |
| `null_vs_empty` | NULL on one side, empty on the other. |
| `sign_flip` | The same number with the opposite sign. |
| `constant_offset` | The same difference at least twice in a column: `+10`, or `+1 day` for dates. |
| `value_mapping` | An Old value that always becomes the same New value (M → Male), and is never kept as it was. |
| `truncation` | Text cut short at the column's widest value (a column that got narrower); a shorter cut is an abbreviation, so other. |
| `other` | No pattern the checker recognises. |

Each class has an id (C1 is the biggest not yet accepted), a count and examples, and the Summary shows the
differences per column. Explaining a class (in the AI Chat, or `explain_class`) gives its likely cause in a rebuild
and the setting that would accept it if it's expected.

### Results

- **Summary**: PASS or FAIL, the counts (Old and New rows, equal, differing, only in Old, only in New, accepted),
  differences per column, and the difference classes with an example each.
- **Differences**: the differing rows side by side, Old above New, the changed cells shaded (amber when the kind is
  accepted).
- **Difference Classes**, **Only in Old**, **Only in New** and **Files** (folder checks), in
  [LAWgrid](https://www.nuget.org/packages/LAWgrid) grids.
- **Export Report**: an Excel workbook (a summary sheet and a sheet per check, the changed cells shaded) or a web
  page.

![The Differences tab: each differing pair of rows, Old above New, with the changed cells shaded](Screenshots/differences.png)

### Suites and CI

A suite is the set of checks that must all pass before cutover, saved as a `.parity` file (JSON, its paths relative
to itself, so it moves with its data). **Run All** (F6) runs every check. On the command line:

```bash
AVAParityCheck --run suites/golden-master.parity            # prints each check; exit 0 when all pass, 1 when any fails
AVAParityCheck --run suites/golden-master.parity --check claims --report out/parity.html --report out/parity.xlsx
```

The printout masks example values (`--values` shows them): a CI log is no place for patients' names. Exit code 2
means the command line or the suite file is wrong.

Every edit to a suite's setup is one undo step (Ctrl+Z, Ctrl+Y), whether you made it or an agent did.

## AI: the chat and agents

![The AI Chat on a local model: asked to compare two members extracts, it adds the check, asks for suggestions, pairs the renamed gender column, runs it and explains the classes: the expected code mapping and date format, and the real defects](Screenshots/ai-chat.png)

**The AI Chat** (F12, or AI › AI Chat) docks on the right. Ask it to compare two files, set up a suite from two
output folders, or explain why a check fails; the model reads the sides' columns, sets the check up with the same
settings you use, runs it and explains the differences. Each step shows in the panel as it happens and each setup
change is one undo step (Ctrl+Z takes it back), and **Undo this reply** takes back a whole answer. The **Timeline**
lists each reply that changed the suite. **History** keeps past chats if you tick Keep chat history.

Setup… chooses the model, through either of two APIs:

- **Anthropic API**: Claude (Opus, Sonnet or Haiku), with your Anthropic API key (Key…, or the
  `ANTHROPIC_API_KEY` environment variable). Or give **Server** the address of a model server on this computer or
  your network that speaks the same API, such as **LM Studio** (`http://localhost:1234`) or **Ollama**
  (`http://localhost:11434`), and the model's name there (Refresh lists them). A local server needs no key.
- **OpenAI-compatible**: LM Studio (`http://localhost:1234/v1`), Ollama (`http://localhost:11434/v1`), vLLM,
  llama.cpp, a server elsewhere on your network, OpenAI or another cloud service, or a company gateway.

![Setup with the Anthropic API pointed at LM Studio on this computer](Screenshots/ai-chat-setup.png)

For a small local model, tick **Core tools only** (17 tools in place of 43; small models choose better among
fewer), and leave **Model sees pictures** off unless it's a vision model. A model running on your own computer
sends nothing anywhere and costs nothing; Claude's use is counted as it goes, with an estimated cost per chat,
daily and monthly totals, and an optional budget (Setup…).

**Protected data.** Extracts are often patients', members' or staff records, so AI agents don't see the values
unless you turn on **AI › Let AI Agents See Values**. Until then an agent gets counts, column names, difference
classes and their patterns, and every example value and key **masked**: each word keeps its first letter, the rest
become stars, digits become `#` (`John Smith` → `J*** S****`, `1980-03-04` → `####-##-##`), so the shape that
explains most differences survives. `read_file` won't open data files (extracts, any file a check compares, a
report written while values were hidden). The picture an agent gets (`render_view`) is masked the same way:

![What render_view gives an agent: the members check's results, every value masked](Screenshots/agent-view.png)

Saved connections (AI › Database Connections) are shown to agents by name, engine and server, never with their
passwords, and a `.parity` file keeps a connection's name, not its connection string.

**Agents outside the program.** Claude Code, Claude Desktop or any MCP client can work in the open window: turn on
AI › Allow AI Agents (MCP), then add the server, for Claude Code:

```bash
claude mcp add avaparitycheck -- /path/to/AVAParityCheck --mcp --attach
```

Without `--attach`, `AVAParityCheck --mcp` is a server with a suite of its own and no window (add `--values` to let
its agents see values). AI › Connect an Agent also opens a network door (MCP over HTTP, port 8772, with an access
token: `AVAPARITYCHECK_MCP_TOKEN` or `--token` for the headless `--http`) for agents on other computers.
`AVAParityCheck --mcp --help` lists the options.

**The tools** (43): the suite (`get_suite`, `new_suite`, `open_suite`, `save_suite`); checks (`add_check`,
`add_folder_checks` for one check per file of a folder pair, `add_count_check` for a migration's row counts by
table, `remove_check`, `select_check`, `get_check`, `set_check`, `set_side`); setup (`list_columns`,
`suggest_setup`, `set_keys`, `set_mapping`, `set_ignored`, `set_rule`, `set_fuzzy`, `set_accepted`); running and
results (`run_check`, `run_all`, `get_summary`, `list_difference_classes`, `show_examples`, `explain_class`,
`list_unmatched`, `export_report`, `render_view`); connections and files in the working folder (AI › Working
Folder); undo and redo; and for longer work `batch` (several changes as one undo step, or a dry run), checkpoints
with `diff` and `render_checkpoint`, and steps files (`save_steps`, `run_steps`) that rerun a setup with new values,
such as next month's extracts.

**Recipes** (MCP prompts, 8): two extracts compared by key; two with no shared key, matched fuzzily; the top
differences explained; a golden-master suite from a folder pair; a migration's row counts by table; triaging a
failing suite; a database query against its rebuild; and a comparison kept as steps and run again on new files.

**Try it** on `samples/`: made-up members, claims and providers extracts (every name, number and address is
invented) seeded with known differences of every class, a pair of output folders, a SQLite database and its
"migration" (`legacy.db`, `rebuilt.db`), and an AVA Query Builder query on it. `samples/make_samples.py` makes them
again.

## Screenshots

### The Difference Classes tab
![The claims check's difference classes in a grid: id, column, kind, pattern, count and examples](Screenshots/classes.png)

## Technology Stack

- **.NET 10** — Target framework
- **Avalonia UI 11.3** — Cross-platform UI framework
- **Microsoft.Data.SqlClient**, **Npgsql** and **Microsoft.Data.Sqlite** — SQL Server, PostgreSQL and SQLite connectivity
- **[ClosedXML](https://www.nuget.org/packages/ClosedXML)** — Reading .xlsx sides and writing the Excel report
- **[LAWgrid](https://www.nuget.org/packages/LAWgrid)** — Data grid control by Lonnie Watson
- **[ModelContextProtocol](https://www.nuget.org/packages/ModelContextProtocol.Core)** — the official C# MCP SDK, for the MCP server and its network door
- **[Anthropic](https://www.nuget.org/packages/Anthropic)** — the official C# SDK, for the AI Chat's Anthropic API (Claude, or a local server that speaks it)

## Building

```bash
dotnet build
```

## Running

```bash
dotnet run --project AVAParityCheck
dotnet run --project AVAParityCheck -- --run path/to/suite.parity
dotnet run --project AVAParityCheck -- install-desktop          # Linux: add it to the app launcher
```

**The icon** (AVAParityCheck's own): the old system's output, in amber, beside the rebuild's, in cyan, the rows that
agree joined by green equals signs and the one that differs picked out in coral, on the same dark tile and colours as
AVADataMapper's and AVALegacyLens's. It is drawn in `AVAParityCheck/Assets/Icon/AppIcon.svg` (and `AppIcon-small.svg`,
on a pixel grid for 16 to 24 px); `make-icons.sh` beside them renders `AppIcon.ico` (the Windows .exe's
`ApplicationIcon`, and every window's icon by `App.axaml`'s style), `AppIcon.png` (the Linux desktop entry's) and
`AppIcon.icns` (the app bundle's). The build puts the macOS program in `AVAParityCheck.app` with the icon and
`packaging/macos/Info.plist`, on Linux like everything else: the SDK has already signed the program ad hoc, which is all
Apple silicon asks.

## Testing

```bash
dotnet test
```

The engine tests cover every difference class, the rules and tolerances, key, composite-key, fuzzy and positional
matching, folders and text files, the sources (CSV quoting, .xlsx sheets, SQL and `.qry` sides run read-only),
suites saved and moved, the reports, the setup suggestions, and the command line's exit codes and masking. The
samples are checked for exactly the differences they were seeded with.

The agent tests drive the MCP server through a real MCP client, on a copy of `samples/`: every tool, masking, every
recipe call by call, the open window (its editor, and Ctrl+Z undoing an agent's step), the pipe and network doors,
and the chat on scripted fakes of both model APIs. No real model, key or server is used. Two kinds of test are
opt-in:

```bash
APC_LIVE_SERVER=http://localhost:11434 APC_LIVE_MODEL=qwen3:1.7b dotnet test --filter LiveModelTests
APC_SHOTS=$PWD/Screenshots dotnet test --filter Screenshots
```

The first runs the chat on a real model through both APIs (Ollama speaks both; the model must call tools). The
second writes the README's pictures.

## Project Structure

```
AVAParityCheck/
├── MainWindow.axaml/.cs          — The window: checks, the setup editor, results, files, Run, undo/redo
├── MainWindow.Agents.cs          — The AI menu, the chat's place, Connect an Agent, Database Connections
├── Program.cs                    — The window, --run (CI), --mcp (agents) or install-desktop (Linux)
├── DesktopEntry.cs               — install-desktop / uninstall-desktop: the Linux launcher entry and icon
├── Assets/Icon/                  — The icon: SVG sources, make-icons.sh, and the .ico, .png and .icns it writes
├── Engine/
│   ├── Spec.cs                   — Suite, CheckSpec, SideSpec, ColumnRule, FuzzySpec; .parity files
│   ├── Sources.cs                — Reading sides: CSV, .xlsx, SQL and .qry (read-only)
│   ├── Comparer.cs               — ParityEngine: columns, matching, comparison; folders and text files
│   ├── Classifier.cs             — The difference kinds and the patterns that name them
│   ├── Values.cs                 — Numbers, dates, nulls, and equality under a rule
│   ├── Fuzzy.cs                  — Trigram vectors (from VectorMatchEngine) and one-to-one matching
│   ├── FieldCleaner.cs, FieldKind.cs, SparseVector.cs — copied from VectorMatchEngine
│   ├── Results.cs                — CheckResult, DiffClass, RowDiff
│   ├── Reports.cs                — Masking; the text, Excel and HTML reports
│   ├── Setup.cs                  — Suggested keys, renames and column kinds
│   ├── SetupText.cs              — The setup editor's text forms
│   ├── SuiteHistory.cs           — Undo and redo
│   └── CommandLine.cs            — AVAParityCheck --run
├── Data/                         — AVA Query Builder's database code (Db, Dialect, QueryBuilder, .qry files)
├── Views/                        — ResultsView (the summary, also the agents' picture) and DiffGrid
└── Agents/                       — The AI Chat (Chat/, ChatPanel.cs) and the MCP server (Mcp/)
tests/AVAParityCheck.Tests/       — Engine and command-line tests; agent, window and door tests (Agents/)
packaging/macos/Info.plist        — The macOS app bundle's description (the build fills in the run number)
samples/                          — Made-up extracts, folders and databases with known differences, and their generator
Screenshots/                      — The README's pictures
```

## License

MIT. See [LICENSE](LICENSE).
