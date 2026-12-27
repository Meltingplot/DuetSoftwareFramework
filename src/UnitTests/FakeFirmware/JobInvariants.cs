using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetControlServer.Codes;
using DuetControlServer.Files;
using DuetControlServer.Link.Channel;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using DuetControlServer.Link.Protocol.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using LinkChannelProcessor = DuetControlServer.Link.Channel.Processor;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Violated job invariant
/// </summary>
/// <param name="Invariant">Invariant, I1 to I5</param>
/// <param name="Message">What was seen</param>
public sealed record JobInvariantViolation(string Invariant, string Message)
{
    /// <inheritdoc />
    public override string ToString() => $"{Invariant}: {Message}";
}

/// <summary>
/// Oracle U3 of design/job-path-regression-plan.md: checks the job invariants I1 to I5 after a step of a scenario that runs against the fake firmware.
/// Attach it right after <see cref="FakeFirmwareHost.StartAsync"/>, call <see cref="AssertStepAsync"/> after each step whose effects the test does not
/// hold, and end the test with one of the end checks
/// </summary>
/// <remarks>
/// <para>
/// I1 (<see cref="AssertStepAsync"/>): while RRF reports state.status "processing", DSF does not keep the job paused, and within <see cref="Deadline"/> a
/// job code reaches RRF, RRF executes one on File or File2, or RRF stops reporting processing. Without <see cref="FakeFirmware.EmulatePrinting"/> the
/// status is what the test sets, so a job that DSF has finished meets I1 there. ST1 broke it: RRF printed on with nothing to print while DSF kept the job
/// paused (ST1 in design/open-findings.md, "Found on the lab printer: job lost after two filament monitor recoveries").
/// </para>
/// <para>
/// I2 (<see cref="AssertStepAsync"/>): within <see cref="Deadline"/>, DSF keeps the job paused (JobProcessor.IsPaused) if and only if RRF is paused.
/// RRF counts as paused in the pause states paused and resuming, and as not paused in notPaused and pausing, because of the order of the SBC protocol
/// at RRF 00da63feb: RRF reports PrintPaused only when pause.g has finished (GCodes4.cpp:584-611 set reportPause, :2033-2042 report it), which makes
/// DSF pause (LinkService.cs:1021-1060, JobProcessor.cs:1040-1054); M24 sets resuming and runs resume.g (GCodes2.cpp:1227-1277), sets notPaused when
/// that has finished (GCodes4.cpp:613-616, :748-751) and completes then, and DSF resumes in the Executed stage of the M24 (MCodeHandler.cs:1531-1569,
/// JobProcessor.cs:1059-1081). Cancelling is not paused: M0/M1/M2 has stopped the print in RRF (GCodes2.cpp:849-857) and DSF has cancelled the job, which
/// resumes it (MCodeHandler.cs:149-152, JobProcessor.cs:1203-1225). With <see cref="FakeFirmware.EmulatePrinting"/> the pause state is
/// <see cref="FakeFirmware.PauseState"/>, otherwise state.status: paused is paused, held and resuming are refused because a feed hold reports them
/// whatever the pause state is (held, and resuming on the way back to the held position, RepRap.cpp:1975-1978), and the others are not paused
/// (RepRap.cpp:1963-1989).
/// </para>
/// <para>
/// I3 (<see cref="AssertEndAsync(string)"/>): a job that DSF finished normally ("Finished job file", JobProcessor.cs:912) has had every G/M/T-code of
/// its file from the last rewind on executed by RRF after that rewind. The rewind is the entry "Job on File has been paused at byte N"
/// (JobProcessor.cs:700) after the last "Starting file print" (JobProcessor.cs:811), the start of the file if there is none. A print that chained to
/// another file with M32 runs that file from the hand-over "Finished job file, the print goes on with {File}" (JobProcessor.cs:1084) on, so for it the
/// hand-over takes the place of the start, because both files have codes at the same positions. When RRF reported a
/// position that DSF must take (LinkService.cs:1044-1047), the rewind must be at that position. Codes of the File channel count when they carry a file
/// position and do not come from a macro, compared by file position. Meta keywords of the file do not count, DSF runs them itself
/// (Codes/Handlers/KeywordHandler.cs, Files/CodeFile.cs:504-651). A G/M/T-code inside an if, elif, else or while block from the rewind on is refused,
/// because whether DSF sends it depends on the condition (Files/CodeFile.cs:504, Files/CodeBlock.cs:78); such codes before the rewind do not matter.
/// ST2 broke it: DSF finished the job without sending the rest of the file (ST2 in the same section of design/open-findings.md).
/// </para>
/// <para>
/// I4 (every check): DSF logged no OperationCanceledException or TaskCanceledException at level Information or above, the default log level of DSF
/// (Settings.LogLevel, Settings.cs:89), unless the test declared it with <see cref="ExpectCancelled"/>. A declared cancellation that was not
/// logged fails the end checks. The journal of ST1 had "Failed to process code in stage Executed" with a TaskCanceledException
/// (PipelineStackItem.cs:85-88).
/// </para>
/// <para>
/// I5 (end checks): within <see cref="Deadline"/>, on every channel DSF has no stack level above the base one, no buffered, suspended or pending code,
/// no lock, flush or acknowledgement request, no pending reply and no unsent abort (Link/Channel/Processor.cs), and no code in its pipelines
/// (Codes/ChannelProcessor.cs); RRF has nothing to do on the channel (<see cref="FakeFirmware.GetBusyReasons"/>), no queued event, no pending file
/// operation, no movement lock and no held reply or transfer. The job state depends on the end check.
/// </para>
/// <para>
/// The checks only read state. A step check while the test holds object model replies or transfers is refused, because DSF cannot settle then.
/// </para>
/// </remarks>
public sealed class JobInvariants
{
    /// <summary>
    /// Default time that DSF and RRF get to settle
    /// </summary>
    public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Interval of the checks while waiting for the state to settle
    /// </summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// Message templates of JobProcessor that the checks rely on
    /// </summary>
    private const string StartTemplate = "Starting file print";
    private const string RewindTemplate = "Job on {Channel} has been paused at byte {Offset}, reason {PauseReason}";
    private const string FinishedTemplate = "Finished job file";
    private const string AbortedTemplate = "Aborted job file";
    private const string CancelledTemplate = "Cancelled job file";
    private const string ChainedTemplate = "Finished job file, the print goes on with {File}";

