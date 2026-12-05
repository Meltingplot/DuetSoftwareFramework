using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Chx.JobPatterns;

/// <summary>
/// J10 of design/job-path-regression-plan.md: the door loop of print/prepare.g (:43-54), which J4 left out. prepare.g asks the operator with blocking
/// M291 S2 boxes to open both doors once, until the hardened flags global.door_left_switch_checked and global.door_right_switch_checked are "checked"
/// (1431655765, 0x55555555), gives up after the sixth box with echo, M0 and M99 (:44-47), and reads both flags once more after the loop (:59-62)
/// </summary>
/// <remarks>
/// <para>
/// Where the flags come from: daemon.g sets them, not a trigger. On the falling edge of a door input it marks the door open and, after a second read of
/// the pin, the door checked (daemon.g:114-140; the inputs are sensors.gpIn[2] left and [3] right, created with a pull-up by
/// ce-declaration/ce-declaration.g:5-6, 0 is open), and with both doors closed and checked it switches to automatic mode (daemon.g:174-190). RRF runs
/// daemon.g on the Daemon channel (GCodes.cpp:710-728 at RRF 00da63feb); the CHX daemon.g loops until a reload, with a G4 P100 per pass (daemon.g:57,
/// :416). The pin triggers of the doors only change the mode: M581 T4 P2:3 S0 R0 (ce-declaration.g:13) fires on the falling edge of either input
/// (TriggerItem.cpp:119-146, :295-312), and trigger4.g switches to default mode when the machine is not in it (trigger4.g:19-34). The expression
/// trigger M581.1 T3 P"global.machine_mode_safe == 1431655765" R0 (ce-declaration.g:12) fires when automatic.g sets that mirror (automatic.g:36,
/// TriggerItem.cpp:149-170), and trigger3.g restores the heaters that trigger4.g saved (trigger3.g:18-68). RRF starts both trigger macros on the Trigger
/// channel, the lowest pending one first (GCodes.cpp:1017-1123).
/// </para>
/// <para>
/// This scenario runs no daemon.g and no expression triggers (both are off in the fake firmware). So an operator who opens a door is modelled with
/// the machine's macros, one step after the other: the test sets the input, fires trigger 4 (<see cref="FakeFirmware.FakeFirmware.FireTrigger"/>) and
/// lets trigger4.g run, then runs one pass of the daemon's interlock lines as daemon.g on the Daemon channel (<see cref="WriteDaemonPass"/>,
/// <see cref="FakeFirmware.FakeFirmware.RequestMacro"/> as RRF requests it at GCodes.cpp:726), and fires trigger 3 when that pass has set
/// global.machine_mode_safe to the automatic pattern. Closing a door sets the input back and runs a daemon pass. On the machine trigger4.g and the
/// daemon run at the same time: RRF checks the triggers on every spin (GCodes.cpp:542), the daemon reads the inputs when its loop gets to :114. Here
/// trigger4.g runs first. Had the daemon come first, daemon.g:191-200 would have run default.g without saving the heater states and trigger4.g:19
/// would then find default mode: the flags and the mode would be the same, but trigger3.g would not switch the tool heater back on. Which comes first
/// on the machine was not checked.
/// </para>
/// <para>
/// How prepare.g meets unchecked flags: on the normal job path it does not. start.g:81 and tpre0.g:5 (the job's T0) call
/// ce-declaration/doors/ensure-checked-closed.g, which waits without a limit until both flags are checked and then for both doors closed
/// (ensure-checked-closed.g:2-24, with the wait of wait-closed.g written out at :22-24). Only print/finish.g:97-98 and the daemon's mirror (daemon.g:146-159) write "not checked", and
/// neither runs between start.g and the job's call of prepare.g. So the loop of prepare.g is a second check; the scenario reaches it as J4 reaches
/// :59-62: it writes finish.g's "not checked" pattern (2863311530, 0xAAAAAAAA) into both flags when the job's M400 before the call of prepare.g runs,
/// after start.g and T0 have checked the doors. The daemon's reaction to that write (its mirror, then default.g at daemon.g:191-200) is left out; the
/// first door that opens runs the same default.g from trigger4.g, so the loop and :67-78 see the same mode either way. The heaters do not: default.g
/// from the daemon would switch the tool heater off without saving its state, as in the ordering note above.
/// </para>
/// <para>
/// prepare.g runs as its lines :1-81 (<see cref="ChxJobScenario.WriteExcerpt"/>): the door loop with the lines before it, the re-read, the heater wait
/// and the wait for automatic mode (:67-78), which the doors change. Homing, G32, G29 and the prime (:83-116) are left out: bed.g and mesh.g call the
/// probe calibration in sys/generated, which the lab model does not have (U10, open-findings.md "Not findings"). The operator answers the boxes as DWC
/// shows them (<see cref="FakeFirmwareHost.AnswerMessageBoxes"/>); DWC shows only OK for M291 S2 (MessageBoxDialog.vue:70, :76, RRF sets no cancel
/// button below mode 3, MessageBox.cpp:102-110), so the cancel of <see cref="CancelledDoorBoxEndsOnlyPrepareG"/> comes from the console.
/// </para>
/// </remarks>
[TestFixture]
public class J10PrepareDoorLoop : ChxJobScenario
{
    private const string PrepareFile = "sys/meltingplot/print/prepare.g";

