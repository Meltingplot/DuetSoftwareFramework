using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer.Files;
using DuetControlServer.Link.Channel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UnitTests.FakeFirmware;
using UnitTests.IPC;
using LinkChannelProcessor = DuetControlServer.Link.Channel.Processor;
using SbcRequest = DuetControlServer.Link.Protocol.SbcRequests.Request;

namespace UnitTests.Chx;

/// <summary>
/// Class of a file in the macro smoke run
/// </summary>
public enum ChxSmokeClass
{
    /// <summary>
    /// DSF ran the file and ended clean: no crash, no hang, every channel free, no unexpected exception (I4, I5). The macro itself may have ended
    /// with an error, see <see cref="ChxSmokeResult.Outcome"/>
    /// </summary>
    Passed,

    /// <summary>
    /// The file reached a construct or code that the fake firmware cannot do, so the run does not stand for the printer
    /// </summary>
    FakeGap,

    /// <summary>
    /// The file waits for a state that the fake firmware does not produce, e.g. a loop on a sensor, and runs into the deadline
    /// </summary>
    ChxWaits,

    /// <summary>
    /// DSF broke an invariant (I4, I5), crashed, logged an unexpected exception or stopped making progress
    /// </summary>
    DsfFailure
}

/// <summary>
/// Result of one file of the macro smoke run
/// </summary>
/// <param name="File">File relative to the configuration</param>
/// <param name="Kind">Kind of start, see <see cref="ChxMacroStart.Kind"/></param>
/// <param name="Class">Class</param>
/// <param name="Reasons">Why, sorted and without run-dependent parts, empty for <see cref="ChxSmokeClass.Passed"/></param>
/// <param name="Outcome">Reply of the start code and the first error the run logged</param>
/// <param name="FirstError">First error that DSF logged, usually a macro line that failed, or empty</param>
/// <param name="Details">Diagnostics of a failure or a wait</param>
/// <param name="Notes">Observations that do not decide the class and vary between runs, e.g. a late variable deletion (MS2) while the caller had no such names</param>
/// <param name="Duration">Run time</param>
public sealed record ChxSmokeResult(string File, string Kind, ChxSmokeClass Class, IReadOnlyList<string> Reasons, string Outcome, string FirstError, string Details, IReadOnlyList<string> Notes, TimeSpan Duration)
{
    /// <summary>
    /// Line of the expectation list: file, class, reasons and, unless DSF failed, the first error, so that a macro that stops earlier or later than
    /// before shows up too. After a DSF failure the first error depends on the timing of the failure. A run that stopped the machine is marked: nothing
    /// after the emergency stop has run
    /// </summary>
    public string ExpectationLine => string.Join(" | ", new[] { File, Class.ToString() }.Concat(Reasons)
        .Concat((FirstError.Length > 0 && Class is ChxSmokeClass.Passed or ChxSmokeClass.FakeGap) ? ["first error: " + FirstError] : []).Concat(EmergencyStop ? ["emergency stop"] : []));

    /// <summary>
    /// Whether the run ended in an emergency stop (M112)
    /// </summary>
    public bool EmergencyStop { get; init; }
}

/// <summary>
/// One run of the macro smoke: the host, the fake firmware and helpers for the starts in <see cref="ChxMacroStart"/>
/// </summary>
public sealed class ChxSmokeRun
{
    internal ChxSmokeRun(FakeFirmwareHost host, CancellationToken token)
    {
        Host = host;
        Token = token;
    }

    /// <summary>
    /// Host with DSF and the fake firmware
    /// </summary>
    public FakeFirmwareHost Host { get; }

    /// <summary>
    /// Fake firmware
    /// </summary>
    public FakeFirmware.FakeFirmware Firmware => Host.Firmware;

    /// <summary>
    /// Cancelled at the deadline of the run
    /// </summary>
    public CancellationToken Token { get; }

    /// <summary>
    /// Job file of a print start, relative to the gcodes directory
    /// </summary>
    public string? JobFile { get; set; }

    /// <summary>
    /// Whether the start leaves the job paused
    /// </summary>
    public bool JobPaused { get; set; }

    /// <summary>
    /// Whether no job is selected in DSF and none is printing in RRF
    /// </summary>
    public bool JobEnded => !Host.Services.GetRequiredService<JobProcessor>().IsFileSelected && !Firmware.IsPrinting;

    /// <summary>
    /// Notes of the runner about codes whose RRF behaviour the fake firmware does not have
    /// </summary>
    internal List<string> Gaps { get; } = [];

