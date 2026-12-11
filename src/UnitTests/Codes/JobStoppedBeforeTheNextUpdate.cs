using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetControlServer.Files;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Codes;

/// <summary>
/// RRF starts the print of M32, M37 P and M24 with a file selected by M23 (GCodes2.cpp:1216, GCodes3.cpp:330, GCodes2.cpp:1319) and runs start.g right
/// after StartedPrint (GCodes.cpp:4120-4128). A stop code of start.g cancels the job in DSF (MCodeHandler.cs:123-152), and it may do so before the
/// Executed handler of the start code has woken the job loop. Until the fix the job loop found the file closed then and neither started nor finished
/// the job (JobProcessor.cs:870). After M24 the handler waits for the next full update, as upstream 35d31a58f made it (MCodeHandler.cs:1627-1640), so
/// holding the update makes the stop code come first every time. After M32 and M37 P it does not wait, so the order depends on timing there
/// </summary>
[TestFixture]
public class JobStoppedBeforeTheNextUpdate
{
    private FakeFirmwareHost? _host;

    [TearDown]
    public async Task TearDown()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
            _host = null;
        }
    }

    [TestCase(null, "M32 \"job.g\"")]
    [TestCase(null, "M37 P\"job.g\"")]
    [TestCase("M23 \"job.g\"", "M24")]
    public async Task StartGStopsThePrintBeforeTheNextUpdate(string? selectCode, string startCode)
    {
        // One buffered print code, as in the other job tests, so that DSF sends the job code only after the previous one has finished
        FakeFirmwareHost host = _host = await FakeFirmwareHost.StartAsync(configureFirmware: firmware => firmware.EmulatePrinting = true,
            configureSettings: settings => settings.BufferedPrintCodes = 1);
        JobInvariants invariants = JobInvariants.Attach(host);
        await host.ExecuteAsync("G1 H1 X0 Y0 Z0");

        // start.g refuses the job like the checks of CHX start.g, M0 runs stop.g as its macro and the M99 after it ends start.g
        host.WriteMacro("start.g", "M0\nM99\n");
        host.WriteMacro("stop.g", "M118 S\"stop\"\n");
        System.IO.File.WriteAllText(Path.Combine(host.BaseDirectory, "gcodes", "job.g"), "G1 X1\n");
        if (selectCode is not null)
        {
            Assert.That(await host.ExecuteAsync(selectCode), Does.Not.StartWith("Error"));
        }

        // Hold the next update cycle, so that start.g stops the print before DSF gets an update that reports job.duration after M24
        host.Firmware.HoldObjectModelReplies("global");
        host.Firmware.ObjectModel.IncrementSeq("global");
        Assert.That(host.Firmware.WaitUntil(firmware => firmware.HeldObjectModelRequests > 0, FakeFirmwareHost.DefaultTimeout), Is.True, "The update cycle did not ask for global");

        Task<string> start = host.StartCode(startCode);
        Assert.That(host.Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.File).Any(code => code.Text == "M0") && !firmware.IsPrinting,
            FakeFirmwareHost.DefaultTimeout), Is.True, "start.g did not stop the print");
        host.Firmware.ReleaseObjectModelReplies();

        Assert.That(await start.WaitAsync(FakeFirmwareHost.DefaultTimeout), Does.Not.StartWith("Error"));
        await invariants.AssertEndStoppedByCodeAsync("job.g", null);
    }

    /// <summary>
    /// M37 without P only changes or reports the simulation mode (GCodes2.cpp:1551-1574), so a file selected with M23 is not started. RRF reports
    /// no job.duration then, which the Executed handler waits for (MCodeHandler.cs:1627-1640)
    /// </summary>
    [TestCase("M37 S0")]
    [TestCase("M37")]
    public async Task SimulationModeDoesNotStartTheSelectedFile(string code)
    {
        FakeFirmwareHost host = _host = await FakeFirmwareHost.StartAsync();
        System.IO.File.WriteAllText(Path.Combine(host.BaseDirectory, "gcodes", "job.g"), "G1 X1\n");
        Assert.That(await host.ExecuteAsync("M23 \"job.g\""), Is.EqualTo("\n"));

        Assert.That(await host.ExecuteAsync(code), Is.EqualTo("\n"));
        JobProcessor jobProcessor = host.Services.GetRequiredService<JobProcessor>();
        Assert.That(SpinWait.SpinUntil(() => jobProcessor.IsJobRunning, TimeSpan.FromSeconds(1)), Is.False, "DSF started the selected file");
        Assert.That(jobProcessor.IsFileSelected, Is.True);
        Assert.That(host.Firmware.GetReceivedCodes(CodeChannel.File), Is.Empty);
    }
}
