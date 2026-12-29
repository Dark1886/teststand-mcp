using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using TestStandMCP.Models;
using TestStandMCP.Services;
using TestStandMCP.Tools;

namespace TestStandMCP.UnitTests;

/// <summary>The message loop over real pipes, with one tool that runs until the test lets it end.</summary>
[TestFixture]
[Category("EngineFree")]
[Timeout(20_000)]
public class McpServerLoopTests
{
    private readonly SemaphoreSlim _started = new(0), _finish = new(0);
    private readonly List<string> _ran = new();
    private int _running;
    private StreamWriter _toServer = null!;
    private StreamReader _fromServer = null!;
    private Task _serving = null!;

    [SetUp]
    public void Start()
    {
        _ran.Clear();
        var tool = new McpTool { Name = "slow", InputSchema = SchemaBuilder.Build(s => s.AddOptional("n", "integer", "n")) };
        var gateway = new ToolGateway(new[] { tool }, async (_, arguments) =>
        {
            Assert.That(Interlocked.Increment(ref _running), Is.EqualTo(1), "engine calls must not overlap");
            _ran.Add(arguments!.Value.GetProperty("n").GetRawText());
            _started.Release();
            await _finish.WaitAsync();
            Interlocked.Decrement(ref _running);
            return new CallToolResult();
        }, new GatewayOptions { EverydayTools = new[] { "slow" }, ExcludedTools = Array.Empty<string>() });

        var service = new TestStandService(NullLogger<TestStandService>.Instance);
        var server = new McpServer(gateway, new TestStandResourceProvider(service, NullLogger<TestStandResourceProvider>.Instance),
            new TestStandPromptProvider(), NullLogger<McpServer>.Instance) { ShowCommandPanel = false };

        var toServer = new AnonymousPipeServerStream(PipeDirection.Out);
        var fromServer = new AnonymousPipeServerStream(PipeDirection.In);
        _toServer = new StreamWriter(toServer) { AutoFlush = true };
        _fromServer = new StreamReader(fromServer);
        var input = new StreamReader(new AnonymousPipeClientStream(PipeDirection.In, toServer.ClientSafePipeHandle));
        var output = new StreamWriter(new AnonymousPipeClientStream(PipeDirection.Out, fromServer.ClientSafePipeHandle)) { AutoFlush = true };
        _serving = Task.Run(async () => { await server.ServeAsync(input, output); output.Dispose(); });
    }

    [TearDown]
    public void Stop() { _toServer.Dispose(); _fromServer.Dispose(); }

    private void Send(int? id, string method, object? parameters = null) =>
        _toServer.WriteLine(JsonSerializer.Serialize(id == null
            ? (object)new { jsonrpc = "2.0", method, @params = parameters } : new { jsonrpc = "2.0", id, method, @params = parameters }));

    private void Call(int id) => Send(id, "tools/call", new { name = "slow", arguments = new { n = id } });

    private async Task<int> NextIdAsync() => (int)JsonNode.Parse((await _fromServer.ReadLineAsync())!)!["id"]!;

    [Test]
    public async Task APing_IsAnswered_WhileACallRuns()
    {
        Call(1);
        await _started.WaitAsync();
        Send(2, "ping");
        Send(3, "tools/list");
        Assert.That((await NextIdAsync(), await NextIdAsync()), Is.EqualTo((2, 3)));
        _finish.Release();
        Assert.That(await NextIdAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task CallsRunOneAtATime_InOrder_AndAllBeforeTheServerEnds()
    {
        for (int id = 1; id <= 4; id++) Call(id);
        _toServer.Dispose(); // the host closes stdin
        _finish.Release(4);
        await _serving;
        Assert.That(_ran, Is.EqualTo(new[] { "1", "2", "3", "4" }));
        for (int id = 1; id <= 4; id++) Assert.That(await NextIdAsync(), Is.EqualTo(id));
    }

    [Test]
    public async Task ACancelledCall_ThatStillWaits_IsNeitherRunNorAnswered()
    {
        Call(1);
        await _started.WaitAsync();
        Call(2);
        Call(3);
        Send(null, "notifications/cancelled", new { requestId = 2 });
        Send(null, "notifications/cancelled", new { requestId = 1 }); // runs already, so it ends normally
        Send(9, "ping");                                               // read after both cancellations
        Assert.That(await NextIdAsync(), Is.EqualTo(9));
        _finish.Release(2);
        Assert.That((await NextIdAsync(), await NextIdAsync()), Is.EqualTo((1, 3)));
        Assert.That(_ran, Is.EqualTo(new[] { "1", "3" }));
    }

    [Test]
    public async Task ABrokenLine_GetsAnError_AndTheServerGoesOn()
    {
        _toServer.WriteLine("{nonsense");
        Assert.That(JsonNode.Parse((await _fromServer.ReadLineAsync())!)!["error"]!["code"]!.GetValue<int>(), Is.EqualTo(-32700));
        Send(1, "ping");
        Assert.That(await NextIdAsync(), Is.EqualTo(1));
    }
}
