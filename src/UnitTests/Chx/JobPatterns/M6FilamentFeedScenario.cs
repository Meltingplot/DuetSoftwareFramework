using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DuetAPI;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Chx.JobPatterns;

/// <summary>
/// M-6 of design/job-path-regression-plan.md (L5) as a unit scenario: a print with too little feed from wrong e-steps, once a false alarm that the MFM
/// auto-recovery resumes and once a real fault that stays paused until the operator resumes. The job runs through J1, J2, J3, J5 and J7 in one print
/// with the full macros of the pin: daemon.g, filament-error.g, pause.g, mfm-recovery.g, resume.g, the tool change macros and trigger7.g
/// </summary>
/// <remarks>
/// <para>
/// The job has the shell of M-5 (src/LabPrinterTests/mfm-recovery-job.py: its guards, T0 on 220/160 °C, all moves G53 at Z 150 in X 800-840, Y 20-60,
/// 1.2 mm of filament per 40 mm side) with ";LAYER:n" comments, which DSF forwards (Settings.cs:273, Commands/Generic/Code.cs:205-206) and from which RRF sets job.layer
/// (GCodes3.cpp:1320-1328 at RRF 00da63feb). The lever is M92 E with a factor on the e-steps after T0, kept in global.m6_esteps, because no local
/// variable of the job may be read behind a pause point (mfm-recovery-job.py:12):
/// A normal, 14.4 mm; B global.mfm_feed_min_ratio 0.7 and M92 E with 0.65; C ratio 0.4 again, 62.4 mm in 35 s; D M92 E with 0.30; E normal and the
/// slicer end code with print_end, after which RRF runs stop.g.
/// </para>
/// <para>
/// The physics: the gear moves the filament by the commanded length at 801 steps per mm (the e-steps file of the lab printer, as in J9), so the wheel of
/// the monitor turns by stepsPerMm / 801 of the commanded length (<see cref="FakeFirmware.FakeFirmware.FollowFilamentFeed"/>), and the monitor raises
/// P=4 itself below the 60 % of machine-override M591 R60:180 (FilamentMonitor.cpp:474-488, D3E RMFM:548-582). daemon.g runs on the Daemon channel and
/// paces the clock (<see cref="FakeFirmware.FakeFirmware.EmulateDaemon"/>), so its net-feed watchdog (daemon.g:342-364) samples the wheel once a second
/// of the time the job runs in. trigger7.g ends the suppression window (config.g:217, <see cref="FakeFirmware.FakeFirmware.EmulateExpressionTriggers"/>).
/// The other triggers of config.g (T5, T8, T9, T10) are not configured. The operator answers the boxes as DWC shows them and resumes from DWC (J7).
/// </para>
/// <para>
/// daemon.g runs as the excerpt <see cref="DaemonLines"/> of the pin, with the lines' numbers: its variables and loop, the peak of the extruder while
/// paused, the net-feed watchdog and the MFM sample stream, and the dwell at the end of the loop. The full daemon.g runs too, but at about 315 ms of
/// real time per pass while printing (461 passes in 145 s, two runs on 2026-11-30), the scenario then takes about 7 minutes. Left out, because they do
/// not act in this print: the motion tracker (:60-103, whose globals only daemon.g and the door trigger trigger4.g read), the door interlock, operating
/// mode and LED (:105-214, doors closed and checked, automatic mode, so steady), the idle cutoff (:218-259, the job is never idle long enough), the
/// filament-profile watchdog (:261-313, the filament does not change) and the spool booking outside a print (:401-414)
/// </para>
/// </remarks>
[TestFixture]
public class M6FilamentFeedScenario : ChxJobScenario
{
    /// <summary>
    /// Key of the calibration files of the lab printer's filament for its 2.85 mm filament and 0.40 mm nozzle, see J9
    /// </summary>
    private const string CalibrationKey = "2.85-0.40";

    /// <summary>
    /// E-steps of the lab printer's filament, which tpost0.g loads from its e-steps file with every selection of T0, and at which the gear moves the
    /// filament by the commanded length
    /// </summary>
    private const double BaseStepsPerMm = 801;

    /// <summary>
    /// Lines of daemon.g that the scenario runs, see the remarks
    /// </summary>
    private static readonly (int First, int Last)[] DaemonLines = [(19, 58), (319, 400), (416, 421)];

    /// <summary>
    /// Time the scenario waits for a step that runs in the time of the paced clock
    /// </summary>
    private static readonly TimeSpan StepTimeout = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Echo at the end of each part of the job
    /// </summary>
    private static string PartDone(char part) => $"m6 scenario: part {part} done";

