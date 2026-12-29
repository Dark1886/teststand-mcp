using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TestStand.CopilotHost;

/// <summary>
/// An MCP server over stdio that lists a saved tool catalog and answers every call with a fixed success.
/// It measures which tool the model picks on a machine without TestStand; it says nothing about results.
/// </summary>
internal static class StubServer
{
    public static async Task RunAsync(string catalogPath)
    {
        var tools = JsonNode.Parse(await File.ReadAllTextAsync(catalogPath))!;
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
                "tools/call" => new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "{\"success\":true}" }),
                },
                _ => null,
            };
            if (result != null) response["result"] = result;
            else response["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" };
            await output.WriteLineAsync(response.ToJsonString());
        }
    }
}