    /// <summary>
    /// Step of the start the run is in, named in the outcome when the deadline passes
    /// </summary>
    public string Step { get; private set; } = "start";

    /// <summary>
    /// Run a code like a client does and wait for its reply
    /// </summary>
    public async Task<string> CodeAsync(string code, CodeChannel channel = CodeChannel.HTTP)
    {
        Step = $"{code} on {channel}";
        string reply = await Host.StartCode(code, channel).WaitAsync(Token);
        lock (Replies)
        {
            Replies.Add($"{code} on {channel}: {reply.Trim()}");
        }
        return reply;
    }

    /// <summary>
    /// Replies to the codes of the start, shown in the details of a run that is not passed
    /// </summary>
    internal List<string> Replies { get; } = [];

    /// <summary>
    /// Wait until a condition is met or the deadline has passed
    /// </summary>
    public async Task WaitForAsync(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string what = "")
    {
        Step = "waiting for " + what;
        while (!condition())
        {
            await Task.Delay(20, Token);
        }
    }

    /// <summary>
    /// Wait until the fake firmware has asked DSF for a macro file
    /// </summary>
    public Task WaitForMacroRequestAsync(string fileName) => WaitForAsync(() => Firmware.GetSentPackets().Any(packet =>
        packet.Request == DuetControlServer.Link.Protocol.FirmwareRequests.Request.ExecuteMacro && Path.GetFileName(packet.Text) == fileName), $"the request of {fileName}");

    /// <summary>
    /// Wait until the fake firmware has nothing to do on one or all channels, no event and no trigger
    /// </summary>
    public Task WaitForFirmwareIdleAsync(CodeChannel? channel = null) => WaitForAsync(() =>
        (channel is null) ? Inputs.ValidChannels.All(Firmware.IsIdle) && Firmware.QueuedEventCount == 0 && Firmware.TriggersPending == 0 : Firmware.IsIdle(channel.Value),
        $"the firmware to be idle on {channel?.ToString() ?? "all channels"}");

    /// <summary>
    /// Wait until DSF has no macro open on any channel
    /// </summary>
    public Task WaitForDsfIdleAsync() => WaitForAsync(() => ChxMacroSmokeRunner.OpenMacros(Host).Count == 0, "DSF to close all macros");

    /// <summary>
    /// Wait until the job has ended in DSF and RRF
    /// </summary>
    public Task WaitForJobEndAsync() => WaitForAsync(() => JobEnded, "the end of the job");
}

/// <summary>
/// Runner of the macro smoke run U10 of design/job-path-regression-plan.md: one file of the pinned chx350-config against a new host with the fake
/// firmware, started from the object model of the lab printer, started the way the printer starts it (<see cref="ChxMacroStart"/>), with message boxes
/// answered like DWC (<see cref="FakeFirmwareHost.AnswerMessageBoxes"/>) and a deadline. Only DSF is checked, not the logic of the CHX
/// </summary>
/// <remarks>
/// <para>
/// Every run has its own host, so a file cannot leave state behind for the next one: the virtual SD card is a fresh copy of the deployed configuration
/// (<see cref="ChxConfig.Deploy"/>) without the machine-owned directory sys/generated, as on a fresh card (DSF creates it with the first echo > into
/// it, KeywordHandler.cs:143-146), and the fake firmware loads the model again. The lab printer has that directory, its snapshot holds
/// operating_time_base from sys/generated/operating-time.g (globals.g:571-572). The files in it are not part of the snapshot, so the macros that load
/// the probe calibration (z-probe/standard-mode.g:15, touch-mode.g:7) stop there with "not found", which the expectation list shows as their first
/// error. A file in the missing directory is not found like a missing file (MS1 in design/open-findings.md).
/// </para>
/// <para>
/// The fake firmware emulates printing and the machine (<see cref="FakeFirmware.FakeFirmware.EmulatePrinting"/>,
/// <see cref="FakeFirmware.FakeFirmware.EmulateMachine"/>). The runner adds what RRF does for the codes that run macros and that the fake has no
/// emulation of: G28 homes with the homing files (<see cref="FakeReply.Home"/>), G29 without S runs mesh.g (GCodes2.cpp:447), G32 runs bed.g
/// (GCodes2.cpp:547), M240 runs M240.g (TryMacroFile, GCodes2.cpp:4934-4940), and the 24 V rail of the CHX that M80 and M81 switch. M701 and M702 are emulated by the fake (FakeGCodesFilament.cs).
/// </para>
/// <para>
/// Classes, the first that applies:
/// <list type="number">
/// <item>DSF failure: I4 or I5 broken although the firmware made progress, a DSF service ended, DSF asked to stop, an exception other than a G-code
/// error (CodeParserException, how DSF reports a failing macro line) or a cancellation (I4) at level Warning or above, variables deleted after their
/// macro ended early while the caller held a variable of the same name (MS2, <see cref="LateVariableDeletions"/>), or no progress on an
/// open channel at the deadline.</item>
/// <item>Fake gap: the fake firmware reported a code or construct it does not emulate (GetUnemulated, replies starting with "FakeFirmware: "), the
/// answerer met a box DWC cannot answer, or the runner noted a code above.</item>
/// <item>CHX waits: at the deadline a channel still runs the file and codes still flow, e.g. a loop on a sensor; the reason names the loop.</item>
/// <item>Passed.</item>
/// </list>
/// </para>
/// </remarks>
public static class ChxMacroSmokeRunner
{
    /// <summary>
    /// Directories of the configuration whose files run. The filament profiles are left out: their config.g runs from tpost0.g (M703 of the loaded
    /// profile), their load.g and unload.g need M701 and M702, which the fake does not emulate, and the library they call runs on its own
    /// </summary>
    public static readonly string[] Directories = ["sys", "macros"];

