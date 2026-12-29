using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using TestStandMCP.Services;
using NiExecution = NationalInstruments.TestStand.Interop.API.Execution;
using NiExecRunStates = NationalInstruments.TestStand.Interop.API.ExecutionRunStates;
using NiExecTermStates = NationalInstruments.TestStand.Interop.API.ExecutionTerminationStates;

namespace TestStandMCP.UnitTests;

/// <summary>How the end of the server treats the executions that still run, with stand-ins for them.</summary>
[TestFixture]
[Category("EngineFree")]
public class EndRunningExecutionsTests
{
    [Test]
    public void ARunningExecution_IsTerminated_NotAborted()
    {
        var execution = DispatchProxy.Create<NiExecution, FakeExecution>();
        using var service = new TestStandService(NullLogger<TestStandService>.Instance);
        var active = (Dictionary<string, NiExecution>)typeof(TestStandService)
            .GetField("_activeExecutions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;
        active["1"] = execution;

        service.EndRunningExecutions();
        service.EndRunningExecutions(); // it has ended: nothing more to do

        Assert.That(((FakeExecution)(object)execution).Calls, Is.EqualTo(new[] { "Terminate" }));
    }

    /// <summary>Runs until it is told to end.</summary>
    public class FakeExecution : DispatchProxy
    {
        public readonly List<string> Calls = new();

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != "GetStates") { Calls.Add(method.Name); return null; }
            args![0] = Calls.Any() ? NiExecRunStates.ExecRunState_Stopped : NiExecRunStates.ExecRunState_Running;
            args[1] = NiExecTermStates.ExecTermState_Normal;
            return null;
        }
    }
}
