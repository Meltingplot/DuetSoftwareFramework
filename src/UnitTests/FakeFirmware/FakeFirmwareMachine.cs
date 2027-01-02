using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Change of the status that the fake firmware computes for state.status, see <see cref="FakeFirmware.GetStatusHistory"/>
/// </summary>
/// <param name="Status">New status, e.g. "pausing"</param>
/// <param name="PacketIndex">Number of packets written to DSF before the change: the packets of <see cref="FakeFirmware.GetSentPackets"/> with a lower
/// index were written before it</param>
public sealed record FakeStatusChange(string Status, int PacketIndex);

/// <summary>
/// Machine emulation of the fake firmware: test API. The emulation itself is in FakeGCodesMachine.cs
/// </summary>
public sealed partial class FakeFirmware
{
    /// <summary>
    /// Emulate the machine state that print jobs and their macros read back from the object model, see FakeGCodesMachine.cs. Ground truth is RRF
    /// 00da63feb (Meltingplot fork):
    /// <list type="bullet">
    /// <item>G0/G1 with axes, R (restore point), F and E (one value, shared by the drives of the current tool), relative and absolute (G90/G91, M82/M83),
    /// G4, M400, firmware retraction (G10/G11 without parameters, M207) with the Z hop of the tool;</item>
    /// <item>T-codes with the tool change states, the macros that P allows, the tool change restore point and state.previousTool;</item>
    /// <item>tool heaters with M568 (R, S, A) and M116 (P, H, none), where a heater reaches its set temperature at once;</item>
    /// <item>filaments: M701 and M702 with load.g and unload.g, M703, M92 E (which zeroes the extruder position), M572 with one value, M309 and the
    /// speed and extrusion factors of M220 and M221, which apply to moves with axes outside system macros (FakeGCodesFilament.cs);</item>
    /// <item>M591 for a rotating magnet filament monitor (P3, P4) and a monitor that follows the feed (<see cref="FollowFilamentFeed"/>,
    /// <see cref="FeedFilamentByHand"/>); otherwise the monitors keep the values that <see cref="SetFilamentMonitorPercentages"/> sets;</item>
    /// <item>the pause restore point with the user position, the virtual extruder position, the feed rate and the tool, the restore of the position on
    /// resume (all axes but Z, then Z) and the end of the Z hop when a print stops;</item>
    /// <item>job.file.fileName while a print runs (with <see cref="EmulatePrinting"/>);</item>
    /// <item>a clock: a move adds its length divided by its feed rate, a dwell its time, and the steps that wait for standstill wait for the end of the
    /// queued moves. state.upTime and state.msUpTime report it.</item>
    /// </list>
    /// The machine state lives in the object model: positions in move.axes[] and move.extruders[], move.virtualEPos, state.currentTool,
    /// state.previousTool, state.restorePoints, tools[], heat.heaters[] and the modal state of each channel from inputs[] when the emulation is switched
    /// on. Load the object model of a printer before or with <see cref="LoadObjectModel"/>.
    /// <para>
    /// Not emulated: real motion and its timing (accelerations, M203 limits, moves that a pause skips), axis limits (M208) and M564 (a move of an axis that
    /// is not homed always fails, as with the default H1), tool offsets other than 0 and workplace offsets (G10 L/P, G92, G53 differences),
    /// volumetric and cold extrusion, several E values, arcs, G1 H2 to H4, the fallbacks tfree.g, tpre.g and tpost.g, M143, M592, the other filament
    /// monitor types, sensors.filamentMonitors[].status and calibrated, heater dynamics and faults, M116 C, the last tool that put a heater on
    /// standby, the spindle and the updates of inputs[]. Message boxes and their answers do not depend on this switch (FakeGCodesMessageBox.cs,
    /// <see cref="FakeFirmwareHost.AnswerMessageBoxes"/>)
    /// </para>
    /// </summary>
    public bool EmulateMachine
    {
        get
        {
            lock (_lock)
            {
                return _emulateMachine;
            }
        }
        set
        {
            lock (_lock)
            {
                _emulateMachine = value;
                if (value)
                {
                    _gcodes.LoadMachineState();
                }
            }
        }
    }
    private bool _emulateMachine;

    /// <summary>
    /// Run daemon.g on the Daemon channel as RRF does (GCodes.cpp:710-728 at RRF 00da63feb, FakeGCodesDaemon.cs): 1 s after the start, and 10 s after
    /// daemon.g has ended, the clock moving on by the wait. While daemon.g runs, it paces the clock of <see cref="EmulateMachine"/>: G4 waits for
    /// standstill only after motion of its own channel (GCodes.cpp:4100-4109), so the dwells of daemon.g move the clock on, and a move waits while 2 s of
    /// motion are queued (DDARing.cpp:166-184). The job then moves on with the time daemon.g sees, as on the machine. Codes that DSF sends on the Daemon
    /// channel outside daemon.g are not taken, as in RRF. Off by default
    /// </summary>
    public bool EmulateDaemon
    {
        get
        {
            lock (_lock)
            {
                return _emulateDaemon;
            }
        }
        set
        {
            lock (_lock)
            {
                _emulateDaemon = value;
            }
        }
    }
    private bool _emulateDaemon;

