using System.Runtime.InteropServices;

namespace AVAParityCheck.Engine;

/// <summary>
/// <c>AVAParityCheck --run suite.parity</c>: runs a golden-master suite with no window, prints each check's verdict,
/// counts and difference classes, and exits non-zero when any check fails, for CI. Values in the printout are masked
/// unless <c>--values</c> is given (a CI log is no place for patients' names); reports written with <c>--report</c>
/// hold the real values, for the person.
/// </summary>
public static class CommandLine
{
    public const string Usage = """
        AVAParityCheck --run SUITE.parity [--check NAME]... [--report FILE.html|FILE.xlsx]... [--values]

          --run FILE     Run every check in the suite (a .parity file) and print the results.
          --check NAME   Run only this check (may be given more than once).
          --report FILE  Also write the report: .html or .xlsx (may be given more than once).
          --values       Print example values as they are. Without it they are masked ("J*** S****", digits as #).

        Exit code: 0 when every check passes, 1 when any fails (or can't run), 2 when the command line or suite is wrong.
        Database sides named by a saved connection use the connections kept by the app (AI › Database Connections).

        AVAParityCheck install-desktop     Linux: add the app to the app launcher, with its icon (no window opens).
        AVAParityCheck uninstall-desktop   Linux: take it out again.
        """;

    public static bool Wanted(IReadOnlyList<string> args) => args.Contains("--run", StringComparer.OrdinalIgnoreCase);

    public static int Run(IReadOnlyList<string> args, TextWriter output, TextWriter errors, IConnectionResolver? connections)
    {
        string? suitePath = null;
        var only = new List<string>();
        var reports = new List<string>();
        var values = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--run" when i + 1 < args.Count: suitePath = args[++i]; break;
                case "--check" when i + 1 < args.Count: only.Add(args[++i]); break;
                case "--report" when i + 1 < args.Count: reports.Add(args[++i]); break;
                case "--values": values = true; break;
                case "--help" or "-h": output.WriteLine(Usage); return 0;
                default:
                    errors.WriteLine($"Unknown option {args[i]}.\n\n{Usage}");
                    return 2;
            }
        }
        if (suitePath is null) { errors.WriteLine(Usage); return 2; }
        Suite suite;
        try
        {
            suite = SuiteFile.Load(suitePath);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            errors.WriteLine($"Couldn't read {suitePath}: {e.Message}");
            return 2;
        }
        var checks = suite.Checks;
        if (only.Count > 0)
        {
            var missing = only.Where(n => suite.Find(n) is null).ToList();
            if (missing.Count > 0)
            {
                errors.WriteLine($"The suite has no check {string.Join(", ", missing)}. Its checks: {string.Join(", ", suite.Checks.Select(c => c.Name))}.");
                return 2;
            }
            checks = only.Select(n => suite.Find(n)!).ToList();
        }
        if (checks.Count == 0) { errors.WriteLine($"{suitePath} has no checks."); return 2; }
        var engine = new ParityEngine(connections);
        var results = checks.Select(c => engine.Run(c)).ToList();
        output.Write(Report.Text(results, values));
        foreach (var r in reports)
        {
            try
            {
                Report.Write(r, results, Path.GetFileNameWithoutExtension(suitePath));
                output.WriteLine($"Report: {Path.GetFullPath(r)}");
            }
            catch (Exception e) when (e is IOException or NotSupportedException or UnauthorizedAccessException)
            {
                errors.WriteLine($"Couldn't write {r}: {e.Message}");
                return 2;
            }
        }
        return results.All(r => r.Pass) ? 0 : 1;
    }

    /// <summary>On Windows the program is a GUI program: borrow the console it was started from, so --run can print.</summary>
    public static void AttachConsole()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (AttachConsoleNative(-1))
            {
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
                Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("kernel32.dll", EntryPoint = "AttachConsole")]
    private static extern bool AttachConsoleNative(int processId);
}
