using System.Linq;
using System.Threading.Tasks;
using DuetAPI;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Chx.JobPatterns;

/// <summary>
/// J8 of design/job-path-regression-plan.md: M99 and abort in macros while a job runs
/// </summary>
/// <remarks>
/// <para>
/// M99 right after a job control code is covered elsewhere: after M24 in filament-error.g:164-165 (ST1) by <see cref="MfmRecoveryJobVirtual"/> and
/// Codes/FilamentErrorPauseResume.cs, after M0 and M2 in start.g and print/prepare.g by <see cref="J4JobStartStops"/> (JP1), after M25 in
/// filament-error.g:136 and :158 by <see cref="J1EventMacroPauses"/> and <see cref="J2J3FilamentRecovery"/>.
/// </para>
/// <para>
/// The abort lines of the homing macros (homeall.g:7, homex.g:27, homey.g:36, homez.g:7, homeu.g:12) only run while state.status is "starting", i.e.
/// while config.g runs, never in a job. The scenario runs the abort of homex.g:27 without that guard from a G28 of the job, to show what an abort in a
/// macro of the job does to it.
/// </para>
/// </remarks>
[TestFixture]
public class J8MacroReturnAndAbort : ChxJobScenario
{
    /// <summary>
    /// driver-error.g:10-11: with closed loop homing marked as running the event macro returns at once with M99, the job is not paused and runs to its
    /// end
    /// </summary>
    [Test]
    public async Task EventMacroReturnsWithoutPausing()
    {
        await StartAsync(model => model["global"]!["closed_loop_homing"] = 1431655765);
        WriteExcerpt("sys/driver-error.g", 20, "M25", (10, 11), (19, 20));
        HoldJobMove();
        await StartJobAsync();
        WaitForJobBody();

        Assert.That(Firmware.RaiseEvent(FakeEventType.DriverError, 0, 3072, "failed to maintain position", 51), Is.True);
        Assert.That(Firmware.WaitUntil(firmware => firmware.QueuedEventCount == 0 && firmware.IsIdle(CodeChannel.Autopause) &&
            firmware.GetSentPackets().Any(packet => packet.Request == Request.ExecuteMacro && packet.Text == "driver-error.g"), FakeFirmwareHost.DefaultTimeout), Is.True, "driver-error.g did not run");
        await Invariants.AssertStepAsync("driver-error.g returned");

        ReleaseJobMove();
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync(JobFile);
        Assert.Multiple(() =>
        {
            Assert.That(ExecutedCodes(CodeChannel.Autopause), Has.None.EqualTo("M25"));
            Assert.That(Firmware.GetSentPackets().Where(packet => packet.Request == Request.PrintPaused), Is.Empty);
            Assert.That(Messages, Has.One.EqualTo(JobEndEcho));
        });
    }

    /// <summary>
    /// homex.g:27 without the guard of :26: a G28 X of the job runs homex.g (the test handler lets RRF home X, see <see cref="FakeReply.Home"/>), whose
    /// abort makes DSF abort all files of File (KeywordHandler.cs:168-171). DSF aborts the job and tells RRF (PrintStopped with the reason Abort,
    /// JobProcessor.cs:846-850), RRF stops the print without stop.g (GCodes.cpp:5072-5124 at RRF 00da63feb), and no code of the job after the G28 runs
    /// </summary>
    [Test]
    public async Task AbortInAMacroOfTheJobAbortsTheJob()
    {
        await StartAsync();
        WriteExcerpt("sys/homex.g", 27, "abort", (27, 27));
        Firmware.OnCode("G28", _ => FakeReply.Home('X'));
        string job = JobContent.Replace("M400\n", "M400\nG28 X\n");
        await StartJobAsync(job);
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync();

        Assert.Multiple(() =>
        {
            Assert.That(Messages, Has.One.EqualTo("Error: homing refused - the machine is still starting (config.g)"));
            Assert.That(Messages, Has.One.EqualTo("Aborted job file"));
            Assert.That(Messages, Has.One.StartsWith($"Cancelled printing file 0:/gcodes/{JobFile}"));
            Assert.That(Firmware.GetSentPackets().Where(packet => packet.Request == Request.ExecuteMacro && packet.Channel == CodeChannel.File).Select(packet => packet.Text),
                Has.None.EqualTo("stop.g"));
            Assert.That(Firmware.GetReceivedCodes(CodeChannel.File).Where(code => !code.IsFromMacro).Select(code => code.Text), Has.None.EqualTo(FirstJobMove));
            Assert.That(Host.Model.Job.LastFileAborted, Is.True);
            Assert.That(Firmware.GetUnemulated(), Is.Empty);
        });
    }
}
