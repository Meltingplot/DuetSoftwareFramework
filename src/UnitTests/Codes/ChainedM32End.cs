using System;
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
using UnitTests.FakeFirmware;
using SbcRequest = DuetControlServer.Link.Protocol.SbcRequests.Request;

namespace UnitTests.Codes;

/// <summary>
/// CM5 of design/open-findings.md ("Found by the context matrix"): the end of a job that chains to another file with M32 also ended the chained
/// print in RRF. RRF then ran stop.g before the chained file and executed the codes of that file outside a print.
/// </summary>
/// <remarks>
/// <para>
/// RRF starts the next print within the M32 (GCodes2.cpp:1159-1224). StartPrinting calls StartNewFile on File (GCodes.cpp:4082), which gives the base
/// frame the file ID of the old print again and clears fileFinished (GCodeBuffer.cpp:422-430, GCodeMachineState.cpp:195-208). DSF ends the task of the
/// first file, whose file SelectFileAsync has closed, and told RRF that the print had stopped (PrintStopped with NormalCompletion). RRF marked the
/// frames of the print file ID as finished (SbcInterface.cpp:582-613, GCodeBuffer.cpp:1312-1327), which ended the chained print with stop.g
/// (GCodes.cpp:783-803). RRF then took the codes of the chained file on File without a print (SbcInterface::FillBuffer from GCodes.cpp:770), refused
/// to pause them (GCodes2.cpp:1378-1382), and ignored the PrintStopped at their end (GCodeBuffer.cpp:1314), so no stop.g ran after them.
/// </para>
/// <para>
/// Standalone RRF never ends the first file, the M32 replaces it on File (GCodes.cpp:4075-4076). M23 starts no print (GCodes2.cpp:1159-1224 calls
/// StartPrinting for M32 only), so the job that selects a file with M23 ends the print. RRF references are to the RRF fork at 00da63feb, the pin of
/// firmware/RepRapFirmware.
/// </para>
/// </remarks>
[TestFixture]
public class ChainedM32End
{
    private const string JobFile = "job.g";
    private const string ChainedJobFile = "job2.g";

    private FakeFirmwareHost? _host;
    private ManualResetEventSlim? _dwellRelease;

    private FakeFirmwareHost Host => _host!;

    private FakeFirmware.FakeFirmware Firmware => Host.Firmware;

    private JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

    [TearDown]
    public async Task TearDown()
    {
        _dwellRelease?.Set();
        if (_host is not null)
        {
            await _host.DisposeAsync();
            _host = null;
        }
        _dwellRelease?.Dispose();
        _dwellRelease = null;
    }

    /// <summary>
    /// Start the host with printing emulated. Dwells of the job files are held until <see cref="ReleaseDwells"/>, so that the chained file is still
    /// running at a known code
    /// </summary>
    /// <returns>Job invariants of the host</returns>
    private async Task<JobInvariants> StartHostAsync()
    {
        _host = await FakeFirmwareHost.StartAsync(configureFirmware: firmware => firmware.EmulatePrinting = true);
        JobInvariants invariants = JobInvariants.Attach(Host);
        ManualResetEventSlim release = _dwellRelease = new ManualResetEventSlim();
        Firmware.OnCode("G4", _ => release.IsSet ? FakeReply.Ok() : FakeReply.NotFinished);
        return invariants;
    }

    private void ReleaseDwells() => _dwellRelease!.Set();

    private void WriteJob(string fileName, string content) => System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", fileName), content);

