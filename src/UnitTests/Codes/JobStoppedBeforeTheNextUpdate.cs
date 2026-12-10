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
/// M32 and M37 P start the print in RRF whenever they succeed (GCodes2.cpp:1216, GCodes3.cpp:330), and RRF runs start.g right after StartedPrint
/// (GCodes.cpp:4120-4128), which may stop the print again before DSF gets the next full object model update. Upstream 35d31a58f made the Executed
/// handler of M24 wait for that update and start the job only if RRF reports job.duration, because M24 may only have released a feed hold. M32 and M37
/// went through the same check, so DSF never started the job that RRF had started and stopped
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

    [TestCase("M32 \"job.g\"")]
    [TestCase("M37 P\"job.g\"")]
    public async Task StartGStopsThePrintBeforeTheNextUpdate(string startCode)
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

        // Hold the next update cycle, so that start.g stops the print before DSF gets an update that reports job.duration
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
    /// no job.duration then, which the Executed handler waits for (MCodeHandler.cs:1624-1625)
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
