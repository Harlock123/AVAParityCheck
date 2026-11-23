using System.Net.Http;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AVAParityCheck.Agents.Mcp;

/// <summary>
/// The MCP server: <see cref="ParityTools"/>' methods as MCP tools (the SDK's attribute model, read by reflection),
/// with instructions that tell an agent AVA Parity Check's conventions. The same server runs over stdio headless, over a
/// pipe for agents attached to the open window, and in-process for the program's own AI Chat.
/// </summary>
public static class ParityServer
{
    public const string Name = "AVAParityCheck";

    /// <summary>What every agent is told on connecting: the conventions the tools' descriptions build on.</summary>
    public const string Instructions = """
        AVA Parity Check proves a rebuilt system against the old one with golden masters: the same real inputs run through both, and the outputs compared row by row and value by value until they match, or every difference is explained. A check compares an Old side with a New side; a suite (.parity file) is the set of checks that must all pass before cutover, and runs in CI as AVAParityCheck --run suite.parity. You set checks up, run them and explain what differs, with the same settings a person uses, so they can read and change what you made.

        Conventions (they matter):
        - Each side is a .csv file, an .xlsx sheet, a text file (compared line by line), a folder of files (paired by name: CSVs as tables, other text line by line), a SQL query on SQL Server, PostgreSQL or SQLite (a saved connection by name, or a SQLite file), or an AVAQueryBuilder .qry. Paths are relative to the working folder (list_files).
        - Rows pair up by key columns (set_keys, Old's names; several make a composite key). With no shared key, set_fuzzy matches rows by character-trigram similarity, one to one above a threshold; with neither, rows pair by position.
        - Columns pair up by name; set_mapping pairs renamed ones (Old name → New name); set_ignored leaves columns out. A column on one side only fails the check until it's mapped or ignored.
        - Values are compared exactly unless a rule says otherwise (set_rule): a numeric tolerance (absolute or relative), trim, ignore case, dates compared as dates, NULL equal to empty. A rule on column "*" covers every column without its own.
        - Every difference is put in a class by a fixed pattern: rounding (N places), whitespace, case, date_format, number_format, punctuation, null_vs_empty, sign_flip, constant_offset, value_mapping, truncation or other. Classes have ids (C1 is the biggest not yet accepted). set_accepted lists kinds that are expected and don't fail the check.
        - A check passes when every paired row is equal (or differs only in accepted kinds), no row is on one side only, and no column is unpaired.
        - Every call that changes the setup is one undo step (undo takes it back; in the program Ctrl+Z does too), and a call that fails changes nothing. Running a check doesn't change the setup.
        - Nothing you do writes to a database: queries run read-only, inside a transaction that is rolled back.
        - The data may be about patients or members. You get counts, columns, difference classes and their patterns; example values and keys come masked ("J*** S****", digits as #) unless the person has turned on AI › Let AI Agents See Values (get_suite's agents_see_values). read_file won't open data files then either. Don't ask the person to paste values: the classes and masked shapes explain most differences, and the person sees the real values in the window.

        A good way to work: get_suite; add_check (or add_folder_checks for a folder pair, add_count_check for a migration's row counts); list_columns and suggest_setup; set_keys, set_mapping, set_ignored, set_rule as needed; run_check; then list_difference_classes and explain_class on the biggest classes, and say in plain words what differs, how much, and whether it looks like a defect or an expected change (and which setting would accept it). render_view shows the results as the person sees them. save_suite keeps the suite; run_all runs every check; export_report writes the report (.xlsx or .html) for the person. batch runs several setup calls as one undo step, and save_steps keeps a sequence to run again with other values.

        The server's prompts are saved recipes (two extracts compared by key, two compared with no key, explaining the top differences, a suite from a folder pair, a migration's row counts, triaging a failing suite, a database query against its extract, a monthly run with saved steps): step-by-step plans with the exact tool calls, to follow or adapt.
        """;

    /// <summary>The MCP tools, bound to a host.</summary>
    public static IEnumerable<McpServerTool> Tools(IParityHost host) => Tools(new ParityTools(host));

    /// <summary>The MCP tools of one set of handlers (one session's: its checkpoints and its recording).</summary>
    public static IEnumerable<McpServerTool> Tools(ParityTools target)
    {
        foreach (var method in typeof(ParityTools).GetMethods(BindingFlags.Public | BindingFlags.Instance))
            if (method.GetCustomAttribute<McpServerToolAttribute>() != null)
                yield return McpServerTool.Create(method, target);
    }

