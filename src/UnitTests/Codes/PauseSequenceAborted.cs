using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetControlServer.Files;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using UnitTests.FakeFirmware;
using SbcRequest = DuetControlServer.Link.Protocol.SbcRequests.Request;

namespace UnitTests.Codes;

/// <summary>
/// PA1 of design/open-findings.md: a pause whose pause.g fails, run against the fake firmware with <see cref="FakeFirmware.FakeFirmware.EmulatePrinting"/>.
/// RRF references are to the pin 00da63feb, DSF line numbers to v3.7-dev 9b0bd8e55
/// </summary>
/// <remarks>
/// <para>
/// M25 from a channel other than File pauses asynchronously: RRF drops the code of File, saves the pause positions for the SBC and sets the state of the
/// latest frame of the M25's channel to pausing1 (GCodes.cpp:1243-1410). The state machine advances that frame to pausing2 and runs pause.g in a new
/// frame on top of it (GCodes4.cpp:558-567). When pause.g has ended, pausing2 sets paused and reportPause (GCodes4.cpp:584-600, eventPausing2 at
/// :602-611), and only then does the SBC task send PrintPaused (GCodes4.cpp:2032-2043, SbcInterface.cpp:1813-1819), which makes DSF pause the job and
/// rewind it to the reported position (LinkService.cs:1021-1060, JobProcessor.cs:1040-1054).
/// </para>
/// <para>
/// DSF aborts all files of the channel when pause.g, or a macro it calls, runs <c>abort</c> (KeywordHandler.cs:168-171) or fails in a meta command or a
/// move on DSF's internal processing stage (ProcessInternally.cs:38-53), and tells RRF with InvalidateChannel (LinkInterface.cs:565-574,
/// Link/Channel/Processor.cs:970-1036, :1144-1160). RRF then runs PauseSequenceAborted, AbortStateMachine and AbortFile(true) on the channel
/// (SbcInterface.cpp:1984-1998). AbortFile pops every file frame but the base one (GCodeBuffer.cpp:1207-1225). So:
/// </para>
/// <list type="bullet">
/// <item>An M25 at the base level of its channel, e.g. from DWC's pause button (DWC JobControlPanel.vue:13), keeps its pausing2 frame, which goes on
/// with its next step (SbcInterface.cpp:1980-1983): RRF reports the pause as usual.</item>
/// <item>An M25 in a macro (an M98 macro from HTTP, filament-error.g of a filament error event) loses its pausing2 frame. PauseSequenceAborted sets
/// paused (GCodes.cpp:3731-3747) but nothing sets reportPause, so DSF never learns of the pause (PA1). The RRF fork fixes this on the branch
/// fix/pause-sequence-aborted-report (77160749c): PauseSequenceAborted reports the pause when the abort discards the pausing2 frame on a channel other
/// than File and File2 (GCodes.cpp:3741-3770 there), and the fake firmware does the same. A pausing2 frame at the base level is not reported there,
/// because it reports the pause itself, so every test checks that RRF asks for one report only.</item>
/// <item>A failure that ends only pause.g leaves the pausing2 frame as well: an error in a condition (DSF aborts that macro alone and tells RRF with
/// MacroCompleted, MacroFile.cs:415-431, :460-474, Processor.cs:1230-1236), M99 and a cancelled message box (RRF aborts the last file,
/// GCodes.cpp:627-648, :3894-3918), or an error that RRF reports for a code parameter (DSF evaluates only expressions with SBC fields itself, Code.cs:266-270,
/// Expressions.cs:189-230, and RRF does not abort a file for an error reply to a code from the SBC, GCodes.cpp:4531-4579).</item>
/// </list>
/// <para>
/// A pause on the File channel is not covered: there DSF aborts the job when it aborts the files of File (Processor.cs:1022-1028).
/// </para>
/// </remarks>
[TestFixture]
public class PauseSequenceAborted
{
    private FakeFirmwareHost? _host;
    private JobInvariants? _invariants;
    private ManualResetEventSlim? _release;

    private FakeFirmwareHost Host => _host!;

    private FakeFirmware.FakeFirmware Firmware => Host.Firmware;