    private readonly FakeFirmwareHost _host;
    private readonly LogRecorder _log = new();
    private readonly List<ExpectedCancellation> _expectedCancellations = [];

    private JobInvariants(FakeFirmwareHost host) => _host = host;

    /// <summary>
    /// Start recording the DSF log of a host. Entries logged before are not seen, so attach right after the start of the host
    /// </summary>
    /// <param name="host">Started host</param>
    /// <returns>Invariant checks for the host</returns>
    /// <exception cref="InvalidOperationException">The host does not log at level Information</exception>
    public static JobInvariants Attach(FakeFirmwareHost host)
    {
        JobInvariants invariants = new(host);
        host.Services.GetRequiredService<ILoggerFactory>().AddProvider(invariants._log);
        if (!host.Services.GetRequiredService<ILogger<JobProcessor>>().IsEnabled(LogLevel.Information))
        {
            throw new InvalidOperationException("JobInvariants needs the DSF log at level Information, which tells the start, the rewinds and the end of a job");
        }
        return invariants;
    }

    /// <summary>
    /// Time that DSF and RRF get to settle in a check
    /// </summary>
    public TimeSpan Deadline { get; set; } = DefaultDeadline;

    /// <summary>
    /// Declare a cancellation that DSF logs on purpose in this scenario (exception of I4). Every declaration must match a logged entry by the end check
    /// </summary>
    /// <param name="match">Text that the entry contains: level, category, message, exception type and the DSF methods it came through, e.g.
    /// "MCodeHandler.CodeExecutedAsync"</param>
    /// <param name="reason">Why the test cancels it</param>
    public void ExpectCancelled(string match, string reason)
    {
        lock (_expectedCancellations)
        {
            _expectedCancellations.Add(new ExpectedCancellation(match, reason));
        }
    }

    #region Assertions
    /// <summary>
    /// Check I1, I2 and I4 after a step and fail the test if one is violated
    /// </summary>
    /// <param name="step">Name of the step for the failure message</param>
    /// <returns>Asynchronous task</returns>
    public async Task AssertStepAsync(string step) => Report($"after step \"{step}\"", await CheckStepAsync());

    /// <summary>
    /// Check at the end of a test whose job has finished normally: I3 for the job file, I4 and I5, with no job selected in DSF and, with
    /// <see cref="FakeFirmware.EmulatePrinting"/>, no print in RRF
    /// </summary>
    /// <param name="jobFile">Job file, relative to the gcodes directory</param>
    /// <returns>Asynchronous task</returns>
    public async Task AssertEndAsync(string jobFile) => Report($"at the end of job {jobFile}", await CheckEndAsync(jobFile));

    /// <summary>
    /// Check at the end of a test without a job or whose job was aborted or cancelled: I4 and I5, with no job selected in DSF and, with
    /// <see cref="FakeFirmware.EmulatePrinting"/>, no print in RRF. A job that finished normally needs <see cref="AssertEndAsync(string)"/>, so that I3
    /// checks it
    /// </summary>
    /// <returns>Asynchronous task</returns>
    public async Task AssertEndAsync() => Report("at the end", await CheckEndAsync(null));

    /// <summary>
    /// Check at the end of a test whose job stays paused: I4 and I5, with the job selected and paused in DSF and, with
    /// <see cref="FakeFirmware.EmulatePrinting"/>, paused in RRF. RRF's File channel may do the print file then
    /// </summary>
    /// <returns>Asynchronous task</returns>
    public async Task AssertEndWithJobPausedAsync() => Report("at the end with the job paused", await CheckEndWithJobPausedAsync());

    /// <summary>
    /// Check at the end of a test whose job a stop code (M0, M1 or M2) of the job file or of a macro the job runs has ended: I4 and I5 with no job
    /// selected in DSF and, with <see cref="FakeFirmware.EmulatePrinting"/>, no print in RRF, DSF finished the job normally ("Finished job file",
    /// JobProcessor.cs:912, because Cancel marks only a paused or held job as cancelled, JobProcessor.cs:1093), and I3 up to the stop: every code of
    /// the file up to the stop has been executed by RRF and none after it has reached RRF
    /// </summary>
    /// <param name="jobFile">Job file, relative to the gcodes directory</param>
    /// <param name="stopPosition">Byte of the job code that stopped the job, the stop code itself or the code that called the macro with it, or null
    /// if a macro stopped the job before its first code, e.g. start.g</param>
    /// <returns>Asynchronous task</returns>
    public async Task AssertEndStoppedByCodeAsync(string jobFile, long? stopPosition) =>
        Report($"at the end of job {jobFile} stopped by a code", await CheckEndStoppedByCodeAsync(jobFile, stopPosition));