    /// <summary>
    /// Call of print/prepare.g in the scenario job, as in print_start:8
    /// </summary>
    private const string PrepareCall = "M98 P\"0:/sys/meltingplot/print/prepare.g\"";

    /// <summary>
    /// <see cref="ChxJobScenario.JobContent"/> with the call of prepare.g after the M400 that ends the moves to the start position
    /// </summary>
    private static readonly string Job = JobContent.Insert(JobContent.IndexOf("M400\n", StringComparison.Ordinal) + "M400\n".Length, PrepareCall + "\n");

    /// <summary>
    /// Inputs of the doors, ce-declaration.g:5-6
    /// </summary>
    private const int LeftDoor = 2, RightDoor = 3;

    /// <summary>
    /// Hardened patterns as "" ^ renders them: "checked" or "automatic" (0x55555555) and "not checked" (0xAAAAAAAA), sys/meltingplot/globals.g
    /// </summary>
    private const string Checked = "1431655765", NotChecked = "2863311530";

    private const string BoxTitle = "Türkontrolle";

    /// <summary>
    /// Text of the first box, prepare.g:54
    /// </summary>
    private const string FirstBoxText = "Öffnen Sie <b>beide</b> Türen zum Druckraum einmal - und kontrollieren Sie dabei zugleich, dass der Druckraum sauber ist.<br/><b>Achtung:</b> die Druckplatte könnte heiß sein.";

    /// <summary>
    /// Text of the later boxes, prepare.g:50-52
    /// </summary>
    private static string StatusBoxText(bool left, bool right) =>
        $"Öffnen Sie <b>beide</b> Türen zum Druckraum einmal<br>Türstatus links: {(left ? "geprüft" : "nicht geprüft")}<br>Türstatus rechts: {(right ? "geprüft" : "nicht geprüft")}";

    /// <summary>
    /// Echo of prepare.g:45 after the sixth box
    /// </summary>
    private const string GiveUpEcho = "Error: unable to verify the door switches! abort! - Contact the Manufacturer for Assistance!";

    /// <summary>
    /// Echo of the re-read, prepare.g:60
    /// </summary>
    private const string ReReadEcho = "Error: door switches not confirmed on re-read! abort!";

    /// <summary>
    /// Value of the T3 expression after the last step, see <see cref="FireTrigger3WhenItTurnsTrue"/>
    /// </summary>
    private bool _t3Expression;

    private string Global(string name) => Firmware.ObjectModel.Get($"global.{name}")?.ToJsonString().Trim('"') ?? "null";

