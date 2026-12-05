using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Chx.JobPatterns;

/// <summary>
/// J9 of design/job-path-regression-plan.md: a filament change in a paused job. The filament runs out, filament-error.g pauses the job, the MFM
/// auto-recovery of pause.g fails, and the operator starts the flow maintenance/change-filament from the pause controls of the CHX 350 UI (front matter
/// "page: [start, job]", change-filament:5), which DWC sends as a plain M98 on HTTP (CHX CLAUDE.md, "Flows in the CHX 350 UI"). The flow unloads the old
/// filament and loads a different shipped profile with the sequence of DWC's filament menu, T0, M702, M701 S, M703 (change-filament:141-212). The load
/// (filament/on-config.g, load-procedure.g) waits for the hand feed, calibrates the e-steps of the new filament (calibration/e-steps C0) and writes them
/// to the new profile. The flow hands the job back with no tool selected (change-filament:217-218). The operator resumes it with M24, resume.g
/// re-selects the tool with T R1, whose tpost0.g applies the new profile and its e-steps file, and the job runs to its end
/// </summary>
/// <remarks>
/// <para>
/// All macros are the full macros of the pin, only the job is the scenario's. The old filament is the one of the lab printer ("PLA NX2 matt 0.8mm",
/// <see cref="ChxConfig.LabPrinterStartModel"/>), which the scenario gives the e-steps file the lab printer would have from its last load (M92 E801, the
/// lab model's value). The new one is the shipped "Meltingplot PA6 CF HT 0.8mm", whose profile has no calibration files yet.
/// </para>
/// <para>
/// The filament monitor follows the feed (<see cref="FakeFirmware.FakeFirmware.FollowFilamentFeed"/>). The physics of the scenario: the gear takes 801
/// steps per mm of the old filament and <see cref="NewTrueStepsPerMm"/> of the new one, so the monitor measures the configured e-steps divided by these
/// per commanded mm: 100 % for the old filament, 95 % for the new one until the calibration has set its e-steps, and 100 % after it. The filament runs
/// out at <see cref="ChxJobScenario.FirstJobMove"/>: the monitor measures nothing from then on and the test raises the filament error of the
/// toolboard, P4 "too little movement" (FilamentMonitor.cpp:487 at RRF 00da63feb). The operator pushes the new filament into the tube at the first poll
/// of the feed loop of load-procedure.g (G4 P250 at :97).
/// </para>
/// <para>
/// The operator answers the prompts as DWC shows them (<see cref="FakeFirmwareHost.AnswerMessageBoxes"/>): the preselected answer, except the material,
/// the offer of nozzle parameters for the new profile (create-nozzle-file.g:65) and the offer of material data (create-material-file.g:43), which the
/// operator declines with "Not now", so the profile's own values stand.
/// </para>
/// <para>
/// Not checked: the spool booking of the change (unload-procedure.g:69-70, spool/confirm.g), because its baseline comes from the samples of daemon.g and
/// trigger8.g, which this scenario does not run (EmulateDaemon and EmulateExpressionTriggers of the fake firmware are off);
/// the heater limit of the new profile (M143 H1 S350 in its config-override.g), because the fake does not emulate M143
/// (<see cref="FakeFirmware.FakeFirmware.EmulateMachine"/>); the NLE calibration, which load-procedure.g:250-254 leaves out while a job is loaded;
/// global.filament_max_flow_rate, which the new profile does not set (no nozzle file, none in its config-override.g), so the old profile's 35 stays,
/// and which only calibration/nle:130 reads.
/// </para>
/// </remarks>
[TestFixture]
public class J9FilamentChange : ChxJobScenario
{
    /// <summary>
    /// Filament of the lab printer
    /// </summary>
    private const string OldFilament = "PLA NX2 matt 0.8mm";

    /// <summary>
    /// Shipped profile the operator loads instead
    /// </summary>
    private const string NewFilament = "Meltingplot PA6 CF HT 0.8mm";

    /// <summary>
    /// The flow of the CHX 350 UI
    /// </summary>
    private const string ChangeFilamentMacro = "0:/macros/meltingplot/maintenance/change-filament";

    /// <summary>
    /// Calibration key of the lab printer's tool 0: filament diameter 2.85 and nozzle 0.40 (filament-profile/calibration-key.g)
    /// </summary>
    private const string CalibrationKey = "2.85-0.40";