    /// <summary>
    /// Emulate the expression triggers of M581.1 (FakeGCodesDaemon.cs, TriggerItem.cpp at RRF 00da63feb): the main task evaluates them in every spin
    /// and marks a trigger pending when its expression changes from false to true, so that triggerN.g runs on the Trigger channel. The time of D is
    /// taken from the clock of <see cref="EmulateMachine"/>. Off by default
    /// </summary>
    public bool EmulateExpressionTriggers
    {
        get
        {
            lock (_lock)
            {
                return _emulateExpressionTriggers;
            }
        }
        set
        {
            lock (_lock)
            {
                _emulateExpressionTriggers = value;
            }
        }
    }
    private bool _emulateExpressionTriggers;

    /// <summary>
    /// Replace the object model by a copy of another one, e.g. the model of the lab printer, see <see cref="FakeObjectModel.Load"/>. With
    /// <see cref="EmulateMachine"/> the machine state is read from it again
    /// </summary>
    /// <param name="model">Object model keys as JSON</param>
    public void LoadObjectModel(JsonObject model)
    {
        lock (_lock)
        {
            ObjectModel.Load(model);
            if (_emulateMachine)
            {
                _gcodes.LoadMachineState();
            }
        }
    }

    /// <summary>
    /// Set the percentages of a Duet3D filament monitor that a filament error macro reads, sensors.filamentMonitors[].avgPercentage and lastPercentage. RRF
    /// reports them as live values and null while it has no data (Duet3DFilamentMonitor.cpp:41-42)
    /// </summary>
    /// <param name="monitor">Index of the filament monitor</param>
    /// <param name="avgPercentage">Average measured percentage or null</param>
    /// <param name="lastPercentage">Last measured percentage or null</param>
    public void SetFilamentMonitorPercentages(int monitor, int? avgPercentage, int? lastPercentage)
    {
        lock (_lock)
        {
            ObjectModel.SetLive($"sensors.filamentMonitors[{monitor}].avgPercentage", (avgPercentage is int avg) ? JsonValue.Create(avg) : null);
            ObjectModel.SetLive($"sensors.filamentMonitors[{monitor}].lastPercentage", (lastPercentage is int last) ? JsonValue.Create(last) : null);
        }
    }

    /// <summary>
    /// Let the Duet3D rotating magnet filament monitor of an extruder (sensors.filamentMonitors[extruder]) follow the feed: from now on its wheel turns
    /// with every extrusion of the extruder by <paramref name="ratio"/> mm per commanded mm, and the monitor measures it as the toolboard firmware does
    /// (FakeGCodesFilament.cs): position, avgPercentage, lastPercentage, minPercentage, maxPercentage and totalExtrusion follow, M591 resets the
    /// measurement. Call it again to change the ratio, e.g. 0 when the filament has run out. Without this call a monitor keeps the values that
    /// <see cref="SetFilamentMonitorPercentages"/> sets. Like RRF with the toolboard, a monitor that follows the feed raises the filament_error event
    /// itself when a segment it compares lies outside the range of M591 R and the monitor is enabled (FakeGCodesFilament.cs, ReportFilamentStatus)
    /// </summary>
    /// <param name="extruder">Extruder, which is also the index of its monitor (FilamentMonitor::filamentSensors, FilamentMonitor.cpp:33)</param>
    /// <param name="ratio">Filament movement the wheel measures per commanded mm at the steps per mm <paramref name="trueStepsPerMm"/>, 1 = 100 %,
    /// 0 = the filament does not move</param>
    /// <param name="trueStepsPerMm">Steps per mm at which the gear moves the filament by the commanded length, or null if the ratio does not depend on
    /// move.extruders[].stepsPerMm. With a value the wheel turns by <paramref name="ratio"/> times stepsPerMm / trueStepsPerMm per commanded mm, so
    /// that M92 E changes what the monitor measures, as on the machine where M92 E sets the steps per mm of the toolboard (GCodes2.cpp:1739-1771)</param>
    public void FollowFilamentFeed(int extruder, double ratio, double? trueStepsPerMm = null)
    {
        lock (_lock)
        {
            _gcodes.FollowFilamentFeed(extruder, ratio, trueStepsPerMm);
        }
    }

    /// <summary>
    /// Push or pull filament through the monitor of an extruder by hand, without commanded extrusion: its wheel turns (sensors.filamentMonitors[].position),
    /// and a monitor that checks all moves (A1) adds the movement to the segment it measures. The monitor must follow the feed
    /// (<see cref="FollowFilamentFeed"/>)
    /// </summary>
    /// <param name="extruder">Extruder</param>
    /// <param name="millimetres">Filament moved, positive towards the nozzle</param>
    public void FeedFilamentByHand(int extruder, double millimetres)
    {
        lock (_lock)
        {
            _gcodes.FeedFilamentByHand(extruder, millimetres);
        }
    }

    /// <summary>
    /// Every status that the fake firmware has computed for state.status (RepRap::GetStatusIndex, see FakeFirmware.UpdateStatus), in order, with the
    /// position among the written packets, so that a test can tell which macro request or PrintPaused came in which state. The status is computed
    /// after each spin of the fake main task and for each object model query, so a status that is entered and left within one spin is not recorded
    /// </summary>
    /// <returns>Status changes in order</returns>
    public IReadOnlyList<FakeStatusChange> GetStatusHistory()
    {
        lock (_lock)
        {
            return [.. _statusHistory];
        }
    }
    private readonly List<FakeStatusChange> _statusHistory = [];

    /// <summary>
    /// Clock of the machine emulation in ms since the start of the firmware, see state.upTime and state.msUpTime
    /// </summary>
    public long MachineClockMilliseconds
    {
        get
        {
            lock (_lock)
            {
                return _gcodes.ClockMilliseconds;
            }
        }
    }
}