    /// <summary>
    /// Default deadline of a run
    /// </summary>
    public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Time without progress after which an open channel counts as stuck
    /// </summary>
    private static readonly TimeSpan ProgressWindow = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Files of the smoke run
    /// </summary>
    public static IReadOnlyList<string> Files() => ChxConfig.TextFiles(Directories);

    /// <summary>
    /// Deploy the configuration once for all runs
    /// </summary>
    /// <param name="directory">Empty directory</param>
    public static void Deploy(string directory) => ChxConfig.Deploy(directory);

    /// <summary>
    /// Run one file against a new host
    /// </summary>
    /// <param name="deployed">Directory with the deployed configuration, see <see cref="Deploy"/></param>
    /// <param name="file">File relative to the configuration</param>
    /// <param name="deadline">Deadline of the run</param>
    /// <param name="log">Optional writer for the DSF log, the packets and codes of the run</param>
    /// <param name="changeModel">Optional change of the object model the run starts from</param>
    /// <returns>Result</returns>
    public static async Task<ChxSmokeResult> RunAsync(string deployed, string file, TimeSpan deadline, TextWriter? log = null, Action<JsonObject>? changeModel = null)
    {
        ChxMacroStart start = ChxMacroStart.For(file);
        Stopwatch stopwatch = Stopwatch.StartNew();
        JsonObject model = start.Model();
        changeModel?.Invoke(model);

        await using FakeFirmwareHost host = await FakeFirmwareHost.StartAsync(configureFirmware: firmware =>
        {
            firmware.EmulatePrinting = true;
            firmware.LoadObjectModel(model);
            firmware.EmulateMachine = true;
        });
        JobInvariants invariants = JobInvariants.Attach(host);
        IpcLog ipcLog = IpcLog.Attach(host, LogLevel.Information);
        CopyDirectory(deployed, host.BaseDirectory);

        using CancellationTokenSource cts = new(deadline);
        ChxSmokeRun run = new(host, cts.Token);
        AddRrfMacroCodes(run);
        FakeMessageBoxAnswerer answerer = host.AnswerMessageBoxes();
        HashSet<BackgroundService> endedServices = [.. EndedServices(host)];

        // Sample the progress of the firmware: codes and requests of DSF other than object model queries
        List<(TimeSpan Time, int Count)> progress = [];
        Task<string> started = start.RunAsync(run);
        string outcome;
        bool finished;
        while (true)
        {
            progress.Add((stopwatch.Elapsed, ProgressCount(host.Firmware)));
            Task completed = await Task.WhenAny(started, Task.Delay(250));
            if (completed == started)
            {
                break;
            }
        }
        try
        {
            outcome = await started;
            finished = true;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            outcome = "deadline in " + run.Step;
            finished = false;
        }

        // Let DSF and the firmware settle within the rest of the deadline. After a gap of the fake the end state does not stand for the printer,
        // so it gets one second
        TimeSpan left = deadline - stopwatch.Elapsed;
        bool gapSeen = host.Firmware.GetUnemulated().Count > 0 || run.Gaps.Count > 0;
        invariants.Deadline = (finished && !gapSeen && left > TimeSpan.FromSeconds(1)) ? left : TimeSpan.FromSeconds(1);
        IReadOnlyList<JobInvariantViolation> violations = run.JobPaused ? await invariants.CheckEndWithJobPausedAsync()
            : (run.JobFile is not null && ipcLog.Entries.Any(entry => entry.Message == "Finished job file")) ? await invariants.CheckEndAsync(run.JobFile)
            : await invariants.CheckEndAsync(null);
        progress.Add((stopwatch.Elapsed, ProgressCount(host.Firmware)));
        bool stalled = !HasProgress(progress, stopwatch.Elapsed);

        // Collect what went wrong
        IpcLog.Entry[] entries = [.. ipcLog.Entries];
        List<string> dsfFailures = [];
        dsfFailures.AddRange(violations.Where(violation => violation.Invariant == "I4").Select(violation => "I4: " + Normalize(violation.Message)));
        dsfFailures.AddRange(entries.Where(IsUnexpectedException).Select(entry => $"{entry.Exception!.GetType().Name} in {ShortCategory(entry.Category)}: {Normalize(entry.Message)}"));
        dsfFailures.AddRange(EndedServices(host).Where(service => !endedServices.Contains(service)).Select(service => $"service {service.GetType().Name} ended: {service.ExecuteTask?.Exception?.InnerException?.Message}"));
        if (host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested)
        {
            dsfFailures.Add("DSF asked to stop");
        }
        List<(bool Failure, string Text)> lateDeletions = [.. LateVariableDeletions(host.Firmware)];
        dsfFailures.AddRange(lateDeletions.Where(deletion => deletion.Failure).Select(deletion => deletion.Text));

        List<string> gaps = [.. host.Firmware.GetUnemulated().Select(Normalize)];
        gaps.AddRange(host.Firmware.GetSentPackets().Where(packet => packet.Text.Contains(FakeExpressionContext.GapPrefix, StringComparison.Ordinal))
            .Select(packet => Normalize(packet.Text[packet.Text.IndexOf(FakeExpressionContext.GapPrefix, StringComparison.Ordinal)..])));
        gaps.AddRange(run.Gaps);
        if (answerer.Fault is Exception fault)
        {
            gaps.Add("answerer: " + Normalize(fault.Message));
        }
        if (!HasRun(file, entries, host.Firmware))
        {
            gaps.Add("the file did not run");
        }

        // A run that does not end is a wait of the CHX while codes flow, else DSF is stuck, unless a gap of the fake explains it
        List<string> busy = [.. violations.Where(violation => violation.Invariant is "I3" or "I5").Select(violation => violation.Message)];
        string waits = string.Empty;
        if (!finished || busy.Count > 0)
        {
            waits = await DescribeOpenMacrosAsync(host);
            if (stalled && gaps.Count == 0 && host.Firmware.GetMessageBoxes().Count == 0)
            {
                dsfFailures.Add("no progress for " + ProgressWindow.TotalSeconds + " s: " + ((waits.Length > 0) ? waits : Normalize(string.Join("; ", busy))));
            }
        }

        ChxSmokeClass smokeClass;
        List<string> reasons;
        if (dsfFailures.Count > 0)
        {
            smokeClass = ChxSmokeClass.DsfFailure;
            reasons = dsfFailures;
        }
        else if (gaps.Count > 0)
        {
            smokeClass = ChxSmokeClass.FakeGap;
            reasons = gaps;
        }
        else if (!finished || busy.Count > 0)
        {
            smokeClass = ChxSmokeClass.ChxWaits;
            reasons = [(waits.Length > 0) ? "waits in " + waits : "does not end: " + Normalize(string.Join("; ", busy))];
        }
        else
        {
            smokeClass = ChxSmokeClass.Passed;
            reasons = [];
        }

        string firstError = entries.FirstOrDefault(entry => entry.Level >= LogLevel.Error)?.Message ?? string.Empty;
        string details = string.Join(Environment.NewLine, violations.Select(violation => violation.ToString()).Concat(run.Replies.Select(reply => "reply " + Normalize(reply))));
        if (log is not null)
        {
            WriteLog(log, host, entries);
        }
        string[] notes = [.. lateDeletions.Where(deletion => !deletion.Failure).Select(deletion => deletion.Text)];
        return new ChxSmokeResult(file, start.Kind, smokeClass, [.. reasons.Distinct().Order(StringComparer.Ordinal)], Normalize(outcome + " " + firstError).Trim(), Normalize(firstError), details, notes, stopwatch.Elapsed)
        {
            EmergencyStop = host.Firmware.GetReceivedRequests().Any(request => request.Request == SbcRequest.EmergencyStop)
        };
    }