    /// <summary>
    /// E-steps of the old filament, the value of the lab model
    /// </summary>
    private const double OldStepsPerMm = 801;

    /// <summary>
    /// True steps per mm of the new filament: the extruder feeds it 5 % short at the old filament's e-steps
    /// </summary>
    private const double NewTrueStepsPerMm = OldStepsPerMm / 0.95;

    /// <summary>
    /// E-steps the calibration writes for the new filament: floor(steps/mm / average flow) with a flow of 95 % (calibration/e-steps:266)
    /// </summary>
    private const double NewStepsPerMm = 843;

    /// <summary>
    /// Filament the operator pushes into the tube until the extruder gear takes it, in mm
    /// </summary>
    private const double HandFeed = 20;

    /// <summary>
    /// Message of the failed auto-recovery: the monitor measured nothing (mfm-recovery.g:62-64)
    /// </summary>
    private const string RecoveryFailed = "MFM: auto-recovery FAILED (avg 0%, last 0%) — real issue";

    /// <summary>
    /// Echo of load-procedure.g:254, which the CHX sends on purpose while a job is loaded. DSF logs it as a message of RRF at level Information
    /// </summary>
    private const string NleWarning = "Warning: unable to create NLE calibration while printjob is running! Manually run the calibration/nle macro.";

    /// <summary>
    /// Known warning H2 of DSF (design/sbc-link-v8-catalogue.md, Q12 of design/sbc-link-v8-requirements.md: watched, not fixed): a code that DSF read
    /// ahead in a macro asks for a flush after M99 has ended the macro, finds no stack level of its file and falls back to the caller's
    /// (Link/Channel/Processor.cs:724-763, mechanism in design/open-findings.md, MS2). Here it comes after the M99 of spool/read-catalog.g:32 and of
    /// filament-error.g:158, in some runs only
    /// </summary>
    private const string FlushFallbackWarning = "Failed to find suitable stack level for flush request, falling back to current one";

    /// <summary>
    /// Last move of the job, held while the monitor's reading is checked: once the job has ended the monitor no longer measures and reports no live
    /// data (D3E FM:318-326, Duet3DFilamentMonitor.cpp:41-44 at RRF 00da63feb)
    /// </summary>
    private const string LastJobMove = "G53 G1 X800 Y40 E6";

    /// <summary>
    /// Job of the scenario: <see cref="ChxJobScenario.JobContent"/> with 40 mm printed before <see cref="ChxJobScenario.FirstJobMove"/>, so that the
    /// pause snapshot of the extruder position (pause.g:28-30) lies more than 30 mm above the position after the change (resume.g:14-17), as in a real job,
    /// and with 36 mm printed after it, so that the monitor calibrates again after the resume (10 mm, D3E RMFM:501-515) and then compares
    /// </summary>
    private static readonly string Job = string.Join('\n',
        "M568 P0 R160 S220 A2",
        "M83",
        "G90",
        "T0",
        "G53 G1 Z150 F1800",
        "G53 G1 X800 Y20 F18000",
        "M400",
        "G53 G1 X840 Y20 E10 F1800",
        "G53 G1 X840 Y60 E10",
        "G53 G1 X800 Y60 E10",
        "G53 G1 X800 Y20 E10",
        FirstJobMove,
        "G53 G1 X840 Y60 E6",
        "G53 G1 X800 Y60 E6",
        "G53 G1 X800 Y20 E6",
        "G53 G1 X840 Y20 E6",
        "G53 G1 X840 Y40 E6",
        LastJobMove,
        "M400",
        $"echo \"{JobEndEcho}\"",
        string.Empty);

    /// <summary>
    /// Where the job paused: the position before <see cref="ChxJobScenario.FirstJobMove"/>, which the pause drops, with U at its maximum
    /// </summary>
    private static readonly double[] PausePosition = [800, 20, 150, 422];

