using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using DuetAPI;
using DuetAPI.Commands;
using DuetControlServer.Link.Protocol.Shared;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Machine state of the emulated main task with <see cref="FakeFirmware.EmulateMachine"/>: axis and extruder positions, tools and their heaters, firmware
/// retraction, restore points and a clock. Ground truth is RRF 00da63feb (Meltingplot fork), src/GCodes/GCodes.cpp, GCodes2.cpp, GCodes4.cpp,
/// src/Movement/RawMove.cpp and src/Tools/Tool.cpp.
/// The state lives in the object model, where DSF and the tests see it. The fields RRF reports as live (move.axes[].userPosition and machinePosition,
/// move.extruders[].position, move.virtualEPos, state.currentTool, state.upTime, state.msUpTime, tools[].active, standby, state and isRetracted,
/// heat.heaters[].active, standby, state and current) change without a sequence number, the others (state.previousTool, state.restorePoints,
/// tools[].retraction) with one. Only the Z hop of a tool (Tool::actualZHop) is kept here, because RRF does not report it.
/// There is no motion: a move takes effect when its code runs and adds its time to the clock, see <see cref="QueueMotion"/>
/// </summary>
internal sealed partial class FakeGCodes
{
    #region Constants
    /// <summary>
    /// Index of the Z axis, see Z_AXIS (RepRapFirmware.h:609). Tool axis mapping is not emulated, so Z is always this axis
    /// </summary>
    private const int ZAxis = 2;

    /// <summary>
    /// Restore points, see PauseRestorePointNumber and ToolChangeRestorePointNumber (RawMove.h:86-87) and NumVisibleRestorePoints (Configuration.h:235)
    /// </summary>
    private const int PauseRestorePointNumber = 1, ToolChangeRestorePointNumber = 2, NumVisibleRestorePoints = 6;

    /// <summary>
    /// Bits of the P parameter of a T-code, see Tool.h:37-40
    /// </summary>
    private const uint TFreeBit = 1, TPreBit = 2, TPostBit = 4, DefaultToolChangeParam = TFreeBit | TPreBit | TPostBit;

    /// <summary>
    /// Feed rate of a move that restores a position, see DefaultFeedRate (Configuration.h:215) in GCodes4.cpp:664, :690
    /// </summary>
    private const double DefaultFeedRate = 3000.0;

    /// <summary>
    /// Lowest retraction speed in mm/min, see MinRetractSpeed (Configuration.h:217)
    /// </summary>
    private const double MinRetractSpeed = 60.0;
    #endregion

    #region State
    /// <summary>
    /// Time of the main task in ms since the start of the firmware, reported as state.upTime and state.msUpTime (RepRap.cpp:362, :382)
    /// </summary>
    private long _clockMs;

    /// <summary>
    /// Time in ms at which the queued motion ends
    /// </summary>
    private long _motionEndMs;

    /// <summary>
    /// Z hop that a firmware retraction has applied, per tool, see Tool::actualZHop. It acts like a tool offset in Z (GCodes.cpp:5226-5229, :5268-5271)
    /// </summary>
    private readonly Dictionary<int, double> _actualZHops = [];

    /// <summary>
    /// Tool that the running T-code selects, see MovementState::newToolNumber (GCodes2.cpp:5051)
    /// </summary>
    private int _newToolNumber = -1;

    /// <summary>
    /// P parameter of the running T-code, see MovementState::toolChangeParam (GCodes.cpp:5606-5610)
    /// </summary>
    private uint _toolChangeParam = DefaultToolChangeParam;

    /// <summary>
    /// Object model that holds the machine state
    /// </summary>
    private FakeObjectModel Model => firmware.ObjectModel;

    /// <summary>
    /// Clock of the main task in ms
    /// </summary>
    public long ClockMilliseconds => _clockMs;

    /// <summary>
    /// Read the machine state from the object model, e.g. after a test has loaded the model of a printer: the homed axes from move.axes[].homed, the
    /// modal state of each channel (feedRate, drivesRelative and axesRelative) from inputs[] at the index of the channel, as RRF reports the latest frame
    /// of each channel there, and the clock from state.upTime and state.msUpTime. No tool has a Z hop applied
    /// </summary>
    public void LoadMachineState()
    {
        AxesHomed.Clear();
        for (int axis = 0; axis < NumAxes; axis++)
        {
            if (Model.GetBool($"move.axes[{axis}].homed") == true && AxisLetter(axis) is char letter and not '\0')
            {
                AxesHomed.Add(letter);
            }
        }

        foreach (FakeGCodeBuffer gb in Buffers)
        {
            string input = $"inputs[{(int)gb.Channel}]";
            if (Model.HasValue(input))
            {
                FakeMachineState ms = gb.MachineState;
                ms.FeedRate = Model.GetNumber($"{input}.feedRate") ?? ms.FeedRate;
                ms.DrivesRelative = Model.GetBool($"{input}.drivesRelative") ?? ms.DrivesRelative;
                ms.AxesRelative = Model.GetBool($"{input}.axesRelative") ?? ms.AxesRelative;
            }
        }

        _clockMs = _motionEndMs = (long)(Model.GetNumber("state.upTime") ?? 0) * 1000 + (long)(Model.GetNumber("state.msUpTime") ?? 0);
        _actualZHops.Clear();
        ResetFollowedMonitors();
        _newToolNumber = CurrentToolNumber;
        _toolChangeParam = DefaultToolChangeParam;
    }
    #endregion

    #region Helpers
    /// <summary>
    /// Number of axes in move.axes
    /// </summary>
    private int NumAxes => Model.GetCount("move.axes");

    /// <summary>
    /// Letter of an axis, or '\0' if it has none
    /// </summary>
    private char AxisLetter(int axis) => (Model.GetString($"move.axes[{axis}].letter") is { Length: > 0 } letter) ? letter[0] : '\0';

    /// <summary>
    /// Whether an axis is visible, see move.axes[].visible (Move.cpp:286)
    /// </summary>
    private bool IsAxisVisible(int axis) => Model.GetBool($"move.axes[{axis}].visible") ?? true;

    /// <summary>
    /// User position of an axis (move.axes[].userPosition, Move.cpp:284). Workplace offsets are not emulated, so it is the currentUserPosition of RRF
    /// </summary>
    private double GetUserPosition(int axis) => Model.GetNumber($"move.axes[{axis}].userPosition") ?? 0.0;

    /// <summary>
    /// Number for the object model. RRF keeps floats; the fake rounds to 6 decimals so that sums of moves do not show binary noise
    /// </summary>
    private static JsonValue ToModelNumber(double value) => JsonValue.Create(Math.Round(value, 6));

    /// <summary>
    /// Z hop of the current tool
    /// </summary>
    private double CurrentZHop => (CurrentToolNumber is int tool and >= 0 && _actualZHops.TryGetValue(tool, out double hop)) ? hop : 0.0;

    /// <summary>
    /// Set the user position of an axis and its machine position, which is the head reference point of RRF: the user position plus the Z hop of the
    /// current tool in Z (ToolOffsetTransform, GCodes.cpp:5203-5236). Tool offsets, axis scale factors and babystepping are not emulated
    /// </summary>
    private void SetUserPosition(int axis, double value)
    {
        Model.SetLive($"move.axes[{axis}].userPosition", ToModelNumber(value));
        Model.SetLive($"move.axes[{axis}].machinePosition", ToModelNumber(value + ((axis == ZAxis) ? CurrentZHop : 0.0)));
    }