    /// <summary>
    /// Fail the test if there are violations
    /// </summary>
    private static void Report(string where, IReadOnlyList<JobInvariantViolation> violations)
    {
        if (violations.Count > 0)
        {
            Assert.Fail($"Job invariants violated {where}:{Environment.NewLine}" + string.Join(Environment.NewLine, violations));
        }
    }
    #endregion

    #region Checks
    /// <summary>
    /// Check I1, I2 and I4 after a step
    /// </summary>
    /// <returns>Violations</returns>
    /// <exception cref="InvalidOperationException">The test holds object model replies or transfers, or I2 cannot be decided</exception>
    public async Task<IReadOnlyList<JobInvariantViolation>> CheckStepAsync()
    {
        if (Firmware.IsHoldingObjectModelReplies || Firmware.HeldObjectModelRequests > 0 || Firmware.IsTransferHeld)
        {
            throw new InvalidOperationException("A step check needs a settled DSF, but the test holds object model replies or transfers");
        }

        int jobCodesAtStart = ReceivedJobCodeCount();
        string? i1 = CheckI1(jobCodesAtStart), i2 = CheckI2();
        DateTime deadline = DateTime.UtcNow + Deadline;
        while ((i1 is not null || i2 is not null) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(PollInterval);
            if (i1 is not null)
            {
                i1 = CheckI1(jobCodesAtStart);
            }
            if (i2 is not null)
            {
                i2 = CheckI2();
            }
        }

        List<JobInvariantViolation> violations = [];
        if (i1 is not null)
        {
            violations.Add(new JobInvariantViolation("I1", $"{i1} for {Deadline.TotalSeconds:0.#} s. {DescribeState()}"));
        }
        if (i2 is not null)
        {
            violations.Add(new JobInvariantViolation("I2", $"{i2} for {Deadline.TotalSeconds:0.#} s. {DescribeState()}"));
        }
        violations.AddRange(CheckI4(false));
        return violations;
    }

    /// <summary>
    /// Check I3 (if a job file is given), I4 and I5 at the end of a test
    /// </summary>
    /// <param name="jobFile">Job file, relative to the gcodes directory, that must have finished normally, or null if no job may have finished normally</param>
    /// <returns>Violations</returns>
    public async Task<IReadOnlyList<JobInvariantViolation>> CheckEndAsync(string? jobFile)
    {
        List<JobInvariantViolation> violations = [];
        bool jobEnded = await WaitForAsync(() => !Jobs.IsFileSelected && (!Firmware.EmulatePrinting || !Firmware.IsPrinting));
        if (!jobEnded)
        {
            violations.Add(new JobInvariantViolation("I5", $"The job has not ended. {DescribeState()}"));
        }

        LogRecord? start = _log.Records.LastOrDefault(record => record.Is<JobProcessor>(StartTemplate));
        LogRecord? end = (start is null) ? null : _log.Records.LastOrDefault(record => record.Timestamp > start.Timestamp && record.Is<JobProcessor>(FinishedTemplate, AbortedTemplate, CancelledTemplate));
        if (jobFile is not null)
        {
            if (start is null)
            {
                violations.Add(new JobInvariantViolation("I3", "DSF logged no job start (\"Starting file print\") since JobInvariants.Attach"));
            }
            else if (end is null || end.Template != FinishedTemplate)
            {
                violations.Add(new JobInvariantViolation("I3", $"The job did not finish normally, DSF logged {((end is null) ? "no end" : $"\"{end.Message}\"")}"));
            }
            else
            {
                LogRecord? handOver = _log.Records.LastOrDefault(record => record.Timestamp > start.Timestamp && record.Is<JobProcessor>(ChainedTemplate));
                violations.AddRange((handOver is null) ? await CheckI3Async(jobFile, start, "the start of the job") : await CheckI3Async(jobFile, handOver, $"the hand-over to {jobFile}"));
            }
        }
        else if (_log.Records.FirstOrDefault(record => record.Is<JobProcessor>(FinishedTemplate)) is not null)
        {
            violations.Add(new JobInvariantViolation("I3", "A job finished normally, but the test did not name its file for I3 (AssertEndAsync(jobFile))"));
        }

        violations.AddRange(CheckI4(true));
        violations.AddRange(await CheckI5Async(false));
        return violations;
    }

    /// <summary>
    /// Check I3 up to the stop, I4 and I5 at the end of a test whose job a stop code has ended, see <see cref="AssertEndStoppedByCodeAsync"/>
    /// </summary>
    /// <param name="jobFile">Job file, relative to the gcodes directory</param>
    /// <param name="stopPosition">Byte of the job code that stopped the job, or null if a macro stopped it before its first code</param>
    /// <returns>Violations</returns>
    public async Task<IReadOnlyList<JobInvariantViolation>> CheckEndStoppedByCodeAsync(string jobFile, long? stopPosition)
    {
        List<JobInvariantViolation> violations = [];
        if (!await WaitForAsync(() => !Jobs.IsFileSelected && (!Firmware.EmulatePrinting || !Firmware.IsPrinting)))
        {
            violations.Add(new JobInvariantViolation("I5", $"The job has not ended. {DescribeState()}"));
        }

        LogRecord? start = _log.Records.LastOrDefault(record => record.Is<JobProcessor>(StartTemplate));
        LogRecord? end = (start is null) ? null : _log.Records.LastOrDefault(record => record.Timestamp > start.Timestamp && record.Is<JobProcessor>(FinishedTemplate, AbortedTemplate, CancelledTemplate));
        if (start is null)
        {
            violations.Add(new JobInvariantViolation("I3", "DSF logged no job start (\"Starting file print\") since JobInvariants.Attach"));
        }
        else if (end is null || end.Template != FinishedTemplate)
        {
            violations.Add(new JobInvariantViolation("I3", $"The stop code did not end the job normally, DSF logged {((end is null) ? "no end" : $"\"{end.Message}\"")}"));
        }
        else
        {
            violations.AddRange(await CheckI3UpToAsync(jobFile, stopPosition, start.Timestamp, long.MaxValue, "the stop"));
        }

        violations.AddRange(CheckI4(true));
        violations.AddRange(await CheckI5Async(false));
        return violations;
    }

