using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AVAParityCheck.Engine;

namespace AVAParityCheck.Agents.Mcp;

/// <summary>What the server needs from the program that it can't do itself: drawing the results view, which needs Avalonia.</summary>
public interface IParityLibrary
{
    /// <summary>
    /// The results view of <paramref name="check"/> (its setup, verdict, classes and differing rows, as the window shows
    /// them) drawn as a PNG at <paramref name="scale"/>; values masked unless <paramref name="showValues"/>; paths shown
    /// relative to <paramref name="root"/>.
    /// </summary>
    byte[] Picture(Suite suite, string? check, CheckResult? result, bool showValues, double scale, string? root = null);
}

/// <summary>
/// The suite an agent works on and what goes with it: its undo history, its file and its checks' last results.
/// Used on the host's thread only (<see cref="IParityHost.RunAsync{T}"/>).
/// </summary>
public interface IParitySession
{
    /// <summary>The suite as it is now (a copy: change it, then <see cref="Apply"/> it).</summary>
    Suite Document { get; }

    /// <summary>The suite's undo history, the person's own (Ctrl+Z undoes an agent's steps too).</summary>
    SuiteHistory History { get; }

    /// <summary>The .parity file the suite was opened from or saved to, or null.</summary>
    string? FilePath { get; }

    /// <summary>Whether the person lets agents see the values compared (AI › Let AI Agents See Values).</summary>
    bool AgentsSeeValues { get; }

    /// <summary>Each check's last result, by the check's name.</summary>
    IDictionary<string, CheckResult> Results { get; }

    /// <summary>Makes <paramref name="suite"/> the suite, as one undo step named <paramref name="label"/>.</summary>
    void Apply(Suite suite, string label);

    /// <summary>Shows the history's current suite (after undo, redo or a batch folded into one step).</summary>
    void Refresh();

    /// <summary>Adopts another suite (new, open): a fresh history, no results, and not changed.</summary>
    void Replace(Suite suite, string? path);

    /// <summary>The suite was written to <paramref name="path"/>, which becomes its file.</summary>
    void Saved(string path);

    /// <summary>A check ran: show its result to the person (the window's results view); headless, nothing.</summary>
    void ShowResult(string check);
}

/// <summary>
/// Where the MCP tools' work runs. The handlers (<see cref="ParityTools"/>) only touch the suite through
/// <see cref="RunAsync{T}"/>, so the same handlers serve the headless server and the open window.
/// </summary>
public interface IParityHost
{
    /// <summary>The folder relative paths start from; open, save, export and reading files stay inside it.</summary>
    string Root { get; }

    IParityLibrary Library { get; }

    /// <summary>The database connections the person has set up, by name.</summary>
    ConnectionStore Connections { get; }

    /// <summary>Working in the open window, with the person watching (so removing a check asks them first).</summary>
    bool Live { get; }

    /// <summary>
    /// Runs <paramref name="work"/> on the thread that owns the suite, one call at a time, and returns what it returns
    /// (or throws what it throws). <paramref name="action"/> names it for the status bar. Database work doesn't belong
    /// in it: it would hold up the window.
    /// </summary>
    Task<T> RunAsync<T>(string action, Func<IParitySession, Task<T>> work, CancellationToken cancel = default);
}

public static class ParityHostExtensions
{
    public static Task<T> RunAsync<T>(this IParityHost host, string action, Func<IParitySession, T> work, CancellationToken cancel = default) =>
        host.RunAsync(action, s => Task.FromResult(work(s)), cancel);
}

/// <summary>Runs work on a UI thread (the program's Avalonia dispatcher, or a test's).</summary>
public interface IUiThread
{
    Task<T> InvokeAsync<T>(Func<Task<T>> work);
}

/// <summary>The program as the host sees it: the suite, whether it can take a call now, and the status bar.</summary>
public interface IParityDesk
{
    IParitySession Session { get; }

    /// <summary>Why the program can't take a call just now ("a dialog box is open"), or null. The call waits.</summary>
    string? Busy { get; }

    /// <summary>Tells the person what an agent just did.</summary>
    void Report(string text);
}

/// <summary>
/// The host: calls run against the desk's suite on its UI thread, one at a time, so the window redraws and Ctrl+Z undoes
/// them like the person's own edits. While the person is busy a call waits up to <see cref="BusyWait"/>.
/// </summary>
public sealed class ParityHost(IUiThread ui, IParityDesk desk, IParityLibrary library, string root, ConnectionStore connections) : IParityHost
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public string Root { get; } = Path.GetFullPath(root);

    public IParityLibrary Library { get; } = library;

    public ConnectionStore Connections { get; } = connections;

    public bool Live { get; init; }

    public TimeSpan BusyWait { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan BusyPoll { get; init; } = TimeSpan.FromMilliseconds(200);

    public async Task<T> RunAsync<T>(string action, Func<IParitySession, Task<T>> work, CancellationToken cancel = default)
    {
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                var (ran, result, busy) = await ui.InvokeAsync(async () =>
                {
                    if (desk.Busy is { } why) return (false, default(T), why);
                    try
                    {
                        var r = await work(desk.Session);
                        desk.Report($"AI agent: {action}.");
                        return (true, r, (string?)null);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        desk.Report($"AI agent: {action} failed: {e.Message}");
                        throw;
                    }
                }).ConfigureAwait(false);
                if (ran) return result!;
                if (clock.Elapsed >= BusyWait)
                    throw new ParityBusyException($"AVA Parity Check is busy: {busy}. The call waited {BusyWait.TotalSeconds:0} seconds; ask the person to finish, then try again.");
                await Task.Delay(BusyPoll, cancel).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}

public sealed class ParityBusyException(string message) : Exception(message);

/// <summary>A suite with no window round it, as <c>AVAParityCheck --mcp</c> serves it.</summary>
public sealed class HeadlessSession(bool agentsSeeValues = false) : IParitySession
{
    public SuiteHistory History { get; } = new(new Suite());

    public Suite Document => History.Current;

    public string? FilePath { get; private set; }

    public bool AgentsSeeValues { get; set; } = agentsSeeValues;

    public IDictionary<string, CheckResult> Results { get; } = new Dictionary<string, CheckResult>(StringComparer.OrdinalIgnoreCase);

    public void Apply(Suite suite, string label) => History.Commit(suite, label);

    public void Refresh() { }

    public void Replace(Suite suite, string? path)
    {
        History.Reset(suite);
        Results.Clear();
        FilePath = path;
    }

    public void Saved(string path)
    {
        FilePath = path;
        History.MarkSaved();
    }

    public void ShowResult(string check) { }
}

public sealed class HeadlessDesk(TextWriter? log = null, bool agentsSeeValues = false) : IParityDesk
{
    public IParitySession Session { get; } = new HeadlessSession(agentsSeeValues);

    public string? Busy => null;

    public void Report(string text) => log?.WriteLine(text);
}
