using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetControlServer.Codes;
using DuetControlServer.Codes.Handlers;
using DuetControlServer.Files;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using UnitTests.FakeFirmware;
using FirmwareRequest = DuetControlServer.Link.Protocol.FirmwareRequests.Request;
using SbcRequest = DuetControlServer.Link.Protocol.SbcRequests.Request;
using Code = DuetControlServer.Commands.Code;

namespace UnitTests.Fuzz;

/// <summary>
/// Minimal repros of the findings FZ1 to FZ10 of the job lifecycle fuzz (<see cref="JobLifecycleFuzz"/>), section "Found by the job lifecycle fuzz
/// (U7, 2026-12-01)" of design/open-findings.md. Each test expects the behaviour that the finding misses and fails while the finding is open; all
/// of them deterministically except the one of FZ7, see there. The fuzz excludes the sequences of each open finding, see the FZ comments in
/// <see cref="JobLifecycleRun"/>
/// </summary>
/// <remarks>
/// RRF references are to the RRF fork at 00da63feb, the pin of firmware/RepRapFirmware. The job files stop at gates: G4 P&lt;n&gt; does not complete
/// until the test has released gate n, as in the fuzz
/// </remarks>
[TestFixture]
public class JobLifecycleFindings
{
    private const string JobFile = "job.g";

    private FakeFirmwareHost? _host;
    private JobInvariants? _invariants;
    private readonly object _gateLock = new();
    private int _released;

    private FakeFirmwareHost Host => _host!;

    private FakeFirmware.FakeFirmware Firmware => Host.Firmware;

    private JobInvariants Invariants => _invariants!;

    private JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

    [TearDown]
    public async Task TearDown()
    {
        Release(int.MaxValue);
        if (_host is not null)
        {
            if (Firmware.IsHoldingObjectModelReplies)
            {
                Firmware.ReleaseObjectModelReplies();
            }
            await _host.DisposeAsync();
            _host = null;
        }
        _invariants = null;
        _released = 0;
    }

    /// <summary>
    /// The M-code handler of DCS, which completes a task when its ProcessAsync has returned for the first code that matches
    /// </summary>
    private sealed class SignallingCodeHandler(ICodeHandler handler, Func<Code, bool> match, TaskCompletionSource processed) : ICodeHandler
    {
        public async ValueTask<Message?> ProcessAsync(Code code, CancellationToken cancellationToken)
        {
            Message? result = await handler.ProcessAsync(code, cancellationToken);
            if (match(code))
            {
                processed.TrySetResult();
            }
            return result;
        }

        public ValueTask CodeExecutedAsync(Code code, CancellationToken cancellationToken) => handler.CodeExecutedAsync(code, cancellationToken);
    }