    /// <summary>The saved recipes (<see cref="Recipes"/>) as MCP prompts.</summary>
    public static IEnumerable<McpServerPrompt> Prompts() =>
        typeof(Recipes).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.GetCustomAttribute<McpServerPromptAttribute>() != null)
            .Select(m => McpServerPrompt.Create(m, target: null));

    /// <summary>The tools' MCP definitions (names, descriptions, input schemas), without a host to run them.</summary>
    public static IList<Tool> Definitions() => [.. _definitions.Value];

    private static readonly Lazy<Tool[]> _definitions = new(() => Tools(new NoHost()).Select(t => t.ProtocolTool).ToArray());

    public static Implementation Info => new()
    {
        Name = Name,
        Title = "AVA Parity Check",
        Version = typeof(ParityServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0",
    };

    public static McpServerOptions Options(IParityHost host) => Configure(new McpServerOptions(), host);

    /// <summary>Fills a new session's options (ones the network door's HTTP handler made) as <see cref="Options"/> makes them.</summary>
    public static McpServerOptions Configure(McpServerOptions options, IParityHost host)
    {
        options.ServerInfo = Info;
        options.ServerInstructions = Instructions;
        options.ToolCollection = [];
        var target = new ParityTools(host);
        options.Filters.Request.CallToolFilters.Add(next => async (request, cancel) =>
        {
            var tool = request.Params is { } p && options.ToolCollection.TryGetPrimitive(p.Name, out var t) ? t.ProtocolTool : null;
            if (tool != null && Arguments.Check(tool, request.Params!.Arguments) is { } problem) return Arguments.Error(problem);
            try
            {
                var result = await next(request, cancel).ConfigureAwait(false);
                // The session's changes, as steps save_steps can keep: every call that worked and may change something.
                if (tool != null && result.IsError != true && tool.Annotations?.ReadOnlyHint != true)
                    target.Record(tool.Name, request.Params!.Arguments);
                return result;
            }
            catch (Exception e) when (e is not McpException and not OperationCanceledException)
            {
                // The SDK couldn't bind the arguments to the handler (a value of the wrong kind): say which, not just that it failed.
                return Arguments.Error(tool != null ? $"{tool.Name}: {e.Message} Check the arguments against the tool's input schema." : e.Message);
            }
        });
        foreach (var tool in Tools(target)) options.ToolCollection.Add(tool);
        options.PromptCollection = [];
        foreach (var prompt in Prompts()) options.PromptCollection.Add(prompt);
        return options;
    }

    /// <summary>Serves one MCP session over a transport until the client goes away or <paramref name="cancel"/> fires.</summary>
    public static async Task RunAsync(ITransport transport, IParityHost host, CancellationToken cancel = default)
    {
        await using var server = McpServer.Create(transport, Options(host));
        await server.RunAsync(cancel).ConfigureAwait(false);
    }

    /// <summary>Checks a call's arguments against its tool's input schema before the SDK binds them.</summary>
    internal static class Arguments
    {
        public static CallToolResult Error(string message) => new() { IsError = true, Content = [new TextContentBlock { Text = message }] };

        /// <summary>What's wrong with the arguments (a name the tool doesn't take, a value of the wrong kind), or null.</summary>
        public static string? Check(Tool tool, IDictionary<string, JsonElement>? args)
        {
            if (!tool.InputSchema.TryGetProperty("properties", out var props)) return null;
            // A required argument that's missing: say which, and what it is (the SDK's own words are about dictionaries).
            if (tool.InputSchema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            {
                var missing = required.EnumerateArray().Select(r => r.GetString() ?? "").Where(r => r.Length > 0 && args?.ContainsKey(r) != true).ToList();
                if (missing.Count > 0)
                    return $"{tool.Name} needs {string.Join(" and ", missing)}: " + string.Join(" ", missing.Select(m =>
                        props.TryGetProperty(m, out var p) && p.TryGetProperty("description", out var d) ? $"{m} is {d.GetString()?.TrimEnd('.')}." : $"{m}."));
            }
            if (args == null) return null;
            foreach (var (name, value) in args)
            {
                if (!props.TryGetProperty(name, out var schema))
                {
                    var names = props.EnumerateObject().Select(x => x.Name).ToList();
                    return $"{tool.Name} has no argument \"{name}\". It takes: {(names.Count == 0 ? "none" : string.Join(", ", names))}.";
                }
                if (Kinds(schema) is { Count: > 0 } kinds && !kinds.Any(k => Fits(k, value)))
                    return $"{tool.Name}: {name} must be {string.Join(" or ", kinds.Where(k => k != "null").Select(Describe))}, not {Describe(value)}.";
            }
            return null;
        }

        private static List<string> Kinds(JsonElement schema) =>
            schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out var type) ? []
            : type.ValueKind == JsonValueKind.String ? [type.GetString()!]
            : type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];

        private static bool Fits(string kind, JsonElement v) => kind switch
        {
            "string" => v.ValueKind == JsonValueKind.String,
            "number" => v.ValueKind == JsonValueKind.Number,
            "integer" => v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out _),
            "boolean" => v.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "array" => v.ValueKind == JsonValueKind.Array,
            "object" => v.ValueKind == JsonValueKind.Object,
            "null" => v.ValueKind == JsonValueKind.Null,
            _ => true,
        };

        private static string Describe(string kind) => kind switch
        {
            "string" => "text", "number" => "a number", "integer" => "a whole number", "boolean" => "true or false",
            "array" => "a list", "object" => "an object", _ => kind,
        };

        private static string Describe(JsonElement v) => v.ValueKind switch
        {
            JsonValueKind.String => $"the text \"{v.GetString()}\"",
            JsonValueKind.Number => $"the number {v.GetRawText()}",
            JsonValueKind.True or JsonValueKind.False => v.GetRawText(),
            JsonValueKind.Array => "a list",
            JsonValueKind.Object => "an object",
            _ => "null",
        };
    }

    /// <summary>A host for reading the tools' definitions only.</summary>
    private sealed class NoHost : IParityHost
    {
        public string Root => Path.GetTempPath();
        public IParityLibrary Library => throw new InvalidOperationException("No suite.");
        public ConnectionStore Connections => new(null);
        public bool Live => false;
        public Task<T> RunAsync<T>(string action, Func<IParitySession, Task<T>> work, CancellationToken cancel = default) =>
            throw new InvalidOperationException("No suite.");
    }
}
