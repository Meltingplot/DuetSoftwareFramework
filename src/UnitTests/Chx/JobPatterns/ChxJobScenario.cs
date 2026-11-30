using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using DuetAPI;
using DuetControlServer.Files;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using UnitTests.FakeFirmware;
using UnitTests.IPC;

namespace UnitTests.Chx.JobPatterns;

/// <summary>
/// Base of the scenarios U2 of design/job-path-regression-plan.md: one fixture per pattern group J1 to J8 of the job control inventory
/// (<see cref="JobControlInventory"/>). Each scenario runs a job of the fake firmware with the CHX configuration of the pin deployed as the printer
/// image installs it (<see cref="ChxConfig.Deploy"/>) and the machine state of U11 (<see cref="MfmRecoveryJobVirtual.PrepareModel"/>). The macro under
/// test is replaced by its job control part, cut from the deployed file by line (<see cref="WriteExcerpt"/>), so the lines of the pin run with their
/// line numbers and CRCs. Everything else, e.g. pause.g, resume.g, stop.g and the macros they call, is the full macro of the pin
/// </summary>
/// <remarks>
/// The fake firmware emulates the print and pause states (<see cref="FakeFirmware.FakeFirmware.EmulatePrinting"/>), the machine state the macros read
/// back (<see cref="FakeFirmware.FakeFirmware.EmulateMachine"/>) and events (<see cref="FakeFirmware.FakeFirmware.RaiseEvent"/>), whose macros RRF runs on
/// the Autopause channel (GCodes.cpp:703-708, GCodes3.cpp:1605-1658 at RRF 00da63feb). There is no motion, so a scenario that needs a running job holds
/// the first move of the job body (<see cref="HoldJobMove"/>) until the step under test has happened. The job invariants of U3
/// (<see cref="JobInvariants"/>) are checked after the steps and at the end
/// </remarks>
public abstract class ChxJobScenario
{
    /// <summary>
    /// File name of the scenario job below gcodes/
    /// </summary>
    protected const string JobFile = "chx-scenario.gcode";

    /// <summary>
    /// First move of the job body, see <see cref="HoldJobMove"/>
    /// </summary>
    protected const string FirstJobMove = "G53 G1 X840 Y20 E1.2 F1800";

    /// <summary>
    /// Echo of the last job line, which tells that the job ran to its end
    /// </summary>
    protected const string JobEndEcho = "chx scenario: job end reached";

    /// <summary>
    /// Scenario job: the start code of the lab job M-5 without its guards (src/LabPrinterTests/mfm-recovery-job.py), T0 with its tool change macros,
    /// moves at machine Z 150 and an echo at the end. RRF runs start.g before it, and print_end and stop.g after it
    /// </summary>
    protected static readonly string JobContent = string.Join('\n',
        "M568 P0 R160 S220 A2",
        "M83",
        "G90",
        "T0",
        "G53 G1 Z150 F1800",
        "G53 G1 X800 Y20 F18000",
        "M400",
        FirstJobMove,
        "G53 G1 X840 Y60 E1.2",
        "G53 G1 X800 Y60 E1.2",
        "G53 G1 X800 Y20 E1.2",
        "M400",
        $"echo \"{JobEndEcho}\"",
        string.Empty);

    private FakeFirmwareHost? _host;
    private JobInvariants? _invariants;
    private IpcLog? _log;
    private readonly HashSet<(CodeChannel Channel, string Text)> _heldCodes = [];
    private readonly HashSet<string> _holdingCommands = [];

    /// <summary>
    /// Host of the scenario
    /// </summary>
    protected FakeFirmwareHost Host => _host!;

    /// <summary>
    /// Fake firmware of the scenario
    /// </summary>
    protected FakeFirmware.FakeFirmware Firmware => Host.Firmware;

    /// <summary>
    /// Job processor of DSF
    /// </summary>
    protected JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

    /// <summary>
    /// Job invariants of U3
    /// </summary>
    protected JobInvariants Invariants => _invariants!;

    /// <summary>
    /// DSF log from the start of the host
    /// </summary>
    protected IpcLog Log => _log!;

    [TearDown]
    public async Task TearDown()
    {
        if (_host is not null)
        {
            if (TestContext.CurrentContext.Result.Outcome.Status == NUnit.Framework.Interfaces.TestStatus.Failed && _log is not null)
            {
                TestContext.Out.WriteLine(string.Join(Environment.NewLine, _log.Entries.Select(entry => entry.ToString())));
                TestContext.Out.WriteLine(string.Join(Environment.NewLine, _host.Firmware.GetExecutedCodes().Select(code => $"{code.Channel}: {code.Text}")));
            }
            await _host.DisposeAsync();
            _host = null;
        }
    }

