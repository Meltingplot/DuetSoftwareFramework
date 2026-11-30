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
/// CM2 of design/open-findings.md ("Found by the context matrix"): RRF executes an M32 of the job file that chains to another file, then RRF pauses
/// before DSF has run the Executed handler of that M32. The job stayed paused for good, and an M0 that cancelled it did not end it either.
/// </summary>
/// <remarks>
/// <para>
/// RRF starts the next print within the M32 (GCodes2.cpp:1159-1224, StartPrinting at GCodes.cpp:4017-4096), so the pause belongs to that print,
/// which M24 resumes and M0 cancels (GCodes2.cpp:835-862). DSF selects the next file in the M32 already and keeps it pending until the task of the
/// first file has ended (JobProcessor.SelectFileAsync). After the pause that task waits for a resume (JobProcessor.DoFilePrint), which Resume did
/// not give while a file was pending, and Cancel ended with the same Resume.
/// </para>
/// <para>
/// The tests hold the Executed stage of the chaining M32 until DSF has handled the pause, the order of the cell M32_JobFile_PauseReported of
/// <see cref="ExecutedContextMatrix"/>. RRF references are to the RRF fork at 00da63feb, the pin of firmware/RepRapFirmware.
/// </para>
/// </remarks>
[TestFixture]
public class ChainedM32Pause
{
    private const string JobFile = "job.g";
    private const string ChainedJobFile = "job2.g";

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
    /// Whether DSF keeps the job paused and has no task printing it. Read under the job lock, because the print task changes both together
    /// </summary>
    private bool JobPausedInDsf()
    {
        using (Jobs.Lock())
        {
            return Jobs.IsPaused && !Jobs.IsProcessing;
        }
    }

    /// <summary>
    /// Start the job that chains with M32, pause it from Telnet while the Executed handler of the M32 is held, then let the handler go on
    /// </summary>
    /// <returns>Job invariants of the host</returns>
    private async Task<JobInvariants> PauseBeforeTheExecutedHandlerOfTheChainingM32Async()
    {
        Hold hold = _hold = new Hold(code => code.Channel == CodeChannel.File && code.Type == CodeType.MCode && code.MajorNumber == 32);

        // One buffered print code, so that the M32 is the last code that DSF reads of the first file before the M32 has finished
        _host = await FakeFirmwareHost.StartAsync(
            configureFirmware: firmware => firmware.EmulatePrinting = true,
            configureSettings: settings => settings.BufferedPrintCodes = 1,
            configureServices: services => services.AddKeyedSingleton<ICodeHandler>(Keys.MCodes, (provider, _) => new HoldingCodeHandler(ActivatorUtilities.CreateInstance<MCodeHandler>(provider), hold)));
        JobInvariants invariants = JobInvariants.Attach(Host);
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", JobFile), $"G1 X1\nM32 \"{ChainedJobFile}\"\n");
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", ChainedJobFile), "G1 X5\nG1 X6\n");

        Assert.That(await Host.ExecuteAsync($"M32 \"{JobFile}\""), Does.StartWith($"File {JobFile} selected for printing"));
        Assert.That(await Task.WhenAny(hold.Entered, Task.Delay(FakeFirmwareHost.DefaultTimeout)), Is.SameAs(hold.Entered), "The chaining M32 did not reach its Executed handler");
        Assert.That(Firmware.PrintingFileName, Does.EndWith(ChainedJobFile), "RRF did not start the chained file with the M32");

        // A full update needs transfers after the one with PrintPaused, so DSF has handled the pause then
        Assert.That(await Host.ExecuteAsync("M25", CodeChannel.Telnet), Does.StartWith("Printing paused"));
        await Host.Model.WaitForFullUpdateAsync().WaitAsync(FakeFirmwareHost.DefaultTimeout);
        hold.Release();
        await hold.Completed.WaitAsync(FakeFirmwareHost.DefaultTimeout);

        // RRF has paused the print of the chained file, so DSF keeps the job paused (I2) and sends nothing of the chained file. The task of the
        // first file waits for a full update before it settles (JobProcessor.DoFilePrint), and without the check of the pause in the Executed
        // handler of M32 it then ends and the chained file starts
        Assert.That(await WaitForAsync(JobPausedInDsf), Is.True, "DSF did not keep the job paused");
        await invariants.AssertStepAsync("pause reported before the Executed handler of the chaining M32");
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.Paused));
        Assert.That(ReceivedJobCodes(), Does.Not.Contain("G1 X5"), "DSF sent the chained file although RRF has paused its print");
        return invariants;
    }

    /// <summary>
    /// M24 resumes the print that the M32 started: the first job ends and the chained file runs to its end
    /// </summary>
    [Test]
    public async Task M24ResumesTheChainedFile()
    {
        JobInvariants invariants = await PauseBeforeTheExecutedHandlerOfTheChainingM32Async();

        Assert.That(await Host.ExecuteAsync("M24", CodeChannel.Telnet), Does.StartWith("Printing resumed"));
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected && !Firmware.IsPrinting), Is.True, "The job did not end");
        Assert.That(ExecutedJobCodes(), Does.Contain("G1 X5").And.Contain("G1 X6"), "The chained file did not run");

        // In the print that the M32 started, which the end of the first job ended before the fix of CM5 (ChainedM32End)
        Assert.That(Firmware.GetExecutedCodes(CodeChannel.File).Where(code => !code.IsFromMacro && code.FilePosition is not null && !code.ExecutedWhilePrinting).Select(code => code.Text),
            Is.Empty, "RRF executed job codes outside a print");
        await invariants.AssertEndAsync(ChainedJobFile);
    }

    /// <summary>
    /// M0 cancels the paused print that the M32 started (GCodes2.cpp:835-862): the first job ends and the chained file does not start
    /// </summary>
    [Test]
    public async Task M0CancelsTheChainedFile()
    {
        JobInvariants invariants = await PauseBeforeTheExecutedHandlerOfTheChainingM32Async();

        Assert.That(await Host.ExecuteAsync("M0", CodeChannel.Telnet), Does.Not.Contain("Error"));
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected && !Firmware.IsPrinting), Is.True, "The job did not end");
        Assert.That(ReceivedJobCodes(), Does.Not.Contain("G1 X5"), "DSF started the chained file after the print was cancelled");
        await invariants.AssertEndAsync();
    }
}
