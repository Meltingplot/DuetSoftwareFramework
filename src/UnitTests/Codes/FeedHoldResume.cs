using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer.Files;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Codes;

/// <summary>
/// M24 on a paused job when it only releases a feed hold (upstream ae85dd5b5, "M24 that only releases a feed hold keeps a paused job
/// paused", with RRF 2092f4148).
/// </summary>
/// <remarks>
/// <para>
/// DSF resumes a paused job only when an M24 has been executed: MCodeHandler.CodeExecutedAsync calls JobProcessor.Resume
/// (MCodeHandler.cs:1521-1554, JobProcessor.cs:1041-1063).
/// </para>
/// <para>
/// Since RRF 2092f4148, an M24 during a feed hold only releases the hold, and a paused print stays paused until an M24 of its own.
/// So when the job is paused, DSF first waits for a full object model update. It leaves the job paused while RRF reports
/// held, resuming, pausing or paused (MCodeHandler.cs:1528-1539). Before ae85dd5b5, every successful M24 resumed the job.
/// </para>
/// <para>
/// The fake firmware does not pause prints itself, so the test pauses the job as LinkService.HandlePrintPaused does. It then holds
/// state.status at the value RRF would report after the M24 (FakeObjectModel.AutoStatus off). CodeExecutedAsync runs before the
/// reply of the code is returned, so the job state right after the reply is the one DSF has decided on.
/// </para>
/// </remarks>
[TestFixture]
public class FeedHoldResume
{
    private FakeFirmwareHost? _host;
    private JobInvariants? _invariants;

    private FakeFirmwareHost Host => _host!;

    /// <summary>
    /// Job invariants I1 to I5 (U3 of design/job-path-regression-plan.md)
    /// </summary>
    private JobInvariants Invariants => _invariants!;

    private JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

