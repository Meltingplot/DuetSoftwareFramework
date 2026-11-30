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
    /// <item>tool heaters with M568 (R, S, A) and M116 (P, H), where a heater reaches its set temperature at once, and M703;</item>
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
    /// is not homed always fails, as with the default H1), tool and workplace offsets (G10 L/P, G92, G53 differences), M92, M220/M221, volumetric and cold
    /// extrusion, several E values, arcs, G1 H2 to H4, the fallbacks tfree.g, tpre.g and tpost.g, M591 and the filament monitors (set their values with
    /// <see cref="SetFilamentMonitorPercentages"/>), heater dynamics and faults, M116 C and M116 without parameters, the last tool that put a heater on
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
