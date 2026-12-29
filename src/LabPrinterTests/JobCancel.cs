using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using NUnit.Framework;

namespace LabPrinterTests;

/// <summary>
/// K34 of design/open-findings.md on the hardware: M0 from another channel for a paused job, alone and crossing an M24. The job contains only G4 and
/// <c>set global.labTest...</c>
/// </summary>
/// <remarks>
/// Why nothing moves or heats (chx350-config of image 0.1.0-rc.92, RRF 31604550c):
/// - start.g does not run: M26 sets a file position other than 0, and M24 runs start.g only for a print from the start (GCodes2.cpp, fromStart)
/// - pause.g and resume.g do not run, because RRF needs all axes homed for them (GCodes4.cpp:563, GCodes2.cpp:1287). The tests require that no axis is homed
/// - cancel.g and stop.g run print/finish.g, which retracts only with a tool selected and parks only when both door switches have been checked. Both is
///   required not to be the case, and the doors have to be closed, because the macros wait for that with a message box
/// - The doors must stay closed: opening and closing both switches to automatic mode
/// A pause writes sys/resurrect.g. The tests delete it unless it was there before. The plugins see and may record the test jobs
/// </remarks>
[TestFixture, Category("Approval"), Explicit("Needs Tim's approval for each run")]
public class JobCancel : LabTest
{
    private const string Directory = "0:/gcodes/lab-tests/cancel";
    private const string GlobalsMacro = $"{Lab.MacroDirectory}/cancel-globals.g";
    private const string AsDsf = ApprovalHelpers.AsDsf;

    /// <summary>
    /// First line of the test files. M26 skips it, so that start.g does not run
    /// </summary>
    private const string FirstLine = "; lab printer test: skipped with M26\n";

    private static readonly TimeSpan StateTimeout = TimeSpan.FromSeconds(30);

    private readonly List<string> _files = [];
    private string? _resurrectFile;

    [SetUp]
    public async Task RequireNoMotionAsync()
    {
        string sd = await ApprovalHelpers.GetSdDirectoryAsync();
        await ApprovalHelpers.RequirePython3Async();

        (string homed, int tool) = Lab.Read(Session, model => (string.Concat(model.Move.Axes.Where(axis => axis.Homed).Select(axis => axis.Letter)), model.State.CurrentTool));
        if (homed.Length > 0 || tool != -1)
        {
            Assert.Ignore($"Homed axes \"{homed}\", tool {tool}: pause.g, resume.g and finish.g would move the machine");
        }
        foreach ((string key, string expected) in new[] { ("global.machine_mode", "default"), ("global.door_left_switch_checked", "2863311530"),
                     ("global.door_right_switch_checked", "2863311530"), ("sensors.gpIn[2].value", "1"), ("sensors.gpIn[3].value", "1") })
        {
            string value = (await QueryAsync(key)).ToString();
            if (value != expected)
            {
                Assert.Ignore($"{key} is {value}, not {expected}: finish.g would park the machine, or cancel.g would wait for a door");
            }
        }

        string resurrectFile = $"{sd}/sys/resurrect.g";
        bool exists = (await Lab.RunOnSbcAsync($"{AsDsf} test -e '{resurrectFile}' && echo yes || echo no")).Trim() == "yes";
        _resurrectFile = exists ? null : resurrectFile;
    }

    [TearDown]
    public async Task CleanUpAsync()
    {
        if (!Lab.IsConfigured || _files.Count == 0)
        {
            return;
        }

        if (!Lab.Read(Session, Lab.IsIdle))
        {
            await SendCodeAsync("M25", 30);
            await SendCodeAsync("M0", 30);
            await Lab.TryWaitForModelAsync(Session, Lab.IsIdle, StateTimeout);
        }
        foreach (string file in _files)
        {
            await Lab.DeleteAsync(Session, file);
        }
        _files.Clear();
        await Lab.DeleteAsync(Session, Directory);
        await Lab.DeleteAsync(Session, "0:/gcodes/lab-tests");
        if (_resurrectFile is not null)
        {
            await Lab.RunOnSbcAsync($"{AsDsf} rm -f '{_resurrectFile}'");
        }
    }

    /// <summary>
    /// M0 ends a paused job in RRF and DSF, as cancelled and not as aborted, nothing of the job runs any more, and the next job runs to its end
    /// </summary>
    [Test]
    public async Task M0CancelsAPausedJob()
    {
        string file = await StartJobAsync("cancel", 600);
        await PauseAsync();

        Assert.That(await SendCodeAsync("M0", 30), Does.Not.Contain("Error"));
        await AssertCancelledAsync(file);

        string next = await StartJobAsync("next", 50);
        await Lab.WaitForModelAsync(Session, model => model.Job.LastFileName == next && Lab.IsIdle(model), StateTimeout, "the next job to end");
        (bool cancelled, bool aborted) = Lab.Read(Session, model => (model.Job.LastFileCancelled, model.Job.LastFileAborted));
        int ticks = await GetTicksAsync();
        Assert.Multiple(() =>
        {
            Assert.That(cancelled, Is.False, "The next job counts as cancelled");
            Assert.That(aborted, Is.False, "The next job counts as aborted");
            Assert.That(ticks, Is.EqualTo(50), "The next job did not run to its end");
        });
    }

