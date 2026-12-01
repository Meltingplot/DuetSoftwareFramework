using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer.Codes.Handlers;
using DuetControlServer.Files;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Code = DuetControlServer.Commands.Code;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Tests of the job invariants (<see cref="JobInvariants"/>, U3 of design/job-path-regression-plan.md): every invariant fails on a violation that the test
/// constructs. The scenario tests that use the invariants show that they hold for correct runs (FakeFirmwarePrintingTests, Codes/FilamentErrorPauseResume,
/// MacroResumeBeforeM99, PauseWhileWaitingForResume, FeedHoldResume)
/// </summary>
[TestFixture]
public class JobInvariantsTests
{
    /// <summary>
    /// Deadline of the checks that are meant to fail, short to keep the tests fast
    /// </summary>
    private static readonly TimeSpan ShortDeadline = TimeSpan.FromSeconds(1);

    private FakeFirmwareHost? _host;
    private JobInvariants? _invariants;
    private ManualResetEventSlim? _release;

    /// <summary>
    /// G-codes that DSF resolves itself instead of sending them to RRF, see <see cref="TestGCodeHandler"/>
    /// </summary>
    private Func<Code, bool>? _resolveInDsf;

    /// <summary>
    /// G-codes whose Executed stage fails with a <see cref="TaskCanceledException"/>, see <see cref="TestGCodeHandler"/>
    /// </summary>
    private Func<Code, bool>? _cancelExecuted;

    private FakeFirmwareHost Host => _host!;

    private FakeFirmware Firmware => Host.Firmware;

    private JobInvariants Invariants => _invariants!;

    private JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

    [TearDown]
    public async Task TearDown()
    {
        _release?.Set();
        if (_host is not null)
        {
            await _host.DisposeAsync();
            _host = null;
        }
        _invariants = null;
        _release?.Dispose();
        _release = null;
        _resolveInDsf = _cancelExecuted = null;
    }

    /// <summary>
    /// G-code handler of DSF with two seams for the tests: it resolves codes in DSF, so that they never reach RRF, and it fails the Executed stage of codes
    /// with a cancellation, which the Executed stage logs as "Failed to process code in stage Executed" (PipelineStackItem.cs:85-88)
    /// </summary>
    private sealed class TestGCodeHandler(ICodeHandler handler, JobInvariantsTests test) : ICodeHandler
    {
        public ValueTask<Message?> ProcessAsync(Code code, CancellationToken cancellationToken) =>
            (test._resolveInDsf?.Invoke(code) == true) ? ValueTask.FromResult<Message?>(new Message()) : handler.ProcessAsync(code, cancellationToken);

        public ValueTask CodeExecutedAsync(Code code, CancellationToken cancellationToken) =>
            (test._cancelExecuted?.Invoke(code) == true) ? throw new TaskCanceledException("Cancelled by the test") : handler.CodeExecutedAsync(code, cancellationToken);
    }

    /// <summary>
    /// Start DSF with one buffered print code, the test G-code handler and the invariants attached
    /// </summary>
    /// <param name="emulatePrinting">Whether the fake firmware emulates printing (<see cref="FakeFirmware.EmulatePrinting"/>), with all axes homed</param>
    private async Task StartAsync(bool emulatePrinting)
    {
        _host = await FakeFirmwareHost.StartAsync(configureFirmware: firmware => firmware.EmulatePrinting = emulatePrinting, configureSettings: settings => settings.BufferedPrintCodes = 1,
            configureServices: services => services.AddKeyedSingleton<ICodeHandler>(Keys.GCodes, (provider, _) => new TestGCodeHandler(ActivatorUtilities.CreateInstance<GCodeHandler>(provider), this)));
        _invariants = JobInvariants.Attach(Host);
        if (emulatePrinting)
        {
            await Host.ExecuteAsync("G1 H1 X0 Y0 Z0");
        }
    }

    /// <summary>
    /// Let a code return NotFinished until the test sets <see cref="_release"/>
    /// </summary>
    private void HoldCode(string command)
    {
        _release ??= new ManualResetEventSlim();
        ManualResetEventSlim release = _release;
        Firmware.OnCode(command, _ => release.IsSet ? FakeReply.Ok() : FakeReply.NotFinished);
    }

    private async Task StartJobAsync(string content)
    {
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", "job.g"), content);
        await Host.ExecuteAsync("M32 \"job.g\"");
    }

