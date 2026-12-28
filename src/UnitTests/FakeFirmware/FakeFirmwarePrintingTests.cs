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
using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using DuetControlServer.Link.Protocol.Shared;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Printing and pausing of the fake firmware with <see cref="FakeFirmware.EmulatePrinting"/>, run against DSF. Each test names the RRF code at
/// 00da63feb (Meltingplot fork) that the emulated behaviour rests on
/// </summary>
[TestFixture]
public class FakeFirmwarePrintingTests
{
    private FakeFirmwareHost? _host;
    private JobInvariants? _invariants;
    private ManualResetEventSlim? _release;

    private FakeFirmwareHost Host => _host!;

    /// <summary>
    /// Job invariants I1 to I5 (U3 of design/job-path-regression-plan.md)
    /// </summary>
    private JobInvariants Invariants => _invariants!;

    private FakeFirmware Firmware => Host.Firmware;

    private JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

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
    /// Start DSF with a fake firmware that emulates printing. One buffered print code, so that DSF sends the next job code only after the previous one
    /// has finished and a held code stops the job
    /// </summary>
    /// <param name="homed">Whether to home all axes first (G1 H1, see FakeGCodes.HandleCode)</param>
    /// <param name="configureServices">Optional change of the services of DCS</param>
    private async Task StartAsync(bool homed = true, Action<IServiceCollection>? configureServices = null)
    {
        _host = await FakeFirmwareHost.StartAsync(configureFirmware: firmware => firmware.EmulatePrinting = true, configureSettings: settings => settings.BufferedPrintCodes = 1,
            configureServices: configureServices);
        _invariants = JobInvariants.Attach(Host);
        if (homed)
        {
            await Host.ExecuteAsync("G1 H1 X0 Y0 Z0");
            Assert.That(Firmware.AxesHomed, Is.EquivalentTo(new[] { 'X', 'Y', 'Z' }));
        }
    }

    /// <summary>
    /// Let a code return NotFinished until <see cref="Release"/> is called
    /// </summary>
    private void HoldCode(string command)
    {
        _release ??= new ManualResetEventSlim();
        ManualResetEventSlim release = _release;
        Firmware.OnCode(command, _ => release.IsSet ? FakeReply.Ok() : FakeReply.NotFinished);
    }

    private void Release() => _release!.Set();

    /// <summary>
    /// Write the job file and start it with M32
    /// </summary>
    private async Task<string> StartJobAsync(string content)
    {
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", "job.g"), content);
        return await Host.ExecuteAsync("M32 \"job.g\"");
    }

    private bool WaitForFirmware(Func<FakeFirmware, bool> condition) => Firmware.WaitUntil(condition, FakeFirmwareHost.DefaultTimeout);

    private bool WaitForExecuted(CodeChannel channel, string code) => WaitForFirmware(firmware => firmware.GetExecutedCodes(channel).Any(item => item.Text == code));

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

    private string[] ExecutedCodes(CodeChannel channel) => [.. Firmware.GetExecutedCodes(channel).Select(code => code.Text)];

    private FakePacket[] SentPackets(Request request) => [.. Firmware.GetSentPackets().Where(packet => packet.Request == request)];

    private string[] MacroRequests(CodeChannel channel) => [.. SentPackets(Request.ExecuteMacro).Where(packet => packet.Channel == channel).Select(packet => packet.Text)];

    private string Status => Firmware.ObjectModel.Get("state.status")?.GetValue<string>() ?? string.Empty;