    /// <summary>
    /// Add the RRF behaviour of the codes that run macros and that the fake firmware does not emulate
    /// </summary>
    private static void AddRrfMacroCodes(ChxSmokeRun run)
    {
        FakeFirmware.FakeFirmware firmware = run.Firmware;
        string[] axisLetters = [.. Enumerable.Range(0, firmware.ObjectModel.Get("move.axes")!.AsArray().Count)
            .Where(axis => firmware.ObjectModel.Get($"move.axes[{axis}].visible")?.GetValue<bool>() != false)
            .Select(axis => firmware.ObjectModel.GetString($"move.axes[{axis}].letter")!)];

        // G28: the named axes or all visible ones (GCodes.cpp:3922-3949)
        firmware.OnCode("G28", code =>
        {
            char[] axes = [.. axisLetters.Where(letter => code.HasParameter(letter[0])).Select(letter => letter[0])];
            return FakeReply.Home((axes.Length > 0) ? axes : [.. axisLetters.Select(letter => letter[0])]);
        });

        // G29 without S runs mesh.g (GCodes2.cpp:431-447), the other forms are left to the fake
        firmware.OnCode("G29", code => code.HasParameter('S') ? null : FakeReply.CallMacro("mesh.g"));

        // G32 runs bed.g (GCodes2.cpp:547)
        firmware.OnCode("G32", _ => FakeReply.CallMacro("bed.g"));

        // M240 is no RRF code, so TryMacroFile runs M240.g (GCodes2.cpp:4934-4940, :4955-4973)
        firmware.OnCode("M240", _ => FakeReply.CallMacro("M240.g"));

        // PS_ON (out0) switches the 24 V supply of the CHX, which the mainboard measures as VIN: e-stop.g waits for the rail to go down after M81 and to
        // come up after M80. The levels are the lowest and the present one of the lab printer. All M80 and M81 of the configuration switch at once
        JsonNode on = firmware.ObjectModel.Get("boards[0].vIn.current")!, off = firmware.ObjectModel.Get("boards[0].vIn.min")!;
        firmware.OnCode("M80", _ => SwitchRail(on));
        firmware.OnCode("M81", _ => SwitchRail(off));

        FakeReply? SwitchRail(JsonNode level)
        {
            firmware.ObjectModel.SetLive("boards[0].vIn.current", level.DeepClone());
            return null;
        }
    }

