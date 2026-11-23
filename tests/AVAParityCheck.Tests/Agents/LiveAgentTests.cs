using System.IO.Pipelines;
using AVAParityCheck.Agents;
using AVAParityCheck.Agents.Mcp;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AVAParityCheck.Tests.Agents;

/// <summary>The window's doors for outside agents: the pipe for <c>AVAParityCheck --mcp --attach</c>, and the network door (port 8772 by default).</summary>
public sealed class LiveAgentTests
{
    private static MainWindow Open()
    {
        var window = new MainWindow { AgentPipe = "avaparitycheck-test-" + Guid.NewGuid().ToString("N") };
        window.Show();
        return window;
    }

    private static void Close(MainWindow window)
    {
        window.History.MarkSaved();
        window.Close();
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void An_outside_agent_attaches_through_the_pipe_and_works_in_the_window() => HeadlessApp.Run(() =>
    {
        var w = Open();
        var root = Samples.Copy("apc-root-");
        Assert.StartsWith("AI agents may connect", w.SetAllowAgents(true));
        Assert.True(LiveListener.Answers(w.AgentPipe));
        var bridge = new LiveBridge(w.AgentPipe, root);
        Pipe up = new(), down = new();
        var server = McpServer.Create(new StreamServerTransport(up.Reader.AsStream(), down.Writer.AsStream(), "attach"), bridge.Options());
        using var stop = new CancellationTokenSource();
        var serving = Task.Run(() => server.RunAsync(stop.Token));
        var client = Samples.Wait(McpClient.CreateAsync(new StreamClientTransport(up.Writer.AsStream(), down.Reader.AsStream())));
        try
        {
            Assert.Contains("live app", client.ServerInstructions);
            var result = Samples.Wait(client.CallToolAsync("add_check", new Dictionary<string, object?>
            {
                ["name"] = "members", ["old"] = new { path = "members_old.csv" }, ["new"] = new { path = "members_new.csv" }, ["keys"] = new[] { "member_id" },
            }).AsTask());
            Assert.False(result.IsError == true, string.Join(" ", result.Content.OfType<TextContentBlock>().Select(t => t.Text)));
            Assert.Equal("members", w.History.Current.Checks.Single().Name);
            Assert.Equal("members", w.txtName.Text);
            var prompts = Samples.Wait(client.ListPromptsAsync().AsTask());
            Assert.Equal(8, prompts.Count);
        }
        finally
        {
            // Everything this test started ends with it: work left running would reach into the next test's app.
            Samples.Wait(client.DisposeAsync().AsTask().ContinueWith(_ => true));
            stop.Cancel();
            Samples.Wait(serving.ContinueWith(_ => true));
            Samples.Wait(bridge.DisposeAsync().AsTask().ContinueWith(_ => true));
            Assert.Equal("AI agents are shut out.", w.SetAllowAgents(false));
            Samples.Wait(w.Agents.StopAsync().ContinueWith(_ => true));
            Close(w);
        }
    });

    [Fact]
    public void The_network_door_opens_on_the_settings_and_wants_the_token() => HeadlessApp.Run(() =>
    {
        var w = Open();
        try
        {
            w.AgentSettings.AllowNetworkAgents = true;
            w.AgentSettings.NetworkAgentsAddress = "localhost";
            w.AgentSettings.NetworkAgentsPort = 0;
            w.AgentSettings.NetworkAgentsFolder = Directory.CreateTempSubdirectory("apc-net-").FullName;
            Assert.StartsWith("AI agents on other computers may connect", Samples.Wait(w.SyncNetworkAsync()));
            using var http = new HttpClient();
            var refused = Samples.Wait(http.PostAsync(w.Agents.NetworkUrls.First(), new StringContent("{}", System.Text.Encoding.UTF8, "application/json")));
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, refused.StatusCode);
            w.AgentSettings.Save();
            Assert.DoesNotContain(w.NetworkToken, File.ReadAllText(AgentSettings.Path));
        }
        finally
        {
            w.AgentSettings.AllowNetworkAgents = false;
            Samples.Wait(w.SyncNetworkAsync());
            Close(w);
        }
    });
}