    /// <summary>
    /// Answers of the operator: unload and change instead of an empty spool, the new profile in the material choice, "Not now" for the offers of nozzle
    /// parameters and material data, otherwise what DWC preselects
    /// </summary>
    private static MessageBoxAnswer? Operator(MessageBox box)
    {
        if (box.Title == "Spule leer?")
        {
            // change-filament:75, K{"Spule leer","Entladen und wechseln"}: in a pause DWC preselects the empty spool, which pushes the rest of the old
            // filament through the nozzle instead of unloading it. This scenario changes a filament that is not used up
            return MessageBoxAnswer.Choice(1);
        }
        if (box.Title == "Material wählen")
        {
            // change-filament:120
            int index = box.Choices?.IndexOf(NewFilament) ?? -1;
            return (index >= 0) ? MessageBoxAnswer.Choice(index) : null;
        }
        if (box.Title.StartsWith("Filament/nozzle ", StringComparison.Ordinal) && box.Mode == MessageBoxMode.MultipleChoice)
        {
            // create-nozzle-file.g:65, K{"Enter values","Use defaults","Not now"}
            return MessageBoxAnswer.Choice(2);
        }
        if (box.Title == "Material data")
        {
            // create-material-file.g:43, K{"Enter values","Not now"}
            return MessageBoxAnswer.Choice(1);
        }
        return FakeMessageBoxAnswerer.AcceptDefaults(box);
    }

    /// <summary>
    /// Outcome of the run up to the resume, see <see cref="ChangeFilamentInThePauseAsync"/>
    /// </summary>
    /// <param name="Answerer">Operator</param>
    /// <param name="Reply">Reply of the flow</param>
    private sealed record FilamentChange(FakeMessageBoxAnswerer Answerer, string Reply);

    private string OldEStepsFile => Path.Combine(Host.BaseDirectory, "filaments", OldFilament, $"config-auto-esteps-{CalibrationKey}.g");

    private string NewEStepsFile => Path.Combine(Host.BaseDirectory, "filaments", NewFilament, $"config-auto-esteps-{CalibrationKey}.g");

    private double Number(string path) => Firmware.ObjectModel.GetNumber(path) ?? double.NaN;

    /// <summary>
    /// Let the monitor measure what the extruder feeds of the new filament at the e-steps configured now
    /// </summary>
    private void FeedNewFilament() => Firmware.FollowFilamentFeed(0, Number("move.extruders[0].stepsPerMm") / NewTrueStepsPerMm);

    /// <summary>
    /// Run the job until the filament runs out and the job is paused, then let the operator run the flow on HTTP. The job stays paused, the first move
    /// is held for the resume
    /// </summary>
    /// <param name="beforeRunOut">What the operator does while the job prints, before the filament runs out</param>
    private async Task<FilamentChange> ChangeFilamentInThePauseAsync(Func<Task>? beforeRunOut = null)
    {
        await StartAsync();
        System.IO.File.WriteAllText(OldEStepsFile, $"; e-steps of the lab printer's last load (scenario J9)\nM92 E{OldStepsPerMm}\n");
        string oldEStepsFile = System.IO.File.ReadAllText(OldEStepsFile);
        Assert.That(System.IO.File.Exists(NewEStepsFile), Is.False, "The shipped profile has e-steps already");

        Firmware.FollowFilamentFeed(0, 1.0);
        HoldJobMove();
        await StartJobAsync(Job);
        WaitForJobBody();
        Assert.Multiple(() =>
        {
            Assert.That(Firmware.ObjectModel.GetString("move.extruders[0].filament"), Is.EqualTo(OldFilament));
            Assert.That(Number("move.extruders[0].stepsPerMm"), Is.EqualTo(OldStepsPerMm), "tpost0.g:31-36 loads the e-steps file of the old filament");
            Assert.That(Number("sensors.filamentMonitors[0].avgPercentage"), Is.EqualTo(100), "The monitor compares the old filament");
        });
        if (beforeRunOut is not null)
        {
            await beforeRunOut();
        }

        FakeMessageBoxAnswerer answerer = Host.AnswerMessageBoxes(Operator);

        // The filament runs out
        Firmware.FollowFilamentFeed(0, 0.0);
        Assert.That(Firmware.RaiseEvent(FakeEventType.FilamentError, 0, 4, "too little movement", 20), Is.True);
        await WaitForPauseAsync();
        Assert.That(Firmware.WaitUntil(firmware => firmware.IsIdle(CodeChannel.Autopause) && firmware.MessageBoxCount == 0, FakeFirmwareHost.DefaultTimeout), Is.True,
            "filament-error.g did not end or its box is still open");
        await Invariants.AssertStepAsync("paused after the filament ran out");
        Assert.Multiple(() =>
        {
            Assert.That(Messages, Has.One.EqualTo(RecoveryFailed));
            Assert.That(Number("global.mfm_recovery_result"), Is.EqualTo(2));
            Assert.That(answerer.Answered.Select(answered => answered.Box.Message), Has.One.EqualTo("Filament Sensor 0: issue confirmed. Check filament and resume."),
                "The S1 box of filament-error.g:155, which the operator closes");
        });

        // The operator pushes the new filament into the tube when load-procedure.g polls the monitor for the first time
        bool fed = false;
        Firmware.OnCode("G4", code =>
        {
            if (!fed && code.Channel == CodeChannel.HTTP && code.Text == "G4 P250")
            {
                fed = true;
                FeedNewFilament();
                Firmware.FeedFilamentByHand(0, HandFeed);
            }
            return null;
        });

        string reply = await Host.ExecuteAsync($"M98 P\"{ChangeFilamentMacro}\"", CodeChannel.HTTP, TimeSpan.FromSeconds(60));
        TestContext.Out.WriteLine("Reply of the flow:\n" + reply);
        TestContext.Out.WriteLine("Boxes answered by the operator:\n" + string.Join('\n', answerer.Answered.Select(answered =>
            $"  {answered.Box.Title} (mode {(int)answered.Box.Mode}): {answered.Box.Message} -> {answered.Code}")));
        TestContext.Out.WriteLine($"Most nested macros on HTTP: {Firmware.GetMaxStackDepth(CodeChannel.HTTP)}");
        Assert.That(answerer.Fault, Is.Null, "The operator gave an answer DWC cannot give");
        Assert.That(fed, Is.True, "load-procedure.g did not poll the monitor");
        Assert.That(System.IO.File.ReadAllText(OldEStepsFile), Is.EqualTo(oldEStepsFile), "The e-steps of the old filament changed");
        return new FilamentChange(answerer, reply);
    }