    /// <summary>
    /// Whether DSF started the file: it logs the start of every macro outside the daemon channel (FileFactory.cs:58-65), and the fake firmware's
    /// requests show the macros that RRF asked for
    /// </summary>
    private static bool HasRun(string file, IpcLog.Entry[] entries, FakeFirmware.FakeFirmware firmware) =>
        entries.Any(entry => Regex.Match(entry.Message, "^Starting macro file (.+) on channel ") is { Success: true } match && ToRelative(match.Groups[1].Value) == file) ||
        firmware.GetSentPackets().Any(packet => packet.Request == DuetControlServer.Link.Protocol.FirmwareRequests.Request.ExecuteMacro && ToRelative(packet.Text) == file);

    /// <summary>
    /// Number of codes and requests that DSF sent to the firmware, apart from object model queries
    /// </summary>
    private static int ProgressCount(FakeFirmware.FakeFirmware firmware) => firmware.GetReceivedRequests().Count(request => request.Request != SbcRequest.GetObjectModel);

    /// <summary>
    /// Whether the firmware got codes or requests within the last <see cref="ProgressWindow"/>
    /// </summary>
    private static bool HasProgress(List<(TimeSpan Time, int Count)> samples, TimeSpan now)
    {
        int before = samples.FindLastIndex(sample => sample.Time <= now - ProgressWindow);
        return before < 0 || samples[^1].Count > samples[before].Count;
    }

    /// <summary>
    /// Frame of a channel in <see cref="LateVariableDeletions"/>: the file and the number of live local variables per name
    /// </summary>
    private sealed class VariableFrame(string file)
    {
        public string File { get; } = file;

        public Dictionary<string, int> Live { get; } = [];

        public bool Has(string name) => Live.GetValueOrDefault(name) > 0;
    }

