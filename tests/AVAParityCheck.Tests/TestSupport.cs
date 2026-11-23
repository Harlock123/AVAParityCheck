using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using AVAParityCheck.Agents;
using AVAParityCheck.Agents.Mcp;

[assembly: AvaloniaTestApplication(typeof(AVAParityCheck.Tests.HeadlessApp))]
// One app for the whole run: resetting between tests leaves a render queued after its fonts are gone.
[assembly: AvaloniaTestIsolation(AvaloniaTestIsolationLevel.PerAssembly)]

namespace AVAParityCheck.Tests;

/// <summary>The app, rendered by Skia off screen: windows can be driven and pictured without opening one.</summary>
public static class HeadlessApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    /// <summary>Runs <paramref name="action"/> on the headless UI thread.</summary>
    public static void Run(Action action) =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(HeadlessApp).Assembly)
            .Dispatch(action, CancellationToken.None).GetAwaiter().GetResult();
}

/// <summary>
/// Before any test runs: the AI side's settings, keys, token, connections and saved chats go to a temporary folder, so
/// no test reads or writes the person's own (and none ever finds a real API key).
/// </summary>
internal static class SettingsIsolation
{
    [ModuleInitializer]
    internal static void Isolate() =>
        AgentSettings.FolderOverride = Directory.CreateTempSubdirectory("avaparitycheck-agents-").FullName;
}

internal sealed class AvaloniaThread : IUiThread
{
    public Task<T> InvokeAsync<T>(Func<Task<T>> work) => Dispatcher.UIThread.InvokeAsync(work);
}

/// <summary>The samples folder in the repository, and copies of it to work in.</summary>
internal static class Samples
{
    public static string Folder
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
                if (System.IO.File.Exists(Path.Combine(dir.FullName, "samples", "members_old.csv"))) return Path.Combine(dir.FullName, "samples");
            throw new FileNotFoundException("samples/ wasn't found above the test folder.");
        }
    }

    public static string File(string name) => Path.Combine(Folder, name);

    /// <summary>A temporary copy of the samples (the generator script left out), to write in.</summary>
    public static string Copy(string prefix = "apc-")
    {
        var root = Directory.CreateTempSubdirectory(prefix).FullName;
        foreach (var f in Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories))
        {
            if (f.EndsWith(".py", StringComparison.Ordinal)) continue;
            var to = Path.Combine(root, Path.GetRelativePath(Folder, f));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            System.IO.File.Copy(f, to);
        }
        return root;
    }

    /// <summary>Waits for a task while letting the UI thread run.</summary>
    public static T Wait<T>(Task<T> task, int seconds = 30)
    {
        for (var i = 0; i < seconds * 500 && !task.IsCompleted; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(2);
        }
        Assert.True(task.IsCompleted, "It didn't finish in time.");
        Dispatcher.UIThread.RunJobs();
        return task.GetAwaiter().GetResult();
    }

    public static void Wait(Task task, int seconds = 30) => Wait(task.ContinueWith(t => { t.GetAwaiter().GetResult(); return true; }), seconds);
}