    /// <summary>
    /// Check the machine state that the new profile sets: the filament, e-steps, pressure advance, firmware retraction and heater feedforward of its
    /// config-override.g, which its config.g applies with every M703 (tpost0.g:24), and the filament monitor that end-mfm-calibration.g leaves
    /// (machine-override M591 P3 ... S1 D0 R60:180 E5 L25.3)
    /// </summary>
    private void AssertNewProfile(string step)
    {
        Assert.Multiple(() =>
        {
            Assert.That(Firmware.ObjectModel.GetString("move.extruders[0].filament"), Is.EqualTo(NewFilament), step);
            Assert.That(Number("move.extruders[0].stepsPerMm"), Is.EqualTo(NewStepsPerMm), $"{step}: e-steps");
            Assert.That(Number("move.extruders[0].pressureAdvance"), Is.EqualTo(0.035), $"{step}: M572 D0 S0.035");
            Assert.That(Number("tools[0].retraction.length"), Is.EqualTo(0.8), $"{step}: M207 S0.8");
            Assert.That(Number("tools[0].retraction.extraRestart"), Is.Zero, $"{step}: M207 R0");
            Assert.That(Number("tools[0].retraction.zHop"), Is.Zero, $"{step}: M207 Z0");
            Assert.That(Number("tools[0].feedForwardPwm[0]"), Is.EqualTo(0.03), $"{step}: M309 P0 S0.03");
            Assert.That(Number("tools[0].feedForwardTemp[0]"), Is.EqualTo(8), $"{step}: M309 P0 T8");
            Assert.That(Number("tools[0].active[0]"), Is.EqualTo(275), $"{step}: active temperature of the new temps.g");
            Assert.That(Number("tools[0].standby[0]"), Is.EqualTo(160), $"{step}: standby temperature of the new temps.g");
            Assert.That(Number("sensors.filamentMonitors[0].enableMode"), Is.EqualTo(1), $"{step}: monitor enabled while printing");
            Assert.That(Firmware.ObjectModel.GetBool("sensors.filamentMonitors[0].configured.allMoves"), Is.False, $"{step}: monitor on printing moves only");
            Assert.That(Number("sensors.filamentMonitors[0].configured.sampleDistance"), Is.EqualTo(5), $"{step}: monitor E5");
            Assert.That(Number("sensors.filamentMonitors[0].configured.mmPerRev"), Is.EqualTo(25.3), $"{step}: monitor L25.3");
            Assert.That(Number("sensors.filamentMonitors[0].configured.percentMin"), Is.EqualTo(60), $"{step}: monitor R60:180");
            Assert.That(Number("sensors.filamentMonitors[0].configured.percentMax"), Is.EqualTo(180), $"{step}: monitor R60:180");
            Assert.That(Firmware.ObjectModel.GetBool("global.mfm_ignore_events"), Is.False, $"{step}: filament errors are on again");
        });
    }

