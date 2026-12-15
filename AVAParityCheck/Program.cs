using Avalonia;

namespace AVAParityCheck;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static int Main(string[] args)
    {
        // Linux: AVAParityCheck install-desktop puts it in the app launcher, with its icon (uninstall-desktop takes it
        // out); no window opens (DesktopEntry).
        if (DesktopEntry.IsCommand(args)) return DesktopEntry.Run(args[0].ToLowerInvariant(), Console.Out, Console.Error);
        // AVAParityCheck --run suite.parity: run a golden-master suite for CI, no window (Engine/CommandLine).
        if (Engine.CommandLine.Wanted(args))
        {
            Engine.CommandLine.AttachConsole();
            var connections = new Agents.Mcp.ConnectionStore(Path.Combine(Agents.AgentSettings.Folder, Agents.Mcp.ConnectionStore.FileName));
            return Engine.CommandLine.Run(args, Console.Out, Console.Error, connections);
        }
        // AVAParityCheck --mcp: the MCP server for AI agents, with no window (see Agents/AgentMain).
        return Agents.Mcp.McpCommandLine.Wanted(args) ? Agents.AgentMain.Run(args) : BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
