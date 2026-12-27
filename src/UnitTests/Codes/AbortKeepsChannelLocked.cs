using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetControlServer.Codes.Handlers;
using DuetControlServer.Files;
using DuetControlServer.Link;
using DuetControlServer.Link.Channel;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using UnitTests.FakeFirmware;
using Code = DuetControlServer.Commands.Code;

namespace UnitTests.Codes;

/// <summary>
/// Tests that the abort of all files keeps the lock of its channel until every file is aborted, also when the abort passes the token of the macro
/// that it aborts itself (design/open-findings.md, UT4). <c>abort</c> (KeywordHandler.cs:170) and a failed meta command or G0-G3 of a file
/// (ProcessInternally.cs:46) pass the token of their code, which is the token of their macro (MacroFile.cs:346, Code.cs:287). AbortAllFilesAsync cancels it when it
/// aborts that macro (Processor.cs:1005, MacroFile.cs:241). If it then waits for anything, here the lock of the calling macro (Processor.cs:982),
/// AbortAllAsync stopped waiting for it through that token and released the lock of the channel (LinkInterface.cs:567-573). The link task then ran the
/// channel with the calling macro still on the stack and not aborted, and sent the code after its M98 to RRF, which ran it.
/// The tests hold the lock of the calling macro, as its reader does while it parses a line (CodeFile.cs:397), and hold the transfers, so that the
/// abort runs on the test thread up to that wait and the window does not depend on timing
/// </summary>
[TestFixture]
public class AbortKeepsChannelLocked
{
    private static readonly TimeSpan Timeout = FakeFirmwareHost.DefaultTimeout;

    // Code of the calling macro after its call of the macro that aborts. abort ends all nested macros (wiki, Gcode_meta_commands.md "Abort command"),
    // so RRF must never run it
    private const string CodeAfterCall = "G4 P1";
    private const string OuterMacro = "M98 P\"inner.g\"\n" + CodeAfterCall + "\n";

    /// <summary>
    /// Stack of the HTTP channel while the inner macro runs
    /// </summary>
    /// <param name="OuterLevel">Stack level of the calling macro</param>
    /// <param name="Outer">Calling macro</param>
    /// <param name="Inner">Macro called by it</param>
    private sealed record Nesting(StackState OuterLevel, MacroFile Outer, MacroFile Inner);

    /// <summary>
    /// What the link task did while the abort was not finished
    /// </summary>
    /// <param name="AbortReturned">Whether the abort had returned while the calling macro was still on the stack</param>
    /// <param name="Sent">Whether DSF sent the code after the call to RRF again</param>
    /// <param name="Executed">Whether RRF ran the code after the call</param>
    private sealed record Window(bool AbortReturned, bool Sent, bool Executed);

    private static Processor Http(FakeFirmwareHost host) => host.Services.GetRequiredService<Manager>()[CodeChannel.HTTP];

    private static int SentCount(FakeFirmware.FakeFirmware firmware) => firmware.GetReceivedCodes(CodeChannel.HTTP).Count(code => code.Text == CodeAfterCall);

    private static bool WasExecuted(FakeFirmware.FakeFirmware firmware) => firmware.GetExecutedCodes(CodeChannel.HTTP).Any(code => code.Text == CodeAfterCall);

    /// <summary>
    /// Wait until the inner macro runs on top of the outer one and the code after the call waits on the level of the outer macro, at the firmware stage
    /// (Processor.Push suspends it there when RRF asks for the inner macro, Processor.cs:327-355)
    /// </summary>
    private static async Task<Nesting> WaitForNestingAsync(Processor http)
    {
        DateTime deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            using (await http.LockAsync())
            {
                StackState[] levels = [.. http.Stack];
                if (levels.Length == 3 && levels[0].File is MacroFile { JustStarted: false } inner && levels[1].File is MacroFile outer &&
                    (levels[1].SuspendedCodes.Any(code => code.ToString() == CodeAfterCall) ||
                     (levels[1].PendingCodes.Reader.TryPeek(out Code? pending) && pending.ToString() == CodeAfterCall)))
                {
                    return new Nesting(levels[1], outer, inner);
                }
            }
            Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "The inner macro did not start with the code after the call waiting at the firmware stage");
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// Hold the transfers, so that the link task waits outside the lock of every channel
    /// </summary>
    private static void HoldTransfers(FakeFirmwareHost host)
    {
        host.Firmware.HoldTransfers();
        Assert.That(host.Firmware.WaitUntil(firmware => firmware.IsTransferHeld, Timeout), Is.True, "The transfers were not held");
    }

