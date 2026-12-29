using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using TestStandMCP.Models;

namespace TestStandMCP.Tools;

/// <summary>What the client is shown. Read from the <c>Gateway</c> section of the configuration.</summary>
public sealed class GatewayOptions
{
    /// <summary>True lists every tool and adds none, for debugging and for comparison.</summary>
    public bool Full { get; init; }

    /// <summary>The tools listed with their full schema; the others are found through <c>find_tools</c>.</summary>
    public IReadOnlyList<string> EverydayTools { get; init; } = new[]
    {
        "connect_engine", "open_sequence_file", "create_sequence_file", "save_sequence_file",
        "get_loaded_sequence_files", "get_sequence", "get_steps", "get_step_properties", "search_steps",
        "validate_sequence_plan", "insert_steps_bulk", "run_sequence", "get_execution_status", "get_execution_results",
    };

    /// <summary>Tools that are neither listed, found nor run. TestStand 2017 has no Python adapter.</summary>
    public IReadOnlyList<string> ExcludedTools { get; init; } = new[] { "configure_python_module" };

    /// <summary>Folders whose .seq files a read-only call may load without an earlier approved call.</summary>
    public IReadOnlyList<string> ReadFolders { get; init; } = Array.Empty<string>();

    /// <summary>Reads the section; a list that is not configured keeps its default.</summary>
    public static GatewayOptions From(IConfiguration section)
    {
        var defaults = new GatewayOptions();
        IReadOnlyList<string> List(string key, IReadOnlyList<string> otherwise) =>
            section.GetSection(key).GetChildren().Select(c => c.Value ?? "").Where(v => v != "").ToList() is { Count: > 0 } given
                ? given : otherwise;
        var mode = section["Mode"];
        if (!string.IsNullOrEmpty(mode) && mode is not ("gateway" or "full"))
            throw new ArgumentException($"Gateway:Mode is '{mode}'; it must be 'gateway' or 'full'.");
        return new GatewayOptions
        {
            Full          = mode == "full",
            EverydayTools = List("EverydayTools", defaults.EverydayTools),
            ExcludedTools = List("ExcludedTools", defaults.ExcludedTools),
            ReadFolders   = List("ReadFolders", defaults.ReadFolders),
        };
    }
}

/// <summary>
/// Stands between the client and the tool registry, so that a model sees a short list instead of every tool.
/// The rest is reached with <c>find_tools</c>, then <c>read_tool</c> or <c>run_tool</c>. Reading and changing
/// are two tools because a client decides on its permission prompt by the read-only hint of the tool it calls.
/// </summary>
public sealed class ToolGateway
{
    private const int MaxMatches = 8, MatchesWithSchema = 3;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Func<string, JsonElement?, Task<CallToolResult>> _call;
    private readonly GatewayOptions _options;
    private readonly Dictionary<string, McpTool> _tools;
    private readonly HashSet<string> _everyday;
    private readonly HashSet<string> _readOnly;
    private readonly Dictionary<string, string[]> _pathArguments;
    private readonly HashSet<string> _approvedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlyList<string> _readFolders;
    private readonly ToolSearch _search;
    private readonly IReadOnlyList<McpTool> _listed;

    /// <summary>Creates the gateway over a tool catalog and the function that runs one of its tools.</summary>
    public ToolGateway(IReadOnlyList<McpTool> catalog, Func<string, JsonElement?, Task<CallToolResult>> call, GatewayOptions options)
    {
        _call    = call;
        _options = options;

        using var stream = typeof(ToolGateway).Assembly.GetManifestResourceStream("tool-classes.json")!;
        var classes = JsonDocument.Parse(stream).RootElement;
        _readOnly      = Strings(classes.GetProperty("allow")).ToHashSet();
        _pathArguments = classes.GetProperty("pathArguments").EnumerateObject().ToDictionary(p => p.Name, p => Strings(p.Value).ToArray());

        var names = catalog.Select(t => t.Name).ToHashSet();
        foreach (var name in options.EverydayTools.Concat(options.ExcludedTools))
            if (!names.Contains(name)) throw new ArgumentException($"The Gateway configuration names '{name}', which is no tool of this server.");
        _readFolders = options.ReadFolders.Select(f => NormalPath(f)?.TrimEnd('\\') + "\\" is { Length: > 3 } folder
            ? folder : throw new ArgumentException($"Gateway:ReadFolders: '{f}' is not a full path of a folder on a local drive.")).ToList();

        _tools    = catalog.Where(t => !options.ExcludedTools.Contains(t.Name)).ToDictionary(t => t.Name);
        _everyday = options.EverydayTools.Where(_tools.ContainsKey).ToHashSet();
        _search   = new ToolSearch(_tools.Values);
        _listed   = options.Full
            // Without run_tool there is no other way to load a file, so a tool that does is not marked read-only.
            ? catalog.Select(t => Annotated(t, _readOnly.Contains(t.Name) && !_pathArguments.ContainsKey(t.Name))).ToList()
            : options.EverydayTools.Where(_everyday.Contains).Select(n => Annotated(_tools[n], _readOnly.Contains(n)))
                .Concat(GatewayTools()).ToList();
    }