    /// <summary>
    /// Nothing the fake does not emulate, no open box and no DSF log entry at Warning or above except the known <see cref="FlushFallbackWarning"/>, and
    /// the macros stayed within the stack of RRF (MaxStackDepth 10, Configuration.h:243 at RRF 00da63feb)
    /// </summary>
    private void AssertClean(string step)
    {
        TestContext.Out.WriteLine($"{step}: {Log.Entries.Count(entry => entry.Message.TrimEnd() == FlushFallbackWarning)} x \"{FlushFallbackWarning}\"");
        Assert.Multiple(() =>
        {
            Assert.That(Firmware.GetUnemulated(), Is.Empty, step);
            Assert.That(Firmware.GetSentPackets().Where(packet => packet.Text.Contains(FakeExpressionContext.GapPrefix, StringComparison.Ordinal)).Select(packet => packet.Text),
                Is.Empty, step);
            Assert.That(Firmware.MessageBoxCount, Is.Zero, $"{step}: open message box");
            Assert.That(Log.Entries.Where(entry => entry.Level >= LogLevel.Warning && entry.Message.TrimEnd() != FlushFallbackWarning).Select(entry => entry.ToString()),
                Is.Empty, step);
            Assert.That(Firmware.GetMaxStackDepth(CodeChannel.HTTP), Is.LessThanOrEqualTo(10), $"{step}: macro nesting on HTTP");
            Assert.That(Messages.Where(message => message.Contains("stack overflow", StringComparison.Ordinal)), Is.Empty, step);
        });
    }

    /// <summary>
    /// The operator resumes from DWC while the first move of the job is still held, so the state that resume.g leaves can be read before the job moves
    /// on. M24 on HTTP replies once resume.g has ended (GCodes4.cpp:748-752 at RRF 00da63feb)
    /// </summary>
    private async Task ResumeHoldingTheJobAsync()
    {
        Assert.That(await Host.ExecuteAsync("M24", CodeChannel.HTTP, TimeSpan.FromSeconds(30)), Is.EqualTo("Printing resumed\n"));
        await Invariants.AssertStepAsync("resumed by the operator");
    }

