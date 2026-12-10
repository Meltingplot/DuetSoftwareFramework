using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetControlServer.Files;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Codes;

/// <summary>
/// Repros for the findings of the cancellation token inventory (CancellationTokenInventory.md, TK1 and TK2). They have the shape of ST1
/// (MacroResumeBeforeM99.cs): RRF has executed a code, and the step DSF owes in the Executed stage waits with the token of the code. An abort of
/// the macro that sent the code, e.g. by an M99 right after it, cancels that wait.
/// </summary>
/// <remarks>
/// Both repros fail on v3.7-dev cd7076048 and pass with the reset of the code's cancellation token in MCodeHandler.CodeExecutedAsync (cases 0/1/32/37 and 121).
/// RRF references are to the RRF fork at 00da63feb, the pin of firmware/RepRapFirmware.
/// </remarks>
[TestFixture]
public class TokenLifetimeFindings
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

    private string[] JobCodes() => [.. Host.Firmware.GetExecutedCodes(CodeChannel.File).Select(code => code.Text)];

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

    /// <summary>
    /// TK1: M121 waited for a full object model update with the token of the code (now MCodeHandler.cs:1591) when more than one motion system is in use.
    /// RRF passes M121 to DSF only then (RRF src/GCodes/GCodes2.cpp:769), and move.motionSystems has one entry per motion system in use
    /// (src/Movement/Move.cpp:119), which M596 raises (src/GCodes/GCodes5.cpp:134). The M99 after the M121 aborts the macro while the M121 waits.
    /// Before the fix (channel token at MCodeHandler.cs:1579-1580) the wait then threw, Executed.ProcessCodeAsync does not catch it (Executed.cs:88-96 are outside the try of :166), and
    /// PipelineStackItem.cs:85-88 logs it as an error, as in the journal of ST1. Invariant I4 of design/job-path-regression-plan.md forbids that
    /// </summary>
    [Test]
    public async Task M121FollowedByM99LeavesNoErrorInTheExecutedStage()
    {
        ErrorLog log = new();
        _host = await FakeFirmwareHost.StartAsync(configureServices: services => services.AddLogging(builder => builder.AddProvider(log)));

        // Two motion systems in use, as after M596 P1
        Host.Firmware.ObjectModel.Set("move.motionSystems", JsonNode.Parse("[{},{}]"));
        await Host.Model.WaitForFullUpdateAsync();
        Assert.That(Host.Model.MultipleMotionSystemsConfigured, Is.True, "DSF did not see the second motion system");

        // M120 first, because an M121 without M120 pops the macro level itself in RRF (comment at RRF src/GCodes/GCodes2.cpp:2358-2361)
        Host.WriteMacro("pop.g", "M120\nM121\nM99\n");

        // Hold the next update cycle, so that the M121 waits for the one after it
        Host.Firmware.HoldObjectModelReplies("global");
        Host.Firmware.ObjectModel.IncrementSeq("global");
        Assert.That(Host.Firmware.WaitUntil(firmware => firmware.HeldObjectModelRequests > 0, FakeFirmwareHost.DefaultTimeout), Is.True, "The update cycle did not ask for global");

        Task<string> macro = Host.StartCode("M98 P\"pop.g\"");
        Assert.That(Host.Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.HTTP).Any(code => code.Text == "M99"), FakeFirmwareHost.DefaultTimeout), Is.True, "M99 did not reach the firmware");

        // RRF sends the abort request for M99 with the next transfer, give DSF the time to abort the macro while the M121 waits
        await Task.Delay(500);
        Host.Firmware.ReleaseObjectModelReplies();
        await macro.WaitAsync(FakeFirmwareHost.DefaultTimeout);

        Assert.That(log.CancelledErrors, Is.Empty, "An executed code of the macro failed because the M99 after it cancelled its token");
    }

    /// <summary>
    /// TK2: M32 from a macro outside the job channels keeps the token of its macro (ProcessAsync switches to the channel token only for File/File2,
    /// MCodeHandler.cs:284-288), and the Executed stage took the job lock with it before it called Resume, until the fix at MCodeHandler.cs:1565-1566. If another
    /// holder has that lock when the M99 after the M32 aborts the macro, the lock wait throws and Resume is skipped. RRF has started the print by
    /// then, DSF keeps the file selected and its print loop waits for a resume (JobProcessor.cs:800). Holders of the job lock are the pause
    /// handling (LinkService.cs:1039), file aborts (Processor.cs:904, :943, :1012), job codes on other channels and M122 (JobProcessor.cs:1085).
    /// The test plays that holder and keeps the lock until DSF has handled the abort of the macro
    /// </summary>
    [Test]
    public Task M32FollowedByM99StartsTheJobWhileTheJobLockIsHeld() => RunM32MacroAsync(holdJobLock: true);

    /// <summary>
    /// Counterpart to <see cref="M32FollowedByM99StartsTheJobWhileTheJobLockIsHeld"/>: without another holder of the job lock the Executed stage gets
    /// the free lock even with a cancelled token (UnitTests/Utility/AsyncLockCancelledToken.cs), so the job starts. TK2 needs the held lock
    /// </summary>
    [Test]
    public Task M32FollowedByM99StartsTheJob() => RunM32MacroAsync(holdJobLock: false);

    /// <summary>
    /// Run the macro "M32, M99" and check that the selected job is printed
    /// </summary>
    /// <param name="holdJobLock">Whether the test holds the job lock from the moment RRF completes the M32 until DSF has handled the abort of the macro</param>
    private async Task RunM32MacroAsync(bool holdJobLock)
    {
        ErrorLog log = new();
        _host = await FakeFirmwareHost.StartAsync(configureServices: services => services.AddLogging(builder => builder.AddProvider(log)));
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", "job.g"), "G1 X1\nG1 X2\n");
        Host.WriteMacro("start-job.g", "M32 \"job.g\"\nM99\n");

        // RRF completes the M32 only when the test lets it, so that the test can take the job lock first
        using ManualResetEventSlim release = new();
        int m32Seen = 0;
        Host.Firmware.OnCode("M32", _ =>
        {
            Volatile.Write(ref m32Seen, 1);
            return release.IsSet ? FakeReply.Ok() : FakeReply.NotFinished;
        });

        Task<string> macro = Host.StartCode("M98 P\"start-job.g\"");
        Assert.That(Host.Firmware.WaitUntil(_ => Volatile.Read(ref m32Seen) == 1, FakeFirmwareHost.DefaultTimeout), Is.True, "M32 did not reach the firmware");

        IDisposable? jobLock = holdJobLock ? Jobs.Lock() : null;
        try
        {
            release.Set();
            Assert.That(Host.Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.HTTP).Any(code => code.Text == "M99"), FakeFirmwareHost.DefaultTimeout), Is.True, "M99 did not reach the firmware");

            // RRF sends the abort request for M99 with the next transfer, give DSF the time to abort the macro while the M32 waits for the lock
            await Task.Delay(500);
        }
        finally
        {
            jobLock?.Dispose();
        }
        await macro.WaitAsync(FakeFirmwareHost.DefaultTimeout);

        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, $"The job selected by M32 did not run to its end after the macro returned with M99. Errors: {string.Join("; ", log.CancelledErrors)}");
        Assert.That(JobCodes(), Is.EqualTo(new[] { "G1 X1", "G1 X2", "M400" }));
    }

    /// <summary>
    /// Collects the log entries of DCS at level Error and above that carry an <see cref="OperationCanceledException"/>
    /// </summary>
    private sealed class ErrorLog : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _cancelledErrors = new();

        public IReadOnlyList<string> CancelledErrors => [.. _cancelledErrors];

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose() { }

        private sealed class Logger(ErrorLog log, string categoryName) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Error && exception is OperationCanceledException)
                {
                    // Name the DCS methods the exception came through, so that the failure shows which wait was cancelled
                    IEnumerable<string> frames = (exception.StackTrace ?? string.Empty).Split('\n')
                        .Select(line => line.Trim())
                        .Where(line => line.StartsWith("at DuetControlServer.", StringComparison.Ordinal))
                        .Select(line => line[3..(line.IndexOf('(') is int paren and > 0 ? paren : line.Length)]);
                    log._cancelledErrors.Enqueue($"{logLevel} {categoryName}: {formatter(state, exception)} ({exception.GetType().Name} in {string.Join(" <- ", frames)})");
                }
            }
        }
    }
}
