using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using DuetAPI;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Chx.JobPatterns;

/// <summary>
/// J1 of design/job-path-regression-plan.md: an event macro pauses the job with M25 and goes on after the pause. RRF runs the macro of an event on the
/// Autopause channel (GCodes3.cpp:1605-1658 at RRF 00da63feb). Its M25 pauses the print (GCodes2.cpp:1363-1405), runs pause.g on the same channel
/// (GCodes4.cpp:558-567) and reports PrintPaused when pause.g has ended (GCodes4.cpp:584-611), so the macro goes on in the paused state. The operator
/// resumes from DWC (J7) and the job runs to its end
/// </summary>
[TestFixture]
public class J1EventMacroPauses : ChxJobScenario
{
    /// <summary>
    /// The event macros whose M25 is their last job control code. driver-error.g and heater-fault.g skip the M25 when no job runs, the expansion
    /// macros echo the text of the event first, which the fake firmware builds like Event::GetTextDescription (Event.cpp:173-292). heater-fault.g goes
    /// on with its watch loop (:10-14), which ends at once while heater 0 is not faulty
    /// </summary>
    private static IEnumerable<TestCaseData> EventMacros()
    {
        // driver-error.g:19-20, the closed loop homing and the not homed cases before it return early (:10-14)
        yield return new TestCaseData(FakeEventType.DriverError, 0u, 3072u, "failed to maintain position", 51u, "sys/driver-error.g", 20, new[] { (19, 20) }, null)
            .SetName("DriverErrorMacroPausesTheJob");
        // heater-fault.g:4-14
        yield return new TestCaseData(FakeEventType.HeaterFault, 1u, 1u, "temperature rising too slowly", 0u, "sys/heater-fault.g", 7, new[] { (4, 14) }, null)
            .SetName("HeaterFaultMacroPausesTheJob");
        // expansion-timeout.g:1-4
        yield return new TestCaseData(FakeEventType.ExpansionTimeout, 0u, 0u, "", 20u, "sys/expansion-timeout.g", 4, new[] { (1, 4) }, "Error: Expansion board 20 stopped sending status")
            .SetName("ExpansionTimeoutMacroPausesTheJob");
        // expansion-reconnect.g:1-4
        yield return new TestCaseData(FakeEventType.ExpansionReconnect, 0u, 1u, "", 20u, "sys/expansion-reconnect.g", 4, new[] { (1, 4) }, "Error: Expansion board 20 reconnected after loss of communication")
            .SetName("ExpansionReconnectMacroPausesTheJob");
    }

    [TestCaseSource(nameof(EventMacros))]
    public async Task EventMacroPausesTheJob(FakeEventType type, uint device, uint param, string text, uint board, string macro, int codeLine, (int, int)[] lines, string? echo)
    {
        await StartAsync();
        WriteExcerpt(macro, codeLine, "M25", lines);
        HoldJobMove();
        await StartJobAsync();
        WaitForJobBody();

        Assert.That(Firmware.RaiseEvent(type, device, param, text, board), Is.True);
        await WaitForPauseAsync();
        Assert.That(Firmware.WaitUntil(firmware => firmware.IsIdle(CodeChannel.Autopause), FakeFirmwareHost.DefaultTimeout), Is.True, $"{macro} did not end");
        await Invariants.AssertStepAsync($"paused by {macro}");

        await ResumeFromHttpAsync();
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync(JobFile);

        Assert.Multiple(() =>
        {
            Assert.That(ExecutedCodes(CodeChannel.Autopause), Has.One.EqualTo("M25"));
            Assert.That(Firmware.GetSentPackets().Where(packet => packet.Request == DuetControlServer.Link.Protocol.FirmwareRequests.Request.ExecuteMacro && packet.Channel == CodeChannel.Autopause)
                .Select(packet => packet.Text[(packet.Text.LastIndexOf('/') + 1)..]), Is.EqualTo(new[] { macro[(macro.LastIndexOf('/') + 1)..], "pause.g" }));
            if (echo is not null)
            {
                Assert.That(Messages, Has.One.EqualTo(echo));
            }
            Assert.That(Messages, Has.One.EqualTo(JobEndEcho));
            Assert.That(Messages, Has.One.EqualTo("Finished job file"));
            // The text of a driver error (param.S, Event::GetTextDescription) is not emulated, the excerpt does not read it
            Assert.That(Firmware.GetUnemulated().Where(item => item != "Status text of a driver_error event"), Is.Empty);
        });
    }

