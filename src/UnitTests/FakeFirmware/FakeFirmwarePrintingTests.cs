using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetControlServer.Files;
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
    private async Task StartAsync(bool homed = true)
    {
        _host = await FakeFirmwareHost.StartAsync(configureFirmware: firmware => firmware.EmulatePrinting = true, configureSettings: settings => settings.BufferedPrintCodes = 1);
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
    /// that position for this reason (LinkService.cs:1040-1043), so the job goes on after the M226. M226 P0 skips pause.g (pausing2, GCodes2.cpp:1351-1356)
    /// </summary>
    [TestCase("M226", "pause.g")]
    [TestCase("M226 P0", null)]
    [TestCase("M601", "pause.g")]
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

        Release();
        Assert.That(await m25.WaitAsync(FakeFirmwareHost.DefaultTimeout), Is.EqualTo("\n"));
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
    /// GCodes4.cpp:755-760). DSF cancels the job before it sends the M0 (MCodeHandler.cs:94-132)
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
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "DSF did not end the cancelled job");
        Assert.That(ExecutedCodes(CodeChannel.File), Is.EqualTo(new[] { "G1 X1", "G4 P10" }));
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
        await Invariants.AssertEndAsync();
    }

    /// <summary>
    /// M0 from another channel without a paused print is refused (GCodes2.cpp:865-869). With a running print DSF refuses it before RRF (MCodeHandler.cs:111-121),
    /// so this needs no print
    /// </summary>
    [Test]
    public async Task M0WithoutAPausedPrintIsRefused()
    {
        await StartAsync();
        Assert.That(await Host.ExecuteAsync("M0"), Is.EqualTo("Error: M0: Pause the print before attempting to cancel it\n"));
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.Empty);
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
        await Invariants.AssertEndAsync();
    }

    /// <summary>
    /// M2 in the print file stops the print as completed: RRF closes the file, deletes resurrect.g and runs stop.g on File (GCodes2.cpp:819-834,
    /// GCodes.cpp:5113-5120, GCodes4.cpp:836-857). DSF closes the job file before it sends the M2 (JobProcessor.Cancel) and ends the job normally
    /// </summary>
    [Test]
    public async Task M2InThePrintFileStopsThePrint()
    {
        await StartAsync();
        Host.WriteMacro("stop.g", "M118 S\"stop\"\n");
        await StartJobAsync("G1 X1\nM2\nG1 X2\n");
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "DSF did not end the job");
        Assert.That(WaitForFirmware(firmware => !firmware.IsPrinting), Is.True, "RRF did not stop the print");
        Assert.That(MacroRequests(CodeChannel.File), Is.EqualTo(new[] { "start.g", "stop.g" }));
        Assert.That(SentPackets(Request.DeleteFileOrDirectory).Select(packet => packet.Text), Is.EqualTo(new[] { "0:/sys/resurrect.g" }));
        Assert.That(ExecutedCodes(CodeChannel.File), Is.EqualTo(new[] { "G1 X1", "M2", "M118 S\"stop\"" }));
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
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
