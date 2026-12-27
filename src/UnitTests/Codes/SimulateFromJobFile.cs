using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer.Files;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using UnitTests.FakeFirmware;
using SbcRequest = DuetControlServer.Link.Protocol.SbcRequests.Request;

namespace UnitTests.Codes;

/// <summary>
/// TK4 of design/open-findings.md: M37 P in a job file. RRF refuses M37 P while a file is printed (RRF src/GCodes/GCodes3.cpp:288-292,
/// "cannot simulate while a file is being printed", prefixed with the code by GCodes2.cpp:5206-5212), and the print goes on. Until the fix DSF
/// selected the file for an M37 from File (MCodeHandler.cs:558-575 at aa8765f73), which cancelled the job and the token of the M37 with it
/// (JobProcessor.cs:344-354), so RRF never got the code, and the print loop selected the file after the job had ended without starting it
/// (JobProcessor.cs:1004-1009): a file stayed selected in DSF while RRF was idle. Now DSF passes M37 from the file channels to RRF, as it did for File2
/// </summary>
/// <remarks>RRF references are to the RRF fork at 00da63feb, the pin of firmware/RepRapFirmware</remarks>
[TestFixture]
public class SimulateFromJobFile
{
    private FakeFirmwareHost? _host;

    private FakeFirmwareHost Host => _host!;

    private JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

    [TearDown]
    public async Task TearDown()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
            _host = null;
        }
    }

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
            await Task.Delay(10);
        }
        return true;
    }

    private async Task<string[]> ErrorMessagesAsync()
    {
        using (await Host.Model.AccessReadOnlyAsync())
        {
            return [.. Host.Model.Messages.Where(message => message.Type == MessageType.Error).Select(message => message.Content)];
        }
    }

    /// <summary>
    /// M37 P of another file and of the job file itself in the job: RRF gets the code and refuses it, the job runs to its end and no file is selected
    /// afterwards
    /// </summary>
    /// <param name="simulatedFile">File that the M37 in the job names</param>
    [TestCase("other.g")]
    [TestCase("job.g")]
    public async Task M37InTheJobFileIsRefusedByRrf(string simulatedFile)
    {
        // The fake firmware refuses M37 P while printing only when it emulates printing (FakeGCodesPrinting.SimulateFile)
        _host = await FakeFirmwareHost.StartAsync(configureFirmware: firmware => firmware.EmulatePrinting = true);
        WriteJob("job.g", $"G1 X1\nM37 P\"{simulatedFile}\"\nG1 X2\n");
        WriteJob("other.g", "G1 Y1\n");

        Assert.That(await Host.ExecuteAsync("M32 \"job.g\""), Does.StartWith("File job.g selected for printing"));
        Assert.That(await WaitForAsync(() => Host.Firmware.GetReceivedRequests().Any(request => request.Request == SbcRequest.PrintStopped)), Is.True, "The job did not end");
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "A file is still selected after the job");

        // RRF got the M37, and the job ran to its end
        Assert.That(Host.Firmware.GetExecutedCodes(CodeChannel.File).Select(code => code.Text), Is.EqualTo(new[] { "G1 X1", $"M37 P\"{simulatedFile}\"", "G1 X2", "M400" }));
        Assert.That(Host.Firmware.GetReceivedRequests().Where(request => request.Request == SbcRequest.PrintStopped).Select(request => request.PrintStoppedReason),
            Is.EqualTo(new[] { DuetControlServer.Link.Protocol.Shared.PrintStoppedReason.NormalCompletion }));
        Assert.That((await ErrorMessagesAsync()).Select(message => message.TrimEnd()), Is.EqualTo(new[] { "M37: cannot simulate while a file is being printed" }), "RRF did not refuse the M37");

        // Only the job file was announced to RRF, and nothing is selected or printed afterwards
        Assert.That(Host.Firmware.GetReceivedRequests().Where(request => request.Request == SbcRequest.SetPrintFileInfo).Select(request => request.Text),
            Has.Exactly(1).Items.And.All.EndsWith("job.g"));
        await Task.Delay(500);
        Assert.That(Jobs.IsFileSelected, Is.False, "DSF selected a file after the job had ended");
        Assert.That(Jobs.IsSimulating, Is.False);
        Assert.That(Host.Firmware.IsPrinting, Is.False);
    }
}
