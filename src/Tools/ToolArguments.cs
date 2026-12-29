using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using TestStandMCP.Models;

namespace TestStandMCP.Tools;

/// <summary>Checks a call's arguments against the tool's own schema, for the command line and the gateway.</summary>
internal static class ToolArguments
{
    /// <summary>The arguments that name a sequence file, in any tool.</summary>
    public static readonly string[] SequenceFiles =
    {
        "file_path", "sequence_file_path", "file_path_1", "file_path_2", "source_file_path",
        "dest_file_path", "target_file_path", "reference_file_path"
    };

    /// <summary>The missing and unknown argument names in one sentence, or null when there are none.</summary>
    public static string? Problem(McpTool tool, IReadOnlyCollection<string> given)
    {
        var known = tool.InputSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToList();
        var required = tool.InputSchema.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.Array
            ? r.EnumerateArray().Select(n => n.GetString()!) : Enumerable.Empty<string>();
        var missing = required.Except(given).ToList();
        var unknown = given.Except(known).ToList();
        if (missing.Count + unknown.Count == 0) return null;
        return $"{tool.Name}: "
            + (missing.Count > 0 ? $"missing {string.Join(", ", missing)}. " : "")
            + (unknown.Count > 0 ? $"unknown {string.Join(", ", unknown)}. " : "")
            + $"Accepted: {string.Join(", ", known)}";
    }
}
