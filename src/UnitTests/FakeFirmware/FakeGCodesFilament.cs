using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using DuetAPI.Commands;
using DuetControlServer.Link.Protocol.Shared;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Filament codes of the machine emulation (<see cref="FakeFirmware.EmulateMachine"/>): M701 and M702 with the filament of a tool, M92 E, M220, M221,
/// M572, M309 and M591 with a Duet3D rotating magnet filament monitor on a CAN board, which can follow the feed (<see cref="FollowFilamentFeed"/>). Ground
/// truth is RRF
/// 00da63feb (Meltingplot fork) and, for the measurement of a monitor on a CAN board, Duet3Expansion 42e230588 (Meltingplot fork),
/// src/FilamentMonitors/RotatingMagnetFilamentMonitor.cpp ("D3E RMFM") and FilamentMonitor.cpp ("D3E FM")
/// </summary>
internal sealed partial class FakeGCodes
{
    #region M701 and M702
    /// <summary>
    /// Filament that the running M701 loads, see GCodes::filamentToLoad (GCodes.cpp:4902). Like in RRF there is one for all channels
    /// </summary>
    private string _filamentToLoad = string.Empty;

    /// <summary>
    /// Filament extruder of a tool, or -1 if the tool has none, see tools[].filamentExtruder (Tool.cpp:211-213). A tool without one has no filament
    /// (Tool::GetFilament)
    /// </summary>
    private int FilamentExtruderOf(int tool) => (int)(Model.GetNumber($"tools[{tool}].filamentExtruder") ?? -1);

    /// <summary>
    /// Filament loaded into an extruder, see move.extruders[].filament (Move.cpp:162-166, :293): "" if none is loaded
    /// </summary>
    private string LoadedFilament(int extruder) => Model.GetString($"move.extruders[{extruder}].filament") ?? string.Empty;

    /// <summary>
    /// M701, see GCodes::LoadFilament (GCodes.cpp:4861-4922): the current tool needs a filament. S names the filament to load; the one the tool has
    /// loaded already ends the code (case-insensitive), another one fails while a filament is loaded. Otherwise the name is kept (filamentToLoad), the
    /// frame enters loadingFilament and 0:/filaments/name/load.g runs as a system helper macro that reports a missing file, unless P0 (GCodeBuffer::
    /// TryGetBValue, GCodeBuffer.cpp:934-943) leaves the macro out. The filament is loaded when the state machine takes the step after the macro, see
    /// <see cref="FinishFilamentChange"/>. Without S the code reports the loaded filament. Not emulated: the length limit of the name
    /// </summary>
    private ActResult LoadFilament(FakeGCodeBuffer gb, FakeCode code)
    {
        int tool = CurrentToolNumber;
        if (!ToolExists(tool))
        {
            return HandleResult(gb, CodeResult.Error, "No tool selected");
        }
        int extruder = FilamentExtruderOf(tool);
        if (extruder < 0)
        {
            return HandleResult(gb, CodeResult.Error, "Loading filament into the selected tool is not supported");
        }

        bool runMacro = !code.HasParameter('P') || GetInt(gb, code, 'P') > 0;
        string loaded = LoadedFilament(extruder);
        if (!code.HasParameter('S'))
        {
            return HandleResult(gb, CodeResult.Ok, (loaded.Length > 0) ? $"Loaded filament in the selected tool: {loaded}" : "No filament loaded in the selected tool");
        }

        string name = GetQuotedString(gb, code, 'S', true);
        if (name.Contains(','))
        {
            return HandleResult(gb, CodeResult.Error, "Filament names must not contain commas");
        }
        if (string.Equals(name, loaded, StringComparison.OrdinalIgnoreCase))
        {
            // Filament already loaded - nothing to do
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }
        if (loaded.Length > 0)
        {
            return HandleResult(gb, CodeResult.Error, "Unload the current filament before you attempt to load another one");
        }

        _filamentToLoad = name;
        return StartFilamentMacro(gb, code, FakeMachineState.MachineStateKind.LoadingFilament, runMacro ? $"0:/filaments/{name}/load.g" : null);
    }

    /// <summary>
    /// M702, see GCodes::UnloadFilament (GCodes.cpp:4925-4952): the current tool needs a filament. If one is loaded, the frame enters unloadingFilament and
    /// 0:/filaments/name/unload.g runs as a system helper macro that reports a missing file, unless P0 leaves the macro out. The filament is unloaded when
    /// the state machine takes the step after the macro, see <see cref="FinishFilamentChange"/>. Without a filament the code does nothing
    /// </summary>
    private ActResult UnloadFilament(FakeGCodeBuffer gb, FakeCode code)
    {
        int tool = CurrentToolNumber;
        if (!ToolExists(tool))
        {
            return HandleResult(gb, CodeResult.Error, "No tool selected");
        }
        int extruder = FilamentExtruderOf(tool);
        if (extruder < 0)
        {
            return HandleResult(gb, CodeResult.Error, "Unloading filament from this tool is not supported");
        }

        bool runMacro = !code.HasParameter('P') || GetInt(gb, code, 'P') > 0;
        string loaded = LoadedFilament(extruder);
        if (loaded.Length == 0)
        {
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }
        return StartFilamentMacro(gb, code, FakeMachineState.MachineStateKind.UnloadingFilament, runMacro ? $"0:/filaments/{loaded}/unload.g" : null);
    }