    /// <summary>
    /// Check I3, I4 and I5 at the end of a test whose job chained to another file with M32 and whose print then finished normally: I3 for the job file
    /// up to the M32 as for a stop code (<see cref="CheckEndStoppedByCodeAsync"/>) until DSF went on with the chained file ("Finished job file, the print
    /// goes on with {File}", JobProcessor.cs:1084), and I3 for the chained file from there on (<see cref="CheckEndAsync"/>). DSF cancels the rest of the
    /// job file when it selects the chained file (JobProcessor.cs:344-354), as RRF replaces the print file in standalone mode (GCodes.cpp:4075-4076)
    /// </summary>
    /// <param name="jobFile">Job file, relative to the gcodes directory</param>
    /// <param name="chainPosition">Byte of the M32 in the job file</param>
    /// <param name="chainedFile">Chained file, relative to the gcodes directory</param>
    /// <returns>Violations</returns>
    public async Task<IReadOnlyList<JobInvariantViolation>> CheckEndChainedAsync(string jobFile, long chainPosition, string chainedFile)
    {
        List<JobInvariantViolation> violations = [];
        if (!await WaitForAsync(() => !Jobs.IsFileSelected && (!Firmware.EmulatePrinting || !Firmware.IsPrinting)))
        {
            violations.Add(new JobInvariantViolation("I5", $"The job has not ended. {DescribeState()}"));
        }

        LogRecord? start = _log.Records.LastOrDefault(record => record.Is<JobProcessor>(StartTemplate));
        LogRecord? end = (start is null) ? null : _log.Records.LastOrDefault(record => record.Timestamp > start.Timestamp && record.Is<JobProcessor>(FinishedTemplate, AbortedTemplate, CancelledTemplate));
        LogRecord? handOver = (start is null) ? null : _log.Records.LastOrDefault(record => record.Timestamp > start.Timestamp && record.Is<JobProcessor>(ChainedTemplate));
        if (start is null)
        {
            violations.Add(new JobInvariantViolation("I3", "DSF logged no job start (\"Starting file print\") since JobInvariants.Attach"));
        }
        else if (end is null || end.Template != FinishedTemplate)
        {
            violations.Add(new JobInvariantViolation("I3", $"The chained print did not finish normally, DSF logged {((end is null) ? "no end" : $"\"{end.Message}\"")}"));
        }
        else if (handOver is null || handOver.Value("File") is not string file || (file != chainedFile && !file.EndsWith("/" + chainedFile, StringComparison.Ordinal)))
        {
            violations.Add(new JobInvariantViolation("I3", $"DSF finished the print without going on with {chainedFile}" + ((handOver is null) ? string.Empty : $", it logged \"{handOver.Message}\"")));
        }
        else
        {
            violations.AddRange(await CheckI3UpToAsync(jobFile, chainPosition, start.Timestamp, handOver.Timestamp, "the M32"));
            violations.AddRange(await CheckI3Async(chainedFile, handOver, $"the hand-over to {chainedFile}"));
        }

        violations.AddRange(CheckI4(true));
        violations.AddRange(await CheckI5Async(false));
        return violations;
    }

    /// <summary>
    /// Check I4 and I5 at the end of a test whose job stays paused
    /// </summary>
    /// <returns>Violations</returns>
    public async Task<IReadOnlyList<JobInvariantViolation>> CheckEndWithJobPausedAsync()
    {
        List<JobInvariantViolation> violations = [];
        if (!await WaitForAsync(() => Jobs.IsFileSelected && Jobs.IsPaused && !Jobs.IsProcessing && (!Firmware.EmulatePrinting || Firmware.PauseState == FakePauseState.Paused)))
        {
            violations.Add(new JobInvariantViolation("I5", $"The job is not paused and waiting in DSF{(Firmware.EmulatePrinting ? " and RRF" : string.Empty)}. {DescribeState()}"));
        }
        violations.AddRange(CheckI4(true));
        violations.AddRange(await CheckI5Async(true));
        return violations;
    }

    /// <summary>
    /// I1: while RRF reports processing, DSF does not keep the job paused and the job goes on
    /// </summary>
    /// <param name="jobCodesAtStart">Number of job channel codes that RRF had received at the start of the check</param>
    /// <returns>Description of the violation or null if I1 holds now</returns>
    private string? CheckI1(int jobCodesAtStart)
    {
        if (RrfStatus != "processing")
        {
            return null;
        }
        if (Jobs.IsPaused)
        {
            return "RRF reports processing while DSF keeps the job paused";
        }
        if (ReceivedJobCodeCount() > jobCodesAtStart ||
            Firmware.GetCurrentCode(CodeChannel.File) is not null || Firmware.GetCurrentCode(CodeChannel.File2) is not null ||
            (!Firmware.EmulatePrinting && !Jobs.IsFileSelected))
        {
            return null;
        }
        return Jobs.IsFileSelected
            ? "RRF reports processing, but DSF sends no job code and RRF executes none"
            : "RRF reports processing, but DSF has no job";
    }

