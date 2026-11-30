using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetControlServer.Codes;
using DuetControlServer.Codes.Handlers;
using DuetControlServer.Files;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using UnitTests.FakeFirmware;
using Code = DuetControlServer.Commands.Code;

namespace UnitTests.Codes;

/// <summary>
/// U5 of design/job-path-regression-plan.md: every M-code with a case in MCodeHandler.CodeExecutedAsync (MCodeHandler.cs:1467-1606) in every origin
/// and every nesting. RRF has executed the code when the Executed stage runs, so the step that DSF owes for it must happen, or the code must fail
/// visibly. "RRF did it, DSF silently not" is the class of ST1 (M24 in a macro with M99 right after it) and ST2 (a pause while the job waits to be
/// resumed).
/// </summary>
/// <remarks>
/// <para>
/// Origins: a code from HTTP, from a macro, from a macro with M99 right after the code, from a nested macro with M99 right after the code, from an
/// event macro (filament-error.g on Autopause, RRF GCodes3.cpp:1605-1631), from a trigger macro (trigger2.g on Trigger, GCodes.cpp:1017-1130), from
/// daemon.g (Daemon, GCodes.cpp:715-728) and from the job file (File).
/// </para>
/// <para>
/// Nestings: none; an abort of all files of the origin channel while the handler of the code waits (GCodes::AbortPrint, GCodes.cpp:3708-3729); a pause
/// that RRF reports while the handler waits (M25 from Telnet, GCodes2.cpp:1363-1405, GCodes4.cpp:558-600); an update cycle that is held from before the
/// code until the handler runs (FakeFirmware.HoldObjectModelReplies), so that a handler that waits for a full update waits through the M99 after it.
/// A wrapper around the M-code handler of DCS holds the Executed stage of the code for the first two, so that the abort or pause is handled by DSF
/// before the handler goes on, the order of the journal of ST1.
/// </para>
/// <para>
/// Every cell runs with <see cref="FakeFirmware.EmulatePrinting"/> and ends with the job invariants (U3). Cells that make no sense are ignored with the
/// RRF or DSF line that rules them out, cells that fail because of an open finding are explicit with its ID (design/open-findings.md).
/// RRF references are to the RRF fork at 00da63feb, the pin of firmware/RepRapFirmware.
/// </para>
/// </remarks>
[TestFixture]
public class ExecutedContextMatrix
{
    /// <summary>
    /// Where the code under test comes from
    /// </summary>
    public enum Origin
    {
        Http,
        Macro,
        MacroM99,
        NestedMacroM99,
        EventMacro,
        Trigger,
        Daemon,
        JobFile
    }

    /// <summary>
    /// What happens while the Executed handler of the code runs
    /// </summary>
    public enum Nesting
    {
        None,
        FileAborted,
        PauseReported,
        UpdateHeld
    }

    /// <summary>
    /// Codes with a case in MCodeHandler.CodeExecutedAsync
    /// </summary>
    private static readonly string[] CodesUnderTest = ["M0", "M1", "M24", "M32", "M37", "M121", "M122", "M260", "M261", "M409", "M596", "M606"];

    /// <summary>
    /// Time to wait for a step of DSF or RRF
    /// </summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Time a nesting waits for a reaction that may not come, e.g. a pause that RRF defers
    /// </summary>
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Text of the reply that the fake firmware gives to M122, see the M122 case of RRF (GCodes2.cpp)
    /// </summary>
    private const string FirmwareDiagnostics = "=== Diagnostics ===\nRepRapFirmware (fake)\n";

    /// <summary>
    /// First line of the diagnostics of DSF (DiagnosticsProvider.cs:93)
    /// </summary>
    private const string DsfDiagnostics = "=== Duet Control Server ===";

    /// <summary>
    /// Job file of the cells. The code under test is in it for <see cref="Origin.JobFile"/>
    /// </summary>
    private const string JobFile = "job.g";

    /// <summary>
    /// Job file that M32 in <see cref="JobFile"/> chains to
    /// </summary>
    private const string ChainedJobFile = "job2.g";