    private bool WaitForExecuted(CodeChannel channel, string code) => Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(channel).Any(item => item.Text == code), FakeFirmwareHost.DefaultTimeout);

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

    private static string[] Invariant(IReadOnlyList<JobInvariantViolation> violations, string invariant) => [.. violations.Where(item => item.Invariant == invariant).Select(item => item.Message)];

    /// <summary>
    /// I1: RRF prints and DSF does not pause the job, but DSF stops sending codes. The test takes the job lock, which the print task needs before it reads
    /// the next code (JobProcessor.cs:491-499)
    /// </summary>
    [Test]
    public async Task I1FailsWhenTheJobStopsSendingCodes()
    {
        await StartAsync(emulatePrinting: true);
        HoldCode("G4");
        await StartJobAsync("G1 X1\nG4 P10\nG1 X2\n");
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);

        IReadOnlyList<JobInvariantViolation> violations;
        using (Jobs.Lock())
        {
            _release!.Set();
            Assert.That(Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.File) is null, FakeFirmwareHost.DefaultTimeout), Is.True, "RRF did not finish the dwell");
            Invariants.Deadline = ShortDeadline;
            violations = await Invariants.CheckStepAsync();
        }

        Assert.That(Invariant(violations, "I1"), Has.Length.EqualTo(1).And.Some.StartsWith("RRF reports processing, but DSF sends no job code and RRF executes none"), string.Join("\n", violations));
        Assert.That(violations.Select(item => item.Invariant), Is.EqualTo(new[] { "I1" }), string.Join("\n", violations));

        // Once the lock is free the job goes on and everything holds
        Invariants.Deadline = JobInvariants.DefaultDeadline;
        await Invariants.AssertEndAsync("job.g");
    }

    /// <summary>
    /// I1 and I2: DSF pauses the job while RRF prints on, the state that ST1 left behind. The test pauses the job in DSF as LinkService.HandlePrintPaused
    /// does (LinkService.cs:1037-1044) without a pause in RRF
    /// </summary>
    [Test]
    public async Task I1AndI2FailWhenDsfKeepsTheJobPausedWhileRrfPrints()
    {
        await StartAsync(emulatePrinting: true);
        HoldCode("G4");
        const string content = "G1 X1\nG4 P10\nG1 X2\n";
        await StartJobAsync(content);
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);

        using (Jobs.Lock())
        {
            Jobs.Pause(content.IndexOf("G1 X2", StringComparison.Ordinal), null, PrintPausedReason.User);
        }
        _release!.Set();
        Assert.That(await WaitForAsync(() => Jobs.IsPaused && !Jobs.IsProcessing), Is.True, "DSF did not pause the job");
        Assert.That(Firmware.ObjectModel.Get("state.status")?.GetValue<string>(), Is.EqualTo("processing"));

        Invariants.Deadline = ShortDeadline;
        IReadOnlyList<JobInvariantViolation> violations = await Invariants.CheckStepAsync();
        Assert.That(Invariant(violations, "I1"), Has.Length.EqualTo(1).And.Some.StartsWith("RRF reports processing while DSF keeps the job paused"), string.Join("\n", violations));
        Assert.That(Invariant(violations, "I2"), Has.Length.EqualTo(1).And.Some.StartsWith("DSF keeps the job paused while RRF is not paused (pause state NotPaused"), string.Join("\n", violations));
        Assert.That(Invariant(violations, "I4"), Is.Empty);
    }

    /// <summary>
    /// I2 the other way round: RRF reports a paused print, DSF has nothing paused
    /// </summary>
    [Test]
    public async Task I2FailsWhenRrfIsPausedAndDsfIsNot()
    {
        await StartAsync(emulatePrinting: false);
        Firmware.ObjectModel.AutoStatus = false;
        Firmware.ObjectModel.Set("state.status", "paused");

        Invariants.Deadline = ShortDeadline;
        IReadOnlyList<JobInvariantViolation> violations = await Invariants.CheckStepAsync();
        Assert.That(violations.Select(item => item.ToString()), Is.EqualTo(new[] { violations.Single().ToString() }));
        Assert.That(Invariant(violations, "I2").Single(), Does.StartWith("DSF does not keep the job paused while RRF is paused (status paused)"));
    }

    /// <summary>
    /// I2 cannot tell from the status held or resuming whether RRF is paused, a feed hold reports both (RepRap.cpp:1975-1978 at RRF 00da63feb), so the
    /// check refuses them instead of passing them
    /// </summary>
    [TestCase("held")]
    [TestCase("resuming")]
    public async Task I2RefusesFeedHoldStatusesWithoutPrintEmulation(string status)
    {
        await StartAsync(emulatePrinting: false);
        Firmware.ObjectModel.AutoStatus = false;
        Firmware.ObjectModel.Set("state.status", status);
        Assert.That(async () => await Invariants.CheckStepAsync(), Throws.InvalidOperationException.With.Message.Contains($"status {status}"));
    }

    /// <summary>
    /// A step check needs a settled DSF, so it refuses to run while the test holds the update cycle
    /// </summary>
    [Test]
    public async Task StepCheckRefusesHeldObjectModelReplies()
    {
        await StartAsync(emulatePrinting: false);
        Firmware.HoldObjectModelReplies("global");
        Assert.That(async () => await Invariants.CheckStepAsync(), Throws.InvalidOperationException);
        Firmware.ReleaseObjectModelReplies();
        Assert.That(await Invariants.CheckStepAsync(), Is.Empty);
    }

    /// <summary>
    /// I3: DSF finishes the job, but one of its codes never reached RRF. The test lets DSF resolve that code itself
    /// </summary>
    [Test]
    public async Task I3FailsWhenAJobCodeDoesNotReachRrf()
    {
        await StartAsync(emulatePrinting: true);
        _resolveInDsf = code => code.Channel == CodeChannel.File && code.ToString() == "G1 X2";
        await StartJobAsync("G1 X1\nG1 X2\nG1 X3\n");
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "The job did not finish");

        IReadOnlyList<JobInvariantViolation> violations = await Invariants.CheckEndAsync("job.g");
        Assert.That(violations.Select(item => item.ToString()), Is.EqualTo(new[] { "I3: DSF finished the job, but RRF did not execute these codes after the start of the job: line 2 \"G1 X2\" (byte 6)" }));
    }

    /// <summary>
    /// I3 counts the codes from the last rewind on only when RRF executed them after it: RRF executes the dwell, drops it at the pause and reports its
    /// position (GCodes.cpp:1243-1410 at RRF 00da63feb), and DSF sends it again after the resume. The test lets DSF resolve the second one itself, so RRF
    /// executed it only before the rewind
    /// </summary>
    [Test]
    public async Task I3CountsOnlyCodesExecutedAfterTheLastRewind()
    {
        await StartAsync(emulatePrinting: true);
        HoldCode("G4");
        int dwells = 0;
        _resolveInDsf = code => code.Channel == CodeChannel.File && code.ToString() == "G4 P10" && Interlocked.Increment(ref dwells) == 2;
        const string content = "G1 X1\nG4 P10\nG1 X2\n";
        await StartJobAsync(content);
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);

        await Host.ExecuteAsync("M25");
        Assert.That(await WaitForAsync(() => Jobs.IsPaused), Is.True, "DSF did not pause the job");
        await Invariants.AssertStepAsync("paused by M25");
        _release!.Set();
        await Host.ExecuteAsync("M24");
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "The job did not finish");

        IReadOnlyList<JobInvariantViolation> violations = await Invariants.CheckEndAsync("job.g");
        int position = content.IndexOf("G4 P10", StringComparison.Ordinal);
        Assert.That(violations.Select(item => item.ToString()), Is.EqualTo(new[] { $"I3: DSF finished the job, but RRF did not execute these codes after the rewind to byte {position}: line 2 \"G4 P10\" (byte {position})" }));
    }

    /// <summary>
    /// I3 of a print that chained to another file with M32 counts the codes of the chained file from the hand-over on (JobProcessor.cs:1018), because
    /// both files have codes at the same positions: here the job file's "G1 X2" was executed at byte 6, where the chained file has the code that DSF
    /// resolves itself
    /// </summary>
    [Test]
    public async Task I3OfAChainedPrintCountsTheChainedFileFromTheHandOverOn()
    {
        await StartAsync(emulatePrinting: true);
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", "second.g"), "G1 Y5\nG1 Y6\n");
        _resolveInDsf = code => code.Channel == CodeChannel.File && code.ToString() == "G1 Y6";
        await StartJobAsync("G1 X1\nG1 X2\nM32 \"second.g\"\n");
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "The print did not finish");

        IReadOnlyList<JobInvariantViolation> violations = await Invariants.CheckEndAsync("second.g");
        Assert.That(violations.Select(item => item.ToString()), Is.EqualTo(new[] { "I3: DSF finished the job, but RRF did not execute these codes after the hand-over to second.g: line 2 \"G1 Y6\" (byte 6)" }));
    }

    /// <summary>
    /// The end check of a chained print checks the job file up to its M32 like a stop code and the chained file from the hand-over on. The test lets DSF
    /// resolve a code of the job file before the M32 itself, and the code after the M32 must not reach RRF (JobProcessor.cs:331-341)
    /// </summary>
    [Test]
    public async Task EndCheckOfAChainedPrintChecksTheJobFileUpToTheM32()
    {
        await StartAsync(emulatePrinting: true);
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", "second.g"), "G1 Y5\nG1 Y6\n");
        const string content = "G1 X1\nG1 X2\nM32 \"second.g\"\nG1 X3\n";
        long chainPosition = content.IndexOf("M32", StringComparison.Ordinal);
        await StartJobAsync(content);
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "The print did not finish");
        Assert.That(await Invariants.CheckEndChainedAsync("job.g", chainPosition, "second.g"), Is.Empty);
        Assert.That((await Invariants.CheckEndChainedAsync("job.g", chainPosition, "other.g")).Select(item => item.ToString()),
            Is.EqualTo(new[] { "I3: DSF finished the print without going on with other.g, it logged \"Finished job file, the print goes on with second.g\"" }));

        // A second print whose job file loses a code before the M32
        _resolveInDsf = code => code.Channel == CodeChannel.File && code.ToString() == "G1 X2";
        await StartJobAsync(content);
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "The second print did not finish");
        IReadOnlyList<JobInvariantViolation> violations = await Invariants.CheckEndChainedAsync("job.g", chainPosition, "second.g");
        Assert.That(violations.Select(item => item.ToString()), Is.EqualTo(new[] { "I3: RRF did not execute these codes of job.g up to the M32: line 2 \"G1 X2\" (byte 6)" }));
    }

    /// <summary>
    /// I3 needs the job file of a job that finished normally, so the end check without a file name does not pass such a job silently
    /// </summary>
    [Test]
    public async Task EndCheckWantsTheFileOfAJobThatFinished()
    {
        await StartAsync(emulatePrinting: true);
        await StartJobAsync("G1 X1\n");
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "The job did not finish");

        IReadOnlyList<JobInvariantViolation> violations = await Invariants.CheckEndAsync(null);
        Assert.That(violations.Select(item => item.ToString()), Is.EqualTo(new[] { "I3: A job finished normally, but the test did not name its file for I3 (AssertEndAsync(jobFile))" }));
        Assert.That(await Invariants.CheckEndAsync("job.g"), Is.Empty);
    }

    /// <summary>
    /// I3 compares G/M/T-codes only: a meta keyword of the job file does not count, DSF runs it itself (KeywordHandler.cs), and the codes after it still
    /// count. The test lets DSF resolve the code after the echo itself
    /// </summary>
    [Test]
    public async Task I3SkipsMetaKeywords()
    {
        await StartAsync(emulatePrinting: true);
        _resolveInDsf = code => code.Channel == CodeChannel.File && code.ToString() == "G1 X2";
        await StartJobAsync("G1 X1\necho \"hello\"\nG1 X2\n");
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "The job did not finish");

        IReadOnlyList<JobInvariantViolation> violations = await Invariants.CheckEndAsync("job.g");
        Assert.That(violations.Select(item => item.ToString()), Is.EqualTo(new[] { "I3: DSF finished the job, but RRF did not execute these codes after the start of the job: line 3 \"G1 X2\" (byte 19)" }));
    }

    /// <summary>
    /// Whether DSF sends a code inside an if block depends on the condition (CodeFile.cs:504), so I3 refuses such a code from the last rewind on
    /// </summary>
    [Test]
    public async Task I3RefusesCodesInMetaBlocksAfterTheLastRewind()
    {
        await StartAsync(emulatePrinting: true);
        await StartJobAsync("G1 X1\nif true\n  G1 X2\nG1 X3\n");
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "The job did not finish");
        Assert.That(WaitForExecuted(CodeChannel.File, "G1 X2"), Is.True);
        Assert.That(async () => await Invariants.CheckEndAsync("job.g"), Throws.InstanceOf<NotSupportedException>().With.Message.Contains("line 3 \"G1 X2\""));
    }

    /// <summary>
    /// An if block before the last rewind does not matter to I3: the job skips the move of the false block, pauses at the dwell and goes on from there
    /// </summary>
    [Test]
    public async Task I3AcceptsMetaBlocksBeforeTheLastRewind()
    {
        await StartAsync(emulatePrinting: true);
        HoldCode("G4");
        await StartJobAsync("if false\n  G1 X5\nG1 X1\nG4 P10\nG1 X2\n");
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);

        await Host.ExecuteAsync("M25");
        Assert.That(await WaitForAsync(() => Jobs.IsPaused), Is.True, "DSF did not pause the job");
        await Invariants.AssertStepAsync("paused by M25");
        _release!.Set();
        await Host.ExecuteAsync("M24");
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "The job did not finish");

        Assert.That(Firmware.GetExecutedCodes(CodeChannel.File).Select(code => code.Text), Does.Not.Contain("G1 X5"));
        Assert.That(await Invariants.CheckEndAsync("job.g"), Is.Empty);
    }

    /// <summary>
    /// I4: the Executed stage of a code fails with a cancellation, which DSF logs as on the lab printer after ST1 (PipelineStackItem.cs:85-88)
    /// </summary>
    [Test]
    public async Task I4FailsOnACancellationInTheLog()
    {
        await StartAsync(emulatePrinting: false);
        _cancelExecuted = code => code.ToString() == "G4 P5";
        await Host.ExecuteAsync("G4 P5");

        IReadOnlyList<JobInvariantViolation> violations = await Invariants.CheckStepAsync();
        Assert.That(violations.Select(item => item.Invariant), Is.EqualTo(new[] { "I4" }), string.Join("\n", violations));
        Assert.That(violations[0].Message, Does.StartWith("Error DuetControlServer.Codes.ChannelProcessor: Failed to process code in stage Executed (TaskCanceledException in "));
        Assert.That(violations[0].Message, Does.Contain("DuetControlServer.Codes.Pipelines.Executed.ProcessCodeAsync"));
        Assert.That(Invariant(await Invariants.CheckEndAsync(null), "I4"), Has.Length.EqualTo(1));
    }

    /// <summary>
    /// I4 lets a cancellation pass that the test declares, and fails a declared one that was not logged
    /// </summary>
    [Test]
    public async Task I4TakesDeclaredCancellations()
    {
        await StartAsync(emulatePrinting: false);
        Invariants.ExpectCancelled("Failed to process code in stage Executed (TaskCanceledException", "the test cancels the Executed stage of G4 P5");
        Invariants.ExpectCancelled("never logged", "a cancellation that does not happen");
        _cancelExecuted = code => code.ToString() == "G4 P5";
        await Host.ExecuteAsync("G4 P5");

        Assert.That(await Invariants.CheckStepAsync(), Is.Empty);
        IReadOnlyList<JobInvariantViolation> violations = await Invariants.CheckEndAsync(null);
        Assert.That(violations.Select(item => item.ToString()), Is.EqualTo(new[] { "I4: The declared cancellation \"never logged\" (a cancellation that does not happen) was not logged" }));
    }

    /// <summary>
    /// I5: a macro is still open and its code is still running in RRF at the end
    /// </summary>
    [Test]
    public async Task I5FailsWhileAMacroIsOpen()
    {
        await StartAsync(emulatePrinting: false);
        HoldCode("G4");
        Host.WriteMacro("hold.g", "G4 P7\n");
        Task<string> macro = Host.StartCode("M98 P\"hold.g\"");
        Assert.That(WaitForExecuted(CodeChannel.HTTP, "G4 P7"), Is.True);

        Invariants.Deadline = ShortDeadline;
        IReadOnlyList<JobInvariantViolation> violations = await Invariants.CheckEndAsync(null);
        string[] i5 = Invariant(violations, "I5");
        Assert.That(violations.Select(item => item.Invariant).Distinct(), Is.EqualTo(new[] { "I5" }), string.Join("\n", violations));
        Assert.That(i5, Has.Some.StartsWith("DSF HTTP: 1 stack level(s) open: macro hold.g started by M98 P\"hold.g\""), string.Join("\n", violations));
        Assert.That(i5, Has.Some.Match("^RRF HTTP: .*executing G4 P7.*stack depth 1"), string.Join("\n", violations));

        // Once the code has finished, the macro closes and everything is free
        _release!.Set();
        Assert.That(await macro.WaitAsync(FakeFirmwareHost.DefaultTimeout), Is.EqualTo("\n"));
        Invariants.Deadline = JobInvariants.DefaultDeadline;
        Assert.That(await Invariants.CheckEndAsync(null), Is.Empty);
    }

    /// <summary>
    /// The invariants need the log entries of JobProcessor at level Information, so attaching to a host that logs less is refused
    /// </summary>
    [Test]
    public async Task AttachRefusesALogWithoutInformation()
    {
        _host = await FakeFirmwareHost.StartAsync(minimumLogLevel: LogLevel.Warning);
        Assert.That(() => JobInvariants.Attach(Host), Throws.InvalidOperationException);
    }
}