    /// <summary>
    /// Start the host with the lab printer model of U11, deploy the pinned configuration and attach the invariants
    /// </summary>
    /// <param name="changeModel">Change of the object model for the scenario, e.g. a global that a macro reads</param>
    protected async Task StartAsync(Action<JsonObject>? changeModel = null)
    {
        lock (_heldCodes)
        {
            // NUnit runs all tests of a fixture on one instance
            _heldCodes.Clear();
            _holdingCommands.Clear();
        }
        JsonObject model = MfmRecoveryJobVirtual.PrepareModel();
        changeModel?.Invoke(model);
        _host = await FakeFirmwareHost.StartAsync(configureFirmware: firmware =>
        {
            firmware.EmulatePrinting = true;
            firmware.LoadObjectModel(model);
            firmware.EmulateMachine = true;
        }, configureSettings: settings => settings.BufferedPrintCodes = 1);
        _invariants = JobInvariants.Attach(Host);
        _log = IpcLog.Attach(Host);
        ChxConfig.Deploy(Host.BaseDirectory);
    }

    /// <summary>
    /// Lines of a deployed file of the configuration, with the line number and CRC that the image gives them (line i of the pin is line i of the
    /// deployed file, gcode_crc.py keeps the lines). The other lines up to the last one of the excerpt are left empty, so each line keeps its position:
    /// DSF expects the line number of a line to follow the one before (ParserAsync.cs:219-230). The excerpt is shifted left by the smallest indentation
    /// of its G-code lines, so a part of a block runs at the base level
    /// </summary>
    /// <param name="file">Path relative to the configuration, e.g. "sys/start.g"</param>
    /// <param name="ranges">Line ranges, the first line is 1, both ends included</param>
    /// <returns>Text of the excerpt</returns>
    protected string Excerpt(string file, params (int First, int Last)[] ranges)
    {
        string[] lines = System.IO.File.ReadAllLines(Path.Combine(Host.BaseDirectory, file));
        Assert.That(lines, Has.Length.EqualTo(ChxConfig.ReadLines(file).Length), $"The deployed {file} has other lines than the pin");
        string[] excerpt = new string[ranges.Max(range => range.Last)];
        Array.Fill(excerpt, string.Empty);
        foreach ((int first, int last) in ranges)
        {
            Array.Copy(lines, first - 1, excerpt, first - 1, last - first + 1);
        }
        int indent = excerpt.Where(line => line.TrimStart().Length > 0 && !line.TrimStart().StartsWith(';')).Min(line => line.Length - line.TrimStart().Length);
        return string.Join('\n', excerpt.Select(line => (line.Length - line.TrimStart().Length >= indent) ? line[indent..] : line.TrimStart())) + '\n';
    }