    /// <summary>
    /// The filament runs out, the operator changes to another profile in the pause and resumes: the new profile, its calibrated e-steps and its
    /// temperatures stand after the load and after the resume, the job resumes at the pause position with the MFM state of an operator resume, and it
    /// runs to its end with the monitor reading 100 %
    /// </summary>
    [Test]
    public async Task FilamentChangeInThePauseResumesWithTheNewProfile()
    {
        FilamentChange change = await ChangeFilamentInThePauseAsync();

        // After the load, the job still paused
        await Invariants.AssertStepAsync("filament changed");
        Assert.Multiple(() =>
        {
            // The echoes of a macro reach DSF as messages of RRF, which DSF logs; the reply of the M98 stays empty
            Assert.That(change.Reply.Trim(), Is.Empty);
            Assert.That(Messages, Has.One.EqualTo($"Filament change on T0 finished: {NewFilament}"), "change-filament:222");
            Assert.That(Messages, Has.One.EqualTo(";; Completed"), "change-filament:225");
            Assert.That(Messages.Where(message => message.StartsWith("Error", StringComparison.Ordinal)), Is.Empty);
            Assert.That(Messages, Has.One.EqualTo(NleWarning), "load-procedure.g:250-254 leaves the NLE calibration out while a job is loaded");
            Assert.That(change.Answerer.Answered.Select(answered => answered.Box.Title), Does.Contain("Material wählen"));
            Assert.That(System.IO.File.ReadAllText(NewEStepsFile), Does.Contain($"M92 E{NewStepsPerMm}\n"), "calibration/e-steps:286-287 writes the new profile's e-steps");
            Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.Paused));
            Assert.That(Number("state.currentTool"), Is.EqualTo(-1), "change-filament:217-218 hands the job back with no tool selected");
            Assert.That(Firmware.ObjectModel.GetString("tools[0].state"), Is.EqualTo("standby"));
            Assert.That(Firmware.ObjectModel.GetBool("global.filament_load_failed"), Is.False);
            Assert.That(Firmware.ObjectModel.GetString("global.filament_load_dispatched"), Is.EqualTo(NewFilament));
            // The old filament was unloaded at 220 °C, below the 260 °C from which load-procedure.g:74-78 purges at 280 °C
            Assert.That(Number("global.last_filament_temp"), Is.EqualTo(220), "unload-procedure.g:23");
            Assert.That(Messages.Where(message => message.StartsWith("Previous filament was unloaded at", StringComparison.Ordinal)), Is.Empty);
        });
        AssertNewProfile("after the load");
        AssertClean("after the load");

        // The operator resumes. The extruder now feeds the new filament at its calibrated e-steps
        FeedNewFilament();
        await ResumeHoldingTheJobAsync();
        int heater = (int)Number("tools[0].heaters[0]");
        Assert.Multiple(() =>
        {
            Assert.That(Number("state.currentTool"), Is.Zero, "resume.g:19 T R1");
            Assert.That(Firmware.ObjectModel.GetString("tools[0].state"), Is.EqualTo("active"));
            Assert.That(Firmware.ObjectModel.GetString($"heat.heaters[{heater}].state"), Is.EqualTo("active"));
            Assert.That(Number($"heat.heaters[{heater}].active"), Is.EqualTo(275));
            Assert.That(Number("state.restorePoints[1].toolNumber"), Is.Zero);
            Assert.That(Enumerable.Range(0, PausePosition.Length).Select(axis => Number($"state.restorePoints[1].coords[{axis}]")), Is.EqualTo(PausePosition));
            Assert.That(Enumerable.Range(0, PausePosition.Length).Select(axis => Number($"move.axes[{axis}].userPosition")), Is.EqualTo(PausePosition),
                "resume.g:25-27 moves back to restore point 1");
            Assert.That(Firmware.ObjectModel.GetBool("tools[0].isRetracted"), Is.False, "resume.g:42 G11");
            Assert.That(Number("global.mfm_recovery_resume_pos"), Is.EqualTo(Number("move.extruders[0].position")), "resume.g:75");
            Assert.That(Number("global.mfm_recovery_relapses"), Is.Zero, "filament-error.g:153");
            Assert.That(Number("global.mfm_recovery_resume_time"), Is.Zero, "filament-error.g:152: an operator resume is no auto-recovery");
            Assert.That(Number("global.mfm_suppress_until"), Is.Zero, "resume.g:68-69: only while mfm_ignore_events");
            // The operator did not change the factors here, see FC1 for when they did
            Assert.That(Number("move.speedFactor"), Is.EqualTo(1));
            Assert.That(Number("move.extruders[0].factor"), Is.EqualTo(1));
        });
        AssertNewProfile("after the resume");
        TestContext.Out.WriteLine($"Extruder position after resume.g: {Number("move.extruders[0].position")}");

        // The job prints the new filament up to its last move, where the monitor compares it
        Hold(CodeChannel.File, "G1", LastJobMove);
        ReleaseJobMove();
        Assert.That(WaitForExecuted(CodeChannel.File, LastJobMove), Is.True, "The job did not reach its last move");
        Assert.Multiple(() =>
        {
            Assert.That(Number("sensors.filamentMonitors[0].avgPercentage"), Is.EqualTo(100), "The monitor compares the new filament after the resume");
            Assert.That(Number("sensors.filamentMonitors[0].lastPercentage"), Is.EqualTo(100));
        });

        // The job runs to its end
        Release(CodeChannel.File, LastJobMove);
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync(JobFile);
        Assert.Multiple(() =>
        {
            Assert.That(Messages, Has.One.EqualTo(JobEndEcho));
            Assert.That(Firmware.ObjectModel.GetString("move.extruders[0].filament"), Is.EqualTo(NewFilament));
            Assert.That(Number("move.extruders[0].stepsPerMm"), Is.EqualTo(NewStepsPerMm));
        });
        AssertClean("at the end of the job");
    }

    /// <summary>
    /// FC1: the operator has set the speed and extrusion factors of the job (M220, M221, DWC's sliders) before the filament runs out. RRF keeps both over
    /// a pause and a resume: it writes the speed factor only at its start (RawMove.cpp:217 at RRF 00da63feb), with M220 (GCodes2.cpp:2894-2896) and from
    /// a direct LCD (GCodes.cpp:6149), the extrusion factors only at its start (GCodes.cpp:259), with M221 (GCodes2.cpp:2935-2939, GCodes3.cpp:1190-1193)
    /// and from a direct LCD (GCodes.cpp:6157). The e-steps calibration of the load resets both to 100 % (calibration/e-steps:206-207) and does not set
    /// them back, so the job resumes at 100 % speed and flow
    /// </summary>
    [Test, Explicit("FC1: calibration/e-steps:206-207 resets the operator's M220 and M221 to 100 % and does not restore them, so the job resumes after a filament change at 100 %")]
    public async Task OperatorSpeedAndExtrusionFactorsSurviveTheFilamentChange()
    {
        await ChangeFilamentInThePauseAsync(async () =>
        {
            await Host.ExecuteAsync("M220 S80");
            await Host.ExecuteAsync("M221 D0 S95");
            Assert.That(Number("move.speedFactor"), Is.EqualTo(0.8));
            Assert.That(Number("move.extruders[0].factor"), Is.EqualTo(0.95));
        });
        AssertNewProfile("after the load");

        FeedNewFilament();
        await ResumeHoldingTheJobAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Number("move.speedFactor"), Is.EqualTo(0.8), "M220 S80 of the operator");
            Assert.That(Number("move.extruders[0].factor"), Is.EqualTo(0.95), "M221 D0 S95 of the operator");
        });

        ReleaseJobMove();
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync(JobFile);
    }

    /// <summary>
    /// FC2: resume.g re-primes the new filament by the length of the new profile's firmware retraction more than in a normal pause. In a normal pause
    /// pause.g retracts G10 (the length of M207) and 12.5 mm (pause.g:7-8) and resume.g primes G11 (length plus the extra R) and the deficit of 12.7 mm
    /// (resume.g:42-46, peak at pause.g:30), 0.2 mm plus R more than it retracted. After a filament change the new filament was primed by the e-steps
    /// calibration and retracted by 12.5 mm only (load-procedure.g:256), but the tool is still firmware-retracted from pause.g:7: RRF sets and clears the
    /// flag only with G10 and G11 (GCodes.cpp:4853 at RRF 00da63feb), at the end of a print (GCodes.cpp:5013) and when the tool is created (Tool.cpp:239);
    /// a tool change drops only the Z hop (GCodes4.cpp:427-430). So resume.g's G11 unretracts the new profile's 0.8 mm on top of the full 12.7 mm, which it
    /// re-primes because M92 E zeroed the extruder position during the change (resume.g:14-17)
    /// </summary>
    [Test, Explicit("FC2: after a filament change resume.g's G11 unretracts a G10 of the old filament, so the new filament is re-primed by the new profile's retraction length more than in a normal pause")]
    public async Task ResumeAfterAFilamentChangeRePrimesLikeANormalPause()
    {
        await ChangeFilamentInThePauseAsync();
        Assert.That(Firmware.ObjectModel.GetBool("tools[0].isRetracted"), Is.True, "The tool is still retracted from pause.g:7");

        double? positionBeforeUnretract = null;
        Firmware.OnCode("G11", code =>
        {
            if (code.Channel == CodeChannel.HTTP)
            {
                positionBeforeUnretract ??= Number("move.extruders[0].position");
            }
            return null;
        });
        FeedNewFilament();
        await ResumeHoldingTheJobAsync();
        Assert.That(positionBeforeUnretract, Is.Not.Null, "resume.g did not unretract");

        double rePrimed = Number("move.extruders[0].position") - positionBeforeUnretract!.Value;
        double overPrime = rePrimed - 12.5;
        double normalOverPrime = 12.7 - 12.5 + Number("tools[0].retraction.extraRestart");
        TestContext.Out.WriteLine($"Re-primed {rePrimed} mm after the 12.5 mm retraction of load-procedure.g:256, {overPrime} mm more; a normal pause: {normalOverPrime} mm more");
        Assert.That(overPrime, Is.EqualTo(normalOverPrime).Within(1e-6), "Re-prime beyond the retraction, compared with a normal pause of the same profile");

        ReleaseJobMove();
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync(JobFile);
    }
}