    #region Matrix
    /// <summary>
    /// Generate the cells of the matrix
    /// </summary>
    /// <returns>Test cases</returns>
    public static IEnumerable<TestCaseData> Cells()
    {
        foreach (string code in CodesUnderTest)
        {
            foreach (Origin origin in Enum.GetValues<Origin>())
            {
                foreach (Nesting nesting in Enum.GetValues<Nesting>())
                {
                    TestCaseData data = new TestCaseData(code, origin, nesting).SetName($"{code}_{origin}_{nesting}");
                    if (IgnoreReason(code, origin, nesting) is string ignoreReason)
                    {
                        data.Ignore(ignoreReason);
                    }
                    else if (KnownFinding(code, origin, nesting) is string finding)
                    {
                        data.Explicit(finding);
                    }
                    yield return data;
                }
            }
        }
    }

    /// <summary>
    /// Reason why a cell makes no sense, or null
    /// </summary>
    private static string? IgnoreReason(string code, Origin origin, Nesting nesting)
    {
        if (nesting == Nesting.FileAborted && origin == Origin.Http)
        {
            return "A code from HTTP runs without a file, and an abort of all files leaves a channel without a file alone (GCodeBuffer::AbortFile, GCodeBuffer.cpp:1207-1209)";
        }
        if (code == "M606" && origin != Origin.JobFile)
        {
            return "M606 S1 from a channel other than File is a warning in RRF (GCodes5.cpp:213-217), and the Executed handler returns for a result that is not a success (MCodeHandler.cs:1469)";
        }
        if (code == "M24" && origin == Origin.JobFile)
        {
            return "The job file of a paused print takes no codes (GCodes.cpp:681-693), and M24 from the job file of a running print starts it again in SBC mode (GCodes2.cpp:1280-1319)";
        }
        if (code is "M0" or "M1" && nesting == Nesting.PauseReported)
        {
            return "When M0/M1 completes RRF has stopped the print (StopPrint in GCodes2.cpp:833 and :849), so a pause is refused (GCodes2.cpp:1378-1382)";
        }
        if (code is "M0" or "M1" && origin == Origin.JobFile && nesting == Nesting.FileAborted)
        {
            return "M0/M1 in the job file has closed the print file when it completes (StopPrint, GCodes2.cpp:833, GCodes.cpp:4972-4975), so an abort of all files of File finds none (GCodeBuffer.cpp:1207-1209)";
        }
        return null;
    }

    /// <summary>
    /// Open finding that makes a cell fail, or null
    /// </summary>
    private static string? KnownFinding(string code, Origin origin, Nesting nesting)
    {
        if (code == "M37" && origin == Origin.JobFile)
        {
            return "TK4: M37 P in a job file is cancelled by DSF before it reaches RRF, so its Executed handler never runs (JobProcessor.cs:333)";
        }
        if (code is "M32" or "M37" && origin != Origin.JobFile && nesting == Nesting.PauseReported)
        {
            return "CM1: the Executed handler of M32/M37 starts the job although RRF has paused the print meanwhile (MCodeHandler.cs:1509-1519, JobProcessor.cs:993-1015)";
        }
        if (code == "M32" && origin == Origin.JobFile && nesting == Nesting.PauseReported)
        {
            return "CM2: a pause before the Executed handler of an M32 that chains to another file leaves the job paused for good (JobProcessor.cs:995-1000)";
        }
        if (code is "M260" or "M261" && HasM99(origin))
        {
            return "TK3: the M99 right after M260/M261 V cancels the macro token while the Executed handler waits for the lock of the macro file, so the variable is not recorded (MCodeHandler.cs:1553-1563); the cell fails at random, depending on who holds the lock";
        }
        if (code == "M596" && (origin == Origin.MacroM99 || (IsMacro(origin) && nesting == Nesting.FileAborted)))
        {
            return "CM3: M596 in a macro sets the motion system of the caller's stack level once the macro level is gone (MCodeHandler.cs:1575-1581, ChannelProcessor.cs:94-101)";
        }
        return null;
    }
    #endregion

    #region Probe
    /// <summary>
    /// Watches the Executed stage of the first code under test and holds it on request
    /// </summary>
    /// <param name="match">Codes under test</param>
    /// <param name="hold">Whether to hold the first code until <see cref="Release"/> is called</param>
    private sealed class Probe(Func<Code, bool> match, bool hold)
    {
        private int _taken;
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Exception?> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<string> _results = new();