    /// <summary>
    /// Variables of a macro that ended early, see <see cref="LateVariableDeletions"/>
    /// </summary>
    private sealed class EndedMacro(CodeChannel channel, string file, HashSet<string> left, VariableFrame caller, int transfer)
    {
        public CodeChannel Channel { get; } = channel;

        public string File { get; } = file;

        /// <summary>
        /// Variables the macro's frame still held when RRF popped it
        /// </summary>
        public HashSet<string> Left { get; } = left;

        /// <summary>
        /// Variables of the caller with the same names as <see cref="Left"/> when RRF popped the macro's frame
        /// </summary>
        public SortedSet<string> Shared { get; } = new(left.Where(caller.Has), StringComparer.Ordinal);

        /// <summary>
        /// Transfer of the pop
        /// </summary>
        public int Transfer { get; } = transfer;

        /// <summary>
        /// Names of <see cref="Left"/> for which no deletion without a variable has come yet
        /// </summary>
        public HashSet<string> Missing { get; } = new(left, StringComparer.Ordinal);
    }

    /// <summary>
    /// Finding MS2 (design/open-findings.md): when a macro ends early (AbortFile, e.g. M99) after DSF has read it to its end, DSF deletes the
    /// macro's file-level variables only after RRF has popped the macro's frame (CodeFile.cs:421-431, :482, :821-824 against
    /// GCodeBuffer.cpp:1207-1236; the flush of the closed file is resolved by the pop or falls back to the caller's level, Processor.cs:435-438,
    /// :750-762), and RRF deletes them in the frame that is current then, normally the caller's (SbcInterface.cpp:1263-1265,
    /// GCodeBuffer::GetVariables at GCodeBuffer.cpp:1614-1622). Depending on when the flush resolves, they come before the caller's next codes or
    /// together with the caller's own deletions at its end, and some may come after the caller's frame is gone.
    /// <para>
    /// The wire does not say which file a deletion is for, so the check follows the frames of each channel like RRF: ExecuteMacro pushes one,
    /// MacroCompleted and AbortFile pop, SetVariable with create adds a variable to the current frame, a deletion removes one of that name from it.
    /// Packets that the fake sent in a transfer were produced before it processed the requests of that transfer. A deletion that finds no such
    /// variable in the current frame is stray: DSF deletes only variables it created, so it is either a late deletion or the deletion of a
    /// variable that a late deletion took before. A stray goes by name to the macro of the channel that ended early last with a variable of that
    /// name still missing: a macro whose file DSF had not read to its end when RRF popped it gets no late deletions (the closed file is not read
    /// again, CodeFile.cs:398-401) and must not take those of a later one. A macro's variables were deleted late when each of them came as a stray, or was one the caller had at the pop
    /// and the caller failed later with "unknown variable" for it (the late deletion took it before the caller's own end).
    /// </para>
    /// <para>
    /// It is a DSF failure when the caller held a variable of one of these names when the macro's frame was popped: the late deletion then removes
    /// it, or the caller has ended its own variable by chance just before, which depends on when the flush resolves. Without a shared name RRF
    /// finds nothing to delete in the caller's frame (VariableSet::Delete, Variable.cpp:285-306), so it is a note. A later "unknown variable"
    /// reply for a shared name is noted as well
    /// </para>
    /// </summary>
    private static IEnumerable<(bool Failure, string Text)> LateVariableDeletions(FakeFirmware.FakeFirmware firmware)
    {
        IReadOnlyList<FakePacket> packets = firmware.GetSentPackets();
        var events = packets.Select(packet => (packet.Transfer, Order: 0, packet.Channel, Packet: (FakePacket?)packet, Request: (FakeSbcRequest?)null))
            .Concat(firmware.GetReceivedRequests().Select(request => (request.Transfer, Order: 1, request.Channel, Packet: (FakePacket?)null, Request: (FakeSbcRequest?)request)))
            .OrderBy(item => item.Transfer).ThenBy(item => item.Order).ToList();

        Dictionary<CodeChannel, List<VariableFrame>> frames = [];
        List<EndedMacro> ended = [];
        foreach ((int transfer, _, CodeChannel channel, FakePacket? packet, FakeSbcRequest? request) in events)
        {
            if (!frames.TryGetValue(channel, out List<VariableFrame>? stack))
            {
                frames[channel] = stack = [new VariableFrame(string.Empty)];
            }

            if (packet is { Request: DuetControlServer.Link.Protocol.FirmwareRequests.Request.ExecuteMacro })
            {
                stack.Add(new VariableFrame(ToRelative(packet.Text)));
            }
            else if (packet is { Request: DuetControlServer.Link.Protocol.FirmwareRequests.Request.AbortFile })
            {
                string file = stack[^1].File;
                HashSet<string> left = new(StringComparer.Ordinal);
                while (stack.Count > 1)
                {
                    left.UnionWith(stack[^1].Live.Where(variable => variable.Value > 0).Select(variable => variable.Key));
                    stack.RemoveAt(stack.Count - 1);
                    if (!packet.AbortAll)
                    {
                        break;
                    }
                }
                if (left.Count > 0)
                {
                    ended.Add(new EndedMacro(channel, file, left, stack[^1], transfer));
                }
            }
            else if (request is { Request: SbcRequest.MacroCompleted } && stack.Count > 1)
            {
                stack.RemoveAt(stack.Count - 1);
            }
            else if (request is { Request: SbcRequest.SetVariable, Flag: true } && request.Text.StartsWith("var.", StringComparison.Ordinal))
            {
                string name = request.Text[4..];
                stack[^1].Live[name] = stack[^1].Live.GetValueOrDefault(name) + 1;
            }
            else if (request is { Request: SbcRequest.DeleteLocalVariable })
            {
                if (stack[^1].Has(request.Text))
                {
                    stack[^1].Live[request.Text]--;
                }
                else
                {
                    ended.LastOrDefault(macro => macro.Channel == channel && macro.Missing.Contains(request.Text))?.Missing.Remove(request.Text);
                }
            }
        }

        foreach (EndedMacro macro in ended)
        {
            string[] failed = [.. macro.Shared.Where(name => packets.Any(packet => packet.Channel == macro.Channel && packet.Transfer > macro.Transfer &&
                                                                                   packet.Text.Contains($"unknown variable '{name}'", StringComparison.Ordinal)))];
            if (!macro.Missing.All(failed.Contains))
            {
                continue;
            }

            string text = $"MS2: {macro.File} ended early on {macro.Channel}, then DSF deleted its variables {string.Join(", ", macro.Left.Order(StringComparer.Ordinal))} after RRF had popped its frame";
            if (macro.Shared.Count == 0)
            {
                yield return (false, $"{text}, the caller had none of them");
                continue;
            }

            yield return (true, $"{text}, the caller had {string.Join(", ", macro.Shared.Select(name => "var." + name))}");
            if (failed.Length > 0)
            {
                yield return (false, $"MS2: the caller failed later with \"unknown variable\" for {string.Join(", ", failed.Select(name => "var." + name))}");
            }
        }
    }

