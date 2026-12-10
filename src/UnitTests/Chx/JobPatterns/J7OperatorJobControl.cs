using System.Linq;
using System.Threading.Tasks;
using DuetAPI;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Chx.JobPatterns;

/// <summary>
/// J7 of design/job-path-regression-plan.md: the operator controls the job from DWC or the panel (HTTP channel) with M25, M24, M25.1 and M0, also
/// during a pause or a resume. pause.g, resume.g, cancel.g and the macros they call are the full macros of the pin
/// </summary>
/// <remarks>
/// The operator's M24 while RRF is pausing is part of J3 (<see cref="J2J3FilamentRecovery"/>). A pause that RRF reports while DSF waits to resume the
/// job (ST2) is covered by Codes/PauseWhileWaitingForResume.cs; here the operator's M25 comes while resume.g runs, which RRF refuses
/// </remarks>
[TestFixture]
public class J7OperatorJobControl : ChxJobScenario
{
    /// <summary>
    /// The operator's M25 pauses the job (GCodes2.cpp:1363-1405 at RRF 00da63feb) with pause.g on HTTP, the M24 resumes it with resume.g, and the job
    /// runs to its end
    /// </summary>
    [Test]
    public async Task OperatorPausesAndResumes()
    {
        await StartAsync();
        HoldJobMove();
        await StartJobAsync();
        WaitForJobBody();

        Assert.That(await Host.ExecuteAsync("M25"), Does.StartWith("Printing paused at"));
        await WaitForPauseAsync();
        await Invariants.AssertStepAsync("paused by the operator");

        await ResumeFromHttpAsync();
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync(JobFile);
        Assert.Multiple(() =>
        {
            Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(new[] { "pause.g", "resume.g" }));
            Assert.That(Messages, Has.One.EqualTo(JobEndEcho));
            Assert.That(Firmware.GetUnemulated(), Is.Empty);
        });
    }

    /// <summary>
    /// The operator's M25 while resume.g runs is refused, because RRF is resuming (GCodes2.cpp:1373-1377), and the resume goes on
    /// </summary>
    [Test]
    public async Task OperatorPauseDuringTheResumeIsRefused()
    {
        await StartAsync();
        HoldJobMove();
        await StartJobAsync();
        WaitForJobBody();
        Assert.That(await Host.ExecuteAsync("M25"), Does.StartWith("Printing paused at"));
        await WaitForPauseAsync();

        // Hold the first move of resume.g (:25) while the operator pauses again
        const string resumeMove = "G1 R1 X0 Y0 U0 F60000";
        Hold(CodeChannel.HTTP, "G1", resumeMove);
        ReleaseJobMove();
        Task<string> resume = Host.StartCode("M24");
        Assert.That(WaitForExecuted(CodeChannel.HTTP, resumeMove), Is.True, "resume.g did not start");
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.Resuming));

        // HTTP waits for its M24, so the second pause comes from another client
        Assert.That(await Host.ExecuteAsync("M25", CodeChannel.SBC), Is.EqualTo("Error: M25: Printing is already paused!\n"));
        Release(CodeChannel.HTTP, resumeMove);
        Assert.That(await resume.WaitAsync(FakeFirmwareHost.DefaultTimeout), Is.EqualTo("Printing resumed\n"));
        await Invariants.AssertStepAsync("resumed after the refused pause");
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync(JobFile);
        Assert.That(Messages, Has.One.EqualTo(JobEndEcho));
    }

    /// <summary>
    /// The operator cancels the paused job with M0: RRF runs cancel.g on HTTP (GCodes2.cpp:835-863) and DSF cancels the job (MCodeHandler.cs:106-163,
    /// JobProcessor.cs:1154-1176). stop.g does not run
    /// </summary>
    [Test]
    public async Task OperatorCancelsThePausedJob()
    {
        await StartAsync();
        HoldJobMove();
        await StartJobAsync();
        WaitForJobBody();
        Assert.That(await Host.ExecuteAsync("M25"), Does.StartWith("Printing paused at"));
        await WaitForPauseAsync();
        await Invariants.AssertStepAsync("paused by the operator");

        Assert.That(await Host.ExecuteAsync("M0"), Is.EqualTo("\n"));
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync();
        Assert.Multiple(() =>
        {
            Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(new[] { "pause.g", "cancel.g" }));
            Assert.That(MacroRequests(CodeChannel.File), Has.None.EqualTo("stop.g"));
            Assert.That(Messages, Has.One.StartsWith($"Cancelled printing file 0:/gcodes/{JobFile}"));
            Assert.That(Messages, Has.One.EqualTo("Cancelled job file"));
            Assert.That(Host.Model.Job.LastFileCancelled, Is.True);
            Assert.That(Firmware.GetUnemulated(), Is.Empty);
        });
    }

    /// <summary>
    /// The operator's M25.1 holds the job (feed hold, RRF reports held) and the M24 releases it (GCodes2.cpp:1227-1242); the job is not paused and runs
    /// to its end
    /// </summary>
    [Test]
    public async Task OperatorFeedHoldAndRelease()
    {
        await StartAsync();
        HoldJobMove();
        await StartJobAsync();
        WaitForJobBody();

        await Host.ExecuteAsync("M25.1");
        Assert.That(Firmware.WaitUntil(firmware => firmware.FeedHoldActive && firmware.ObjectModel.GetString("state.status") == "held", FakeFirmwareHost.DefaultTimeout), Is.True);
        await Invariants.AssertStepAsync("held by the operator");

        ReleaseJobMove();
        await Host.ExecuteAsync("M24");
        Assert.That(Firmware.WaitUntil(firmware => !firmware.FeedHoldActive, FakeFirmwareHost.DefaultTimeout), Is.True);
        await Invariants.AssertStepAsync("released by the operator");
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync(JobFile);
        Assert.Multiple(() =>
        {
            Assert.That(MacroRequests(CodeChannel.HTTP), Is.Empty);
            Assert.That(Messages, Has.One.EqualTo(JobEndEcho));
            Assert.That(Firmware.GetUnemulated(), Is.Empty);
        });
    }

    /// <summary>
    /// The operator cancels the held job with M0: RRF drops the held moves and the read-ahead of the job and runs cancel.g (GCodes2.cpp:835-863), DSF
    /// invalidates the job channels and cancels the job (MCodeHandler.cs:140-152)
    /// </summary>
    [Test]
    public async Task OperatorCancelsTheHeldJob()
    {
        await StartAsync();
        HoldJobMove();
        await StartJobAsync();
        WaitForJobBody();
        await Host.ExecuteAsync("M25.1");
        Assert.That(Firmware.WaitUntil(firmware => firmware.FeedHoldActive && firmware.ObjectModel.GetString("state.status") == "held", FakeFirmwareHost.DefaultTimeout), Is.True);

        Assert.That(await Host.ExecuteAsync("M0"), Is.EqualTo("\n"));
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync();
        Assert.Multiple(() =>
        {
            Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(new[] { "cancel.g" }));
            Assert.That(Firmware.GetSentPackets().Where(packet => packet.Request == Request.PrintPaused), Is.Empty);
            Assert.That(Messages, Has.One.StartsWith($"Cancelled printing file 0:/gcodes/{JobFile}"));
            Assert.That(Messages, Has.One.EqualTo("Cancelled job file"));
            Assert.That(Host.Model.Job.LastFileCancelled, Is.True);
            Assert.That(Firmware.FeedHoldActive, Is.False);
            Assert.That(Firmware.GetUnemulated(), Is.Empty);
        });
    }

    /// <summary>
    /// Pause, resume, cancel and stop macros that RRF requested on a channel
    /// </summary>
    private string[] MacroRequests(CodeChannel channel) =>
        [.. Firmware.GetSentPackets().Where(packet => packet.Request == Request.ExecuteMacro && packet.Channel == channel && packet.Text is "pause.g" or "resume.g" or "cancel.g" or "stop.g")
            .Select(packet => packet.Text)];
}