    /// <summary>The tools for <c>tools/list</c>. The list never changes while the server runs.</summary>
    public IReadOnlyList<McpTool> GetTools() => _listed;

    /// <summary>Runs a <c>tools/call</c>.</summary>
    public Task<CallToolResult> CallToolAsync(string name, JsonElement? arguments)
    {
        if (_options.Full) return _call(name, arguments);
        switch (name)
        {
            case "find_tools":    return Task.FromResult(Find(Text(arguments, "query")));
            case "describe_tool": return Task.FromResult(Describe(Text(arguments, "name")));
            case "read_tool":     return CallHiddenAsync(arguments, readOnly: true);
            case "run_tool":      return CallHiddenAsync(arguments, readOnly: false);
        }
        return _everyday.Contains(name)
            ? CallCheckedAsync(_tools[name], arguments, readOnly: _readOnly.Contains(name))
            : Task.FromResult(_tools.ContainsKey(name)
                ? Error($"{name} is not listed. Call it through {Caller(name)}.")
                : Unknown(name));
    }

    // ── Gateway tools ─────────────────────────────────────────────────────────

    private static IEnumerable<McpTool> GatewayTools()
    {
        McpTool Tool(string name, bool readOnly, string description, Action<SchemaObject> schema) => new()
        {
            Name = name, Description = description, InputSchema = SchemaBuilder.Build(schema),
            Annotations = new McpToolAnnotations { ReadOnlyHint = readOnly },
        };
        Action<SchemaObject> call = s => s
            .AddRequired("name", "string", "Exact tool name, as find_tools returned it")
            .AddOptional("arguments", "object", "The arguments of that tool, as one JSON object");

        yield return Tool("find_tools", true,
            "Search the TestStand tools that are not listed here. There are over 200 of them: limits, variables, " +
            "file globals, properties, step settings, breakpoints, code modules (LabVIEW, DLL, .NET), data types, enums, " +
            "reports, users, debugging, compare, export and import. ALWAYS search before you conclude that something cannot " +
            "be done. Returns the best matches, the first ones with their arguments, and which tool to call each one through.",
            s => s.AddRequired("query", "string", "What you want to do, in a few English words, e.g. 'change numeric limits'"));
        yield return Tool("describe_tool", true,
            "Return the full description and the arguments of one tool that find_tools named without them.",
            s => s.AddRequired("name", "string", "Exact tool name"));
        yield return Tool("read_tool", true,
            "Run a tool found with find_tools that only reads. Refuses a tool that changes anything: use run_tool for that.", call);
        yield return Tool("run_tool", false,
            "Run any tool found with find_tools, including those that change files or control executions. A tool that a " +
            "description names but that is not listed here is called this way too.", call);
    }

    private CallToolResult Find(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return Error("find_tools needs a query, e.g. 'set a breakpoint'.");
        var matches = _search.Find(query, MaxMatches).Select((tool, i) =>
        {
            var match = new JsonObject { ["name"] = tool.Name, ["call_through"] = Caller(tool.Name) };
            if (i < MatchesWithSchema)
            {
                match["description"] = tool.Description;
                match["inputSchema"] = JsonNode.Parse(tool.InputSchema.GetRawText());
            }
            else match["summary"] = tool.Description.Split(". ")[0];
            return (JsonNode)match;
        }).ToArray();
        return matches.Length == 0
            ? Error($"No tool matches '{query}'. Try other words, for example the TestStand term.")
            : Ok(new JsonObject { ["matches"] = new JsonArray(matches) });
    }

    private CallToolResult Describe(string? name)
    {
        if (name == null || !_tools.TryGetValue(name, out var tool)) return Unknown(name);
        return Ok(new JsonObject
        {
            ["name"] = tool.Name, ["call_through"] = Caller(tool.Name), ["description"] = tool.Description,
            ["inputSchema"] = JsonNode.Parse(tool.InputSchema.GetRawText()),
        });
    }