    [TearDown]
    public async Task TearDown()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
            _host = null;
        }
        _invariants = null;
    }

    private string[] JobCodes() => [.. Host.Firmware.GetExecutedCodes(CodeChannel.File).Select(code => code.Text)];

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using CancellationTokenSource cts = new(FakeFirmwareHost.DefaultTimeout);
        while (!condition())
        {
            await Task.Delay(10, cts.Token);
        }
    }

    /// <summary>
    /// Start a job and pause it after its dwell as RRF would report it (LinkService.cs:890-908, as JobFiles.PauseAndResume does)
    /// </summary>
    private async Task StartPausedJobAsync()
    {
        // One buffered print code, so that JobProcessor reads a code only after the previous one finished and the held dwell stops the job
        _host = await FakeFirmwareHost.StartAsync(configureSettings: settings => settings.BufferedPrintCodes = 1);
        _invariants = JobInvariants.Attach(Host);
        using ManualResetEventSlim release = new();
        Host.Firmware.OnCode("G4", _ => release.IsSet ? FakeReply.Ok() : FakeReply.NotFinished);
        string content = "G1 X1\nG4 P1\nG1 X2\nG1 X3\n";
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", "job.g"), content);

        Assert.That(await Host.ExecuteAsync("M32 \"job.g\""), Is.EqualTo("\n"));
        Assert.That(Host.Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.File).Any(code => code.Text == "G4 P1"), FakeFirmwareHost.DefaultTimeout), Is.True);

        using (Jobs.Lock())
        {
            Jobs.Pause(content.IndexOf("G1 X2", StringComparison.Ordinal), null, PrintPausedReason.User);
        }
        release.Set();
        await WaitForAsync(() => Jobs.IsPaused && !Jobs.IsProcessing);
    }

    /// <summary>
    /// Report the given machine status from now on
    /// </summary>
    private void ReportStatus(string status)
    {
        Host.Firmware.ObjectModel.AutoStatus = false;
        Host.Firmware.ObjectModel.Set("state.status", status);
    }

    [TestCase("held")]
    [TestCase("paused")]
    [TestCase("pausing")]
    [TestCase("resuming")]
    public async Task M24ThatOnlyReleasesAHoldKeepsThePausedJobPaused(string statusAfterM24)
    {
        await StartPausedJobAsync();

        // RRF still reports the print as held or paused after the M24, so the M24 has only released the hold
        ReportStatus(statusAfterM24);
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("\n"));
        Assert.That(Jobs.IsPaused, Is.True, $"DSF resumed the paused job although RRF reports {statusAfterM24} after the M24");

        await Task.Delay(200);
        Assert.That(JobCodes(), Is.EqualTo(new[] { "G1 X1", "G4 P1" }), "The job sent codes after the M24");
        using (await Host.Model.AccessReadOnlyAsync())
        {
            Assert.That(Host.Model.State.Status.ToString(), Is.EqualTo(statusAfterM24).IgnoreCase, "DSF decided on a status other than the one the fake firmware reported");
        }

        // No step check: the test sets the status RRF reports after the M24 as it likes, and held (status only) and pausing (with DSF paused) are no
        // states that I2 can compare
        await Invariants.AssertEndWithJobPausedAsync();
    }

    [Test]
    public async Task SecondM24ResumesThePausedJob()
    {
        await StartPausedJobAsync();

        // First M24: the hold is released and the print stays paused
        ReportStatus("paused");
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("\n"));
        Assert.That(Jobs.IsPaused, Is.True, "The first M24 resumed the paused job");
        await Invariants.AssertStepAsync("first M24");

        // Second M24: RRF has resumed the print by the time it completes the code. A resuming M24 runs resume.g and completes in state
        // resuming3, which sets pauseState back to notPaused (RRF src/GCodes/GCodes4.cpp:750-751) before the reply goes out once the
        // state is normal again (GCodes4.cpp:2018-2027). So DSF sees the print running and resumes the job
        ReportStatus("processing");
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("\n"));
        Assert.That(Jobs.IsPaused, Is.False, "The second M24 did not resume the paused job");
        await Invariants.AssertStepAsync("second M24");

        await WaitForAsync(() => !Jobs.IsFileSelected);
        Assert.That(JobCodes(), Is.EqualTo(new[] { "G1 X1", "G4 P1", "G1 X2", "G1 X3", "M400" }));
        await Invariants.AssertEndAsync("job.g");
    }

    /// <summary>
    /// M24 that resumes the print while an update cycle is in progress that read state.status before the M24 (upstream 54373de5d, "Fixed full model
    /// update waits returning stale data")
    /// </summary>
    /// <remarks>
    /// <para>
    /// An update cycle reads the live fields, state.status among them, before the changed keys (UpdateService.cs:283, :296-331) and notifies the
    /// waiters at its end (:334). Before 54373de5d, WaitForFullUpdateAsync returned at the end of the cycle in progress, so CodeExecutedAsync of the M24
    /// read the status "paused" from before the M24 and kept the job paused. Now it waits for a cycle that started after the call (ObjectModel.cs:627-637,
    /// UpdateService.cs:229).
    /// </para>
    /// <para>
    /// The test holds a cycle at its query of the changed key global, after it has read "paused". The fake firmware resumes the print when it executes
    /// the M24, and the test releases the cycle while the M24 waits for the update. If DSF had not started to wait yet at the release, the old code
    /// would pass too: the timing can only hide the bug, it cannot fail the fixed code.
    /// </para>
    /// </remarks>
    [Test]
    public async Task M24ResumeWaitsForAnUpdateStartedAfterIt()
    {
        await StartPausedJobAsync();
        ReportStatus("paused");
        await Host.Model.WaitForFullUpdateAsync();

        // Hold the next update cycle after it has read the live status "paused"
        Host.Firmware.HoldObjectModelReplies("global");
        Host.Firmware.ObjectModel.IncrementSeq("global");
        Assert.That(Host.Firmware.WaitUntil(firmware => firmware.HeldObjectModelRequests > 0, FakeFirmwareHost.DefaultTimeout), Is.True, "The update cycle did not ask for global");

        // RRF resumes the print when it executes the M24 and replies once the print is running again (RRF src/GCodes/GCodes4.cpp:750-751, :2018-2027)
        Host.Firmware.OnCode("M24", _ =>
        {
            Host.Firmware.ObjectModel.Set("state.status", "processing");
            return FakeReply.Ok();
        });
        Task<string> m24 = Host.StartCode("M24");
        Assert.That(Host.Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.HTTP).Any(code => code.Text == "M24"), FakeFirmwareHost.DefaultTimeout), Is.True, "M24 did not reach the firmware");
        await Task.Delay(500);
        Assert.That(m24.IsCompleted, Is.False, "M24 completed while the update cycle was held, so it did not wait for an update");

        // The held cycle completes with the status it read before the M24
        Host.Firmware.ReleaseObjectModelReplies();
        Assert.That(await m24.WaitAsync(FakeFirmwareHost.DefaultTimeout), Is.EqualTo("\n"));
        Assert.That(Jobs.IsPaused, Is.False, "DSF kept the job paused with the status of an update that read it before the M24");
        await Invariants.AssertStepAsync("M24 completed");

        await WaitForAsync(() => !Jobs.IsFileSelected);
        Assert.That(JobCodes(), Is.EqualTo(new[] { "G1 X1", "G4 P1", "G1 X2", "G1 X3", "M400" }));
        await Invariants.AssertEndAsync("job.g");
    }
}
