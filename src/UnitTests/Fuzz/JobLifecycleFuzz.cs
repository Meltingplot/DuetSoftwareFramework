using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetControlServer.Files;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Fuzz;

/// <summary>
/// U7 of design/job-path-regression-plan.md: random sequences of M25, M24, M226 and M0 from HTTP, Telnet, macros and events, with M99 and abort in the
/// macros, a held update cycle of DSF and link resets, run against the fake firmware with <see cref="FakeFirmware.FakeFirmware.EmulatePrinting"/> (U1)
/// and checked with the job invariants I1 to I5 (U3, <see cref="JobInvariants"/>). ST2 was found only by reading the code; the fuzz is meant to find
/// such windows that nobody thought of
/// </summary>
/// <remarks>
/// <para>
/// Input (<see cref="JobLifecycleSequence"/>): a job file of moves, gates (G4 that RRF holds until a release step), M226, M226 P0, macros of the job
/// with a gate and an optional M226, and rarely a stop code or an M32 of a second file with a move, a gate and a move; the macros pause.g (with M99 or
/// abort after its first code or not), resume.g, cancel.g and stop.g present or not, axes homed or not, one
/// or 32 buffered print codes; and 2 to 8 steps: a job control code from an origin, the release of the next gate, or a link reset as the last step.
/// Each step can hold the update cycle of DSF from before its code until RRF has executed the code and the M99 or abort after it, and either waits for
/// the step and checks I1, I2 and I4 ("settle"), only waits for it, or lets the next step overlap it after 0 to 20 ms. RRF references are to the pin
/// 00da63feb of firmware/RepRapFirmware.
/// </para>
/// <para>
/// Validity: only steps that RRF can take run, or steps whose expectation is a clean refusal with RRF's text. M25 is valid in every state: it pauses,
/// is deferred while the job file runs a macro, or is refused with "Printing is already paused!" or "Cannot pause print, because no file is being
/// printed!" (GCodes2.cpp:1363-1405). M226 comes only from the job file (GCodes2.cpp:1331-1338). M0 from another channel cancels a paused print or is
/// refused with "Pause the print before attempting to cancel it" (GCodes2.cpp:835-869, DSF refuses with the same text before it sends the code,
/// MCodeHandler.cs:111-121). M24 is valid only while the print is paused or pausing: RRF ignores it while pausing or resuming
/// (GCodes2.cpp:1243-1246) and resumes a paused print (:1258-1277), but with a print that is neither paused nor held it starts the print again in
/// SBC mode (:1280-1319), which is no refusal. Hence the runner sends M24 only while RRF is paused or pausing, M25 then M24 in one macro only while
/// the print cannot end before the M24 (a gate before the end is held), and never two steps with M24 or M0 at the same time: an M0 that cancels
/// before an M24 that is in flight would make that M24 start the print again. M24 and M0 also wait for the other steps on their channel, which could
/// otherwise hold them back until the state has changed. An abort in pause.g on File ends the print like an M0 (Processor.cs:1008-1014), so with such a
/// pause.g M24 runs only while RRF is paused, and M25 then M24 in one macro only while the job file stands still outside a macro. A step that fails these
/// checks when it is due is skipped and named in the trace. Events run
/// one at a time, because filament-error.g is written for each event.
/// </para>
/// <para>
/// Checks: after each settle step I1, I2 and I4. At the end the runner releases all gates, resumes a paused print with M24 from USB until the job ends,
/// and checks that no step hangs, the replies are among those RRF and DSF give for the code, DSF ends the job the way RRF did (cancelled after an M0
/// that RRF accepted, aborted after an abort in pause.g on File, else finished), I3 for a finished job (up to the stop code if the job has one, up to
/// the M32 and then the second file if it chains), I4, I5 and no error in the DSF log.
/// After a link reset any reply and end of the job is accepted, the checks are then no hang, I3 if the job finished, I4 and I5.
/// </para>
/// <para>
/// Excluded findings, so that the fuzz stays green in CI (design/open-findings.md): TK3 (M260/M261 with V and M99) - the generator has no M260/M261;
/// TK4 (M37 P in a job file) - no M37. PA1 (an aborted pause.g) is fixed in the RRF fork and the fake firmware, CM5 (the end of a job that chains with
/// M32) in DSF, so pause.g has M99 and abort and the job file M32. Found by this fuzz, see
/// <see cref="JobLifecycleFindings"/>: FZ1 (b) - M25 waits until DSF's pause state no longer lags behind RRF's; FZ2 - no M25 once the job can end;
/// FZ8 - an M25 whose pause.g ends with abort may reply ""; FZ10 (RRF) - no M25 from the release of the last gate before the M32 until RRF has
/// started the first code of the second file;
/// FZ3 - the error entries of cancelled codes are accepted (codes of a macro whose stack level has gone, and after a link reset codes cancelled in
/// their handler); FZ4 (RRF) - no default event pause while a deferred pause may be pending or the job file could run into a macro; FZ5 - a macro
/// with abort does not share its channel with another step; FZ7 (RRF) - no lost connection while a pause sequence runs. FZ6 and FZ9 are fixed, so the
/// stop code and the M32 of the job may follow a macro and pauses may drop them.
/// </para>
/// <para>
/// Size: <see cref="JobLifecycle"/> runs <see cref="Fuzzer.Scale"/>(<see cref="InputsAtDefault"/>) inputs for DSF_FUZZ_SEED (default 1), like the
/// other fuzz tests in .github/workflows/unit-tests.yml. <see cref="ExploreJobLifecycle"/> runs DSF_FUZZ_SEEDS seeds without stopping at the first
/// failure, <see cref="ReplayJobLifecycle"/> repeats the sequence in DSF_JOB_FUZZ_SEQUENCE.
/// </para>
/// </remarks>
[TestFixture]
public class JobLifecycleFuzz
{
    /// <summary>
    /// Inputs of <see cref="JobLifecycle"/> at the default of 5000 fuzz iterations. An input takes about 0.6 s (its own host, up to 8 steps), so the
    /// pull request run takes about 40 s and the weekly run (20000) about 2.5 min on a developer machine
    /// </summary>
    internal const int InputsAtDefault = 60;

    [Test]
    public void JobLifecycle() => Fuzzer.Run(JobLifecycleSequence.Generate, Check, input => input.ToString(), JobLifecycleSequence.Shrink,
        Fuzzer.Scale(InputsAtDefault), TimeSpan.FromSeconds(90));

    /// <summary>
    /// Run a sequence and throw a <see cref="FuzzFailure"/> for the first property it violates
    /// </summary>
    internal static void Check(JobLifecycleSequence input) => RunAsync(input).GetAwaiter().GetResult();

    /// <summary>
    /// Run a sequence and throw a <see cref="FuzzFailure"/> for the first property it violates
    /// </summary>
    internal static async Task RunAsync(JobLifecycleSequence input)
    {
        await using JobLifecycleRun run = new(input);
        await run.RunAsync();
    }