    private Task<CallToolResult> CallHiddenAsync(JsonElement? request, bool readOnly)
    {
        var name = Text(request, "name");
        if (name == null || !_tools.TryGetValue(name, out var tool)) return Task.FromResult(Unknown(name));
        if (readOnly && !_readOnly.Contains(name))
            return Task.FromResult(Error($"{name} can change something. Call it through {Caller(name)}."));

        JsonElement? arguments = request!.Value.TryGetProperty("arguments", out var given) ? given : null;
        // Some models send the nested object as a JSON string.
        if (arguments is { ValueKind: JsonValueKind.String } text)
        {
            try { arguments = JsonDocument.Parse(text.GetString()!).RootElement; }
            catch (JsonException) { return Task.FromResult(Error("'arguments' must be a JSON object.")); }
        }
        return CallCheckedAsync(tool, arguments, readOnly);
    }

    // ── Running a tool ────────────────────────────────────────────────────────

    private async Task<CallToolResult> CallCheckedAsync(McpTool tool, JsonElement? arguments, bool readOnly)
    {
        if (arguments is { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined }) arguments = null;
        if (arguments is { ValueKind: not JsonValueKind.Object }) return Error("'arguments' must be a JSON object.");
        var given = arguments?.EnumerateObject().Select(p => p.Name).ToList() ?? new List<string>();
        if (ToolArguments.Problem(tool, given) is { } problem)
            return Error($"{problem}\nSchema: {tool.InputSchema.GetRawText()}");

        var files = Files(tool, arguments).ToList();
        if (readOnly && files.FirstOrDefault(f => !MayRead(f)) is { } refused)
            return Error($"'{refused}' is not open yet, and loading a sequence file can run its SequenceFileLoad callback. " +
                "Open it with open_sequence_file first, or call this tool through run_tool.");

        var result = await _call(tool.Name, arguments);
        if (!readOnly && !result.IsError)
            foreach (var file in files)
                if (NormalPath(file) is { } path) _approvedFiles.Add(path);
        return result;
    }

    /// <summary>The sequence files a call names: the declared path arguments, or those with a usual name.</summary>
    private IEnumerable<string> Files(McpTool tool, JsonElement? arguments)
    {
        if (arguments is not { } given) yield break;
        var names = _pathArguments.TryGetValue(tool.Name, out var declared) ? declared
            : _readOnly.Contains(tool.Name) ? Array.Empty<string>()
            : ToolArguments.SequenceFiles;
        foreach (var name in names)
            if (given.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
                yield return value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
    }

    private bool MayRead(string file) =>
        file == "" || NormalPath(file) is { } path && (_approvedFiles.Contains(path)
            || path.EndsWith(".seq", StringComparison.OrdinalIgnoreCase)
               && _readFolders.Any(f => path.StartsWith(f, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// A full path on a drive with backslashes, or null for anything that could name another file than it
    /// seems to: a relative or network path, "..", a stream, a wildcard. Text only, so it never touches the disk.
    /// </summary>
    internal static string? NormalPath(string path)
    {
        path = path.Replace('/', '\\');
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\') return null;
        var segments = path[3..].TrimEnd('\\').Split('\\');
        if (segments.Any(s => s.Any(c => c < ' ' || "<>:\"|?*".Contains(c)) || s != s.TrimEnd(' ', '.'))) return null;
        return path;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private string Caller(string name) =>
        _everyday.Contains(name) ? $"{name} itself, it is listed" : _readOnly.Contains(name) ? "read_tool" : "run_tool";

    private CallToolResult Unknown(string? name) => Error($"There is no tool '{name}'. Search with find_tools.");

    private static McpTool Annotated(McpTool tool, bool readOnly) => new()
    {
        Name = tool.Name, Description = tool.Description, InputSchema = tool.InputSchema,
        Annotations = new McpToolAnnotations { ReadOnlyHint = readOnly },
    };

    private static string? Text(JsonElement? arguments, string name) =>
        arguments is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static IEnumerable<string> Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString()!);

    private static CallToolResult Ok(JsonNode answer) =>
        new() { Content = { new ToolContent { Text = answer.ToJsonString(Json) } } };

    private static CallToolResult Error(string message) =>
        new() { IsError = true, Content = { new ToolContent { Text = message } } };
}