    /// <summary>
    /// Whether a log entry carries an exception that is not a G-code error or a cancellation (I4 checks those)
    /// </summary>
    private static bool IsUnexpectedException(IpcLog.Entry entry) =>
        entry.Level >= LogLevel.Critical ||
        (entry.Level >= LogLevel.Warning && entry.Exception is not null && entry.Exception is not CodeParserException && !IsCancellation(entry.Exception));

    private static bool IsCancellation(Exception exception) => exception switch
    {
        OperationCanceledException => true,
        AggregateException aggregate => aggregate.InnerExceptions.Any(IsCancellation),
        _ => exception.InnerException is not null && IsCancellation(exception.InnerException)
    };

    /// <summary>
    /// Background services of DSF that have ended
    /// </summary>
    private static IEnumerable<BackgroundService> EndedServices(FakeFirmwareHost host) =>
        host.Services.GetServices<IHostedService>().OfType<BackgroundService>().Where(service => service.ExecuteTask is { IsCompleted: true });

    /// <summary>
    /// Macros that DSF has open, per channel, without taking the channel locks
    /// </summary>
    internal static IReadOnlyList<(CodeChannel Channel, string File)> OpenMacros(FakeFirmwareHost host)
    {
        Manager manager = host.Services.GetRequiredService<Manager>();
        List<(CodeChannel, string)> open = [];
        foreach (CodeChannel channel in Inputs.ValidChannels)
        {
            foreach (StackState state in manager[channel].Stack.ToArray())
            {
                if (state.File is MacroFile macro)
                {
                    open.Add((channel, macro.FilePath.Virtual));
                }
            }
        }
        return open;
    }

