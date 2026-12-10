using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using DuetAPI;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Chx.JobPatterns;

/// <summary>
/// J5 and J6 of design/job-path-regression-plan.md: macros on other channels act on a running job. daemon.g raises an event with M957 (J5), and the
/// machine tick starts a macro on the HTTP channel with M98.1 S0 W500 (J6)
/// </summary>
[TestFixture]
public class J5J6MacrosOnOtherChannels : ChxJobScenario
{
    /// <summary>
    /// J5, daemon.g:325 and :361: the net-feed watchdog raises the filament error P=4 while the job prints. RRF queues the event (M957,
    /// GCodes3.cpp:1566-1601 at RRF 00da63feb) and runs filament-error.g on the Autopause channel (GCodes3.cpp:1605-1658). filament-error.g takes the
    /// watchdog form (filament-error.g:27-29, the test sets global.mfm_feed_stall as daemon.g:360 does), pauses with the auto-recovery (:143-147) and,
    /// as the recovery passes, resumes with M24 and M99 (:160-165). The job runs to its end. RRF requests daemon.g on its own channel
    /// (GCodes.cpp:713-729), the test does it at once instead of after the 10 s of RRF
    /// </summary>
    [Test]
    public async Task DaemonWatchdogPausesAndRecoversTheJob()
    {
        await StartAsync();
        WriteExcerpt("sys/daemon.g", 361, "M957", (325, 325), (361, 361));
        HoldJobMove();
        await StartJobAsync();
        WaitForJobBody();

        Firmware.ObjectModel.Set("global.mfm_feed_stall", 0.1);
        Firmware.SetFilamentMonitorPercentages(0, 99, 96);
        Firmware.RequestMacro(CodeChannel.Daemon, "daemon.g");
        Assert.That(WaitForExecuted(CodeChannel.Daemon, "M957 E\"filament_error\" D0 B20 P4"), Is.True, "daemon.g did not raise the event");
        Assert.That(Firmware.WaitUntil(firmware => firmware.PauseState != FakePauseState.NotPaused, System.TimeSpan.FromSeconds(30)), Is.True, "The event did not pause the job");

        ReleaseJobMove();
        Assert.That(Firmware.WaitUntil(firmware => firmware.PauseState == FakePauseState.NotPaused && firmware.IsIdle(CodeChannel.Autopause), System.TimeSpan.FromSeconds(30)), Is.True,
            "filament-error.g did not resume the job");
        await Invariants.AssertStepAsync("resumed by filament-error.g");
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync(JobFile);

        Assert.Multiple(() =>
        {
            Assert.That(Firmware.ObjectModel.Get("global.mfm_feed_stall")!.ToJsonString(), Is.EqualTo("-1"), "filament-error.g:29 did not take the watchdog form");
            Assert.That(Messages, Has.One.EqualTo("MFM: auto-recovery OK (avg 99%, last 96%) — false positive"));
            Assert.That(Messages, Has.One.EqualTo("Aborted macro file filament-error.g"));
            Assert.That(Messages, Has.One.EqualTo("Printing resumed"));
            Assert.That(Messages, Has.One.EqualTo(JobEndEcho));
            Assert.That(Firmware.GetUnemulated(), Is.Empty);
        });
    }

    /// <summary>
    /// J6, trigger8.g:34-35, self-test/tick.g:56-59: the machine tick starts the self-test flow on the HTTP channel with M98.1 S0 W500 (DSF,
    /// MCodeHandler.cs:655-727). tick.g does so only on an idle machine (tick.g:36, :48), so in a job it never runs; the scenario runs the call without
    /// that gate to show what the channel switch does to a running job. The flow refuses to run during a job (macros/meltingplot/maintenance/self-test,
    /// "a print job is running"), M98.1 reports that it started it (result 0, no warning of :59), and the job runs to its end
    /// </summary>
    [Test]
    public async Task TickStartsTheSelfTestFlowOnHttpDuringTheJob()
    {
        await StartAsync(model => model["global"]!["self_test_wake"] = 0);
        WriteExcerpt("sys/trigger8.g", 35, "M98", (34, 35));
        WriteExcerpt("sys/meltingplot/self-test/tick.g", 56, "M98.1", (56, 59));
        HoldJobMove();
        await StartJobAsync();
        WaitForJobBody();

        Firmware.FireTrigger(8);
        Assert.That(await WaitForAsync(() => Messages.Contains("Error: a print job is running - abort!"), System.TimeSpan.FromSeconds(30)), Is.True,
            "The self-test flow did not run on HTTP");
        Assert.That(Firmware.WaitUntil(firmware => firmware.IsIdle(CodeChannel.Trigger) && firmware.IsIdle(CodeChannel.HTTP), FakeFirmwareHost.DefaultTimeout), Is.True);
        await Invariants.AssertStepAsync("self-test flow started on HTTP");

        ReleaseJobMove();
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync(JobFile);

        Assert.Multiple(() =>
        {
            Assert.That(Messages, Has.None.Contains("the flow could not be started"));
            Assert.That(Firmware.ObjectModel.Get("global.self_test_can_start")!.GetValue<bool>(), Is.EqualTo(ChxConfig.LabPrinterModel()["global"]!["self_test_can_start"]!.GetValue<bool>()));
            Assert.That(Messages, Has.One.EqualTo(JobEndEcho));
            Assert.That(Firmware.GetUnemulated(), Is.Empty);
        });
    }
}
