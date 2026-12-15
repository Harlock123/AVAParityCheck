using Avalonia.Controls;

namespace AVAParityCheck.Tests;

/// <summary>The program's icon: on every window, in the program, and the Linux desktop entry (install-desktop).</summary>
public sealed class AppIconTests
{
    [Fact]
    public void Every_window_wears_the_icon() => HeadlessApp.Run(() =>
    {
        // The main window, and a plain Window as the dialogs (Connect an Agent, Database Connections, the chat's) are:
        // App.axaml's style gives each the icon.
        var root = Directory.CreateTempSubdirectory("avaparitycheck-icon-");
        var main = Agents.WindowTests.Open(root.FullName);
        var dialog = new Window();
        try
        {
            dialog.Show();
            Assert.NotNull(main.Icon);
            Assert.NotNull(dialog.Icon);
        }
        finally
        {
            dialog.Close();
            Agents.WindowTests.Close(main);
            root.Delete(recursive: true);
        }
    });

    [Fact]
    public void The_program_carries_the_picture_for_the_desktop_entry()
    {
        using var png = typeof(DesktopEntry).Assembly.GetManifestResourceStream("AppIcon.png");
        Assert.NotNull(png);
        var header = new byte[8];
        png.ReadExactly(header);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }, header);
    }

    [Fact]
    public void The_entry_runs_the_program_with_its_icon_and_matches_its_window()
    {
        var lines = DesktopEntry.Text("/opt/AVAParityCheck/AVAParityCheck", "/home/me/.local/share/icons/hicolor/512x512/apps/avaparitycheck.png").Split('\n');
        Assert.Equal("[Desktop Entry]", lines[0]);
        Assert.Contains("Name=AVAParityCheck", lines);
        Assert.Contains("Exec=\"/opt/AVAParityCheck/AVAParityCheck\"", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("MimeType=", StringComparison.Ordinal));
        Assert.Contains("TryExec=/opt/AVAParityCheck/AVAParityCheck", lines);
        Assert.Contains("Icon=/home/me/.local/share/icons/hicolor/512x512/apps/avaparitycheck.png", lines);
        Assert.Contains("Categories=Development;", lines);
        Assert.Contains("StartupWMClass=AVAParityCheck", lines);
    }

    [Theory]
    [InlineData("/opt/My Tools/AVAParityCheck", "\"/opt/My Tools/AVAParityCheck\"")]
    [InlineData("/opt/a\"b/AVAParityCheck", "\"/opt/a\\\\\"b/AVAParityCheck\"")]
    [InlineData("/opt/$HOME/AVAParityCheck", "\"/opt/\\\\$HOME/AVAParityCheck\"")]
    [InlineData("/opt/100%/AVAParityCheck", "\"/opt/100%%/AVAParityCheck\"")]
    public void Exec_quotes_the_path_as_the_spec_says(string path, string expected) =>
        Assert.Equal(expected, DesktopEntry.Quote(path));

    [Fact]
    public void Install_writes_the_entry_and_icon_and_uninstall_takes_them_away()
    {
        var home = Directory.CreateTempSubdirectory();
        try
        {
            var written = DesktopEntry.Install(home.FullName, "/opt/AVAParityCheck/AVAParityCheck", [1, 2, 3]);
            Assert.Equal([Path.Combine(home.FullName, "applications", "avaparitycheck.desktop"),
                          Path.Combine(home.FullName, "icons", "hicolor", "512x512", "apps", "avaparitycheck.png")], written);
            Assert.Contains("Icon=" + written[1], File.ReadAllText(written[0]));
            DesktopEntry.Install(home.FullName, "/elsewhere/AVAParityCheck", [4]);       // after moving: replaced
            Assert.Contains("TryExec=/elsewhere/AVAParityCheck", File.ReadAllText(written[0]));
            Assert.Equal(written, DesktopEntry.Uninstall(home.FullName));
            Assert.Empty(DesktopEntry.Uninstall(home.FullName));
        }
        finally { home.Delete(recursive: true); }
    }

    [Fact]
    public void The_commands_are_recognised_and_the_data_folder_is_XDGs()
    {
        Assert.True(DesktopEntry.IsCommand(["install-desktop"]));
        Assert.True(DesktopEntry.IsCommand(["UNINSTALL-DESKTOP"]));
        Assert.False(DesktopEntry.IsCommand(["--mcp"]));
        Assert.False(DesktopEntry.IsCommand(["--run", "samples/some.parity"]));
        Assert.False(DesktopEntry.IsCommand([]));
        Assert.Equal("/data", DesktopEntry.DataHome("/data", "/home/me"));
        Assert.Equal(Path.Combine("/home/me", ".local", "share"), DesktopEntry.DataHome(null, "/home/me"));
        Assert.Equal(Path.Combine("/home/me", ".local", "share"), DesktopEntry.DataHome("relative", "/home/me"));
    }
}