    /// <summary>
    /// I2: DSF keeps the job paused if and only if RRF is paused
    /// </summary>
    /// <returns>Description of the violation or null if I2 holds now</returns>
    private string? CheckI2()
    {
        bool rrfPaused = IsRrfPaused(out string rrfState);
        bool dsfPaused = Jobs.IsPaused;
        if (dsfPaused == rrfPaused)
        {
            return null;
        }
        return dsfPaused ? $"DSF keeps the job paused while RRF is not paused ({rrfState})" : $"DSF does not keep the job paused while RRF is paused ({rrfState})";
    }

    /// <summary>
    /// Whether RRF is paused in the sense of I2
    /// </summary>
    /// <param name="state">Description of RRF's state</param>
    /// <returns>Whether RRF is paused</returns>
    /// <exception cref="InvalidOperationException">RRF reports held or resuming and the fake firmware does not emulate printing</exception>
    private bool IsRrfPaused(out string state)
    {
        if (Firmware.EmulatePrinting)
        {
            FakePauseState pauseState = Firmware.PauseState;
            state = $"pause state {pauseState}, status {RrfStatus}";
            return pauseState switch
            {
                FakePauseState.NotPaused or FakePauseState.Pausing or FakePauseState.Cancelling => false,
                FakePauseState.Paused or FakePauseState.Resuming => true,
                _ => throw new NotSupportedException($"I2 does not cover the pause state {pauseState}")
            };
        }

        string status = RrfStatus;
        state = $"status {status}";
        return status switch
        {
            "paused" => true,
            "held" or "resuming" => throw new InvalidOperationException($"I2 cannot tell from the status {status} whether the print is paused, a feed hold reports it too (RepRap.cpp:1975-1978), emulate printing or check another step"),
            _ => false
        };
    }

    /// <summary>
    /// I3 up to a code that ended the job file: every code of the file up to that code has been executed by RRF and none after it has reached RRF,
    /// between two times
    /// </summary>
    /// <param name="jobFile">Job file, relative to the gcodes directory</param>
    /// <param name="stopPosition">Byte of the code that ended the file, or null if a macro ended it before its first code</param>
    /// <param name="from"><see cref="Stopwatch"/> timestamp of the start of the file</param>
    /// <param name="until"><see cref="Stopwatch"/> timestamp of the end of the file</param>
    /// <param name="stop">Name of the code that ended the file for the messages</param>
    /// <returns>Violations</returns>
    /// <exception cref="NotSupportedException">A G/M/T-code up to the stop is inside a meta block</exception>
    private async Task<IReadOnlyList<JobInvariantViolation>> CheckI3UpToAsync(string jobFile, long? stopPosition, long from, long until, string stop)
    {
        List<JobInvariantViolation> violations = [];
        IReadOnlyList<JobFileCode> fileCodes = await ReadJobFileAsync(Path.Combine(_host.BaseDirectory, "gcodes", jobFile));
        if (fileCodes.FirstOrDefault(code => code.InMetaBlock && (stopPosition is null || code.Position <= stopPosition)) is JobFileCode conditional)
        {
            throw new NotSupportedException($"I3 cannot tell whether DSF had to send line {conditional.LineNumber} \"{conditional.Text}\" (byte {conditional.Position}), it is inside a meta block before {stop}");
        }
        HashSet<long> executed = [.. Firmware.GetExecutedCodes(CodeChannel.File)
            .Where(code => !code.IsFromMacro && code.FilePosition is not null && code.ExecutedTimestamp > from && code.ExecutedTimestamp < until)
            .Select(code => code.FilePosition!.Value)];
        JobFileCode[] missing = [.. fileCodes.Where(code => stopPosition is not null && code.Position <= stopPosition && !executed.Contains(code.Position))];
        if (missing.Length > 0)
        {
            violations.Add(new JobInvariantViolation("I3", $"RRF did not execute these codes of {jobFile} up to {stop}: " +
                string.Join(", ", missing.Select(code => $"line {code.LineNumber} \"{code.Text}\" (byte {code.Position})"))));
        }
        FakeCode[] afterStop = [.. Firmware.GetReceivedCodes(CodeChannel.File)
            .Where(code => !code.IsFromMacro && code.FilePosition is long position && (stopPosition is null || position > stopPosition) &&
                code.ReceivedTimestamp > from && code.ReceivedTimestamp < until)];
        if (afterStop.Length > 0)
        {
            violations.Add(new JobInvariantViolation("I3", $"Codes of {jobFile} after {stop} reached RRF: " + string.Join(", ", afterStop.Select(code => $"\"{code.Text}\" (byte {code.FilePosition})"))));
        }
        return violations;
    }