    /// <summary>
    /// Start a host that emulates printing, write the job file and start it with M32 from HTTP, and wait until the job is at its first gate
    /// </summary>
    private async Task StartJobAsync(string job, bool homed = false, Action<IServiceCollection>? configureServices = null)
    {
        _host = await FakeFirmwareHost.StartAsync(configureFirmware: firmware => firmware.EmulatePrinting = true, configureServices: configureServices);
        _invariants = JobInvariants.Attach(Host);
        Firmware.OnCode("G4", code =>
        {
            int gate = (code.GetParameter('P') is { } parameter) ? (int)parameter : 0;
            lock (_gateLock)
            {
                return (gate > _released) ? FakeReply.NotFinished : FakeReply.Ok();
            }
        });
        if (homed)
        {
            await Host.ExecuteAsync("G1 H1 X0 Y0 Z0");
        }
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", JobFile), job);
        Assert.That(await Host.ExecuteAsync($"M32 \"{JobFile}\""), Does.StartWith($"File {JobFile} selected for printing"));
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.File)?.Text == "G4 P1", FakeFirmwareHost.DefaultTimeout), Is.True,
            "The job did not reach its first gate");
    }

    /// <summary>
    /// Let the job pass all gates up to the given one
    /// </summary>
    private void Release(int gate)
    {
        lock (_gateLock)
        {
            _released = gate;
        }
    }

    /// <summary>
    /// Hold DSF's update cycle: the replies to the "global" key are held and its sequence number changes, so DSF asks for it in its next cycle
    /// </summary>
    private void HoldUpdateCycle()
    {
        Firmware.HoldObjectModelReplies("global");
        Firmware.ObjectModel.IncrementSeq("global");
        Assert.That(Firmware.WaitUntil(firmware => firmware.HeldObjectModelRequests > 0, FakeFirmwareHost.DefaultTimeout), Is.True, "DSF did not ask for the held key");
    }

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
    /// Pause the job with M25 from HTTP and wait until DSF and RRF have it paused
    /// </summary>
    private async Task PauseAsync()
    {
        Assert.That(await Host.ExecuteAsync("M25"), Does.StartWith("Printing paused at"));
        Assert.That(await WaitForAsync(() => Jobs.IsPaused && Firmware.PauseState == FakePauseState.Paused), Is.True, "The job did not pause");
        await Invariants.AssertStepAsync("M25");
    }

    /// <summary>
    /// FZ1: the Executed handler of M24 from a channel other than File waits for an update before it resumes the job in DSF
    /// (MCodeHandler.cs:1534-1560), while RRF has resumed the print already (GCodes2.cpp:1258-1277, GCodes4.cpp:614-753). An M0 from another channel
    /// in that window finds DSF's job paused and cancels it (MCodeHandler.cs:106-163), but RRF refuses the M0 because the print is no longer paused
    /// (GCodes2.cpp:835-869). RRF then prints on with no job in DSF, the same end state as ST1. Now the M0 handler also checks RRF's status for a paused
    /// job, as RRF does (GCodes2.cpp:835-836), and refuses the M0. The other case of FZ1, a pause that the handler's resume undoes, lies inside the
    /// handler and has no deterministic repro; ReplayJobLifecycle with the input of seed 4, iteration 45 shows it
    /// </summary>
    [Test]
    public async Task M0RightAfterTheResumeKeepsTheJob()
    {
        await StartJobAsync("G1 X1\nG4 P1\nG1 X2\n");
        await PauseAsync();

        // M24 from HTTP: RRF resumes, DSF's Executed handler waits for the held update cycle with the job still paused
        HoldUpdateCycle();
        Task<string> m24 = Host.StartCode("M24");
        Assert.That(await WaitForAsync(() => Firmware.PauseState == FakePauseState.NotPaused), Is.True, "RRF did not resume the print");
        Assert.That(Jobs.IsPaused, Is.True, "DSF resumed the job before its update cycle went on, the window of FZ1 is closed");

        // M0 from Telnet while DSF still has the job paused. The handler now waits for the held update cycle and then finds RRF printing. Without
        // the check it cancels the job at once, so give it time to do that before the cycle goes on; the outcome with the check does not depend on it
        Task<string> m0 = Host.StartCode("M0", CodeChannel.Telnet);
        await Task.WhenAny(m0, Task.Delay(TimeSpan.FromSeconds(1)));
        Firmware.ReleaseObjectModelReplies();
        Assert.That(await m0.WaitAsync(FakeFirmwareHost.DefaultTimeout), Does.Contain("Pause the print before attempting to cancel it"));
        Assert.That(await m24.WaitAsync(FakeFirmwareHost.DefaultTimeout), Is.EqualTo("Printing resumed\n"));

        // RRF prints on, so DSF must still have the job (I1)
        await Invariants.AssertStepAsync("M0 that RRF refused after the resume");
        Release(int.MaxValue);
        await Invariants.AssertEndAsync(JobFile);
    }

    /// <summary>
    /// FZ2: at the end of the file DSF waits for an M400 and one update cycle and then counts the job as finished unless it has been told about a
    /// pause (JobProcessor.cs:627-663, :677-739). RRF reports a pause only after pause.g (GCodes4.cpp:584-599, :2033-2042), so an M25 from another
    /// channel that RRF takes after the M400 is still pausing when that update cycle ends. DSF sends PrintStopped and deselects the job
    /// (JobProcessor.cs:896-912); RRF only marks the print file finished, which a paused print does not act on (SbcInterface.cpp:584-613,
    /// GCodes.cpp:680-690), and ends up paused with a print that DSF has deselected. M24 is then refused by DSF (MCodeHandler.cs:297-316), where
    /// RRF alone would resume the print and end it (GCodes.cpp:778-806). Fixed: DSF waits while RRF reports pausing (JobProcessor.DoFilePrint)
    /// </summary>
    [Test]
    public async Task PauseAtTheEndOfTheJobCanBeResumed()
    {
        await StartJobAsync("G1 X1\nG4 P1\nG1 X2\n", homed: true);
        Host.WriteMacro("pause.g", "G4 P9\n");

        // Hold the update cycle that DSF waits for after the final M400 (JobProcessor.cs:648)
        HoldUpdateCycle();
        Release(1);
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.File).Any(code => code.Text == "M400"), FakeFirmwareHost.DefaultTimeout), Is.True,
            "DSF did not wait for the moves at the end of the file");

        // M25 from HTTP after the M400: RRF is pausing and runs pause.g, which stops at gate 9
        Task<string> m25 = Host.StartCode("M25");
        Assert.That(Firmware.WaitUntil(firmware => firmware.PauseState == FakePauseState.Pausing && firmware.GetCurrentCode(CodeChannel.HTTP)?.Text == "G4 P9",
            FakeFirmwareHost.DefaultTimeout), Is.True, "RRF did not run pause.g");

        // The update cycle ends while RRF is still pausing. Without the fix DSF counts the job as finished then and sends PrintStopped
        Firmware.ReleaseObjectModelReplies();
        await Host.Model.WaitForFullUpdateAsync().WaitAsync(FakeFirmwareHost.DefaultTimeout);
        await Host.Model.WaitForFullUpdateAsync().WaitAsync(FakeFirmwareHost.DefaultTimeout);
        Assert.That(Firmware.GetReceivedRequests().Any(request => request.Request == SbcRequest.PrintStopped), Is.False, "DSF ended the job while RRF was pausing");

        // pause.g ends, RRF is paused
        Release(9);
        Assert.That(await m25.WaitAsync(FakeFirmwareHost.DefaultTimeout), Does.StartWith("Printing paused at"));
        Assert.That(await WaitForAsync(() => Firmware.PauseState == FakePauseState.Paused), Is.True, "RRF did not pause");

        // RRF is paused, so DSF must keep the job paused (I2), and M24 must resume it
        await Invariants.AssertStepAsync("M25 after the final M400");
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("Printing resumed\n"));
        await Invariants.AssertEndAsync(JobFile);
    }

    /// <summary>
    /// FZ3: a link reset cancels the codes of every channel (Processor.cs:1894-1939). A code that is in a handler then, here the Executed handler of
    /// M24 waiting for an update (MCodeHandler.cs:1551), ends with an OperationCanceledException, which PipelineStackItem logs as "Failed to process
    /// code in stage Executed" at level Error (PipelineStackItem.cs:84-88). The same entry stood in the journal of ST1. Codes that are cancelled
    /// before their stage are dropped without a log entry (PipelineStackItem.cs:75-79)
    /// </summary>
    [Test, Explicit("FZ3: a link reset during the Executed handler of M24 logs \"Failed to process code in stage Executed\" at level Error")]
    public async Task LinkResetDuringTheExecutedHandlerOfM24LogsNoError()
    {
        await StartJobAsync("G1 X1\nG4 P1\nG1 X2\n");
        await PauseAsync();

        HoldUpdateCycle();
        Task<string> m24 = Host.StartCode("M24");
        Assert.That(await WaitForAsync(() => Firmware.PauseState == FakePauseState.NotPaused), Is.True, "RRF did not resume the print");

        Firmware.SimulateReset();
        try
        {
            await m24.WaitAsync(FakeFirmwareHost.DefaultTimeout);
        }
        catch (OperationCanceledException)
        {
            // the reset cancels the code
        }
        Firmware.ReleaseObjectModelReplies();
        await Host.Model.WaitForFullUpdateAsync().WaitAsync(FakeFirmwareHost.DefaultTimeout);

        Assert.That((await Invariants.CheckEndAsync(null)).Where(violation => violation.Invariant == "I4").Select(violation => violation.Message), Is.Empty);
    }

    /// <summary>
    /// FZ4 (RRF, not DSF): an M25 from another channel while the job file runs a macro is deferred until that macro ends (GCodes2.cpp:1390-1397), and the
    /// M25 waits in doingDeferredPause (GCodes4.cpp:551-556). The default pause of an event (no filament-error.g) does not wait: it pauses at once
    /// (GCodes4.cpp:1988-2003) and pops the macro of the job file when no move is in flight (GCodes.cpp:1295-1316), but leaves the deferred pause
    /// pending. After the resume the job file is not in a macro, so it is not run while the deferred pause is pending (GCodes.cpp:680-690), and it
    /// takes that pause only when it ends a code or a macro (GCodes.cpp:825, :1413-1419, GCodes4.cpp:2029). The print stalls and the M25 never
    /// completes. The fake firmware follows these lines
    /// </summary>
    [Test, Explicit("FZ4 (RRF): an event pause while an M25 is deferred stalls the job after the resume and the M25 never completes")]
    public async Task EventPauseWhileAPauseIsDeferredDoesNotStallTheJob()
    {
        await StartJobAsync("G1 X1\nG4 P1\nM98 P\"fz4.g\"\nG1 X2\n");
        Host.WriteMacro("fz4.g", "G1 Y1\nG4 P2\nG1 Y2\n");
        Release(1);
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.File)?.Text == "G4 P2", FakeFirmwareHost.DefaultTimeout), Is.True,
            "The job did not reach the gate of its macro");

        // M25 from HTTP is deferred, then the default pause of a filament error pauses the print
        Task<string> m25 = Host.StartCode("M25");
        Assert.That(Firmware.WaitUntil(firmware => firmware.IsDeferredPausePending, FakeFirmwareHost.DefaultTimeout), Is.True, "RRF did not defer the M25");
        System.IO.File.Delete(Path.Combine(Host.BaseDirectory, "sys", "filament-error.g"));
        Assert.That(Firmware.RaiseEvent(FakeEventType.FilamentError, 0, 3), Is.True);
        Assert.That(await WaitForAsync(() => Firmware.PauseState == FakePauseState.Paused && Firmware.QueuedEventCount == 0), Is.True, "The event did not pause the print");

        // Resume from USB, because HTTP waits for the deferred pause. The job file runs its macro again, ends it and takes the deferred pause
        Assert.That(await Host.ExecuteAsync("M24", CodeChannel.USB), Is.EqualTo("Printing resumed\n"));
        Release(int.MaxValue);
        Assert.That(await Task.WhenAny(m25, Task.Delay(FakeFirmwareHost.DefaultTimeout)), Is.SameAs(m25),
            $"The deferred M25 did not complete after the resume. RRF {Firmware.PauseState}, deferred pause pending {Firmware.IsDeferredPausePending}, File {string.Join(", ", Firmware.GetBusyReasons(CodeChannel.File))}");
        Assert.That(await WaitForAsync(() => Firmware.PauseState == FakePauseState.Paused), Is.True, "The job file did not take the deferred pause");
        Assert.That(await Host.ExecuteAsync("M24", CodeChannel.USB), Is.EqualTo("Printing resumed\n"));
        await Invariants.AssertEndAsync(JobFile);
    }

    /// <summary>
    /// FZ5: <c>abort</c> in a macro makes DSF abort all files of the channel (KeywordHandler.cs:168-171, LinkInterface.cs:565-574). It also cancelled
    /// the codes that other requests had queued at the base level of the channel behind the code that started the macro, and their clients got an
    /// empty reply. RRF aborts only the files of the channel (GCodes.cpp:3708-3724, GCodeBuffer.cpp:1207-1232) and then runs the next code of the
    /// channel; the wiki says that abort terminates "all nested macros and the current print file (if any)"
    /// (User_manual/Reference/Gcode_meta_commands.md:19-23). Now DSF cancels only what it has sent on the channel, which RRF drops on InvalidateChannel,
    /// and sends the queued codes in the new epoch. The job waits at gate 3, so that the release of the macro's gate 2 does not end it
    /// </summary>
    [Test]
    public async Task AbortInAMacroKeepsTheCodesOfOtherRequests()
    {
        await StartJobAsync("G1 X1\nG4 P1\nG4 P3\nG1 X2\n");
        Host.WriteMacro("fz5.g", "G4 P2\nabort \"fz5\"\n");

        // A macro on HTTP waits at gate 2, an M25 from another request queues behind it
        Task<string> macro = Host.StartCode("M98 P\"fz5.g\"");
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.HTTP)?.Text == "G4 P2", FakeFirmwareHost.DefaultTimeout), Is.True,
            "The macro did not reach its gate");
        Task<string> m25 = Host.StartCode("M25");
        await Task.Delay(100);
        Assert.That(m25.IsCompleted, Is.False, "M25 did not queue behind the macro");

        // The abort ends the macro. The M25 is not part of it, so RRF runs it next and pauses the print
        Release(2);
        await macro.WaitAsync(FakeFirmwareHost.DefaultTimeout);
        Assert.That(await m25.WaitAsync(FakeFirmwareHost.DefaultTimeout), Does.StartWith("Printing paused at"), "The M25 queued behind the macro was cancelled");
        Assert.That(await WaitForAsync(() => Jobs.IsPaused && Firmware.PauseState == FakePauseState.Paused), Is.True, "The job did not pause");
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("Printing resumed\n"));
        Release(int.MaxValue);
        await Invariants.AssertEndAsync(JobFile);
    }

    /// <summary>
    /// FZ5 with a code of another request that DSF sent together with the code that started the macro: DSF suspends it at the base level when RRF
    /// asks for the macro (Processor.Push, Processor.cs:327-355) and sends it again when the macro has ended. The abort keeps it as well, and DSF sends
    /// it in the new epoch, after RRF has dropped what DSF sent before. The transfers are held until both codes wait at the base level of HTTP, so that
    /// they go out together
    /// </summary>
    [Test]
    public async Task AbortInAMacroSendsTheSuspendedCodesOfOtherRequestsAgain()
    {
        await StartJobAsync("G1 X1\nG4 P1\nG4 P3\nG1 X2\n");
        Host.WriteMacro("fz5.g", "G4 P2\nabort \"fz5\"\n");
        DuetControlServer.Link.Channel.Processor http = Host.Services.GetRequiredService<DuetControlServer.Link.Channel.Manager>()[CodeChannel.HTTP];

        Firmware.HoldTransfers();
        Assert.That(Firmware.WaitUntil(firmware => firmware.IsTransferHeld, FakeFirmwareHost.DefaultTimeout), Is.True, "The transfers were not held");
        Task<string> macro = Host.StartCode("M98 P\"fz5.g\"");
        Assert.That(await WaitForBaseLevelAsync(http, level => level.PendingCodes.Reader.Count == 1), Is.True, "The M98 did not wait at the base level");
        Task<string> m25 = Host.StartCode("M25");
        Assert.That(await WaitForBaseLevelAsync(http, level => level.PendingCodes.Reader.Count == 2), Is.True, "The M25 did not wait at the base level");
        Firmware.ReleaseTransfers();

        // RRF asks for the macro, which waits at gate 2, and DSF suspends the M25
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.HTTP)?.Text == "G4 P2", FakeFirmwareHost.DefaultTimeout), Is.True,
            "The macro did not reach its gate");
        Assert.That(await WaitForBaseLevelAsync(http, level => level.SuspendedCodes.Any(code => code.ToString() == "M25")), Is.True,
            "The M25 was not suspended when the macro started");

        // The abort ends the macro, and RRF runs the M25 once
        Release(2);
        await macro.WaitAsync(FakeFirmwareHost.DefaultTimeout);
        Assert.That(await m25.WaitAsync(FakeFirmwareHost.DefaultTimeout), Does.StartWith("Printing paused at"), "The suspended M25 was cancelled");
        Assert.That(Firmware.GetExecutedCodes(CodeChannel.HTTP).Count(code => code.Text == "M25"), Is.EqualTo(1), "RRF did not run the M25 once");
        Assert.That(await WaitForAsync(() => Jobs.IsPaused && Firmware.PauseState == FakePauseState.Paused), Is.True, "The job did not pause");
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("Printing resumed\n"));
        Release(int.MaxValue);
        await Invariants.AssertEndAsync(JobFile);
    }

    /// <summary>
    /// FZ5, the other caller: the InvalidateChannel command invalidates "all pending codes and files on a given channel" (DuetAPI
    /// Commands/Generic/InvalidateChannel.cs), so unlike abort it still cancels the codes that other requests have queued at the base level
    /// </summary>
    [Test]
    public async Task InvalidateChannelCancelsTheCodesOfOtherRequests()
    {
        await StartJobAsync("G1 X1\nG4 P1\nG4 P3\nG1 X2\n");
        Host.WriteMacro("fz5.g", "G4 P2\n");

        Task<string> macro = Host.StartCode("M98 P\"fz5.g\"");
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.HTTP)?.Text == "G4 P2", FakeFirmwareHost.DefaultTimeout), Is.True,
            "The macro did not reach its gate");
        Task<string> m25 = Host.StartCode("M25");
        await Task.Delay(100);
        Assert.That(m25.IsCompleted, Is.False, "M25 did not queue behind the macro");

        DuetControlServer.Commands.InvalidateChannel command = Host.Services.GetRequiredService<DuetControlServer.Commands.CommandFactory>().Create<DuetControlServer.Commands.InvalidateChannel>();
        command.Channel = CodeChannel.HTTP;
        await command.ExecuteAsync().WaitAsync(FakeFirmwareHost.DefaultTimeout);

        Assert.That(await m25.WaitAsync(FakeFirmwareHost.DefaultTimeout), Is.Empty, "The M25 was not cancelled");
        await macro.WaitAsync(FakeFirmwareHost.DefaultTimeout);
        Assert.That(Firmware.GetReceivedCodes(CodeChannel.HTTP).Any(code => code.Text == "M25"), Is.False, "DSF sent the M25");
        Assert.That(Jobs.IsPaused, Is.False, "The job paused");
        Release(int.MaxValue);
        await Invariants.AssertEndAsync(JobFile);
    }

    /// <summary>
    /// Wait until the base level of a channel matches, checked under the lock of the channel
    /// </summary>
    private static async Task<bool> WaitForBaseLevelAsync(DuetControlServer.Link.Channel.Processor channel, Func<DuetControlServer.Link.Channel.StackState, bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + FakeFirmwareHost.DefaultTimeout;
        while (true)
        {
            using (await channel.LockAsync())
            {
                if (condition(channel.BaseState))
                {
                    return true;
                }
            }
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }
            await Task.Delay(5);
        }
    }

    /// <summary>
    /// FZ6: an M0 right after a macro of the job, when RRF takes the deferred pause of an M226 in that macro first (GCodes2.cpp:1341-1349,
    /// GCodes.cpp:1413-1419). pause.g runs on File, so the M0 handler waits until RRF has closed pause.g, and RRF reports the pause in its next spin of
    /// File (GCodes.cpp:806-828, :656-659, GCodes4.cpp:584-599), dropping the M0 with the other File codes in flight (GCodes4.cpp:2033-2042,
    /// SbcInterface.cpp:1661-1670). DSF used to cancel the job in the handler, so after the resume it rewound a closed file and ended the job without the
    /// M0 (I3). Now the job follows the M0 once RRF has executed it (MCodeHandler.CodeExecutedAsync), and the job file sends the dropped M0 again after
    /// the resume. The fake firmware sends the close and the pause in one transfer, where the handler and DSF's handling of PrintPaused race;
    /// BreakAfterMacroFileClosed puts PrintPaused into a later transfer, as RRF's SBC task can, and holds it until the M0 handler has returned
    /// </summary>
    [Test]
    public async Task M0AfterAMacroWithAnM226RunsInRrf()
    {
        const string job = "G1 X1\nG4 P1\nM98 P\"fz6.g\"\nM0\nG1 X2\n";
        TaskCompletionSource m0Processed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await StartJobAsync(job, homed: true, services => services.AddKeyedSingleton<ICodeHandler>(Keys.MCodes, (provider, _) => new SignallingCodeHandler(
            ActivatorUtilities.CreateInstance<MCodeHandler>(provider), code => code.Channel == CodeChannel.File && code.Type == CodeType.MCode && code.MajorNumber == 0, m0Processed)));
        Host.WriteMacro("fz6.g", "G1 Y1\nM226\nG1 Y2\n");
        Host.WriteMacro("pause.g", "G4 P9\n");

        // The M226 in the macro is deferred, RRF takes the pause when the macro has ended and runs pause.g, which stops at gate 9
        Release(1);
        Assert.That(Firmware.WaitUntil(firmware => firmware.PauseState == FakePauseState.Pausing && firmware.GetCurrentCode(CodeChannel.File)?.Text == "G4 P9",
            FakeFirmwareHost.DefaultTimeout), Is.True, "RRF did not run pause.g");

        // pause.g ends. DSF waits with the M0 until pause.g has been closed (MCodeHandler.cs:97), and RRF reports the pause in its next spin of File
        // (GCodes.cpp:806-828, :656-659, GCodes4.cpp:584-599). Its SBC task can exchange data in between, so that the close reaches DSF first; the
        // fake firmware stops there and holds the transfers until the M0 handler of DSF has returned
        Firmware.BreakAfterMacroFileClosed(CodeChannel.File);
        Release(9);
        Assert.That(await Task.WhenAny(m0Processed.Task, Task.Delay(FakeFirmwareHost.DefaultTimeout)), Is.SameAs(m0Processed.Task),
            "The M0 handler of DSF did not return when pause.g had been closed");
        Firmware.ReleaseTransfers();
        Assert.That(await WaitForAsync(() => Jobs.IsPaused && Firmware.PauseState == FakePauseState.Paused), Is.True, "The job did not take the pause of its macro");
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("Printing resumed\n"));

        // The job goes on with the M0, which ends it normally in RRF and DSF
        await Invariants.AssertEndStoppedByCodeAsync(JobFile, job.IndexOf("M0", StringComparison.Ordinal));
    }

    /// <summary>
    /// FZ7 (RRF, DSF follows): a pause sequence leaves its state on the frame below pause.g (GCodes4.cpp:558-567). When the connection to the SBC is
    /// lost, RRF stops the print (SbcInterface.cpp:294-305, :1898-1949, GCodes.cpp:575-578, :1153-1167, :3708-3724), but the abort cannot pop that frame when it
    /// is the base frame of File, as for an M226 of the job file (GCodeBuffer.cpp:1207-1232), and AbortStateMachine leaves the pausing state alone
    /// (GCodes4.cpp:2048-2100). So File finishes the pause after the stop and RRF reports it (GCodes4.cpp:584-599, :2033-2042), which nothing clears
    /// (SbcInterface.cpp:1813-1819, :2118-2123). DSF has aborted the job for the lost connection, takes the pause (LinkService.cs:1021-1047,
    /// JobProcessor.cs:1040-1056) and then waits for a resume of the aborted job (JobProcessor.cs:690-720): the job stays selected and paused while
    /// RRF has no print. The fake firmware follows these lines.
    /// Not deterministic: the pause reaches DSF in the first transfer after the reset, and DSF keeps the job only when it handles it before its print
    /// task has ended the aborted job (JobProcessor.cs:632-752). Both take the job lock after DSF's own abort (LinkService.cs:1742-1745), and the
    /// print task wakes in that abort, so the test cannot hold one back without the other. It failed in 1 of 31 runs on an idle machine, the fuzz
    /// sequence of seed 3, iteration 131 in 7 to 27 of 40 runs with other test processes running
    /// </summary>
    [Test, Explicit("FZ7 (RRF): after a connection lost while pause.g of an M226 runs, RRF reports the pause of the stopped print and DSF keeps the job")]
    public async Task LostConnectionWhilePauseGRunsEndsTheJob()
    {
        await StartJobAsync("G1 X1\nG4 P1\nM226\nG1 X2\n", homed: true);
        Host.WriteMacro("pause.g", "G4 P9\n");

        // The M226 runs pause.g on File, which stops at gate 9. Then DSF ends the connection
        Release(1);
        Assert.That(Firmware.WaitUntil(firmware => firmware.PauseState == FakePauseState.Pausing && firmware.GetCurrentCode(CodeChannel.File)?.Text == "G4 P9",
            FakeFirmwareHost.DefaultTimeout), Is.True, "RRF did not run pause.g");
        Firmware.SimulateDsfConnectionEnd();
        await Host.Model.WaitForFullUpdateAsync().WaitAsync(FakeFirmwareHost.DefaultTimeout);

        // RRF has stopped the print, so DSF must have ended the job
        Assert.That(Firmware.WaitUntil(firmware => !firmware.IsPrinting, FakeFirmwareHost.DefaultTimeout), Is.True, "RRF did not stop the print");
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True,
            $"DSF kept the job after the lost connection: paused {Jobs.IsPaused}, aborted {Jobs.IsAborted}; RRF {Firmware.PauseState}, printing {Firmware.IsPrinting}");
    }

    /// <summary>
    /// FZ8: when an abort ends pause.g, DSF completes the code that started the macro once the aborted macro has finished (Processor.cs:972-1004), here
    /// the M25 from HTTP, with an empty reply. RRF keeps that M25 on the base frame of the channel, which the abort does not pop (GCodeBuffer.cpp:1207-1225,
    /// SbcInterface.cpp:1980-1983), finishes its pause sequence and replies "Printing paused at" (GCodes4.cpp:584-599), which DSF then logs as a message.
    /// The wiki: abort terminates "all nested macros and the current print file (if any)" (User_manual/Reference/Gcode_meta_commands.md:19-23)
    /// </summary>
    [Test, Explicit("FZ8: when abort ends pause.g, DSF completes the M25 that started it with an empty reply")]
    public async Task M25WhosePauseGAbortsGetsThePauseReply()
    {
        await StartJobAsync("G1 X1\nG4 P1\nG1 X2\n", homed: true);
        Host.WriteMacro("pause.g", "M118 S\"pause.g\"\nabort \"fz8\"\n");

        Assert.That(await Host.ExecuteAsync("M25"), Does.StartWith("Printing paused at"), "The M25 did not get RRF's reply");
        Assert.That(await WaitForAsync(() => Jobs.IsPaused && Firmware.PauseState == FakePauseState.Paused), Is.True, "The job did not pause");
        Release(int.MaxValue);
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("Printing resumed\n"));
        await Invariants.AssertEndAsync(JobFile);
    }

    /// <summary>
    /// FZ9: RRF's M32 waits for the moves to stop first (DoSync, GCodes2.cpp:1159-1224), and a pause meanwhile drops it with the other File codes in
    /// flight and reports its position (GCodes.cpp:1243-1410). DSF used to act on the M32 in its handler: it closed the job file and kept the chained
    /// file pending, which Resume then started whether RRF had executed the M32 or not, so DSF went on with the chained file while RRF never ran the M32
    /// and its StartPrinting (GCodes.cpp:4017-4090). Now the job selects the chained file once RRF has executed the M32 (MCodeHandler.CodeExecutedAsync),
    /// and the job file sends the dropped M32 again after the resume. The same as FZ6 for M0. The test holds the M32 in RRF, as DoSync does, until RRF
    /// has paused. Failed with "RRF never completed the M32 of the job file" before the fix
    /// </summary>
    [Test]
    public async Task M32DroppedByAPauseRunsInRrfAfterTheResume()
    {
        const string job = "G1 X1\nG4 P1\nM32 \"fz9.g\"\nG1 X2\n";
        await StartJobAsync(job);
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", "fz9.g"), "G1 Y1\nG1 Y2\n");
        bool holdM32 = true;
        Firmware.OnCode("M32", _ => Volatile.Read(ref holdM32) ? FakeReply.NotFinished : null);

        Release(1);
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.File)?.Text.StartsWith("M32", StringComparison.Ordinal) == true,
            FakeFirmwareHost.DefaultTimeout), Is.True, "The M32 did not reach RRF");
        await PauseAsync();
        Volatile.Write(ref holdM32, false);
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("Printing resumed\n"));

        // RRF runs the M32 after the resume and replies to it (FakeGCodesPrinting.SelectFileToPrint, GCodes2.cpp:1159-1224), and the print goes on with
        // fz9.g. The fake counts the dropped M32 as executed, because it had started (FakeCode.ExecutedTimestamp), so I3 alone does not see it
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "The print did not end");
        Assert.That(Firmware.GetSentPackets().Any(packet => packet.Request == FirmwareRequest.Message && packet.Text.StartsWith("File fz9.g selected for printing", StringComparison.Ordinal)),
            Is.True, "RRF never completed the M32 of the job file, but DSF went on with fz9.g");
        IReadOnlyList<JobInvariantViolation> violations = await Invariants.CheckEndChainedAsync(JobFile, job.IndexOf("M32", StringComparison.Ordinal), "fz9.g");
        Assert.That(violations, Is.Empty, string.Join("\n", violations));
    }

    /// <summary>
    /// FZ10, fixed in RRF by upstream 98f07e791, which the fake firmware follows: StartPrinting sets the position of the binary parser to the start of the
    /// new print (GCodes.cpp:4083-4085 at RRF 2943dcaab). Before, StartNewFile left the position of the M32 in the old file there (GCodeBuffer.cpp:422-430
    /// at 00da63feb), a pause before RRF had started the first code of the chained file reported it, and DSF rewound the chained file to that byte. DSF
    /// holds the first code of the chained file until RRF has paused. Fails without the fake following 98f07e791: the pause reports the byte of the M32,
    /// which is past the end of the chained file, and DSF ends the print without its codes
    /// </summary>
    [Test]
    public async Task PauseBeforeTheFirstCodeOfAChainedFileResumesItFromItsStart()
    {
        TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously), release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        const string job = "G1 X1\nG4 P1\nM32 \"fz10.g\"\n";
        await StartJobAsync(job, configureServices: services => services.AddKeyedSingleton<ICodeHandler>(Keys.GCodes, (provider, _) => new HoldingCodeHandler(
            ActivatorUtilities.CreateInstance<GCodeHandler>(provider), code => code.Channel == CodeChannel.File && code.ToString() == "G1 Y1", held, release.Task)));
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", "fz10.g"), "G1 Y1\nG1 Y2\n");

        Release(1);
        Assert.That(await Task.WhenAny(held.Task, Task.Delay(FakeFirmwareHost.DefaultTimeout)), Is.SameAs(held.Task), "DSF did not start the chained file");
        await PauseAsync();
        Assert.That(Firmware.GetSentPackets().Single(packet => packet.Request == FirmwareRequest.PrintPaused).FilePosition, Is.EqualTo(0u),
            "The pause did not report the start of the chained file");

        release.SetResult();
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("Printing resumed\n"));
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "The print did not end");
        IReadOnlyList<JobInvariantViolation> violations = await Invariants.CheckEndChainedAsync(JobFile, job.IndexOf("M32", StringComparison.Ordinal), "fz10.g");
        Assert.That(violations, Is.Empty, string.Join("\n", violations));
    }
}