    /// <summary>
    /// Run DSF_FUZZ_SEEDS seeds (default 1) from DSF_FUZZ_SEED on with DSF_JOB_FUZZ_INPUTS inputs each (default: the number of <see cref="JobLifecycle"/>)
    /// without stopping at the first failure, and print the violated properties with their inputs, shrunk unless DSF_JOB_FUZZ_SHRINK is 0
    /// </summary>
    [Test, Explicit("Long run over several seeds for local use, takes a while")]
    public void ExploreJobLifecycle()
    {
        int seeds = int.TryParse(Environment.GetEnvironmentVariable("DSF_FUZZ_SEEDS"), out int value) ? value : 1;
        int inputs = int.TryParse(Environment.GetEnvironmentVariable("DSF_JOB_FUZZ_INPUTS"), out int count) ? count : Fuzzer.Scale(InputsAtDefault);
        bool shrink = Environment.GetEnvironmentVariable("DSF_JOB_FUZZ_SHRINK") != "0";
        List<(string Property, int Seed, int Iteration, JobLifecycleSequence Input, string Message)> failures = [];
        Stopwatch stopwatch = Stopwatch.StartNew();
        for (int seed = Fuzzer.Seed; seed < Fuzzer.Seed + seeds; seed++)
        {
            for (int i = 0; i < inputs; i++)
            {
                // Same inputs as JobLifecycle draws for this seed (Fuzzer.Run)
                JobLifecycleSequence input = JobLifecycleSequence.Generate(new Random(unchecked(seed * 1_000_003 + i)));
                string? property = TryRun(input, out string message);
                if (property is not null)
                {
                    failures.Add((property, seed, i, input, message));
                    TestContext.Progress.WriteLine($"seed {seed}, iteration {i}: {property}: {input}");
                }
            }
            TestContext.Progress.WriteLine($"seed {seed} done after {stopwatch.Elapsed.TotalSeconds:F0} s, {failures.Count} failures so far");
        }

        StringBuilder report = new($"{seeds} seeds x {inputs} inputs from seed {Fuzzer.Seed} in {stopwatch.Elapsed.TotalSeconds:F0} s, {failures.Count} failures\n");
        foreach (var group in failures.GroupBy(failure => failure.Property))
        {
            report.AppendLine($"{group.Key}: {group.Count()}");
            foreach ((_, int seed, int iteration, JobLifecycleSequence input, string message) in group.Take(5))
            {
                report.AppendLine($"- seed {seed}, iteration {iteration}: {input}");
                report.AppendLine($"  {message.Split('\n')[0]}");
                if (shrink)
                {
                    report.AppendLine($"  shrunk: {ShrinkWhile(input, group.Key)}");
                }
            }
        }
        TestContext.Out.WriteLine(report.ToString());
        Assert.That(failures, Is.Empty, report.ToString());
    }

    /// <summary>
    /// Repeat the sequence in DSF_JOB_FUZZ_SEQUENCE (text form of <see cref="JobLifecycleSequence"/>) DSF_JOB_FUZZ_REPEAT times (default 20) and print
    /// how often each property failed. DSF_JOB_FUZZ_DEBUG=1 adds the DSF log from level Debug on to the first failure
    /// </summary>
    [Test, Explicit("Replays a sequence given in DSF_JOB_FUZZ_SEQUENCE")]
    public void ReplayJobLifecycle()
    {
        string text = Environment.GetEnvironmentVariable("DSF_JOB_FUZZ_SEQUENCE") ?? throw new InconclusiveException("DSF_JOB_FUZZ_SEQUENCE is not set");
        int repeat = int.TryParse(Environment.GetEnvironmentVariable("DSF_JOB_FUZZ_REPEAT"), out int value) ? value : 20;
        JobLifecycleSequence input = JobLifecycleSequence.Parse(text);
        Assert.That(input.ToString(), Is.EqualTo(text.Trim()), "The sequence does not read back the same");
        Dictionary<string, int> failures = [];
        string? first = null;
        for (int i = 0; i < repeat; i++)
        {
            if (TryRun(input, out string message) is string property)
            {
                failures[property] = failures.GetValueOrDefault(property) + 1;
                first ??= message;
            }
        }
        string summary = $"{input}: {repeat} runs, " + ((failures.Count == 0) ? "no failure" : string.Join(", ", failures.Select(f => $"{f.Key} {f.Value}x")));
        TestContext.Out.WriteLine(summary);
        Assert.That(failures, Is.Empty, $"{summary}\nFirst failure:\n{first}");
    }

    /// <summary>
    /// Run a sequence and return the violated property, or null
    /// </summary>
    internal static string? TryRun(JobLifecycleSequence input, out string message)
    {
        try
        {
            Check(input);
            message = string.Empty;
            return null;
        }
        catch (FuzzFailure e)
        {
            message = e.Message;
            return e.Property;
        }
        catch (Exception e)
        {
            message = e.ToString();
            return $"exception {e.GetType().Name}";
        }
    }

    /// <summary>
    /// Shrink a sequence greedily while it fails with the same property
    /// </summary>
    private static JobLifecycleSequence ShrinkWhile(JobLifecycleSequence input, string property)
    {
        for (int budget = 200; budget > 0;)
        {
            JobLifecycleSequence? next = null;
            foreach (JobLifecycleSequence candidate in JobLifecycleSequence.Shrink(input))
            {
                if (budget-- <= 0)
                {
                    break;
                }
                if (TryRun(candidate, out _) == property)
                {
                    next = candidate;
                    break;
                }
            }
            if (next is null)
            {
                break;
            }
            input = next;
        }
        return input;
    }
}

/// <summary>
/// One run of a <see cref="JobLifecycleSequence"/> against its own host
/// </summary>
internal sealed class JobLifecycleRun(JobLifecycleSequence input) : IAsyncDisposable
{
    #region Constants
    /// <summary>
    /// Name of the job file
    /// </summary>
    private const string JobFile = "fuzz-job.g";

    /// <summary>
    /// Name of the second file, which the job file chains to with M32
    /// </summary>
    private const string ChainFile = "fuzz-chain.g";

    /// <summary>
    /// First code of the second file
    /// </summary>
    private const string ChainFirstCode = "G1 X100";

    /// <summary>
    /// Time a step may take before the runner goes on without it. Steps can wait for a gate, e.g. an M25 that RRF defers until a macro of the job
    /// has ended
    /// </summary>
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Time DSF and RRF get for anything that does not wait for a gate. Longer is a hang
    /// </summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Replies of the codes from HTTP and Telnet that RRF or DSF give, see the class remarks of <see cref="JobLifecycleFuzz"/>
    /// </summary>
    private static readonly Dictionary<LifecycleCommand, Regex> DirectReplies = new()
    {
        // GCodes2.cpp:1363-1405 and GCodes4.cpp:584-600 ("Printing paused at" with the axes), GCodes4.cpp:551-556 (deferred, empty)
        [LifecycleCommand.Pause] = new(@"^(Printing paused at( [A-Z]-?\d+\.\d)*|Pausing is already pending|Error: M25: Printing is already paused!|Error: M25: Cannot pause print, because no file is being printed!)?\n$"),
        // GCodes2.cpp:1243-1246 (ignored while pausing), GCodes4.cpp:697-753 ("Printing resumed"), MCodeHandler.cs:304-314 (DSF without a file)
        [LifecycleCommand.Resume] = new(@"^(Printing resumed|Error: Cannot print, because no file is selected!)?\n$"),
        // GCodes2.cpp:835-869 and MCodeHandler.cs:111-121 (same text from DSF)
        [LifecycleCommand.Cancel] = new(@"^(Error: M0: Pause the print before attempting to cancel it)?\n$")
    };
    #endregion

