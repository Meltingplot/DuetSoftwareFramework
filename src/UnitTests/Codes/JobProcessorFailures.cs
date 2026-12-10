using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer.Files;
using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using DuetControlServer.Link.Protocol.Shared;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using UnitTests.FakeFirmware;
using SbcRequest = DuetControlServer.Link.Protocol.SbcRequests.Request;

namespace UnitTests.Codes;

/// <summary>
/// Failures around a job that must neither stop the link nor end the job loop of <see cref="JobProcessor"/>: the variable requests of the rewind
/// after a pause that wait for RRF, are cancelled or are refused, the file that a job selects for the next one when the link is reset, and the
/// simulated time that cannot be written back
/// </summary>
[TestFixture]
public class JobProcessorFailures
{
    private FakeFirmwareHost? _host;

    private FakeFirmwareHost Host => _host!;

    /// <summary>
    /// Start the host. One buffered print code makes JobProcessor read a code only after the previous one finished,
    /// so that a held code stops the job at a known position
    /// </summary>
    private async Task StartAsync(int bufferedPrintCodes = 32, bool emulatePrinting = false) =>
        _host = await FakeFirmwareHost.StartAsync(configureSettings: settings => settings.BufferedPrintCodes = bufferedPrintCodes,
                                                  configureFirmware: firmware => firmware.EmulatePrinting = emulatePrinting);

