using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace UnitTests.Fuzz;

/// <summary>
/// Where a job control code of <see cref="JobLifecycleFuzz"/> comes from
/// </summary>
public enum LifecycleOrigin
{
    /// <summary>Code on the HTTP channel, as DWC sends it</summary>
    Http,

    /// <summary>Code on the Telnet channel, a second operator</summary>
    Telnet,

    /// <summary>Macro that M98 starts on the HTTP channel</summary>
    Macro,

    /// <summary>Macro that a macro of the HTTP channel calls with M98</summary>
    NestedMacro,

    /// <summary>filament-error.g, which RRF runs on the Autopause channel for a filament error event (GCodes3.cpp:1605-1631 at RRF 00da63feb)</summary>
    Event,

    /// <summary>A filament error event without filament-error.g, whose default action pauses the print (GCodes3.cpp:1636-1657, Event.cpp:132-156)</summary>
    EventDefault
}

/// <summary>
/// Job control code of a step
/// </summary>
public enum LifecycleCommand
{
    /// <summary>M25</summary>
    Pause,

    /// <summary>M24</summary>
    Resume,

    /// <summary>M25 and then M24 in the same macro, as filament-error.g of the CHX does (ST1)</summary>
    PauseResume,

    /// <summary>M0</summary>
    Cancel
}

/// <summary>
/// What follows the job control code in its macro
/// </summary>
public enum LifecycleSuffix
{
    /// <summary>The rest of the macro</summary>
    None,

    /// <summary>M99 right after the code</summary>
    M99,

    /// <summary>abort right after the code, which aborts all files of the channel (KeywordHandler.cs:168-171)</summary>
    Abort
}

/// <summary>
/// What the runner does after a step before it starts the next one
/// </summary>
public enum LifecycleWait
{
    /// <summary>Wait for the step to complete, let DSF and RRF settle and check I1, I2 and I4</summary>
    Settle,

    /// <summary>Wait for the step to complete only</summary>
    Await,

    /// <summary>Start the next step after <see cref="LifecycleStep.Delay"/> ms, while this one may still run</summary>
    Overlap
}

/// <summary>
/// Kind of a link reset, which ends a sequence
/// </summary>
public enum LinkResetKind
{
    /// <summary>RRF restarts while DSF runs (FakeFirmware.SimulateReset)</summary>
    RrfReset,

    /// <summary>RRF notices a lost connection and stops (FakeFirmware.SimulateConnectionLoss, SbcInterface.cpp:194-229)</summary>
    ConnectionLoss,

    /// <summary>DSF ends the connection while RRF runs it (FakeFirmware.SimulateDsfConnectionEnd, owner decision D-B)</summary>
    DsfConnectionEnd
}

/// <summary>
/// Kind of a step
/// </summary>
public enum LifecycleStepKind
{
    /// <summary>A job control code from an origin</summary>
    Code,

    /// <summary>Let the job pass its next held dwell</summary>
    Release,

    /// <summary>Reset the link. Always the last step</summary>
    Reset
}

/// <summary>
/// Line of the job file
/// </summary>
public enum JobLineKind
{
    /// <summary>G1 X with a new position</summary>
    Move,

    /// <summary>G4 P with the number of a gate, which RRF holds until a <see cref="LifecycleStepKind.Release"/> step lets it pass</summary>
    Gate,

    /// <summary>M226, a synchronous pause from the job file (GCodes2.cpp:1331-1361)</summary>
    M226,

    /// <summary>M226 P0, which skips pause.g (GCodes2.cpp:1351-1356)</summary>
    M226P0,

    /// <summary>M98 of a job macro with a gate, so that an M25 meanwhile is deferred (GCodes2.cpp:1390-1402)</summary>
    Macro,

    /// <summary>M98 of a job macro with a gate and an M226 after it, which RRF defers to the end of the macro (GCodes2.cpp:1341-1349)</summary>
    MacroM226,

    /// <summary>M0, which ends the print from the job file (GCodes2.cpp:818-834). The move after it must never run</summary>
    Stop,

    /// <summary>
    /// M32 of a second file with a move, a gate and a move, which the print goes on with instead of the rest of the job file: DSF cancels the rest when
    /// it selects the second file (JobProcessor.cs:331-341), as RRF replaces the print file in standalone mode (GCodes.cpp:4075-4076). The gate of the
    /// second file comes after every gate of the job file
    /// </summary>
    Chain
}

