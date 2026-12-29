using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using TestStandMCP.Models;
using TestStandMCP.Services;
using TestStandMCP.Tools;

namespace TestStandMCP.UnitTests;

/// <summary>The gateway over the real catalog, with a recorder in place of the tools.</summary>
[TestFixture]
[Category("EngineFree")]
public class ToolGatewayTests
{
    private const string Seq = @"C:\Seq\Main.seq";
    private static readonly IReadOnlyList<McpTool> Catalog = LoadCatalog();
    private readonly List<string> _ran = new();
    private readonly HashSet<string> _open = new();

    [SetUp]
    public void Reset() { _ran.Clear(); _open.Clear(); }

    private static IReadOnlyList<McpTool> LoadCatalog()
    {
        using var service = new TestStandService(NullLogger<TestStandService>.Instance);
        using var editor = new SequenceEditorService(NullLogger<SequenceEditorService>.Instance);
        return new TestStandToolRegistry(service, editor, NullLogger<TestStandToolRegistry>.Instance).GetTools();
    }

    private ToolGateway Gateway(GatewayOptions? options = null) => new(Catalog, (name, arguments, _) =>
    {
        _ran.Add($"{name} {arguments?.GetRawText()}".TrimEnd());
        return Task.FromResult(new CallToolResult());
    }, _open.Contains, options ?? new GatewayOptions());

    private static async Task<(bool Failed, string Text)> CallAsync(ToolGateway gateway, string tool, object? arguments = null)
    {
        var result = await gateway.CallToolAsync(tool, arguments == null ? null : JsonSerializer.SerializeToElement(arguments));
        return (result.IsError, string.Concat(result.Content.Select(c => c.Text)));
    }

    private static JsonDocument Classes() =>
        JsonDocument.Parse(typeof(ToolGateway).Assembly.GetManifestResourceStream("tool-classes.json")!);

    private static List<string> Class(string name)
    {
        using var classes = Classes();
        return classes.RootElement.GetProperty(name).EnumerateArray().Select(e => e.GetString()!).ToList();
    }

    // ── What is listed ────────────────────────────────────────────────────────

    [Test]
    public void TheList_StaysBelowTheCountAtWhichCopilotHidesTools()
    {
        var listed = Gateway().GetTools();
        Assert.That(listed, Has.Count.EqualTo(18));
        Assert.That(listed.Select(t => t.Name), Is.Unique);
        Assert.That(listed.Select(t => t.Name), Is.SupersetOf(new[] { "find_tools", "describe_tool", "read_tool", "run_tool" }));
    }