    /// <summary>
    /// Set the user positions from the machine positions after the current tool or its Z hop has changed, see GCodes::UpdateCurrentUserPosition
    /// (GCodes.cpp:5154-5159) and ToolOffsetInverseTransform (GCodes.cpp:5249-5271)
    /// </summary>
    private void UpdateUserPositionsFromMachinePositions()
    {
        for (int axis = 0; axis < NumAxes; axis++)
        {
            double machinePosition = Model.GetNumber($"move.axes[{axis}].machinePosition") ?? 0.0;
            Model.SetLive($"move.axes[{axis}].userPosition", ToModelNumber(machinePosition - ((axis == ZAxis) ? CurrentZHop : 0.0)));
        }
    }

    /// <summary>
    /// Set the machine position of Z after the Z hop of the current tool has changed while the user position stays
    /// </summary>
    private void UpdateMachinePositionOfZ() => SetUserPosition(ZAxis, GetUserPosition(ZAxis));

    /// <summary>
    /// Current tool, see state.currentTool (RepRap.cpp:345)
    /// </summary>
    private int CurrentToolNumber => (int)(Model.GetNumber("state.currentTool") ?? -1);

    /// <summary>
    /// Whether a tool exists, see Tool::GetLockedTool: tools[] of the object model is indexed by the tool number and has null for missing tools
    /// </summary>
    private bool ToolExists(int tool) => tool >= 0 && Model.HasValue($"tools[{tool}]");

    /// <summary>
    /// Whether a code has a parameter with the letter of an axis
    /// </summary>
    private bool HasAxisParameter(FakeCode code) => Enumerable.Range(0, NumAxes).Any(axis => AxisLetter(axis) is char letter and not '\0' && code.HasParameter(letter));

    /// <summary>
    /// Integer array of a tool, e.g. its heaters or extruders
    /// </summary>
    private int[] GetToolInts(int tool, string field) =>
        [.. Enumerable.Range(0, Model.GetCount($"tools[{tool}].{field}")).Select(i => (int)(Model.GetNumber($"tools[{tool}].{field}[{i}]") ?? 0))];

    /// <summary>
    /// Axes that a tool maps X (0) or Y (1) to, tools[].axes (Tool.cpp:110) as Tool::GetXAxes and GetYAxes return them (Tool.cpp:345-353). A model
    /// without the mapping gets the default of X and Y (DefaultXAxisMapping, RepRapFirmware.h:621)
    /// </summary>
    private int[] ToolAxes(int tool, int letter, int defaultAxis)
    {
        int count = Model.GetCount($"tools[{tool}].axes[{letter}]");
        return (count == 0) ? [defaultAxis] : [.. Enumerable.Range(0, count).Select(i => (int)(Model.GetNumber($"tools[{tool}].axes[{letter}][{i}]") ?? defaultAxis))];
    }

    /// <summary>
    /// Retraction setting of a tool, see tools[].retraction (Tool.cpp:131-136)
    /// </summary>
    private double GetRetraction(int tool, string field) => Model.GetNumber($"tools[{tool}].retraction.{field}") ?? 0.0;

    /// <summary>
    /// Virtual extruder position, see move.virtualEPos (Move.cpp:201) and MovementState::latestVirtualExtruderPosition
    /// </summary>
    private double VirtualExtruderPosition
    {
        get => Model.GetNumber("move.virtualEPos") ?? 0.0;
        set => Model.SetLive("move.virtualEPos", ToModelNumber(value));
    }

    /// <summary>
    /// Move an extruder, see move.extruders[].position (Move.cpp:305), which RRF reads from the position of the drive. A filament monitor that follows
    /// the feed measures the move (<see cref="FeedFilamentMonitor"/>)
    /// </summary>
    /// <param name="extruder">Extruder</param>
    /// <param name="amount">Extrusion in mm</param>
    /// <param name="printingMove">Whether the move is a printing move, which moves X or Y and extrudes forward (DDA.cpp:491)</param>
    private void MoveExtruder(int extruder, double amount, bool printingMove = false)
    {
        if (Model.HasValue($"move.extruders[{extruder}]"))
        {
            double position = Model.GetNumber($"move.extruders[{extruder}].position") ?? 0.0;
            Model.SetLive($"move.extruders[{extruder}].position", ToModelNumber(position + amount));
            FeedFilamentMonitor(extruder, amount, printingMove);
        }
    }

    /// <summary>
    /// Get a float parameter, evaluating an expression if needed, see BinaryParser::GetFValue
    /// </summary>
    private double GetFloat(FakeGCodeBuffer gb, FakeCode code, char letter)
    {
        CodeParameter parameter = code.GetParameter(letter)!;
        object? value = parameter.IsExpression ? Evaluate(gb, (string)parameter!)
            : (parameter.Type == typeof(float)) ? (float)parameter
            : (parameter.Type == typeof(int)) ? (int)parameter
            : (parameter.Type == typeof(uint)) ? (uint)parameter
            : parameter.Type;
        return value switch
        {
            RrfFloat rrfFloat => ToDouble(rrfFloat.Value),
            float floatValue => ToDouble(floatValue),
            int or uint or long or double => Convert.ToDouble(value, CultureInfo.InvariantCulture),
            // An array or a string: BinaryParser.cpp:285-286 at RRF 723f70684
            _ when !parameter.IsExpression => throw new FakeExpressionException($"expected number after '{letter}'"),
            _ => throw new FakeExpressionException($"{FakeExpressionContext.GapPrefix}parameter '{letter}' of type {value?.GetType().Name ?? "null"} where a number is expected is not emulated")
        };
    }

    /// <summary>
    /// Get a float parameter that must be greater than zero, see GCodeBuffer::GetPositiveFValue (GCodeBuffer.cpp:601-611)
    /// </summary>
    private double GetPositiveFloat(FakeGCodeBuffer gb, FakeCode code, char letter)
    {
        double value = GetFloat(gb, code, letter);
        return (value > 0.0) ? value : throw new FakeExpressionException("value must be greater than zero");
    }