    [TearDown]
    public async Task TearDown()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
            _host = null;
        }
    }

    private JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

    private string WriteJob(string fileName, string content)
    {
        string path = System.IO.Path.Combine(Host.BaseDirectory, "gcodes", fileName);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    private string[] JobCodes() => [.. Host.Firmware.GetExecutedCodes(CodeChannel.File).Select(code => code.Text)];

    private bool WaitUntilExecuted(string code) =>
        Host.Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.File).Any(item => item.Text == code), FakeFirmwareHost.DefaultTimeout);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using CancellationTokenSource cts = new(FakeFirmwareHost.DefaultTimeout);
        while (!condition())
        {
            await Task.Delay(10, cts.Token);
        }
    }

    /// <summary>
    /// Wait for the job loop to finish the job and dispose its files. A job loop that has ended leaves the file selected for good
    /// </summary>
    private async Task WaitForJobEndAsync()
    {
        await WaitForAsync(() => !Jobs.IsFileSelected || Jobs.ExecuteTask is { IsCompleted: true });
        Assert.That(Jobs.ExecuteTask, Is.Not.Null);
        Assert.That(Jobs.ExecuteTask!.IsCompleted, Is.False, $"The job loop has ended ({Jobs.ExecuteTask.Status} {Jobs.ExecuteTask.Exception?.InnerException})");
    }

    private async Task<bool> LastFileAbortedAsync()
    {
        using (await Host.Model.AccessReadOnlyAsync())
        {
            return Host.Model.Job.LastFileAborted;
        }
    }

    /// <summary>
    /// Check that M32 does not wait for a job loop that has ended (JobProcessor.SelectFileAsync), where the machine is halted and RRF refuses the code
    /// </summary>
    private async Task M32RepliesAsync(string fileName)
    {
        WriteJob(fileName, "G1 Z1\n");
        Task<string> m32 = Host.StartCode($"M32 \"{fileName}\"");
        Assert.That(await Task.WhenAny(m32, Task.Delay(FakeFirmwareHost.DefaultTimeout)), Is.SameAs(m32), "M32 waits for the job loop");
        Assert.That(Jobs.ExecuteTask, Is.Not.Null);
        Assert.That(Jobs.ExecuteTask!.IsCompleted, Is.False, $"The job loop has ended ({Jobs.ExecuteTask.Status} {Jobs.ExecuteTask.Exception?.InnerException})");
    }

    /// <summary>
    /// Check that the job loop still starts jobs. A job loop that has ended lets M32 wait forever for the previous job (JobProcessor.SelectFileAsync)
    /// </summary>
    private async Task NextJobRunsAsync()
    {
        WriteJob("second.g", "G1 Y1\n");
        Assert.That(await Host.StartCode("M32 \"second.g\"").WaitAsync(FakeFirmwareHost.DefaultTimeout), Does.Not.Contain("Error"));
        Assert.That(WaitUntilExecuted("G1 Y1"), Is.True, "The next job did not run");
        await WaitForJobEndAsync();
    }

    private async Task<string[]> ErrorMessagesAsync()
    {
        using (await Host.Model.AccessReadOnlyAsync())
        {
            return [.. Host.Model.Messages.Where(message => message.Type == MessageType.Error).Select(message => message.Content)];
        }
    }

    /// <summary>
    /// Pause the job like LinkService.HandlePrintPaused does when RRF reports a pause (LinkService.cs:1038-1044).
    /// The fake firmware does not pause prints itself (FakeFirmware.ReadPrintPaused)
    /// </summary>
    private void Pause(long filePosition)
    {
        using (Jobs.Lock())
        {
            Jobs.Pause(filePosition, null, PrintPausedReason.User);
        }
    }

    /// <summary>
    /// Hold the link before its next transfer
    /// </summary>
    private void HoldLink()
    {
        Host.Firmware.HoldTransfers();
        Assert.That(Host.Firmware.WaitUntil(firmware => firmware.IsTransferHeld, FakeFirmwareHost.DefaultTimeout), Is.True, "The link did not stop");
    }

    /// <summary>
    /// Let the link perform one transfer and process it, then hold it again
    /// </summary>
    private void Step()
    {
        int transfer = Host.Firmware.TransferCount;
        Host.Firmware.HoldTransfers(1);
        Assert.That(Host.Firmware.WaitUntil(firmware => firmware.TransferCount > transfer && firmware.IsTransferHeld, FakeFirmwareHost.DefaultTimeout), Is.True, "No transfer");
    }

    /// <summary>
    /// Job whose read-ahead leaves a block with a local variable before the job stops at the held dwell, so that the block is closed and its
    /// variable lives on under a hidden name (CodeFile.cs, EndCodeBlockAsync and HideLocalVariables)
    /// </summary>
    private const string BlockJob = "if true\n  var a = 1\n  echo var.a\nG4 P2\nG1 Z0\n";

    /// <summary>
    /// Name under which RRF keeps the variable of the closed block. The var line opens a block of its own (CodeFile.cs, ExpectLocalVariable),
    /// which is named after its file position (CodeFile.cs, GetHiddenVariableName)
    /// </summary>
    private static readonly string HiddenVariable = $"dsfClosedBlock{BlockJob.IndexOf("  var a", StringComparison.Ordinal)}x0";

    /// <summary>
    /// Position inside the closed block of <see cref="BlockJob"/>
    /// </summary>
    private static readonly long InsideBlock = BlockJob.IndexOf("  echo var.a", StringComparison.Ordinal);

    /// <summary>
    /// Run <see cref="BlockJob"/> up to its held dwell and pause it, by default inside the closed block as RRF reports the position of a move it still
    /// had queued. Then the rewind gives the variable of the block its name back with a SetVariable request (CodeFile.cs, RestoreLocalVariables)
    /// </summary>
    /// <param name="release">Event that releases the held dwell</param>
    /// <param name="beforePause">Action to perform when the job is held, before the pause</param>
    /// <param name="pausePosition">File position of the pause, or null for <see cref="InsideBlock"/></param>
    private async Task RunBlockJobAndPauseAsync(ManualResetEventSlim release, Action? beforePause = null, long? pausePosition = null)
    {
        Host.Firmware.OnCode("G4", code => (code.Text == "G4 P2" && !release.IsSet) ? FakeReply.NotFinished : null);
        WriteJob("job.g", BlockJob);

        Assert.That(await Host.ExecuteAsync("M32 \"job.g\""), Is.EqualTo("\n"));
        Assert.That(Host.Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.File)?.Text == "G4 P2", FakeFirmwareHost.DefaultTimeout), Is.True);
        Assert.That(Host.Firmware.TryGetLocalVariable(CodeChannel.File, "a", out _), Is.False, "The block was not left");
        Assert.That(Host.Firmware.TryGetLocalVariable(CodeChannel.File, HiddenVariable, out object? hidden) ? hidden : null, Is.EqualTo(1), "The variable of the block was not hidden");

        beforePause?.Invoke();
        Pause(pausePosition ?? InsideBlock);
        release.Set();
    }

    /// <summary>
    /// Whether a request gives the variable of the closed block its name back (CodeFile.cs, RestoreLocalVariables)
    /// </summary>
    private static bool IsRestoreRequest(FakeSbcRequest request) =>
        request.Request == SbcRequest.SetVariable && request.Channel == CodeChannel.File && request.Flag && request.Text == "var.a" && request.Argument == "var." + HiddenVariable;

    /// <summary>
    /// Step the held link until DSF has written the SetVariable request of the rewind and RRF has yet to answer it
    /// </summary>
    private void StepUntilRestoreIsWritten()
    {
        for (int i = 0; i < 200 && !Host.Firmware.GetPendingRequests().Any(IsRestoreRequest); i++)
        {
            Step();
        }
        Assert.That(Host.Firmware.GetPendingRequests().Any(IsRestoreRequest), Is.True, "DSF did not write the variable request of the rewind");
    }

    [Test]
    public async Task RewindDoesNotHoldTheJobLockWhileItsVariableRequestsAreAnswered()
    {
        // The link task takes the job lock in its packet handling (Processor.FilesAborted, Processor.cs:904 and :943; LinkService.HandlePrintPaused,
        // LinkService.cs:1039) before it writes the variable requests and reads their answers (LinkService.cs:437-448, :585-612). A rewind that waits
        // for its variable requests while it holds the job lock stops the link for good when RRF reports an abort or a pause meanwhile. Here the link
        // is held while RRF has yet to answer the request, and the test takes the job lock the way the link task does
        await StartAsync(bufferedPrintCodes: 1);
        using ManualResetEventSlim release = new();
        await RunBlockJobAndPauseAsync(release, HoldLink);
        StepUntilRestoreIsWritten();

        Task jobLock = Task.Run(() =>
        {
            using (Jobs.Lock())
            {
                // The link task would abort or pause the job here
            }
        });
        Assert.That(await Task.WhenAny(jobLock, Task.Delay(FakeFirmwareHost.DefaultTimeout)), Is.SameAs(jobLock), "The rewind holds the job lock while it waits for RRF");

        // Resume before RRF has answered. The codes read after the rewind must not reach RRF before the variable they use exists again: DSF writes
        // the codes and evaluations of a transfer before its variable requests (LinkService.cs:488 and :585), so the job reads on only when they are done
        using (Jobs.Lock())
        {
            Jobs.Resume();
        }
        Host.Firmware.ReleaseTransfers();
        await WaitForJobEndAsync();

        FakeSbcRequest[] requests = [.. Host.Firmware.GetReceivedRequests()];
        int restore = Array.FindIndex(requests, IsRestoreRequest);
        int echoAfterRestore = Array.FindLastIndex(requests, request => request.Request == SbcRequest.EvaluateExpression && request.Channel == CodeChannel.File && request.Text.Contains("var.a"));
        Assert.That(echoAfterRestore, Is.GreaterThan(restore), "echo var.a went to RRF before var.a existed again");
        Assert.That(await ErrorMessagesAsync(), Is.Empty);
        Assert.That(JobCodes(), Is.EqualTo(new[] { "G4 P2", "G4 P2", "G1 Z0", "M400" }));
    }

    [Test]
    public async Task M26DoesNotHoldTheJobLockWhileItsVariableRequestsAreAnswered()
    {
        // M26 S rewinds the paused job under the job lock as well (MCodeHandler.cs, case 26). The pause is after the block here, so the pause itself
        // restores nothing and M26 into the block does
        await StartAsync(bufferedPrintCodes: 1);
        using ManualResetEventSlim release = new();
        await RunBlockJobAndPauseAsync(release, pausePosition: BlockJob.IndexOf("G1 Z0", StringComparison.Ordinal));
        await WaitForAsync(() => Jobs.IsPaused && !Jobs.IsProcessing);
        Assert.That(Host.Firmware.GetReceivedRequests().Any(IsRestoreRequest), Is.False);

        HoldLink();
        Task<string> m26 = Host.StartCode($"M26 S{InsideBlock}");
        StepUntilRestoreIsWritten();

        Task jobLock = Task.Run(() =>
        {
            using (Jobs.Lock())
            {
                // The link task would abort or pause the job here
            }
        });
        Assert.That(await Task.WhenAny(jobLock, Task.Delay(FakeFirmwareHost.DefaultTimeout)), Is.SameAs(jobLock), "M26 holds the job lock while it waits for RRF");

        Host.Firmware.ReleaseTransfers();
        Assert.That(await m26.WaitAsync(FakeFirmwareHost.DefaultTimeout), Is.EqualTo("\n"));
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("\n"));
        await WaitForJobEndAsync();
        Assert.That(await ErrorMessagesAsync(), Is.Empty);
        Assert.That(JobCodes(), Is.EqualTo(new[] { "G4 P2", "G4 P2", "G1 Z0", "M400" }));
    }

    [Test]
    public async Task RewindWhoseVariableRequestsAreCancelledEndsTheJobOnly()
    {
        // A reset of the link cancels the variable requests before it aborts the job (LinkService.InvalidateCodes, LinkInterface.InvalidateCodes).
        // The cancellation must end the job only, not the job loop: the loop ends only on its OperationCanceledException catch of the shutdown
        await StartAsync(bufferedPrintCodes: 1);
        using ManualResetEventSlim release = new();
        await RunBlockJobAndPauseAsync(release, HoldLink);
        StepUntilRestoreIsWritten();

        Host.Firmware.SimulateReset();
        Host.Firmware.ReleaseTransfers();
        await WaitForJobEndAsync();
        Assert.That(JobCodes(), Is.EqualTo(new[] { "G4 P2" }));
        Assert.That(await LastFileAbortedAsync(), Is.True);


        // M32 selects its file before it goes to RRF (MCodeHandler.cs, case 32), so it would wait for the job loop. The fake firmware reads the
        // requests that DSF wrote before the reset after it and then ends the new connection as a lost one with an emergency stop (FakeFirmware,
        // ExchangeData and ReadFirstMarker), so RRF refuses the code here and only the reply of M32 is checked
        await M32RepliesAsync("second.g");
    }

    [Test]
    public async Task RewindWhoseVariableRequestIsRefusedAbortsTheJob()
    {
        // RRF refuses to create a variable that exists already (SbcInterface.cpp:1003-1008 at RRF cde4e4fa1) and DSF passes the error on to the
        // request (LinkService.HandleVariableResult). The local variables are then out of step with the file, so the job ends with an error as it
        // does on a read error, and the next job runs. Here the variable of the block exists again in RRF before the rewind restores it
        await StartAsync(bufferedPrintCodes: 1);
        using ManualResetEventSlim release = new();
        await RunBlockJobAndPauseAsync(release, () => Host.Firmware.SetLocalVariable(CodeChannel.File, "a", 5));
        await WaitForAsync(() => Jobs.IsPaused && !Jobs.IsProcessing);
        Assert.That(Host.Firmware.WaitUntil(firmware => firmware.GetReceivedRequests().Any(IsRestoreRequest), FakeFirmwareHost.DefaultTimeout), Is.True);

        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("\n"));
        await WaitForJobEndAsync();
        Assert.That(await ErrorMessagesAsync(), Is.EqualTo(new[] { "in file job.g: variable 'var.a' already exists" }));
        Assert.That(await LastFileAbortedAsync(), Is.True);
        Assert.That(JobCodes(), Is.EqualTo(new[] { "G4 P2" }), "The job read on after its rewind failed");

        await NextJobRunsAsync();
    }

    /// <summary>
    /// Job that selects the next file with M32, as RRF chains to it (GCodes2.cpp:1106 "We now allow a file that is being printed to chain to another file").
    /// JobProcessor starts that file once the job has ended (JobProcessor.SelectFileAsync with fromJobFile)
    /// </summary>
    private const string ChainingJob = "G1 X1\nM32 \"second.g\"\n";

    /// <summary>
    /// Run <see cref="ChainingJob"/> up to its M32, which the fake firmware holds, then hold the link and let it carry the reply of the M32 only.
    /// The job then ends without the link. RRF prints on with the next file (CM5 in design/open-findings.md), so the job does not tell RRF that the
    /// print has stopped and asks the link to tell RRF about the next file (SetPrintFileInfo)
    /// </summary>
    /// <param name="chainedJob">Content of the chained file</param>
    private async Task RunChainingJobUntilItEndsAsync(string chainedJob = "G1 Y1\n")
    {
        using ManualResetEventSlim release = new();
        Host.Firmware.OnCode("M32", code => (code.Text == "M32 \"second.g\"" && !release.IsSet) ? FakeReply.NotFinished : null);
        WriteJob("second.g", chainedJob);
        WriteJob("job.g", ChainingJob);

        Assert.That(await Host.ExecuteAsync("M32 \"job.g\""), Does.Not.Contain("Error"));
        Assert.That(Host.Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.File)?.Text == "M32 \"second.g\"", FakeFirmwareHost.DefaultTimeout), Is.True);

        HoldLink();
        release.Set();
        for (int i = 0; i < 20 && !Host.Firmware.GetSentPackets().Any(packet => packet.RelatedCode?.Text == "M32 \"second.g\""); i++)
        {
            Step();
        }
        Assert.That(Host.Firmware.GetSentPackets().Any(packet => packet.RelatedCode?.Text == "M32 \"second.g\""), Is.True, "RRF did not reply to the M32");
        await WaitForAsync(() => IsPending(link => link.SetPrintInfoRequest));
        Assert.That(IsPending(link => link.StopPrintRequest), Is.False, "The chaining job asked the link to tell RRF that the print has stopped");
    }

    /// <summary>
    /// Whether a request of the print state is waiting for the link to write it (LinkService.cs, print status in Execute)
    /// </summary>
    private bool IsPending(Func<LinkInterface, TaskCompletionSource?> request)
    {
        LinkInterface link = Host.Services.GetRequiredService<LinkInterface>();
        using (link.PrintStateLock.Lock())
        {
            return request(link) is not null;
        }
    }

    [Test]
    public async Task ResetBeforeRrfGetsTheChainedFileDeselectsIt()
    {
        // After the job, JobProcessor selects the file that the job asked for and waits for the link to tell RRF about it (SetPrintFileInfo). A reset
        // of the link cancels that (LinkInterface.InvalidateCodes) and aborts the job (LinkService.InvalidateCodes), and the cancellation must not end
        // the job loop, else no job can start until DCS restarts. The link is held here while the file waits for the link. The print was to go on
        // with that file (CM5 in design/open-findings.md), so the job loop ends the print as aborted when it finds the file closed
        await StartAsync();
        await RunChainingJobUntilItEndsAsync();

        Host.Firmware.SimulateReset();
        Host.Firmware.ReleaseTransfers();
        await WaitForJobEndAsync();
        Assert.That(Host.Firmware.GetReceivedRequests().Count(request => request.Request == SbcRequest.SetPrintFileInfo), Is.EqualTo(1), "RRF got the chained file");
        Assert.That(JobCodes(), Does.Not.Contain("G1 Y1"), "The file that RRF did not get was printed");
        Assert.That(await LastFileAbortedAsync(), Is.True);

        // RRF is halted here if the transfer that the link held at the reset carried a request of DSF (FakeFirmware.ReadFirstMarker), as the
        // PrintStopped of the job did before the fix of CM5, so only the reply of M32 is checked
        await M32RepliesAsync("third.g");
    }

    [Test]
    public async Task ClientCannotSelectAFileWhileThePrintGoesOnWithTheChainedFile()
    {
        // RRF prints the chained file in the print of the M32 (CM5 in design/open-findings.md) and refuses M23 and M32 from other channels while it
        // prints (GCodes2.cpp:1162-1166 at the RRF pin 00da63feb). DSF refuses them while a job is processing (MCodeHandler.cs, case 23 and 32). The
        // print has to stay processing while the job loop hands it over to the chained file, else a client's M32 closes the chained file and selects
        // its own one while RRF is still printing. The link is held while the job loop waits for RRF to get the chained file (SetPrintFileInfo)
        await StartAsync();
        using ManualResetEventSlim dwell = new();
        Host.Firmware.OnCode("G4", code => (code.Text == "G4 P10" && !dwell.IsSet) ? FakeReply.NotFinished : null);
        await RunChainingJobUntilItEndsAsync("G1 Y1\nG4 P10\nG1 Y2\n");
        using (await Jobs.LockAsync())
        {
            Assert.That(Jobs.IsProcessing, Is.True, "The print did not count as processing while it went on with the chained file");
        }

        WriteJob("third.g", "G1 Z1\n");
        // The refusal does not depend on this delay, it only gives the M32 the time to reach the job lock while the link is still held
        Task<string> m32 = Host.StartCode("M32 \"third.g\"");
        await Task.WhenAny(m32, Task.Delay(500));
        Host.Firmware.ReleaseTransfers();
        Assert.That(await m32.WaitAsync(FakeFirmwareHost.DefaultTimeout), Does.Contain("Cannot set file to print, because a file is already being printed"));
        Assert.That(WaitUntilExecuted("G4 P10"), Is.True, "The chained file was not printed");

        dwell.Set();
        await WaitForAsync(() => !Jobs.IsFileSelected);
        Assert.That(JobCodes(), Does.Contain("G1 Y2").And.Not.Contain("G1 Z1"));
        Assert.That(Host.Firmware.GetReceivedRequests().Where(request => request.Request == SbcRequest.PrintStopped).Select(request => request.PrintStoppedReason),
            Is.EqualTo(new[] { PrintStoppedReason.NormalCompletion }), "DSF did not tell RRF once that the print has ended");
    }

    [Test]
    public async Task AbortBeforeTheChainedFileStartsEndsThePrint()
    {
        // A job that selected the next file with M32 hands the print over to that file, because RRF prints on with it (CM5 in design/open-findings.md).
        // An abort before the chained file starts, here while the job loop waits for the link to tell RRF about the file, ends the print as an abort
        // during any file does: the chained file is not printed, DSF tells RRF that the print was aborted, and the object model shows the job as aborted
        await StartAsync(emulatePrinting: true);
        await RunChainingJobUntilItEndsAsync();
        using (Jobs.Lock())
        {
            Jobs.Abort();
        }

        Host.Firmware.ReleaseTransfers();
        await WaitForJobEndAsync();
        Assert.That(Host.Firmware.GetReceivedRequests().Count(request => request.Request == SbcRequest.SetPrintFileInfo), Is.EqualTo(2), "RRF did not get the job file and the chained file");
        Assert.That(Host.Firmware.GetReceivedRequests().Where(request => request.Request == SbcRequest.PrintStopped).Select(request => request.PrintStoppedReason),
            Is.EqualTo(new[] { PrintStoppedReason.Abort }), "DSF did not tell RRF once that the print was aborted");
        Assert.That(JobCodes(), Does.Not.Contain("G1 Y1"), "The chained file of the aborted job was printed");
        Assert.That(await LastFileAbortedAsync(), Is.True);
        Assert.That(Host.Firmware.WaitUntil(firmware => !firmware.IsPrinting, FakeFirmwareHost.DefaultTimeout), Is.True, "RRF still prints the chained file");

        await NextJobRunsAsync();
    }

    [Test]
    public async Task SimulatedTimeThatCannotBeWrittenEndsTheSimulationOnly()
    {
        // After M37 JobProcessor writes the simulated time from job.lastDuration back to the file (FileInfoParser.UpdateSimulatedTimeAsync), which
        // opens it with FileMode.Open and fails once the file is gone. That must end the simulation without the time, as when RRF reports no
        // time, and not fault the job loop, which stops DCS. The file is deleted while the simulation is held at a dwell
        await StartAsync();
        using ManualResetEventSlim release = new();
        Host.Firmware.OnCode("G4", code => (code.Text == "G4 P5" && !release.IsSet) ? FakeReply.NotFinished : null);
        Host.Firmware.ObjectModel.Set("job.lastDuration", 42);
        string path = WriteJob("sim.g", "G1 X1\nG4 P5\nG1 X2\n");

        Assert.That(await Host.ExecuteAsync("M37 P\"sim.g\""), Is.EqualTo("\n"));
        Assert.That(Host.Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.File)?.Text == "G4 P5", FakeFirmwareHost.DefaultTimeout), Is.True);
        System.IO.File.Delete(path);
        release.Set();

        await WaitForJobEndAsync();
        Assert.That(JobCodes(), Is.EqualTo(new[] { "G1 X1", "G4 P5", "G1 X2", "M400" }));
        Assert.That(System.IO.File.Exists(path), Is.False);

        await NextJobRunsAsync();
    }
}
