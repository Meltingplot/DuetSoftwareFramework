using System.Linq;
using System.Threading.Tasks;
using DuetAPI;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Chx.JobPatterns;

/// <summary>
/// J2 and J3 of design/job-path-regression-plan.md with the MFM auto-recovery of filament-error.g:138-165: the M25 at :145 arms the recovery that
/// pause.g runs while RRF is pausing (pause.g:38-44, mfm-recovery.g), a pass resumes with M24 and returns with M99 (:160-165), a failure stays paused
/// for the operator (:149-158)
/// </summary>
/// <remarks>
/// <para>
/// J2 with a passing recovery, M24 and M99 (ST1), is covered by <see cref="MfmRecoveryJobVirtual"/> (U11, the lab job M-5 with the full macros, two
/// recoveries) and by <see cref="Codes.FilamentErrorPauseResume"/> (the same chain with an object model update held during the M24). This fixture adds the
/// failed recovery, which leaves the job paused until the operator resumes it, and J3: the operator's M24 and M25 while pause.g runs the recovery.
/// </para>
/// <para>
/// The filament monitor reports the verdict of the recovery test through <see cref="FakeFirmware.FakeFirmware.SetFilamentMonitorPercentages"/>, as in U11.
/// The excerpt is filament-error.g:138-165, the hard pause branch after its tolerance checks (:95-136), which the scenario does not need.
/// </para>
/// </remarks>
[TestFixture]
public class J2J3FilamentRecovery : ChxJobScenario
{
    /// <summary>
    /// The recovery fails (avg and last at most 50 %, mfm-recovery.g:62-64): pause.g ends, RRF reports the pause, filament-error.g shows its S1 box and
    /// returns with M99 (:149-158) while the job stays paused. The operator resumes it and the job runs to its end
    /// </summary>
    [Test]
    public async Task FailedRecoveryStaysPausedUntilTheOperatorResumes()
    {
        await StartAsync();
        WriteExcerpt("sys/filament-error.g", 145, "M25", (138, 165));
        HoldJobMove();
        await StartJobAsync();
        WaitForJobBody();

        Firmware.SetFilamentMonitorPercentages(0, 30, 25);
        Assert.That(Firmware.RaiseEvent(FakeEventType.FilamentError, 0, 4, "too little movement", 20), Is.True);
        await WaitForPauseAsync();
        Assert.That(Firmware.WaitUntil(firmware => firmware.IsIdle(CodeChannel.Autopause), FakeFirmwareHost.DefaultTimeout), Is.True, "filament-error.g did not end");
        await Invariants.AssertStepAsync("paused after the failed recovery");

        Assert.Multiple(() =>
        {
            Assert.That(Messages, Has.One.EqualTo("MFM: auto-recovery FAILED (avg 30%, last 25%) — real issue"));
            Assert.That(ExecutedCodes(CodeChannel.Autopause), Has.None.EqualTo("M24"));
            Assert.That(ExecutedCodes(CodeChannel.Autopause), Has.One.Contains(": issue confirmed. Check filament and resume."), "The S1 box of filament-error.g:155");
            Assert.That(Firmware.ObjectModel.Get("global.mfm_recovery_result")!.GetValue<int>(), Is.EqualTo(2));
        });

        await ResumeFromHttpAsync();
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync(JobFile);
        Assert.That(Messages, Has.One.EqualTo(JobEndEcho));
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// J3: while pause.g runs the recovery RRF is pausing. The operator's M24 is ignored (GCodes2.cpp:1243-1246 at RRF 00da63feb) and DSF does not resume
    /// the job that it does not have paused yet (MCodeHandler.cs:1531-1554, JobProcessor.cs:1010-1032). The operator's M25 is refused with "Printing is
    /// already paused!" (GCodes2.cpp:1373-1377). The recovery passes, filament-error.g resumes with M24 and M99 and the job runs to its end
    /// </summary>
    [Test]
    public async Task OperatorM24AndM25DuringTheRecoveryChangeNothing()
    {
        await StartAsync();
        WriteExcerpt("sys/filament-error.g", 145, "M25", (138, 165));
        HoldJobMove();
        await StartJobAsync();
        WaitForJobBody();

        // Hold the purge of the recovery test (mfm-recovery.g:38, "G1 E40 F60") while the test acts as the operator
        const string purge = "G1 E40 F60";
        Hold(CodeChannel.Autopause, "G1", purge);
        Firmware.SetFilamentMonitorPercentages(0, 99, 96);
        Assert.That(Firmware.RaiseEvent(FakeEventType.FilamentError, 0, 4, "too little movement", 20), Is.True);
        Assert.That(WaitForExecuted(CodeChannel.Autopause, purge), Is.True, "The recovery did not start");
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.Pausing));
        Assert.That(Firmware.ObjectModel.GetString("state.status"), Is.EqualTo("pausing"));

        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("\n"));
        Assert.That(await Host.ExecuteAsync("M25"), Is.EqualTo("Error: M25: Printing is already paused!\n"));
        await Invariants.AssertStepAsync("operator M24 and M25 during the recovery");
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.Pausing));

        Release(CodeChannel.Autopause, purge);
        ReleaseJobMove();
        Assert.That(Firmware.WaitUntil(firmware => firmware.IsIdle(CodeChannel.Autopause) && firmware.PauseState == FakePauseState.NotPaused, System.TimeSpan.FromSeconds(30)), Is.True,
            "filament-error.g did not resume the job");
        await Invariants.AssertStepAsync("resumed by filament-error.g");
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync(JobFile);

        Assert.Multiple(() =>
        {
            Assert.That(Messages, Has.One.EqualTo("MFM: auto-recovery OK (avg 99%, last 96%) — false positive"));
            Assert.That(Messages, Has.One.EqualTo("Aborted macro file filament-error.g"));
            Assert.That(Messages, Has.One.EqualTo(JobEndEcho));
            Assert.That(Firmware.GetUnemulated(), Is.Empty);
        });
    }
}