    /// <summary>
    /// Start the host, run prepare.g:1-81, give the daemon its pass and let the job clear the door checks before it calls prepare.g if asked to
    /// </summary>
    private async Task StartWithPrepareAsync(bool clearDoorChecks)
    {
        await StartAsync();
        WriteExcerpt(PrepareFile, 46, "M0", (1, 81));
        WriteDaemonPass();
        _t3Expression = Global("machine_mode_safe") == Checked;
        if (clearDoorChecks)
        {
            bool cleared = false;
            Firmware.OnCode("M400", code =>
            {
                if (!cleared && code.Channel == CodeChannel.File && !code.IsFromMacro)
                {
                    // print/finish.g:97-98
                    cleared = true;
                    Firmware.ObjectModel.Set("global.door_left_switch_checked", JsonValue.Create(2863311530L));
                    Firmware.ObjectModel.Set("global.door_right_switch_checked", JsonValue.Create(2863311530L));
                }
                return null;
            });
        }
    }

    /// <summary>
    /// Replace sys/daemon.g by one pass of its interlock lines: the mirror it starts with (daemon.g:33-34), the door blocks (:105-140), the mirror check
    /// (:142-159) and the mode decision (:163-200), each at the base level. The motion tracker (:72-103) is left out, so potential_unsafe_state keeps the
    /// "safe" of the lab model, which it would have at standstill with the job waiting for the box
    /// </summary>
    private void WriteDaemonPass()
    {
        string[] pin = ChxConfig.ReadLines("sys/daemon.g");
        Assert.Multiple(() =>
        {
            Assert.That(pin[123].Trim(), Is.EqualTo("set global.door_left_switch_checked = 0x55555555"), "daemon.g:124 of the pin changed, update J10");
            Assert.That(pin[134].Trim(), Is.EqualTo("set global.door_right_switch_checked = 0x55555555"), "daemon.g:135 of the pin changed, update J10");
            Assert.That(pin[189].Trim(), Is.EqualTo("M98 P\"0:/sys/meltingplot/ce-declaration/operating-mode/automatic.g\""), "daemon.g:190 of the pin changed, update J10");
        });
        string[] mirror = Excerpt("sys/daemon.g", (33, 34)).Split('\n');
        string[] pass = Excerpt("sys/daemon.g", (105, 159), (163, 200)).Split('\n');
        Array.Copy(mirror, 32, pass, 32, 2);
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "sys/daemon.g"), string.Join('\n', pass));
    }

    /// <summary>
    /// Number of requests of RRF for a macro on a channel
    /// </summary>
    private int MacroRequests(CodeChannel channel, string file) =>
        Firmware.GetSentPackets().Count(packet => packet.Request == Request.ExecuteMacro && packet.Channel == channel && packet.Text == file);

    /// <summary>
    /// Start a system macro and wait until RRF has requested it and the channel is idle again
    /// </summary>
    private void RunSystemMacro(CodeChannel channel, string file, Action start)
    {
        int requests = MacroRequests(channel, file);
        start();
        if (!Firmware.WaitUntil(firmware => MacroRequests(channel, file) > requests && firmware.IsIdle(channel), FakeFirmwareHost.DefaultTimeout))
        {
            throw new TimeoutException($"{file} did not run to its end on {channel}: {string.Join(", ", Firmware.GetBusyReasons(channel))}");
        }
        FireTrigger3WhenItTurnsTrue();
    }

    /// <summary>
    /// Fire trigger 3 when its expression has turned true since the last step (TriggerItem.cpp:149-170)
    /// </summary>
    private void FireTrigger3WhenItTurnsTrue()
    {
        bool value = Global("machine_mode_safe") == Checked;
        bool turnedTrue = value && !_t3Expression;
        _t3Expression = value;
        if (turnedTrue)
        {
            RunSystemMacro(CodeChannel.Trigger, "trigger3.g", () => Firmware.FireTrigger(3));
        }
    }

    /// <summary>
    /// The operator opens a door: the input falls, trigger 4 runs trigger4.g, then the daemon passes once
    /// </summary>
    private void OpenDoor(int input)
    {
        Firmware.ObjectModel.Set($"sensors.gpIn[{input}].value", 0);
        RunSystemMacro(CodeChannel.Trigger, "trigger4.g", () => Firmware.FireTrigger(4));
        RunSystemMacro(CodeChannel.Daemon, "daemon.g", () => Firmware.RequestMacro(CodeChannel.Daemon, "daemon.g"));
    }

    /// <summary>
    /// The operator closes a door: the input rises (no trigger of the pin: T4 has S0, and T9 exists only with the exhaust fan, config.g:285-287), then
    /// the daemon passes once
    /// </summary>
    private void CloseDoor(int input)
    {
        Firmware.ObjectModel.Set($"sensors.gpIn[{input}].value", 1);
        RunSystemMacro(CodeChannel.Daemon, "daemon.g", () => Firmware.RequestMacro(CodeChannel.Daemon, "daemon.g"));
    }

    /// <summary>
    /// The boxes the operator has seen, as title, mode and text
    /// </summary>
    private static string[] DoorBoxes(FakeMessageBoxAnswerer answerer) =>
        [.. answerer.Answered.Select(answered => $"{answered.Box.Title} (mode {(int)answered.Box.Mode}): {answered.Box.Message}")];

    private static string DoorBox(string text, string title = BoxTitle) => $"{title} (mode {(int)MessageBoxMode.OkOnly}): {text}";

    /// <summary>
    /// No warning or error in the DSF log, no open box, nothing the fake does not emulate
    /// </summary>
    private void AssertClean()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Log.Entries.Where(entry => entry.Level >= LogLevel.Warning).Select(entry => entry.ToString()), Is.Empty, "Warnings or errors");
            Assert.That(Firmware.MessageBoxCount, Is.Zero, "Open message box");
            Assert.That(Firmware.GetUnemulated(), Is.Empty);
        });
    }

    /// <summary>
    /// Write the boxes, the codes of the door steps and the messages to the test output
    /// </summary>
    private void Report(FakeMessageBoxAnswerer answerer)
    {
        TestContext.Out.WriteLine("Boxes:\n" + string.Join('\n', answerer.Answered.Select(answered => $"  {answered.Box.Title} (mode {(int)answered.Box.Mode}): {answered.Box.Message} -> {answered.Code}")));
        TestContext.Out.WriteLine("Trigger:\n  " + string.Join("\n  ", ExecutedCodes(CodeChannel.Trigger)));
        TestContext.Out.WriteLine("Daemon:\n  " + string.Join("\n  ", ExecutedCodes(CodeChannel.Daemon)));
        TestContext.Out.WriteLine("Messages:\n  " + string.Join("\n  ", Messages));
    }

    /// <summary>
    /// Wait for the job body, check the state after the door loop and let the job run to its end
    /// </summary>
    /// <param name="answerer">Operator</param>
    /// <param name="downgrades">How often an opened door switched the machine from automatic to default mode: each time trigger4.g saved the tool
    /// heater state (trigger4.g:28-30) and default.g switched the heater off (default.g:19-20), and trigger3.g switched it on again once the daemon was
    /// back in automatic mode (trigger3.g:51-57). The tool heater is active before, prepare.g:3 selected the tool</param>
    private async Task RunToTheEndAsync(FakeMessageBoxAnswerer answerer, int downgrades)
    {
        WaitForJobBody();
        Report(answerer);
        Assert.That(answerer.Fault, Is.Null, "The operator gave an answer DWC cannot give, or a door step failed");
        await Invariants.AssertStepAsync("door loop passed");
        int heater = (int)(Firmware.ObjectModel.GetNumber("tools[0].heaters[0]") ?? -1);
        Assert.Multiple(() =>
        {
            Assert.That(Global("door_left_switch_checked"), Is.EqualTo(Checked));
            Assert.That(Global("door_right_switch_checked"), Is.EqualTo(Checked));
            Assert.That(Global("machine_mode"), Is.EqualTo("automatic"), "prepare.g:67-78 went on in automatic mode");
            Assert.That(Messages, Has.None.EqualTo(GiveUpEcho).And.None.EqualTo(ReReadEcho));
            Assert.That(ExecutedCodes(CodeChannel.File), Has.Member("G4 P500"), "prepare.g did not reach :81");
            Assert.That(Firmware.ObjectModel.GetString($"heat.heaters[{heater}].state"), Is.EqualTo("active"), "The tool heater is not active when the job body starts");
            Assert.That(ExecutedCodes(CodeChannel.Trigger).Count(code => code.StartsWith("M568 ", StringComparison.Ordinal) && code.EndsWith(" A0", StringComparison.Ordinal)),
                Is.EqualTo(downgrades), "default.g:20 from trigger4.g:34");
            Assert.That(ExecutedCodes(CodeChannel.Trigger).Count(code => code.StartsWith("M568 ", StringComparison.Ordinal) && code.EndsWith(" A2", StringComparison.Ordinal)),
                Is.EqualTo(downgrades), "trigger3.g:57");
            Assert.That(MacroRequests(CodeChannel.Trigger, "trigger3.g"), Is.EqualTo(downgrades));
        });

        ReleaseJobMove();
        await WaitForJobEndAsync();
        await Invariants.AssertEndAsync(JobFile);
        Assert.Multiple(() =>
        {
            Assert.That(Messages, Has.One.EqualTo(JobEndEcho));
            // stop.g:9-10 at the end of the print: finish.g clears the checks, default.g switches to default mode
            Assert.That(Global("door_left_switch_checked"), Is.EqualTo(NotChecked));
            Assert.That(Global("door_right_switch_checked"), Is.EqualTo(NotChecked));
            Assert.That(Global("machine_mode"), Is.EqualTo("default"));
        });
        AssertClean();
    }

    /// <summary>
    /// Case 1: the doors are checked when prepare.g runs, as on the normal job path (start.g:81, tpre0.g:5). The loop shows no box and the job runs to its
    /// end
    /// </summary>
    [Test]
    public async Task CheckedDoorsShowNoBox()
    {
        await StartWithPrepareAsync(false);
        FakeMessageBoxAnswerer answerer = Host.AnswerMessageBoxes();
        HoldJobMove();
        await StartJobAsync(Job);
        await RunToTheEndAsync(answerer, 0);
        Assert.That(DoorBoxes(answerer), Is.Empty);
    }

    /// <summary>
    /// Case 2: neither door is checked. At the first box the operator opens both doors, closes them and presses OK. The loop ends after one box, the
    /// re-read passes, the daemon has switched back to automatic mode and trigger3.g has restored the tool heater that trigger4.g saved, and the job runs
    /// to its end
    /// </summary>
    [Test]
    public async Task BothDoorsOpenedAtTheFirstBox()
    {
        await StartWithPrepareAsync(true);
        FakeMessageBoxAnswerer answerer = Host.AnswerMessageBoxes(box =>
        {
            if (box.Title == BoxTitle && box.Message == FirstBoxText)
            {
                OpenDoor(LeftDoor);
                OpenDoor(RightDoor);
                CloseDoor(LeftDoor);
                CloseDoor(RightDoor);
            }
            return FakeMessageBoxAnswerer.AcceptDefaults(box);
        });
        HoldJobMove();
        await StartJobAsync(Job);
        // The right door opens in default mode, trigger4.g:19 skips the downgrade
        await RunToTheEndAsync(answerer, 1);
        Assert.That(DoorBoxes(answerer), Is.EqualTo(new[] { DoorBox(FirstBoxText) }));
    }

    /// <summary>
    /// Case 3: the operator opens only the left door at the first box. The second box shows the left door checked and the right one not
    /// (prepare.g:50-52); the operator opens the right door there, and the job runs to its end
    /// </summary>
    [Test]
    public async Task OneDoorPerBox()
    {
        await StartWithPrepareAsync(true);
        FakeMessageBoxAnswerer answerer = Host.AnswerMessageBoxes(box =>
        {
            if (box.Title == BoxTitle && box.Message == FirstBoxText)
            {
                OpenDoor(LeftDoor);
                CloseDoor(LeftDoor);
            }
            else if (box.Title == BoxTitle && box.Message == StatusBoxText(true, false))
            {
                OpenDoor(RightDoor);
                CloseDoor(RightDoor);
            }
            return FakeMessageBoxAnswerer.AcceptDefaults(box);
        });
        HoldJobMove();
        await StartJobAsync(Job);
        // The daemon switches to automatic mode only with both doors checked and closed (daemon.g:174), so the machine stays in default mode after the left
        // door, the right door opens in default mode and trigger4.g:19 skips the downgrade
        await RunToTheEndAsync(answerer, 1);
        Assert.That(DoorBoxes(answerer), Is.EqualTo(new[] { DoorBox(FirstBoxText), DoorBox(StatusBoxText(true, false)) }));
    }

    /// <summary>
    /// Case 4: the operator presses OK without opening a door. After the sixth box prepare.g gives up with echo, M0 and M99 (:44-47). M0 on File stops the
    /// print with a normal completion and runs stop.g as its macro (GCodes2.cpp:818-833, GCodes.cpp:5106-5121 at RRF 00da63feb), as in the lab check of JP1
    /// (open-findings.md, J4 StartGRefusesTheJobAsInTheLab). stop.g's wait-closed.g shows no box, the doors are closed. The job ends, every channel is free
    /// </summary>
    [Test]
    public async Task DoorsNeverOpenedStopTheJob()
    {
        await StartWithPrepareAsync(true);
        FakeMessageBoxAnswerer answerer = Host.AnswerMessageBoxes();
        await StartJobAsync(Job);
        await WaitForJobEndAsync();
        Report(answerer);
        Assert.That(answerer.Fault, Is.Null);
        await AssertStoppedByM0Async();
        Assert.Multiple(() =>
        {
            Assert.That(DoorBoxes(answerer), Is.EqualTo(Enumerable.Repeat(DoorBox(StatusBoxText(false, false)), 5).Prepend(DoorBox(FirstBoxText))));
            Assert.That(Messages, Has.One.EqualTo(GiveUpEcho));
            Assert.That(ExecutedCodes(CodeChannel.File), Has.None.EqualTo("M116"), "prepare.g went past the loop");
        });
        AssertClean();
    }

    /// <summary>
    /// Case 6, in addition to the five of the plan: the operator opens both doors at the first box and presses OK with both still open. The loop ends and the
    /// re-read passes, but the daemon does not switch to automatic mode with a door open (daemon.g:174), so prepare.g gives up after its wait of
    /// :67-72 with echo, M0 and M99. stop.g, run as the macro of M0, calls wait-closed.g (stop.g:8), which waits with an S2 box until both inputs read
    /// closed (wait-closed.g:5-6). The operator closes both doors there, the daemon switches to automatic mode and trigger3.g runs, and after OK stop.g
    /// ends the job with finish.g and default.g (stop.g:9-10)
    /// </summary>
    [Test]
    public async Task DoorsLeftOpenStopTheJobAndStopGWaitsForThem()
    {
        await StartWithPrepareAsync(true);
        FakeMessageBoxAnswerer answerer = Host.AnswerMessageBoxes(box =>
        {
            if (box.Title == BoxTitle && box.Message == FirstBoxText)
            {
                OpenDoor(LeftDoor);
                OpenDoor(RightDoor);
            }
            else if (box.Message == CloseBoxText)
            {
                CloseDoor(LeftDoor);
                CloseDoor(RightDoor);
            }
            return FakeMessageBoxAnswerer.AcceptDefaults(box);
        });
        await StartJobAsync(Job);
        await WaitForJobEndAsync();
        Report(answerer);
        Assert.That(answerer.Fault, Is.Null);
        await AssertStoppedByM0Async();
        Assert.Multiple(() =>
        {
            Assert.That(DoorBoxes(answerer), Is.EqualTo(new[] { DoorBox(FirstBoxText), DoorBox(CloseBoxText, string.Empty) }));
            Assert.That(Messages, Has.One.EqualTo(NotAutomaticEcho));
            Assert.That(Messages, Has.None.EqualTo(GiveUpEcho).And.None.EqualTo(ReReadEcho));
            // prepare.g:68 in the iterations 0 to 11 (it gives up when iterations > 10, :69), and finish.g:75 in stop.g
            Assert.That(ExecutedCodes(CodeChannel.File).Count(code => code == "G4 S1"), Is.EqualTo(12 + 1), "prepare.g:67-72 did not wait 12 s");
            Assert.That(MacroRequests(CodeChannel.Trigger, "trigger3.g"), Is.EqualTo(1));
            // stop.g:9-10 after the doors were closed and checked
            Assert.That(Global("door_left_switch_checked"), Is.EqualTo(NotChecked));
            Assert.That(Global("machine_mode"), Is.EqualTo("default"));
        });
        AssertClean();
    }

    /// <summary>
    /// Text of the box of wait-closed.g:6, which has no title
    /// </summary>
    private const string CloseBoxText = "Please close both doors and press ok!";

    /// <summary>
    /// Echo of prepare.g:70
    /// </summary>
    private const string NotAutomaticEcho = "Error: machine is not in automatic mode! abort!";

    /// <summary>
    /// prepare.g stopped the print with its M0: M0 ran once on File, stop.g ran once as its macro (GCodes2.cpp:818-833, GCodes.cpp:5106-5121 at RRF
    /// 00da63feb), RRF and DSF finished the print normally (JobProcessor.cs:1033, :858), the job did not reach its end, and I3 to I5 hold up to the call
    /// of prepare.g
    /// </summary>
    private async Task AssertStoppedByM0Async()
    {
        await Invariants.AssertEndStoppedByCodeAsync(JobFile, Job.IndexOf(PrepareCall, StringComparison.Ordinal));
        Assert.Multiple(() =>
        {
            Assert.That(ExecutedCodes(CodeChannel.File).Count(code => code == "M0"), Is.EqualTo(1));
            FakePacket[] macros = [.. Firmware.GetSentPackets().Where(packet => packet.Request == Request.ExecuteMacro && packet.Channel == CodeChannel.File)];
            Assert.That(macros.Where(packet => packet.Text == "stop.g").Select(packet => packet.IsFromCode), Is.EqualTo(new[] { true }), "stop.g did not run once as a macro of M0");
            Assert.That(Messages, Has.One.StartsWith("Finished printing file 0:/gcodes/" + JobFile));
            Assert.That(Messages, Has.One.EqualTo("Finished job file"));
            Assert.That(Messages, Has.None.EqualTo(JobEndEcho));
        });
    }

    /// <summary>
    /// Case 5: the operator cancels the first box from the console with M292 P1. RRF ends only the macro of the box, prepare.g, because M291 without J
    /// aborts on a cancel (MessageBox.h:23-24) and prepare.g has a caller (GCodes.cpp:627-648, FileMacroCyclesReturn at :3894-3918, AbortFile(false) in
    /// SBC mode). The job goes on after the M98 and runs to its end; nothing of prepare.g after the box runs
    /// </summary>
    [Test]
    public async Task CancelledDoorBoxEndsOnlyPrepareG()
    {
        await StartWithPrepareAsync(true);
        FakeMessageBoxAnswerer answerer = Host.AnswerMessageBoxes(box => null);
        HoldJobMove();
        await StartJobAsync(Job);
        Assert.That(await WaitForAsync(() => answerer.Answered.Count == 1, TimeSpan.FromSeconds(30)), Is.True, "prepare.g showed no door box");
        MessageBox box = answerer.Answered[0].Box;
        Assert.That(box.Message, Is.EqualTo(FirstBoxText));
        Assert.That((await Host.ExecuteAsync($"M292 P1 S{box.Seq}")).Trim(), Is.Empty, "M292 replies ok with an empty reply, GCodes7.cpp:121-154");

        WaitForJobBody();
        await Invariants.AssertStepAsync("door box cancelled");
        Assert.Multiple(() =>
        {
            Assert.That(answerer.Answered, Has.Count.EqualTo(1), "prepare.g showed another box");
            Assert.That(Messages, Has.One.EqualTo("Aborted macro file 0:/sys/meltingplot/print/prepare.g"));
            Assert.That(ExecutedCodes(CodeChannel.File), Has.None.EqualTo("M116").And.None.EqualTo("M0"), "prepare.g went on after the box");
            Assert.That(Global("door_left_switch_checked"), Is.EqualTo(NotChecked));
            Assert.That(Global("door_right_switch_checked"), Is.EqualTo(NotChecked));
        });

        ReleaseJobMove();
        await WaitForJobEndAsync();
        Report(answerer);
        await Invariants.AssertEndAsync(JobFile);
        Assert.That(Messages, Has.One.EqualTo(JobEndEcho));
        AssertClean();
    }
}