    /// <summary>Loading a sequence file runs its callbacks, so the gateway must know every argument that names one.</summary>
    [Test]
    public void AReadOnlyTool_DeclaresItsPathArguments_AndIsNotOneRuledOut()
    {
        using var classes = Classes();
        var root = classes.RootElement;
        bool Declared(string list, string tool, string argument) => root.GetProperty(list).TryGetProperty(tool, out var arguments)
            && (arguments.ValueKind == JsonValueKind.Array
                ? arguments.EnumerateArray().Any(a => a.GetString() == argument) : arguments.TryGetProperty(argument, out _));
        var allowed = Class("allow");
        var undeclared = Catalog.Where(t => allowed.Contains(t.Name))
            .SelectMany(t => JsonSerializer.SerializeToElement(t.InputSchema).GetProperty("properties").EnumerateObject()
                .Where(p => p.Name.Contains("path", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("file", StringComparison.OrdinalIgnoreCase))
                .Where(p => !Declared("pathArguments", t.Name, p.Name) && !Declared("notFileArguments", t.Name, p.Name))
                .Select(p => $"{t.Name}.{p.Name}"));
        Assert.That(undeclared, Is.Empty);
        Assert.That(allowed.Intersect(root.GetProperty("neverAllow").EnumerateObject().Select(p => p.Name)), Is.Empty);
        Assert.That(root.GetProperty("audit").EnumerateObject()
            .Where(a => !Class(a.Value.GetProperty("decision").GetString()!).Contains(a.Name)).Select(a => a.Name), Is.Empty);
    }

    [Test]
    public void EveryTool_IsClassified_AndDescribable_ExceptTheExcludedOnes()
    {
        Assert.That(Class("allow").Concat(Class("prompt")), Is.EquivalentTo(Catalog.Select(t => t.Name)));
        var gateway = Gateway();
        var unreachable = Catalog.Where(t => gateway.CallToolAsync("describe_tool",
            JsonSerializer.SerializeToElement(new { name = t.Name })).Result.IsError).Select(t => t.Name);
        Assert.That(unreachable, Is.EqualTo(new[] { "configure_python_module" }));
    }

    [Test]
    public void OnlyToolsThatChangeNothing_AreMarkedReadOnly()
    {
        var marked = Gateway().GetTools().Where(t => t.Annotations!.ReadOnlyHint).Select(t => t.Name).ToList();
        Assert.That(marked, Does.Contain("get_steps").And.Contain("read_tool"));
        Assert.That(marked, Has.No.Member("run_tool").And.No.Member("open_sequence_file").And.No.Member("run_sequence"));
        Assert.That(marked.Intersect(Class("prompt")), Is.Empty);
    }

    [Test]
    public async Task FullMode_ListsEveryTool_AndMarksNoneThatLoadsAFile()
    {
        var gateway = Gateway(new GatewayOptions { Full = true });
        var tools = gateway.GetTools().ToDictionary(t => t.Name, t => t.Annotations!.ReadOnlyHint);
        Assert.That(tools, Has.Count.EqualTo(Catalog.Count));
        Assert.That((tools["get_steps"], tools["get_users"], tools["delete_step"]), Is.EqualTo((false, true, false)));
        await CallAsync(gateway, "get_users");
        Assert.That(_ran, Is.EqualTo(new[] { "get_users" }));
    }

    // ── Permission ────────────────────────────────────────────────────────────

    [Test]
    public async Task ReadTool_RefusesEveryToolThatShouldPrompt()
    {
        var gateway = Gateway();
        foreach (var name in Class("prompt"))
            Assert.That((await CallAsync(gateway, "read_tool", new { name, arguments = new { } })).Failed, name);
        Assert.That(_ran, Is.Empty);
    }

    [Test]
    public async Task AReadOnlyCall_ReachesAFile_OnlyWhileItIsOpen()
    {
        var gateway = Gateway();
        var read = new { name = "get_file_globals", arguments = new { sequence_file_path = Seq } };
        Assert.That((await CallAsync(gateway, "read_tool", read)).Text, Does.Contain("open_sequence_file"));

        // An approved call that only names the file has not opened it.
        await CallAsync(gateway, "run_tool", new { name = "close_sequence_file", arguments = new { file_path = Seq } });
        await CallAsync(gateway, "run_tool", new { name = "read_csv_lines", arguments = new { file_path = Seq } });
        Assert.That(_ran, Has.Count.EqualTo(2));
        Assert.That((await CallAsync(gateway, "read_tool", read)).Failed);

        _open.Add(Seq);
        _ran.Clear();
        Assert.That((await CallAsync(gateway, "read_tool", read)).Failed, Is.False);
        Assert.That(_ran, Is.EqualTo(new[] { "get_file_globals " + JsonSerializer.Serialize(read.arguments) }));
        var other = new { name = "get_file_globals", arguments = new { sequence_file_path = @"C:\Seq\Other.seq" } };
        Assert.That((await CallAsync(gateway, "read_tool", other)).Failed);
        Assert.That((await CallAsync(gateway, "run_tool", other)).Failed, Is.False);

        _open.Clear();
        Assert.That((await CallAsync(gateway, "read_tool", read)).Failed, "a closed file is loaded again");
    }

    [TestCase(@"\\server\share\a.seq")]
    [TestCase("//server/share/a.seq")]
    [TestCase(@"Sequences\a.seq")]
    [TestCase(@"C:\Seq\..\a.seq")]
    public async Task AnOpenFile_CanBeRead_WhateverItsPathLooksLike(string path)
    {
        var read = new { name = "get_file_globals", arguments = new { sequence_file_path = path } };
        Assert.That((await CallAsync(Gateway(), "read_tool", read)).Failed);
        _open.Add(path.Replace('/', '\\')); // the registry hands paths on with backslashes
        Assert.That((await CallAsync(Gateway(), "read_tool", read)).Failed, Is.False);
    }

    [Test]
    public async Task AListedReadTool_HasTheSameFileRule()
    {
        var arguments = new JsonObject { ["sequence_file_path"] = Seq, ["sequence_name"] = "MainSequence" };
        Assert.That((await CallAsync(Gateway(), "get_steps", arguments)).Failed);
        Assert.That((await CallAsync(Gateway(new GatewayOptions { ReadFolders = new[] { @"C:\Seq" } }), "get_steps", arguments)).Failed, Is.False);
    }

    [TestCase(@"C:\Seq\a.seq", true)]
    [TestCase(@"c:/seq/Sub/a.SEQ", true)]
    [TestCase(@"C:\Seq2\a.seq", false)]
    [TestCase(@"C:\Seq\..\Other\a.seq", false)]
    [TestCase(@"C:\Seq\.. \a.seq", false)]
    [TestCase(@"C:\Seq\a.txt", false)]
    [TestCase(@"C:\Seq\a.txt:b.seq", false)]
    [TestCase(@"\\server\Seq\a.seq", false)]
    [TestCase(@"\\?\C:\Seq\a.seq", false)]
    [TestCase(@"Seq\a.seq", false)]
    [TestCase(@"C:a.seq", false)]
    public async Task ReadFolders_CoverOnlySequenceFilesInside(string path, bool allowed)
    {
        var gateway = Gateway(new GatewayOptions { ReadFolders = new[] { @"C:\Seq\" } });
        var result = await CallAsync(gateway, "read_tool", new { name = "get_file_properties", arguments = new { file_path = path } });
        Assert.That(result.Failed, Is.EqualTo(!allowed), result.Text);
    }

    [TestCase(@"\\server\share\Seq\a.seq", true)]
    [TestCase("//SERVER/share/Seq/Sub/a.seq", true)]
    [TestCase(@"\\server\share\Seq2\a.seq", false)]
    [TestCase(@"\\server\share\Seq\..\a.seq", false)]
    [TestCase(@"\\server\other\Seq\a.seq", false)]
    [TestCase(@"\\?\UNC\server\share\Seq\a.seq", false)]
    [TestCase(@"\\.\server\share\Seq\a.seq", false)]
    [TestCase(@"\server\share\Seq\a.seq", false)]
    public async Task ReadFolders_CanBeOnANetworkShare(string path, bool allowed)
    {
        var gateway = Gateway(new GatewayOptions { ReadFolders = new[] { @"\\server\share\Seq" } });
        var result = await CallAsync(gateway, "read_tool", new { name = "get_file_properties", arguments = new { file_path = path } });
        Assert.That(result.Failed, Is.EqualTo(!allowed), result.Text);
    }

    // ── Calls ─────────────────────────────────────────────────────────────────

    [Test]
    public async Task ABadCall_ReturnsTheSchema_AndRunsNothing()
    {
        var result = await CallAsync(Gateway(), "run_tool", new { name = "rename_step", arguments = new { stepp = "x" } });
        Assert.That(result.Failed);
        Assert.That(result.Text, Does.Contain("missing").And.Contain("unknown stepp").And.Contain("\"properties\""));
        Assert.That(_ran, Is.Empty);
    }

    [Test]
    public async Task ArgumentsSentAsAString_AreAccepted()
    {
        await CallAsync(Gateway(), "run_tool", new { name = "delete_user", arguments = "{\"login_name\":\"x\"}" });
        Assert.That(_ran, Is.EqualTo(new[] { "delete_user {\"login_name\":\"x\"}" }));
        Assert.That((await CallAsync(Gateway(), "run_tool", new { name = "delete_user", arguments = "nonsense" })).Failed);
        Assert.That((await CallAsync(Gateway(), "run_tool", new { name = "delete_user", arguments = 5 })).Failed);
    }

    [Test]
    public async Task AnExcludedOrUnknownTool_IsNeverRun()
    {
        foreach (var name in new[] { "configure_python_module", "nonsense" })
        {
            Assert.That((await CallAsync(Gateway(), "run_tool", new { name, arguments = new { } })).Failed);
            Assert.That((await CallAsync(Gateway(), name)).Failed);
        }
        Assert.That((await CallAsync(Gateway(), "run_tool")).Failed);
        Assert.That((await CallAsync(Gateway(), "find_tools", new { query = "python module" })).Text, Does.Not.Contain("\"configure_python_module\""));
        Assert.That(_ran, Is.Empty);
    }

    [Test]
    public async Task AHiddenToolCalledDirectly_NamesTheWay()
    {
        Assert.That((await CallAsync(Gateway(), "delete_step")).Text, Does.Contain("run_tool"));
        Assert.That((await CallAsync(Gateway(), "get_users")).Text, Does.Contain("read_tool"));
    }

    // ── Search ────────────────────────────────────────────────────────────────

    [Test]
    public async Task Find_GivesArgumentsForTheFirstThree_AndTheWayToCallEach()
    {
        var matches = JsonNode.Parse((await CallAsync(Gateway(), "find_tools", new { query = "change numeric limits" })).Text)!["matches"]!.AsArray();
        Assert.That(matches, Has.Count.EqualTo(8));
        Assert.That(matches.Count(m => m!["inputSchema"] != null), Is.EqualTo(3));
        var set = matches.Take(3).Single(m => (string?)m!["name"] == "set_numeric_limits")!;
        Assert.That((string?)set["call_through"], Is.EqualTo("run_tool"));
        Assert.That((await CallAsync(Gateway(), "find_tools", new { query = "zzzz" })).Failed);
        Assert.That((await CallAsync(Gateway(), "find_tools")).Failed);
    }

    // A second set beside requests.json: short queries as a model writes them.
    [Test]
    public void Search_FindsTheToolForNearlyEveryRequest()
    {
        var short_ = new (string Query, string[] Expected)[]
        {
            ("change numeric limits of a test step", new[] { "set_numeric_limits" }), ("set a breakpoint on a step", new[] { "set_step_breakpoint" }),
            ("add a local variable", new[] { "insert_local_variable" }), ("compare two sequence files", new[] { "diff_sequence_files", "compare_sequence_files" }),
            ("pause the running execution", new[] { "break_execution" }), ("create a html report", new[] { "generate_report" }),
            ("add a user account", new[] { "create_user" }), ("read csv file", new[] { "read_csv_lines" }),
            ("make step loop 10 times", new[] { "set_step_loop" }), ("skip a step", new[] { "set_step_run_mode" }),
            ("run sequence analyzer", new[] { "analyze_sequence_file", "run_sequence_analyzer" }), ("undo last change", new[] { "undo" }),
            ("replace text in sequence file", new[] { "replace_in_file" }), ("add enum value", new[] { "add_enum_value" }),
            ("what is the serial number of the uut", new[] { "get_uut_info" }), ("configure labview vi", new[] { "configure_labview_module" }),
            ("lock a mutex", new[] { "sync_mutex_lock" }), ("list global variables of station", new[] { "get_station_globals" }),
            ("export sequence to json", new[] { "export_sequence_file" }), ("set if condition", new[] { "set_flow_condition" }),
            ("stop everything that is running", new[] { "terminate_all", "abort_all" }), ("rename a sequence", new[] { "rename_sequence" }),
            ("value of a variable while paused", new[] { "get_runtime_variable" }),
            ("\"breakpoint\"", new[] { "set_step_breakpoint" }), ("\"change numeric limits\"", new[] { "set_numeric_limits" }),
            ("tool for \"numeric limits\"", new[] { "set_numeric_limits" }),
        };
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "requests.json")))!.AsArray()
            .Select(r => ((string)r!["prompt"]!, r["expectAny"]!.AsArray().Select(e => (string)e!).ToArray()))
            .Where(r => !r.Item2.Contains("configure_python_module"));

        var search = new ToolSearch(Catalog);
        List<string> Missed(IEnumerable<(string Query, string[] Expected)> requests) => requests
            .Where(r => !search.Find(r.Query, 8).Any(t => r.Expected.Contains(t.Name)))
            .Select(r => $"{r.Query} -> {string.Join(", ", search.Find(r.Query, 4).Select(t => t.Name))}").ToList();

        var missedShort = Missed(short_);
        var missedSaved = Missed(saved);
        TestContext.Out.WriteLine($"missed: {missedShort.Count} short, {missedSaved.Count} saved\n" + string.Join("\n", missedShort.Concat(missedSaved)));
        Assert.That(missedShort, Is.Empty);
        Assert.That(missedSaved, Has.Count.LessThanOrEqualTo(5)); // 3 today; whole sentences, which the model shortens first
    }

    // ── Configuration ─────────────────────────────────────────────────────────

    [Test]
    public void Configuration_ReplacesOnlyWhatItNames_AndRefusesMistakes()
    {
        GatewayOptions From(params (string, string)[] values) => GatewayOptions.From(new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>("Gateway:" + v.Item1, v.Item2))).Build().GetSection("Gateway"));