    /// <summary>
    /// Check if a lock is free without waiting for it. AsyncLock takes a free lock even with a cancelled token and throws only if it would have to wait
    /// </summary>
    private static async Task<bool> IsFreeAsync(Func<CancellationToken, ValueTask<IDisposable>> lockAsync)
    {
        try
        {
            using (await lockAsync(new CancellationToken(true)))
            {
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task IgnoreCancellation(Task task)
    {
        try
        {
            await task.WaitAsync(Timeout);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the abort
        }
    }

    /// <summary>
    /// Let the transfers go on while the test still holds the lock of the outer macro. If the abort has returned, its channel is free: then wait until
    /// the link task has run the channel, as it does on a printer while the reader of the outer macro holds its lock. Otherwise the abort holds the
    /// channel, so the link task waits for it and there is nothing to wait for
    /// </summary>
    private static Window LetTheLinkTaskRun(FakeFirmwareHost host, bool abortReturned, int sentBefore, ManualResetEventSlim releaseG4)
    {
        host.Firmware.ReleaseTransfers();
        if (!abortReturned)
        {
            return new Window(false, false, false);
        }

        bool sent = host.Firmware.WaitUntil(firmware => SentCount(firmware) > sentBefore, Timeout);
        releaseG4.Set();
        bool executed = sent && host.Firmware.WaitUntil(WasExecuted, Timeout);
        return new Window(true, sent, executed);
    }

    /// <summary>
    /// Hold the lock of the outer macro and the transfers, start the abort on the test thread, and let the link task run while the lock is still held
    /// </summary>
    /// <param name="runAbort">Start the abort and tell whether it has returned</param>
    /// <returns>What happened in the window, and how often DSF had sent the code after the call before the abort</returns>
    private static async Task<(Window Window, int SentBefore)> RunInTheWindowAsync(FakeFirmwareHost host, Processor http, Nesting nesting, ManualResetEventSlim releaseG4,
        Func<bool> runAbort)
    {
        IDisposable outerLock = await nesting.Outer.LockAsync(CancellationToken.None);
        try
        {
            HoldTransfers(host);
            Assert.That(await IsFreeAsync(http.LockAsync), Is.True, "The channel is locked");
            Assert.That(await IsFreeAsync(nesting.Inner.LockAsync), Is.True, "The inner macro is locked");
            int sentBefore = SentCount(host.Firmware);

            // NUnit runs the test under its own synchronization context, which the gate would not inline into, and which the abort would capture.
            // DSF runs codes on the thread pool without one
            bool returned;
            SynchronizationContext? context = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                returned = runAbort();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(context);
            }
            Assert.That(nesting.OuterLevel.StartCode, Is.Null,
                $"The abort did not run on the test thread up to the wait for the outer macro (returned {returned}, stack depth {http.Stack.Count}, inner aborted {nesting.Inner.IsAborted}, inner just started {nesting.Inner.JustStarted})");
            return (LetTheLinkTaskRun(host, returned, sentBefore, releaseG4), sentBefore);
        }
        finally
        {
            host.Firmware.ReleaseTransfers();
            outerLock.Dispose();
            releaseG4.Set();
        }
    }

    /// <summary>
    /// End the test: wait for the abort, the M98 of the client and RRF, and check what happened
    /// </summary>
    private static async Task FinishAsync(FakeFirmwareHost host, JobInvariants invariants, Window window, int sentBefore, Task abort, Task m98)
    {
        await IgnoreCancellation(abort);
        await IgnoreCancellation(m98);
        Assert.That(host.Firmware.WaitUntil(firmware => firmware.IsIdle(CodeChannel.HTTP), Timeout), Is.True, "RRF did not finish the HTTP channel");

        Assert.Multiple(() =>
        {
            Assert.That(window.AbortReturned, Is.False, "The abort returned while the calling macro was still on the stack, so the lock of the channel was free before all files were aborted");
            Assert.That(window.Sent || SentCount(host.Firmware) > sentBefore, Is.False, $"DSF sent {CodeAfterCall} of the aborted calling macro to RRF again");
            Assert.That(window.Executed || WasExecuted(host.Firmware), Is.False, $"RRF ran {CodeAfterCall} of the aborted calling macro");
        });

        // I5: every channel free, also the HTTP channel whose abort raced with the link task
        await invariants.AssertEndAsync();
    }

    [Test]
    public async Task AbortAllAsyncWithTheTokenOfTheAbortedMacroReturnsWhenAllFilesAreAborted()
    {
        // The call that abort (KeywordHandler.cs:170) and a failed meta command (ProcessInternally.cs:46) make, with the token of the macro they abort
        await using FakeFirmwareHost host = await FakeFirmwareHost.StartAsync();
        JobInvariants invariants = JobInvariants.Attach(host);
        using ManualResetEventSlim releaseG4 = new();
        host.Firmware.OnCode("G4", code => (code.Text == "G4 P0" && !releaseG4.IsSet) ? FakeReply.NotFinished : null);
        host.WriteMacro("outer.g", OuterMacro);
        host.WriteMacro("inner.g", "G4 P0\n");
        Task<string> m98 = host.StartCode("M98 P\"outer.g\"");
        Assert.That(host.Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.HTTP)?.Text == "G4 P0", Timeout), Is.True, "The inner macro did not start");

        Processor http = Http(host);
        Nesting nesting = await WaitForNestingAsync(http);
        Task abort = Task.CompletedTask;
        (Window window, int sentBefore) = await RunInTheWindowAsync(host, http, nesting, releaseG4, () =>
        {
            // Every lock up to the one of the outer macro is free, so this runs on the test thread until it waits for that lock
            abort = host.Services.GetRequiredService<LinkInterface>().AbortAllAsync(CodeChannel.HTTP, true, nesting.Inner.CancellationToken);
            return abort.IsCompleted;
        });
        await FinishAsync(host, invariants, window, sentBefore, abort, m98);
    }

