using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetControlServer.Codes;
using DuetControlServer.Codes.Handlers;
using DuetControlServer.Codes.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using UnitTests.FakeFirmware;
using Code = DuetControlServer.Commands.Code;

namespace UnitTests.Codes;

/// <summary>
/// CM3 of design/open-findings.md: RRF keeps the commanded motion system of M596 per stack frame. M596 sets the one of the frame that runs it
/// (RRF src/GCodes/GCodes5.cpp:125-143, GCodeBuffer.h:176, GCodeMachineState.h:293), a pushed frame copies it (GCodeMachineState.cpp:67), and the
/// frame of a macro ends with the macro, so its caller keeps its own (M99, GCodes.cpp:3894-3903). DSF handles an executed M596 in the Executed stage,
/// after RRF has gone on. Until the fix the handler set the level that was on top then (MCodeHandler.cs:1631-1637, ChannelProcessor.cs:107-114 at
/// aa8765f73), which is the caller once the macro has returned, or a macro that the code after the M596 has called.
/// </summary>
/// <remarks>
/// The tests hold the Executed handler of M596 until the stack of the channel has the shape under test, the order that an M99 or M98 right after the
/// M596 gives when its reply and the request for the next stack level come close together. They read the motion system that DSF uses for the
/// current level (<see cref="Firmware.CommandedQueue"/>, read by ChannelProcessor.IsExecuting). RRF references are to the RRF fork at 00da63feb,
/// the pin of firmware/RepRapFirmware.
/// </remarks>
[TestFixture]
public class CommandedQueuePerStackLevel
{
    private FakeFirmwareHost? _host;
    private TaskCompletionSource _release = new(), _entered = new(), _handled = new();
    private HashSet<string> _releasedDwells = [];

    private FakeFirmwareHost Host => _host!;

    [SetUp]
    public void SetUp()
    {
        _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _releasedDwells = [];
    }

    [TearDown]
    public async Task TearDown()
    {
        _release.TrySetResult();
        lock (_releasedDwells)
        {
            _releasedDwells.Add("*");
        }
        if (_host is not null)
        {
            await _host.DisposeAsync();
            _host = null;
        }
    }

    /// <summary>
    /// Number of stack levels of a channel and the commanded motion system of its current level, as DSF uses it
    /// </summary>
    /// <param name="services">Services of DCS</param>
    /// <param name="channel">Code channel</param>
    /// <returns>Number of levels and commanded motion system of the current level</returns>
    internal static (int Levels, int Current) Of(IServiceProvider services, CodeChannel channel)
    {
        ChannelProcessor processor = services.GetRequiredService<CodeProcessor>().Processors.Value[(int)channel];
        Lazy<PipelineBase[]> pipelines = (Lazy<PipelineBase[]>)typeof(ChannelProcessor).GetField("_pipelines", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(processor)!;
        Firmware firmware = (Firmware)pipelines.Value[(int)PipelineStage.Firmware];
        Stack<PipelineStackItem> stack = (Stack<PipelineStackItem>)typeof(PipelineBase).GetField("_stack", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(firmware)!;
        lock (stack)
        {
            return (stack.Count, firmware.CommandedQueue);
        }
    }

    private (int Levels, int Current) Http => Of(Host.Services, CodeChannel.HTTP);

    /// <summary>
    /// The M-code handler of DCS, which holds the Executed stage of M596 until the test releases it
    /// </summary>
    private sealed class HoldingCodeHandler(ICodeHandler handler, CommandedQueuePerStackLevel test) : ICodeHandler
    {
        public ValueTask<Message?> ProcessAsync(Code code, CancellationToken cancellationToken) => handler.ProcessAsync(code, cancellationToken);

        public async ValueTask CodeExecutedAsync(Code code, CancellationToken cancellationToken)
        {
            bool held = code.Type == CodeType.MCode && code.MajorNumber == 596;
            if (held)
            {
                test._entered.TrySetResult();
                await test._release.Task;
            }
            await handler.CodeExecutedAsync(code, cancellationToken);
            if (held)
            {
                test._handled.TrySetResult();
            }
        }
    }

    private async Task StartHostAsync()
    {
        _host = await FakeFirmwareHost.StartAsync(
            configureServices: services => services.AddKeyedSingleton<ICodeHandler>(Keys.MCodes, (provider, _) => new HoldingCodeHandler(ActivatorUtilities.CreateInstance<MCodeHandler>(provider), this)));

        // Dwells are held until the test releases them, so that a macro stays on the stack
        Host.Firmware.OnCode("G4", code =>
        {
            lock (_releasedDwells)
            {
                return (_releasedDwells.Contains(code.Text) || _releasedDwells.Contains("*")) ? FakeReply.Ok() : FakeReply.NotFinished;
            }
        });
    }

    private void ReleaseDwell(string code)
    {
        lock (_releasedDwells)
        {
            _releasedDwells.Add(code);
        }
    }

    private bool WaitForDwell(string code) => Host.Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.HTTP).Any(item => item.Text == code), FakeFirmwareHost.DefaultTimeout);