        /// <summary>
        /// Completes when the first code under test has reached the Executed handler
        /// </summary>
        public Task Entered => _entered.Task;

        /// <summary>
        /// Completes with the exception of the handler (null if none) when the handler of the first code under test has returned
        /// </summary>
        public Task<Exception?> Completed => _completed.Task;

        /// <summary>
        /// Token that the Executed stage passed to the handler of the first code under test
        /// </summary>
        public CancellationToken Token { get; private set; }

        /// <summary>
        /// Result of the first code under test after its handler
        /// </summary>
        public Message? Result { get; private set; }

        /// <summary>
        /// Results of all codes under test after their handlers
        /// </summary>
        public IReadOnlyList<string> Results => [.. _results];

        /// <summary>
        /// Called right after the handler of the first code under test with the code
        /// </summary>
        public Action<Code>? AfterHandler { get; set; }

        /// <summary>
        /// Let the held code go on
        /// </summary>
        public void Release() => _released.TrySetResult();

        public bool Matches(Code code) => match(code);

        public async ValueTask<bool> EnterAsync(Code code, CancellationToken cancellationToken)
        {
            if (!match(code) || Interlocked.Exchange(ref _taken, 1) != 0)
            {
                return false;
            }
            Token = cancellationToken;
            _entered.TrySetResult();
            if (hold)
            {
                await _released.Task;
            }
            return true;
        }

        public void Record(Code code) => _results.Enqueue(code.Result?.ToString() ?? "(no result)");

        public void Complete(Code code, Exception? exception)
        {
            Result = code.Result;
            try
            {
                AfterHandler?.Invoke(code);
            }
            finally
            {
                _completed.TrySetResult(exception);
            }
        }
    }

    /// <summary>
    /// The M-code handler of DCS with a <see cref="Probe"/> in front of its Executed stage
    /// </summary>
    private sealed class ProbingCodeHandler(ICodeHandler handler, Probe probe) : ICodeHandler
    {
        public ValueTask<Message?> ProcessAsync(Code code, CancellationToken cancellationToken) => handler.ProcessAsync(code, cancellationToken);

        public async ValueTask CodeExecutedAsync(Code code, CancellationToken cancellationToken)
        {
            bool probed = await probe.EnterAsync(code, cancellationToken);
            Exception? exception = null;
            try
            {
                await handler.CodeExecutedAsync(code, cancellationToken);
            }
            catch (Exception e)
            {
                exception = e;
                throw;
            }
            finally
            {
                if (probe.Matches(code))
                {
                    probe.Record(code);
                }
                if (probed)
                {
                    probe.Complete(code, exception);
                }
            }
        }
    }
    #endregion

    #region Set-up
    private FakeFirmwareHost? _host;
    private JobInvariants? _invariants;
    private Probe? _probe;
    private ManualResetEventSlim? _dwellRelease;

    private FakeFirmwareHost Host => _host!;

    private FakeFirmware.FakeFirmware Firmware => Host.Firmware;

    private JobInvariants Invariants => _invariants!;

    private JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

    [TearDown]
    public async Task TearDown()
    {
        _probe?.Release();
        _dwellRelease?.Set();
        if (_host is not null)
        {
            _host.Firmware.ReleaseObjectModelReplies();
            await _host.DisposeAsync();
            _host = null;
        }
        _invariants = null;
        _probe = null;
        _dwellRelease?.Dispose();
        _dwellRelease = null;
    }

    /// <summary>
    /// Channel of the code under test
    /// </summary>
    private static CodeChannel ChannelOf(Origin origin) => origin switch
    {
        Origin.EventMacro => CodeChannel.Autopause,
        Origin.Trigger => CodeChannel.Trigger,
        Origin.Daemon => CodeChannel.Daemon,
        Origin.JobFile => CodeChannel.File,
        _ => CodeChannel.HTTP
    };

    /// <summary>
    /// Whether DSF sends no further code of the channel until the code is done (CodeProcessor.cs:207-211)
    /// </summary>
    private static bool IsUnbuffered(int major) => major is 122 or 409;

    private static bool HasM99(Origin origin) => origin is Origin.MacroM99 or Origin.NestedMacroM99;

    private static bool IsMacro(Origin origin) => origin is not (Origin.Http or Origin.JobFile);