    #region State
    private FakeFirmwareHost? _host;
    private JobInvariants? _invariants;
    private readonly RunLog _log = new(Environment.GetEnvironmentVariable("DSF_JOB_FUZZ_DEBUG") == "1");
    private readonly StringBuilder _trace = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<RunningStep> _running = [];
    private readonly object _gateLock = new();
    private int _released;
    private long? _stopPosition;
    private long? _chainPosition;
    private int? _chainGate;
    private int _gatesBeforeEnd;
    private bool _reset;
    private long _jobStart;

    private FakeFirmwareHost Host => _host!;

    private FakeFirmware.FakeFirmware Firmware => Host.Firmware;

    private JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

    /// <summary>
    /// Step that has been started
    /// </summary>
    private sealed class RunningStep(int index, LifecycleStep step, CodeChannel channel, Task completion, Task<string>? reply)
    {
        public int Index { get; } = index;
        public LifecycleStep Step { get; } = step;
        public CodeChannel Channel { get; } = channel;
        public Task Completion { get; } = completion;
        public Task<string>? Reply { get; } = reply;
        public bool IsEvent => Step.Origin is LifecycleOrigin.Event or LifecycleOrigin.EventDefault;
    }
    #endregion

    /// <summary>
    /// Run the sequence
    /// </summary>
    public async Task RunAsync()
    {
        await SetUpAsync();
        for (int i = 0; i < input.Steps.Count; i++)
        {
            LifecycleStep step = input.Steps[i];
            if (step.Kind == LifecycleStepKind.Reset)
            {
                if (await ResetLinkAsync(i, step))
                {
                    await EndAfterResetAsync();
                    return;
                }
                break;
            }
            await RunStepAsync(i, step);
        }
        await EndAsync();
    }