        var options = From(("EverydayTools:0", "get_users"), ("ReadFolders:0", @"D:\Seq"));
        Assert.That(options.EverydayTools, Is.EqualTo(new[] { "get_users" }));
        Assert.That(options.ExcludedTools, Is.EqualTo(new[] { "configure_python_module" }));
        Assert.That((options.Full, From(("Mode", "full")).Full), Is.EqualTo((false, true)));
        Assert.That((From(("Mode", "Full")).Full, From(("Mode", "GATEWAY")).Full), Is.EqualTo((true, false)));
        Assert.That(From(("ReadFolders", @"D:\Seq")).ReadFolders, Is.EqualTo(new[] { @"D:\Seq" }), "one entry given without an index");
        Assert.Throws<ArgumentException>(() => From(("Mode", "ful")));
        Assert.Throws<ArgumentException>(() => Gateway(new GatewayOptions { EverydayTools = new[] { "get_userz" } }));
        foreach (var folder in new[] { "Seq", @"C:\", @"\\server", @"\\", @"\\?\C:\Seq" })
            Assert.Throws<ArgumentException>(() => Gateway(new GatewayOptions { ReadFolders = new[] { folder } }), folder);
    }

    [Test]
    public void AnEmptyList_InTheSettingsFile_IsAnEmptyList()
    {
        using var json = new MemoryStream("{\"Gateway\":{\"ExcludedTools\":[],\"//EverydayTools\":\"a note\"}}"u8.ToArray());
        var options = GatewayOptions.From(new ConfigurationBuilder().AddJsonStream(json).Build().GetSection("Gateway"));
        Assert.That(options.ExcludedTools, Is.Empty);
        Assert.That(options.EverydayTools, Has.Count.EqualTo(14));
    }
}