    /// <summary>
    /// Echo of the last job line
    /// </summary>
    private const string M6JobEnd = "m6 scenario: job end reached";

    /// <summary>
    /// Known warning H2 of DSF (design/sbc-link-v8-catalogue.md, Q12 of design/sbc-link-v8-requirements.md: watched, not fixed), as in J9: a code that
    /// DSF read ahead in a macro asks for a flush after M99 has ended the macro, finds no stack level of its file and falls back to the caller's
    /// (Link/Channel/Processor.cs:724-763). Here it comes on Autopause after the M99 of filament-error.g:158 in part D, in some runs only
    /// </summary>
    private const string FlushFallbackWarning = "Failed to find suitable stack level for flush request, falling back to current one";

    /// <summary>
    /// Squares of the test position, see squares() of mfm-recovery-job.py: 1.2 mm of filament per 40 mm side
    /// </summary>
    private static void Squares(StringBuilder job, int count, int feedRate)
    {
        for (int i = 0; i < count; i++)
        {
            job.Append(CultureInfo.InvariantCulture, $"G53 G1 X840.0 Y20.0 E1.2 F{feedRate}\n");
            job.Append("G53 G1 X840.0 Y60.0 E1.2\n");
            job.Append("G53 G1 X800.0 Y60.0 E1.2\n");
            job.Append("G53 G1 X800.0 Y20.0 E1.2\n");
        }
    }

    /// <summary>
    /// Job of the scenario, see the remarks
    /// </summary>
    private static string Job()
    {
        StringBuilder job = new();
        job.Append("M106 S0\nM106 P2 S0\nM568 P0 R160 S220 A2\nM83\nG90\n");
        job.Append("if move.axes[0].homed == false || move.axes[1].homed == false || move.axes[2].homed == false || move.axes[3].homed == false\n");
        job.Append("  abort \"m6 scenario: not all axes are homed\"\n");
        job.Append("if (\"\" ^ global.machine_mode) != \"automatic\"\n  abort \"m6 scenario: machine is not in automatic mode\"\n");
        job.Append("if global.mfm_ignore_events || global.mfm_recovery_resume_time != 0\n  abort \"m6 scenario: MFM state of an earlier job is still set\"\n");
        job.Append("M107\nT0\nM83\nG90\n");
        job.Append("if !exists(global.m6_esteps)\n  global m6_esteps = move.extruders[0].stepsPerMm\nelse\n  set global.m6_esteps = move.extruders[0].stepsPerMm\n");
        job.Append("G53 G1 Z150.0 F1800\nG53 G1 X800.0 Y20.0 F18000\nM400\n");

        job.Append(";LAYER:0\n; --- part A: normal, the monitor calibrates (10 mm) and compares\n");
        Squares(job, 3, 1800);
        job.Append(CultureInfo.InvariantCulture, $"M400\necho \"{PartDone('A')}\"\n");

        job.Append("; --- part B: false alarm, the watchdog reports about 65 % below 0.7\n");
        job.Append("set global.mfm_feed_min_ratio = 0.7\nM92 E{global.m6_esteps * 0.65}\n;LAYER:1\n");
        Squares(job, 4, 1800);
        job.Append(CultureInfo.InvariantCulture, $"M400\necho \"{PartDone('B')}\"\n");

        job.Append("; --- part C: normal, 62.4 mm in 35 s, so that the suppression after the recovery ends\n");
        job.Append("set global.mfm_feed_min_ratio = 0.4\n;LAYER:2\n");
        Squares(job, 13, 3600);
        job.Append(CultureInfo.InvariantCulture, $"M400\necho \"{PartDone('C')}\"\n");

        job.Append("; --- part D: real fault at 30 %\n");
        job.Append("M92 E{global.m6_esteps * 0.30}\n;LAYER:3\n");
        Squares(job, 4, 1800);
        job.Append(CultureInfo.InvariantCulture, $"M400\necho \"{PartDone('D')}\"\n");

        job.Append(";LAYER:4\n");
        Squares(job, 1, 1800);
        job.Append(CultureInfo.InvariantCulture, $"M400\necho \"{M6JobEnd}\"\n");
        job.Append("G10\nM106 S0\nM106 P2 S0\nG90\nM98 P\"0:/sys/meltingplot/print_end\"\n");
        return job.ToString();
    }

    private double Number(string path) => Firmware.ObjectModel.GetNumber(path) ?? double.NaN;