    /// <summary>
    /// Convert a float to the double that prints the same, so that e.g. 0.1f does not become 0.10000000149
    /// </summary>
    private static double ToDouble(float value) => double.Parse(value.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>
    /// Get the values of a parameter that may be an array, see BinaryParser::GetFloatArray. A single value is repeated if <paramref name="pad"/> is set
    /// </summary>
    private double[] GetFloatArray(FakeGCodeBuffer gb, FakeCode code, char letter, int count, bool pad)
    {
        CodeParameter parameter = code.GetParameter(letter)!;
        double[] values = parameter.IsExpression ? [GetFloat(gb, code, letter)]
            : (parameter.Type == typeof(float[])) ? [.. ((float[])parameter!).Select(ToDouble)]
            : (parameter.Type == typeof(int[])) ? [.. ((int[])parameter!).Select(i => (double)i)]
            : (parameter.Type == typeof(uint[])) ? [.. ((uint[])parameter!).Select(u => (double)u)]
            : [GetFloat(gb, code, letter)];
        if (pad && values.Length == 1 && count > 1)
        {
            values = [.. Enumerable.Repeat(values[0], count)];
        }
        return values;
    }

    /// <summary>
    /// Get a signed integer parameter, see BinaryParser::GetIValue
    /// </summary>
    private int GetInt(FakeGCodeBuffer gb, FakeCode code, char letter) => (int)Math.Round(GetFloat(gb, code, letter));
    #endregion

    #region Clock
    /// <summary>
    /// Set the clock and report it as state.upTime and state.msUpTime (RepRap.cpp:362, :382)
    /// </summary>
    private void SetClock(long milliseconds)
    {
        _clockMs = milliseconds;
        Model.SetLive("state.upTime", JsonValue.Create((int)((milliseconds / 1000) & 0x7FFFFFFF)));
        Model.SetLive("state.msUpTime", JsonValue.Create((int)(milliseconds % 1000)));
    }

    /// <summary>
    /// Queue the time of a move: it starts when the motion before it has ended. The time is the length of the move divided by its feed rate.
    /// Accelerations, jerk and the speed limits of M203 are not emulated
    /// </summary>
    /// <param name="seconds">Duration of the move</param>
    private void QueueMotion(double seconds)
    {
        if (seconds > 0.0 && double.IsFinite(seconds))
        {
            _motionEndMs = Math.Max(_motionEndMs, _clockMs) + (long)Math.Round(seconds * 1000.0);
        }
    }

    /// <summary>
    /// Wait for the queued motion to end: the clock moves on to its end. RRF calls this wherever it waits for standstill, e.g. M400 and the steps of the
    /// state machine (LockCurrentMovementSystemAndWaitForStandstill and LockAllMovementSystemsAndWaitForStandstill). Nothing waits for real
    /// </summary>
    private void WaitForStandstill()
    {
        if (firmware.EmulateMachine && _motionEndMs > _clockMs)
        {
            SetClock(_motionEndMs);
        }
    }

    /// <summary>
    /// Whether the clock is paced by daemon.g (<see cref="FakeFirmware.EmulateDaemon"/>): while daemon.g runs, its dwells move the clock on, a new move
    /// waits while the queue holds <see cref="LookAheadMilliseconds"/> of motion (<see cref="IsMotionQueueFull"/>), and G4 waits for standstill only after
    /// motion of its own channel (<see cref="DoDwell"/>). So the job moves on with the time that daemon.g sees, as on the machine
    /// </summary>
    private bool IsClockPaced => firmware.EmulateDaemon && this[CodeChannel.Daemon].IsDoingFile;

    /// <summary>
    /// Motion that the queue takes before a new move waits, see DDARing::CanAddMove (DDARing.cpp:166-184 at RRF 00da63feb): RRF adds a move only while
    /// the moves it has not yet prepared take less than 2 s
    /// </summary>
    private const long LookAheadMilliseconds = 2000;

    /// <summary>
    /// Whether a new move has to wait for the queue, only while the clock is paced (<see cref="IsClockPaced"/>)
    /// </summary>
    private bool IsMotionQueueFull => IsClockPaced && _motionEndMs - _clockMs >= LookAheadMilliseconds;
    #endregion

    #region Codes
    /// <summary>
    /// Run a code of the machine emulation, see the cases of GCodes::HandleGcode, HandleMcode and HandleTcode (GCodes2.cpp)
    /// </summary>
    /// <param name="gb">G-code buffer</param>
    /// <param name="code">Code</param>
    /// <param name="result">Result of the code</param>
    /// <returns>Whether the code has been handled</returns>
    private bool TryHandleMachineCode(FakeGCodeBuffer gb, FakeCode code, out ActResult result)
    {
        result = ActResult.Finished;
        if (!firmware.EmulateMachine)
        {
            return false;
        }

        switch (code.Type)
        {
            case CodeType.GCode:
                switch (code.MajorNumber)
                {
                    case 0:
                    case 1:
                        result = DoStraightMove(gb, code);
                        return true;

                    case 4:
                        result = DoDwell(gb, code);
                        return true;

                    case 10:
                        // GCodes2.cpp:317-384: without L, P, R, S and axis letters G10 retracts, with axis letters it sets tool offsets. The other
                        // forms are not emulated
                        if (!code.HasParameter('L') && !code.HasParameter('R') && !code.HasParameter('S'))
                        {
                            if (HasAxisParameter(code))
                            {
                                result = SetToolOffsets(gb, code);
                                return true;
                            }
                            if (!code.HasParameter('P'))
                            {
                                result = RetractFilament(gb, true);
                                return true;
                            }
                        }
                        firmware.LogUnemulated($"{code} (tool offsets, temperatures and workplaces)");
                        return false;

                    case 11:
                        // GCodes2.cpp:387-389
                        result = RetractFilament(gb, false);
                        return true;

                    case 90:
                    case 91:
                        // GCodes2.cpp:624-632
                        gb.MachineState.AxesRelative = code.MajorNumber == 91;
                        result = HandleResult(gb, CodeResult.Ok, string.Empty);
                        return true;
                }
                return false;

            case CodeType.MCode:
                switch (code.MajorNumber)
                {
                    case 82:
                    case 83:
                        // GCodes2.cpp:1691-1699
                        gb.MachineState.DrivesRelative = code.MajorNumber == 83;
                        result = HandleResult(gb, CodeResult.Ok, string.Empty);
                        return true;

                    case 92:
                        result = SetStepsPerMm(gb, code);
                        return true;

                    case 116:
                        result = WaitForTemperatures(gb, code);
                        return true;

                    case 207:
                        result = SetFirmwareRetraction(gb, code);
                        return true;

                    case 220:
                        result = SetSpeedFactor(gb, code);
                        return true;

                    case 221:
                        result = SetExtrusionFactor(gb, code);
                        return true;

                    case 309:
                        // GCodes2.cpp:3168-3173
                        result = SetFeedForward(gb, code);
                        return true;

                    case 400:
                        // GCodes2.cpp:3299-3308, ExecuteM400 (GCodes5.cpp:63-65)
                        result = LockAllMovementSystemsAndWaitForStandstill(gb) ? HandleResult(gb, CodeResult.Ok, string.Empty) : ActResult.NotFinished;
                        return true;

                    case 568:
                        result = SetToolHeaters(gb, code);
                        return true;

                    case 572:
                        // GCodes2.cpp:4075-4077
                        result = ConfigurePressureAdvance(gb, code);
                        return true;

                    case 591:
                        // GCodes2.cpp:4168-4174
                        result = ConfigureFilamentMonitor(gb, code);
                        return true;

                    case 701:
                        // GCodes2.cpp:4521-4523
                        result = LoadFilament(gb, code);
                        return true;

                    case 702:
                        // GCodes2.cpp:4525-4527
                        result = UnloadFilament(gb, code);
                        return true;

                    case 703:
                        result = ConfigureFilament(gb, code);
                        return true;

                    case 950 when code.HasParameter('H'):
                        // Platform::ConfigurePort (Platform.cpp:4173-4174 at RRF 723f70684)
                        result = ConfigureHeater(gb, code);
                        return true;
                }
                return false;

            case CodeType.TCode:
                result = HandleTcode(gb, code);
                return true;
        }
        return false;
    }

    /// <summary>
    /// G0 and G1 without a special move type, see GCodes::DoStraightMove (GCodes.cpp:2401-2720), LoadFeedrateFromGCode (GCodes.cpp:2161-2200) and
    /// LoadExtrusionFromGCode (GCodes.cpp:2204-2370). An axis takes the R restore point plus the value, else the user position plus the value in
    /// relative mode, else the value (GCodes.cpp:2608-2631): G53 and system macros differ from that only in the tool and workplace offsets, which are
    /// not emulated. Axes that the code does not name keep their position, also with R (GCodes.cpp:2608-2614). A move of an axis that is not homed fails
    /// with "insufficient axes homed" after F has been taken (GCodes.cpp:2634-2684), as with M564 H1, the default; M564 and the kinematics that need
    /// fewer axes homed are not emulated. Not emulated either: the special move types H2 to H4 (H1 is the homing move, see <see cref="HandleCode"/>),
    /// axis limits (M208, M564), volumetric extrusion, cold extrusion and the warning about extruding without a tool. M220 and M221 apply as in RRF, see
    /// <see cref="SetSpeedFactor"/> and <see cref="SetExtrusionFactor"/>
    /// </summary>
    private ActResult DoStraightMove(FakeGCodeBuffer gb, FakeCode code)
    {
        if (code.HasParameter('H') && GetUInt(gb, code, 'H') != 0)
        {
            firmware.LogUnemulated($"{code} (special move type)");
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }

        // GCodes2.cpp:254-279: G0 and G1 lock the movement but do not wait for standstill. While the clock is paced, a move waits for room in the queue
        // without the lock, the movement lock is not held across "not finished" either
        if (IsMotionQueueFull || !LockMovement(gb))
        {
            return ActResult.NotFinished;
        }

        // R parameter (GCodes.cpp:2478-2491)
        int? restorePoint = null;
        if (code.HasParameter('R'))
        {
            uint number = GetUInt(gb, code, 'R');
            if (number >= NumVisibleRestorePoints)
            {
                throw new FakeExpressionException("bad restore point number");
            }
            restorePoint = (int)number;
        }

        FakeMachineState ms = gb.MachineState;
        int numAxes = NumAxes;
        double[] target = new double[numAxes];
        double squaredDistance = 0.0;
        bool axesMentioned = false, allHomed = true;
        for (int axis = 0; axis < numAxes; axis++)
        {
            target[axis] = GetUserPosition(axis);
            char letter = AxisLetter(axis);
            if (letter != '\0' && IsAxisVisible(axis) && code.HasParameter(letter))
            {
                double moveArg = GetFloat(gb, code, letter);
                double position = (restorePoint is int rp) ? moveArg + GetRestorePointCoordinate(rp, axis)
                    : ms.AxesRelative ? target[axis] + moveArg
                    : moveArg;
                squaredDistance += (position - target[axis]) * (position - target[axis]);
                target[axis] = position;
                axesMentioned = true;
                allHomed &= AxesHomed.Contains(letter);
            }
        }

        // GCodes.cpp:2181-2184: F is kept in the frame
        if (code.HasParameter('F'))
        {
            ms.FeedRate = GetFloat(gb, code, 'F');
        }

        // GCodes.cpp:2680-2684, before the extrusion is loaded (GCodes.cpp:2767)
        if (!allHomed)
        {
            throw new FakeExpressionException("insufficient axes homed");
        }

        // M220 and M221 apply to a move that names an axis, unless a system macro runs it (applyM220M221, GCodes.cpp:2166)
        bool applyM220M221 = axesMentioned && !ms.RunningSystemMacro;

        // GCodes.cpp:2204-2303: one E value is shared by the drives of the current tool in the ratio of its mix. Without a tool there is no extrusion
        double extrusion = 0.0;
        if (code.HasParameter('E'))
        {
            int tool = CurrentToolNumber;
            if (!ToolExists(tool))
            {
                firmware.LogUnemulated($"{code} (extrusion without a tool, displayNoToolWarning)");
            }
            else
            {
                if (code.GetParameter('E')!.Type?.IsArray == true)
                {
                    throw new FakeExpressionException($"{FakeExpressionContext.GapPrefix}{code.Command} with several E values is not emulated");
                }
                double moveArg = GetFloat(gb, code, 'E');
                double requested;
                if (ms.DrivesRelative)
                {
                    requested = moveArg;
                    VirtualExtruderPosition += moveArg;
                }
                else
                {
                    requested = moveArg - VirtualExtruderPosition;
                    VirtualExtruderPosition = moveArg;
                }

                // A printing move moves an X or Y axis of the tool and extrudes forward (DDA.cpp:331-337, :491). It matters only to the filament monitors
                int[] xyAxes = [.. ToolAxes(tool, 0, 0), .. ToolAxes(tool, 1, 1)];
                bool xyMoving = xyAxes.Any(axis => axis < numAxes && target[axis] != GetUserPosition(axis));
                int[] drives = GetToolInts(tool, "extruders");
                for (int i = 0; i < drives.Length; i++)
                {
                    double mix = Model.GetNumber($"tools[{tool}].mix[{i}]") ?? 0.0;
                    if (mix != 0.0)
                    {
                        // The cooked amount takes the extrusion factor of M221 (GCodes.cpp:2288-2290)
                        double cooked = requested * mix * (applyM220M221 ? ExtrusionFactor(drives[i]) : 1.0);
                        MoveExtruder(drives[i], cooked, xyMoving && cooked > 0.0);
                    }
                }
                extrusion = Math.Abs(requested);
            }
        }

        for (int axis = 0; axis < numAxes; axis++)
        {
            if (target[axis] != GetUserPosition(axis))
            {
                SetUserPosition(axis, target[axis]);
            }
        }

        // An extruder-only move runs at the feed rate of the filament (GCodes.cpp:2299-2303 with a mix of 1). The speed factor of M220 scales the feed
        // rate (GCodes.cpp:2184-2188)
        double length = axesMentioned ? Math.Sqrt(squaredDistance) : extrusion;
        double feedRate = ms.FeedRate * (applyM220M221 ? Model.GetNumber("move.speedFactor") ?? 1.0 : 1.0);
        if (feedRate > 0.0)
        {
            QueueMotion(length / (feedRate / 60.0));
            gb.MotionCommanded = true;
        }
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// G4, see GCodes::DoDwell (GCodes.cpp:4100-4133): S in seconds or P in ms, after the queued motion. RRF waits for the motion only if this channel
    /// has commanded some since it last waited (GCodeBuffer::WasMotionCommanded); the fake has one timeline for all channels and starts the dwell at the
    /// end of the queued motion, unless the clock is paced (<see cref="IsClockPaced"/>): then it follows RRF, so that the G4 of daemon.g moves the clock
    /// on while the job's motion runs. The dwell itself is not waited for, the clock moves on by it
    /// </summary>
    private ActResult DoDwell(FakeGCodeBuffer gb, FakeCode code)
    {
        double dwell = code.HasParameter('S') ? GetFloat(gb, code, 'S') * 1000.0 : code.HasParameter('P') ? GetInt(gb, code, 'P') : 0.0;
        if (!IsClockPaced || gb.MotionCommanded)
        {
            WaitForStandstill();
            gb.MotionCommanded = false;
        }
        if (dwell > 0.0)
        {
            SetClock(_clockMs + (long)dwell);
        }
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// G10 and G11 without parameters, see GCodes::RetractFilament (GCodes.cpp:4759-4856) and the states doingFirmwareRetraction and
    /// doingFirmwareUnRetraction (GCodes4.cpp:1793-1860). Only a tool whose retracted state changes moves: the retraction moves each drive of the tool
    /// by the length, then Z hops by the configured hop as far as the axis maximum allows, if Z is homed. The unretraction lowers Z by the hop, then
    /// moves the drives by the length plus the extra length. The flag changes only if something moves (GCodes.cpp:4853)
    /// </summary>
    private ActResult RetractFilament(FakeGCodeBuffer gb, bool retract)
    {
        int tool = CurrentToolNumber;
        if (ToolExists(tool) && retract != (Model.GetBool($"tools[{tool}].isRetracted") ?? false))
        {
            int[] drives = GetToolInts(tool, "extruders");
            double length = GetRetraction(tool, "length"), extra = GetRetraction(tool, "extraRestart"), configuredHop = GetRetraction(tool, "zHop");
            double actualHop = _actualZHops.GetValueOrDefault(tool);
            bool needRetraction = drives.Length != 0 && (length != 0.0 || (!retract && extra != 0.0));
            bool needZhop = (retract ? configuredHop > 0.0 : actualHop > 0.0) && AxesHomed.Contains(AxisLetter(ZAxis));
            if (needRetraction || needZhop)
            {
                if (!LockMovement(gb))
                {
                    return ActResult.NotFinished;
                }

                if (retract)
                {
                    if (needRetraction)
                    {
                        foreach (int drive in drives)
                        {
                            MoveExtruder(drive, -length);
                        }
                        QueueMotion(length / GetRetraction(tool, "speed"));
                    }
                    if (needZhop)
                    {
                        // GCodes4.cpp:1808-1824: the hop is limited by the maximum of Z
                        double machineZ = Model.GetNumber($"move.axes[{ZAxis}].machinePosition") ?? 0.0;
                        double hop = Math.Min(configuredHop, (Model.GetNumber($"move.axes[{ZAxis}].max") ?? double.MaxValue) - machineZ);
                        if (hop > 0.0)
                        {
                            _actualZHops[tool] = hop;
                            UpdateMachinePositionOfZ();
                        }
                    }
                }
                else
                {
                    if (needZhop)
                    {
                        _actualZHops[tool] = 0.0;
                        UpdateMachinePositionOfZ();
                    }
                    if (needRetraction)
                    {
                        foreach (int drive in drives)
                        {
                            MoveExtruder(drive, length + extra);
                        }
                        QueueMotion((length + extra) / GetRetraction(tool, "unretractSpeed"));
                    }
                }
                Model.SetLive($"tools[{tool}].isRetracted", JsonValue.Create(retract));
            }
        }
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// M116 with P (tools), H (heaters) or without parameters, see GCodes2.cpp:2082-2223: it waits for standstill and then for the heaters. Without P, H
    /// and C it waits for the heaters of every tool and then for the bed and chamber heaters of every slot (GCodes2.cpp:2186-2220,
    /// Heat::SlowHeatersAtSetTemperatures at Heat.cpp:618-641), which the model reports in heat.bedHeaterMapping and heat.chamberHeaterMapping
    /// (Heat.cpp:108-130). RRF leaves out the tools of another motion system (GCodes2.cpp:2194-2209); the fake has one. Heating is not emulated: a heater
    /// that is active or on standby reaches its set temperature during the wait (Heat::HeaterAtSetTemperature, Heat.cpp:644-670), without time passing
    /// on the clock. C is not emulated
    /// </summary>
    private ActResult WaitForTemperatures(FakeGCodeBuffer gb, FakeCode code)
    {
        if (!LockAllMovementSystemsAndWaitForStandstill(gb))
        {
            return ActResult.NotFinished;
        }
        UnlockAll(gb);

        bool seen = false;
        if (code.HasParameter('P'))
        {
            foreach (double tool in GetFloatArray(gb, code, 'P', 1, false))
            {
                if (ToolExists((int)tool))
                {
                    foreach (int heater in GetToolInts((int)tool, "heaters"))
                    {
                        ReachSetTemperature(heater);
                    }
                }
            }
            seen = true;
        }
        if (code.HasParameter('H'))
        {
            foreach (double heater in GetFloatArray(gb, code, 'H', 1, false))
            {
                ReachSetTemperature((int)heater);
            }
            seen = true;
        }
        if (code.HasParameter('C'))
        {
            firmware.LogUnemulated($"{code} (chamber heaters)");
        }
        else if (!seen)
        {
            for (int tool = 0; tool < Model.GetCount("tools"); tool++)
            {
                if (ToolExists(tool))
                {
                    foreach (int heater in GetToolInts(tool, "heaters"))
                    {
                        ReachSetTemperature(heater);
                    }
                }
            }
            foreach (string mapping in (string[])["heat.bedHeaterMapping", "heat.chamberHeaterMapping"])
            {
                for (int slot = 0; slot < Model.GetCount(mapping); slot++)
                {
                    for (int index = 0; index < Model.GetCount($"{mapping}[{slot}]"); index++)
                    {
                        if (Model.GetNumber($"{mapping}[{slot}][{index}]") is double heater and >= 0)
                        {
                            ReachSetTemperature((int)heater);
                        }
                    }
                }
            }
        }
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// Let a heater reach the target of its state, see Heat::HeaterAtSetTemperature (Heat.cpp:644-670)
    /// </summary>
    private void ReachSetTemperature(int heater)
    {
        string? state = Model.GetString($"heat.heaters[{heater}].state");
        if (state is "active" or "standby" && Model.GetNumber($"heat.heaters[{heater}].{state}") is double target)
        {
            Model.SetLive($"heat.heaters[{heater}].current", ToModelNumber(target));
        }
    }

    /// <summary>
    /// M207, see GCodes2.cpp:2858-2877, Tool::SetAllToolsFirmwareRetraction (Tool.cpp:436-445) and Tool::SetFirmwareRetraction (Tool.cpp:903-944). The
    /// object model reports the speeds in mm/s (Tool.cpp:131-136). The report without parameters is not emulated
    /// </summary>
    private ActResult SetFirmwareRetraction(FakeGCodeBuffer gb, FakeCode code)
    {
        List<int> tools = [];
        if (code.HasParameter('P'))
        {
            uint number = GetUInt(gb, code, 'P');
            if (!ToolExists((int)number))
            {
                return HandleResult(gb, CodeResult.Error, $"Tool {number} does not exist");
            }
            tools.Add((int)number);
        }
        else
        {
            tools.AddRange(Enumerable.Range(0, Model.GetCount("tools")).Where(ToolExists));
        }

        if (!"SRFTZ".Any(code.HasParameter))
        {
            firmware.LogUnemulated($"{code} (report)");
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }

        foreach (int tool in tools)
        {
            JsonObject retraction = (Model.Get($"tools[{tool}].retraction") as JsonObject) ?? [];
            double length = GetRetraction(tool, "length");
            if (code.HasParameter('S'))
            {
                length = Math.Max(GetFloat(gb, code, 'S'), 0.0);
                retraction["length"] = ToModelNumber(length);
            }
            if (code.HasParameter('R'))
            {
                retraction["extraRestart"] = ToModelNumber(Math.Max(GetFloat(gb, code, 'R'), -length));
            }
            if (code.HasParameter('F'))
            {
                double speed = Math.Max(GetFloat(gb, code, 'F'), MinRetractSpeed) / 60.0;
                retraction["speed"] = ToModelNumber(speed);
                retraction["unretractSpeed"] = ToModelNumber(speed);
            }
            if (code.HasParameter('T'))
            {
                retraction["unretractSpeed"] = ToModelNumber(Math.Max(GetFloat(gb, code, 'T'), MinRetractSpeed) / 60.0);
            }
            if (code.HasParameter('Z'))
            {
                double hop = GetFloat(gb, code, 'Z');
                if (hop < 0.0)
                {
                    throw new FakeExpressionException("value must be not less than zero");
                }
                retraction["zHop"] = ToModelNumber(hop);
            }
            // Tool::ToolUpdated (Tool.h:171): retraction is not live
            Model.Set($"tools[{tool}].retraction", retraction);
        }
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// Get the tool of P or the current tool, see GCodes::GetSpecifiedOrCurrentTool (GCodes.cpp:4136-4158)
    /// </summary>
    private int GetSpecifiedOrCurrentTool(FakeGCodeBuffer gb, FakeCode code)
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
        return ToolExists(tool) ? tool : throw new FakeExpressionException("Invalid tool number");
    }

    /// <summary>
    /// G10 with axis letters and without L, R and S, see GCodes::SetOrReportOffsets (GCodes.cpp:4552-4575 at RRF 723f70684): it takes the movement lock
    /// and sets tools[].offsets (Tool.cpp:123). The emulation has no tool offset transform, so an offset other than 0 is not emulated, and neither is the
    /// queue for a G10 behind moves (GCodes2.cpp:361-374)
    /// </summary>
    private ActResult SetToolOffsets(FakeGCodeBuffer gb, FakeCode code)
    {
        int tool = GetSpecifiedOrCurrentTool(gb, code);
        if (!LockMovement(gb))
        {
            return ActResult.NotFinished;
        }
        foreach (int axis in Enumerable.Range(0, NumAxes).Where(axis => AxisLetter(axis) is char letter and not '\0' && code.HasParameter(letter)))
        {
            double offset = GetFloat(gb, code, AxisLetter(axis));
            if (offset != 0.0)
            {
                firmware.LogUnemulated($"{code} (tool offset other than 0)");
            }
            Model.Set($"tools[{tool}].offsets[{axis}]", ToModelNumber(offset));
        }
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// Number of heaters of Duet 3, MaxHeaters (Duet3Common.h:20 of CANlib 13fa1c2)
    /// </summary>
    private const uint MaxHeaters = 32;

    /// <summary>
    /// M950 with H, see Heat::ConfigureHeater (Heat.cpp:542-601 at RRF 723f70684): only its parameters are checked as RRF reads them, so that a line the
    /// firmware refuses, and that leaves the machine without this heater, fails here too. heat.heaters[] keeps the values of the loaded model. Not
    /// emulated: the port, the sensor and the report or change of a heater without C
    /// </summary>
    private ActResult ConfigureHeater(FakeGCodeBuffer gb, FakeCode code)
    {
        if (GetUInt(gb, code, 'H') >= MaxHeaters)
        {
            throw new FakeExpressionException("parameter 'H' too high");
        }
        if (!code.HasParameter('C'))
        {
            firmware.LogUnemulated($"{code} (heater without C)");
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }
        if (!string.Equals(((string)code.GetParameter('C')!).Trim(), "nil", StringComparison.OrdinalIgnoreCase))
        {
            if (!code.HasParameter('T'))
            {
                throw new FakeExpressionException("missing parameter 'T'");
            }
            _ = GetUInt(gb, code, 'T');
            if (code.HasParameter('B'))
            {
                _ = GetInt(gb, code, 'B');
            }
            if (code.HasParameter('Q'))
            {
                _ = GetUInt(gb, code, 'Q');
            }
            if (code.HasParameter('W') && GetFloat(gb, code, 'W') < 0.0)
            {
                throw new FakeExpressionException("value must be not less than zero");
            }
        }
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// M568, see GCodes::SetOrReportOffsets (GCodes.cpp:4161-4290) with GetSpecifiedOrCurrentTool (GCodes.cpp:4136-4158): R and S set the standby and
    /// active temperatures of the tool heaters (Tool::SetToolHeaterActiveOrStandbyTemperature, Tool.cpp:797-831), A0 to A2 switch them off, to standby or
    /// to active (Tool.cpp:645-684). Not emulated: the spindle (F), switching a heater off with a temperature near absolute zero, and the last tool that
    /// put a heater on standby (Heat::lastStandbyTools). The emulation takes this tool as that last tool, so a standby temperature always goes to the
    /// heater, and an active temperature only if no other current tool uses the heater
    /// </summary>
    private ActResult SetToolHeaters(FakeGCodeBuffer gb, FakeCode code)
    {
        int tool = GetSpecifiedOrCurrentTool(gb, code);
        int[] heaters = GetToolInts(tool, "heaters");
        bool settingTemps = false, settingOther = false;
        if (heaters.Length > 0)
        {
            if (code.HasParameter('R'))
            {
                settingTemps = true;
                double[] standby = GetFloatArray(gb, code, 'R', heaters.Length, true);
                for (int i = 0; i < heaters.Length && i < standby.Length; i++)
                {
                    SetToolHeaterTemperature(tool, i, heaters[i], standby[i], false);
                }
            }
            if (code.HasParameter('S'))
            {
                settingTemps = true;
                double[] active = GetFloatArray(gb, code, 'S', heaters.Length, true);
                for (int i = 0; i < heaters.Length && i < active.Length; i++)
                {
                    SetToolHeaterTemperature(tool, i, heaters[i], active[i], true);
                }
            }
        }

        if (code.HasParameter('A'))
        {
            uint state = GetUInt(gb, code, 'A');
            if (state >= 3)
            {
                throw new FakeExpressionException("parameter 'A' too high");
            }
            settingOther = true;
            switch (state)
            {
                case 0:
                    HeatersToOff(tool);
                    break;
                case 1:
                    HeatersToActiveOrStandby(tool, false);
                    break;
                case 2:
                    HeatersToActiveOrStandby(tool, true);
                    break;
            }
        }

        string reply = string.Empty;
        if (!settingTemps && !settingOther)
        {
            // GCodes.cpp:4256-4286
            reply = $"Tool {tool}";
            if (heaters.Length > 0)
            {
                reply += ": active/standby temperature(s)" + string.Concat(Enumerable.Range(0, heaters.Length).Select(i => string.Format(CultureInfo.InvariantCulture, " {0:F1}/{1:F1}",
                    Model.GetNumber($"tools[{tool}].active[{i}]") ?? 0.0, Model.GetNumber($"tools[{tool}].standby[{i}]") ?? 0.0)));
            }
        }
        return HandleResult(gb, CodeResult.Ok, reply);
    }

    /// <summary>
    /// Set the active or standby temperature of a tool heater, see Tool::SetToolHeaterActiveOrStandbyTemperature (Tool.cpp:797-831) and
    /// Heater::SetTemperature (Heater.cpp:625-646)
    /// </summary>
    private void SetToolHeaterTemperature(int tool, int index, int heater, double temperature, bool active)
    {
        string field = active ? "active" : "standby";
        double lowest = Model.GetNumber($"heat.heaters[{heater}].min") ?? double.MinValue, highest = Model.GetNumber($"heat.heaters[{heater}].max") ?? double.MaxValue;
        if (temperature <= lowest || temperature >= highest)
        {
            throw new FakeExpressionException("Requested temperature out of range");
        }
        Model.SetLive($"tools[{tool}].{field}[{index}]", ToModelNumber(temperature));
        if ((!active || !IsHeaterUsedByDifferentCurrentTool(heater, tool)) && Model.HasValue($"heat.heaters[{heater}]"))
        {
            Model.SetLive($"heat.heaters[{heater}].{field}", ToModelNumber(temperature));
        }
    }

    /// <summary>
    /// Whether a heater is used by a current tool other than the given one, see GCodes::IsHeaterUsedByDifferentCurrentTool (GCodes5.cpp:19-29)
    /// </summary>
    private bool IsHeaterUsedByDifferentCurrentTool(int heater, int tool) => CurrentToolNumber is int current and >= 0 && current != tool && GetToolInts(current, "heaters").Contains(heater);

    /// <summary>
    /// Switch the heaters of a tool to its active or standby temperatures, see Tool::HeatersToActiveOrStandby (Tool.cpp:645-671), Heat::SetTemperature
    /// and Heat::SetActiveOrStandby (Heat.cpp:763-770, :813-827)
    /// </summary>
    private void HeatersToActiveOrStandby(int tool, bool active)
    {
        string field = active ? "active" : "standby";
        int[] heaters = GetToolInts(tool, "heaters");
        for (int i = 0; i < heaters.Length; i++)
        {
            int heater = heaters[i];
            if (!IsHeaterUsedByDifferentCurrentTool(heater, tool) && Model.HasValue($"heat.heaters[{heater}]"))
            {
                Model.SetLive($"heat.heaters[{heater}].{field}", ToModelNumber(Model.GetNumber($"tools[{tool}].{field}[{i}]") ?? 0.0));
                Model.SetLive($"heat.heaters[{heater}].state", JsonValue.Create(field));
            }
        }
    }

    /// <summary>
    /// Switch the heaters of a tool off, see Tool::HeatersToOff (Tool.cpp:673-684)
    /// </summary>
    private void HeatersToOff(int tool)
    {
        foreach (int heater in GetToolInts(tool, "heaters"))
        {
            if (!IsHeaterUsedByDifferentCurrentTool(heater, tool) && Model.HasValue($"heat.heaters[{heater}]"))
            {
                Model.SetLive($"heat.heaters[{heater}].state", JsonValue.Create("off"));
            }
        }
    }

    /// <summary>
    /// M703, see GCodes2.cpp:4529-4548: the current tool runs 0:/filaments/name/config.g of its loaded filament (FILAMENTS_DIRECTORY,
    /// Configuration.h:302; CONFIG_FILAMENT_G, GCodes.h:339), a missing file is not reported. The filament of a tool is move.extruders[].filament of
    /// its filament extruder (tools[].filamentExtruder, Tool.cpp:211-213); an empty name means no filament is loaded
    /// </summary>
    private ActResult ConfigureFilament(FakeGCodeBuffer gb, FakeCode code)
    {
        int tool = CurrentToolNumber;
        if (!ToolExists(tool))
        {
            return HandleResult(gb, CodeResult.Error, "No tool selected");
        }

        int extruder = (int)(Model.GetNumber($"tools[{tool}].filamentExtruder") ?? -1);
        string? filament = (extruder >= 0) ? Model.GetString($"move.extruders[{extruder}].filament") : null;
        if (string.IsNullOrEmpty(filament))
        {
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }

        // The code finishes once DoFileMacro has returned, whether the file was found or not
        void finish(bool _) => gb.SetFinished(HandleResult(gb, CodeResult.Ok, string.Empty) == ActResult.Finished);
        bool? started = DoFileMacro(gb, $"0:/filaments/{filament}/config.g", false, SystemHelperMacroCode, [], null, finish);
        return (started is null) ? ActResult.Blocked : HandleResult(gb, CodeResult.Ok, string.Empty);
    }
    #endregion

    #region Tools
    /// <summary>
    /// T-code, see GCodes::HandleTcode (GCodes2.cpp:4978-5085): the tool comes from the code number, the T parameter or the tool of the restore point
    /// R. The same tool only gets its heaters switched on again, another one starts the tool change states with the macros that the P bits allow
    /// (StartToolChange, GCodes.cpp:5606-5610). The T-code then ends in the state machine without a reply of its own
    /// </summary>
    private ActResult HandleTcode(FakeGCodeBuffer gb, FakeCode code)
    {
        int? toolNumber = null;
        if (code.MajorNumber is int number)
        {
            toolNumber = number;
        }
        else if (code.HasParameter('T'))
        {
            toolNumber = GetInt(gb, code, 'T');
        }
        else if (code.HasParameter('R'))
        {
            uint restorePoint = GetUInt(gb, code, 'R');
            if (restorePoint >= NumVisibleRestorePoints)
            {
                throw new FakeExpressionException("parameter 'R' too high");
            }
            toolNumber = (int)(Model.GetNumber($"state.restorePoints[{restorePoint}].toolNumber") ?? -1);
        }

        if (toolNumber is null)
        {
            int current = CurrentToolNumber;
            return HandleResult(gb, CodeResult.Ok, (current < 0) ? "No tool is selected" : $"Tool {current} is selected");
        }

        // LockCurrentMovementSystemAndWaitForStandstill, the fake has one movement lock for all motion systems
        if (!LockAllMovementSystemsAndWaitForStandstill(gb))
        {
            return ActResult.NotFinished;
        }

        _newToolNumber = toolNumber.Value;
        int currentTool = CurrentToolNumber;
        if (currentTool == _newToolNumber)
        {
            SelectTool(_newToolNumber);
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }

        _toolChangeParam = code.HasParameter('P') ? GetUInt(gb, code, 'P') : DefaultToolChangeParam;
        bool newToolExists = ToolExists(_newToolNumber);
        FakeMachineState ms = gb.MachineState;

        // tfree only for a current tool (GCodes4.cpp:427-440), tpre and tpost only for an existing new tool (GCodes4.cpp:459-467, :512-520). The fallbacks
        // to tfree.g, tpre.g and tpost.g are not emulated
        ms.ToolChangeMacros =
        [
            (currentTool >= 0 && (_toolChangeParam & TFreeBit) != 0) ? $"tfree{currentTool}.g" : null,
            (newToolExists && (_toolChangeParam & TPreBit) != 0) ? $"tpre{_newToolNumber}.g" : null,
            (newToolExists && (_toolChangeParam & TPostBit) != 0) ? $"tpost{_newToolNumber}.g" : null
        ];
        ms.State = FakeMachineState.MachineStateKind.ToolChange0;
        ms.StateCode = code;
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// First step of a tool change, see toolChange0 (GCodes4.cpp:415-441): save the position in restore point 2 with the old tool, remember the old tool
    /// as the previous one and take the Z hop of the old tool into the user position
    /// </summary>
    private void BeginToolChange(FakeGCodeBuffer gb)
    {
        int currentTool = CurrentToolNumber;
        SavePosition(ToolChangeRestorePointNumber, gb.MachineState.FeedRate);
        Model.Set("state.previousTool", JsonValue.Create(currentTool));
        if (currentTool >= 0)
        {
            RemoveZHop(currentTool);
        }
    }

    /// <summary>
    /// Take the Z hop of the current tool into the user position of Z, so that the machine position stays (GCodes4.cpp:429-430, GCodes.cpp:5011-5012)
    /// </summary>
    private void RemoveZHop(int tool)
    {
        if (_actualZHops.TryGetValue(tool, out double hop) && hop != 0.0)
        {
            double userZ = GetUserPosition(ZAxis) + hop;
            _actualZHops[tool] = 0.0;
            SetUserPosition(ZAxis, userZ);
        }
    }

    /// <summary>
    /// End of a print: the current tool loses its Z hop and its retracted state, see GCodes::StopPrint (GCodes.cpp:5008-5014). A tool that is not
    /// current keeps both
    /// </summary>
    private void ResetRetractionOfCurrentTool()
    {
        int tool = CurrentToolNumber;
        if (ToolExists(tool))
        {
            RemoveZHop(tool);
            Model.SetLive($"tools[{tool}].isRetracted", JsonValue.Create(false));
        }
    }

    /// <summary>
    /// Forget the machine state that the object model does not hold, after a firmware reset
    /// </summary>
    private void ResetMachine()
    {
        _actualZHops.Clear();
        _newToolNumber = -1;
        _toolChangeParam = DefaultToolChangeParam;
        _motionEndMs = _clockMs;
        ResetFollowedMonitors();
    }

    /// <summary>
    /// Second step of a tool change, see toolChange1 (GCodes4.cpp:443-469): put the old tool on standby and deselect it
    /// </summary>
    private void ReleaseOldTool()
    {
        int currentTool = CurrentToolNumber;
        if (currentTool >= 0)
        {
            StandbyTool(currentTool);
            SetCurrentTool(-1);
            UpdateUserPositionsFromMachinePositions();
        }
    }

    /// <summary>
    /// Third step of a tool change, see toolChange2 (GCodes4.cpp:471-522): select the new tool
    /// </summary>
    private void SelectNewTool()
    {
        SelectTool(_newToolNumber);
        UpdateUserPositionsFromMachinePositions();
    }

    /// <summary>
    /// Last step of a tool change, see toolChangeComplete (GCodes4.cpp:524-542): the T-code frame gets the feed rate of restore point 2 back
    /// </summary>
    private void CompleteToolChange(FakeGCodeBuffer gb)
    {
        gb.MachineState.FeedRate = Model.GetNumber($"state.restorePoints[{ToolChangeRestorePointNumber}].feedRate") ?? gb.MachineState.FeedRate;
    }

    /// <summary>
    /// Select a tool and put the old one on standby, see MovementState::SelectTool (RawMove.cpp:346-358). A tool that does not exist deselects the tool
    /// </summary>
    private void SelectTool(int toolNumber)
    {
        int newTool = ToolExists(toolNumber) ? toolNumber : -1;
        int currentTool = CurrentToolNumber;
        if (currentTool >= 0 && currentTool != newTool)
        {
            StandbyTool(currentTool);
        }
        SetCurrentTool(newTool);
        if (newTool >= 0)
        {
            // Tool::Activate (Tool.cpp:612-627)
            HeatersToActiveOrStandby(newTool, true);
            Model.SetLive($"tools[{newTool}].state", JsonValue.Create("active"));
        }
    }

    /// <summary>
    /// Put a tool on standby, see Tool::Standby (Tool.cpp:629-643)
    /// </summary>
    private void StandbyTool(int tool)
    {
        HeatersToActiveOrStandby(tool, false);
        Model.SetLive($"tools[{tool}].state", JsonValue.Create("standby"));
    }

    /// <summary>
    /// Set the current tool (state.currentTool, RepRap.cpp:345)
    /// </summary>
    private void SetCurrentTool(int tool) => Model.SetLive("state.currentTool", JsonValue.Create(tool));
    #endregion

    #region Restore points and printing
    /// <summary>
    /// Coordinate of a restore point, see state.restorePoints[].coords (RepRap.cpp:368, RestorePoint.cpp:38)
    /// </summary>
    private double GetRestorePointCoordinate(int restorePoint, int axis) => Model.GetNumber($"state.restorePoints[{restorePoint}].coords[{axis}]") ?? 0.0;

    /// <summary>
    /// Save the position in a restore point, see MovementState::SavePosition (RawMove.cpp:305-331): the user positions, the feed rate, the virtual
    /// extruder position and the current tool. RRF tells DSF with StateUpdated, so the "state" key gets a new sequence number. The file position,
    /// the fan speed and the laser and IO bits are not emulated
    /// </summary>
    /// <param name="restorePoint">Number of the restore point</param>
    /// <param name="feedRate">Feed rate in mm/min</param>
    private void SavePosition(int restorePoint, double feedRate)
    {
        if (Model.GetCount("state.restorePoints") <= restorePoint)
        {
            JsonArray restorePoints = [];
            for (int i = 0; i < NumVisibleRestorePoints; i++)
            {
                restorePoints.Add(Model.Get($"state.restorePoints[{i}]") ?? new JsonObject
                {
                    ["coords"] = new JsonArray([.. Enumerable.Range(0, NumAxes).Select(_ => (JsonNode)JsonValue.Create(0))]),
                    ["extruderPos"] = 0,
                    ["feedRate"] = DefaultFeedRate,
                    ["toolNumber"] = -1
                });
            }
            Model.Set("state.restorePoints", restorePoints);
        }

        JsonObject point = (Model.Get($"state.restorePoints[{restorePoint}]") as JsonObject) ?? [];
        point["coords"] = new JsonArray([.. Enumerable.Range(0, NumAxes).Select(axis => (JsonNode)ToModelNumber(GetUserPosition(axis)))]);
        point["extruderPos"] = ToModelNumber(VirtualExtruderPosition);
        point["feedRate"] = ToModelNumber(feedRate);
        point["toolNumber"] = CurrentToolNumber;
        Model.Set($"state.restorePoints[{restorePoint}]", point);
    }

    /// <summary>
    /// Save the pause restore point, see GCodes::DoSynchronousPause (GCodes.cpp:1196-1206) and DoAsynchronousPause (GCodes.cpp:1295-1331, :1372)
    /// </summary>
    /// <param name="feedRate">Feed rate of the print file channel in mm/min</param>
    private void SavePauseRestorePoint(double feedRate) => SavePosition(PauseRestorePointNumber, feedRate);

    /// <summary>
    /// Restore the position of the pause restore point after resume.g, see resuming1 and resuming2 (GCodes4.cpp:613-695 with SUPPORT_ASYNC_MOVES):
    /// first all axes but Z, then Z
    /// </summary>
    /// <param name="firstStep">Whether this is resuming1</param>
    /// <returns>Whether Z is restored in the next step</returns>
    private bool RestorePausePosition(bool firstStep)
    {
        bool zPendingRestore = false;
        double squaredDistance = 0.0;
        for (int axis = 0; axis < NumAxes; axis++)
        {
            double position = GetUserPosition(axis), restored = GetRestorePointCoordinate(PauseRestorePointNumber, axis);
            if (IsAxisVisible(axis) && position != restored)
            {
                if (axis == ZAxis && firstStep)
                {
                    zPendingRestore = true;
                    continue;
                }
                SetUserPosition(axis, restored);
                squaredDistance += (restored - position) * (restored - position);
            }
        }
        QueueMotion(Math.Sqrt(squaredDistance) / (DefaultFeedRate / 60.0));
        return zPendingRestore;
    }

    /// <summary>
    /// End of the resume, see resuming3 (GCodes4.cpp:697-753) and MovementState::ResumeAfterPause (RawMove.cpp:334-343): the virtual extruder position
    /// comes back from the pause restore point. The feed rate of the print file comes back only if File is executing a code (GCodes4.cpp:711-723,
    /// SUPPORT_ASYNC_MOVES is set for the MB6HC, Pins_Duet3_MB6HC.h:88); in SBC mode File is usually idle then, because DSF resumes the job only after
    /// RRF has executed the M24 (MCodeHandler.cs:1530-1554). Not emulated: firstCommandAfterRestart for a pause in a macro and the restart of File from
    /// the earliest file offset
    /// </summary>
    private void ResumeAfterPause()
    {
        VirtualExtruderPosition = Model.GetNumber($"state.restorePoints[{PauseRestorePointNumber}].extruderPos") ?? VirtualExtruderPosition;
        FakeGCodeBuffer fileGb = this[CodeChannel.File];
        if (fileGb.IsExecuting)
        {
            fileGb.MachineState.FeedRate = Model.GetNumber($"state.restorePoints[{PauseRestorePointNumber}].feedRate") ?? fileGb.MachineState.FeedRate;
        }
    }

    /// <summary>
    /// Start of a print, see GCodes::StartPrinting (GCodes.cpp:4017-4068): from the start the virtual extruder position is 0, and the positions of all
    /// extruders are always reset (Move::ResetExtruderPositions, Move.cpp:3844-3850)
    /// </summary>
    /// <param name="fromStart">Whether the print starts from the beginning</param>
    private void StartPrintingMachine(bool fromStart)
    {
        if (fromStart)
        {
            VirtualExtruderPosition = 0.0;
        }
        for (int extruder = 0; extruder < Model.GetCount("move.extruders"); extruder++)
        {
            Model.SetLive($"move.extruders[{extruder}].position", ToModelNumber(0.0));
        }
    }

    /// <summary>
    /// Report the file of the print as job.file.fileName, which RRF reports only while it prints (PrintMonitor.cpp:89) and announces with
    /// reprap.JobUpdated (PrintMonitor.cpp:341). Called with every status update while <see cref="FakeFirmware.EmulatePrinting"/> is set
    /// </summary>
    public void UpdateJobFileName()
    {
        string? fileName = PrintingFileName;
        if (Model.GetString("job.file.fileName") != fileName || (fileName is null && Model.HasValue("job.file.fileName")))
        {
            Model.Set("job.file.fileName", (fileName is null) ? null : JsonValue.Create(fileName));
        }
    }
    #endregion
}
