using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TestStandMCP.Models;
using TestStandMCP.Tools;

namespace TestStand.CopilotHost;

/// <summary>
/// An MCP server over stdio that lists a saved tool catalog and answers every call with a fixed success.
/// It measures which tool the model picks on a machine without TestStand; it says nothing about results.
/// </summary>
internal static class StubServer
{
    public static async Task RunAsync(string catalogPath, bool gateway)
    {
        var catalog = JsonSerializer.Deserialize<List<McpTool>>(await File.ReadAllTextAsync(catalogPath))!;
        var front = new ToolGateway(catalog, (_, _) => Task.FromResult(new CallToolResult { Content = { new ToolContent { Text = "{\"success\":true}" } } }),
            new GatewayOptions { Full = !gateway });
        var tools = JsonSerializer.SerializeToNode(front.GetTools())!;
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        while (await input.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var request = JsonNode.Parse(line)!;
            if (request["id"] is not { } id) continue; // a notification gets no answer

            var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
            JsonNode? result = (string?)request["method"] switch
            {
                "initialize" => new JsonObject
                {
                    ["protocolVersion"] = request["params"]?["protocolVersion"]?.DeepClone() ?? "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "teststand-stub", ["version"] = "1.9.7" },
                },
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject { ["tools"] = tools.DeepClone() },
                "tools/call" => JsonSerializer.SerializeToNode(await front.CallToolAsync((string)request["params"]!["name"]!,
                    request["params"]!["arguments"] is { } arguments ? JsonSerializer.SerializeToElement(arguments) : null)),
                _ => null,
            };
            if (result != null) response["result"] = result;
            else response["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" };
            await output.WriteLineAsync(response.ToJsonString());
        }
    }
}