    /// <summary>
    /// Keyword handler of DCS that holds abort until the test runs it. The test completes the gate on its own thread, and the gate does not run its
    /// continuations asynchronously, so the abort runs on the test thread until it waits for something
    /// </summary>
    private sealed class GatedKeywordHandler(ICodeHandler handler) : ICodeHandler
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _gate = new();
        private volatile bool _returned;

        public Task Entered => _entered.Task;

        public bool Returned => _returned;

        public void RunAbort() => _gate.SetResult();

        public async ValueTask<Message?> ProcessAsync(Code code, CancellationToken cancellationToken)
        {
            if (code.Keyword != KeywordType.Abort)
            {
                return await handler.ProcessAsync(code, cancellationToken);
            }

            _entered.TrySetResult();
            await _gate.Task;
            try
            {
                return await handler.ProcessAsync(code, cancellationToken);
            }
            finally
            {
                _returned = true;
            }
        }

        public ValueTask CodeExecutedAsync(Code code, CancellationToken cancellationToken) => handler.CodeExecutedAsync(code, cancellationToken);
    }

    [Test]
    public async Task AbortInANestedMacroEndsTheCallingMacroBeforeTheChannelGoesOn()
    {
        // abort without a message evaluates nothing (Expressions.cs:425), so it runs to AbortAllAsync without waiting while its flush finds the
        // channel idle (Processor.cs:715-721)
        await using FakeFirmwareHost host = await FakeFirmwareHost.StartAsync(configureServices: services =>
            services.AddKeyedSingleton<ICodeHandler>(Keys.Keywords, (provider, _) => new GatedKeywordHandler(ActivatorUtilities.CreateInstance<KeywordHandler>(provider))));
        JobInvariants invariants = JobInvariants.Attach(host);
        GatedKeywordHandler keywords = (GatedKeywordHandler)host.Services.GetRequiredKeyedService<ICodeHandler>(Keys.Keywords);
        using ManualResetEventSlim releaseG4 = new(true);
        host.WriteMacro("outer.g", OuterMacro);
        host.WriteMacro("inner.g", "abort\n");
        Task<string> m98 = host.StartCode("M98 P\"outer.g\"");
        await keywords.Entered.WaitAsync(Timeout);

        Processor http = Http(host);
        Nesting nesting = await WaitForNestingAsync(http);
        (Window window, int sentBefore) = await RunInTheWindowAsync(host, http, nesting, releaseG4, () =>
        {
            keywords.RunAbort();
            return keywords.Returned;
        });
        await FinishAsync(host, invariants, window, sentBefore, Task.CompletedTask, m98);
    }
}
