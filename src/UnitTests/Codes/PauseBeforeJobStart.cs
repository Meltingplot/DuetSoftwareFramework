using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetControlServer.Codes;
using DuetControlServer.Codes.Handlers;
using DuetControlServer.Files;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using UnitTests.FakeFirmware;
using Code = DuetControlServer.Commands.Code;

namespace UnitTests.Codes;

/// <summary>
/// CM1 of design/open-findings.md ("Found by the context matrix"): RRF executes M32 or M37 from a channel other than File and so starts the print,
/// then RRF pauses before DSF has run the Executed handler of the code. The handler started the job in DSF although RRF was paused.
/// </summary>
/// <remarks>
/// <para>
/// RRF starts the print within M32 and M37 P (GCodes2.cpp:1159-1224, GCodes3.cpp:320-331, StartPrinting at GCodes.cpp:4017-4096), so the pause
/// belongs to that print. RRF takes no code of File while it is paused (GCodes.cpp:681-693), M24 resumes the print (GCodes2.cpp:1227-1277) and M0
/// cancels it (GCodes2.cpp:835-862). The Executed handler of M24 already asks RRF's status before it resumes a paused job, the handler of M32 and M37
/// did not.
/// </para>
/// <para>
/// The tests hold the Executed stage of the code until DSF has handled the pause, the order of the cells M32_*_PauseReported and M37_*_PauseReported of
/// <see cref="ExecutedContextMatrix"/>. RRF references are to the RRF fork at 00da63feb, the pin of firmware/RepRapFirmware.
/// </para>
/// </remarks>
[TestFixture]
public class PauseBeforeJobStart
{
    private const string JobFile = "job.g";

    /// <summary>
    /// Holds the Executed stage of the first code that matches until <see cref="Release"/> is called
    /// </summary>
    private sealed class Hold(Func<Code, bool> match)
    {
        private int _taken;
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Completes when the held code has reached its Executed handler
        /// </summary>
        public Task Entered => _entered.Task;

        /// <summary>
        /// Completes when the Executed handler of the held code has returned
        /// </summary>
        public Task Completed => _completed.Task;

        /// <summary>
        /// Let the held code go on
        /// </summary>
        public void Release() => _released.TrySetResult();

        public async ValueTask ExecutedAsync(Code code, Func<ValueTask> handler)
        {
            bool held = match(code) && Interlocked.Exchange(ref _taken, 1) == 0;
            if (held)
            {
                _entered.TrySetResult();
                await _released.Task;
            }
            try
            {
                await handler();
            }
            finally
            {
                if (held)
                {
                    _completed.TrySetResult();
                }
            }
        }
    }

    /// <summary>
    /// The M-code handler of DCS with a <see cref="Hold"/> in front of its Executed stage
    /// </summary>
    private sealed class HoldingCodeHandler(ICodeHandler handler, Hold hold) : ICodeHandler
    {
        public ValueTask<Message?> ProcessAsync(Code code, CancellationToken cancellationToken) => handler.ProcessAsync(code, cancellationToken);

        public ValueTask CodeExecutedAsync(Code code, CancellationToken cancellationToken) => hold.ExecutedAsync(code, () => handler.CodeExecutedAsync(code, cancellationToken));
    }

    private FakeFirmwareHost? _host;
    private Hold? _hold;

    private FakeFirmwareHost Host => _host!;

    private FakeFirmware.FakeFirmware Firmware => Host.Firmware;

    private JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

    [TearDown]
    public async Task TearDown()
    {
        _hold?.Release();
        if (_host is not null)
        {
            await _host.DisposeAsync();
            _host = null;
        }
        _hold = null;
    }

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

    private string[] ExecutedJobCodes() => [.. Firmware.GetExecutedCodes(CodeChannel.File).Select(code => code.Text)];

    private string[] ReceivedJobCodes() => [.. Firmware.GetReceivedCodes(CodeChannel.File).Select(code => code.Text)];

    /// <summary>
    /// Whether DSF keeps the job paused and has no task printing it. Read under the job lock, because the print loop changes both together
    /// </summary>
    private bool JobPausedInDsf()
    {
        using (Jobs.Lock())
        {
            return Jobs.IsPaused && !Jobs.IsProcessing;
        }
    }