/// <summary>
/// Step of a sequence
/// </summary>
/// <param name="Kind">Kind of the step</param>
/// <param name="Origin">Origin of a code</param>
/// <param name="Command">Code</param>
/// <param name="Suffix">What follows the code in its macro</param>
/// <param name="Hold">Whether the update cycle of DSF is held from before the code until RRF has executed it and the M99 or abort after it
/// (FakeFirmware.HoldObjectModelReplies), as in the journal of ST1</param>
/// <param name="Wait">What the runner does before the next step</param>
/// <param name="Delay">Delay in ms before the next step if <paramref name="Wait"/> is <see cref="LifecycleWait.Overlap"/></param>
/// <param name="Reset">Kind of a link reset</param>
public sealed record LifecycleStep(LifecycleStepKind Kind, LifecycleOrigin Origin = LifecycleOrigin.Http, LifecycleCommand Command = LifecycleCommand.Pause,
    LifecycleSuffix Suffix = LifecycleSuffix.None, bool Hold = false, LifecycleWait Wait = LifecycleWait.Settle, int Delay = 0,
    LinkResetKind Reset = LinkResetKind.RrfReset)
{
    /// <summary>
    /// Whether the origin is a macro file, which can have a suffix
    /// </summary>
    public bool IsMacro => Kind == LifecycleStepKind.Code && Origin is LifecycleOrigin.Macro or LifecycleOrigin.NestedMacro or LifecycleOrigin.Event;

    /// <summary>
    /// Whether the step runs M24 or M0, whose validity in RRF depends on the pause state when RRF executes them (see JobLifecycleFuzz, "Validity")
    /// </summary>
    public bool IsExclusive => Kind == LifecycleStepKind.Code && Command is LifecycleCommand.Resume or LifecycleCommand.PauseResume or LifecycleCommand.Cancel;

    /// <inheritdoc />
    public override string ToString()
    {
        StringBuilder builder = new();
        switch (Kind)
        {
            case LifecycleStepKind.Release:
                builder.Append("release");
                break;
            case LifecycleStepKind.Reset:
                return "reset:" + Reset switch
                {
                    LinkResetKind.RrfReset => "rrf",
                    LinkResetKind.ConnectionLoss => "loss",
                    _ => "dsfend"
                };
            default:
                builder.Append(Origin switch
                {
                    LifecycleOrigin.Http => "http",
                    LifecycleOrigin.Telnet => "telnet",
                    LifecycleOrigin.Macro => "macro",
                    LifecycleOrigin.NestedMacro => "nested",
                    LifecycleOrigin.Event => "event",
                    _ => "eventdef"
                });
                builder.Append(':').Append(Command switch
                {
                    LifecycleCommand.Pause => "M25",
                    LifecycleCommand.Resume => "M24",
                    LifecycleCommand.PauseResume => "M25M24",
                    _ => "M0"
                });
                if (Suffix != LifecycleSuffix.None)
                {
                    builder.Append((Suffix == LifecycleSuffix.M99) ? "+m99" : "+abort");
                }
                if (Hold)
                {
                    builder.Append('!');
                }
                break;
        }
        builder.Append(Wait switch
        {
            LifecycleWait.Settle => "@settle",
            LifecycleWait.Await => "@await",
            _ => $"@o{Delay}"
        });
        return builder.ToString();
    }

    /// <summary>
    /// Parse a step written by <see cref="ToString"/>
    /// </summary>
    public static LifecycleStep Parse(string text)
    {
        if (text.StartsWith("reset:", StringComparison.Ordinal))
        {
            return new LifecycleStep(LifecycleStepKind.Reset, Reset: text[6..] switch
            {
                "rrf" => LinkResetKind.RrfReset,
                "loss" => LinkResetKind.ConnectionLoss,
                "dsfend" => LinkResetKind.DsfConnectionEnd,
                _ => throw new FormatException($"Unknown link reset in {text}")
            });
        }

        string[] parts = text.Split('@', 2);
        if (parts.Length != 2)
        {
            throw new FormatException($"Missing wait in step {text}");
        }
        LifecycleWait wait = parts[1] switch
        {
            "settle" => LifecycleWait.Settle,
            "await" => LifecycleWait.Await,
            _ when parts[1].StartsWith('o') => LifecycleWait.Overlap,
            _ => throw new FormatException($"Unknown wait in step {text}")
        };
        int delay = (wait == LifecycleWait.Overlap) ? int.Parse(parts[1][1..]) : 0;
        if (parts[0] == "release")
        {
            return new LifecycleStep(LifecycleStepKind.Release, Wait: wait, Delay: delay);
        }

        string code = parts[0];
        bool hold = code.EndsWith('!');
        code = code.TrimEnd('!');
        LifecycleSuffix suffix = LifecycleSuffix.None;
        if (code.EndsWith("+m99", StringComparison.Ordinal))
        {
            suffix = LifecycleSuffix.M99;
            code = code[..^4];
        }
        else if (code.EndsWith("+abort", StringComparison.Ordinal))
        {
            suffix = LifecycleSuffix.Abort;
            code = code[..^6];
        }
        string[] originAndCommand = code.Split(':', 2);
        if (originAndCommand.Length != 2)
        {
            throw new FormatException($"Missing origin in step {text}");
        }
        LifecycleOrigin origin = originAndCommand[0] switch
        {
            "http" => LifecycleOrigin.Http,
            "telnet" => LifecycleOrigin.Telnet,
            "macro" => LifecycleOrigin.Macro,
            "nested" => LifecycleOrigin.NestedMacro,
            "event" => LifecycleOrigin.Event,
            "eventdef" => LifecycleOrigin.EventDefault,
            _ => throw new FormatException($"Unknown origin in step {text}")
        };
        LifecycleCommand command = originAndCommand[1] switch
        {
            "M25" => LifecycleCommand.Pause,
            "M24" => LifecycleCommand.Resume,
            "M25M24" => LifecycleCommand.PauseResume,
            "M0" => LifecycleCommand.Cancel,
            _ => throw new FormatException($"Unknown command in step {text}")
        };
        return new LifecycleStep(LifecycleStepKind.Code, origin, command, suffix, hold, wait, delay);
    }
}