    private static async Task<bool> WaitForAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + FakeFirmwareHost.DefaultTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }
            await Task.Delay(5);
        }
        return true;
    }

    /// <summary>
    /// M596 P1 and M99 in a macro: RRF discards the frame of the macro with its motion system, so the caller keeps motion system 0. Before the fix
    /// the late handler set the caller's level to 1
    /// </summary>
    [Test]
    public async Task M596BeforeM99LeavesTheCallerAlone()
    {
        await StartHostAsync();
        Host.WriteMacro("select.g", "M596 P1\nM99\n");

        Task<string> macro = Host.StartCode("M98 P\"select.g\"");
        Assert.That(await Task.WhenAny(_entered.Task, Task.Delay(FakeFirmwareHost.DefaultTimeout)), Is.SameAs(_entered.Task), "M596 did not reach its Executed handler");
        Assert.That(Host.Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.HTTP).Any(code => code.Text == "M99"), FakeFirmwareHost.DefaultTimeout), Is.True, "M99 did not reach the firmware");
        Assert.That(await WaitForAsync(() => Http.Levels == 1), Is.True, "DSF did not pop the level of the macro after M99");

        _release.SetResult();
        await _handled.Task.WaitAsync(FakeFirmwareHost.DefaultTimeout);
        Assert.That(await macro.WaitAsync(FakeFirmwareHost.DefaultTimeout), Does.Not.Contain("Error"));

        Assert.That(Http, Is.EqualTo((1, 0)), "The M596 of the returned macro changed the motion system of its caller");
    }

    /// <summary>
    /// M596 P1 and M98 of a nested macro: RRF copies motion system 1 into the frame of the nested macro (GCodeMachineState.cpp:67), and the outer
    /// macro keeps it when the nested one returns. Only the caller of the outer macro keeps 0. Before the fix the late handler set the level of the
    /// nested macro, so the outer macro went back to 0 when the nested one returned
    /// </summary>
    [Test]
    public async Task M596BeforeANestedMacroReachesBothMacros()
    {
        await StartHostAsync();
        Host.WriteMacro("outer.g", "M596 P1\nM98 P\"inner.g\"\nG4 P2\n");
        Host.WriteMacro("inner.g", "G4 P1\n");

        Task<string> macro = Host.StartCode("M98 P\"outer.g\"");
        Assert.That(await Task.WhenAny(_entered.Task, Task.Delay(FakeFirmwareHost.DefaultTimeout)), Is.SameAs(_entered.Task), "M596 did not reach its Executed handler");
        Assert.That(await WaitForAsync(() => Http.Levels == 3), Is.True, "DSF did not push the level of the nested macro");

        _release.SetResult();
        await _handled.Task.WaitAsync(FakeFirmwareHost.DefaultTimeout);
        Assert.That(Http, Is.EqualTo((3, 1)), "The nested macro does not have the motion system that the outer one selected before the call");

        // The nested macro returns, the outer one waits in its dwell
        Assert.That(WaitForDwell("G4 P1"), Is.True, "The nested macro did not reach its dwell");
        ReleaseDwell("G4 P1");
        Assert.That(WaitForDwell("G4 P2"), Is.True, "The outer macro did not go on after the nested one");
        Assert.That(await WaitForAsync(() => Http.Levels == 2), Is.True, "DSF did not pop the level of the nested macro");
        Assert.That(Http, Is.EqualTo((2, 1)), "The outer macro lost the motion system it selected when the nested macro returned");

        ReleaseDwell("G4 P2");
        Assert.That(await macro.WaitAsync(FakeFirmwareHost.DefaultTimeout), Does.Not.Contain("Error"));
        Assert.That(await WaitForAsync(() => Http.Levels == 1), Is.True, "The stack of HTTP did not go back to its base level");
        Assert.That(Http, Is.EqualTo((1, 0)), "The M596 of the returned macro changed the motion system of its caller");
    }
}