    /// <summary>
    /// filament-error.g:124-136: the second relapse within 50 mm of an auto-resume pauses with M25 and leaves the job to the operator. The codes after
    /// the M25 (:133-136) run once pause.g has ended, the message box is S1 and needs no answer (GCodes3.cpp DoMessageBox, non-blocking modes)
    /// </summary>
    [Test]
    public async Task FilamentErrorRelapsePausesAndGoesOn()
    {
        await StartAsync(model =>
        {
            // One relapse counted after an auto-resume, :124-126 counts the second one
            model["global"]!["mfm_recovery_relapses"] = 1;
            model["global"]!["mfm_recovery_resume_time"] = 1;
        });
        WriteExcerpt("sys/filament-error.g", 132, "M25", (124, 136));
        HoldJobMove();
        await StartJobAsync();
        WaitForJobBody();

        List<FakePauseState> statesAfterPause = [];
        Firmware.OnCode("M400", code =>
        {
            if (code.Channel == CodeChannel.Autopause)
            {
                statesAfterPause.Add(Firmware.PauseState);
            }
            return null;
        });
        // The auto-resume was 10 mm of filament ago
        Firmware.ObjectModel.Set("global.mfm_recovery_resume_pos", JsonValue.Create(Firmware.ObjectModel.Get("move.extruders[0].position")!.GetValue<double>() - 10));
        Assert.That(Firmware.RaiseEvent(FakeEventType.FilamentError, 0, 4, "too little movement", 20), Is.True);
        await WaitForPauseAsync();
        Assert.That(Firmware.WaitUntil(firmware => firmware.IsIdle(CodeChannel.Autopause), FakeFirmwareHost.DefaultTimeout), Is.True, "filament-error.g did not end");
        await Invariants.AssertStepAsync("paused by the relapse");

        Assert.Multiple(() =>
        {
            string[] codes = ExecutedCodes(CodeChannel.Autopause);
            int pause = System.Array.IndexOf(codes, "M25");
            Assert.That(pause, Is.Not.Negative);
            Assert.That(codes.Skip(pause + 1).Where(code => code is "M400" or "T-1 P0" || code.StartsWith("M291 ")), Has.Some.EqualTo("T-1 P0"));
            Assert.That(statesAfterPause.LastOrDefault(), Is.EqualTo(FakePauseState.Paused), "The M400 after the M25 did not run in the paused state");
            Assert.That(Firmware.ObjectModel.Get("global.mfm_recovery_relapses")!.GetValue<int>(), Is.Zero, "filament-error.g:131 did not run");
        });

        await ResumeFromHttpAsync();
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync(JobFile);
        Assert.That(Messages, Has.One.EqualTo(JobEndEcho));
    }

    /// <summary>
    /// filament-error.g:167-175: other filament errors (P=3, 7, 8) echo, show an S1 message box and pause with M25 as the last code
    /// </summary>
    [Test]
    public async Task FilamentErrorFallbackPausesTheJob()
    {
        await StartAsync();
        WriteExcerpt("sys/filament-error.g", 175, "M25", (167, 175));
        HoldJobMove();
        await StartJobAsync();
        WaitForJobBody();

        Assert.That(Firmware.RaiseEvent(FakeEventType.FilamentError, 0, 3, "noDataReceived", 20), Is.True);
        await WaitForPauseAsync();
        Assert.That(Firmware.WaitUntil(firmware => firmware.IsIdle(CodeChannel.Autopause), FakeFirmwareHost.DefaultTimeout), Is.True, "filament-error.g did not end");
        await Invariants.AssertStepAsync("paused by the fallback");
        Assert.That(Messages, Has.One.EqualTo("Filament error: 3 on sensor 0 - paused"));

        await ResumeFromHttpAsync();
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync(JobFile);
        Assert.That(Messages, Has.One.EqualTo(JobEndEcho));
    }
}
