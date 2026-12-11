using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DuetAPI;
using DuetControlServer.Files;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Codes;

/// <summary>
/// Lab print 2026-11-27 (ST1) end to end, with the pause path of the fake firmware instead of JobProcessor.Pause: a filament error event runs
/// filament-error.g on the Autopause channel, which pauses the print with M25 and, after an automatic recovery, resumes it with M24 and returns with
/// M99 (chx350-config filament-error.g:145, :147, :164-165)
/// </summary>
/// <remarks>
/// <para>
/// RRF pauses asynchronously for the M25 of the event macro (GCodes2.cpp:1403-1406 at RRF 00da63feb), runs pause.g (GCodes4.cpp:558-567) and reports
/// PrintPaused with the position of the dropped job code (GCodes.cpp:1243-1410, SbcInterface.cpp:1813-1819). The M24 runs resume.g and completes
/// with the print resumed (GCodes2.cpp:1258-1277, GCodes4.cpp:697-753), then the M99 makes RRF abort the macro file.
/// </para>
/// <para>
/// DSF resumes the job only after a full object model update once an M24 has been executed (MCodeHandler.cs:1531-1554). The test holds an update cycle,
/// so that the M24 still waits when DSF handles the abort of the macro, as on the printer. Without the reset of the code's cancellation token in that
/// case, the abort cancels the wait and the job stays paused while RRF prints on.
/// </para>
/// </remarks>
[TestFixture]
public class FilamentErrorPauseResume
{
    private FakeFirmwareHost? _host;

    private FakeFirmwareHost Host => _host!;

    private JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

    [TearDown]
    public async Task TearDown()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
            _host = null;
        }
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
            await Task.Delay(10);
        }
        return true;
    }

    [Test]
    public async Task FilamentErrorMacroPausesAndResumesTheJob()
    {
        _host = await FakeFirmwareHost.StartAsync(configureFirmware: firmware => firmware.EmulatePrinting = true, configureSettings: settings => settings.BufferedPrintCodes = 1);
        JobInvariants invariants = JobInvariants.Attach(Host);
        FakeFirmware.FakeFirmware firmware = Host.Firmware;
        await Host.ExecuteAsync("G1 H1 X0 Y0 Z0");
        Host.WriteMacro("pause.g", "M118 S\"pause\"\n");
        Host.WriteMacro("resume.g", "M118 S\"resume\"\n");
        Host.WriteMacro("filament-error.g", "M25\nM400\nM24\nM99\n");

        // The dwell runs until the print has been paused, so the event hits the job at a known code. DSF sends it again after the resume
        firmware.OnCode("G4", _ => firmware.GetSentPackets().Any(packet => packet.Request == Request.PrintPaused) ? FakeReply.Ok() : FakeReply.NotFinished);
        const string content = "G1 X1\nG4 P10\nG1 X2\nG1 X3\n";
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", "job.g"), content);
        Assert.That(await Host.ExecuteAsync("M32 \"job.g\""), Does.StartWith("File job.g selected for printing"));
        Assert.That(firmware.WaitUntil(f => f.GetExecutedCodes(CodeChannel.File).Any(code => code.Text == "G4 P10"), FakeFirmwareHost.DefaultTimeout), Is.True);
        await invariants.AssertStepAsync("job started");

        // Hold the next update cycle, so the M24 waits for the one after it
        firmware.HoldObjectModelReplies("global");
        firmware.ObjectModel.IncrementSeq("global");
        Assert.That(firmware.WaitUntil(f => f.HeldObjectModelRequests > 0, FakeFirmwareHost.DefaultTimeout), Is.True, "The update cycle did not ask for global");

        // Filament sensor reports noFilament (FilamentSensorStatus 3) on extruder 0
        Assert.That(firmware.RaiseEvent(FakeEventType.FilamentError, 0, 3), Is.True);
        Assert.That(firmware.WaitUntil(f => f.GetExecutedCodes(CodeChannel.Autopause).Any(code => code.Text == "M99"), FakeFirmwareHost.DefaultTimeout), Is.True, "M99 did not reach the firmware");
        Assert.That(firmware.GetExecutedCodes(CodeChannel.Autopause).Select(code => code.Text), Is.EqualTo(new[] { "M25", "M118 S\"pause\"", "M400", "M24", "M118 S\"resume\"", "M99" }));
        FakePacket paused = firmware.GetSentPackets().Single(packet => packet.Request == Request.PrintPaused);
        Assert.That(paused.PauseReason, Is.EqualTo(PrintPausedReason.User));
        Assert.That(paused.FilePosition, Is.EqualTo((uint)content.IndexOf("G4 P10", StringComparison.Ordinal)));
        Assert.That(firmware.PauseState, Is.EqualTo(FakePauseState.NotPaused), "RRF did not resume the print");

        // RRF sends the abort request for M99 with the next transfer, give DSF the time to abort the macro while the M24 waits
        await Task.Delay(500);
        firmware.ReleaseObjectModelReplies();
        await invariants.AssertStepAsync("update cycle released after the event macro resumed the print and returned");

        Assert.That(await WaitForAsync(() => !Jobs.IsPaused), Is.True, "DSF kept the job paused after the event macro resumed it and returned with M99");
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "The job did not finish");
        Assert.That(firmware.WaitUntil(f => !f.IsPrinting && f.QueuedEventCount == 0, FakeFirmwareHost.DefaultTimeout), Is.True, "RRF did not finish the print or the event");
        Assert.That(firmware.GetExecutedCodes(CodeChannel.File).Select(code => code.Text), Is.EqualTo(new[] { "G1 X1", "G4 P10", "G4 P10", "G1 X2", "G1 X3", "M400" }));
        await invariants.AssertEndAsync("job.g");
    }
}