    /// <summary>
    /// Enter loadingFilament or unloadingFilament and run the macro of M701 or M702 with DoFileMacro(gb, file, true, SystemHelperMacroCode)
    /// (GCodes.cpp:4904-4909, :4946-4951). As with M703 the code is finished once DoFileMacro has returned; its reply then belongs to the macro frame. The
    /// final reply comes from the state machine step after the macro (GCodes4.cpp:2018-2030), because the frame of the code is not in the normal state
    /// when the macro ends (GCodes.cpp:813-824)
    /// </summary>
    private ActResult StartFilamentMacro(FakeGCodeBuffer gb, FakeCode code, FakeMachineState.MachineStateKind state, string? fileName)
    {
        FakeMachineState ms = gb.MachineState;
        ms.State = state;
        ms.StateCode = code;
        if (fileName is null)
        {
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }

        void finish(bool _) => gb.SetFinished(HandleResult(gb, CodeResult.Ok, string.Empty) == ActResult.Finished);
        bool? started = DoFileMacro(gb, fileName, true, SystemHelperMacroCode, [], null, finish);
        return (started is null) ? ActResult.Blocked : HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// State machine step after load.g or unload.g (GCodes4.cpp:1862-1886): the tool that is current now takes the filament of M701 or has its filament
    /// unloaded (Filament::Load and Unload, Filament.cpp:30-40). Filament::SaveAssignments announces the change (reprap.MoveUpdated, Filament.cpp:92); the
    /// file it writes (sys/filaments.csv) is not emulated
    /// </summary>
    /// <param name="load">Whether M701 loads a filament, else M702 unloads one</param>
    private void FinishFilamentChange(bool load)
    {
        int tool = CurrentToolNumber;
        if (ToolExists(tool) && FilamentExtruderOf(tool) is int extruder and >= 0)
        {
            Model.Set($"move.extruders[{extruder}].filament", JsonValue.Create(load ? _filamentToLoad : string.Empty));
        }
    }
    #endregion

    #region M92, M220, M221, M572 and M309
    /// <summary>
    /// M220 with S, see GCodes2.cpp:2883-2910: the speed factor of the motion system, at least 1 %, reported as move.speedFactor with 2 decimals
    /// (Move.cpp:196). It scales the feed rate of the moves it applies to (<see cref="DoStraightMove"/>). Not emulated: the report without S and the
    /// change of a move that has not started yet
    /// </summary>
    private ActResult SetSpeedFactor(FakeGCodeBuffer gb, FakeCode code)
    {
        if (!code.HasParameter('S'))
        {
            firmware.LogUnemulated($"{code} (report)");
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }
        double speedFactor = GetPositiveFloat(gb, code, 'S') * 0.01;
        if (speedFactor < 0.01)
        {
            return HandleResult(gb, CodeResult.Error, "Invalid speed factor");
        }
        Model.Set("move.speedFactor", JsonValue.Create(Math.Round(speedFactor, 2)));
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// Extrusion factor of an extruder (GCodes::GetExtrusionFactor, GCodes.cpp:5779), 1 if the object model has none
    /// </summary>
    private double ExtrusionFactor(int extruder) => Model.GetNumber($"move.extruders[{extruder}].factor") ?? 1.0;

    /// <summary>
    /// M221 with S, see GCodes2.cpp:2912-2950: the extrusion factor of the extruder of D, else of the extruders of the current tool, at least 1 % and at
    /// most 200 % (SetExtrusionFactor, GCodes.cpp:6153-6159), reported as move.extruders[].factor with 3 decimals (Move.cpp:292). It scales the extrusion
    /// of the moves it applies to (<see cref="DoStraightMove"/>). Not emulated: the report without S and the change of moves that are queued already
    /// </summary>
    private ActResult SetExtrusionFactor(FakeGCodeBuffer gb, FakeCode code)
    {
        int numExtruders = Model.GetCount("move.extruders");
        bool seenD = code.HasParameter('D');
        int extruder = seenD ? (int)GetLimitedUIValue(gb, code, 'D', (uint)numExtruders) : 0;
        int tool = CurrentToolNumber;
        if (!seenD && !ToolExists(tool))
        {
            return HandleResult(gb, CodeResult.Error, "No tool selected");
        }
        if (!code.HasParameter('S'))
        {
            firmware.LogUnemulated($"{code} (report)");
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }

        double factor = GetPositiveFloat(gb, code, 'S') * 0.01;
        if (factor >= 0.01)
        {
            foreach (int e in seenD ? [extruder] : GetToolInts(tool, "extruders"))
            {
                Model.Set($"move.extruders[{e}].factor", JsonValue.Create(Math.Round(Math.Min(factor, 2.0), 3)));
            }
        }
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// Smallest steps/mm, MinimumStepsPerMm (Configuration.h:45)
    /// </summary>
    private const double MinimumStepsPerMm = 0.01;

    /// <summary>
    /// M92, see GCodes2.cpp:1706-1786: it waits for standstill, then sets the steps/mm of each axis and extruder given (one E value is used for all,
    /// GCodeBuffer::GetFloatArray with doPad, GCodeBuffer.cpp:750-762). S is the microstepping the value belongs to; it is converted to the current
    /// microstepping (Move::SetDriveStepsPerMm, Move2.cpp:162-178). AdjustEndpoint (GCodes.cpp:351-362) then writes the drive's last endpoint, scaled
    /// by the ratio, into the motor position. An extruder's endpoint does not follow the extrusion (DDA.cpp:415-426 keeps the extrusion in
    /// directionVector), so the reported extruder position becomes 0; the CHX 350 saw that at every M92 E (CHX CLAUDE.md, "The mode-downgrade window",
    /// QA journals of 2026-09-30 and 10-02). An axis keeps its position, its endpoint is scaled with the steps/mm. Not emulated: the report without parameters and the update of CAN boards
    /// </summary>
    private ActResult SetStepsPerMm(FakeGCodeBuffer gb, FakeCode code)
    {
        if (!code.HasParameter('E') && !HasAxisParameter(code))
        {
            firmware.LogUnemulated($"{code} (report)");
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }
        if (!LockAllMovementSystemsAndWaitForStandstill(gb))
        {
            return ActResult.NotFinished;
        }

        uint requestedMicrostepping = code.HasParameter('S') ? GetUInt(gb, code, 'S') : 0;
        foreach (int axis in Enumerable.Range(0, NumAxes).Where(axis => AxisLetter(axis) is char letter and not '\0' && code.HasParameter(letter)))
        {
            SetDriveStepsPerMm($"move.axes[{axis}]", GetPositiveFloat(gb, code, AxisLetter(axis)), requestedMicrostepping);
        }
        int numExtruders = Model.GetCount("move.extruders");
        double[] values = code.HasParameter('E') ? GetFloatArray(gb, code, 'E', numExtruders, true) : [];
        for (int extruder = 0; extruder < values.Length && extruder < numExtruders; extruder++)
        {
            SetDriveStepsPerMm($"move.extruders[{extruder}]", values[extruder], requestedMicrostepping);
            Model.SetLive($"move.extruders[{extruder}].position", ToModelNumber(0.0));
        }
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// Set the steps/mm of an axis or extruder, see Move::SetDriveStepsPerMm (Move2.cpp:162-178)
    /// </summary>
    private void SetDriveStepsPerMm(string drive, double value, uint requestedMicrostepping)
    {
        if (requestedMicrostepping != 0 && Model.GetNumber($"{drive}.microstepping.value") is double microstepping && microstepping != requestedMicrostepping)
        {
            value = value * microstepping / requestedMicrostepping;
        }
        // stepsPerMm is reported with 2 decimals (Move.cpp:284, :312), MoveUpdated (Move2.cpp:176)
        Model.Set($"{drive}.stepsPerMm", JsonValue.Create(Math.Round(Math.Max(value, MinimumStepsPerMm), 2)));
    }

    /// <summary>
    /// M572 with S, see Move::ConfigurePressureAdvance (Move2.cpp:262-358): the values must not be negative, then it waits for standstill and sets the
    /// pressure advance of the extruders of D, else of the extruders of the current tool. The object model reports it as move.extruders[].pressAdv
    /// (k0, k1, d, ExtruderShaper.cpp:18-25) and the obsolete pressureAdvance (k0, Move.cpp:307). One value sets k0 and k1 and an infinite d, which the
    /// object model shows as null (ObjectModel.cpp:1662-1665). Not emulated: two values with L, the report without S and the update of CAN boards
    /// </summary>
    private ActResult ConfigurePressureAdvance(FakeGCodeBuffer gb, FakeCode code)
    {
        if (!code.HasParameter('S'))
        {
            firmware.LogUnemulated($"{code} (report)");
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }
        double[] k = GetFloatArray(gb, code, 'S', 2, false);
        if (k.Length > 1)
        {
            firmware.LogUnemulated($"{code} (two pressure advance values)");
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }
        if (k[0] < 0.0)
        {
            return HandleResult(gb, CodeResult.Error, "pressure advance values must be non-negative");
        }
        if (!LockAllMovementSystemsAndWaitForStandstill(gb))
        {
            return ActResult.NotFinished;
        }

        int numExtruders = Model.GetCount("move.extruders");
        List<int> extruders = [];
        if (code.HasParameter('D'))
        {
            foreach (double extruder in GetFloatArray(gb, code, 'D', 1, false))
            {
                if (extruder >= numExtruders)
                {
                    return HandleResult(gb, CodeResult.Error, $"Invalid extruder number '{(uint)extruder}'");
                }
                extruders.Add((int)extruder);
            }
        }
        else
        {
            int tool = CurrentToolNumber;
            if (!ToolExists(tool))
            {
                return HandleResult(gb, CodeResult.Error, "No tool selected");
            }
            extruders.AddRange(GetToolInts(tool, "extruders"));
        }

        foreach (int extruder in extruders)
        {
            JsonValue value = JsonValue.Create(Math.Round(k[0], 3));
            Model.Set($"move.extruders[{extruder}].pressAdv", new JsonObject { ["d"] = null, ["k0"] = value.DeepClone(), ["k1"] = value.DeepClone() });
            Model.Set($"move.extruders[{extruder}].pressureAdvance", value);
        }
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// M309 with S, T or A, see Tool::GetSetFeedForward (Tool.cpp:950-986) and GCodes::GetSpecifiedOrCurrentTool (GCodes.cpp:4136-4158): S and T set the
    /// feedforward PWM and temperature of each heater of the tool (one value for all, GetFloatArray with doPad), A the advance in ms. The object model
    /// reports them as tools[].feedForwardPwm, the obsolete feedForward, feedForwardTemp and feedForwardAdvance (Tool.cpp:113-116). Not emulated: the
    /// limit of A (MaxAdvanceMillis, defined outside src/ of RRF) and the report without parameters
    /// </summary>
    private ActResult SetFeedForward(FakeGCodeBuffer gb, FakeCode code)
    {
        int tool;
        if (code.HasParameter('P'))
        {
            tool = (int)GetUInt(gb, code, 'P');
        }
        else
        {
            tool = CurrentToolNumber;
            if (tool < 0)
            {
                throw new FakeExpressionException("No tool number given and no current tool");
            }
        }
        if (!ToolExists(tool))
        {
            throw new FakeExpressionException("Invalid tool number");
        }
        if (!code.HasParameter('S') && !code.HasParameter('T') && !code.HasParameter('A'))
        {
            firmware.LogUnemulated($"{code} (report)");
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }

        int heaterCount = GetToolInts(tool, "heaters").Length;
        JsonArray ToArray(double[] values) => [.. values.Take(heaterCount).Select(value => (JsonNode?)ToModelNumber(value))];
        if (code.HasParameter('S'))
        {
            JsonArray pwm = ToArray(GetFloatArray(gb, code, 'S', heaterCount, true));
            Model.Set($"tools[{tool}].feedForwardPwm", pwm);
            Model.Set($"tools[{tool}].feedForward", pwm.DeepClone());
        }
        if (code.HasParameter('T'))
        {
            Model.Set($"tools[{tool}].feedForwardTemp", ToArray(GetFloatArray(gb, code, 'T', heaterCount, true)));
        }
        if (code.HasParameter('A'))
        {
            Model.Set($"tools[{tool}].feedForwardAdvance", JsonValue.Create((int)GetUInt(gb, code, 'A')));
        }
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }
    #endregion

    #region M591 and the filament monitors
    /// <summary>
    /// Defaults of a new rotating magnet filament monitor (RotatingMagnetFilamentMonitor.h:39-42, constructor at RotatingMagnetFilamentMonitor.cpp:69-77)
    /// and of every filament monitor (enableMode 0, FilamentMonitor.cpp:75-76)
    /// </summary>
    private const double DefaultMmPerRev = 25.1, DefaultMinMovementAllowed = 0.6, DefaultMaxMovementAllowed = 1.6, DefaultMinimumExtrusionCheckLength = 3.0;

    /// <summary>
    /// Commanded extrusion over which a monitor calibrates after it has been reset, in mm (D3E RMFM:501-515)
    /// </summary>
    private const double MonitorCalibrationLength = 10.0;

    /// <summary>
    /// Counts of the sensor angle per revolution of the wheel, a 10-bit angle (TypeMagnetAngleMask, RotatingMagnetFilamentMonitor.h:66)
    /// </summary>
    private const int MonitorAnglesPerRevolution = 1024;

    /// <summary>
    /// State of the measurement of a monitor that follows the feed, see D3E RMFM:484-584 (MagneticMonitorState idle, calibrating, comparing)
    /// </summary>
    private enum MonitorMeasurementState
    {
        Idle,
        Calibrating,
        Comparing
    }

    /// <summary>
    /// Filament monitor of an extruder that follows the feed. The physics is the test's: the wheel moves by <see cref="Ratio"/> mm per commanded mm,
    /// scaled by the e-steps if <see cref="TrueStepsPerMm"/> is set. The rest is the measurement of the toolboard firmware, in mm of filament instead of
    /// revolutions, which cancels the configured mm per revolution
    /// </summary>
    private sealed class FollowedMonitor
    {
        /// <summary>
        /// Filament movement the wheel measures per commanded mm at the true e-steps, 1 = 100 %
        /// </summary>
        public double Ratio { get; set; }

        /// <summary>
        /// Steps of the extruder driver that move the filament by one mm, or null if the wheel follows <see cref="Ratio"/> alone
        /// </summary>
        public double? TrueStepsPerMm { get; set; }

        /// <summary>
        /// Commanded extrusion over which the toolboard has compared since it calibrated, as RRF last received it (calibrationLength, D3E RMFM:639,
        /// Duet3DFilamentMonitor.cpp:296-298 at RRF 00da63feb), or null before the first live data
        /// </summary>
        public int? TotalExtrusion { get; set; }

        /// <summary>
        /// Angle of the wheel in counts, reported as sensors.filamentMonitors[].position (Duet3DFilamentMonitor.cpp:45, D3E RMFM:332, :636)
        /// </summary>
        public double Angle { get; set; }

        public MonitorMeasurementState State { get; set; }

        public double SegmentCommanded { get; set; }

        public double SegmentMeasured { get; set; }

        public double TotalCommanded { get; set; }

        public double TotalMeasured { get; set; }

        public double MinRatio { get; set; }

        public double MaxRatio { get; set; }

        public double LastRatio { get; set; }

        public bool Backwards { get; set; }

        /// <summary>
        /// Reset of the measurement, see RotatingMagnetFilamentMonitor::Reset (D3E RMFM:53-60)
        /// </summary>
        public void Reset()
        {
            SegmentCommanded = SegmentMeasured = LastRatio = 0.0;
            State = MonitorMeasurementState.Idle;
        }
    }

    /// <summary>
    /// Monitors that follow the feed, by extruder
    /// </summary>
    private readonly Dictionary<int, FollowedMonitor> _followedMonitors = [];

    /// <summary>
    /// Let the filament monitor of an extruder follow the feed, see <see cref="FakeFirmware.FollowFilamentFeed"/>
    /// </summary>
    public void FollowFilamentFeed(int extruder, double ratio, double? trueStepsPerMm)
    {
        if (!_followedMonitors.TryGetValue(extruder, out FollowedMonitor? monitor))
        {
            monitor = new FollowedMonitor { Angle = Model.GetNumber($"sensors.filamentMonitors[{extruder}].position") ?? 0.0 };
            _followedMonitors[extruder] = monitor;
            monitor.Reset();
            PublishMonitorData(extruder, monitor);
        }
        monitor.Ratio = ratio;
        monitor.TrueStepsPerMm = trueStepsPerMm;
    }

    /// <summary>
    /// Filament the wheel of a monitor measures per commanded mm. With true e-steps the extruder driver makes the configured steps per commanded mm
    /// (move.extruders[].stepsPerMm, M92 E), which move the filament by those steps over the true ones. M92 sets the steps of a driver on a CAN board
    /// there as well (GCodes2.cpp:1739-1771 at RRF 00da63feb, Move::UpdateRemoteStepsPerMmAndMicrostepping), so the toolboard still converts the steps
    /// it is commanded into the commanded mm (D3E FM:311, :320), and the monitor sees the wrong e-steps as a feed off by their ratio
    /// </summary>
    private double WheelRatio(int extruder, FollowedMonitor monitor) => (monitor.TrueStepsPerMm is double trueStepsPerMm)
        ? monitor.Ratio * (Model.GetNumber($"move.extruders[{extruder}].stepsPerMm") ?? trueStepsPerMm) / trueStepsPerMm
        : monitor.Ratio;

    /// <summary>
    /// Turn the wheel of a monitor that follows the feed without commanded extrusion, see <see cref="FakeFirmware.FeedFilamentByHand"/>
    /// </summary>
    public void FeedFilamentByHand(int extruder, double millimetres)
    {
        if (!_followedMonitors.TryGetValue(extruder, out FollowedMonitor? monitor))
        {
            throw new InvalidOperationException($"The filament monitor of extruder {extruder} does not follow the feed");
        }
        TurnWheel(extruder, monitor, millimetres);
        if (IsMeasuring(extruder) && (Model.GetBool($"sensors.filamentMonitors[{extruder}].configured.allMoves") ?? false))
        {
            // Movement without commanded extrusion is added at the next sync of a segment that counts (D3E RMFM:333-351)
            monitor.SegmentMeasured += millimetres;
        }
        PublishMonitorData(extruder, monitor);
    }

    /// <summary>
    /// Whether the monitor of an extruder measures: the toolboard checks the filament while it is enabled always (S2) or the main board prints (D3E
    /// FM:318-326), which it tells the boards with every time sync (isPrinting = IsReallyPrinting, CanInterface.cpp:935, GCodes.cpp:1425-1435).
    /// Otherwise it clears the measurement
    /// </summary>
    private bool IsMeasuring(int extruder) => Model.GetNumber($"sensors.filamentMonitors[{extruder}].enableMode") == 2 || IsReallyPrinting;

    /// <summary>
    /// Clear the measurement of the monitors that follow the feed and do not measure now, see FilamentMonitor::Spin (D3E FM:318-326) and
    /// RotatingMagnetFilamentMonitor::Clear (D3E RMFM:588-615). Called with every status update, as the toolboard spins on its own
    /// </summary>
    public void SpinFilamentMonitors()
    {
        foreach ((int extruder, FollowedMonitor monitor) in _followedMonitors)
        {
            if (monitor.State != MonitorMeasurementState.Idle && !IsMeasuring(extruder))
            {
                monitor.Reset();
                PublishMonitorData(extruder, monitor);
            }
        }
    }

    /// <summary>
    /// Forget the measurements after the model has been loaded or the firmware reset. The monitors keep following the feed
    /// </summary>
    private void ResetFollowedMonitors()
    {
        foreach ((int extruder, FollowedMonitor monitor) in _followedMonitors)
        {
            monitor.Angle = Model.GetNumber($"sensors.filamentMonitors[{extruder}].position") ?? 0.0;
            monitor.Reset();
        }
    }

    /// <summary>
    /// Feed the commanded extrusion of an extruder to its monitor, if it follows the feed. The wheel turns with every move (<see cref="WheelRatio"/>).
    /// The measurement takes the extrusion while the monitor measures (<see cref="IsMeasuring"/>) and the move counts: every extruding move with A1
    /// (allMoves), else only printing moves, which move X or Y and extrude forward (DDA.cpp:491, D3E RMFM:344-351). A segment is checked once its
    /// commanded extrusion has reached the sample distance E (D3E RMFM:465-469); the fake ends segments exactly there, the toolboard when it next spins.
    /// Each check reports its status to RRF (<see cref="ReportFilamentStatus"/>). Not emulated: the sync with the sensor's start bits, the delay after a
    /// printing move starts (SyncDelayMillis) and the overdue check (D3E RMFM:470-479)
    /// </summary>
    /// <param name="extruder">Extruder</param>
    /// <param name="commanded">Commanded extrusion in mm</param>
    /// <param name="printingMove">Whether the move moves X or Y and extrudes forward</param>
    private void FeedFilamentMonitor(int extruder, double commanded, bool printingMove)
    {
        if (!_followedMonitors.TryGetValue(extruder, out FollowedMonitor? monitor))
        {
            return;
        }

        double ratio = WheelRatio(extruder, monitor);
        TurnWheel(extruder, monitor, commanded * ratio);
        if (IsMeasuring(extruder) && (printingMove || (Model.GetBool($"sensors.filamentMonitors[{extruder}].configured.allMoves") ?? false)))
        {
            double sampleDistance = Model.GetNumber($"sensors.filamentMonitors[{extruder}].configured.sampleDistance") ?? DefaultMinimumExtrusionCheckLength;
            double left = commanded;
            while (left != 0.0)
            {
                double take = (left > 0.0 && monitor.SegmentCommanded + left >= sampleDistance) ? Math.Max(sampleDistance - monitor.SegmentCommanded, 0.0) : left;
                monitor.SegmentCommanded += take;
                monitor.SegmentMeasured += take * ratio;
                left = (take == left) ? 0.0 : left - take;
                if (monitor.SegmentCommanded >= sampleDistance - 1e-9)
                {
                    FilamentSensorStatus status = CheckFilament(extruder, monitor, monitor.SegmentCommanded, monitor.SegmentMeasured);
                    monitor.SegmentCommanded = monitor.SegmentMeasured = 0.0;
                    PublishMonitorData(extruder, monitor);
                    ReportFilamentStatus(extruder, status);
                }
            }
        }
        else if (monitor.State != MonitorMeasurementState.Idle && !IsMeasuring(extruder))
        {
            monitor.Reset();
        }
        PublishMonitorData(extruder, monitor);
    }

    /// <summary>
    /// Turn the wheel by an amount of filament, in counts of the configured mm per revolution
    /// </summary>
    private void TurnWheel(int extruder, FollowedMonitor monitor, double millimetres)
    {
        double mmPerRev = Model.GetNumber($"sensors.filamentMonitors[{extruder}].configured.mmPerRev") ?? DefaultMmPerRev;
        double angle = (monitor.Angle + millimetres / mmPerRev * MonitorAnglesPerRevolution) % MonitorAnglesPerRevolution;
        monitor.Angle = (angle < 0.0) ? angle + MonitorAnglesPerRevolution : angle;
    }

    /// <summary>
    /// Status of a filament monitor, see FilamentSensorStatus (CANlib RRF3Common.h:139-147 at c9120ff14). The value is the P parameter of the
    /// filament_error event
    /// </summary>
    private enum FilamentSensorStatus
    {
        NoMonitor,
        Ok,
        NoDataReceived,
        NoFilament,
        TooLittleMovement,
        TooMuchMovement,
        SensorError
    }

    /// <summary>
    /// Let RRF handle the status the toolboard reports after a segment check, see FilamentMonitor::Spin (FilamentMonitor.cpp:457-489 at RRF 00da63feb):
    /// a status other than ok raises the filament_error event with the status as P, the CAN address of the extruder's board as B and the extruder as D,
    /// if the monitor is enabled always (S2), or enabled while printing (S1) and the print is really printing, and RRF does not simulate. RRF raises it
    /// when the status it last received from the toolboard (UpdateRemoteFilamentStatus, :533-561) differs from the one it saw before. The toolboard
    /// returns ok from every poll in which no segment is due (D3E RMFM:456, :465-469) and sends a changed status at once (D3E FM:350-353), so every
    /// segment that fails starts from ok and raises the event; Event::AddEvent drops it while a similar one is queued or handled (Event.cpp:37-78). On
    /// the machine RRF sees the failed status only if its main loop reads it before the toolboard's next report of ok has arrived; daemon.g:337-338 of
    /// the CHX says that about half of the P=4 events of the monitor never reached filament-error.g. The fake loses none
    /// </summary>
    private void ReportFilamentStatus(int extruder, FilamentSensorStatus status)
    {
        int enableMode = (int)(Model.GetNumber($"sensors.filamentMonitors[{extruder}].enableMode") ?? 0);
        if (status != FilamentSensorStatus.Ok && !IsSimulating && (enableMode == 2 || (enableMode == 1 && IsReallyPrinting)))
        {
            AddEvent(FakeEventType.FilamentError, (uint)status, ExtruderBoardAddress(extruder), (uint)extruder, string.Empty);
        }
    }

    /// <summary>
    /// CAN address of the board of an extruder's driver, see fs.driverId.GetBoardAddress() in FilamentMonitor.cpp:487 at RRF 00da63feb: the part of
    /// move.extruders[].driver before the dot, 0 for a driver of the main board
    /// </summary>
    private uint ExtruderBoardAddress(int extruder)
    {
        string driver = Model.GetString($"move.extruders[{extruder}].driver") ?? string.Empty;
        int dot = driver.IndexOf('.');
        return (dot > 0 && uint.TryParse(driver[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out uint board)) ? board : 0;
    }

    /// <summary>
    /// Compare a segment, see RotatingMagnetFilamentMonitor::CheckFilament (D3E RMFM:484-585): the first segment after a reset starts the calibration,
    /// which ends once 10 mm have been commanded; from then on each segment updates the totals and the last, lowest and highest ratio. While it compares,
    /// a monitor that is enabled reports too little movement below the lowest allowed ratio of R and too much above the highest one, already for the
    /// segment that ends the calibration with the ratio of the calibration (D3E RMFM:548-582). The ratios are in mm of filament per commanded mm, which
    /// the toolboard gets by multiplying revolutions per mm with the configured mm per revolution (D3E RMFM:513, :543)
    /// </summary>
    /// <returns>Status of the segment</returns>
    private FilamentSensorStatus CheckFilament(int extruder, FollowedMonitor monitor, double commanded, double measured)
    {
        switch (monitor.State)
        {
            case MonitorMeasurementState.Idle:
                monitor.State = MonitorMeasurementState.Calibrating;
                monitor.TotalCommanded = commanded;
                monitor.TotalMeasured = measured;
                break;

            case MonitorMeasurementState.Calibrating:
                monitor.TotalCommanded += commanded;
                monitor.TotalMeasured += measured;
                if (monitor.TotalCommanded >= MonitorCalibrationLength)
                {
                    monitor.Backwards = monitor.TotalMeasured < 0.0;
                    if (monitor.Backwards)
                    {
                        monitor.TotalMeasured = -monitor.TotalMeasured;
                    }
                    double ratio = monitor.TotalMeasured / monitor.TotalCommanded;
                    monitor.MinRatio = monitor.MaxRatio = monitor.LastRatio = ratio;
                    monitor.State = MonitorMeasurementState.Comparing;
                }
                break;

            case MonitorMeasurementState.Comparing:
                monitor.TotalCommanded += commanded;
                if (monitor.Backwards)
                {
                    measured = -measured;
                }
                monitor.TotalMeasured += measured;
                double segmentRatio = measured / commanded;
                if (segmentRatio > monitor.MaxRatio)
                {
                    monitor.MaxRatio = segmentRatio;
                }
                else if (segmentRatio < monitor.MinRatio)
                {
                    monitor.MinRatio = segmentRatio;
                }
                monitor.LastRatio = segmentRatio;
                break;
        }

        string path = $"sensors.filamentMonitors[{extruder}]";
        if (monitor.State != MonitorMeasurementState.Comparing || (Model.GetNumber($"{path}.enableMode") ?? 0) == 0)
        {
            return FilamentSensorStatus.Ok;
        }

        // minMovementAllowed and maxMovementAllowed are the values of R divided by 100 (D3E RMFM:111-124)
        double minAllowed = (Model.GetNumber($"{path}.configured.percentMin") ?? 100.0 * DefaultMinMovementAllowed) / 100.0;
        double maxAllowed = (Model.GetNumber($"{path}.configured.percentMax") ?? 100.0 * DefaultMaxMovementAllowed) / 100.0;
        return (monitor.LastRatio < minAllowed) ? FilamentSensorStatus.TooLittleMovement
            : (monitor.LastRatio > maxAllowed) ? FilamentSensorStatus.TooMuchMovement
            : FilamentSensorStatus.Ok;
    }

    /// <summary>
    /// Report the live data of a monitor as RRF does for a monitor on a CAN board (Duet3DFilamentMonitor::UpdateLiveData, Duet3DFilamentMonitor.cpp:
    /// 292-303): the toolboard has live data only while it compares (D3E RMFM:628-651), else avgPercentage, lastPercentage, minPercentage and
    /// maxPercentage are null (Duet3DFilamentMonitor.cpp:41-44). The percentages are rounded like ConvertToPercent (lrintf(100 * f),
    /// FilamentMonitor.h:166-169). totalExtrusion is the commanded extrusion the toolboard sent with its last live data, in whole mm (calibrationLength,
    /// D3E RMFM:639), and keeps its value without live data. Not emulated: calibrated, status, agc and filamentPresent. For a monitor on a CAN board
    /// RRF builds calibrated from members of its own monitor object that the live data of the toolboard never sets (totalMovementMeasured,
    /// minMovementRatio and maxMovementRatio; RotatingMagnetFilamentMonitor.cpp:43-46, :118-126), so the code does not determine its values. No macro of
    /// the CHX reads it
    /// </summary>
    private void PublishMonitorData(int extruder, FollowedMonitor monitor)
    {
        string path = $"sensors.filamentMonitors[{extruder}]";
        if (!Model.HasValue(path))
        {
            return;
        }

        static JsonNode? Percent(double ratio) => JsonValue.Create((int)Math.Round(100.0 * ratio, MidpointRounding.ToEven));
        bool comparing = monitor.State == MonitorMeasurementState.Comparing;
        if (comparing)
        {
            monitor.TotalExtrusion = (int)Math.Round(monitor.TotalCommanded, MidpointRounding.ToEven);
        }
        Model.SetLive($"{path}.position", JsonValue.Create((int)Math.Floor(monitor.Angle)));
        Model.SetLive($"{path}.avgPercentage", comparing ? Percent(monitor.TotalMeasured / monitor.TotalCommanded) : null);
        Model.SetLive($"{path}.lastPercentage", comparing ? Percent(monitor.LastRatio) : null);
        Model.SetLive($"{path}.minPercentage", comparing ? Percent(monitor.MinRatio) : null);
        Model.SetLive($"{path}.maxPercentage", comparing ? Percent(monitor.MaxRatio) : null);
        if (monitor.TotalExtrusion is int totalExtrusion)
        {
            Model.SetLive($"{path}.totalExtrusion", JsonValue.Create(totalExtrusion));
        }
    }

    /// <summary>
    /// M591, see FilamentMonitor::Configure (FilamentMonitor.cpp:205-275) for a rotating magnet monitor (P3, P4) on a CAN board, whose configuration
    /// the toolboard does as well (D3E RMFM:78-133). D names the extruder and is read first (GCodes2.cpp:4168-4173, GetLimitedUIValue at
    /// GCodeBuffer.cpp:687-700). P creates the monitor anew: P0 only deletes it, P3 and P4 create a rotating magnet monitor with the defaults and C, which
    /// needs P. Then S sets the enable mode (0 to 2, FilamentMonitor.cpp:110-114), L the mm per revolution, E the sample distance, R the lowest and
    /// highest movement in percent and A whether all moves are checked (RotatingMagnetFilamentMonitor.cpp:129-174). A monitor that follows the feed
    /// resets its measurement when S or C is given (D3E RMFM:84-100, D3E FM:68-83); one that does not keeps the live data the test has set
    /// (<see cref="FakeFirmware.SetFilamentMonitorPercentages"/>). Not emulated: the other monitor types, the port of C, the report without parameters
    /// and monitors of extruders that the object model has no slot for
    /// </summary>
    private ActResult ConfigureFilamentMonitor(FakeGCodeBuffer gb, FakeCode code)
    {
        if (!code.HasParameter('D'))
        {
            throw new FakeExpressionException("missing parameter 'D'");
        }
        int extruder = (int)GetLimitedUIValue(gb, code, 'D', (uint)Model.GetCount("move.extruders"));
        if (code.HasParameter('C') && !code.HasParameter('P'))
        {
            // FilamentMonitor.cpp:208-212
            throw new FakeExpressionException("missing parameter 'P'");
        }
        string path = $"sensors.filamentMonitors[{extruder}]";
        if (extruder >= Model.GetCount("sensors.filamentMonitors"))
        {
            firmware.LogUnemulated($"{code} (no slot in sensors.filamentMonitors)");
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }

        JsonObject? monitorObject;
        if (code.HasParameter('P'))
        {
            uint type = GetUInt(gb, code, 'P');
            if (type == 0)
            {
                // M591 D# P0 just deletes any existing sensor (FilamentMonitor.cpp:225-235)
                Model.Set(path, null);
                return HandleResult(gb, CodeResult.Ok, string.Empty);
            }
            if (type is not 3 and not 4)
            {
                firmware.LogUnemulated($"{code} (filament monitor type {type})");
                return HandleResult(gb, CodeResult.Ok, string.Empty);
            }
            if (!code.HasParameter('C'))
            {
                // The old monitor is deleted first (FilamentMonitor.cpp:225-230), then FilamentMonitor::Create throws (FilamentMonitor.cpp:278-284)
                Model.Set(path, null);
                throw new FakeExpressionException("missing parameter 'C'");
            }

            // A new monitor starts with position 0 and without live data (Init, RotatingMagnetFilamentMonitor.cpp:79-82; Duet3DFilamentMonitor.h:56)
            // until the toolboard sends its next status (UpdateLiveData, Duet3DFilamentMonitor.cpp:292-296). The fake skips that gap: the object keeps the
            // position and percentages of the old one, as the toolboard reports them again, and a monitor that follows the feed starts its measurement over
            monitorObject = (Model.Get(path) as JsonObject) ?? [];
            monitorObject["type"] = "rotatingMagnet";
            monitorObject["enableMode"] = 0;
            monitorObject["enabled"] = false;
            monitorObject["configured"] = new JsonObject
            {
                ["allMoves"] = false,
                ["mmPerRev"] = DefaultMmPerRev,
                ["percentMax"] = (int)Math.Round(100.0 * DefaultMaxMovementAllowed),
                ["percentMin"] = (int)Math.Round(100.0 * DefaultMinMovementAllowed),
                ["sampleDistance"] = DefaultMinimumExtrusionCheckLength
            };
        }
        else
        {
            monitorObject = Model.Get(path) as JsonObject;
            if (monitorObject is null)
            {
                return HandleResult(gb, CodeResult.Ok, $"Extruder {extruder} has no filament sensor");
            }
        }

        if (!"SLERAC".Any(code.HasParameter) && !code.HasParameter('P'))
        {
            firmware.LogUnemulated($"{code} (report)");
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }

        if (code.HasParameter('S'))
        {
            uint enableMode = GetLimitedUIValue(gb, code, 'S', 3);
            monitorObject["enableMode"] = (int)enableMode;
            monitorObject["enabled"] = enableMode != 0;
        }
        JsonObject configured = (monitorObject["configured"] as JsonObject) ?? [];
        if (code.HasParameter('L'))
        {
            configured["mmPerRev"] = Math.Round(GetFloat(gb, code, 'L'), 2);
        }
        if (code.HasParameter('E'))
        {
            configured["sampleDistance"] = Math.Round(GetFloat(gb, code, 'E'), 1);
        }
        if (code.HasParameter('R'))
        {
            double[] minMax = GetFloatArray(gb, code, 'R', 2, false);
            configured["percentMin"] = (int)minMax[0];
            if (minMax.Length > 1)
            {
                configured["percentMax"] = (int)minMax[1];
            }
        }
        if (code.HasParameter('A'))
        {
            configured["allMoves"] = GetInt(gb, code, 'A') > 0;
        }
        monitorObject["configured"] = configured;

        // reprap.SensorsUpdated (FilamentMonitor.cpp:245, :272)
        Model.Set(path, monitorObject);
        if (_followedMonitors.TryGetValue(extruder, out FollowedMonitor? monitor))
        {
            if (code.HasParameter('S') || code.HasParameter('C'))
            {
                monitor.Reset();
            }
            PublishMonitorData(extruder, monitor);
        }
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }
    #endregion
}
