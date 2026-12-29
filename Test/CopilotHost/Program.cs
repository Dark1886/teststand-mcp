using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using TestStand.CopilotHost;

const string Usage = """
    TestStand.CopilotHost list  [--server <TestStandMCP.exe>] [--gateway]
    TestStand.CopilotHost bench --model <id> [--server <TestStandMCP.exe>] [--gateway] [--search on|off] [--limit <n>] [--out <file>]

    Without --server both commands use a stub that lists the saved 1.9.7 catalog and runs nothing;
    --gateway puts the gateway in front of that catalog.
    With --server, bench CHANGES FILES AND RUNS SEQUENCES: every tool call is approved.
    """;

string? Option(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
string InOutput(string file) => Path.Combine(AppContext.BaseDirectory, file);

switch (args.FirstOrDefault())
{
    case "stub":
        await StubServer.RunAsync(InOutput("catalog-1.9.7.json"), args.Contains("--gateway"));
        return 0;
    case "list":
        return await ListAsync();
    case "bench" when Option("--model") is { } model:
        return await BenchAsync(model);
    default:
        Console.Error.WriteLine(Usage);
        return 2;
}

McpStdioServerConfig Server() => Option("--server") is { } exe
    ? new() { Command = Path.GetFullPath(exe), Args = ["--Server:Console=false"], WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(exe)), Timeout = 600_000 }
    : new() { Command = Environment.ProcessPath!, Args = args.Contains("--gateway") ? ["stub", "--gateway"] : ["stub"], Timeout = 60_000 };

CreateSessionOptions Session(string? model, bool search) => new()
{
    Model = model,
    // Only the TestStand tools: built-in shell and file tools would let the model work around them.
    Tools = new SessionToolOptions { AvailableTools = ["mcp:*", "builtin:tool_search_tool"], Search = new ToolSearchConfig { Enabled = search } },
    Mcp = new SessionMcpOptions { Servers = new Dictionary<string, McpServerConfig> { ["teststand"] = Server() } },
    Permissions = new SessionPermissionOptions
    {
        OnRequest = (request, _) => Task.FromResult(request is PermissionRequestMcp
            ? PermissionDecision.ApproveOnce()
            : PermissionDecision.Reject("Only TestStand tools are allowed here.")),
    },
};

async Task<int> ListAsync()
{
    await using var client = new CopilotClient(new CopilotClientOptions { Mode = CopilotClientMode.CodingAgent });
    await client.StartAsync();
    await using var session = await client.CreateSessionAsync(Session(null, search: true));
    var listed = await session.Rpc.Mcp.ListToolsAsync("teststand");
    foreach (var tool in listed.Tools)
        Console.WriteLine($"{(tool.Annotations?.ReadOnlyHint == true ? "read " : "     ")} {tool.Name}");
    Console.WriteLine($"{listed.Tools.Count} tools");
    return listed.Tools.Count > 0 ? 0 : 1;
}

async Task<int> BenchAsync(string model)
{
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
    var requests = JsonSerializer.Deserialize<List<BenchRequest>>(await File.ReadAllTextAsync(InOutput("requests.json")), json)!;
    if (int.TryParse(Option("--limit"), out var limit)) requests = requests.Take(limit).ToList();
    var search = Option("--search") != "off";

    await using var client = new CopilotClient(new CopilotClientOptions { Mode = CopilotClientMode.CodingAgent });
    await client.StartAsync();
    var results = new List<BenchResult>();
    foreach (var request in requests)
    {
        var called = new List<string>();
        long inputTokens = 0;
        string? error = null;
        try
        {
            // A session each, so that no request profits from what an earlier one loaded.
            await using var session = await client.CreateSessionAsync(Session(model, search));
            using var events = session.On<SessionEvent>(e =>
            {
                if (e is ToolExecutionStartEvent { Data: { McpToolName: { } tool } call }) lock (called) called.Add(Called(tool, call.Arguments));
                if (e is AssistantUsageEvent usage) Interlocked.Add(ref inputTokens, usage.Data.InputTokens ?? 0);
            });
            await session.SendAndWaitAsync(request.Prompt, TimeSpan.FromMinutes(5));
        }
        catch (Exception e)
        {
            error = e.Message;
        }
        var result = new BenchResult(request.Prompt, called.Any(request.ExpectAny.Contains), called, inputTokens, error);
        results.Add(result);
        Console.WriteLine($"{(result.Picked ? "ok  " : "MISS")} {inputTokens,8} tokens  {request.Prompt}");
    }

    var summary = new
    {
        model, search, server = Option("--server") ?? (args.Contains("--gateway") ? "stub 1.9.7 + gateway" : "stub 1.9.7"),
        picked = results.Count(r => r.Picked), errors = results.Count(r => r.Error != null), total = results.Count,
        inputTokens = results.Sum(r => r.InputTokens), results,
    };
    Console.WriteLine($"{summary.picked} of {summary.total} picked an expected tool, {summary.errors} errors, {summary.inputTokens} input tokens");
    if (Option("--out") is { } path) await File.WriteAllTextAsync(path, JsonSerializer.Serialize(summary, json));
    return summary.errors == 0 ? 0 : 1;
}

// Behind the gateway, the tool that counts is the one it was asked to run.
static string Called(string tool, JsonElement? arguments) =>
    tool is "read_tool" or "run_tool" && arguments is { ValueKind: JsonValueKind.Object } a
        && a.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : tool;

internal sealed record BenchRequest(string Prompt, string[] ExpectAny);
internal sealed record BenchResult(string Prompt, bool Picked, List<string> Called, long InputTokens, string? Error);