    /// <summary>
    /// I3: every code of the job file from the last rewind on has been executed by RRF after that rewind
    /// </summary>
    /// <param name="jobFile">Job file, relative to the gcodes directory</param>
    /// <param name="start">Log entry of the start of the job, or of the hand-over to the chained file that it finished</param>
    /// <param name="startName">Name of that start for the messages</param>
    /// <returns>Violations</returns>
    /// <exception cref="NotSupportedException">A G/M/T-code from the rewind on is inside a meta block</exception>
    private async Task<IReadOnlyList<JobInvariantViolation>> CheckI3Async(string jobFile, LogRecord start, string startName)
    {
        List<JobInvariantViolation> violations = [];
        IReadOnlyList<JobFileCode> fileCodes = await ReadJobFileAsync(Path.Combine(_host.BaseDirectory, "gcodes", jobFile));

        // Last rewind of the File channel in this job
        LogRecord? rewind = _log.Records.LastOrDefault(record => record.Timestamp > start.Timestamp && record.Is<JobProcessor>(RewindTemplate) && record.Value("Channel") is CodeChannel.File);
        long rewindPosition = 0, boundary = start.Timestamp;
        if (rewind is not null)
        {
            string offset = rewind.Value("Offset")?.ToString() ?? string.Empty;
            string digits = new([.. offset.TakeWhile(char.IsAsciiDigit)]);
            if (!long.TryParse(digits, out rewindPosition))
            {
                violations.Add(new JobInvariantViolation("I3", $"Cannot read the rewind position from \"{rewind.Message}\""));
                return violations;
            }
            boundary = rewind.Timestamp;
        }

        // A position that RRF reported and DSF must take is where the job goes on
        FakePacket[] pauses = [.. Firmware.GetSentPackets().Where(packet => packet.Request == Request.PrintPaused && packet.Timestamp > start.Timestamp)];
        if (rewind is null)
        {
            if (pauses.Length > 0)
            {
                violations.Add(new JobInvariantViolation("I3", $"RRF reported a pause ({pauses[0]}), but DSF logged no rewind of the job"));
            }
        }
        else if (pauses.LastOrDefault(packet => packet.Timestamp < rewind.Timestamp) is FakePacket pause &&
            pause.FilePosition != Consts.NoFilePosition && pause.PauseReason is not PrintPausedReason.GCode and not PrintPausedReason.FilamentChange &&
            pause.FilePosition != rewindPosition)
        {
            violations.Add(new JobInvariantViolation("I3", $"DSF rewound the job to byte {rewindPosition}, but RRF reported the pause at byte {pause.FilePosition} ({pause})"));
        }

        // Every code from there on must have reached RRF after the rewind. Whether DSF sends a code in a meta block depends on its condition
        if (fileCodes.FirstOrDefault(code => code.Position >= rewindPosition && code.InMetaBlock) is JobFileCode conditional)
        {
            throw new NotSupportedException($"I3 cannot tell whether DSF had to send line {conditional.LineNumber} \"{conditional.Text}\" (byte {conditional.Position}), " +
                $"it is inside a meta block after {((rewind is null) ? startName : $"the rewind to byte {rewindPosition}")}");
        }
        HashSet<long> executedPositions = [.. Firmware.GetExecutedCodes(CodeChannel.File)
            .Where(code => !code.IsFromMacro && code.FilePosition is not null && code.ExecutedTimestamp > boundary)
            .Select(code => code.FilePosition!.Value)];
        JobFileCode[] missing = [.. fileCodes.Where(code => code.Position >= rewindPosition && !executedPositions.Contains(code.Position))];
        if (missing.Length > 0)
        {
            string since = (rewind is null) ? startName : $"the rewind to byte {rewindPosition}";
            violations.Add(new JobInvariantViolation("I3", $"DSF finished the job, but RRF did not execute these codes after {since}: " +
                string.Join(", ", missing.Select(code => $"line {code.LineNumber} \"{code.Text}\" (byte {code.Position})"))));
        }
        return violations;
    }

    /// <summary>
    /// I4: no unexpected cancellation in the log
    /// </summary>
    /// <param name="atEnd">Whether to report declared cancellations that were not logged</param>
    /// <returns>Violations</returns>
    private IEnumerable<JobInvariantViolation> CheckI4(bool atEnd)
    {
        ExpectedCancellation[] expected;
        lock (_expectedCancellations)
        {
            expected = [.. _expectedCancellations];
        }

        HashSet<ExpectedCancellation> used = [];
        List<JobInvariantViolation> violations = [];
        foreach (LogRecord record in _log.Records.Where(record => record.IsCancellation))
        {
            ExpectedCancellation? match = expected.FirstOrDefault(item => record.Description.Contains(item.Match, StringComparison.Ordinal));
            if (match is null)
            {
                violations.Add(new JobInvariantViolation("I4", record.Description));
            }
            else
            {
                used.Add(match);
            }
        }

        if (atEnd)
        {
            foreach (ExpectedCancellation item in expected.Where(item => !used.Contains(item)))
            {
                violations.Add(new JobInvariantViolation("I4", $"The declared cancellation \"{item.Match}\" ({item.Reason}) was not logged"));
            }
        }
        return violations;
    }

    /// <summary>
    /// I5: every channel is free, no macro is open and no request hangs
    /// </summary>
    /// <param name="jobPaused">Whether a paused job is selected, whose print file RRF's File channel may do</param>
    /// <returns>Violations</returns>
    private async Task<IReadOnlyList<JobInvariantViolation>> CheckI5Async(bool jobPaused)
    {
        List<string> busy = await GetBusyAsync(jobPaused);
        DateTime deadline = DateTime.UtcNow + Deadline;
        while (busy.Count > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(PollInterval);
            busy = await GetBusyAsync(jobPaused);
        }
        return [.. busy.Select(item => new JobInvariantViolation("I5", item))];
    }
    #endregion

    #region State
    /// <summary>
    /// Fake firmware
    /// </summary>
    private FakeFirmware Firmware => _host.Firmware;

    /// <summary>
    /// Job processor of DSF
    /// </summary>
    private JobProcessor Jobs => _host.Services.GetRequiredService<JobProcessor>();

    /// <summary>
    /// Status that RRF reports (state.status)
    /// </summary>
    private string RrfStatus => Firmware.ObjectModel.Get("state.status")?.GetValue<string>() ?? string.Empty;

    /// <summary>
    /// Number of codes that RRF has received on the job channels
    /// </summary>
    private int ReceivedJobCodeCount() => Firmware.GetReceivedCodes(CodeChannel.File).Count + Firmware.GetReceivedCodes(CodeChannel.File2).Count;