    /// <summary>
    /// Job invariants I1 to I5 (U3 of design/job-path-regression-plan.md)
    /// </summary>
    private JobInvariants Invariants => _invariants!;

    private JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

    private const string JobFile = "job.g";

    /// <summary>
    /// The job. RRF holds the dwell until the test releases it, so the pause hits the job at the dwell
    /// </summary>
    private const string JobContent = "G1 X1\nG4 P10\nG1 X2\nG1 X3\n";

    [TearDown]
    public async Task TearDown()
    {
        _release?.Set();
        if (_host is not null)
        {
            await _host.DisposeAsync();
            _host = null;
        }
        _invariants = null;
        _release?.Dispose();
        _release = null;
    }

    /// <summary>
    /// Origin of the M25
    /// </summary>
    public enum PauseOrigin
    {
        /// <summary>
        /// M25 from HTTP at the base level of the channel
        /// </summary>
        HttpCode,

        /// <summary>
        /// M25 in a macro that HTTP runs with M98
        /// </summary>
        HttpMacro,

        /// <summary>
        /// M25 in filament-error.g, which RRF runs on Autopause for a filament error event (GCodes3.cpp:1605-1631)
        /// </summary>
        EventMacro
    }

    /// <summary>
    /// How pause.g fails
    /// </summary>
    public enum PauseMacroFailure
    {
        /// <summary>
        /// <c>abort</c> in pause.g
        /// </summary>
        Abort,

        /// <summary>
        /// <c>abort</c> in a macro that pause.g calls
        /// </summary>
        AbortInNestedMacro,

        /// <summary>
        /// A meta command whose expression fails in DSF
        /// </summary>
        KeywordExpressionError,

        /// <summary>
        /// A condition whose expression fails in DSF
        /// </summary>
        ConditionError,

        /// <summary>
        /// A code parameter whose expression RRF reports as an error
        /// </summary>
        ParameterExpressionError,

        /// <summary>
        /// A message box that M292 P1 cancels
        /// </summary>
        CancelledBox,

        /// <summary>
        /// M99 in pause.g
        /// </summary>
        EarlyReturn
    }

    private static string PauseMacro(PauseMacroFailure failure) => "M118 S\"pause\"\n" + failure switch
    {
        PauseMacroFailure.Abort => "abort \"pause.g failed\"\n",
        PauseMacroFailure.AbortInNestedMacro => "M98 P\"nested.g\"\n",
        PauseMacroFailure.KeywordExpressionError => "echo {var.missing}\n",
        PauseMacroFailure.ConditionError => "if var.missing == 1\n  M118 S\"in the block\"\n",
        PauseMacroFailure.ParameterExpressionError => "G1 X{var.missing}\n",
        PauseMacroFailure.CancelledBox => "M291 P\"Go on?\" S2\n",
        PauseMacroFailure.EarlyReturn => "M99\n",
        _ => throw new ArgumentOutOfRangeException(nameof(failure))
    } + "M118 S\"end of pause.g\"\n";