    /// <summary>
    /// Wait until DSF has finished the job and RRF has run stop.g
    /// </summary>
    private async Task WaitForEndOfPrintAsync()
    {
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "DSF did not finish the job");
        Assert.That(WaitForFirmware(firmware => !firmware.IsPrinting), Is.True, "RRF did not finish the print");
    }

    /// <summary>
    /// M32 selects the file and starts the print with start.g on File, which waits for DSF while the M32 keeps its own channel (GCodes2.cpp:1159-1224,
    /// GCodes.cpp:4017-4093). At the end of the file and PrintStopped, RRF deletes resurrect.g through DSF, runs stop.g on File and sends a final empty reply
    /// (SbcInterface.cpp:570-615, GCodes.cpp:783-804, :4966-5125, GCodes4.cpp:836-857)
    /// </summary>
    [Test]
    public async Task M32StartsAndFinishesThePrint()
    {
        await StartAsync();
        HoldCode("G4");
        string reply = await StartJobAsync("G1 X1\nG4 P10\nG1 X2\n");
        Assert.That(reply, Does.StartWith("File job.g selected for printing"));
        Assert.That(MacroRequests(CodeChannel.File), Is.EqualTo(new[] { "start.g" }));

        // PrintMonitor::IsPrinting decides the status while the print runs (RepRap.cpp:1981-1983)
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);
        Assert.That(Firmware.IsPrinting, Is.True);
        Assert.That(Firmware.PrintingFileName, Is.EqualTo("0:/gcodes/job.g"));
        Assert.That(WaitForFirmware(firmware => firmware.ObjectModel.Get("state.status")?.GetValue<string>() == "processing"), Is.True);
        await Invariants.AssertStepAsync("print running");

        Release();
        await WaitForEndOfPrintAsync();
        Assert.That(SentPackets(Request.DeleteFileOrDirectory).Select(packet => packet.Text), Is.EqualTo(new[] { "0:/sys/resurrect.g" }));
        Assert.That(MacroRequests(CodeChannel.File), Is.EqualTo(new[] { "start.g", "stop.g" }));
        Assert.That(SentPackets(Request.Message).Select(packet => packet.Text), Has.Some.Match(@"^Finished printing file 0:/gcodes/job\.g, print time was 0h 0m\n$"));
        Assert.That(ExecutedCodes(CodeChannel.File), Is.EqualTo(new[] { "G1 X1", "G4 P10", "G1 X2", "M400" }));
        Assert.That(WaitForFirmware(firmware => firmware.ObjectModel.Get("state.status")?.GetValue<string>() == "idle"), Is.True);
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
        await Invariants.AssertEndAsync("job.g");
    }

    /// <summary>
    /// M25 from HTTP pauses asynchronously: the File code is dropped and its position reported, pause.g runs on HTTP, the reply lists the pause
    /// coordinates and PrintPaused follows with reason user (GCodes2.cpp:1363-1405, GCodes.cpp:1243-1410, GCodes4.cpp:558-600, :2018-2044,
    /// SbcInterface.cpp:1813-1819). M24 runs resume.g and replies "Printing resumed" (GCodes2.cpp:1258-1277, GCodes4.cpp:613-753), and DSF resumes the
    /// job from the reported position
    /// </summary>
    [Test]
    public async Task M25FromHttpPausesAndM24Resumes()
    {
        await StartAsync();
        Host.WriteMacro("pause.g", "M118 S\"pause\"\n");
        Host.WriteMacro("resume.g", "M118 S\"resume\"\n");
        HoldCode("G4");
        const string content = "G1 X1\nG4 P10\nG1 X2\nG1 X3\n";
        await StartJobAsync(content);
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);

        Assert.That(await Host.ExecuteAsync("M25"), Is.EqualTo("Printing paused at X0.0 Y0.0 Z0.0\n"));
        Assert.That(await WaitForAsync(() => Jobs.IsPaused), Is.True, "DSF did not pause the job");
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(new[] { "pause.g" }));
        FakePacket paused = SentPackets(Request.PrintPaused).Single();
        Assert.That(paused.FilePosition, Is.EqualTo((uint)content.IndexOf("G4 P10", StringComparison.Ordinal)));
        Assert.That(paused.FilePosition2, Is.EqualTo(Consts.NoFilePosition));
        Assert.That(paused.PauseReason, Is.EqualTo(PrintPausedReason.User));
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.Paused));
        Assert.That(Status, Is.EqualTo("paused"));
        await Invariants.AssertStepAsync("paused by M25");

        Release();
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("Printing resumed\n"));
        await Invariants.AssertStepAsync("resumed by M24");
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(new[] { "pause.g", "resume.g" }));
        Assert.That(SentPackets(Request.Message).Select(packet => packet.Text), Has.Some.EqualTo("Printing resumed\n"));
        await WaitForEndOfPrintAsync();

        // The dropped dwell is sent again from the reported position
        Assert.That(ExecutedCodes(CodeChannel.File), Is.EqualTo(new[] { "G1 X1", "G4 P10", "G4 P10", "G1 X2", "G1 X3", "M400" }));
        await Invariants.AssertEndAsync("job.g");
    }

    /// <summary>
    /// pause.g and resume.g only run when all axes are homed (GCodes4.cpp:558-567, GCodes2.cpp:1271-1276, GCodes.cpp:5317-5321). The pause itself and its
    /// report are the same
    /// </summary>
    [Test]
    public async Task PauseAndResumeMacrosNeedAllAxesHomed()
    {
        await StartAsync(homed: false);
        Host.WriteMacro("pause.g", "M118 S\"pause\"\n");
        Host.WriteMacro("resume.g", "M118 S\"resume\"\n");
        HoldCode("G4");
        await StartJobAsync("G1 X1\nG4 P10\nG1 X2\n");
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);

        Assert.That(await Host.ExecuteAsync("M25"), Is.EqualTo("Printing paused at X0.0 Y0.0 Z0.0\n"));
        Assert.That(await WaitForAsync(() => Jobs.IsPaused), Is.True);
        Assert.That(SentPackets(Request.PrintPaused), Has.Length.EqualTo(1));
        await Invariants.AssertStepAsync("paused by M25");

        Release();
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("Printing resumed\n"));
        await WaitForEndOfPrintAsync();
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.Empty);
        await Invariants.AssertEndAsync("job.g");
    }

    /// <summary>
    /// M24 P0 skips resume.g (GCodes2.cpp:1273). M25 P0 does not skip pause.g: P0 only selects "M226 P0" for a deferred pause (GCodes2.cpp:1394), a
    /// direct M25 goes through pausing1, which runs pause.g (GCodes2.cpp:1403-1406, GCodes4.cpp:558-567)
    /// </summary>
    [Test]
    public async Task P0SkipsResumeGButNotPauseG()
    {
        await StartAsync();
        Host.WriteMacro("pause.g", "M118 S\"pause\"\n");
        Host.WriteMacro("resume.g", "M118 S\"resume\"\n");
        HoldCode("G4");
        await StartJobAsync("G1 X1\nG4 P10\nG1 X2\n");
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);

        Assert.That(await Host.ExecuteAsync("M25 P0"), Is.EqualTo("Printing paused at X0.0 Y0.0 Z0.0\n"));
        Assert.That(await WaitForAsync(() => Jobs.IsPaused), Is.True);
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(new[] { "pause.g" }));
        await Invariants.AssertStepAsync("paused by M25 P0");

        Release();
        Assert.That(await Host.ExecuteAsync("M24 P0"), Is.EqualTo("Printing resumed\n"));
        await WaitForEndOfPrintAsync();
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(new[] { "pause.g" }));
        await Invariants.AssertEndAsync("job.g");
    }

    /// <summary>
    /// M226 in the job file pauses synchronously with reason gcode at the position of the M226 (GCodes2.cpp:1331-1361, GCodes.cpp:1179-1238). DSF ignores
    /// that position for this reason (LinkService.cs:1044-1047), so the job goes on after the M226. M226 P0 skips pause.g (pausing2, GCodes2.cpp:1351-1356).
    /// M25 in the job file does the same since upstream 98f07e791 (GCodes2.cpp:1383-1390 at RRF 2943dcaab). With reason user, as before, DSF went back to
    /// the M25 and sent it again, so the print paused again after every resume
    /// </summary>
    [TestCase("M226", "pause.g")]
    [TestCase("M226 P0", null)]
    [TestCase("M601", "pause.g")]
    [TestCase("M25", "pause.g")]
    public async Task M226InTheJobFilePausesWithReasonGCode(string pauseCode, string? pauseMacro)
    {
        await StartAsync();
        Host.WriteMacro("pause.g", "M118 S\"pause\"\n");
        Host.WriteMacro("resume.g", "M118 S\"resume\"\n");
        string content = $"G1 X1\n{pauseCode}\nG1 X2\n";
        await StartJobAsync(content);

        Assert.That(await WaitForAsync(() => Jobs.IsPaused), Is.True, "DSF did not pause the job");
        FakePacket paused = SentPackets(Request.PrintPaused).Single();
        Assert.That(paused.FilePosition, Is.EqualTo((uint)content.IndexOf(pauseCode, StringComparison.Ordinal)));
        Assert.That(paused.FilePosition2, Is.EqualTo(Consts.NoFilePosition));
        Assert.That(paused.PauseReason, Is.EqualTo(PrintPausedReason.GCode));
        Assert.That(MacroRequests(CodeChannel.File), Is.EqualTo((pauseMacro is null) ? new[] { "start.g" } : new[] { "start.g", pauseMacro }));
        await Invariants.AssertStepAsync($"paused by {pauseCode}");

        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("Printing resumed\n"));
        await WaitForEndOfPrintAsync();
        // pause.g runs on File, nested in the job file
        string[] expected = (pauseMacro is null) ? ["G1 X1", pauseCode, "G1 X2", "M400"] : ["G1 X1", pauseCode, "M118 S\"pause\"", "G1 X2", "M400"];
        Assert.That(ExecutedCodes(CodeChannel.File), Is.EqualTo(expected));
        Assert.That(SentPackets(Request.PrintPaused), Has.Length.EqualTo(1), "The print paused again");
        await Invariants.AssertEndAsync("job.g");
    }

    /// <summary>
    /// An asynchronous pause in SBC mode sets the job file position to the position it reports (RestartFrom, GCodes.cpp:1343-1348 and GCodeBuffer.cpp:1584-1610
    /// at RRF 2943dcaab, from upstream 98f07e791), so a second pause before DSF has sent the next code reports that position again. Before, the binary
    /// parser kept the position of the last code it had received, here G4 P10 at byte 0 of the macro, which the first pause had dropped with the macro
    /// (GCodes.cpp:1306-1331 at 2943dcaab). The default pause of a filament error pops the macro of the job (GCodes4.cpp:1988-2003 at RRF 00da63feb), and DSF holds the
    /// M98 that it sends again after the resume until RRF has paused a second time. Fails without the fake following 98f07e791: the second pause reports
    /// byte 0, and DSF prints the job from its start again
    /// </summary>
    [Test]
    public async Task SecondPauseBeforeTheNextCodeReportsThePositionOfTheFirst()
    {
        TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously), release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool holdM98 = false;
        await StartAsync(configureServices: services => services.AddKeyedSingleton<ICodeHandler>(Keys.MCodes, (provider, _) => new HoldingCodeHandler(
            ActivatorUtilities.CreateInstance<MCodeHandler>(provider),
            code => Volatile.Read(ref holdM98) && code.Channel == CodeChannel.File && code.Type == CodeType.MCode && code.MajorNumber == 98, held, release.Task)));
        Host.WriteMacro("pause.g", "M118 S\"pause\"\n");
        Host.WriteMacro("resume.g", "M118 S\"resume\"\n");
        Host.WriteMacro("sub.g", "G4 P10\nG1 X5\n");
        HoldCode("G4");
        const string content = "G1 X1\nM98 P\"sub.g\"\nG1 X2\n";
        uint macroCall = (uint)content.IndexOf("M98", StringComparison.Ordinal);
        await StartJobAsync(content);
        Assert.That(WaitForFirmware(firmware => firmware.GetCurrentCode(CodeChannel.File)?.Text == "G4 P10"), Is.True, "The job did not run its macro");

        Assert.That(Firmware.RaiseEvent(FakeEventType.FilamentError, 0), Is.True);
        Assert.That(await WaitForAsync(() => Jobs.IsPaused && Firmware.PauseState == FakePauseState.Paused), Is.True, "The filament error did not pause the job");
        Assert.That(SentPackets(Request.PrintPaused).Single().FilePosition, Is.EqualTo(macroCall), "The first pause did not report the macro call");
        await Invariants.AssertStepAsync("paused by a filament error in a macro");

        Volatile.Write(ref holdM98, true);
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("Printing resumed\n"));
        Assert.That(await Task.WhenAny(held.Task, Task.Delay(FakeFirmwareHost.DefaultTimeout)), Is.SameAs(held.Task), "DSF did not send the macro call again");
        Assert.That(await Host.ExecuteAsync("M25"), Does.StartWith("Printing paused at"));
        Assert.That(await WaitForAsync(() => Jobs.IsPaused && Firmware.PauseState == FakePauseState.Paused), Is.True, "The M25 did not pause the job");
        Assert.That(SentPackets(Request.PrintPaused).Last().FilePosition, Is.EqualTo(macroCall), "The second pause did not report the position of the first");
        await Invariants.AssertStepAsync("paused by M25 before the next code");

        release.SetResult();
        Release();
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("Printing resumed\n"));
        await WaitForEndOfPrintAsync();
        Assert.That(ExecutedCodes(CodeChannel.File).Count(code => code == "G1 X1"), Is.EqualTo(1), "DSF printed the job from its start again");
        await Invariants.AssertEndAsync("job.g");
    }

    /// <summary>
    /// RRF closes pause.g in one spin of File and reports the pause in the next one (GCodes.cpp:806-828, :656-659, GCodes4.cpp:584-599), and its SBC
    /// task can exchange data in between. With BreakAfterMacroFileClosed the fake firmware delivers MacroFileClosed in one transfer and holds the next
    /// one, which carries PrintPaused, until ReleaseTransfers
    /// </summary>
    [Test]
    public async Task PrintPausedCanFollowTheCloseOfPauseGInALaterTransfer()
    {
        await StartAsync();
        Host.WriteMacro("pause.g", "G4 P10\n");
        HoldCode("G4");
        await StartJobAsync("G1 X1\nM226\nG1 X2\n");
        Assert.That(WaitForFirmware(firmware => firmware.PauseState == FakePauseState.Pausing && firmware.GetCurrentCode(CodeChannel.File)?.Text == "G4 P10"),
            Is.True, "RRF did not run pause.g");

        Firmware.BreakAfterMacroFileClosed(CodeChannel.File);
        Release();
        Assert.That(WaitForFirmware(firmware => firmware.IsTransferHeld), Is.True, "The transfers were not held");
        FakePacket closed = SentPackets(Request.MacroFileClosed).Last(packet => packet.Channel == CodeChannel.File);
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.Paused), "RRF did not take the next step of File after the transfer");
        Assert.That(SentPackets(Request.PrintPaused), Is.Empty, "PrintPaused went out with the close of pause.g");

        Firmware.ReleaseTransfers();
        Assert.That(await WaitForAsync(() => Jobs.IsPaused), Is.True, "DSF did not pause the job");
        Assert.That(SentPackets(Request.PrintPaused).Single().Transfer, Is.GreaterThan(closed.Transfer));
        await Invariants.AssertStepAsync("paused by M226");

        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("Printing resumed\n"));
        await WaitForEndOfPrintAsync();
        Assert.That(ExecutedCodes(CodeChannel.File), Is.EqualTo(new[] { "G1 X1", "M226", "G4 P10", "G1 X2", "M400" }));
        await Invariants.AssertEndAsync("job.g");
    }

    /// <summary>
    /// M25 from a macro of another channel pauses like one from HTTP: pause.g runs on that channel, nested in the macro (GCodes2.cpp:1403-1406)
    /// </summary>
    [Test]
    public async Task M25FromAMacroPausesTheJob()
    {
        await StartAsync();
        Host.WriteMacro("pause.g", "M118 S\"pause\"\n");
        Host.WriteMacro("halt.g", "M25\n");
        HoldCode("G4");
        const string content = "G1 X1\nG4 P10\nG1 X2\n";
        await StartJobAsync(content);
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);

        await Host.ExecuteAsync("M98 P\"halt.g\"");
        Assert.That(await WaitForAsync(() => Jobs.IsPaused), Is.True);
        Assert.That(SentPackets(Request.Message).Where(packet => packet.RelatedCode?.Text == "M25").Select(packet => packet.Text), Is.EqualTo(new[] { "Printing paused at X0.0 Y0.0 Z0.0" }));
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(new[] { "halt.g", "pause.g" }));
        Assert.That(SentPackets(Request.PrintPaused).Single().FilePosition, Is.EqualTo((uint)content.IndexOf("G4 P10", StringComparison.Ordinal)));
        await Invariants.AssertStepAsync("paused by the macro");
        await Invariants.AssertEndWithJobPausedAsync();
    }

    /// <summary>
    /// While the job file runs a macro, M25 defers the pause: the M25 ends once the job file has taken "M226" after its macro (GCodes2.cpp:1390-1402,
    /// GCodes4.cpp:551-556, GCodes.cpp:1412-1419). That M226 is a text code of RRF, so its position is noFilePosition and its reply goes out as a generic
    /// message (GCodes.cpp:4613-4620). The job file does not take codes from DSF meanwhile (GCodes.cpp:681-693)
    /// </summary>
    [Test]
    public async Task M25WhileTheJobRunsAMacroIsDeferred()
    {
        await StartAsync();
        Host.WriteMacro("pause.g", "M118 S\"pause\"\n");
        Host.WriteMacro("sub.g", "G4 P10\nG1 X5\n");
        HoldCode("G4");
        await StartJobAsync("G1 X1\nM98 P\"sub.g\"\nG1 X2\n");
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);

        Task<string> m25 = Host.StartCode("M25");
        Assert.That(WaitForExecuted(CodeChannel.HTTP, "M25"), Is.True);
        await Task.Delay(200);
        Assert.That(m25.IsCompleted, Is.False, "M25 completed before the job file took the deferred pause");
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.NotPaused));
        Assert.That(Firmware.IsDeferredPausePending, Is.True);

        Release();
        Assert.That(await m25.WaitAsync(FakeFirmwareHost.DefaultTimeout), Is.EqualTo("\n"));
        Assert.That(Firmware.IsDeferredPausePending, Is.False);
        Assert.That(await WaitForAsync(() => Jobs.IsPaused), Is.True);
        FakePacket paused = SentPackets(Request.PrintPaused).Single();
        Assert.That(paused.FilePosition, Is.EqualTo(Consts.NoFilePosition));
        Assert.That(paused.PauseReason, Is.EqualTo(PrintPausedReason.GCode));
        Assert.That(MacroRequests(CodeChannel.File), Is.EqualTo(new[] { "start.g", "sub.g", "pause.g" }));
        Assert.That(SentPackets(Request.Message).Select(packet => packet.Text), Has.Some.EqualTo("Printing paused at X0.0 Y0.0 Z0.0\n"));
        Assert.That(ExecutedCodes(CodeChannel.File), Does.Not.Contain("G1 X2"));
        await Invariants.AssertStepAsync("deferred pause taken");

        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("Printing resumed\n"));
        await WaitForEndOfPrintAsync();
        Assert.That(ExecutedCodes(CodeChannel.File).Count(code => code == "G1 X2"), Is.EqualTo(1));
        await Invariants.AssertEndAsync("job.g");
    }

    /// <summary>
    /// While pause.g runs, the status is pausing, M24 is ignored (GCodes2.cpp:1243-1246) and M25 fails (GCodes2.cpp:1373-1377); while resume.g runs, the
    /// status is resuming (RepRap.cpp:1977-1978)
    /// </summary>
    [Test]
    public async Task PausingAndResumingStates()
    {
        await StartAsync();
        Host.WriteMacro("pause.g", "M42 P0 S1\n");
        Host.WriteMacro("resume.g", "M42 P0 S0\n");
        ManualResetEventSlim releaseMacro = new();
        Firmware.OnCode("M42", _ => releaseMacro.IsSet ? FakeReply.Ok() : FakeReply.NotFinished);
        HoldCode("G4");
        await StartJobAsync("G1 X1\nG4 P10\nG1 X2\n");
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);

        Task<string> m25 = Host.StartCode("M25");
        Assert.That(WaitForExecuted(CodeChannel.HTTP, "M42 P0 S1"), Is.True);
        Assert.That(Status, Is.EqualTo("pausing"));
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.Pausing));
        Assert.That(await Host.ExecuteAsync("M25", CodeChannel.Telnet), Does.Contain("Printing is already paused!"));
        Assert.That(await Host.ExecuteAsync("M24", CodeChannel.Telnet), Is.EqualTo("\n"));
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.Pausing));
        await Invariants.AssertStepAsync("pause.g running");

        releaseMacro.Set();
        Assert.That(await m25.WaitAsync(FakeFirmwareHost.DefaultTimeout), Is.EqualTo("Printing paused at X0.0 Y0.0 Z0.0\n"));
        Assert.That(await WaitForAsync(() => Jobs.IsPaused), Is.True);
        Assert.That(Status, Is.EqualTo("paused"));
        await Invariants.AssertStepAsync("paused");

        releaseMacro.Reset();
        Task<string> m24 = Host.StartCode("M24");
        Assert.That(WaitForExecuted(CodeChannel.HTTP, "M42 P0 S0"), Is.True);
        Assert.That(Status, Is.EqualTo("resuming"));
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.Resuming));
        await Invariants.AssertStepAsync("resume.g running");

        releaseMacro.Set();
        Release();
        Assert.That(await m24.WaitAsync(FakeFirmwareHost.DefaultTimeout), Is.EqualTo("Printing resumed\n"));
        await WaitForEndOfPrintAsync();
        await Invariants.AssertEndAsync("job.g");
        releaseMacro.Dispose();
    }

    /// <summary>
    /// M25 without a print fails (GCodes2.cpp:1378-1382), M226 outside the job file fails (GCodes2.cpp:1334-1338)
    /// </summary>
    [Test]
    public async Task PauseCodesWithoutAPrint()
    {
        await StartAsync();
        Assert.That(await Host.ExecuteAsync("M25"), Does.Contain("Cannot pause print, because no file is being printed!"));
        Assert.That(await Host.ExecuteAsync("M226"), Does.Contain("use M226/600/601 only within a file being printed"));
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.NotPaused));
        Assert.That(SentPackets(Request.PrintPaused), Is.Empty);
        await Invariants.AssertEndAsync();
    }

    /// <summary>
    /// M25.1 holds the feed, which stops the job file from taking codes and shows the status held; M24 then only releases the hold and a print that is
    /// not paused goes on (GCodes3.cpp:1523-1544, GCodes2.cpp:1227-1241, GCodes.cpp:681-693, RepRap.cpp:1975)
    /// </summary>
    [Test]
    public async Task FeedHoldIsReleasedByM24()
    {
        await StartAsync();
        HoldCode("G4");
        await StartJobAsync("G1 X1\nG4 P10\nG1 X2\n");
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);

        await Host.ExecuteAsync("M25.1");
        Assert.That(Firmware.FeedHoldActive, Is.True);
        Assert.That(WaitForFirmware(firmware => firmware.ObjectModel.Get("state.status")?.GetValue<string>() == "held"), Is.True);
        await Invariants.AssertStepAsync("feed hold");
        Release();
        await Task.Delay(200);
        Assert.That(ExecutedCodes(CodeChannel.File), Does.Not.Contain("G1 X2"), "The job file took a code during the feed hold");

        await Host.ExecuteAsync("M24");
        Assert.That(Firmware.FeedHoldActive, Is.False);
        Assert.That(SentPackets(Request.PrintPaused), Is.Empty);
        await Invariants.AssertStepAsync("feed hold released");
        await WaitForEndOfPrintAsync();
        Assert.That(ExecutedCodes(CodeChannel.File), Is.EqualTo(new[] { "G1 X1", "G4 P10", "G1 X2", "M400" }));
        await Invariants.AssertEndAsync("job.g");
    }

    /// <summary>
    /// DSF's abort of the print (PrintStopped abort) stops a paused print: RRF prints "Cancelled printing file" and leaves the pause (SbcInterface.cpp:570-582,
    /// GCodes.cpp:574-578, :4966-5125)
    /// </summary>
    [Test]
    public async Task PrintStoppedAbortEndsAPausedPrint()
    {
        await StartAsync();
        HoldCode("G4");
        await StartJobAsync("G1 X1\nG4 P10\nG1 X2\n");
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);
        await Host.ExecuteAsync("M25");
        Assert.That(await WaitForAsync(() => Jobs.IsPaused), Is.True);

        using (Jobs.Lock())
        {
            Jobs.Abort();
        }
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True);
        Assert.That(WaitForFirmware(firmware => !firmware.IsPrinting && firmware.PauseState == FakePauseState.NotPaused), Is.True);
        Assert.That(SentPackets(Request.Message).Select(packet => packet.Text), Has.Some.Match(@"^Cancelled printing file 0:/gcodes/job\.g"));
        Assert.That(MacroRequests(CodeChannel.File), Is.EqualTo(new[] { "start.g" }));
        await Invariants.AssertEndAsync();
    }

    /// <summary>
    /// M0 from another channel cancels a paused print: RRF stops it as cancelled without deleting resurrect.g, runs cancel.g if it exists and otherwise
    /// stop.g on the channel of the M0, and replies once the cancelling state has ended (GCodes2.cpp:835-863, GCodes.cpp:4966-4969, :5109-5126,
    /// GCodes4.cpp:755-760). DSF ends the job when RRF reports the cancellation (Processor.FilesAborted)
    /// </summary>
    [TestCase("M0", false)]
    [TestCase("M1", false)]
    [TestCase("M0", true)]
    public async Task M0CancelsAPausedPrint(string code, bool withCancelMacro)
    {
        await StartAsync();
        Host.WriteMacro("stop.g", "M118 S\"stop\"\n");
        if (withCancelMacro)
        {
            Host.WriteMacro("cancel.g", "M118 S\"cancel\"\n");
        }
        HoldCode("G4");
        await StartJobAsync("G1 X1\nG4 P10\nG1 X2\n");
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);
        Assert.That(await Host.ExecuteAsync("M25"), Does.StartWith("Printing paused at"));
        Assert.That(await WaitForAsync(() => Jobs.IsPaused), Is.True, "DSF did not pause the job");

        Release();
        Assert.That(await Host.ExecuteAsync(code), Is.EqualTo("\n"));
        Assert.That(Firmware.IsPrinting, Is.False, "RRF did not stop the print");
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.NotPaused));
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(withCancelMacro ? new[] { "pause.g", "cancel.g" } : new[] { "pause.g", "cancel.g", "stop.g" }));
        Assert.That(ExecutedCodes(CodeChannel.HTTP), Has.Member(withCancelMacro ? "M118 S\"cancel\"" : "M118 S\"stop\""));
        Assert.That(SentPackets(Request.Message).Select(packet => packet.Text), Has.Some.Match(@"^Cancelled printing file 0:/gcodes/job\.g"));
        Assert.That(SentPackets(Request.DeleteFileOrDirectory), Is.Empty, "RRF deleted resurrect.g for a cancelled print");
        Assert.That(Firmware.GetReceivedRequests().Any(request => request.Request == DuetControlServer.Link.Protocol.SbcRequests.Request.PrintStopped), Is.False);
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "DSF did not end the cancelled job");
        Assert.That(ExecutedCodes(CodeChannel.File), Is.EqualTo(new[] { "G1 X1", "G4 P10" }));
        Assert.That(Host.Model.Job.LastFileCancelled, Is.True);
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
        await Invariants.AssertEndAsync();
    }

    /// <summary>
    /// M0 from HTTP cancels a paused print: "Cancelled printing file", cancel.g on HTTP while the status is cancelling, and the M0 gets its reply once
    /// cancel.g has ended (GCodes2.cpp:835-858, GCodes.cpp:5105-5111, :5122-5125, GCodes4.cpp:755-760, RepRap.cpp:1979-1980 with GCodes::IsCancellingPrint).
    /// DSF ends the job when RRF reports the cancellation (Processor.FilesAborted)
    /// </summary>
    [Test]
    public async Task M0FromHttpCancelsAPausedPrint()
    {
        await StartAsync();
        Host.WriteMacro("pause.g", "M118 S\"pause\"\n");
        Host.WriteMacro("cancel.g", "M42 P0 S1\n");
        ManualResetEventSlim releaseMacro = new();
        Firmware.OnCode("M42", _ => releaseMacro.IsSet ? FakeReply.Ok() : FakeReply.NotFinished);
        HoldCode("G4");
        await StartJobAsync("G1 X1\nG4 P10\nG1 X2\n");
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);
        await Host.ExecuteAsync("M25");
        Assert.That(await WaitForAsync(() => Jobs.IsPaused), Is.True);

        Task<string> m0 = Host.StartCode("M0");
        Assert.That(WaitForExecuted(CodeChannel.HTTP, "M42 P0 S1"), Is.True, "cancel.g did not run");
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.Cancelling));
        Assert.That(Firmware.IsPrinting, Is.False);
        Assert.That(WaitForFirmware(firmware => firmware.ObjectModel.Get("state.status")?.GetValue<string>() == "cancelling"), Is.True);
        Assert.That(m0.IsCompleted, Is.False, "M0 completed before cancel.g had ended");

        releaseMacro.Set();
        Assert.That(await m0.WaitAsync(FakeFirmwareHost.DefaultTimeout), Is.EqualTo("\n"));
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "DSF did not end the job");
        Assert.That(WaitForFirmware(firmware => firmware.PauseState == FakePauseState.NotPaused && firmware.ObjectModel.Get("state.status")?.GetValue<string>() == "idle"), Is.True);
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(new[] { "pause.g", "cancel.g" }));
        Assert.That(MacroRequests(CodeChannel.File), Is.EqualTo(new[] { "start.g" }));
        Assert.That(SentPackets(Request.Message).Select(packet => packet.Text), Has.Some.Match(@"^Cancelled printing file 0:/gcodes/job\.g"));
        Assert.That(ExecutedCodes(CodeChannel.File), Does.Not.Contain("G1 X2"));
        Assert.That(Host.Model.Job.LastFileCancelled, Is.True);
        await Invariants.AssertEndAsync();
        releaseMacro.Dispose();
    }

    /// <summary>
    /// M0 from HTTP cancels a print that a feed hold has stopped (RRF fork 3.7.1, wiki Gcodes.md "M0 in RepRapFirmware 3.5 and later"): the hold ends, the
    /// job channels drop what they have read and DSF ends the job when RRF reports the cancellation (GCodes::DiscardJobReadAhead, Processor.FilesAborted)
    /// </summary>
    [Test]
    public async Task M0FromHttpCancelsAHeldPrint()
    {
        await StartAsync();
        Host.WriteMacro("cancel.g", "M118 S\"cancel\"\n");
        HoldCode("G4");
        await StartJobAsync("G1 X1\nG4 P10\nG1 X2\n");
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);
        await Host.ExecuteAsync("M25.1");
        Assert.That(WaitForFirmware(firmware => firmware.ObjectModel.Get("state.status")?.GetValue<string>() == "held"), Is.True);

        Assert.That(await Host.ExecuteAsync("M0"), Is.EqualTo("\n"));
        Assert.That(Firmware.FeedHoldActive, Is.False);
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "DSF did not end the job");
        Assert.That(WaitForFirmware(firmware => firmware.PauseState == FakePauseState.NotPaused && !firmware.IsPrinting), Is.True);
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(new[] { "cancel.g" }));
        Assert.That(ExecutedCodes(CodeChannel.File), Does.Not.Contain("G1 X2"));
        Assert.That(SentPackets(Request.PrintPaused), Is.Empty);
        Assert.That(Host.Model.Job.LastFileCancelled, Is.True);
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
        await Invariants.AssertEndAsync();
    }

    /// <summary>
    /// M0 from another channel without a paused print is refused (GCodes2.cpp:865-869), and a running print goes on in RRF and DSF
    /// </summary>
    [TestCase(false), TestCase(true)]
    public async Task M0WithoutAPausedPrintIsRefused(bool printing)
    {
        await StartAsync();
        if (printing)
        {
            HoldCode("G4");
            await StartJobAsync("G4 P10\nG1 X2\n");
            Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);
        }
        Assert.That(await Host.ExecuteAsync("M0"), Is.EqualTo("Error: M0: Pause the print before attempting to cancel it\n"));
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.Empty);
        if (printing)
        {
            Assert.That(Jobs.IsFileSelected && Firmware.IsPrinting, Is.True, "The refused M0 ended the print");
            Release();
            Assert.That(WaitForExecuted(CodeChannel.File, "G1 X2"), Is.True, "The print did not go on after the refused M0");
            await Invariants.AssertEndAsync("job.g");
        }
        else
        {
            await Invariants.AssertEndAsync();
        }
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// M0, M1 or M2 in the job file at standstill stops the print as completed in its first call: "Finished printing file", resurrect.g deleted through
    /// DSF, and stop.g on File as a macro of the code (GCodes2.cpp:818-833, DoSync with GCodes.cpp:6017-6021 and :2028-2043, GCodes.cpp:5105-5121,
    /// GCodes4.cpp:836-857). The first call does not matter for that choice: the code comes from DSF as a binary code, which is executing from the start
    /// (SbcInterface.cpp:2386-2389, BinaryParser.cpp:184), so StopPrint picks stoppingFromCode (GCodes.cpp:5118) and DSF runs the code once. The code
    /// gets its reply once stop.g has ended (GCodes4.cpp:851-857, :2018-2030). The codes after it never reach RRF. DSF closes the job file before it sends
    /// the code (MCodeHandler.cs:106-163) and ends the job normally. Lab 2026-11-30 (RRF 3.7.1-rc.1+mp.1 = 00da63feb): stop.g ran from code
    /// </summary>
    [TestCase("M0")]
    [TestCase("M1")]
    [TestCase("M2")]
    public async Task StopCodeInTheJobFileEndsThePrint(string stopCode)
    {
        await StartAsync();
        Host.WriteMacro("stop.g", "M118 S\"stop\"\n");
        await StartJobAsync($"G1 X1\n{stopCode}\nG1 X2\n");
        await WaitForEndOfPrintAsync();

        Assert.That(MacroRequests(CodeChannel.File), Is.EqualTo(new[] { "start.g", "stop.g" }));
        Assert.That(SentPackets(Request.ExecuteMacro).Single(packet => packet.Text == "stop.g").IsFromCode, Is.True);
        Assert.That(SentPackets(Request.DeleteFileOrDirectory).Select(packet => packet.Text), Is.EqualTo(new[] { "0:/sys/resurrect.g" }));
        Assert.That(SentPackets(Request.Message).Select(packet => packet.Text), Has.Some.Match(@"^Finished printing file 0:/gcodes/job\.g, print time was 0h 0m\n$"));
        Assert.That(ExecutedCodes(CodeChannel.File), Is.EqualTo(new[] { "G1 X1", stopCode, "M118 S\"stop\"" }));
        Assert.That(ExecutedCodes(CodeChannel.File), Does.Not.Contain("G1 X2"));
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.NotPaused));
        Assert.That(WaitForFirmware(firmware => firmware.ObjectModel.Get("state.status")?.GetValue<string>() == "idle"), Is.True);
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// M0 or M2 in the job file that has to wait for the end of the queued moves first runs stop.g as a macro of the code too (stoppingFromCode,
    /// GCodes.cpp:5118, GCodes4.cpp:836-849) and DSF runs the code once, like at standstill. The handler holds the code in its first call like DoSync does
    /// while moves are queued (GCodes2.cpp:823-826, GCodes.cpp:6017-6021, :2028-2043)
    /// </summary>
    [TestCase("M0")]
    [TestCase("M2")]
    public async Task StopCodeThatWaitsForMovesRunsStopGAsItsMacro(string stopCode)
    {
        await StartAsync();
        Host.WriteMacro("stop.g", "M118 S\"stop\"\n");
        bool held = false;
        Firmware.OnCode(stopCode, _ =>
        {
            if (held)
            {
                return null;
            }
            held = true;
            return FakeReply.NotFinished;
        });
        await StartJobAsync($"G1 X1\n{stopCode}\nG1 X2\n");
        await WaitForEndOfPrintAsync();

        Assert.That(MacroRequests(CodeChannel.File), Is.EqualTo(new[] { "start.g", "stop.g" }));
        Assert.That(SentPackets(Request.ExecuteMacro).Single(packet => packet.Text == "stop.g").IsFromCode, Is.True);
        Assert.That(SentPackets(Request.DeleteFileOrDirectory).Select(packet => packet.Text), Is.EqualTo(new[] { "0:/sys/resurrect.g" }));
        Assert.That(SentPackets(Request.Message).Select(packet => packet.Text), Has.Some.Match(@"^Finished printing file 0:/gcodes/job\.g, print time was 0h 0m\n$"));
        Assert.That(ExecutedCodes(CodeChannel.File), Is.EqualTo(new[] { "G1 X1", stopCode, "M118 S\"stop\"" }));
        Assert.That(WaitForFirmware(firmware => firmware.ObjectModel.Get("state.status")?.GetValue<string>() == "idle"), Is.True);
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// M0 in the job file while another channel holds the movement lock (here a lock request of DSF on SBC, LinkInterface.cs:461-466) waits in DoSync
    /// (GCodes.cpp:6017-6021, :2028-2043) and does not stop the print before the lock is free. Then it runs stop.g as its macro (GCodes.cpp:5118,
    /// GCodes4.cpp:836-849) and DSF runs it once. The lock is taken while start.g runs, because M32 itself waits for it (GCodes2.cpp:1169-1173 with DoSync, GCodes.cpp:6109-6115)
    /// </summary>
    [Test]
    public async Task StopCodeInTheJobFileWaitsForTheMovementLock()
    {
        await StartAsync();
        Host.WriteMacro("start.g", "G4 P1\n");
        Host.WriteMacro("stop.g", "M118 S\"stop\"\n");
        HoldCode("G4");
        await StartJobAsync("M0\nG1 X2\n");
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P1"), Is.True, "start.g did not run");
        LinkInterface link = Host.Services.GetRequiredService<LinkInterface>();
        IAsyncDisposable movementLock = await link.LockAllMovementSystemsAndWaitForStandstill(CodeChannel.SBC).WaitAsync(FakeFirmwareHost.DefaultTimeout);
        Assert.That(Firmware.MovementLockOwner, Is.EqualTo(CodeChannel.SBC));
        Release();

        Assert.That(WaitForFirmware(firmware => firmware.GetCurrentCode(CodeChannel.File)?.Text == "M0"), Is.True, "M0 did not start");
        Assert.That(Firmware.IsPrinting, Is.True, "M0 stopped the print although another channel holds the movement lock");
        await movementLock.DisposeAsync();
        await WaitForEndOfPrintAsync();

        Assert.That(SentPackets(Request.ExecuteMacro).Single(packet => packet.Text == "stop.g").IsFromCode, Is.True);
        Assert.That(ExecutedCodes(CodeChannel.File), Is.EqualTo(new[] { "G4 P1", "M0", "M118 S\"stop\"" }));
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// M0, M1 or M2 at standstill in a macro of the job (here start.g before the first job code, like the refusals of CHX start.g) is a binary code as
    /// well, so it runs stop.g as its macro (GCodes.cpp:5118, SbcInterface.cpp:2386-2389, BinaryParser.cpp:184). DSF refuses only a system macro while
    /// File runs a macro (Processor.cs:1733-1737), so it runs stop.g on top of start.g. Once the stop code has its reply, the M99 after it ends start.g
    /// with an abort request (GCodes.cpp:3894-3918, LinkService.cs:988-1014), the code after the M99 and the job code never run, and DSF finishes the job.
    /// The lab printer ran this sequence with the refusal of start.g:56-60 in 6 of 6 runs on 2026-11-30 (JP1 in design/open-findings.md)
    /// </summary>
    [TestCase("M0")]
    [TestCase("M1")]
    [TestCase("M2")]
    public async Task StopCodeInAMacroOfTheJobRunsStopGAsItsMacro(string stopCode)
    {
        await StartAsync();
        Host.WriteMacro("start.g", $"M118 S\"start\"\n{stopCode}\nM99\nM118 S\"after\"\n");
        Host.WriteMacro("stop.g", "M118 S\"stop\"\n");
        await StartJobAsync("G1 X1\n");
        await WaitForEndOfPrintAsync();

        Assert.That(MacroRequests(CodeChannel.File), Is.EqualTo(new[] { "start.g", "stop.g" }));
        Assert.That(SentPackets(Request.ExecuteMacro).Single(packet => packet.Text == "stop.g").IsFromCode, Is.True);
        Assert.That(SentPackets(Request.Message).Select(packet => packet.Text), Has.Some.Match(@"^Finished printing file 0:/gcodes/job\.g, print time was 0h 0m\n$"));
        Assert.That(ExecutedCodes(CodeChannel.File), Is.EqualTo(new[] { "M118 S\"start\"", stopCode, "M118 S\"stop\"", "M99" }));
        Assert.That(WaitForFirmware(firmware => firmware.ObjectModel.Get("state.status")?.GetValue<string>() == "idle"), Is.True);
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
        await Invariants.AssertEndStoppedByCodeAsync("job.g", null);
    }

    /// <summary>
    /// M37 P simulates the file like a print: start.g runs on File, the status is simulating, most M-codes succeed without being executed, and at the end
    /// RRF reports the simulated time without deleting resurrect.g or running stop.g (GCodes3.cpp:286-334, GCodes2.cpp:688-701, RepRap.cpp:1980-1983,
    /// GCodes.cpp:5039-5069)
    /// </summary>
    [Test]
    public async Task M37SimulatesTheFile()
    {
        await StartAsync();
        Host.WriteMacro("stop.g", "M118 S\"stop\"\n");
        HoldCode("G4");
        int fanCodes = 0;
        Firmware.OnCode("M106", _ =>
        {
            fanCodes++;
            return FakeReply.Ok();
        });
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", "job.g"), "G1 X1\nM106 S1\nG4 P10\nG1 X2\n");
        Assert.That(await Host.ExecuteAsync("M37 P\"job.g\""), Is.EqualTo("Simulating print of file job.g\n"));
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);
        Assert.That(Firmware.IsPrinting, Is.True);
        Assert.That(Status, Is.EqualTo("simulating"));
        Assert.That(fanCodes, Is.Zero, "RRF executed an M-code while simulating");

        Release();
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "DSF did not finish the simulation");
        Assert.That(WaitForFirmware(firmware => !firmware.IsPrinting && firmware.ObjectModel.Get("state.status")?.GetValue<string>() == "idle"), Is.True);
        Assert.That(MacroRequests(CodeChannel.File), Is.EqualTo(new[] { "start.g" }));
        Assert.That(SentPackets(Request.DeleteFileOrDirectory), Is.Empty);
        Assert.That(SentPackets(Request.Message).Select(packet => packet.Text), Has.Some.EqualTo("File 0:/gcodes/job.g will print in 0h 0m plus heating time\n"));
        using (await Host.Model.AccessReadOnlyAsync())
        {
            Assert.That(Host.Model.Job.LastFileSimulated, Is.True);
        }
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
        await Invariants.AssertEndAsync("job.g");
    }
}