    /// <summary>
    /// Describe where the open macros are: per channel the innermost macro and the line of the last code the firmware got from it, with the loop
    /// around that line
    /// </summary>
    private static async Task<string> DescribeOpenMacrosAsync(FakeFirmwareHost host)
    {
        Manager manager = host.Services.GetRequiredService<Manager>();
        List<string> descriptions = [];
        foreach (CodeChannel channel in Inputs.ValidChannels)
        {
            LinkChannelProcessor processor = manager[channel];
            string? file = null;
            using (CancellationTokenSource cts = new(TimeSpan.FromSeconds(1)))
            {
                try
                {
                    using (await processor.LockAsync(cts.Token))
                    {
                        file = (processor.CurrentState.File as MacroFile)?.FilePath.Virtual ?? processor.Stack.Select(state => (state.File as MacroFile)?.FilePath.Virtual).FirstOrDefault(name => name is not null);
                    }
                }
                catch (OperationCanceledException)
                {
                    descriptions.Add($"{channel}: channel lock not available");
                    continue;
                }
            }
            if (file is null)
            {
                continue;
            }

            string relative = ToRelative(file);
            FakeCode? last = host.Firmware.GetReceivedCodes(channel).LastOrDefault(code => code.LineNumber is not null);
            if (last is null)
            {
                descriptions.Add($"{relative} on {channel}");
                continue;
            }
            int line = (int)last.LineNumber!.Value;
            string loop = FindEnclosingLoop(relative, line);
            descriptions.Add($"{relative}:{line} on {channel}{loop}");
        }
        return string.Join("; ", descriptions);
    }

    /// <summary>
    /// Path of a macro relative to the configuration
    /// </summary>
    private static string ToRelative(string virtualPath)
    {
        string path = virtualPath.StartsWith("0:/", StringComparison.Ordinal) ? virtualPath[3..] : virtualPath;
        return path.Contains('/') ? path : "sys/" + path;
    }

    /// <summary>
    /// Find the while loop around a line of a file of the configuration
    /// </summary>
    private static string FindEnclosingLoop(string file, int line)
    {
        if (!System.IO.File.Exists(Path.Combine(ChxConfig.Directory, file)))
        {
            return string.Empty;
        }
        string[] lines = ChxConfig.ReadLines(file);
        if (line < 1 || line > lines.Length)
        {
            return string.Empty;
        }
        int indent = lines[line - 1].Length - lines[line - 1].TrimStart().Length;
        for (int i = line - 1; i >= 0; i--)
        {
            string text = lines[i];
            int textIndent = text.Length - text.TrimStart().Length;
            if (text.TrimStart().StartsWith("while ", StringComparison.Ordinal) && textIndent < indent)
            {
                return $" in the loop of line {i + 1} ({text.Trim()})";
            }
            if (text.Trim().Length > 0 && !text.TrimStart().StartsWith(';') && textIndent < indent)
            {
                indent = textIndent;
            }
        }
        return string.Empty;
    }

    /// <summary>
    /// Remove run-dependent parts from a text: temporary paths, timings and stack traces
    /// </summary>
    internal static string Normalize(string text)
    {
        text = text.ReplaceLineEndings(" ");
        int stack = text.IndexOf(" at ", StringComparison.Ordinal);
        text = Regex.Replace(text, @"/tmp/dsf-fake-firmware-[0-9a-f]+", "<sd>");
        text = Regex.Replace(text, @"\d+(\.\d+)? ?(ms|s)\b", "<t>");
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return (text.Length > 300) ? text[..297] + "..." : text;
    }

    private static string ShortCategory(string category) => category[(category.LastIndexOf('.') + 1)..];

    private static void CopyDirectory(string source, string target)
    {
        foreach (string directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        }
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            System.IO.File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)), true);
        }
    }

    private static void WriteLog(TextWriter log, FakeFirmwareHost host, IpcLog.Entry[] entries)
    {
        foreach (IpcLog.Entry entry in entries)
        {
            log.WriteLine(entry.ToString());
        }
        foreach (FakePacket packet in host.Firmware.GetSentPackets().Where(packet => packet.Request != DuetControlServer.Link.Protocol.FirmwareRequests.Request.ObjectModel))
        {
            log.WriteLine("P " + packet);
        }
        foreach (FakeSbcRequest request in host.Firmware.GetReceivedRequests().Where(request => request.Request is not (SbcRequest.GetObjectModel or SbcRequest.Code)))
        {
            log.WriteLine("R " + request);
        }
        foreach (FakeCode code in host.Firmware.GetReceivedCodes())
        {
            log.WriteLine($"C {code.Channel} {code.LineNumber} {code.Text}");
        }
    }
}