    /// <summary>
    /// Start the job with a code from HTTP, pause it from Telnet while the Executed handler of the code is held, then let the handler go on
    /// </summary>
    /// <param name="code">M32 or M37 P that starts the job</param>
    /// <returns>Job invariants of the host</returns>
    private async Task<JobInvariants> PauseBeforeTheExecutedHandlerAsync(string code)
    {
        int major = int.Parse(code.AsSpan(1, 2));
        Hold hold = _hold = new Hold(item => item.Channel == CodeChannel.HTTP && item.Type == CodeType.MCode && item.MajorNumber == major);

        // One buffered print code, as in the context matrix
        _host = await FakeFirmwareHost.StartAsync(
            configureFirmware: firmware => firmware.EmulatePrinting = true,
            configureSettings: settings => settings.BufferedPrintCodes = 1,
            configureServices: services => services.AddKeyedSingleton<ICodeHandler>(Keys.MCodes, (provider, _) => new HoldingCodeHandler(ActivatorUtilities.CreateInstance<MCodeHandler>(provider), hold)));
        JobInvariants invariants = JobInvariants.Attach(Host);
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", JobFile), "G1 X1\nG1 X2\n");

        Task<string> start = Host.StartCode(code);
        Assert.That(await Task.WhenAny(hold.Entered, Task.Delay(FakeFirmwareHost.DefaultTimeout)), Is.SameAs(hold.Entered), $"{code} did not reach its Executed handler");
        Assert.That(Firmware.PrintingFileName, Does.EndWith(JobFile), $"RRF did not start the print with {code}");

        // A full update needs transfers after the one with PrintPaused, so DSF has handled the pause then
        Assert.That(await Host.ExecuteAsync("M25", CodeChannel.Telnet), Does.StartWith("Printing paused"));
        await Host.Model.WaitForFullUpdateAsync().WaitAsync(FakeFirmwareHost.DefaultTimeout);
        hold.Release();
        await hold.Completed.WaitAsync(FakeFirmwareHost.DefaultTimeout);
        Assert.That(await start.WaitAsync(FakeFirmwareHost.DefaultTimeout), Does.Not.Contain("Error"), $"{code} failed");
        return invariants;
    }

    /// <summary>
    /// The job stays paused in DSF as in RRF, and M24 resumes it: the job runs to its end
    /// </summary>
    [TestCase("M32 \"job.g\"")]
    [TestCase("M37 P\"job.g\"")]
    public async Task M24ResumesTheJob(string code)
    {
        JobInvariants invariants = await PauseBeforeTheExecutedHandlerAsync(code);

        // RRF has paused the print, so DSF keeps the job paused (I2) and sends nothing of the file
        Assert.That(await WaitForAsync(JobPausedInDsf), Is.True, "DSF did not keep the job paused");
        await invariants.AssertStepAsync($"pause reported before the Executed handler of {code}");
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.Paused));
        Assert.That(ReceivedJobCodes(), Is.Empty, "DSF sent the job although RRF has paused its print");

        Assert.That(await Host.ExecuteAsync("M24", CodeChannel.Telnet), Does.StartWith("Printing resumed"));
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected && !Firmware.IsPrinting), Is.True, "The job did not end");
        Assert.That(ExecutedJobCodes(), Does.Contain("G1 X1").And.Contain("G1 X2"), "The job did not run");
        await invariants.AssertEndAsync(JobFile);
    }

    /// <summary>
    /// M0 from another channel cancels the paused print (GCodes2.cpp:835-862). DSF accepts it only while it has the job paused or RRF holds it
    /// (MCodeHandler.cs:111-121), so it refused M0 with "Pause the print before attempting to cancel it" while it printed the job that RRF had paused
    /// </summary>
    [Test]
    public async Task M0CancelsTheJob()
    {
        JobInvariants invariants = await PauseBeforeTheExecutedHandlerAsync($"M32 \"{JobFile}\"");

        Assert.That(await Host.ExecuteAsync("M0", CodeChannel.Telnet), Does.Not.Contain("Error"));
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected && !Firmware.IsPrinting), Is.True, "The job did not end");
        Assert.That(ExecutedJobCodes(), Is.Empty, "The cancelled job ran");
        await invariants.AssertEndAsync();
    }
}