    private static async Task<bool> WaitForAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + FakeFirmwareHost.DefaultTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }
            await Task.Delay(5);
        }
        return true;
    }

    private bool WaitForExecuted(string code) => Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.File).Any(item => item.Text == code), FakeFirmwareHost.DefaultTimeout);

    /// <summary>
    /// Messages of RRF about the end of a print (GCodes.cpp:5109-5111)
    /// </summary>
    private FakePacket[] PrintEndMessages() => [.. Firmware.GetSentPackets().Where(packet => packet.Request == Request.Message && packet.Text.Contains(" printing file ", StringComparison.Ordinal))];

    /// <summary>
    /// Requests of RRF for stop.g on File
    /// </summary>
    private FakePacket[] StopMacroRequests() => [.. Firmware.GetSentPackets().Where(packet => packet.Request == Request.ExecuteMacro && packet.Channel == CodeChannel.File && packet.Text == "stop.g")];

    /// <summary>
    /// Reasons of the PrintStopped notifications that DSF sent
    /// </summary>
    private PrintStoppedReason[] StopReasons() =>
        [.. Firmware.GetReceivedRequests().Where(request => request.Request == SbcRequest.PrintStopped).Select(request => request.PrintStoppedReason)];

    /// <summary>
    /// Job codes that RRF executed outside a print
    /// </summary>
    private string[] JobCodesExecutedOutsideAPrint() =>
        [.. Firmware.GetExecutedCodes(CodeChannel.File).Where(code => !code.IsFromMacro && code.FilePosition is not null && !code.ExecutedWhilePrinting).Select(code => code.Text)];

    /// <summary>
    /// Start the job that chains to the next file with M32 and wait until the chained file has reached its held dwell
    /// </summary>
    private async Task StartTheChainingJobAsync()
    {
        // The code after the M32 never runs, the M32 replaces the file being printed (GCodes.cpp:4075-4076 in standalone mode)
        WriteJob(JobFile, $"G1 X1\nM32 \"{ChainedJobFile}\"\nG1 X2\n");
        WriteJob(ChainedJobFile, "G1 X5\nG4 P10\nG1 X6\n");
        Assert.That(await Host.ExecuteAsync($"M32 \"{JobFile}\""), Does.StartWith($"File {JobFile} selected for printing"));
        Assert.That(WaitForExecuted("G4 P10"), Is.True, "The chained file did not reach its dwell");
        Assert.That(Firmware.GetReceivedCodes(CodeChannel.File).Select(code => code.Text), Does.Not.Contain("G1 X2"), "The code after the chaining M32 reached RRF");
    }

    /// <summary>
    /// The chained file runs in the print that the M32 started: RRF prints it, and the print ends with one stop.g after its last code
    /// </summary>
    [Test]
    public async Task ChainedFileRunsInThePrintOfTheM32()
    {
        JobInvariants invariants = await StartHostAsync();

        // As if the print before had been cancelled
        using (await Host.Model.AccessReadWriteAsync())
        {
            Host.Model.Job.LastFileCancelled = true;
        }
        await StartTheChainingJobAsync();

        // The chained file runs in the print of the M32. Without the fix RRF has ended it before the first code of the chained file
        Assert.That(PrintEndMessages(), Is.Empty, "RRF ended the print before the chained file had ended");
        Assert.That(StopMacroRequests(), Is.Empty, "RRF ran stop.g before the chained file had ended");
        Assert.That(Firmware.IsPrinting, Is.True, "RRF is not printing the chained file");
        Assert.That(Firmware.PrintingFileName, Does.EndWith(ChainedJobFile));
        Assert.That(JobCodesExecutedOutsideAPrint(), Is.Empty, "RRF executed job codes outside a print");
        Assert.That(StopReasons(), Is.Empty, "DSF told RRF that the print has ended");
        await invariants.AssertStepAsync("chained file at its dwell");

        // Neither has the print ended for DSF: the last file is still the one before, the current one is the chained file
        using (await Host.Model.AccessReadOnlyAsync())
        {
            Assert.That(Host.Model.Job.LastFileCancelled, Is.True, "DSF recorded the end of the first file as the end of the print");
            Assert.That(Host.Model.Job.File.FileName, Does.EndWith(ChainedJobFile));
        }

        ReleaseDwells();
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected && !Firmware.IsPrinting), Is.True, "The job did not end");

        // One print end with one stop.g, after the last code of the chained file
        FakeCode lastCode = Firmware.GetExecutedCodes(CodeChannel.File).Last(code => code.Text == "G1 X6");
        string[] ends = [.. PrintEndMessages().Select(packet => packet.Text)];
        Assert.That(ends, Has.Length.EqualTo(1).And.All.StartWith($"Finished printing file 0:/gcodes/{ChainedJobFile}"), "RRF did not end the print once");
        FakePacket[] stopMacros = StopMacroRequests();
        Assert.That(stopMacros, Has.Length.EqualTo(1), "RRF did not run stop.g once");
        Assert.That(stopMacros[0].Timestamp, Is.GreaterThan(lastCode.ExecutedTimestamp), "stop.g ran before the last code of the chained file");
        Assert.That(StopReasons(), Is.EqualTo(new[] { PrintStoppedReason.NormalCompletion }), "DSF did not tell RRF once that the print has ended");
        Assert.That(JobCodesExecutedOutsideAPrint(), Is.Empty, "RRF executed job codes outside a print");
        using (await Host.Model.AccessReadOnlyAsync())
        {
            Assert.That(Host.Model.Job.LastFileAborted || Host.Model.Job.LastFileCancelled, Is.False, "DSF did not record the end of the print");
            Assert.That(Host.Model.Job.File.FileName, Is.Null.Or.Empty);
        }
        await invariants.AssertEndAsync(ChainedJobFile);
    }

    /// <summary>
    /// The print of the chained file can be paused and resumed like any other. Without the fix RRF refuses the pause, because it has ended the print
    /// (GCodes2.cpp:1378-1382), while DSF goes on sending the chained file
    /// </summary>
    [Test]
    public async Task M25PausesTheChainedFile()
    {
        JobInvariants invariants = await StartHostAsync();
        await StartTheChainingJobAsync();

        Assert.That(await Host.ExecuteAsync("M25", CodeChannel.Telnet), Does.StartWith("Printing paused"));
        Assert.That(await WaitForAsync(() => Jobs.IsPaused && !Jobs.IsProcessing && Firmware.PauseState == FakePauseState.Paused), Is.True, "The job did not pause");
        await invariants.AssertStepAsync("chained file paused");

        ReleaseDwells();
        Assert.That(await Host.ExecuteAsync("M24", CodeChannel.Telnet), Does.StartWith("Printing resumed"));
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected && !Firmware.IsPrinting), Is.True, "The job did not end");
        Assert.That(StopMacroRequests(), Has.Length.EqualTo(1), "RRF did not run stop.g once");
        Assert.That(JobCodesExecutedOutsideAPrint(), Is.Empty, "RRF executed job codes outside a print");
        await invariants.AssertEndAsync(ChainedJobFile);
    }

    /// <summary>
    /// M23 in the job file starts no print in RRF (GCodes2.cpp:1159-1224), so the end of that job ends the print, and the selected file waits for M24.
    /// The codes after the M23 do not run, because DSF closes the job file when M23 selects the next one (JobProcessor.SelectFileAsync), so the M24
    /// after it does not start the selected file either
    /// </summary>
    [Test]
    public async Task M23InTheJobFileEndsThePrint()
    {
        JobInvariants invariants = await StartHostAsync();
        ReleaseDwells();
        WriteJob(JobFile, $"G1 X1\nM23 \"{ChainedJobFile}\"\nM24\n");
        WriteJob(ChainedJobFile, "G1 X5\nG4 P10\nG1 X6\n");
        Assert.That(await Host.ExecuteAsync($"M32 \"{JobFile}\""), Does.StartWith($"File {JobFile} selected for printing"));

        // The first job ends the print with stop.g, the file of the M23 stays selected and waits
        Assert.That(await WaitForAsync(() => !Firmware.IsPrinting && Jobs.IsFileSelected && !Jobs.IsProcessing), Is.True, "The print did not end with the file of the M23 selected");
        Assert.That(Firmware.WaitUntil(firmware => firmware.IsIdle(CodeChannel.File), FakeFirmwareHost.DefaultTimeout), Is.True, "File did not get idle");
        Assert.That(StopMacroRequests(), Has.Length.EqualTo(1), "RRF did not end the print of the first file with stop.g");
        Assert.That(StopReasons(), Is.EqualTo(new[] { PrintStoppedReason.NormalCompletion }), "DSF did not tell RRF that the print has ended");
        Assert.That(Firmware.GetReceivedCodes(CodeChannel.File).Select(code => code.Text), Does.Not.Contain("M24").And.Not.Contain("G1 X5"));
        await invariants.AssertStepAsync("file of the M23 selected");

        // M24 starts it as a new print
        Assert.That(await Host.ExecuteAsync("M24"), Does.Not.Contain("Error"));
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected && !Firmware.IsPrinting), Is.True, "The job did not end");
        Assert.That(StopMacroRequests(), Has.Length.EqualTo(2), "RRF did not end the print of the selected file with stop.g");
        Assert.That(StopReasons(), Is.EqualTo(new[] { PrintStoppedReason.NormalCompletion, PrintStoppedReason.NormalCompletion }));
        Assert.That(JobCodesExecutedOutsideAPrint(), Is.Empty, "RRF executed job codes outside a print");
        await invariants.AssertEndAsync(ChainedJobFile);
    }
}