    /// <summary>
    /// Wait until a condition is met
    /// </summary>
    /// <returns>Whether it was met within the deadline</returns>
    private async Task<bool> WaitForAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + Deadline;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }
            await Task.Delay(PollInterval);
        }
        return true;
    }

    /// <summary>
    /// Describe the job state of DSF and RRF for a failure message
    /// </summary>
    private string DescribeState()
    {
        StringBuilder builder = new();
        builder.Append($"DSF: file selected {Jobs.IsFileSelected}, paused {Jobs.IsPaused}, processing {Jobs.IsProcessing}. ");
        builder.Append($"RRF: status {RrfStatus}");
        if (Firmware.EmulatePrinting)
        {
            builder.Append($", pause state {Firmware.PauseState}, printing {Firmware.IsPrinting}");
        }
        IReadOnlyList<string> fileBusy = Firmware.GetBusyReasons(CodeChannel.File);
        builder.Append($", File {((fileBusy.Count == 0) ? "idle" : string.Join(", ", fileBusy))}");
        builder.Append($", File codes executed: {string.Join(", ", Firmware.GetExecutedCodes(CodeChannel.File).TakeLast(8).Select(code => code.Text))}");
        return builder.ToString();
    }

    /// <summary>
    /// Get what is not free in DSF and RRF
    /// </summary>
    /// <param name="jobPaused">Whether a paused job is selected, whose print file RRF's File channel may do</param>
    /// <returns>Descriptions</returns>
    private async Task<List<string>> GetBusyAsync(bool jobPaused)
    {
        List<string> busy = [];
        Manager linkChannels = _host.Services.GetRequiredService<Manager>();
        CodeProcessor codeProcessor = _host.Services.GetRequiredService<CodeProcessor>();
        foreach (CodeChannel channel in Inputs.ValidChannels)
        {
            // DSF link side (Link/Channel/Processor.cs)
            List<string> dsf = [];
            LinkChannelProcessor processor = linkChannels[channel];
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(1));
            IDisposable? channelLock = null;
            try
            {
                channelLock = await processor.LockAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                dsf.Add("channel lock not available within 1 s");
            }
            if (channelLock is not null)
            {
                using (channelLock)
                {
                    if (processor.Stack.Count > 1)
                    {
                        dsf.Add($"{processor.Stack.Count - 1} stack level(s) open: " + string.Join(", ", processor.Stack.Where(state => state != processor.BaseState).Select(DescribeStackState)));
                    }
                    if (processor.BufferedCodes.Count > 0)
                    {
                        dsf.Add($"codes buffered for RRF: {string.Join(", ", processor.BufferedCodes)}");
                    }
                    foreach (StackState state in processor.Stack)
                    {
                        if (state.SuspendedCodes.Count > 0)
                        {
                            dsf.Add($"suspended codes: {string.Join(", ", state.SuspendedCodes)}");
                        }
                        if (state.LockRequests.Count > 0)
                        {
                            dsf.Add($"{state.LockRequests.Count} lock request(s)");
                        }
                        if (state.FlushRequests.Count > 0)
                        {
                            dsf.Add($"{state.FlushRequests.Count} flush request(s)");
                        }
                        if (state.WaitingForAcknowledgement)
                        {
                            dsf.Add("waiting for acknowledgement");
                        }
                    }
                    if (processor.PendingReplies.Count > 0)
                    {
                        dsf.Add($"{processor.PendingReplies.Count} pending repl(ies)");
                    }
                    if (processor.IsAbortUnsent)
                    {
                        dsf.Add("abort of all files not sent");
                    }
                }
            }

            // DSF code pipelines (Codes/ChannelProcessor.cs, Pipelines/PipelineBase.cs:85-145)
            StringBuilder pipelines = new();
            codeProcessor.Processors.Value[(int)channel].Diagnostics(pipelines);
            if (pipelines.Length > 0)
            {
                dsf.Add("pipelines " + pipelines.ToString().ReplaceLineEndings(" ").Trim());
            }
            if (dsf.Count > 0)
            {
                busy.Add($"DSF {channel}: {string.Join("; ", dsf)}");
            }

            // RRF
            IEnumerable<string> rrf = Firmware.GetBusyReasons(channel);
            if (jobPaused && channel == CodeChannel.File)
            {
                rrf = rrf.Where(reason => reason != "doing a file");
            }
            if (rrf.Any())
            {
                busy.Add($"RRF {channel}: {string.Join(", ", rrf)}");
            }
        }

        if (Firmware.QueuedEventCount > 0)
        {
            busy.Add($"RRF: {Firmware.QueuedEventCount} event(s) queued");
        }
        if (Firmware.FileOperationPending)
        {
            busy.Add("RRF: file operation pending");
        }
        if (Firmware.MovementLockOwner is CodeChannel owner)
        {
            busy.Add($"RRF: movement lock held by {owner}");
        }
        if (Firmware.IsHoldingObjectModelReplies || Firmware.HeldObjectModelRequests > 0)
        {
            busy.Add($"Test: object model replies held ({Firmware.HeldObjectModelRequests} quer(ies))");
        }
        if (Firmware.IsTransferHeld)
        {
            busy.Add("Test: transfers held");
        }
        return busy;
    }

    /// <summary>
    /// Describe a stack level of a DSF channel
    /// </summary>
    private static string DescribeStackState(StackState state)
    {
        string what = (state.File is MacroFile macro) ? $"macro {macro.FilePath.Virtual}" : (state.File is not null) ? $"file {state.File.FilePath.Virtual}" : "no file";
        return (state.StartCode is null) ? what : $"{what} started by {state.StartCode}";
    }

    /// <summary>
    /// G/M/T-code of a job file
    /// </summary>
    /// <param name="Position">File position</param>
    /// <param name="LineNumber">Line number</param>
    /// <param name="Text">Code</param>
    /// <param name="InMetaBlock">Whether the code is inside an if, elif, else or while block</param>
    private sealed record JobFileCode(long Position, long? LineNumber, string Text, bool InMetaBlock);

    /// <summary>
    /// Read the G/M/T-codes of a job file as CodeFile.ReadCodeAsync does (Files/CodeFile.cs:74 for the buffer, :404-412 for the loop). Meta keywords
    /// are skipped. A block of if, elif, else or while ends at the next code that is not a comment and not indented deeper than the keyword
    /// (Files/CodeFile.cs:422-424, Files/CodeBlock.cs:78)
    /// </summary>
    private static async Task<IReadOnlyList<JobFileCode>> ReadJobFileAsync(string path)
    {
        Stack<int> blockIndents = [];
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        CodeParserBuffer buffer = new(new DuetControlServer.Settings().FileBufferSize, true) { EnforceLineNumbers = true };
        Code code = new();
        List<JobFileCode> codes = [];
        while (true)
        {
            code.Reset();
            bool codeRead;
            do
            {
                codeRead = await Code.ParseAsync(stream, code, buffer);
            }
            while (!codeRead && buffer.GetPosition(stream) < stream.Length);
            if (!codeRead)
            {
                return codes;
            }

            if (code.Type != CodeType.Comment)
            {
                while (blockIndents.TryPeek(out int indent) && code.Indent <= indent)
                {
                    blockIndents.Pop();
                }
            }
            switch (code.Type)
            {
                case CodeType.GCode or CodeType.MCode or CodeType.TCode:
                    codes.Add(new JobFileCode(code.FilePosition ?? throw new InvalidOperationException($"No file position for {code}"), code.LineNumber, code.ToString(), blockIndents.Count > 0));
                    break;
                case CodeType.Keyword when code.Keyword is KeywordType.If or KeywordType.ElseIf or KeywordType.Else or KeywordType.While:
                    blockIndents.Push(code.Indent);
                    break;
            }
        }
    }
    #endregion

    #region Log
    /// <summary>
    /// Cancellation that the test declared
    /// </summary>
    private sealed record ExpectedCancellation(string Match, string Reason);

    /// <summary>
    /// Log entry of DSF
    /// </summary>
    private sealed class LogRecord
    {
        private readonly string _category;
        private readonly IReadOnlyList<KeyValuePair<string, object?>>? _values;

        public LogRecord(long timestamp, LogLevel level, string category, string message, Exception? exception, IReadOnlyList<KeyValuePair<string, object?>>? values)
        {
            _category = category;
            _values = values;
            Timestamp = timestamp;
            Message = message;
            Template = Value("{OriginalFormat}") as string;
            IsCancellation = IsCancelled(exception);
            Description = Describe(level, category, message, exception);
        }

        /// <summary>
        /// <see cref="Stopwatch"/> timestamp of the entry
        /// </summary>
        public long Timestamp { get; }

        /// <summary>
        /// Formatted message
        /// </summary>
        public string Message { get; }

        /// <summary>
        /// Message template
        /// </summary>
        public string? Template { get; }

        /// <summary>
        /// Whether the entry carries an OperationCanceledException (TaskCanceledException is one), also inside an AggregateException or as an inner exception
        /// </summary>
        public bool IsCancellation { get; }

        /// <summary>
        /// Level, category, message and exception with the DSF methods it came through
        /// </summary>
        public string Description { get; }

        /// <summary>
        /// Whether the entry is one of the given messages of the category of a type
        /// </summary>
        public bool Is<T>(params string[] templates) => _category == typeof(T).FullName && Template is not null && templates.Contains(Template);

        /// <summary>
        /// Value of a placeholder of the message
        /// </summary>
        public object? Value(string name) => _values?.FirstOrDefault(item => item.Key == name).Value;

        private static bool IsCancelled(Exception? exception) => exception switch
        {
            null => false,
            OperationCanceledException => true,
            AggregateException aggregate => aggregate.InnerExceptions.Any(IsCancelled),
            _ => IsCancelled(exception.InnerException)
        };

        private static string Describe(LogLevel level, string category, string message, Exception? exception)
        {
            if (exception is null)
            {
                return $"{level} {category}: {message}";
            }
            IEnumerable<string> frames = (exception.StackTrace ?? string.Empty).Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.StartsWith("at DuetControlServer.", StringComparison.Ordinal))
                .Select(line => line[3..((line.IndexOf('(') is int paren and > 0) ? paren : line.Length)]);
            return $"{level} {category}: {message} ({exception.GetType().Name} in {string.Join(" <- ", frames)})";
        }
    }

    /// <summary>
    /// Logger provider that records the DSF log from level Information on
    /// </summary>
    private sealed class LogRecorder : ILoggerProvider
    {
        private readonly List<LogRecord> _records = [];

        /// <summary>
        /// Recorded entries in order
        /// </summary>
        public IReadOnlyList<LogRecord> Records
        {
            get
            {
                lock (_records)
                {
                    return [.. _records];
                }
            }
        }

        /// <inheritdoc />
        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        /// <inheritdoc />
        public void Dispose() { }

        private sealed class Logger(LogRecorder recorder, string categoryName) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel < LogLevel.Information)
                {
                    return;
                }
                LogRecord record = new(Stopwatch.GetTimestamp(), logLevel, categoryName, formatter(state, exception), exception, state as IReadOnlyList<KeyValuePair<string, object?>>);
                lock (recorder._records)
                {
                    recorder._records.Add(record);
                }
            }
        }
    }
    #endregion
}