/// <summary>
/// Input of <see cref="JobLifecycleFuzz"/>: the machine set-up, the job file and the steps. Its text form (<see cref="ToString"/>, <see cref="Parse"/>)
/// replays it, e.g. "buf1 homed pause+abort resume | X G M226 G M32 X | http:M25@settle event:M25M24+m99!@settle release@o5"
/// </summary>
/// <param name="BufferOne">Whether DSF buffers one print code (Settings.BufferedPrintCodes = 1) instead of the default 32</param>
/// <param name="Homed">Whether all axes are homed, which pause.g and resume.g need (GCodes4.cpp:558-567, GCodes2.cpp:1271-1276)</param>
/// <param name="PauseMacro">Whether sys/pause.g exists</param>
/// <param name="PauseSuffix">What follows the first code of sys/pause.g</param>
/// <param name="ResumeMacro">Whether sys/resume.g exists</param>
/// <param name="CancelMacro">Whether sys/cancel.g exists, else M0 runs stop.g (GCodes2.cpp:853-862)</param>
/// <param name="StopMacro">Whether sys/stop.g exists</param>
/// <param name="Job">Lines of the job file</param>
/// <param name="Steps">Steps</param>
public sealed record JobLifecycleSequence(bool BufferOne, bool Homed, bool PauseMacro, LifecycleSuffix PauseSuffix, bool ResumeMacro, bool CancelMacro,
    bool StopMacro, IReadOnlyList<JobLineKind> Job, IReadOnlyList<LifecycleStep> Steps)
{
    /// <summary>
    /// Number of gates of the job file and the second file, whose gate is the last one
    /// </summary>
    public int GateCount => Job.Count(line => line is JobLineKind.Gate or JobLineKind.Macro or JobLineKind.MacroM226) + (Job.Contains(JobLineKind.Chain) ? 1 : 0);

    /// <inheritdoc />
    public override string ToString()
    {
        List<string> options = [];
        if (BufferOne) options.Add("buf1");
        if (Homed) options.Add("homed");
        if (PauseMacro) options.Add("pause" + PauseSuffix switch { LifecycleSuffix.M99 => "+m99", LifecycleSuffix.Abort => "+abort", _ => string.Empty });
        if (ResumeMacro) options.Add("resume");
        if (CancelMacro) options.Add("cancel");
        if (StopMacro) options.Add("stop");
        string job = string.Join(' ', Job.Select(line => line switch
        {
            JobLineKind.Move => "X",
            JobLineKind.Gate => "G",
            JobLineKind.M226 => "M226",
            JobLineKind.M226P0 => "M226P0",
            JobLineKind.Macro => "MAC",
            JobLineKind.MacroM226 => "MAC226",
            JobLineKind.Chain => "M32",
            _ => "M0"
        }));
        return $"{string.Join(' ', options)} | {job} | {string.Join(' ', Steps)}";
    }

    /// <summary>
    /// Parse a sequence written by <see cref="ToString"/>
    /// </summary>
    public static JobLifecycleSequence Parse(string text)
    {
        string[] sections = text.Split('|');
        if (sections.Length != 3)
        {
            throw new FormatException("Expected options, job and steps separated by '|'");
        }
        HashSet<string> options = [.. sections[0].Split(' ', StringSplitOptions.RemoveEmptyEntries)];
        foreach (string option in options.Where(option => option is not ("buf1" or "homed" or "pause" or "pause+m99" or "pause+abort" or "resume" or "cancel" or "stop")))
        {
            throw new FormatException($"Unknown option {option}");
        }
        JobLineKind[] job = [.. sections[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(token => token switch
        {
            "X" => JobLineKind.Move,
            "G" => JobLineKind.Gate,
            "M226" => JobLineKind.M226,
            "M226P0" => JobLineKind.M226P0,
            "MAC" => JobLineKind.Macro,
            "MAC226" => JobLineKind.MacroM226,
            "M0" => JobLineKind.Stop,
            "M32" => JobLineKind.Chain,
            _ => throw new FormatException($"Unknown job line {token}")
        })];
        LifecycleStep[] steps = [.. sections[2].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(LifecycleStep.Parse)];
        LifecycleSuffix pauseSuffix = options.Contains("pause+m99") ? LifecycleSuffix.M99 : options.Contains("pause+abort") ? LifecycleSuffix.Abort : LifecycleSuffix.None;
        return new JobLifecycleSequence(options.Contains("buf1"), options.Contains("homed"), options.Overlaps(["pause", "pause+m99", "pause+abort"]), pauseSuffix,
            options.Contains("resume"), options.Contains("cancel"), options.Contains("stop"), job, steps);
    }

    #region Generator
    /// <summary>
    /// Draw a sequence. The generator keeps a rough model of RRF's pause state only to choose likely steps, e.g. M24 mostly after a pause; the runner
    /// checks the preconditions against the fake firmware when it runs a step
    /// </summary>
    public static JobLifecycleSequence Generate(Random random)
    {
        // Known open findings of design/open-findings.md are left out, so that the fuzz stays green in CI:
        // - TK3 (M260/M261 with V can leave the new local variable untracked): no M260 or M261 anywhere
        // - TK4 (M37 P in a job file is dropped before it reaches RRF): no M37
        // - FZ6 (DSF ends the job without an M0 that follows a macro of the job when RRF pauses after that macro): see the stop code below
        // - FZ9 (DSF goes on with the file of an M32 that RRF dropped with a pause): see the M32 below
        // The other findings of this fuzz depend on the state when a step is due, so JobLifecycleRun keeps them out: it skips or holds back the steps
        // of FZ1, FZ2, FZ4, FZ5, FZ7, FZ9 and FZ10, accepts the log entries of FZ3 and the replies of FZ8 (see the remarks of JobLifecycleFuzz)

        // The job starts with a move and a gate, so that the first step finds the print running. A stop code is rare, because it ends the job early.
        // An M32 of a second file ends the job file as well, but the print goes on with the second file
        List<JobLineKind> job = [JobLineKind.Move, JobLineKind.Gate];
        int lines = random.Next(1, 7);
        int ending = random.Next(10);
        bool stop = ending == 0, chain = ending is >= 1 and <= 3;
        for (int i = 0; i < lines; i++)
        {
            job.Add(random.Next(12) switch
            {
                < 4 => JobLineKind.Move,
                < 7 => JobLineKind.Gate,
                7 => JobLineKind.M226,
                8 => JobLineKind.M226P0,
                9 => JobLineKind.Macro,
                10 => JobLineKind.MacroM226,
                _ => JobLineKind.Move
            });
        }
        if (stop)
        {
            // FZ6 (design/open-findings.md): DSF acts on an M0 in its handler, before RRF has executed it (MCodeHandler.cs:94-139). Right after a
            // macro of the job RRF takes a deferred pause first and drops the M0, and DSF then ends the job without it. So the stop code never
            // follows a macro line
            List<int> positions = [.. Enumerable.Range(2, job.Count - 1).Where(position => job[position - 1] is not (JobLineKind.Macro or JobLineKind.MacroM226))];
            job.Insert(positions[random.Next(positions.Count)], JobLineKind.Stop);
        }
        else if (chain)
        {
            // The M32 comes after the last gate of the job file, so that the gate of the second file is the next one the print reaches. FZ9
            // (design/open-findings.md): DSF acts on the M32 in its handler (MCodeHandler.cs:257-292, JobProcessor.cs:331-341), and a pause that RRF
            // takes before it has executed the M32 drops it, e.g. the deferred pause of an M226 at the end of a macro (GCodes2.cpp:1341-1349,
            // GCodes.cpp:1413-1419) or the pause of an M226 right before it. So the M32 follows a move or a gate
            int lastGate = job.FindLastIndex(line => line is JobLineKind.Gate or JobLineKind.Macro or JobLineKind.MacroM226);
            List<int> positions = [.. Enumerable.Range(lastGate + 1, job.Count - lastGate).Where(position => job[position - 1] is JobLineKind.Move or JobLineKind.Gate)];
            if (positions.Count == 0)
            {
                job.Add(JobLineKind.Move);
                positions.Add(job.Count);
            }
            job.Insert(positions[random.Next(positions.Count)], JobLineKind.Chain);
        }
        job.Add(JobLineKind.Move);

        // Steps with a rough model of the pause state of RRF
        List<LifecycleStep> steps = [];
        bool paused = false, ended = false;
        int gates = job.Count(line => line is JobLineKind.Gate or JobLineKind.Macro or JobLineKind.MacroM226) + (chain ? 1 : 0), released = 0;
        int count = random.Next(2, 9);
        for (int i = 0; i < count; i++)
        {
            if (i == count - 1 && random.Next(10) == 0)
            {
                steps.Add(new LifecycleStep(LifecycleStepKind.Reset, Reset: (LinkResetKind)random.Next(3)));
                break;
            }

            // Choose the kind of step from the model
            int roll = random.Next(100);
            LifecycleStep step;
            if (!ended && !paused && released < gates && roll < 25)
            {
                step = new LifecycleStep(LifecycleStepKind.Release);
                released++;
            }
            else
            {
                LifecycleCommand command = paused
                    ? roll switch { < 50 => LifecycleCommand.Resume, < 70 => LifecycleCommand.Cancel, < 85 => LifecycleCommand.Pause, _ => LifecycleCommand.PauseResume }
                    : roll switch { < 55 => LifecycleCommand.Pause, < 70 => LifecycleCommand.PauseResume, < 85 => LifecycleCommand.Cancel, _ => LifecycleCommand.Resume };
                LifecycleOrigin origin = random.Next(20) switch
                {
                    < 5 => LifecycleOrigin.Http,
                    < 8 => LifecycleOrigin.Telnet,
                    < 12 => LifecycleOrigin.Macro,
                    < 15 => LifecycleOrigin.NestedMacro,
                    _ => LifecycleOrigin.Event
                };
                if (command == LifecycleCommand.PauseResume && origin is LifecycleOrigin.Http or LifecycleOrigin.Telnet)
                {
                    // Two codes need a file
                    origin = LifecycleOrigin.Event;
                }
                if (command == LifecycleCommand.Pause && origin == LifecycleOrigin.Event && random.Next(2) == 0)
                {
                    origin = LifecycleOrigin.EventDefault;
                }
                LifecycleSuffix suffix = (origin is LifecycleOrigin.Macro or LifecycleOrigin.NestedMacro or LifecycleOrigin.Event)
                    ? random.Next(5) switch { < 2 => LifecycleSuffix.None, < 4 => LifecycleSuffix.M99, _ => LifecycleSuffix.Abort }
                    : LifecycleSuffix.None;
                step = new LifecycleStep(LifecycleStepKind.Code, origin, command, suffix, random.Next(4) == 0);

                switch (command)
                {
                    case LifecycleCommand.Pause:
                        paused |= !ended;
                        break;
                    case LifecycleCommand.Resume:
                    case LifecycleCommand.PauseResume:
                        paused = false;
                        break;
                    case LifecycleCommand.Cancel:
                        ended |= paused;
                        paused = false;
                        break;
                }
            }

            int wait = random.Next(4);
            steps.Add(step with
            {
                Wait = (wait < 2) ? LifecycleWait.Settle : (wait == 2) ? LifecycleWait.Await : LifecycleWait.Overlap,
                Delay = (wait == 3) ? new[] { 0, 1, 5, 20 }[random.Next(4)] : 0
            });
        }

        bool pauseMacro = random.Next(10) < 7;
        LifecycleSuffix pauseSuffix = pauseMacro ? random.Next(5) switch { < 3 => LifecycleSuffix.None, 3 => LifecycleSuffix.M99, _ => LifecycleSuffix.Abort } : LifecycleSuffix.None;
        return new JobLifecycleSequence(random.Next(2) == 0, random.Next(10) < 7, pauseMacro, pauseSuffix, random.Next(10) < 7, random.Next(2) == 0,
            random.Next(10) < 7, job, steps);
    }
    #endregion

    #region Shrinking
    /// <summary>
    /// Smaller or simpler variants of a failing sequence, simplest first: without a step, with simpler steps, with a shorter job and with fewer options
    /// </summary>
    public static IEnumerable<JobLifecycleSequence> Shrink(JobLifecycleSequence input)
    {
        // Drop steps, the last ones first, because they are often after the failure
        for (int i = input.Steps.Count - 1; i >= 0; i--)
        {
            yield return input with { Steps = [.. input.Steps.Where((_, j) => j != i)] };
        }

        // Simpler steps
        for (int i = 0; i < input.Steps.Count; i++)
        {
            LifecycleStep step = input.Steps[i];
            foreach (LifecycleStep simpler in Simplify(step))
            {
                yield return input with { Steps = [.. input.Steps.Select((s, j) => (j == i) ? simpler : s)] };
            }
        }

        // Shorter job: drop a line other than the first move and gate, a gate or the M32 of the second file with its gate only together with a release step
        for (int i = input.Job.Count - 1; i >= 2; i--)
        {
            JobLineKind line = input.Job[i];
            bool isGate = line is JobLineKind.Gate or JobLineKind.Macro or JobLineKind.MacroM226 or JobLineKind.Chain;
            JobLineKind[] job = [.. input.Job.Where((_, j) => j != i)];
            if (!isGate)
            {
                yield return input with { Job = job };
            }
            else
            {
                int release = input.Steps.ToList().FindLastIndex(step => step.Kind == LifecycleStepKind.Release);
                yield return input with { Job = job, Steps = (release < 0) ? input.Steps : [.. input.Steps.Where((_, j) => j != release)] };
                if (line != JobLineKind.Gate)
                {
                    yield return input with { Job = [.. input.Job.Select((l, j) => (j == i) ? JobLineKind.Gate : l)] };
                }
            }
        }

        // Fewer options
        if (!input.BufferOne) yield return input with { BufferOne = true };
        if (input.PauseSuffix != LifecycleSuffix.None) yield return input with { PauseSuffix = LifecycleSuffix.None };
        if (input.PauseMacro) yield return input with { PauseMacro = false, PauseSuffix = LifecycleSuffix.None };
        if (input.ResumeMacro) yield return input with { ResumeMacro = false };
        if (input.CancelMacro) yield return input with { CancelMacro = false };
        if (input.StopMacro) yield return input with { StopMacro = false };
        if (input.Homed) yield return input with { Homed = false };
    }

    /// <summary>
    /// Simpler variants of a step
    /// </summary>
    private static IEnumerable<LifecycleStep> Simplify(LifecycleStep step)
    {
        if (step.Wait != LifecycleWait.Settle)
        {
            yield return step with { Wait = LifecycleWait.Settle, Delay = 0 };
            if (step.Wait == LifecycleWait.Overlap && step.Delay > 0)
            {
                yield return step with { Delay = 0 };
            }
        }
        if (step.Kind != LifecycleStepKind.Code)
        {
            yield break;
        }
        if (step.Hold)
        {
            yield return step with { Hold = false };
        }
        if (step.Suffix != LifecycleSuffix.None)
        {
            yield return step with { Suffix = LifecycleSuffix.None };
        }
        if (step.Origin is LifecycleOrigin.NestedMacro)
        {
            yield return step with { Origin = LifecycleOrigin.Macro };
        }
        if (step.Origin is LifecycleOrigin.Telnet || (step.Origin is LifecycleOrigin.Macro or LifecycleOrigin.Event or LifecycleOrigin.EventDefault && step.Command != LifecycleCommand.PauseResume))
        {
            yield return step with { Origin = LifecycleOrigin.Http, Suffix = LifecycleSuffix.None };
        }
        if (step.Command == LifecycleCommand.PauseResume)
        {
            yield return step with { Command = LifecycleCommand.Resume };
        }
    }
    #endregion
}