    /// <summary>
    /// An M24 from another channel around the M0. Either order is fine, but DSF and RRF must agree: the job is cancelled and stays so, or it goes on and
    /// the M0 is refused. Before the fix DSF could end the job while RRF resumed it, or feed RRF nothing while it was printing
    /// </summary>
    /// <param name="resumeDelay">Time from the start of the M0 client to the start of the M24 client in ms, negative if the M24 goes first</param>
    [TestCase(-60)]
    [TestCase(-20)]
    [TestCase(0)]
    [TestCase(0)]
    [TestCase(20)]
    [TestCase(60)]
    [TestCase(300)]
    [TestCase(1000)]
    public async Task ResumeCrossingTheCancel(int resumeDelay)
    {
        string file = await StartJobAsync("cross", 600);
        await PauseAsync();

        string output = await Lab.RunOnSbcAsync($$"""
            script=$(cat <<'EOF'
            {{ApprovalHelpers.IpcCodeScript}}
            EOF
            )
            (sleep {{Seconds(-resumeDelay)}}; echo "M0 $(sudo -n timeout 60 python3 -I -c "$script" M0 Telnet)") &
            (sleep {{Seconds(resumeDelay)}}; echo "M24 $(sudo -n timeout 60 python3 -I -c "$script" M24 SBC)") &
            wait
            """);
        TestContext.Progress.WriteLine($"M24 {resumeDelay} ms after M0: {output.Trim().ReplaceLineEndings(" | ")}");

        if (output.Contains("Pause the print before attempting to cancel it"))
        {
            // The M24 came first. The job goes on in both, so its codes keep running
            await Lab.WaitForModelAsync(Session, model => model.State.Status == MachineStatus.Processing && model.Job.File.FileName == file, StateTimeout, "the job to go on");
            int before = await GetTicksAsync();
            await Task.Delay(TimeSpan.FromSeconds(2));
            Assert.That(await GetTicksAsync(), Is.GreaterThan(before), "RRF reports a print, but the job does not go on");
            await PauseAsync();
            Assert.That(await SendCodeAsync("M0", 30), Does.Not.Contain("Error"));
        }
        await AssertCancelledAsync(file);
    }

    private static string Seconds(int milliseconds) => FormattableString.Invariant($"{Math.Max(milliseconds, 0) / 1000.0:0.000}");

    /// <summary>
    /// Start a job of the given number of steps, 100 ms each, without start.g and wait until it runs
    /// </summary>
    private async Task<string> StartJobAsync(string name, int steps)
    {
        await ApprovalHelpers.SetGlobalsAsync(Session, GlobalsMacro, ("labTestCancelTicks", "0"));

        StringBuilder content = new(FirstLine);
        for (int i = 1; i <= steps; i++)
        {
            content.Append($"G4 P100\nset global.labTestCancelTicks = {i}\n");
        }
        string file = $"{Directory}/{DateTime.UtcNow:HHmmssfff}-{name}.g";
        _files.Add(file);
        await Lab.UploadAsync(Session, file, content.ToString());

        Assert.That(await SendCodeAsync($"M23 \"{file}\""), Does.Not.Contain("Error"));
        Assert.That(await SendCodeAsync($"M26 S{FirstLine.Length}"), Does.Not.Contain("Error"));
        Assert.That(await SendCodeAsync("M24"), Does.Not.Contain("Error"));
        // RRF reports a selected file as job.lastFileName until its print starts (PrintMonitor.cpp:76), so an end can only be told once the job has been seen to run
        await Lab.WaitForModelAsync(Session, model => model.State.Status == MachineStatus.Processing && model.Job.File.FileName == file, StateTimeout, "the job to run");
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.That(await GetTicksAsync(), Is.GreaterThan(0), "No code of the job ran");
        return file;
    }

    private async Task PauseAsync()
    {
        Assert.That(await SendCodeAsync("M25", 30), Does.Not.Contain("Error"));
        await Lab.WaitForModelAsync(Session, model => model.State.Status == MachineStatus.Paused, StateTimeout, "the job to be paused");
    }

    private async Task<int> GetTicksAsync() => (await QueryAsync("global.labTestCancelTicks")).GetInt32();

    /// <summary>
    /// Wait for the end of the job and check that it stays ended: no code of it runs and the machine stays idle
    /// </summary>
    private async Task AssertCancelledAsync(string file)
    {
        await Lab.WaitForModelAsync(Session, model => model.Job.LastFileName == file && Lab.IsIdle(model), StateTimeout, "the job to be cancelled");
        int ticks = await GetTicksAsync();
        bool restarted = await Lab.TryWaitForModelAsync(Session, model => !Lab.IsIdle(model), TimeSpan.FromSeconds(3));
        (bool cancelled, bool aborted) = Lab.Read(Session, model => (model.Job.LastFileCancelled, model.Job.LastFileAborted));
        int ticksAfter = await GetTicksAsync();
        Assert.Multiple(() =>
        {
            Assert.That(restarted, Is.False, "The machine did not stay idle after the cancel");
            Assert.That(ticksAfter, Is.EqualTo(ticks), "Codes of the job ran after the cancel");
            Assert.That(cancelled, Is.True, "job.lastFileCancelled");
            Assert.That(aborted, Is.False, "job.lastFileAborted");
        });
    }
}