    #region Set-up
    private async Task SetUpAsync()
    {
        _host = await FakeFirmwareHost.StartAsync(
            configureFirmware: firmware => firmware.EmulatePrinting = true,
            configureSettings: settings =>
            {
                if (input.BufferOne)
                {
                    settings.BufferedPrintCodes = 1;
                }
            },
            minimumLogLevel: _log.IsDebug ? LogLevel.Debug : null);
        _invariants = JobInvariants.Attach(Host);
        Host.Services.GetRequiredService<ILoggerFactory>().AddProvider(_log);

        if (input.PauseMacro)
        {
            Host.WriteMacro("pause.g", "M118 S\"pause.g\"\n" + input.PauseSuffix switch
            {
                LifecycleSuffix.M99 => "M99\nM118 S\"after M99 of pause.g\"\n",
                LifecycleSuffix.Abort => "abort \"pause.g abort\"\nM118 S\"after abort of pause.g\"\n",
                _ => string.Empty
            });
        }
        if (input.ResumeMacro)
        {
            Host.WriteMacro("resume.g", "M118 S\"resume.g\"\n");
        }
        if (input.CancelMacro)
        {
            Host.WriteMacro("cancel.g", "M118 S\"cancel.g\"\n");
        }
        if (input.StopMacro)
        {
            Host.WriteMacro("stop.g", "M118 S\"stop.g\"\n");
        }
        if (input.Homed)
        {
            await Host.ExecuteAsync("G1 H1 X0 Y0 Z0");
        }

        // Gates hold the job until a release step lets it pass. A pause drops the dwell, and DSF sends it again after the resume (GCodes.cpp:1243-1410)
        Firmware.OnCode("G4", code =>
        {
            int gate = (code.GetParameter('P') is { } parameter) ? (int)parameter : 0;
            lock (_gateLock)
            {
                return (gate > _released) ? FakeReply.NotFinished : FakeReply.Ok();
            }
        });

        // The job file, its macros and the second file. Gates are numbered in the order the job reaches them. A stop code or an M32 ends the job file,
        // and the first of them counts
        StringBuilder job = new();
        int gate = 0, move = 0, macro = 0;
        bool ended = false;
        foreach (JobLineKind line in input.Job)
        {
            switch (line)
            {
                case JobLineKind.Move:
                    job.Append($"G1 X{++move}\n");
                    break;
                case JobLineKind.Gate:
                    job.Append($"G4 P{++gate}\n");
                    break;
                case JobLineKind.M226:
                    job.Append("M226\n");
                    break;
                case JobLineKind.M226P0:
                    job.Append("M226 P0\n");
                    break;
                case JobLineKind.Macro:
                case JobLineKind.MacroM226:
                    macro++;
                    Host.WriteMacro($"fuzz-job{macro}.g", $"G1 Y{macro}\nG4 P{++gate}\n" + ((line == JobLineKind.MacroM226) ? "M226\n" : string.Empty) + $"G1 Y{macro + 10}\n");
                    job.Append($"M98 P\"fuzz-job{macro}.g\"\n");
                    break;
                case JobLineKind.Stop:
                    if (!ended)
                    {
                        _stopPosition = Encoding.UTF8.GetByteCount(job.ToString());
                        _gatesBeforeEnd = gate;
                        ended = true;
                    }
                    job.Append("M0\n");
                    break;
                case JobLineKind.Chain:
                    if (!ended)
                    {
                        _chainPosition = Encoding.UTF8.GetByteCount(job.ToString());
                        _chainGate = _gatesBeforeEnd = input.GateCount;
                        ended = true;
                    }
                    job.Append($"M32 \"{ChainFile}\"\n");
                    break;
            }
        }
        if (!ended)
        {
            _gatesBeforeEnd = gate;
        }
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", JobFile), job.ToString());
        if (input.Job.Contains(JobLineKind.Chain))
        {
            System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", ChainFile), $"{ChainFirstCode}\nG4 P{input.GateCount}\nG1 X101\n");
        }

        _jobStart = Stopwatch.GetTimestamp();
        string reply = await Host.ExecuteAsync($"M32 \"{JobFile}\"", CodeChannel.HTTP, Timeout);
        if (!reply.StartsWith($"File {JobFile} selected for printing", StringComparison.Ordinal))
        {
            throw Fail("start", $"M32 replied \"{reply.TrimEnd()}\"");
        }
        if (!Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.File)?.Text == "G4 P1", Timeout))
        {
            throw Fail("start", "The job did not reach its first gate");
        }
        Trace("job at gate 1");
    }
    #endregion

    #region Steps
    /// <summary>
    /// Run a step that is not a link reset
    /// </summary>
    private async Task RunStepAsync(int index, LifecycleStep step)
    {
        RunningStep? running;
        if (step.Kind == LifecycleStepKind.Release)
        {
            running = await ReleaseAsync(index, step);
        }
        else
        {
            running = await StartCodeAsync(index, step);
        }
        if (running is null)
        {
            return;
        }

        switch (step.Wait)
        {
            case LifecycleWait.Settle:
                await WaitForStepAsync(running);
                await SettleAsync($"step {index} {step}");
                break;
            case LifecycleWait.Await:
                await WaitForStepAsync(running);
                break;
            case LifecycleWait.Overlap:
                if (step.Delay > 0)
                {
                    await Task.Delay(step.Delay);
                }
                break;
        }
    }

    /// <summary>
    /// Let the job pass its next gate, unless that lets the job end while a macro with M25 and M24 runs, whose M24 would then start the print again,
    /// or while an M25 runs that RRF could take after DSF has decided that the job is finished (FZ2) or while the job is at its M32 (FZ10)
    /// </summary>
    private async Task<RunningStep?> ReleaseAsync(int index, LifecycleStep step)
    {
        int released;
        lock (_gateLock)
        {
            released = _released;
        }
        if (released >= input.GateCount)
        {
            Trace($"step {index} {step}: skipped, all gates released");
            return null;
        }
        if (!await WaitForRunningAsync(r => r.Step.Origin == LifecycleOrigin.EventDefault))
        {
            // FZ4: the job file must not run into a macro while the default pause of an event is under way, see StartCodeAsync
            Trace($"step {index} {step}: skipped, the default pause of an event runs (FZ4)");
            return null;
        }
        if (_chainGate is int chainGate && released + 1 == chainGate - 1 && !await WaitForPausesAsync())
        {
            Trace($"step {index} {step}: skipped, the job could reach its M32 while M25 runs (FZ10)");
            return null;
        }
        if (released + 1 >= _gatesBeforeEnd)
        {
            if (!await WaitForRunningAsync(r => r.Step.Command == LifecycleCommand.PauseResume))
            {
                Trace($"step {index} {step}: skipped, the job could end while M25 and M24 run");
                return null;
            }
            if (!await WaitForPausesAsync())
            {
                Trace($"step {index} {step}: skipped, the job could end while M25 runs (FZ2)");
                return null;
            }
        }
        lock (_gateLock)
        {
            _released++;
        }
        Trace($"step {index} {step}: gate {released + 1} released");
        return new RunningStep(index, step, CodeChannel.File, Task.CompletedTask, null);
    }

    /// <summary>
    /// Wait until no step with M25 runs, except steps that wait for a deferred pause: the job file takes that pause itself when its macro has ended,
    /// before it can end (GCodes.cpp:1412-1419)
    /// </summary>
    /// <returns>Whether no such step runs any more</returns>
    private Task<bool> WaitForPausesAsync() => WaitForAnyAsync(() => Firmware.IsDeferredPausePending ||
        _running.All(r => r.Completion.IsCompleted || r.Step.Command is not (LifecycleCommand.Pause or LifecycleCommand.PauseResume)), StepTimeout);

    /// <summary>
    /// Wait for running steps that match a condition to complete
    /// </summary>
    /// <returns>Whether none of them runs any more</returns>
    private async Task<bool> WaitForRunningAsync(Func<RunningStep, bool> match)
    {
        Task[] tasks = [.. _running.Where(match).Select(r => r.Completion).Where(task => !task.IsCompleted)];
        if (tasks.Length == 0)
        {
            return true;
        }
        await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(StepTimeout));
        return tasks.All(task => task.IsCompleted);
    }

    /// <summary>
    /// Start the code of a step from its origin, if it is valid now
    /// </summary>
    private async Task<RunningStep?> StartCodeAsync(int index, LifecycleStep step)
    {
        CodeChannel channel = step.Origin switch
        {
            LifecycleOrigin.Telnet => CodeChannel.Telnet,
            LifecycleOrigin.Event or LifecycleOrigin.EventDefault => CodeChannel.Autopause,
            _ => CodeChannel.HTTP
        };

        // Validity, see the class remarks of JobLifecycleFuzz. M24 and M0 wait for the steps on their channel as well, else they would run when the
        // code before them has completed, e.g. after an M25 that waits for a deferred pause, in a state that the check here did not see
        if (step.IsExclusive && !await WaitForRunningAsync(r => r.Step.IsExclusive || r.Channel == channel))
        {
            Trace($"step {index} {step}: skipped, another step with M24 or M0 or on {channel} runs");
            return null;
        }
        if (step.Origin is LifecycleOrigin.Event or LifecycleOrigin.EventDefault && !await WaitForRunningAsync(r => r.IsEvent))
        {
            Trace($"step {index} {step}: skipped, another event runs");
            return null;
        }
        if ((step.Suffix == LifecycleSuffix.Abort && !await WaitForRunningAsync(r => r.Channel == channel)) ||
            !await WaitForRunningAsync(r => r.Channel == channel && r.Step.Suffix == LifecycleSuffix.Abort))
        {
            // FZ5 (design/open-findings.md): an abort in a macro also cancels the codes that other requests have queued on its channel
            // (Processor.cs:1018-1021, :1768-1804), which RRF would run (GCodes.cpp:3708-3724)
            Trace($"step {index} {step}: skipped, an abort could cancel a code of another step on {channel} (FZ5)");
            return null;
        }
        if (step.Origin == LifecycleOrigin.EventDefault &&
            (!await WaitForRunningAsync(r => r.Step.Command is LifecycleCommand.Pause or LifecycleCommand.PauseResume) || Firmware.IsDeferredPausePending ||
             !IsJobFileStill()))
        {
            // FZ4 (design/open-findings.md, RRF): the default pause of an event pops the macro of the job file when no move is in flight
            // (GCodes.cpp:1295-1316), so with a deferred pause pending the job file can neither run nor take that pause after the resume
            // (GCodes.cpp:680-690, :1413-1419). An M226 in a macro of the job file is deferred as well (GCodes2.cpp:1341-1349), so the default
            // pause runs only while the job file stands still outside a macro, and no gate is released until it has ended
            Trace($"step {index} {step}: skipped, a deferred pause may be pending (FZ4)");
            return null;
        }
        if (step.Command is LifecycleCommand.Pause or LifecycleCommand.PauseResume &&
            !await WaitForRunningAsync(r => r.Step.Origin == LifecycleOrigin.EventDefault))
        {
            Trace($"step {index} {step}: skipped, the default pause of an event runs (FZ4)");
            return null;
        }
        int released;
        lock (_gateLock)
        {
            released = _released;
        }
        if (step.Command is LifecycleCommand.Pause or LifecycleCommand.PauseResume && released >= _gatesBeforeEnd)
        {
            // FZ2 (design/open-findings.md): a pause that RRF takes after DSF has decided that the job is finished leaves RRF paused with a print
            // that DSF has deselected, so M24 cannot resume it. Pauses run only while a gate holds the job before its end
            Trace($"step {index} {step}: skipped, the job can end (FZ2)");
            return null;
        }
        if (step.Command is LifecycleCommand.Pause or LifecycleCommand.PauseResume && IsAtTheChain())
        {
            // FZ10 (design/open-findings.md): a pause that RRF takes after the M32 and before it starts the first code of the second file reports the
            // position of the M32, because StartNewFile does not reset the position of the binary parser in SBC mode (GCodeBuffer.cpp:422-430), which
            // DSF applies to the second file. A pause that RRF takes before it has executed the M32 drops it, which DSF sends again after the resume
            // (FZ9, fixed), but an M25 started then can still reach RRF after the M32, so the window starts before it
            Trace($"step {index} {step}: skipped, the job can be at its M32 (FZ10)");
            return null;
        }
        if (step.Command is LifecycleCommand.Pause or LifecycleCommand.PauseResume &&
            !await WaitForAnyAsync(() => !Jobs.IsPaused || Firmware.PauseState != FakePauseState.NotPaused, StepTimeout))
        {
            // FZ1 (b) (design/open-findings.md): DSF resumes the job only in the Executed handler of M24, after an update (MCodeHandler.cs:1480-1506),
            // and a pause that RRF reports before that handler's resume can be undone by it
            Trace($"step {index} {step}: skipped, DSF has the job paused but RRF is {Firmware.PauseState} (FZ1)");
            return null;
        }
        FakePauseState pauseState = Firmware.PauseState;
        switch (step.Command)
        {
            case LifecycleCommand.Resume when pauseState is not (FakePauseState.Paused or FakePauseState.Pausing):
                Trace($"step {index} {step}: skipped, RRF is {pauseState}");
                return null;
            case LifecycleCommand.PauseResume when !Firmware.IsPrinting || pauseState == FakePauseState.Cancelling:
                Trace($"step {index} {step}: skipped, the print could end before the M24 (RRF {pauseState}, printing {Firmware.IsPrinting})");
                return null;

            // An abort in pause.g on File ends the print (Processor.cs:1008-1014), like an M0, and RRF starts the print again for an M24 that it gets
            // after that (GCodes2.cpp:1305-1319). pause.g runs on File for an M226 of the job file and for a deferred pause, so with such a pause.g
            // M24 runs only while RRF is paused (it ignores M24 while pausing anyway, GCodes2.cpp:1243-1246), and M25 then M24 in one macro only while
            // the job file stands still outside a macro
            case LifecycleCommand.Resume when input.PauseSuffix == LifecycleSuffix.Abort && pauseState != FakePauseState.Paused:
                Trace($"step {index} {step}: skipped, pause.g may end the print before the M24 (RRF {pauseState})");
                return null;
            case LifecycleCommand.PauseResume when input.PauseSuffix == LifecycleSuffix.Abort && !IsJobFileStill():
                Trace($"step {index} {step}: skipped, pause.g may end the print before the M24 (the job file can run)");
                return null;
        }

        // Hold the update cycle from before the code, as in the journal of ST1
        bool holding = false;
        if (step.Hold && !Firmware.IsHoldingObjectModelReplies)
        {
            Firmware.HoldObjectModelReplies("global");
            Firmware.ObjectModel.IncrementSeq("global");
            holding = Firmware.WaitUntil(firmware => firmware.HeldObjectModelRequests > 0, StepTimeout);
            if (!holding)
            {
                Firmware.ReleaseObjectModelReplies();
            }
        }

        // The code, its macro and the channel
        string codes = step.Command switch
        {
            LifecycleCommand.Pause => "M25",
            LifecycleCommand.Resume => "M24",
            LifecycleCommand.PauseResume => "M25\nM24",
            _ => "M0"
        };
        string lastCode = codes.Split('\n')[^1];
        string macroText = codes + "\n" + step.Suffix switch
        {
            LifecycleSuffix.M99 => "M99\n",
            LifecycleSuffix.Abort => "abort \"fuzz abort\"\n",
            _ => string.Empty
        } + $"M118 S\"end of step {index}\"\n";
        int executedBefore = ExecutedCount(channel, lastCode), m99Before = ExecutedCount(channel, "M99");
        int abortsBefore = Firmware.GetSentPackets().Count(packet => packet.Request == Request.AbortFile && packet.Channel == channel);

        Task completion;
        Task<string>? reply = null;
        string sysDirectory = Path.Combine(Host.BaseDirectory, "sys");
        switch (step.Origin)
        {
            case LifecycleOrigin.Http:
            case LifecycleOrigin.Telnet:
                completion = reply = Host.StartCode(codes, channel);
                break;
            case LifecycleOrigin.Macro:
                Host.WriteMacro($"fuzz-step{index}.g", macroText);
                completion = reply = Host.StartCode($"M98 P\"fuzz-step{index}.g\"", channel);
                break;
            case LifecycleOrigin.NestedMacro:
                Host.WriteMacro($"fuzz-step{index}.g", $"M98 P\"fuzz-step{index}-inner.g\"\nM118 S\"after the inner macro of step {index}\"\n");
                Host.WriteMacro($"fuzz-step{index}-inner.g", macroText);
                completion = reply = Host.StartCode($"M98 P\"fuzz-step{index}.g\"", channel);
                break;
            default:
                // filament-error.g of the event, or none for the default action
                string eventMacro = Path.Combine(sysDirectory, "filament-error.g");
                if (step.Origin == LifecycleOrigin.Event)
                {
                    System.IO.File.WriteAllText(eventMacro, macroText);
                }
                else
                {
                    System.IO.File.Delete(eventMacro);
                }
                if (!Firmware.RaiseEvent(FakeEventType.FilamentError, 0, 3))
                {
                    throw Fail("event", "RRF refused the filament error event although no other one runs");
                }
                completion = WaitForEventAsync();
                break;
        }
        Trace($"step {index} {step}: started (RRF {pauseState}, printing {Firmware.IsPrinting}, DSF paused {Jobs.IsPaused})");
        RunningStep running = new(index, step, channel, completion, reply);
        _running.Add(running);

        // Release the update cycle once RRF has executed the code and the M99 or abort after it, as in the journal of ST1
        if (holding)
        {
            if (step.Origin != LifecycleOrigin.EventDefault)
            {
                await WaitForAnyAsync(() => ExecutedCount(channel, lastCode) > executedBefore || completion.IsCompleted, StepTimeout);
                if (step.Suffix == LifecycleSuffix.M99)
                {
                    await WaitForAnyAsync(() => ExecutedCount(channel, "M99") > m99Before || completion.IsCompleted, StepTimeout);
                }
                if (step.Suffix != LifecycleSuffix.None)
                {
                    await WaitForAnyAsync(() => Firmware.GetSentPackets().Count(packet => packet.Request == Request.AbortFile && packet.Channel == channel) > abortsBefore ||
                        completion.IsCompleted, TimeSpan.FromMilliseconds(200));
                }
            }
            else
            {
                await WaitForAnyAsync(() => completion.IsCompleted, StepTimeout);
            }
            Firmware.ReleaseObjectModelReplies();
            Trace($"step {index}: update cycle released");
        }
        return running;
    }

    /// <summary>
    /// Whether the job can be at its M32: it has passed its last gate before the M32, and RRF has not started the first code of the second file, which
    /// moves the print file position of the binary parser to the second file (BinaryParser.cpp:788-791, FakeGCodeBuffer.cs:404-408)
    /// </summary>
    private bool IsAtTheChain()
    {
        if (_chainGate is not int chainGate)
        {
            return false;
        }
        int released;
        lock (_gateLock)
        {
            released = _released;
        }
        return released >= chainGate - 1 && !Firmware.GetExecutedCodes(CodeChannel.File).Any(code => code.Text == ChainFirstCode);
    }

    /// <summary>
    /// Whether the job file cannot run into a macro: it is outside a macro and RRF has paused it or it waits at a gate that has not been released
    /// </summary>
    private bool IsJobFileStill()
    {
        if (Firmware.GetStackDepth(CodeChannel.File) > 0)
        {
            return false;
        }
        if (Firmware.PauseState == FakePauseState.Paused)
        {
            return true;
        }
        int released;
        lock (_gateLock)
        {
            released = _released;
        }
        return Firmware.GetCurrentCode(CodeChannel.File)?.Text is string text && text.StartsWith("G4 P", StringComparison.Ordinal) &&
            int.TryParse(text.AsSpan(4), out int gate) && gate > released;
    }

    /// <summary>
    /// Number of codes with the given text that RRF has executed on a channel
    /// </summary>
    private int ExecutedCount(CodeChannel channel, string text) => Firmware.GetExecutedCodes(channel).Count(code => code.Text == text);

    /// <summary>
    /// Wait until the event has been processed and its macro has ended
    /// </summary>
    private async Task WaitForEventAsync()
    {
        while (Firmware.QueuedEventCount > 0 || !Firmware.IsIdle(CodeChannel.Autopause))
        {
            await Task.Delay(5);
        }
    }

    /// <summary>
    /// Wait for a step to complete, at most <see cref="StepTimeout"/>, because it may wait for a gate
    /// </summary>
    private async Task WaitForStepAsync(RunningStep running)
    {
        await Task.WhenAny(running.Completion, Task.Delay(StepTimeout));
        Trace($"step {running.Index}: {(running.Completion.IsCompleted ? "completed" : "still running")}");
    }

    /// <summary>
    /// Wait until RRF is in no transitional pause state and has no queued event, then check I1, I2 and I4. An event whose macro waits for a deferred
    /// pause stays queued until the job file has ended its macro (GCodes4.cpp:551-556), which may need a release step
    /// </summary>
    private async Task SettleAsync(string where)
    {
        if (!await WaitForAnyAsync(() => Firmware.PauseState is not (FakePauseState.Pausing or FakePauseState.Resuming or FakePauseState.Cancelling) &&
            (Firmware.QueuedEventCount == 0 || Firmware.IsDeferredPausePending), Timeout))
        {
            throw Fail("hang", $"RRF did not settle after {where}: pause state {Firmware.PauseState}, {Firmware.QueuedEventCount} event(s) queued");
        }
        IReadOnlyList<JobInvariantViolation> violations = await _invariants!.CheckStepAsync();
        if (violations.Count > 0)
        {
            throw Fail(violations[0].Invariant, $"after {where}: {string.Join("; ", violations)}");
        }
        Trace($"settled after {where}");
    }
    #endregion

    #region Link reset
    /// <summary>
    /// Reset the link as the last step
    /// </summary>
    /// <returns>Whether the link has been reset, else the step has been skipped</returns>
    private async Task<bool> ResetLinkAsync(int index, LifecycleStep step)
    {
        if (Firmware.IsHoldingObjectModelReplies)
        {
            Firmware.ReleaseObjectModelReplies();
        }
        if (step.Reset != LinkResetKind.RrfReset &&
            (!await WaitForRunningAsync(r => r.Step.Command is LifecycleCommand.Pause or LifecycleCommand.PauseResume) ||
             !await WaitForAnyAsync(() => Firmware.PauseState != FakePauseState.Pausing, StepTimeout)))
        {
            // FZ7 (design/open-findings.md, RRF): a lost connection while a pause sequence runs leaves the pausing state on the frame below pause.g,
            // which the abort does not pop (GCodeBuffer.cpp:1207-1232), so RRF reports the pause after it has stopped the print
            // (GCodes4.cpp:584-599, GCodes.cpp:575-578), and DSF then keeps the aborted job paused
            Trace($"step {index} {step}: skipped, a pause sequence runs (FZ7)");
            return false;
        }
        Trace($"step {index} {step}: RRF {Firmware.PauseState}, printing {Firmware.IsPrinting}, DSF paused {Jobs.IsPaused}");
        _reset = true;
        switch (step.Reset)
        {
            case LinkResetKind.RrfReset:
                Firmware.SimulateReset();
                break;
            case LinkResetKind.ConnectionLoss:
                Firmware.SimulateConnectionLoss();
                break;
            case LinkResetKind.DsfConnectionEnd:
                Firmware.SimulateDsfConnectionEnd();
                break;
        }

        // DSF has handled the reset once an update cycle after it has completed
        try
        {
            await Host.Model.WaitForFullUpdateAsync().WaitAsync(Timeout);
        }
        catch (TimeoutException)
        {
            throw Fail("hang", "DSF did not update its model after the link reset");
        }
        return true;
    }

    /// <summary>
    /// End of a sequence with a link reset: every step ends, the job ends in DSF and RRF, I3 if it finished, I4 and I5
    /// </summary>
    private async Task EndAfterResetAsync()
    {
        ReleaseAll();
        await WaitForAllStepsAsync(checkReplies: false);
        if (!await WaitForAnyAsync(() => !Jobs.IsFileSelected && !Firmware.IsPrinting, Timeout))
        {
            throw Fail("hang", $"The job did not end after the link reset: DSF selected {Jobs.IsFileSelected}, paused {Jobs.IsPaused}, RRF printing {Firmware.IsPrinting}, {Firmware.PauseState}");
        }

        // FZ3 (design/open-findings.md): the link reset cancels the codes of every channel (Processor.cs:1814-1859), and a code that is in a handler
        // then ends with "Failed to process code in stage" at level Error (PipelineStackItem.cs:85-87)
        if (_log.Errors.Any(RunLog.IsStageCancellation))
        {
            _invariants!.ExpectCancelled("Failed to process code in stage", "FZ3: the link reset cancelled a code in its handler");
        }
        await CheckEndAsync(_log.LastJobEnd == "Finished job file");
    }
    #endregion

    #region End
    /// <summary>
    /// End of a sequence without a link reset: release everything, resume a paused print until the job ends, then wait for the steps and check the end
    /// </summary>
    /// <remarks>
    /// A step whose M25 waits for a deferred pause completes only when the job file takes that pause, and an event pause meanwhile keeps the job
    /// file from doing so until the print is resumed (GCodes.cpp:680-690, :1412-1419, GCodes4.cpp:551-556). Hence the final M24 does not wait for
    /// such steps, and it comes from USB, because their channels are busy. It waits for every other step, so that it cannot meet an M24 or M0 of a step
    /// </remarks>
    private async Task EndAsync()
    {
        // FZ2: the job may end only when no M25 can reach RRF after DSF has decided that the job is finished
        if (!await WaitForAnyAsync(() => Firmware.IsDeferredPausePending ||
            _running.All(r => r.Completion.IsCompleted || r.Step.Command is not (LifecycleCommand.Pause or LifecycleCommand.PauseResume)), Timeout))
        {
            throw Fail("hang", $"A step with M25 did not complete: {DescribeSteps()}; {DescribeState()}");
        }
        ReleaseAll();

        // Resume until the job ends. M226 of the job file and deferred pauses can pause it again
        for (int round = 0; ; round++)
        {
            if (!await WaitForAnyAsync(() => IsJobEnded() || IsFinalResumeDue(), Timeout))
            {
                throw Fail("hang", $"The job did neither end nor pause: {DescribeSteps()}; {DescribeState()}");
            }
            if (IsJobEnded())
            {
                break;
            }
            if (round > input.Job.Count + input.Steps.Count)
            {
                throw Fail("hang", $"The job keeps pausing: {DescribeState()}");
            }
            string reply;
            try
            {
                reply = await Host.ExecuteAsync("M24", CodeChannel.USB, Timeout);
            }
            catch (TimeoutException)
            {
                throw Fail("hang", $"The final M24 did not complete: {DescribeState()}");
            }
            Trace($"final M24: {reply.TrimEnd()}");
            if (reply != "Printing resumed\n")
            {
                throw Fail("reply", $"The final M24 replied \"{reply.TrimEnd()}\" while RRF was paused");
            }
        }
        await WaitForAllStepsAsync(checkReplies: true);

        // DSF ends the job the way RRF ended the print. An abort in pause.g on File aborts the job with the files of File (Processor.cs:1008-1014),
        // and RRF then stops the print with "Cancelled printing file" as well (FakeGCodesPrinting.StopPrint, GCodes.cpp:5093-5096)
        string? rrfEnd = RrfPrintEnd();
        if (rrfEnd is null)
        {
            throw Fail("outcome", $"RRF did not report the end of the print: {DescribeState()}");
        }
        bool cancelled = rrfEnd.StartsWith("Cancelled", StringComparison.Ordinal);
        bool pauseAbortedOnFile = input.PauseMacro && input.PauseSuffix == LifecycleSuffix.Abort && Firmware.GetSentPackets()
            .Any(packet => packet.Request == Request.ExecuteMacro && packet.Channel == CodeChannel.File && packet.Text == "pause.g" && packet.Timestamp > _jobStart);
        string expected = !cancelled ? "Finished job file" : pauseAbortedOnFile ? "Aborted job file" : "Cancelled job file";
        if (!await WaitForAnyAsync(() => _log.LastJobEnd is not null, Timeout))
        {
            throw Fail("outcome", $"DSF did not end the job: {DescribeState()}");
        }
        if (_log.LastJobEnd != expected)
        {
            throw Fail("outcome", $"RRF reported \"{rrfEnd.TrimEnd()}\", but DSF logged \"{_log.LastJobEnd}\"");
        }
        await CheckEndAsync(!cancelled);
    }

    /// <summary>
    /// Whether the job has ended in DSF and RRF and every step has completed
    /// </summary>
    private bool IsJobEnded() => !Firmware.IsPrinting && !Jobs.IsFileSelected && _running.All(r => r.Completion.IsCompleted);

    /// <summary>
    /// Whether the print is paused and the final M24 cannot meet a step: no M24 or M0 of a step runs, and every other step has completed or waits for
    /// a deferred pause
    /// </summary>
    private bool IsFinalResumeDue() => Firmware.PauseState == FakePauseState.Paused &&
        !_running.Any(r => !r.Completion.IsCompleted && r.Step.Command is LifecycleCommand.Resume or LifecycleCommand.Cancel) &&
        (Firmware.IsDeferredPausePending || (Firmware.QueuedEventCount == 0 && Firmware.IsIdle(CodeChannel.Autopause) && _running.All(r => r.Completion.IsCompleted)));

    /// <summary>
    /// How RRF ended the print: the first message of StopPrint after the start of the job, "Finished printing file" or "Cancelled printing file"
    /// (GCodes.cpp:5093-5096), with the job file or the second file, which the M32 of the job file makes the print file without a StopPrint
    /// (GCodes.cpp:4017-4090). A later one stops a print that has ended already: RRF counts as printing until stop.g has run (GCodes4.cpp:836-857), so an
    /// M25 meanwhile pauses it and an M0 then cancels it
    /// </summary>
    private string? RrfPrintEnd() => Firmware.GetSentPackets()
        .Where(packet => packet.Request == Request.Message && packet.Timestamp > _jobStart)
        .Select(packet => packet.Text)
        .FirstOrDefault(text => new[] { JobFile, ChainFile }.Any(file => text.StartsWith($"Finished printing file 0:/gcodes/{file}", StringComparison.Ordinal) ||
            text.StartsWith($"Cancelled printing file 0:/gcodes/{file}", StringComparison.Ordinal)));

    /// <summary>
    /// Check the end: I3 for a finished job (up to the stop code if the job has one, up to the M32 and then the second file if it chains), I4, I5 and
    /// no error in the DSF log
    /// </summary>
    private async Task CheckEndAsync(bool finished)
    {
        IReadOnlyList<JobInvariantViolation> violations = !finished ? await _invariants!.CheckEndAsync(null)
            : (_chainPosition is long chain) ? await _invariants!.CheckEndChainedAsync(JobFile, chain, ChainFile)
            : (_stopPosition is long position) ? await _invariants!.CheckEndStoppedByCodeAsync(JobFile, position)
            : await _invariants!.CheckEndAsync(JobFile);
        if (violations.Count > 0)
        {
            throw Fail(violations[0].Invariant, $"at the end: {string.Join("; ", violations)}");
        }
        if (_log.Errors.FirstOrDefault(error => !RunLog.IsOrphanedMacroCode(error) && (!_reset || !RunLog.IsStageCancellation(error))) is string error)
        {
            throw Fail("log", $"DSF logged an error: {error}");
        }
        Trace("end checked");
    }

    /// <summary>
    /// Release all gates and the update cycle
    /// </summary>
    private void ReleaseAll()
    {
        lock (_gateLock)
        {
            _released = int.MaxValue;
        }
        if (Firmware.IsHoldingObjectModelReplies)
        {
            Firmware.ReleaseObjectModelReplies();
        }
    }

    /// <summary>
    /// Wait for every step to complete and check the replies of the codes from HTTP and Telnet
    /// </summary>
    private async Task WaitForAllStepsAsync(bool checkReplies)
    {
        foreach (RunningStep running in _running)
        {
            if (await Task.WhenAny(running.Completion, Task.Delay(Timeout)) != running.Completion)
            {
                throw Fail("hang", $"Step {running.Index} {running.Step} did not complete: {DescribeState()}");
            }
            if (running.Reply is null)
            {
                continue;
            }

            string reply;
            try
            {
                reply = await running.Reply;
            }
            catch (OperationCanceledException) when (_reset)
            {
                // The link reset cancels the codes that DSF has not completed (LinkService.InvalidateCodes)
                Trace($"step {running.Index}: cancelled by the link reset");
                continue;
            }
            catch (Exception e)
            {
                throw Fail("exception", $"Step {running.Index} {running.Step} threw {e.GetType().Name}: {e.Message}\n{e}");
            }
            Trace($"step {running.Index}: reply \"{reply.ReplaceLineEndings(" ").TrimEnd()}\"");
            // FZ8 (design/open-findings.md): when an abort ends pause.g, DSF completes the M25 that started it with an empty reply (Processor.cs:958-990),
            // although RRF goes on with its pause and replies "Printing paused at" later, which DSF then logs as a message
            bool emptyAfterPauseAbort = reply.Length == 0 && running.Step.Command == LifecycleCommand.Pause && input.PauseMacro && input.PauseSuffix == LifecycleSuffix.Abort;
            if (checkReplies && running.Step.Origin is LifecycleOrigin.Http or LifecycleOrigin.Telnet && !emptyAfterPauseAbort && !DirectReplies[running.Step.Command].IsMatch(reply))
            {
                throw Fail("reply", $"Step {running.Index} {running.Step} replied \"{reply.TrimEnd()}\"");
            }
        }
    }
    #endregion

    #region Helpers
    private static async Task<bool> WaitForAnyAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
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

    private void Trace(string text) => _trace.AppendLine($"{_clock.ElapsedMilliseconds,6} ms {text}");

    private string DescribeSteps() => "steps running: " + string.Join(", ", _running.Where(r => !r.Completion.IsCompleted).Select(r => $"{r.Index} {r.Step}"));

    private string DescribeState() =>
        $"DSF selected {Jobs.IsFileSelected}, paused {Jobs.IsPaused}, processing {Jobs.IsProcessing}; RRF {Firmware.PauseState}, printing {Firmware.IsPrinting}, " +
        $"deferred pause pending {Firmware.IsDeferredPausePending}, " +
        $"File {string.Join(", ", Firmware.GetBusyReasons(CodeChannel.File))}, HTTP {string.Join(", ", Firmware.GetBusyReasons(CodeChannel.HTTP))}, " +
        $"Telnet {string.Join(", ", Firmware.GetBusyReasons(CodeChannel.Telnet))}, Autopause {string.Join(", ", Firmware.GetBusyReasons(CodeChannel.Autopause))}";

    /// <summary>
    /// Build the failure of a property with the trace of the run
    /// </summary>
    private FuzzFailure Fail(string property, string message) => new(property,
        $"{message}\nTrace:\n{_trace}{((property == "hang") ? DescribeDsf() : string.Empty)}DSF log:\n{string.Join('\n', _log.Lines.TakeLast(40))}" +
        (_log.IsDebug ? $"\nDebug log:\n{string.Join('\n', _log.DebugLines)}" : string.Empty));

    /// <summary>
    /// Diagnostics of DSF's code pipelines, channels and job for a hang, as M122 "DSF" prints them. They take locks, so they are given up after 3 s
    /// </summary>
    private string DescribeDsf()
    {
        Task<string> diagnostics = Task.Run(async () =>
        {
            StringBuilder builder = new();
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));
            Host.Services.GetRequiredService<DuetControlServer.Codes.CodeProcessor>().PrintDiagnostics(builder);
            await Host.Services.GetRequiredService<DuetControlServer.Link.Channel.Manager>().PrintDiagnosticsAsync(builder, cts.Token);
            await Jobs.PrintDiagnosticsAsync(builder, cts.Token);
            return builder.ToString();
        });
        string discarded = $"RRF discarded File codes: {string.Join(", ", Firmware.GetDiscardedCodes(CodeChannel.File).Select(code => code.Text))}\n";
        try
        {
            return discarded + (diagnostics.Wait(TimeSpan.FromSeconds(4)) ? $"DSF diagnostics:\n{diagnostics.Result}" : "DSF diagnostics: timed out\n");
        }
        catch (AggregateException e)
        {
            return discarded + $"DSF diagnostics: {e.InnerException?.Message}\n";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            ReleaseAll();
            await _host.DisposeAsync();
        }
    }
    #endregion

    #region Log
    /// <summary>
    /// DSF log from level Information on: the end of the job and the errors. With DSF_JOB_FUZZ_DEBUG=1 it also keeps the whole log from level Debug
    /// on in memory for the failure message, which changes the timing much less than DSF_FAKE_FIRMWARE_LOG
    /// </summary>
    private sealed class RunLog(bool debug) : ILoggerProvider
    {
        private readonly List<string> _lines = [], _errors = [], _debugLines = [];
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private string? _lastJobEnd;

        /// <summary>
        /// Whether the log keeps the entries from level Debug on
        /// </summary>
        public bool IsDebug => debug;

        public IReadOnlyList<string> DebugLines
        {
            get
            {
                lock (_lines)
                {
                    return [.. _debugLines];
                }
            }
        }

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_lines)
                {
                    return [.. _lines];
                }
            }
        }

        /// <summary>
        /// Entries at level Error or above, except the messages of codes
        /// </summary>
        public IReadOnlyList<string> Errors
        {
            get
            {
                lock (_lines)
                {
                    return [.. _errors];
                }
            }
        }

        /// <summary>
        /// Whether an error line is that of a code that was cancelled in its handler (PipelineStackItem.cs:85-87), see FZ3
        /// </summary>
        public static bool IsStageCancellation(string line) => line.Contains(": Failed to process code in stage ", StringComparison.Ordinal) &&
            (line.Contains("(TaskCanceledException:", StringComparison.Ordinal) || line.Contains("(OperationCanceledException:", StringComparison.Ordinal));

        /// <summary>
        /// Whether an error line is that of a code of a macro whose stack level has gone, e.g. after a pause popped the macro of the job file or after a
        /// link reset (PipelineBase.cs:232-245), see FZ3
        /// </summary>
        public static bool IsOrphanedMacroCode(string line) => line.Contains(": Failed to find corresponding state for code ", StringComparison.Ordinal);

        /// <summary>
        /// Message template of the last end of a job that JobProcessor logged (JobProcessor.cs:846-858)
        /// </summary>
        public string? LastJobEnd
        {
            get
            {
                lock (_lines)
                {
                    return _lastJobEnd;
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose() { }

        private sealed class Logger(RunLog log, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= (log.IsDebug ? LogLevel.Debug : LogLevel.Information);

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel))
                {
                    return;
                }
                string line = $"[{logLevel}] {category}: {formatter(state, exception)}" + ((exception is null) ? string.Empty : $" ({exception.GetType().Name}: {exception.Message})");
                if (log.IsDebug)
                {
                    lock (log._lines)
                    {
                        log._debugLines.Add($"{log._clock.ElapsedMilliseconds,6} ms {line}");
                    }
                }
                if (logLevel < LogLevel.Information)
                {
                    return;
                }
                string? template = (state as IReadOnlyList<KeyValuePair<string, object?>>)?.FirstOrDefault(item => item.Key == "{OriginalFormat}").Value as string;
                lock (log._lines)
                {
                    log._lines.Add(line);
                    // Messages of codes, e.g. the refusal of an M25 in a macro, are output by the object model with the level of their type
                    // (ObjectModel.cs:742-770). They are not errors of DSF
                    if (logLevel >= LogLevel.Error && !(category == typeof(DuetControlServer.Model.ObjectModel).FullName && template == "{Message}" && exception is null))
                    {
                        log._errors.Add(line);
                    }
                    if (category == typeof(JobProcessor).FullName && template is "Finished job file" or "Cancelled job file" or "Aborted job file")
                    {
                        log._lastJobEnd = template;
                    }
                }
            }
        }
    }
    #endregion
}