    /// <summary>
    /// Replace a deployed macro by its job control part: the given line ranges of the deployed file, after checking that the pin has the job control
    /// code of the inventory at the given line
    /// </summary>
    /// <param name="file">Path relative to the configuration, e.g. "sys/driver-error.g"</param>
    /// <param name="codeLine">Line of the job control code in the pin, as listed in <see cref="JobControlInventory"/></param>
    /// <param name="code">Job control code at that line, e.g. "M25"</param>
    /// <param name="ranges">Line ranges of the excerpt</param>
    /// <returns>Text of the excerpt</returns>
    protected string WriteExcerpt(string file, int codeLine, string code, params (int First, int Last)[] ranges)
    {
        string pinLine = ChxConfig.ReadLines(file)[codeLine - 1].Split(';', 2)[0].Trim();
        Assert.That(pinLine.Split(' ')[0], Is.EqualTo(code), $"{file}:{codeLine} of the pin is not {code}, update the scenario with JobControlInventory");
        string text = Excerpt(file, ranges);
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, file), text);
        return text;
    }

    /// <summary>
    /// Write the scenario job and start it with M32
    /// </summary>
    /// <param name="content">Job content</param>
    protected async Task StartJobAsync(string? content = null)
    {
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", JobFile), content ?? JobContent);
        Assert.That(await Host.ExecuteAsync($"M32 \"{JobFile}\""), Does.StartWith($"File {JobFile} selected for printing"));
    }

    /// <summary>
    /// Hold a code in RRF until <see cref="Release"/> or a pause or abort drops it: the code does not finish, as a move does while it runs. The scenario
    /// owns the test handler of the command then (<see cref="FakeFirmware.FakeFirmware.OnCode"/>)
    /// </summary>
    /// <param name="channel">Channel of the code</param>
    /// <param name="command">Command the handler is registered for (<see cref="FakeCode.Command"/>), "G1" for "G53 G1 ..."</param>
    /// <param name="text">Text of the code as RRF gets it, without line number and CRC</param>
    protected void Hold(CodeChannel channel, string command, string text)
    {
        lock (_heldCodes)
        {
            _heldCodes.Add((channel, text));
            if (!_holdingCommands.Add(command))
            {
                return;
            }
        }
        Firmware.OnCode(command, code =>
        {
            lock (_heldCodes)
            {
                return _heldCodes.Contains((code.Channel, code.Text)) ? FakeReply.NotFinished : null;
            }
        });
    }

    /// <summary>
    /// Let a held code finish
    /// </summary>
    protected void Release(CodeChannel channel, string text)
    {
        lock (_heldCodes)
        {
            _heldCodes.Remove((channel, text));
        }
    }

    /// <summary>
    /// Hold <see cref="FirstJobMove"/>, so that the job is running when the step under test happens
    /// </summary>
    protected void HoldJobMove() => Hold(CodeChannel.File, "G1", FirstJobMove);

    /// <summary>
    /// Let <see cref="FirstJobMove"/> finish
    /// </summary>
    protected void ReleaseJobMove() => Release(CodeChannel.File, FirstJobMove);

    /// <summary>
    /// Wait until RRF executes a code on a channel
    /// </summary>
    protected bool WaitForExecuted(CodeChannel channel, string text, TimeSpan? timeout = null) =>
        Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(channel).Any(code => code.Text == text), timeout ?? TimeSpan.FromSeconds(30));

    /// <summary>
    /// Wait until the job runs its body, which RRF holds at <see cref="FirstJobMove"/>
    /// </summary>
    protected void WaitForJobBody()
    {
        Assert.That(WaitForExecuted(CodeChannel.File, FirstJobMove), Is.True, $"The job did not reach its body, RRF is {Firmware.ObjectModel.GetString("state.status")}");
        Assert.That(Firmware.GetCurrentCode(CodeChannel.File)?.Text, Is.EqualTo(FirstJobMove), "RRF does not hold the first move of the job");
    }

    /// <summary>
    /// Wait until DSF and RRF have paused the job
    /// </summary>
    protected async Task WaitForPauseAsync()
    {
        bool paused = Firmware.WaitUntil(firmware => firmware.PauseState == FakePauseState.Paused, TimeSpan.FromSeconds(30)) && await WaitForAsync(() => Jobs.IsPaused);
        Assert.That(paused, Is.True, $"The job was not paused, RRF is {Firmware.ObjectModel.GetString("state.status")}, DSF {(Jobs.IsPaused ? "paused" : "not paused")}");
    }

    /// <summary>
    /// The operator resumes the paused job from DWC (J7): the held move is let go and M24 runs on HTTP, which replies "Printing resumed" once resume.g
    /// has ended (GCodes4.cpp:748-752 at RRF 00da63feb). Then the invariants are checked
    /// </summary>
    protected async Task ResumeFromHttpAsync()
    {
        ReleaseJobMove();
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("Printing resumed\n"));
        await Invariants.AssertStepAsync("resumed by the operator");
    }

    /// <summary>
    /// Wait until the job has ended in DSF and RRF, RRF is idle and DSF has logged RRF's message about the end of the print ("Finished printing file"
    /// or "Cancelled printing file", GCodes.cpp:5109-5111 at RRF 00da63feb). The message reaches DSF with a later transfer than the state, e.g. after
    /// the PrintStopped of an aborted job
    /// </summary>
    protected async Task WaitForJobEndAsync()
    {
        bool ended = await WaitForAsync(() => !Jobs.IsFileSelected, TimeSpan.FromSeconds(30)) &&
            Firmware.WaitUntil(firmware => !firmware.IsPrinting && firmware.ObjectModel.GetString("state.status") == "idle", FakeFirmwareHost.DefaultTimeout);
        Assert.That(ended, Is.True, $"The job did not end, DSF {(Jobs.IsPaused ? "keeps it paused" : "runs it")}, RRF is {Firmware.ObjectModel.GetString("state.status")}, " +
            $"File: {string.Join(", ", Firmware.GetBusyReasons(CodeChannel.File))}");
        Assert.That(await WaitForAsync(() => Messages.Any(message => message.StartsWith("Finished printing file ", StringComparison.Ordinal) ||
            message.StartsWith("Cancelled printing file ", StringComparison.Ordinal))), Is.True, "DSF logged no message of RRF about the end of the print");
    }

    /// <summary>
    /// Messages of the DSF log, trimmed
    /// </summary>
    protected string[] Messages => [.. Log.Entries.Select(entry => entry.Message.TrimEnd())];

    /// <summary>
    /// Texts of the codes that RRF has executed on a channel
    /// </summary>
    protected string[] ExecutedCodes(CodeChannel channel) => [.. Firmware.GetExecutedCodes(channel).Select(code => code.Text)];

    /// <summary>
    /// Wait for a condition
    /// </summary>
    protected static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? FakeFirmwareHost.DefaultTimeout);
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
}