    /// <summary>
    /// Whether the macro of an origin runs the code in a loop, so that the variable of M260/M261 V is created twice
    /// </summary>
    private static bool LoopsVariableCode(string code, Origin origin) => code is "M260" or "M261" && IsMacro(origin) && !HasM99(origin);

    /// <summary>
    /// Text of the code under test
    /// </summary>
    private static string CodeText(string code, Origin origin) => code switch
    {
        "M32" => (origin == Origin.JobFile) ? $"M32 \"{ChainedJobFile}\"" : $"M32 \"{JobFile}\"",
        "M37" => $"M37 P\"{JobFile}\"",
        // M120 first, because an M121 without M120 pops the macro level itself in RRF (comment at GCodes2.cpp:2358-2361)
        "M121" => "M120\nM121",
        // Read two bytes into a new variable (wiki Gcodes.md:3638-3665, :3775-3784)
        "M260" => "M260 A5 R2 V\"rx\"",
        "M261" => "M261 A5 B2 V\"rx\"",
        // R1 makes DSF pass the query to RRF (MCodeHandler.cs:859-863)
        "M409" => "M409 K\"move\" R1 I1",
        "M596" => "M596 P1",
        "M606" => "M606 S1",
        _ => code
    };

    private async Task StartHostAsync(Probe probe)
    {
        // One buffered print code, so that DSF sends the next job code only after the previous one has finished and a held dwell stops the job
        _host = await FakeFirmwareHost.StartAsync(
            configureFirmware: firmware => firmware.EmulatePrinting = true,
            configureSettings: settings => settings.BufferedPrintCodes = 1,
            configureServices: services => services.AddKeyedSingleton<ICodeHandler>(Keys.MCodes, (provider, _) => new ProbingCodeHandler(ActivatorUtilities.CreateInstance<MCodeHandler>(provider), probe)));
        _invariants = JobInvariants.Attach(Host);

        // Dwells of the job files are held until the cell releases them, so that a job is still running at a known code
        ManualResetEventSlim release = _dwellRelease = new ManualResetEventSlim();
        Firmware.OnCode("G4", _ => release.IsSet ? FakeReply.Ok() : FakeReply.NotFinished);
    }

    private void WriteJob(string fileName, string content) => System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", fileName), content);