    private object? Global(string name) => Firmware.ObjectModel.TryGetGlobal(name, out object? value) ? value : null;

    /// <summary>
    /// Messages of the log from an index on
    /// </summary>
    private string[] MessagesFrom(int index) => [.. Messages.Skip(index)];

    private bool WaitForMessage(string message) => Firmware.WaitUntil(_ => Messages.Contains(message), StepTimeout);

    [Test]
    public async Task FalseAlarmResumesAndRealFaultStaysPaused()
    {
        DateTime started = DateTime.UtcNow;
        await StartAsync();
        Invariants.Deadline = TimeSpan.FromSeconds(10);
        string filament = Firmware.ObjectModel.GetString("move.extruders[0].filament")!;
        string eStepsFile = Path.Combine(Host.BaseDirectory, "filaments", filament, $"config-auto-esteps-{CalibrationKey}.g");
        System.IO.File.WriteAllText(eStepsFile, $"; e-steps of the lab printer's last load (scenario M-6)\nM92 E{BaseStepsPerMm}\n");
        Assert.Multiple(() =>
        {
            Assert.That(Number("global.mfm_feed_min_ratio"), Is.EqualTo(0.4), "globals.g:492");
            Assert.That(Number("move.extruders[0].stepsPerMm"), Is.EqualTo(BaseStepsPerMm));
            Assert.That(Number("sensors.filamentMonitors[0].configured.percentMin"), Is.EqualTo(60), "machine-override M591 R60:180");
        });

        // The T7 line of config.g, daemon.g and the monitor that follows the gear
        string t7 = ChxConfig.ReadLines("sys/config.g")[217 - 1];
        Assert.That(t7, Does.StartWith("M581.1 T7 "), "config.g:217 of the pin is not the T7 line");
        Firmware.EmulateExpressionTriggers = true;
        Assert.That(await Host.ExecuteAsync(t7), Is.EqualTo("\n"));
        Firmware.FollowFilamentFeed(0, 1.0, BaseStepsPerMm);
        WriteExcerpt("sys/daemon.g", 361, "M957", DaemonLines);
        Firmware.EmulateDaemon = true;
        FakeMessageBoxAnswerer answerer = Host.AnswerMessageBoxes();

        // filament-error.g N164 waits in its M24 until the test has checked the paused job (see U11); each M25 of filament-error.g records the relapses
        object sync = new();
        bool releaseResume = false;
        List<FakeCode> releasedResumes = [];
        FakeCode? heldResume = null;
        Firmware.OnCode("M24", code =>
        {
            if (code.Channel != CodeChannel.Autopause)
            {
                return null;
            }
            lock (sync)
            {
                if (releasedResumes.Contains(code))
                {
                    return null;
                }
                if (releaseResume)
                {
                    releaseResume = false;
                    releasedResumes.Add(code);
                    heldResume = null;
                    return null;
                }
                heldResume = code;
                return FakeReply.NotFinished;
            }
        });
        List<(object? Relapses, object? FeedStall, double? LastPercentage)> pauses = [];
        Firmware.OnCode("M25", code =>
        {
            if (code.Channel == CodeChannel.Autopause)
            {
                pauses.Add((Global("mfm_recovery_relapses"), Global("mfm_feed_stall"),
                    Firmware.ObjectModel.GetNumber("sensors.filamentMonitors[0].lastPercentage")));
            }
            return null;
        });

        await StartJobAsync(Job());

        // A: the monitor calibrates and compares at 100 %
        Assert.That(WaitForMessage(PartDone('A')), Is.True, $"Part A did not end, RRF is {Firmware.ObjectModel.GetString("state.status")}");
        Assert.Multiple(() =>
        {
            Assert.That(Number("sensors.filamentMonitors[0].avgPercentage"), Is.EqualTo(100));
            Assert.That(Number("sensors.filamentMonitors[0].lastPercentage"), Is.EqualTo(100));
            Assert.That(Firmware.GetSentPackets().Any(packet => packet.Request == Request.ExecuteMacro && packet.Text.EndsWith("filament-error.g")), Is.False);
        });
        int partB = Messages.Length;

        // B: the watchdog reports about 65 %, the monitor stays above 60 %. The recovery passes and filament-error.g resumes with M24 + M99
        bool paused = Firmware.WaitUntil(f => f.PauseState == FakePauseState.Paused && heldResume is not null, StepTimeout);
        Assert.That(paused, Is.True, $"RRF did not pause in part B with filament-error.g waiting in its M24, RRF is {Firmware.ObjectModel.GetString("state.status")}");
        await Invariants.AssertStepAsync("paused by the false alarm in part B");
        Assert.Multiple(() =>
        {
            string[] messages = MessagesFrom(partB);
            Assert.That(messages.Where(message => message.StartsWith("MFM watchdog: the filament moved ", StringComparison.Ordinal)).ToArray(),
                Has.Length.EqualTo(1).And.All.Match(@"^MFM watchdog: the filament moved 6[45] % of the last 3 mm commanded - filament error raised$"),
                "daemon.g:357");
            Assert.That(pauses[0].FeedStall, Is.EqualTo(-1), "filament-error.g:27-29 consumed the mfm_feed_stall of daemon.g:360");
            Assert.That(Number("sensors.filamentMonitors[0].minPercentage"), Is.GreaterThanOrEqualTo(60).Or.NaN, "The monitor fell below 60 % in part B");
            Assert.That(messages, Has.One.EqualTo("MFM: auto-recovery OK (avg 65%, last 65%) — false positive"), "mfm-recovery.g:48-50");
            Assert.That(Number("global.mfm_recovery_result"), Is.Zero);
            Assert.That(Number("job.layer"), Is.EqualTo(2), ";LAYER:1; ;LAYER:2 follows the M400 of part B, while a check after part A would race the read-ahead to ;LAYER:1");
        });
        lock (sync)
        {
            releaseResume = true;
        }
        Assert.That(Firmware.WaitUntil(f => f.PauseState == FakePauseState.NotPaused, StepTimeout), Is.True, "RRF did not resume after the false alarm");
        await Invariants.AssertStepAsync("resumed by filament-error.g after the false alarm");
        Assert.That(WaitForMessage("Aborted macro file filament-error.g"), Is.True, "filament-error.g was not aborted by its M99 (ST1)");
        Assert.Multiple(() =>
        {
            Assert.That(Number("move.extruders[0].stepsPerMm"), Is.EqualTo(BaseStepsPerMm), "resume.g:19 T R1 loads the e-steps file (tpost0.g)");
            Assert.That(Global("mfm_ignore_events"), Is.EqualTo(true), "mfm-recovery.g:85-86");
            Assert.That(Number("global.mfm_suppress_until"), Is.GreaterThan(0), "resume.g:68-69");
        });

        // B ends and C runs at 100 %: no report, and trigger7.g ends the suppression while the job is processing
        Assert.That(WaitForMessage(PartDone('C')), Is.True, $"Part C did not end, RRF is {Firmware.ObjectModel.GetString("state.status")}");
        int partD = Messages.Length;
        Assert.Multiple(() =>
        {
            Assert.That(Number("global.mfm_suppress_until"), Is.Zero, "trigger7.g:10-14");
            Assert.That(Global("mfm_ignore_events"), Is.EqualTo(false), "trigger7.g:13");
            Assert.That(Firmware.GetSentPackets().Count(packet => packet.Request == Request.ExecuteMacro && packet.Text.EndsWith("filament-error.g")), Is.EqualTo(1),
                "filament-error.g ran after part B");
            Assert.That(Firmware.GetSentPackets().Any(packet => packet.Request == Request.ExecuteMacro && packet.Text.EndsWith("trigger7.g")), Is.True);
        });

        // D: the monitor reports (its segment across the M92 E is below 60 %), mostly before the watchdog has 3 mm at 30 %; the recovery fails and the
        // job stays paused in RRF and DSF. filament-error.g ends with its box
        Assert.That(Firmware.WaitUntil(f => f.PauseState == FakePauseState.Paused && f.IsIdle(CodeChannel.Autopause) && f.MessageBoxCount == 0, StepTimeout),
            Is.True, $"RRF did not stay paused in part D with filament-error.g ended, RRF is {Firmware.ObjectModel.GetString("state.status")}");
        await WaitForPauseAsync();
        await Invariants.AssertStepAsync("paused by the real fault in part D");
        Assert.Multiple(() =>
        {
            string[] messages = MessagesFrom(partD);
            Assert.That(messages, Has.One.EqualTo("MFM: auto-recovery FAILED (avg 30%, last 30%) — real issue"), "mfm-recovery.g:62-64");
            Assert.That(Number("global.mfm_recovery_result"), Is.EqualTo(2));
            Assert.That(answerer.Answered.Select(answered => answered.Box.Message), Has.One.EqualTo("Filament Sensor 0: issue confirmed. Check filament and resume."),
                "filament-error.g:155");
            Assert.That(pauses, Has.Count.EqualTo(2));
            Assert.That(Convert.ToInt32(pauses[1].Relapses), Is.EqualTo(1), "filament-error.g:124-126: M92 E zeroed the position, so D lies within 50 mm of the resume");
            Assert.That(pauses[1].LastPercentage, Is.LessThan(60), "The monitor's segment across the M92 E (part at 100 %, part at 30 %) was below 60 %");
            Assert.That(messages.Count(message => message.StartsWith("MFM watchdog: the filament moved ", StringComparison.Ordinal)), Is.AtMost(1));
            Assert.That(Number("job.layer"), Is.EqualTo(4), ";LAYER:3");
            Assert.That(Firmware.GetSentPackets().Count(packet => packet.Request == Request.ExecuteMacro && packet.Text.EndsWith("filament-error.g")), Is.EqualTo(2),
                "RRF drops the second report while the first one is handled (Event.cpp:37-78)");
            Assert.That(Global("mfm_ignore_events"), Is.EqualTo(false), "mfm-recovery.g:92-93");
        });
        bool watchdogInD = MessagesFrom(partD).Any(message => message.StartsWith("MFM watchdog: the filament moved ", StringComparison.Ordinal));
        TestContext.Out.WriteLine($"Part D: watchdog {(watchdogInD ? "reported" : "did not report")}, lastPercentage " +
            $"{pauses[1].LastPercentage} at the M25; " + string.Join(" | ", MessagesFrom(partD).Where(message => message.StartsWith("MFM", StringComparison.Ordinal) ||
            message.Contains("M957", StringComparison.Ordinal))));

        // The operator resumes from DWC (J7), the job ends normally
        Assert.That(await Host.ExecuteAsync("M24", CodeChannel.HTTP, StepTimeout), Is.EqualTo("Printing resumed\n"));
        await Invariants.AssertStepAsync("resumed by the operator");
        Assert.That(Firmware.WaitUntil(f => !f.IsPrinting, StepTimeout), Is.True, $"The job did not end, RRF is {Firmware.ObjectModel.GetString("state.status")}");
        await WaitForJobEndAsync();

        // daemon.g never ends on its own. End it the way the CHX reloads it (daemon.g:57, :419-421), without the restart of RRF, so that I5 checks its
        // channel too
        Firmware.EmulateDaemon = false;
        await Host.ExecuteAsync("set global.daemon_reload = true");
        Assert.That(Firmware.WaitUntil(f => f.IsIdle(CodeChannel.Daemon), FakeFirmwareHost.DefaultTimeout), Is.True, "daemon.g did not end");
        await Invariants.AssertEndAsync(JobFile);

        TestContext.Out.WriteLine($"Scenario time {(DateTime.UtcNow - started).TotalSeconds:0.0} s, clock {Firmware.MachineClockMilliseconds / 1000.0:0.0} s, " +
            $"{Log.Entries.Count(entry => entry.Message.TrimEnd() == FlushFallbackWarning)} x H2");
        Assert.Multiple(() =>
        {
            Assert.That(Messages, Has.One.EqualTo(PartDone('D')));
            Assert.That(Messages, Has.One.EqualTo(M6JobEnd));
            Assert.That(Messages, Has.One.EqualTo("Finished job file"));
            Assert.That(Firmware.GetSentPackets().Count(packet => packet.Request == Request.ExecuteMacro && packet.Text == "stop.g"), Is.EqualTo(1),
                "RRF runs stop.g at the normal end of a print (GCodes.cpp:5113-5120)");
            Assert.That(Number("global.mfm_feed_min_ratio"), Is.EqualTo(0.4));
            Assert.That(Number("move.extruders[0].stepsPerMm"), Is.EqualTo(BaseStepsPerMm));
            Assert.That(Firmware.GetSentPackets().Count(packet => packet.Request == Request.ExecuteMacro && packet.Text.EndsWith("filament-error.g")), Is.EqualTo(2));
            Assert.That(answerer.Answered, Has.Count.EqualTo(1), "Boxes other than the one of filament-error.g:155");
            Assert.That(answerer.Fault, Is.Null);
            Assert.That(Firmware.GetUnemulated(), Is.Empty);
            Assert.That(Log.Entries.Where(entry => entry.ToString().Contains("TaskCanceledException", StringComparison.Ordinal)), Is.Empty);
            Assert.That(Log.Entries.Where(entry => entry.Level >= Microsoft.Extensions.Logging.LogLevel.Warning && entry.Message.TrimEnd() != FlushFallbackWarning)
                .Select(entry => entry.ToString()), Is.Empty);
        });
    }
}