    private static async Task<bool> WaitForAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + FakeFirmwareHost.DefaultTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }
            await Task.Delay(10);
        }
        return true;
    }

    private FakePacket[] SentPackets(Request request) => [.. Firmware.GetSentPackets().Where(packet => packet.Request == request)];

    private string[] MacroRequests(CodeChannel channel) => [.. SentPackets(Request.ExecuteMacro).Where(packet => packet.Channel == channel).Select(packet => packet.Text)];

    private string[] ExecutedCodes(CodeChannel channel) => [.. Firmware.GetExecutedCodes(channel).Select(code => code.Text)];

    private bool AllFilesAborted(CodeChannel channel) => Firmware.GetReceivedRequests().Any(request => request.Request == SbcRequest.InvalidateChannel && request.Channel == channel);

    private static CodeChannel ChannelOf(PauseOrigin origin) => (origin == PauseOrigin.EventMacro) ? CodeChannel.Autopause : CodeChannel.HTTP;

    /// <summary>
    /// Start DSF with a fake firmware that emulates printing, home the axes and start the job, which RRF holds at the dwell. With one buffered print
    /// code DSF sends the next job code only after the previous one has finished
    /// </summary>
    /// <param name="failure">How pause.g fails</param>
    /// <param name="bufferedPrintCodes">Number of job codes that DSF sends ahead (Settings.BufferedPrintCodes, default 32, Settings.cs:233)</param>
    private async Task StartJobAsync(PauseMacroFailure failure, int bufferedPrintCodes = 1)
    {
        _host = await FakeFirmwareHost.StartAsync(configureFirmware: firmware => firmware.EmulatePrinting = true, configureSettings: settings => settings.BufferedPrintCodes = bufferedPrintCodes);
        _invariants = JobInvariants.Attach(Host);
        await Host.ExecuteAsync("G1 H1 X0 Y0 Z0");

        Host.WriteMacro("pause.g", PauseMacro(failure));
        Host.WriteMacro("nested.g", "abort \"nested macro of pause.g failed\"\n");
        Host.WriteMacro("resume.g", "M118 S\"resume\"\n");
        Host.WriteMacro("halt.g", "M25\nM118 S\"end of halt.g\"\n");
        Host.WriteMacro("filament-error.g", "M25\nM118 S\"end of filament-error.g\"\n");

        _release = new ManualResetEventSlim();
        ManualResetEventSlim release = _release;
        Firmware.OnCode("G4", _ => release.IsSet ? FakeReply.Ok() : FakeReply.NotFinished);
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", JobFile), JobContent);
        Assert.That(await Host.ExecuteAsync($"M32 \"{JobFile}\""), Does.StartWith($"File {JobFile} selected for printing"));
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.File).Any(code => code.Text == "G4 P10"), FakeFirmwareHost.DefaultTimeout), Is.True);
    }

    /// <summary>
    /// Pause the job from the given origin and let pause.g fail. Returns once RRF has ended the pause sequence and the channel of pause.g has nothing
    /// left to do
    /// </summary>
    private async Task PauseAndFailAsync(PauseOrigin origin, PauseMacroFailure failure)
    {
        Task<string>? pauseCode = origin switch
        {
            PauseOrigin.HttpCode => Host.StartCode("M25"),
            PauseOrigin.HttpMacro => Host.StartCode("M98 P\"halt.g\""),
            _ => null
        };
        if (origin == PauseOrigin.EventMacro)
        {
            Assert.That(Firmware.RaiseEvent(FakeEventType.FilamentError, 0, 4), Is.True);
        }

        if (failure == PauseMacroFailure.CancelledBox)
        {
            Assert.That(await WaitForAsync(() => Firmware.MessageBoxCount == 1), Is.True, "pause.g did not open its box");
            Assert.That(await Host.ExecuteAsync($"M292 P1 S{Firmware.GetMessageBoxes().Single().Seq}", CodeChannel.Telnet), Is.EqualTo("\n"));
        }

        if (pauseCode is not null)
        {
            Assert.That(await pauseCode.WaitAsync(FakeFirmwareHost.DefaultTimeout), Does.Not.StartWith("Error"));
        }
        CodeChannel channel = ChannelOf(origin);
        Assert.That(Firmware.WaitUntil(firmware => firmware.PauseState != FakePauseState.NotPaused, FakeFirmwareHost.DefaultTimeout), Is.True, "RRF did not start to pause");
        Assert.That(Firmware.WaitUntil(firmware => firmware.IsIdle(channel) && firmware.PauseState != FakePauseState.Pausing, FakeFirmwareHost.DefaultTimeout), Is.True,
            $"RRF did not end the pause sequence on {channel}: pause state {Firmware.PauseState}, {string.Join(", ", Firmware.GetBusyReasons(channel))}");
        Assert.That(MacroRequests(channel), Does.Contain("pause.g"));
        Assert.That(ExecutedCodes(channel), Has.Some.EqualTo("M118 S\"pause\""));
        Assert.That(ExecutedCodes(channel), (failure == PauseMacroFailure.ParameterExpressionError) ? Has.Some.EqualTo("M118 S\"end of pause.g\"") : Has.None.EqualTo("M118 S\"end of pause.g\""));
    }

    /// <summary>
    /// RRF has reported the pause once and DSF has paused the job at the dropped dwell. RRF writes two requests for one pause as two PrintPaused if
    /// the SBC task runs between them (SbcInterface.cpp:1813-1819), so the requests are counted as well as the packets
    /// </summary>
    private async Task AssertPauseReportedAsync()
    {
        await Invariants.AssertStepAsync("pause.g failed");
        Assert.That(await WaitForAsync(() => Jobs.IsPaused && !Jobs.IsProcessing), Is.True, "DSF did not pause the job");
        Assert.That(Firmware.PauseReportRequests, Is.EqualTo(1), "RRF did not ask for one pause report");
        FakePacket paused = SentPackets(Request.PrintPaused).Single();
        Assert.That(paused.FilePosition, Is.EqualTo((uint)JobContent.IndexOf("G4 P10", StringComparison.Ordinal)));
        Assert.That(paused.PauseReason, Is.EqualTo(PrintPausedReason.User));
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.Paused));
    }

    /// <summary>
    /// M24 resumes the job from the dwell and it runs to its end
    /// </summary>
    private async Task ResumeAndFinishAsync()
    {
        Assert.That(await Host.ExecuteAsync("M24", CodeChannel.Telnet), Is.EqualTo("Printing resumed\n"));
        await Invariants.AssertStepAsync("resumed by M24");
        _release!.Set();
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "DSF did not finish the job");
        Assert.That(Firmware.WaitUntil(firmware => !firmware.IsPrinting, FakeFirmwareHost.DefaultTimeout), Is.True, "RRF did not finish the print");
        Assert.That(ExecutedCodes(CodeChannel.File), Is.EqualTo(new[] { "G1 X1", "G4 P10", "G4 P10", "G1 X2", "G1 X3", "M400" }));
        await Invariants.AssertEndAsync(JobFile);
    }

    /// <summary>
    /// M0 from Telnet cancels the paused job (MCodeHandler.cs:106-163)
    /// </summary>
    private async Task CancelAsync()
    {
        Assert.That(await Host.ExecuteAsync("M0", CodeChannel.Telnet), Is.EqualTo("\n"));
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "DSF did not cancel the job");
        Assert.That(Firmware.WaitUntil(firmware => !firmware.IsPrinting && firmware.PauseState == FakePauseState.NotPaused, FakeFirmwareHost.DefaultTimeout), Is.True, "RRF did not stop the print");
        await Invariants.AssertEndAsync();
    }

    /// <summary>
    /// An M25 at the base level of HTTP keeps its pausing2 frame when DSF aborts pause.g and all files of HTTP, because AbortFile(true) does not pop the
    /// base frame (GCodeBuffer.cpp:1207-1225, SbcInterface.cpp:1980-1983). PauseSequenceAborted settles the pause (GCodes.cpp:3731-3747), and pausing2
    /// still runs and reports it (GCodes4.cpp:584-600, :2032-2043). With the fix of PA1 PauseSequenceAborted does not report a base frame, so the pause
    /// is reported once. M24 then resumes the job from the dropped dwell
    /// </summary>
    [Test]
    public async Task PauseOfACodeAtTheBaseLevelIsReportedAfterAnAbort([Values(PauseMacroFailure.Abort, PauseMacroFailure.AbortInNestedMacro, PauseMacroFailure.KeywordExpressionError)] PauseMacroFailure failure)
    {
        await StartJobAsync(failure);
        await PauseAndFailAsync(PauseOrigin.HttpCode, failure);
        Assert.That(AllFilesAborted(CodeChannel.HTTP), Is.True, "DSF did not abort the files of HTTP");
        await AssertPauseReportedAsync();
        await ResumeAndFinishAsync();
    }

    /// <summary>
    /// M0 cancels the paused job of <see cref="PauseOfACodeAtTheBaseLevelIsReportedAfterAnAbort"/>
    /// </summary>
    [Test]
    public async Task PauseOfACodeAtTheBaseLevelCanBeCancelledAfterAnAbort()
    {
        await StartJobAsync(PauseMacroFailure.Abort);
        await PauseAndFailAsync(PauseOrigin.HttpCode, PauseMacroFailure.Abort);
        await AssertPauseReportedAsync();
        await CancelAsync();
    }

    /// <summary>
    /// A failure that ends only pause.g leaves the pausing2 frame of a macro's M25 in place, so RRF reports the pause, the macro with the M25 goes on and
    /// M24 resumes the job: a condition that fails in DSF, an error that RRF reports for a code parameter, M99 and a cancelled message box (see the class
    /// remarks)
    /// </summary>
    [Test]
    public async Task FailureThatEndsOnlyPauseGIsReported(
        [Values(PauseOrigin.HttpMacro, PauseOrigin.EventMacro)] PauseOrigin origin,
        [Values(PauseMacroFailure.ConditionError, PauseMacroFailure.ParameterExpressionError, PauseMacroFailure.CancelledBox, PauseMacroFailure.EarlyReturn)] PauseMacroFailure failure)
    {
        await StartJobAsync(failure);
        await PauseAndFailAsync(origin, failure);
        Assert.That(AllFilesAborted(ChannelOf(origin)), Is.False, "DSF aborted all files of the channel");
        await AssertPauseReportedAsync();
        string macroEnd = (origin == PauseOrigin.EventMacro) ? "M118 S\"end of filament-error.g\"" : "M118 S\"end of halt.g\"";
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(ChannelOf(origin)).Any(code => code.Text == macroEnd), FakeFirmwareHost.DefaultTimeout), Is.True,
            "The macro with the M25 did not go on after pause.g");
        await ResumeAndFinishAsync();
    }

    /// <summary>
    /// PA1: an M25 in a macro loses its pausing2 frame when DSF aborts all files of the channel, and PauseSequenceAborted settles the pause without
    /// reportPause (GCodes.cpp:3731-3747, SbcInterface.cpp:1994). The test expects the pause to be reported as at the base level. Without the fix of the
    /// RRF fork (see the class remarks) I2 fails: DSF keeps the job processing while RRF is paused
    /// </summary>
    [Test]
    public async Task AbortedPauseOfAMacroIsReported(
        [Values(PauseOrigin.HttpMacro, PauseOrigin.EventMacro)] PauseOrigin origin,
        [Values(PauseMacroFailure.Abort, PauseMacroFailure.AbortInNestedMacro, PauseMacroFailure.KeywordExpressionError)] PauseMacroFailure failure)
    {
        await StartJobAsync(failure);
        await PauseAndFailAsync(origin, failure);
        Assert.That(AllFilesAborted(ChannelOf(origin)), Is.True, "DSF did not abort the files of the channel");
        await AssertPauseReportedAsync();
    }

    /// <summary>
    /// PA1, M24 after the aborted pause. Without the fix: RRF resumes, but DSF still waits for the reply of the dwell that RRF dropped when it paused
    /// (GCodes.cpp:1332-1337), so the job stalls (I1). With one buffered print code no job code follows the dwell; with 32 RRF first runs the codes it still
    /// holds after the dwell, which is not run again, and then the job stalls as well
    /// </summary>
    [Test]
    public async Task M24ResumesTheJobAfterAnAbortedPauseOfAMacro([Values(PauseOrigin.HttpMacro, PauseOrigin.EventMacro)] PauseOrigin origin, [Values(1, 32)] int bufferedPrintCodes)
    {
        await StartJobAsync(PauseMacroFailure.Abort, bufferedPrintCodes);
        await PauseAndFailAsync(origin, PauseMacroFailure.Abort);
        await ResumeAndFinishAsync();
    }

    /// <summary>
    /// PA1, M0 after the aborted pause. Without the fix DSF does not see the job paused and refuses M0 from a channel other than File with "Pause the
    /// print before attempting to cancel it", because RRF reports paused and not held (MCodeHandler.cs:128-138). DWC's cancel button sends M0 (DWC
    /// JobControlPanel.vue:32)
    /// </summary>
    [Test]
    public async Task M0CancelsTheJobAfterAnAbortedPauseOfAMacro([Values(PauseOrigin.HttpMacro, PauseOrigin.EventMacro)] PauseOrigin origin)
    {
        await StartJobAsync(PauseMacroFailure.Abort);
        await PauseAndFailAsync(origin, PauseMacroFailure.Abort);
        await CancelAsync();
    }
}