    private static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? Timeout);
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

    private bool WaitForFirmware(Func<FakeFirmware.FakeFirmware, bool> condition, TimeSpan? timeout = null) => Firmware.WaitUntil(condition, timeout ?? Timeout);

    private bool WaitForExecuted(CodeChannel channel, string code) => WaitForFirmware(firmware => firmware.GetExecutedCodes(channel).Any(item => item.Text == code));

    private int SentCount(Request request, CodeChannel? channel = null) => Firmware.GetSentPackets().Count(packet => packet.Request == request && (channel is null || packet.Channel == channel));

    /// <summary>
    /// Commanded motion systems of a channel per stack level, top first (ChannelProcessor._commandedQueues)
    /// </summary>
    private int[] CommandedQueues(CodeChannel channel)
    {
        ChannelProcessor processor = Host.Services.GetRequiredService<CodeProcessor>().Processors.Value[(int)channel];
        Stack<int> queues = (Stack<int>)typeof(ChannelProcessor).GetField("_commandedQueues", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(processor)!;
        lock (queues)
        {
            return [.. queues];
        }
    }
    #endregion

    /// <summary>
    /// One cell of the matrix
    /// </summary>
    /// <param name="code">Code under test</param>
    /// <param name="origin">Where it comes from</param>
    /// <param name="nesting">What happens while its Executed handler runs</param>
    [TestCaseSource(nameof(Cells))]
    public async Task Cell(string code, Origin origin, Nesting nesting)
    {
        int major = int.Parse(code.AsSpan(1), CultureInfo.InvariantCulture);
        CodeChannel channel = ChannelOf(origin);
        Probe probe = _probe = new Probe(item => item.Type == CodeType.MCode && item.MajorNumber == major && item.MinorNumber < 0 && item.Channel == channel,
            nesting is Nesting.FileAborted or Nesting.PauseReported);
        await StartHostAsync(probe);

        string text = CodeText(code, origin);
        bool pausedJob = code is "M0" or "M1" or "M24" && origin != Origin.JobFile;
        bool ownJob = code is "M32" or "M37" && origin != Origin.JobFile;
        bool backgroundJob = nesting == Nesting.PauseReported && !pausedJob && !ownJob && origin != Origin.JobFile;

        // Arrange what the code needs
        int? queueAfterHandler = null;
        switch (code)
        {
            case "M121":
                // Two motion systems in use, as after M596 P1, so that the handler waits for a full update (MCodeHandler.cs:1528-1537).
                // RRF passes M121 to DSF only then (GCodes2.cpp:769)
                Firmware.ObjectModel.Set("move.motionSystems", JsonNode.Parse("[{},{}]"));
                await Host.Model.WaitForFullUpdateAsync();
                Assert.That(Host.Model.MultipleMotionSystemsConfigured, Is.True, "DSF did not see the second motion system");
                break;

            case "M122":
                Firmware.OnCode("M122", _ => FakeReply.Ok(FirmwareDiagnostics));
                break;

            case "M596":
                probe.AfterHandler = _ => queueAfterHandler = CommandedQueues(channel)[0];
                break;

            case "M409":
                // RRF at the pin answers M409 I1 from DSF without content (GCodes2.cpp:3365-3376). The handler clears the content that an older firmware
                // sends (MCodeHandler.cs:1566-1572), so the fake firmware plays that firmware here
                Firmware.OnCode("M409", item => item.HasParameter('I') ? FakeReply.Ok("{\"key\":\"move\",\"flags\":\"\",\"result\":{}}") : null);
                break;
        }

        // A job that the code acts on, or that the pause of the nesting pauses
        string? jobFile = null;
        string? jobCancelled = null;
        if (pausedJob)
        {
            WriteJob(JobFile, "G1 X1\nG4 P10\nG1 X2\nG1 X3\n");
            Assert.That(await Host.ExecuteAsync($"M32 \"{JobFile}\""), Does.StartWith("File job.g selected for printing"));
            Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True, "The job did not reach its dwell");
            Assert.That(await Host.ExecuteAsync("M25", CodeChannel.Telnet), Does.StartWith("Printing paused"));
            Assert.That(await WaitForAsync(() => Jobs.IsPaused && !Jobs.IsProcessing && Firmware.PauseState == FakePauseState.Paused), Is.True, "The job did not pause");
            _dwellRelease!.Set();
            if (code == "M24")
            {
                jobFile = JobFile;
            }
            else
            {
                jobCancelled = JobFile;
            }
        }
        else if (ownJob)
        {
            WriteJob(JobFile, "G1 X1\nG4 P10\nG1 X2\n");
            jobFile = JobFile;
        }
        else if (backgroundJob)
        {
            WriteJob(JobFile, "G1 X1\nG4 P10\nG1 X2\n");
            Assert.That(await Host.ExecuteAsync($"M32 \"{JobFile}\""), Does.StartWith("File job.g selected for printing"));
            Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True, "The background job did not reach its dwell");
            jobFile = JobFile;
        }
        else if (origin == Origin.JobFile)
        {
            if (code == "M32")
            {
                WriteJob(JobFile, $"G1 X1\n{text}\n");
                WriteJob(ChainedJobFile, "G1 X5\nG4 P10\nG1 X6\n");
                jobFile = ChainedJobFile;
            }
            else if (code is "M0" or "M1")
            {
                // M0/M1 in the job file ends the print as completed (GCodes2.cpp:818-834), so it is the last code
                WriteJob(JobFile, $"G1 X1\n{text}\n");
                jobFile = JobFile;
            }
            else
            {
                WriteJob(JobFile, $"G1 X1\n{text}\nG4 P10\nG1 X2\n");
                jobFile = JobFile;
            }
        }

        // The macros of the origin
        string macroText = LoopsVariableCode(code, origin) ? $"while iterations < 2\n  {text.Replace("\n", "\n  ")}\n" : $"{text}\n";
        if (HasM99(origin))
        {
            macroText += "M99\n";
        }
        switch (origin)
        {
            case Origin.Macro:
            case Origin.MacroM99:
                Host.WriteMacro("context.g", macroText);
                break;
            case Origin.NestedMacroM99:
                Host.WriteMacro("context.g", "M98 P\"inner.g\"\nM118 S\"after inner.g\"\n");
                Host.WriteMacro("inner.g", macroText);
                break;
            case Origin.EventMacro:
                Host.WriteMacro("filament-error.g", macroText);
                break;
            case Origin.Trigger:
                Host.WriteMacro("trigger2.g", macroText);
                break;
            case Origin.Daemon:
                Host.WriteMacro("daemon.g", macroText);
                break;
        }

        // Hold the next update cycle, so that a handler that waits for a full update waits for the one after it
        if (nesting == Nesting.UpdateHeld)
        {
            Firmware.HoldObjectModelReplies("global");
            Firmware.ObjectModel.IncrementSeq("global");
            Assert.That(WaitForFirmware(firmware => firmware.HeldObjectModelRequests > 0), Is.True, "The update cycle did not ask for global");
        }

        // Start the origin
        Task<string>? originTask = null;
        switch (origin)
        {
            case Origin.Http:
                originTask = Host.StartCode(text);
                break;
            case Origin.Macro:
            case Origin.MacroM99:
            case Origin.NestedMacroM99:
                originTask = Host.StartCode("M98 P\"context.g\"");
                break;
            case Origin.EventMacro:
                Assert.That(Firmware.RaiseEvent(FakeEventType.FilamentError, 0), Is.True);
                break;
            case Origin.Trigger:
                Firmware.FireTrigger(2);
                break;
            case Origin.Daemon:
                Firmware.RequestMacro(CodeChannel.Daemon, "daemon.g");
                break;
            case Origin.JobFile:
                originTask = Host.StartCode($"M32 \"{JobFile}\"");
                break;
        }
        if (origin != Origin.JobFile && nesting != Nesting.PauseReported && !pausedJob)
        {
            // Let the jobs run to their end
            _dwellRelease!.Set();
        }
        else if (origin == Origin.JobFile && nesting != Nesting.PauseReported)
        {
            _dwellRelease!.Set();
        }

        // The nesting
        await Task.WhenAny(probe.Entered, Task.Delay(Timeout));
        string? m25Reply = null;
        switch (nesting)
        {
            case Nesting.FileAborted:
                Assert.That(probe.Entered.IsCompleted, Is.True, $"{code} did not reach its Executed handler");
                if (origin == Origin.MacroM99 && !IsUnbuffered(major))
                {
                    // The M99 right after the code ends the only file of the channel, and RRF asks DSF to abort it (FileMacroCyclesReturn, GCodes.cpp:3894-3903).
                    // An abort of all files would find none then. M122 and M409 are not followed by the M99 before they are done (CodeProcessor.cs:207-211)
                    Assert.That(WaitForExecuted(channel, "M99"), Is.True, "M99 did not reach the firmware");
                    Assert.That(WaitForFirmware(firmware => SentCount(Request.AbortFile, channel) > 0), Is.True, "RRF did not abort the macro after M99");
                    await Host.Model.WaitForFullUpdateAsync().WaitAsync(Timeout);
                }
                else
                {
                    int aborts = SentCount(Request.AbortFile, channel);
                    Firmware.AbortAllFiles(channel);
                    Assert.That(WaitForFirmware(firmware => SentCount(Request.AbortFile, channel) > aborts), Is.True, "RRF did not abort the files of the channel");

                    // A full update needs transfers after the one with the abort, so DSF has handled the abort then
                    await Host.Model.WaitForFullUpdateAsync().WaitAsync(Timeout);
                }
                probe.Release();
                break;

            case Nesting.PauseReported:
                Assert.That(probe.Entered.IsCompleted, Is.True, $"{code} did not reach its Executed handler");
                {
                    Task<string> m25 = Host.StartCode("M25", CodeChannel.Telnet);
                    if (await Task.WhenAny(m25, Task.Delay(ShortTimeout)) == m25)
                    {
                        // A full update needs transfers after the one with PrintPaused, so DSF has handled the pause then
                        await Host.Model.WaitForFullUpdateAsync().WaitAsync(Timeout);
                    }
                    probe.Release();
                    m25Reply = await m25.WaitAsync(Timeout);
                }
                break;

            case Nesting.UpdateHeld:
                if (probe.Entered.IsCompleted && HasM99(origin))
                {
                    // Release the cycle once DSF has handled the abort of the macro by the M99 after the code, as in the journal of ST1
                    await WaitForAsync(() => probe.Token.IsCancellationRequested || probe.Completed.IsCompleted, ShortTimeout);
                }
                Firmware.ReleaseObjectModelReplies();
                break;
        }

        // The handler must have run and returned
        Assert.That(probe.Entered.IsCompleted, Is.True, $"{code} did not reach its Executed handler");
        Assert.That(await probe.Completed.WaitAsync(Timeout), Is.Null, "The Executed handler threw");

        // The origin ends
        string? originReply = (originTask is null) ? null : await originTask.WaitAsync(Timeout);
        if (origin is Origin.EventMacro or Origin.Trigger or Origin.Daemon)
        {
            Assert.That(WaitForFirmware(firmware => firmware.IsIdle(channel)), Is.True, $"The macro on {channel} did not end");
        }
        if (origin == Origin.NestedMacroM99 && nesting != Nesting.FileAborted)
        {
            Assert.That(WaitForExecuted(CodeChannel.HTTP, "M118 S\"after inner.g\""), Is.True, "The outer macro did not go on after the M99 of the inner one");
        }
        if (originReply is not null)
        {
            Assert.That(originReply, Does.Not.Contain("Error"), "The origin failed");
        }

        // A reported pause must be kept by DSF as by RRF (I2), then the job is resumed
        if (nesting == Nesting.PauseReported)
        {
            Assert.That(m25Reply, Does.StartWith("Printing paused"), "RRF did not pause");
            await Invariants.AssertStepAsync("pause reported during the Executed handler");
            _dwellRelease!.Set();
            Assert.That(await Host.ExecuteAsync("M24", CodeChannel.Telnet), Does.StartWith("Printing resumed"));
        }

        // The effect of the handler
        switch (code)
        {
            case "M122":
                Assert.That(probe.Result?.ToString(), Does.Contain(DsfDiagnostics), "The diagnostics of DSF are missing");
                break;

            case "M409":
                Assert.That(probe.Result?.Content, Is.Empty, "The content of M409 I1 was not cleared");
                break;

            case "M260":
            case "M261":
                {
                    int expected = (LoopsVariableCode(code, origin) && nesting != Nesting.FileAborted) ? 2 : 1;
                    Assert.That(await WaitForAsync(() => probe.Results.Count >= expected), Is.True, $"Expected {expected} executed {code}, got {probe.Results.Count}");
                    Assert.That(probe.Results, Has.All.Not.Contain("Error"), $"{code} V failed");
                }
                break;

            case "M596":
                if (origin == Origin.JobFile)
                {
                    // The job file runs on the base level of File, where M596 P1 selects motion system 1 (GCodes5.cpp:125-143)
                    if (nesting != Nesting.FileAborted)
                    {
                        Assert.That(queueAfterHandler, Is.EqualTo(1), "DSF did not take the motion system that M596 selected");
                    }
                }
                else
                {
                    // RRF keeps the commanded queue per stack frame (GCodeMachineState.h:293, GCodeBuffer.h:176): the one of HTTP stays, the frame of
                    // a macro ends with it
                    int expected = (origin == Origin.Http) ? 1 : 0;
                    Assert.That(await WaitForAsync(() => CommandedQueues(channel).Length == 1), Is.True, "The stack of the channel did not go back to its base level");
                    Assert.That(CommandedQueues(channel)[0], Is.EqualTo(expected), "The commanded motion system of the base level differs from RRF's");
                }
                break;
        }

        // The job. An abort of all files of File aborts the print (GCodes::AbortPrint, GCodes.cpp:3708-3729, StopPrint with abort at :3722)
        bool jobAborted = origin == Origin.JobFile && nesting == Nesting.FileAborted;
        if (code == "M606" && !jobAborted)
        {
            Assert.That(WaitForFirmware(firmware => firmware.GetReceivedCodes(CodeChannel.File2).Count > 0), Is.True, "DSF did not start the forked job");
        }
        if (jobFile is not null && !jobAborted)
        {
            Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected && !Firmware.IsPrinting), Is.True, "The job did not end");
            await Invariants.AssertEndAsync(jobFile);
        }
        else
        {
            if (jobCancelled is not null || jobAborted)
            {
                Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected && !Firmware.IsPrinting), Is.True, "The job was not cancelled");
            }
            await Invariants.AssertEndAsync();
        }
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }
}
