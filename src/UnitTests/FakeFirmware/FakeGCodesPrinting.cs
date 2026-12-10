using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using DuetAPI;
using DuetAPI.Commands;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using DuetControlServer.Link.Protocol.Shared;
using FirmwareRequest = DuetControlServer.Link.Protocol.FirmwareRequests.Request;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Printing, pausing and events of the emulated main task. Ground truth is RRF 00da63feb (Meltingplot fork): src/GCodes/GCodes.cpp, GCodes2.cpp,
/// GCodes3.cpp, GCodes4.cpp, src/Platform/Event.cpp and src/PrintMonitor/PrintMonitor.cpp. The print codes M0, M1, M2, M23, M24, M25, M26, M32, M37 P,
/// M226 and M601 are only emulated with <see cref="FakeFirmware.EmulatePrinting"/>, events (M957, <see cref="FakeFirmware.RaiseEvent"/>) always
/// </summary>
internal sealed partial class FakeGCodes
{
    /// <summary>
    /// System directory, see DEFAULT_SYS_DIR (Configuration.h:300) and Platform::MakeSysFileName (Platform.cpp:3957-3960). M505 is not emulated
    /// </summary>
    private const string SysDir = "0:/sys/";

    /// <summary>
    /// G-code directory that PrintMonitor::StartingPrint combines the file name with (PrintMonitor.cpp:319-323, Platform::GetGCodeDir, GCODE_DIR in Configuration.h:299)
    /// </summary>
    private const string GCodeDir = "0:/gcodes/";

    #region Print state
    /// <summary>
    /// Pause state of the print, see GCodes::pauseState (GCodes.h:70-78)
    /// </summary>
    public FakePauseState Pause { get; private set; }

    /// <summary>
    /// Whether a print is being processed, see PrintMonitor::isPrinting (set by StartedPrint, cleared by StoppedPrint, PrintMonitor.cpp:346-359)
    /// </summary>
    public bool IsPrinting { get; private set; }

    /// <summary>
    /// File name of the print, see PrintMonitor::filenameBeingPrinted (PrintMonitor::StartingPrint and SetPrintingFileInfo, PrintMonitor.cpp:179-185,
    /// :319-323). PrintMonitor::GetPrintingFilename returns it only while printing (PrintMonitor.h:61)
    /// </summary>
    public string? PrintingFileName => IsPrinting ? _fileNameBeingPrinted : null;

    /// <summary>
    /// See <see cref="PrintingFileName"/>
    /// </summary>
    private string? _fileNameBeingPrinted;

    /// <summary>
    /// <see cref="Stopwatch"/> timestamp of the start of the print (PrintMonitor::printStartTime)
    /// </summary>
    private long _printStartTimestamp;

    /// <summary>
    /// Time of the last successful print or simulation in seconds, see GCodes::lastDuration (GCodes.h:754), set by StopPrint (GCodes.cpp:5059, :5065, :5108)
    /// </summary>
    public uint LastDuration { get; private set; }

    /// <summary>
    /// Report job.lastDuration, which RRF reports only while no print is processed (PrintMonitor.cpp:75). Called with every status update while
    /// <see cref="FakeFirmware.EmulatePrinting"/> is set
    /// </summary>
    public void UpdateLastDuration()
    {
        uint? lastDuration = IsPrinting ? null : LastDuration;
        if (Model.GetNumber("job.lastDuration") != lastDuration || (lastDuration is null && Model.HasValue("job.lastDuration")))
        {
            Model.Set("job.lastDuration", (lastDuration is null) ? null : JsonValue.Create(lastDuration.Value));
        }
    }

    /// <summary>
    /// Report job.duration, which RRF reports as a live field only while a print is processed (PrintMonitor.cpp:72), from StartedPrint (GCodes.cpp:4120)
    /// to StoppedPrint. DSF starts a file that M24 has started only once it is reported (MCodeHandler.CodeExecutedAsync). The fake does not leave out pauses
    /// like PrintMonitor::GetPrintDuration (PrintMonitor.cpp:484-495). Called with every status update while <see cref="FakeFirmware.EmulatePrinting"/> is set
    /// </summary>
    public void UpdateDuration()
    {
        double? duration = IsPrinting ? Math.Floor(Stopwatch.GetElapsedTime(_printStartTimestamp).TotalSeconds) : null;
        if (Model.GetNumber("job.duration") != duration || (duration is null && Model.HasValue("job.duration")))
        {
            // RRF always reports the job key, the fake creates it on first use
            JsonNode? value = (duration is null) ? null : JsonValue.Create((int)duration.Value);
            if (Model.HasValue("job"))
            {
                Model.SetLive("job.duration", value);
            }
            else
            {
                Model.Set("job.duration", value);
            }
        }
    }

    /// <summary>
    /// Whether a file is simulated, see GCodes::IsSimulating (simulationMode != off). Only M37 P sets it, see <see cref="SimulateFile"/>
    /// </summary>
    public bool IsSimulating { get; private set; }

    /// <summary>
    /// Whether the simulation ends with the print file, see GCodes::exitSimulationWhenFileComplete
    /// </summary>
    private bool _exitSimulationWhenFileComplete;

    /// <summary>
    /// Whether a feed hold is active, see Move::IsFeedHoldActive. Set by M25.1 (GCodes3.cpp:1536-1540), released by M24 (GCodes2.cpp:1228-1241)
    /// </summary>
    public bool FeedHoldActive { get; private set; }

    /// <summary>
    /// File offset that M26 sets and M24 starts the print from, see MovementState::fileOffsetToPrint (GCodes2.cpp:1410-1418). The fake keeps one value
    /// for both motion systems
    /// </summary>
    public uint FileOffsetToPrint { get; private set; }

    /// <summary>
    /// Pause command that the print file runs once its macro has ended, see GCodes::deferredPauseCommandPending (GCodes2.cpp:1341-1349, :1390-1397)
    /// </summary>
    private string? _deferredPauseCommandPending;

    /// <summary>
    /// Whether a pause command waits for the print file to end its macro (GCodes::deferredPauseCommandPending is not null)
    /// </summary>
    public bool IsDeferredPausePending => _deferredPauseCommandPending is not null;

    /// <summary>
    /// User positions of the visible axes when the print was paused, see the moveCoords of the pause restore point (GCodes.cpp:1196, :1326-1330)
    /// </summary>
    private readonly List<(char Letter, double Position)> _pauseCoordinates = [];

    /// <summary>
    /// Whether the print is being processed and is not paused, see GCodes::IsReallyPrinting (GCodes.cpp:1425-1435)
    /// </summary>
    private bool IsReallyPrinting => IsPrinting && Pause == FakePauseState.NotPaused;

    /// <summary>
    /// Whether the print is being cancelled, see GCodes::IsCancellingPrint (GCodes.cpp:1445-1457). The second case, a print file channel that still
    /// executes a code after the print has stopped, needs <see cref="FakeFirmware.EmulatePrinting"/>, because without it the fake runs file channel codes
    /// without a print
    /// </summary>
    public bool IsCancellingPrint => Pause == FakePauseState.Cancelling ||
        (firmware.EmulatePrinting && !IsPrinting && Pause == FakePauseState.NotPaused && (this[CodeChannel.File].IsExecuting || this[CodeChannel.File2].IsExecuting));

    /// <summary>
    /// Reset the print, pause and event state after a firmware reset
    /// </summary>
    private void ResetPrinting()
    {
        Pause = FakePauseState.NotPaused;
        IsPrinting = FeedHoldActive = IsSimulating = _exitSimulationWhenFileComplete = false;
        _fileNameBeingPrinted = null;
        FileOffsetToPrint = 0;
        _deferredPauseCommandPending = null;
        _pauseCoordinates.Clear();
        _events.Clear();
        _fileOperationOwner = null;
        _fileOperationContinuation = null;
    }

    /// <summary>
    /// Set the file name of the print from the file info DSF sends, see PrintMonitor::SetPrintingFileInfo (PrintMonitor.cpp:179-185)
    /// </summary>
    /// <param name="fileName">File name</param>
    public void SetPrintingFileInfo(string fileName) => _fileNameBeingPrinted = fileName;
    #endregion

    #region Helpers
    /// <summary>
    /// Combine a directory and a file name, see MassStorage::CombineName (MassStorage.cpp:205-237): a name that starts with '/' or a drive is kept
    /// </summary>
    private static string CombineName(string directory, string fileName) =>
        (fileName.StartsWith('/') || (fileName.Length >= 2 && char.IsAsciiDigit(fileName[0]) && fileName[1] == ':'))
            ? fileName
            : (directory.EndsWith('/') ? directory : directory + "/") + fileName;

    /// <summary>
    /// Get the letters and user positions of the visible axes from the object model (move.axes[].letter and userPosition)
    /// </summary>
    private List<(char Letter, double Position)> GetVisibleAxes()
    {
        List<(char, double)> result = [];
        if (firmware.ObjectModel.Get("move.axes") is JsonArray axes)
        {
            foreach (JsonNode? axis in axes)
            {
                if (axis?["letter"]?.GetValue<string>() is { Length: > 0 } letter)
                {
                    double position = (axis["userPosition"] is JsonValue value && value.TryGetValue(out double number)) ? number : 0.0;
                    result.Add((letter[0], position));
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Whether all visible axes are homed, see GCodes::AllAxesAreHomed (GCodes.cpp:5317-5321). The visible axes are those of the object model
    /// </summary>
    public bool AllAxesAreHomed => GetVisibleAxes().All(axis => AxesHomed.Contains(axis.Letter));

    /// <summary>
    /// Wait for the other print file channel or for all motion systems, see GCodes::DoSync (GCodes.cpp:6109-6115). A print file channel syncs with the
    /// other one through SyncWith, which locks all motion systems and waits for standstill while the channel executes the commands of all motion systems
    /// (GCodes.cpp:6017-6021). The fake does not fork the print file (M606 is not emulated), so that is always the case: the print file starts so
    /// (GCodes.cpp:4043), a macro inherits it from its caller (GCodeMachineState.cpp:67), and only the fork clears it (GCodeMachineState.cpp:125, :141).
    /// Every channel therefore locks all motion systems and waits for standstill
    /// </summary>
    private bool DoSync(FakeGCodeBuffer gb) => LockAllMovementSystemsAndWaitForStandstill(gb);

    /// <summary>
    /// Whether no frame of a buffer runs a macro, see GCodeMachineState::CanRestartMacro (GCodeMachineState.cpp:178-190). Restartable macros (M98 R1) are
    /// not emulated, so every macro frame counts as not restartable
    /// </summary>
    private static bool CanRestartMacro(FakeMachineState ms)
    {
        for (FakeMachineState? frame = ms; frame is not null; frame = frame.Previous)
        {
            if (frame.DoingFileMacro)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Output a formatted message, see Platform::MessageF: only a GenericMessage or a code reply goes to the SBC (Platform.cpp:3270-3282), unlike
    /// Platform::Message, which also passes on messages that are logged (Platform.cpp:3319-3330, <see cref="FakeFirmware.PlatformMessage"/>)
    /// </summary>
    private void MessageF(MessageTypeFlags type, string text)
    {
        if ((type & MessageTypeFlags.GenericMessage) == MessageTypeFlags.GenericMessage || type.HasFlag(MessageTypeFlags.BinaryCodeReplyFlag))
        {
            firmware.PlatformMessage(type, text, null);
        }
    }

    /// <summary>
    /// Get an unsigned parameter, see BinaryParser::GetUIValue (BinaryParser.cpp:328-360)
    /// </summary>
    private uint GetUInt(FakeGCodeBuffer gb, FakeCode code, char letter)
    {
        CodeParameter parameter = code.GetParameter(letter)!;
        double value = parameter.IsExpression ? Evaluate(gb, (string)parameter!) switch
            {
                RrfFloat rrfFloat => rrfFloat.Value,
                var other => Convert.ToDouble(other, CultureInfo.InvariantCulture)
            }
            : (parameter.Type == typeof(float)) ? (float)parameter
            : (parameter.Type == typeof(uint)) ? (uint)parameter
            : (int)parameter;
        if (value < 0)
        {
            throw new FakeExpressionException($"expected non-negative integer after '{letter}'");
        }
        return (uint)value;
    }

    /// <summary>
    /// Whether a parameter is present and 0, as RRF checks P0 with gb.Seen('P') && gb.GetUIValue() == 0
    /// </summary>
    private bool IsZero(FakeGCodeBuffer gb, FakeCode code, char letter) => code.HasParameter(letter) && GetUInt(gb, code, letter) == 0;

    /// <summary>
    /// Build a text code that RRF puts into a buffer itself, e.g. a deferred pause command (GCodes.cpp:1412-1419)
    /// </summary>
    private FakeCode MakeTextCode(CodeChannel channel, string text) => new(new DuetAPI.Commands.Code(text) { Channel = channel }, firmware.MaxCodeLength);
    #endregion

    #region Print codes
    /// <summary>
    /// Run a print or event code if it is emulated, see the cases in GCodes::HandleMcode (GCodes2.cpp)
    /// </summary>
    /// <param name="gb">G-code buffer</param>
    /// <param name="code">M-code</param>
    /// <param name="result">Result of the code</param>
    /// <returns>Whether the code has been handled</returns>
    private bool TryHandlePrintCode(FakeGCodeBuffer gb, FakeCode code, out ActResult result)
    {
        result = ActResult.Finished;
        if (code.MajorNumber == 957)
        {
            result = RaiseEvent(gb, code);
            return true;
        }
        if (!firmware.EmulatePrinting)
        {
            return false;
        }

        switch (code.MajorNumber)
        {
            case 23:
            case 32:
                result = SelectFileToPrint(gb, code);
                return true;

            case 24:
                result = ResumePrint(gb, code);
                return true;

            case 37:
                if (!code.HasParameter('P'))
                {
                    // Changing the simulation mode with S and the report without parameters are not emulated, the code succeeds without a reply as before
                    firmware.LogUnemulated($"{code} with EmulatePrinting");
                    return false;
                }
                result = SimulateFile(gb, code);
                return true;

            case 25:
                result = PausePrint(gb, code);
                return true;

            case 26:
                // GCodes2.cpp:1410-1424. The restart parameters (P, X/Y/Z, C) are not emulated
                if (!code.HasParameter('S'))
                {
                    throw new FakeExpressionException("missing parameter 'S'");
                }
                FileOffsetToPrint = GetUInt(gb, code, 'S');
                result = HandleResult(gb, CodeResult.Ok, string.Empty);
                return true;

            case 226:
            case 601:
                result = SynchronousPause(gb, code);
                return true;

            case 0:
            case 1:
            case 2:
                result = StopOrCancelPrint(gb, code);
                return true;

            case 600:
                // The filament change pause is not emulated, the code succeeds without a reply as before
                firmware.LogUnemulated($"{code} with EmulatePrinting");
                return false;
        }
        return false;
    }

    /// <summary>
    /// M23/M32: select a file to print and with M32 start it, see GCodes2.cpp:1159-1224. In SBC mode RRF does not open the file, DSF has done that
    /// </summary>
    private ActResult SelectFileToPrint(FakeGCodeBuffer gb, FakeCode code)
    {
        if (this[CodeChannel.File].IsDoingFile && !gb.IsFileChannel)
        {
            return HandleResult(gb, CodeResult.Error, "Cannot set file to print, because a file is already being printed");
        }
        if (!DoSync(gb))
        {
            return ActResult.NotFinished;
        }
        FileOffsetToPrint = 0;

        // GetUnprecedentedString (BinaryParser.cpp:561-571)
        string fileName = code.HasParameter('@') ? GetString(gb, code, '@') : string.Empty;
        if (fileName.Length == 0)
        {
            throw new FakeExpressionException("expected a non-empty string");
        }

        // PrintMonitor::StartingPrint (PrintMonitor.cpp:319-323). The Marlin reply is not emulated
        _fileNameBeingPrinted = CombineName(GCodeDir, fileName);
        string reply = $"File {fileName} selected for printing";
        return (code.MajorNumber == 32) ? StartPrinting(gb, true, reply) : HandleResult(gb, CodeResult.Ok, reply);
    }

    /// <summary>
    /// Start the print on the File channel, see GCodes::StartPrinting (GCodes.cpp:4017-4093). From the start it runs start.g on File, which waits for DSF
    /// while the calling code keeps the mutex of its own buffer
    /// </summary>
    /// <param name="gb">G-code buffer of the code that starts the print</param>
    /// <param name="fromStart">Whether the print starts from the beginning (no M26 offset)</param>
    /// <param name="reply">Reply of the code once StartPrinting has returned</param>
    private ActResult StartPrinting(FakeGCodeBuffer gb, bool fromStart, string reply)
    {
        if (fromStart)
        {
            FileOffsetToPrint = 0;
        }

        // A pause before DSF sends the first code of this print reports the position it starts from, not that of the last code of the previous print
        // (GCodes.cpp:4083-4085 at RRF 2943dcaab, from upstream 98f07e791, FZ10 in design/open-findings.md)
        FakeGCodeBuffer fileGb = this[CodeChannel.File];
        fileGb.SetSbcJobFilePosition(FileOffsetToPrint);

        // PrintMonitor::StartedPrint (PrintMonitor.cpp:346-351) and FileGCode()->StartNewFile (GCodes.cpp:4080-4082). "Started printing file" is a
        // MessageF(LogWarn), which does not go to the SBC (GCodes.cpp:4083, Platform.cpp:3270-3282)
        IsPrinting = true;
        _currentLayer = 0;
        _printStartTimestamp = Stopwatch.GetTimestamp();
        if (firmware.EmulateMachine)
        {
            StartPrintingMachine(fromStart);
        }
        fileGb.StartNewFile(_fileNameBeingPrinted ?? string.Empty);
        if (!fromStart)
        {
            // firstCommandAfterRestart and the modal G-code are not emulated (GCodes.cpp:4090-4096)
            return HandleResult(gb, CodeResult.Ok, reply);
        }

        // GCodes.cpp:4084-4088: the code finishes once DoFileMacro has returned. An M32 of the job file is a binary code and executing from the start
        // (BinaryParser.cpp:184), so start.g of the next print runs as its macro; an M32 from another channel finds File without a code
        void finish(bool started) => gb.SetFinished(HandleResult(gb, CodeResult.Ok, reply) == ActResult.Finished);
        int codeRunning = fileGb.IsExecuting ? SystemHelperMacroCode : AsyncSystemMacroCode;
        bool? started = DoFileMacro(fileGb, "start.g", false, codeRunning, [], null, finish, (gb == fileGb) ? null : gb);
        return (started is null) ? ActResult.Blocked : HandleResult(gb, CodeResult.Ok, reply);
    }

    /// <summary>
    /// M37 P: simulate a whole file, see GCodes2.cpp:1542-1557 and GCodes::SimulateFile (GCodes3.cpp:286-334). In SBC mode RRF does not open the file and
    /// does not update it with the simulated time (GCodes3.cpp:322-326). The simulation starts the print like M32 and ends with it (GCodes.cpp:5039-5069).
    /// Saving the positions before the simulation and the virtually homed axes are not emulated, there is no motion
    /// </summary>
    private ActResult SimulateFile(FakeGCodeBuffer gb, FakeCode code)
    {
        if (!DoSync(gb))
        {
            return ActResult.NotFinished;
        }
        if (IsPrinting)
        {
            // GCodes3.cpp:288-292
            return HandleResult(gb, CodeResult.Error, "cannot simulate while a file is being printed");
        }

        // GCodes3.cpp:320-331: PrintMonitor::StartingPrint, StartPrinting(true) and the reply
        string fileName = GetString(gb, code, 'P');
        IsSimulating = _exitSimulationWhenFileComplete = true;
        _fileNameBeingPrinted = CombineName(GCodeDir, fileName);
        return StartPrinting(gb, true, $"Simulating print of file {fileName}");
    }

    /// <summary>
    /// Whether an M-code is skipped while a file is simulated, see GCodes2.cpp:688-701: it succeeds without being executed
    /// </summary>
    /// <param name="code">M-code</param>
    /// <returns>Whether the code is skipped</returns>
    public bool IsSkippedWhileSimulating(FakeCode code) =>
        IsSimulating && code.MajorNumber is int number &&
        number is not (105 or 109 or 114 or 115 or 122 or 409) &&
        (number < 20 || number > 37) &&
        number is not (0 or 1 or 82 or 83 or 98 or 99 or 111 or 112 or 120 or 121 or 200 or 204 or 205 or 207 or 572 or 593 or 997 or 999);

    /// <summary>
    /// M0, M1 and M2: stop the print from within the print file, or cancel a print that is paused or that a feed hold has brought to a stop, see
    /// GCodes2.cpp:816-870. A code of the print file, also in a macro of it, stops the print as completed, and File runs stop.g in its state machine
    /// (GCodes.cpp:5113-5121). A cancelled print runs cancel.g, or stop.g if there is no cancel.g, then ends in the cancelling state
    /// (GCodes4.cpp:755-760), unless the print was simulated (GCodes2.cpp:848-850). Heaters are not emulated, so a cancel that finds neither cancel.g
    /// nor stop.g does nothing more (:859-862)
    /// </summary>
    private ActResult StopOrCancelPrint(FakeGCodeBuffer gb, FakeCode code)
    {
        void finishCode() => gb.SetFinished(HandleResult(gb, CodeResult.Ok, string.Empty) == ActResult.Finished);

        if (gb.IsFileChannel)
        {
            // :819-834: StopPrint with normalCompletion, also from a macro of the print file. It waits for DSF to delete resurrect.g, then the print file
            // channel runs stop.g in its state machine and the code ends without a reply, which the state machine sends once stop.g has ended
            // (GCodes.cpp:5113-5121, GCodes4.cpp:836-857, the end of HandleResult in GCodes2.cpp:5218-5223)
            if (!DoSync(gb))
            {
                return ActResult.NotFinished;
            }
            if (StopPrint(gb, PrintStoppedReason.NormalCompletion, () =>
            {
                SetStopCode(code);
                finishCode();
            }))
            {
                return ActResult.Blocked;
            }
            SetStopCode(code);
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }

        if (Pause == FakePauseState.Paused || (FeedHoldActive && IsPrinting))
        {
            if (FeedHoldActive)
            {
                // :838-843: DiscardQueuedMotion ends the hold (GCodes3.cpp:1393-1407), DiscardJobReadAhead drops what the job channels have read
                FeedHoldActive = false;
                DiscardJobReadAhead();
                Pause = FakePauseState.Paused;
            }
            if (!LockAllMovementSystemsAndWaitForStandstill(gb))
            {
                return ActResult.NotFinished;
            }

            bool wasSimulating = IsSimulating;
            StopPrint(null, PrintStoppedReason.UserCancelled);
            if (wasSimulating)
            {
                // :848-850: no macros after a simulation
                return HandleResult(gb, CodeResult.Ok, string.Empty);
            }

            // :853-862: cancel.g if it exists, else stop.g. The code ends without a reply, the cancelling state sends it once the macro has ended
            gb.MachineState.State = FakeMachineState.MachineStateKind.Cancelling;
            gb.MachineState.StateCode = code;
            bool? cancelFound = DoFileMacro(gb, "cancel.g", false, SystemHelperMacroCode, [], null, found =>
            {
                if (CancelMacroDone(gb, found, finishCode))
                {
                    finishCode();
                }
            });
            if (cancelFound is null)
            {
                return ActResult.Blocked;
            }
            return CancelMacroDone(gb, cancelFound.Value, finishCode) ? HandleResult(gb, CodeResult.Ok, string.Empty) : ActResult.Blocked;
        }

        // :865-869
        return HandleResult(gb, CodeResult.Error, "Pause the print before attempting to cancel it");
    }

    /// <summary>
    /// Rest of the cancel of a print once DSF has answered the request of cancel.g, see GCodes2.cpp:854-862: the print is cancelling while cancel.g runs,
    /// without cancel.g stop.g runs instead
    /// </summary>
    /// <param name="gb">G-code buffer of the code that cancels the print</param>
    /// <param name="found">Whether cancel.g has been found</param>
    /// <param name="finishCode">Rest of the code once DSF has answered the request of stop.g</param>
    /// <returns>Whether the cancel is done, false if it waits for DSF to answer the request of stop.g</returns>
    private bool CancelMacroDone(FakeGCodeBuffer gb, bool found, Action finishCode)
    {
        if (found)
        {
            Pause = FakePauseState.Cancelling;
            return true;
        }
        return DoFileMacro(gb, "stop.g", false, SystemHelperMacroCode, [], null, _ => finishCode()) is not null;
    }

    /// <summary>
    /// Make the stop code of the print file the code whose reply the stopping state sends, see the end of GCodes::RunStateMachine (GCodes4.cpp:2018-2030)
    /// </summary>
    private void SetStopCode(FakeCode code)
    {
        FakeMachineState ms = this[CodeChannel.File].MachineState;
        if (ms.State is FakeMachineState.MachineStateKind.Stopping or FakeMachineState.MachineStateKind.StoppingFromCode)
        {
            ms.StateCode = code;
        }
    }

    /// <summary>
    /// Drop what the print file channels have read beyond the moves that a feed hold held, see GCodes::DiscardJobReadAhead (GCodes3.cpp:1409-1431): the
    /// macros they run, their current code and, in SBC mode, the codes that DSF has sent for them
    /// </summary>
    private void DiscardJobReadAhead()
    {
        foreach (FakeGCodeBuffer fgb in new[] { this[CodeChannel.File], this[CodeChannel.File2] })
        {
            while (fgb.MachineState.DoingFileMacro && fgb.MachineState.Previous is not null)
            {
                fgb.PopState(false);
            }
            fgb.IsInvalidated = true;
            fgb.Init();
            UnlockAll(fgb);
        }
    }

    /// <summary>
    /// M24: release a feed hold, resume a paused print or start the selected one, see GCodes2.cpp:1227-1325. The voltage monitor is not emulated
    /// </summary>
    private ActResult ResumePrint(FakeGCodeBuffer gb, FakeCode code)
    {
        if (FeedHoldActive)
        {
            // GCodes2.cpp:1228-1241: only the hold is released, a paused print stays paused. A feed hold trigger is not emulated
            FeedHoldActive = false;
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }
        if (Pause is FakePauseState.Pausing or FakePauseState.Resuming)
        {
            // GCodes2.cpp:1243-1246: the resume request is ignored
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }
        if (!DoSync(gb))
        {
            return ActResult.NotFinished;
        }

        if (Pause == FakePauseState.Paused)
        {
            // GCodes2.cpp:1271-1277: resume.g only if all axes are homed and P0 is not given
            Pause = FakePauseState.Resuming;
            gb.MachineState.State = FakeMachineState.MachineStateKind.Resuming1;
            gb.MachineState.StateCode = code;
            if (AllAxesAreHomed && !IsZero(gb, code, 'P'))
            {
                bool? started = DoFileMacro(gb, "resume.g", true, SystemHelperMacroCode, [], code);
                if (started is null)
                {
                    return ActResult.Blocked;
                }
            }
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }

        // GCodes2.cpp:1305-1319: in SBC mode the print starts, from the start unless M26 has set an offset
        return StartPrinting(gb, FileOffsetToPrint == 0, string.Empty);
    }

    /// <summary>
    /// M25 and M25.1: pause the print or hold the feed, see GCodes2.cpp:1363-1405
    /// </summary>
    private ActResult PausePrint(FakeGCodeBuffer gb, FakeCode code)
    {
        if (code.MinorNumber == 1)
        {
            return DoFeedHold(gb, code);
        }
        if (FeedHoldActive)
        {
            return HandleResult(gb, CodeResult.Error, "Cannot pause while a feed hold is active");
        }
        if (Pause != FakePauseState.NotPaused)
        {
            return HandleResult(gb, CodeResult.Error, "Printing is already paused!");
        }
        if (!IsPrinting)
        {
            return HandleResult(gb, CodeResult.Error, "Cannot pause print, because no file is being printed!");
        }
        if (gb.IsFileChannel)
        {
            // Reported like M226, else DSF goes back to the position of this code and sends it again (GCodes2.cpp:1383-1390 at RRF 2943dcaab, from
            // upstream 98f07e791; before, M25 in the job file paused the print again after every resume)
            return DoSynchronousPause(gb, code, PrintPausedReason.GCode, FakeMachineState.MachineStateKind.Pausing1)
                ? HandleResult(gb, CodeResult.Ok, string.Empty) : ActResult.NotFinished;
        }

        FakeGCodeBuffer fileGb = this[CodeChannel.File];
        if (fileGb.IsDoingFileMacro() && !CanRestartMacro(fileGb.MachineState))
        {
            // GCodes2.cpp:1390-1402: the job file takes the pause once its macro has ended. P0 only matters here
            if (_deferredPauseCommandPending is null)
            {
                _deferredPauseCommandPending = IsZero(gb, code, 'P') ? "M226 P0" : "M226";
                gb.MachineState.State = FakeMachineState.MachineStateKind.DoingDeferredPause;
                gb.MachineState.StateCode = code;
                return HandleResult(gb, CodeResult.Ok, string.Empty);
            }
            return HandleResult(gb, CodeResult.Ok, "Pausing is already pending");
        }

        return DoAsynchronousPause(gb, code, PrintPausedReason.User, FakeMachineState.MachineStateKind.Pausing1)
            ? HandleResult(gb, CodeResult.Ok, string.Empty) : ActResult.NotFinished;
    }

    /// <summary>
    /// M25.1: feed hold, see GCodes::DoFeedHold (GCodes3.cpp:1523-1544). Simulation and the stop-and-abort of S1 are not emulated
    /// </summary>
    private ActResult DoFeedHold(FakeGCodeBuffer gb, FakeCode code)
    {
        if (gb.IsFileChannel)
        {
            return HandleResult(gb, CodeResult.Error, "M25.1 is not allowed in the file being printed, use M226 or M0 instead");
        }
        if (!code.HasParameter('S') || GetUInt(gb, code, 'S') != 1)
        {
            FeedHoldActive = true;
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }
        firmware.LogUnemulated($"{code} (StopAndAbortMotion)");
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// M226 and M601: pause from within the print file, see GCodes2.cpp:1331-1361. M600 is not emulated
    /// </summary>
    private ActResult SynchronousPause(FakeGCodeBuffer gb, FakeCode code)
    {
        if (!gb.IsFileChannel)
        {
            return HandleResult(gb, CodeResult.Error, "use M226/600/601 only within a file being printed");
        }
        if (Pause == FakePauseState.NotPaused)
        {
            bool p0 = code.MajorNumber == 226 && IsZero(gb, code, 'P');
            if (gb.IsDoingFileMacro() && !CanRestartMacro(gb.MachineState))
            {
                _deferredPauseCommandPending ??= (code.MajorNumber == 601) ? "M601" : p0 ? "M226 P0" : "M226";
            }
            else if (!DoSynchronousPause(gb, code, PrintPausedReason.GCode,
                p0 ? FakeMachineState.MachineStateKind.Pausing2 : FakeMachineState.MachineStateKind.Pausing1))
            {
                return ActResult.NotFinished;
            }
        }
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }
    #endregion

    #region Pausing, resuming and stopping
    /// <summary>
    /// Whether a print file channel does not take codes because the print is paused, pausing or held, see GCodes.cpp:681-693
    /// </summary>
    private bool IsFileChannelHeld(FakeGCodeBuffer gb) =>
        gb.IsFileChannel &&
        (Pause > FakePauseState.Pausing || (!gb.IsDoingFileMacro() && (_deferredPauseCommandPending is not null || Pause == FakePauseState.Pausing)) || FeedHoldActive);

    /// <summary>
    /// Remember the user positions of the visible axes for the "Printing paused at" reply and the restore of Z
    /// </summary>
    private void SavePauseCoordinates()
    {
        _pauseCoordinates.Clear();
        _pauseCoordinates.AddRange(GetVisibleAxes());
    }

    /// <summary>
    /// Pause because of a code in the print file, see GCodes::DoSynchronousPause (GCodes.cpp:1179-1238). The position is that of the code itself
    /// (GetJobFilePosition), the second one is always noFilePosition (FIXME at :1211). The resume file (SaveResumeInfo) is not emulated
    /// </summary>
    /// <returns>Whether the pause has started, false if the movement lock is taken</returns>
    private bool DoSynchronousPause(FakeGCodeBuffer gb, FakeCode code, PrintPausedReason reason, FakeMachineState.MachineStateKind newState)
    {
        // LockCurrentMovementSystemAndWaitForStandstill, the fake has one movement lock for all motion systems
        if (!LockAllMovementSystemsAndWaitForStandstill(gb))
        {
            return false;
        }
        SavePauseCoordinates();
        if (firmware.EmulateMachine)
        {
            // GCodes.cpp:1196, :1205
            SavePauseRestorePoint(gb.MachineState.FeedRate);
        }
        firmware.SetPauseReason(gb.GetJobFilePosition(), null, reason);
        gb.MachineState.State = newState;
        gb.MachineState.StateCode = code;
        Pause = FakePauseState.Pausing;
        return true;
    }

    /// <summary>
    /// Pause because of a code from another channel or an event, see GCodes::DoAsynchronousPause (GCodes.cpp:1243-1410). There is no motion, so no move
    /// is skipped: the position of each print file channel is its printing file position, the one before its macro while one runs. Its macros are popped
    /// without telling DSF, and in SBC mode its code is dropped and that position becomes its job file position (RestartFrom, GCodes.cpp:1343-1348 at RRF
    /// 2943dcaab, from upstream 98f07e791), so a second pause before DSF sends the next code reports it again. The resume file (SaveResumeInfo) and the
    /// wait for temperatures are not emulated
    /// </summary>
    /// <returns>Whether the pause has started, false if the movement lock is taken</returns>
    private bool DoAsynchronousPause(FakeGCodeBuffer gb, FakeCode? code, PrintPausedReason reason, FakeMachineState.MachineStateKind newState)
    {
        // LockAllMovement (GCodes.cpp:5669-5680) does not wait for standstill
        if (!LockMovement(gb))
        {
            return false;
        }

        // Without skipped moves the pause restore point gets the feed rate of the latest frame of File before its macros are popped (GCodes.cpp:1297-1299)
        double fileFeedRate = this[CodeChannel.File].MachineState.FeedRate;
        long?[] positions = new long?[2];
        FakeGCodeBuffer[] fileBuffers = [this[CodeChannel.File], this[CodeChannel.File2]];
        for (int i = 0; i < fileBuffers.Length; i++)
        {
            FakeGCodeBuffer fgb = fileBuffers[i];
            positions[i] = fgb.GetPrintingFilePosition();
            while (fgb.MachineState.DoingFileMacro && fgb.MachineState.Previous is not null)
            {
                fgb.PopState(false);
            }
            fgb.RestartFrom(positions[i]);
            UnlockAll(fgb);
        }
        SavePauseCoordinates();
        if (firmware.EmulateMachine)
        {
            SavePauseRestorePoint(fileFeedRate);
        }
        firmware.SetPauseReason(positions[0], positions[1], reason);
        gb.MachineState.State = newState;
        gb.MachineState.StateCode = code;
        Pause = FakePauseState.Pausing;
        return true;
    }

    /// <summary>
    /// Settle a pause sequence that an abort tears down, see GCodes::PauseSequenceAborted (GCodes.cpp:3741-3770 of the RRF fork branch
    /// fix/pause-sequence-aborted-report, 77160749c, the fix of PA1 in design/open-findings.md). The pause is reported to the SBC if the abort discards
    /// the frame of the pause sequence on a channel other than File and File2. A frame at the base level survives the abort (AbortFile(true)) and
    /// reports the pause itself, and the abort of a file channel ends the print
    /// </summary>
    private void PauseSequenceAborted(FakeGCodeBuffer gb)
    {
        if (Pause != FakePauseState.Pausing)
        {
            return;
        }
        for (FakeMachineState? ms = gb.MachineState; ms is not null; ms = ms.Previous)
        {
            if (ms.State is FakeMachineState.MachineStateKind.Pausing2 or FakeMachineState.MachineStateKind.EventPausing2)
            {
                Pause = FakePauseState.Paused;
                if (ms.Previous is not null && !gb.IsFileChannel)
                {
                    ReportPause();
                }
                return;
            }
        }
    }

    /// <summary>
    /// Put a deferred pause command into the print file channel once its macro has ended, see GCodes::CheckForDeferredPause (GCodes.cpp:1412-1419)
    /// </summary>
    private void CheckForDeferredPause(FakeGCodeBuffer gb)
    {
        if (gb.IsFileChannel && !gb.IsDoingFileMacro(true) && _deferredPauseCommandPending is not null && !DoingToolChange)
        {
            gb.PutText(MakeTextCode(gb.Channel, _deferredPauseCommandPending));
            _deferredPauseCommandPending = null;
        }
    }

    /// <summary>
    /// Stop the print of a file channel that RRF aborts itself, see the file channel part of GCodes::AbortPrint (GCodes.cpp:3713-3724)
    /// </summary>
    private void AbortPrintOfFileChannel(FakeGCodeBuffer gb)
    {
        FakeGCodeBuffer other = (gb.Channel == CodeChannel.File) ? this[CodeChannel.File2] : this[CodeChannel.File];
        if (other.IsDoingFile && (!other.IsDoingFileMacro() || CanRestartMacro(other.MachineState)))
        {
            other.AbortFile(true, AbortFileClearsJustStartedMacro);
        }
        StopPrint(null, PrintStoppedReason.Abort);
        gb.Init();
    }

    /// <summary>
    /// Stop the print, see GCodes::StopPrint (GCodes.cpp:4966-5125). On a normal completion RRF deletes resurrect.g through the SBC and waits for the
    /// result, then File runs stop.g in its state machine. Heaters, spindles and the Marlin messages are not emulated, a simulation takes 0 s, and the
    /// print time includes the pauses
    /// </summary>
    /// <param name="gbp">Print file channel whose file has finished or that runs the code which stops the print, or null to stop both</param>
    /// <param name="reason">Reason</param>
    /// <param name="then">Rest of the caller once DSF has answered the deletion of resurrect.g, if StopPrint waits for it</param>
    /// <returns>Whether StopPrint waits for DSF to delete resurrect.g, <paramref name="then"/> follows the answer</returns>
    private bool StopPrint(FakeGCodeBuffer? gbp, PrintStoppedReason reason, Action? then = null)
    {
        _deferredPauseCommandPending = null;
        Pause = FakePauseState.NotPaused;
        if (gbp is not null)
        {
            gbp.ClosePrintFile();
            UnlockAll(gbp);
            if (gbp.Channel != CodeChannel.File)
            {
                return false;   // a forked input stream just exits (GCodes.cpp:4977-4984)
            }
        }
        else
        {
            foreach (FakeGCodeBuffer fgb in new[] { this[CodeChannel.File], this[CodeChannel.File2] })
            {
                fgb.ClosePrintFile();
                UnlockAll(fgb);
            }
        }

        if (firmware.EmulateMachine)
        {
            // GCodes.cpp:5008-5014
            ResetRetractionOfCurrentTool();
        }

        if (_exitSimulationWhenFileComplete)
        {
            // GCodes.cpp:5039-5069. The simulated time is always 0, there is no motion
            _exitSimulationWhenFileComplete = IsSimulating = false;
            LastDuration = 0;
            StoppedPrint();
            MessageF(MessageTypeFlags.LoggedGenericMessage, (reason == PrintStoppedReason.NormalCompletion)
                ? $"File {_fileNameBeingPrinted ?? "(unknown)"} will print in 0h 0m plus heating time\n"
                : $"Cancelled simulating file {_fileNameBeingPrinted ?? "(unknown)"} after 0h 0m simulated time\n");
            return false;
        }

        if (!IsPrinting)
        {
            return false;
        }

        uint printSeconds = (uint)Math.Round(Stopwatch.GetElapsedTime(_printStartTimestamp).TotalSeconds);
        uint printMinutes = printSeconds / 60;
        LastDuration = (reason == PrintStoppedReason.NormalCompletion) ? printSeconds : 0;
        MessageF(MessageTypeFlags.LoggedGenericMessage, string.Format(CultureInfo.InvariantCulture, "{0} printing file {1}, print time was {2}h {3}m\n",
            (reason == PrintStoppedReason.NormalCompletion) ? "Finished" : "Cancelled", _fileNameBeingPrinted ?? "(unknown)", printMinutes / 60, printMinutes % 60));
        if (reason == PrintStoppedReason.NormalCompletion)
        {
            // RRF reads the state of File after the deletion (GCodes.cpp:5115-5120), but its main task waits in between without touching the buffer, so
            // the state is read here. A stop code of File is a binary code from DSF, which is executing from the start (BinaryParser.cpp:184,
            // SbcInterface.cpp:2386-2389), so it leads to stoppingFromCode also when it stops the print in its first call, e.g. M0 at standstill. Only a
            // print that ends without a code in the buffer leads to stopping (GCodes.cpp:783-804)
            FakeGCodeBuffer fileGb = this[CodeChannel.File];
            bool executing = fileGb.IsExecuting, waiting = false;
            DeleteSysFile(gbp ?? fileGb, "resurrect.g", () =>
            {
                if (fileGb.MachineState.State == FakeMachineState.MachineStateKind.Normal)
                {
                    fileGb.MachineState.State = executing ? FakeMachineState.MachineStateKind.StoppingFromCode : FakeMachineState.MachineStateKind.Stopping;
                }
                if (waiting)
                {
                    then?.Invoke();
                }
            });
            waiting = IsWaitingForFileOperation;
            return waiting;
        }

        StoppedPrint();
        return false;
    }

    /// <summary>
    /// The print has been processed, see PrintMonitor::StoppedPrint (PrintMonitor.cpp:353-359)
    /// </summary>
    private void StoppedPrint() => IsPrinting = false;

    /// <summary>
    /// Run the print, pause and event states of the state machine, see GCodes::RunStateMachine (GCodes4.cpp)
    /// </summary>
    /// <param name="gb">G-code buffer</param>
    /// <param name="ms">Latest frame</param>
    /// <returns>Whether the state of the channel has changed</returns>
    private bool RunPrintStateMachine(FakeGCodeBuffer gb, FakeMachineState ms)
    {
        switch (ms.State)
        {
            case FakeMachineState.MachineStateKind.DoingDeferredPause:
                // GCodes4.cpp:551-556: the M25 ends once the job file has taken its pause command
                if (_deferredPauseCommandPending is not null)
                {
                    return false;
                }
                ms.State = FakeMachineState.MachineStateKind.Normal;
                EndStateMachineStep(gb, ms, CodeResult.Ok, string.Empty);
                return true;

            case FakeMachineState.MachineStateKind.Pausing1:
            case FakeMachineState.MachineStateKind.EventPausing1:
                // GCodes4.cpp:558-567: pause.g only if all axes are homed, a missing one is reported
                if (!LockAllMovementSystemsAndWaitForStandstill(gb))
                {
                    return false;
                }
                ms.State = (ms.State == FakeMachineState.MachineStateKind.Pausing1) ? FakeMachineState.MachineStateKind.Pausing2 : FakeMachineState.MachineStateKind.EventPausing2;
                RunStateMacro(gb, ms, AllAxesAreHomed ? "pause.g" : null, SystemHelperMacroCode, _ => (CodeResult.Ok, string.Empty), true);
                return true;

            case FakeMachineState.MachineStateKind.Pausing2:
                {
                    // GCodes4.cpp:584-600. The MessageF(LogWarn) of the reply does not go to the SBC (Platform.cpp:3270-3282). The pause is reported after the
                    // reply (GCodes4.cpp:2018-2044)
                    if (!LockAllMovementSystemsAndWaitForStandstill(gb))
                    {
                        return false;
                    }
                    string reply = "Printing paused at" + string.Concat(_pauseCoordinates.Select(axis => string.Format(CultureInfo.InvariantCulture, " {0}{1:F1}", axis.Letter, axis.Position)));
                    Pause = FakePauseState.Paused;
                    ms.State = FakeMachineState.MachineStateKind.Normal;
                    EndStateMachineStep(gb, ms, CodeResult.Ok, reply);
                    ReportPause();
                    return true;
                }

            case FakeMachineState.MachineStateKind.EventPausing2:
                // GCodes4.cpp:602-611
                if (!LockAllMovementSystemsAndWaitForStandstill(gb))
                {
                    return false;
                }
                Pause = FakePauseState.Paused;
                ms.State = FakeMachineState.MachineStateKind.FinishedProcessingEvent;
                ReportPause();
                return true;

            case FakeMachineState.MachineStateKind.Resuming1:
            case FakeMachineState.MachineStateKind.Resuming2:
                {
                    // GCodes4.cpp:613-695 (SUPPORT_ASYNC_MOVES, Pins_Duet3_MB6HC.h:88): Z is restored in a second step if it has to move. There is no motion
                    if (!LockAllMovementSystemsAndWaitForStandstill(gb))
                    {
                        return false;
                    }
                    bool zPendingRestore = false;
                    if (firmware.EmulateMachine)
                    {
                        zPendingRestore = RestorePausePosition(ms.State == FakeMachineState.MachineStateKind.Resuming1);
                    }
                    else if (ms.State == FakeMachineState.MachineStateKind.Resuming1)
                    {
                        foreach ((char letter, double position) in GetVisibleAxes())
                        {
                            if (letter == 'Z' && _pauseCoordinates.Any(axis => axis.Letter == 'Z' && axis.Position != position))
                            {
                                zPendingRestore = true;
                            }
                        }
                    }
                    ms.State = zPendingRestore ? FakeMachineState.MachineStateKind.Resuming2 : FakeMachineState.MachineStateKind.Resuming3;
                    return true;
                }

            case FakeMachineState.MachineStateKind.Resuming3:
                // GCodes4.cpp:697-753: Platform::Message passes the logged message on to the SBC (Platform.cpp:3319-3330), before the reply of the code
                if (!LockAllMovementSystemsAndWaitForStandstill(gb))
                {
                    return false;
                }
                if (firmware.EmulateMachine)
                {
                    ResumeAfterPause();
                }
                firmware.PlatformMessage(MessageTypeFlags.LogWarn, "Printing resumed\n", null);
                Pause = FakePauseState.NotPaused;
                ms.State = FakeMachineState.MachineStateKind.Normal;
                EndStateMachineStep(gb, ms, CodeResult.Ok, "Printing resumed");
                return true;

            case FakeMachineState.MachineStateKind.Stopping:
            case FakeMachineState.MachineStateKind.StoppingFromCode:
                {
                    // GCodes4.cpp:836-849. Without stop.g RRF switches off the heaters, which are not emulated
                    if (!LockAllMovementSystemsAndWaitForStandstill(gb))
                    {
                        return false;
                    }
                    int codeRunning = (ms.State == FakeMachineState.MachineStateKind.StoppingFromCode) ? SystemHelperMacroCode : AsyncSystemMacroCode;
                    ms.State = FakeMachineState.MachineStateKind.Stopped;
                    RunStateMacro(gb, ms, "stop.g", codeRunning, _ => (CodeResult.Ok, string.Empty));
                    return true;
                }

            case FakeMachineState.MachineStateKind.Stopped:
                // GCodes4.cpp:851-857: the final reply of File confirms the end of the print to DSF
                if (!LockAllMovementSystemsAndWaitForStandstill(gb))
                {
                    return false;
                }
                StoppedPrint();
                ms.State = FakeMachineState.MachineStateKind.Normal;
                EndStateMachineStep(gb, ms, CodeResult.Ok, string.Empty);
                return true;

            case FakeMachineState.MachineStateKind.Cancelling:
                // GCodes4.cpp:755-760: cancel.g or stop.g has ended
                if (!LockAllMovementSystemsAndWaitForStandstill(gb))
                {
                    return false;
                }
                Pause = FakePauseState.NotPaused;
                ms.State = FakeMachineState.MachineStateKind.Normal;
                EndStateMachineStep(gb, ms, CodeResult.Ok, string.Empty);
                return true;

            case FakeMachineState.MachineStateKind.ProcessingEvent:
                // GCodes4.cpp:1990-2003: wait for a resume to complete, then pause unless the print is paused or pausing already
                if (Pause == FakePauseState.Resuming)
                {
                    return false;
                }
                if (Pause != FakePauseState.NotPaused)
                {
                    ms.State = FakeMachineState.MachineStateKind.FinishedProcessingEvent;
                    return true;
                }
                {
                    PrintPausedReason reason = GetDefaultPauseReason() ?? PrintPausedReason.User;
                    return DoAsynchronousPause(gb, null, reason,
                        (reason is PrintPausedReason.DriverError or PrintPausedReason.BoardOverTemperature) ? FakeMachineState.MachineStateKind.EventPausing2 : FakeMachineState.MachineStateKind.EventPausing1);
                }

            case FakeMachineState.MachineStateKind.FinishedProcessingEvent:
                // GCodes4.cpp:2006-2010
                FinishedProcessingEvent();
                ms.State = FakeMachineState.MachineStateKind.Normal;
                EndStateMachineStep(gb, ms, CodeResult.Ok, string.Empty);
                return true;
        }
        return false;
    }

    /// <summary>
    /// Report the pause to the SBC at the end of the state machine step, see GCodes4.cpp:2032-2044: both print file channels stay invalidated until the SBC
    /// task has written PrintPaused (SbcInterface.cpp:1661-1670, :1813-1819)
    /// </summary>
    private void ReportPause()
    {
        this[CodeChannel.File].IsInvalidated = true;
        this[CodeChannel.File2].IsInvalidated = true;
        firmware.ReportPause();
    }
    #endregion

    #region Events
    /// <summary>
    /// Event in the queue of RRF, see class Event (Event.h)
    /// </summary>
    private sealed class FakeEvent(FakeEventType type, ushort param, uint boardAddress, byte deviceNumber, string text)
    {
        public FakeEventType Type { get; } = type;
        public ushort Param { get; } = param;
        public uint BoardAddress { get; } = boardAddress;
        public byte DeviceNumber { get; } = deviceNumber;
        public string Text { get; } = text;
        public bool IsBeingProcessed { get; set; }
    }

    /// <summary>
    /// Names of the event types in the order of their priority, see EventType in CANlib RRF3Common.h:326-332 (c9120ff14, the firmware/CANlib pin of this tree). They are the names of the
    /// macros with '-' for '_' (Event.cpp:108-117)
    /// </summary>
    internal static readonly string[] EventTypeNames =
    [
        "main_board_power_fail", "expansion_reconnect", "expansion_timeout", "heater_fault", "driver_error", "filament_error", "driver_stall", "driver_warning",
        "mcu_temperature_warning", "overvoltage", "undervoltage", "board_temperature_warning", "board_over_temperature"
    ];

    /// <summary>
    /// Names of FilamentSensorStatus (CANlib RRF3Common.h:139-147 at c9120ff14). NamedEnum::ToString gives "invalid" for an out-of-range value
    /// (RRFLibraries NamedEnum.h:133 at 869f6bd; the pinned 8bfd1fe6 is not available locally)
    /// </summary>
    private static readonly string[] FilamentSensorStatusNames = ["noMonitor", "ok", "noDataReceived", "noFilament", "tooLittleMovement", "tooMuchMovement", "sensorError"];

    /// <summary>
    /// Texts of the heater fault types, the last one for an out-of-range parameter (CANlib RRF3Common.h:342-351 at c9120ff14)
    /// </summary>
    private static readonly string[] HeaterFaultTexts =
    [
        "failed to read sensor: ", "temperature rising too slowly (heater may need to be tuned): ", "exceeded allowed temperature excursion: ", "", "high PWM: ",
        "inductive heater load error: ", "unknown error: "
    ];

    /// <summary>
    /// Queued events in priority order, see Event::eventsPending
    /// </summary>
    private readonly List<FakeEvent> _events = [];

    /// <summary>
    /// Number of queued events including the one being processed
    /// </summary>
    public int QueuedEventCount => _events.Count;

    /// <summary>
    /// Queue an event unless a similar one (same type, device, parameter and board) is queued or being processed, see Event::AddEventV
    /// (Event.cpp:37-78). The text is cut to the 50 characters of Event::text (Event.h:83)
    /// </summary>
    /// <returns>Whether the event has been queued</returns>
    public bool AddEvent(FakeEventType type, uint param, uint boardAddress, uint deviceNumber, string text)
    {
        int index = 0;
        while (index < _events.Count && (type >= _events[index].Type || _events[index].IsBeingProcessed))
        {
            FakeEvent other = _events[index];
            if (other.Type == type && other.DeviceNumber == (byte)deviceNumber && other.Param == (ushort)param && other.BoardAddress == boardAddress)
            {
                return false;
            }
            index++;
        }
        _events.Insert(index, new FakeEvent(type, (ushort)param, boardAddress, (byte)deviceNumber, (text.Length > 50) ? text[..50] : text));
        return true;
    }

    /// <summary>
    /// Mark the first event as being processed, see Event::StartProcessing (Event.cpp:94-105)
    /// </summary>
    private bool StartProcessingEvent()
    {
        if (_events.Count == 0)
        {
            return false;
        }
        _events[0].IsBeingProcessed = true;
        return true;
    }

    /// <summary>
    /// Event being processed, if any
    /// </summary>
    private FakeEvent? CurrentEvent => (_events.Count > 0 && _events[0].IsBeingProcessed) ? _events[0] : null;

    /// <summary>
    /// Remove the event being processed, see Event::FinishedProcessing (Event.cpp:159-170)
    /// </summary>
    private void FinishedProcessingEvent()
    {
        if (CurrentEvent is not null)
        {
            _events.RemoveAt(0);
        }
    }

    /// <summary>
    /// Default action of the event being processed, see Event::GetDefaultPauseReason (Event.cpp:132-156)
    /// </summary>
    /// <returns>Pause reason or null for dontPause</returns>
    private PrintPausedReason? GetDefaultPauseReason() => CurrentEvent?.Type switch
    {
        FakeEventType.HeaterFault => PrintPausedReason.HeaterFault,
        FakeEventType.FilamentError => PrintPausedReason.Filament,
        FakeEventType.DriverError => PrintPausedReason.DriverError,
        FakeEventType.BoardOverTemperature => PrintPausedReason.BoardOverTemperature,
        _ => null
    };

    /// <summary>
    /// Describe the event being processed, see Event::GetTextDescription (Event.cpp:173-292) with SUPPORT_CAN_EXPANSION. The status text of a driver
    /// error or warning (StandardDriverStatus::AppendText) is not emulated
    /// </summary>
    private (string Text, MessageTypeFlags Type) GetEventTextDescription()
    {
        const MessageTypeFlags errorMessage = MessageTypeFlags.GenericMessage | MessageTypeFlags.LogWarn | MessageTypeFlags.ErrorMessageFlag;
        const MessageTypeFlags warningMessage = MessageTypeFlags.GenericMessage | MessageTypeFlags.LogWarn | MessageTypeFlags.WarningMessageFlag;
        FakeEvent? ep = CurrentEvent;
        if (ep is null)
        {
            return ("Internal error in Event", errorMessage);
        }

        string tenths = ((double)ep.Param * 0.1).ToString("F1", CultureInfo.InvariantCulture);
        string extra = (ep.Text.Length > 0) ? ", " + ep.Text : string.Empty;
        switch (ep.Type)
        {
            case FakeEventType.HeaterFault:
                return ($"Heater {ep.DeviceNumber} fault: {HeaterFaultTexts[Math.Min(ep.Param, HeaterFaultTexts.Length - 1)]}{ep.Text}", errorMessage);
            case FakeEventType.FilamentError:
                return ($"Filament error on extruder {ep.DeviceNumber}: {(((byte)ep.Param < FilamentSensorStatusNames.Length) ? FilamentSensorStatusNames[(byte)ep.Param] : "invalid")}", errorMessage);
            case FakeEventType.DriverError:
                firmware.LogUnemulated("Status text of a driver_error event");
                return ($"Driver {ep.BoardAddress}.{ep.DeviceNumber} error: {extra}", errorMessage);
            case FakeEventType.DriverWarning:
                firmware.LogUnemulated("Status text of a driver_warning event");
                return ($"Driver {ep.BoardAddress}.{ep.DeviceNumber} warning: {extra}", warningMessage);
            case FakeEventType.DriverStall:
                return ($"Driver {ep.BoardAddress}.{ep.DeviceNumber} stall", warningMessage);
            case FakeEventType.MainBoardPowerFail:
                return (string.Empty, errorMessage);
            case FakeEventType.McuTemperatureWarning:
                return ($"MCU temperature warning from board {ep.BoardAddress}: temperature {tenths}C", warningMessage);
            case FakeEventType.BoardTemperatureWarning:
                return ($"Board {ep.BoardAddress} temperature warning: temperature {tenths}C", warningMessage);
            case FakeEventType.BoardOverTemperature:
                return ($"Board {ep.BoardAddress} over temperature: temperature {tenths}C, driver(s) disabled", errorMessage);
            case FakeEventType.Overvoltage:
                return ($"Overvoltage on board {ep.BoardAddress}: voltage {tenths}V", warningMessage);
            case FakeEventType.Undervoltage:
                return ($"Undervoltage on board {ep.BoardAddress}: voltage {tenths}V", warningMessage);
            case FakeEventType.ExpansionTimeout:
                return ($"Expansion board {ep.BoardAddress} stopped sending status", errorMessage);
            case FakeEventType.ExpansionReconnect:
                return ($"Expansion board {ep.BoardAddress} " + (((ep.Param & 1) != 0)
                    ? "reconnected after loss of communication" + (((ep.Param & 2) != 0) ? ", its heaters were switched off" : string.Empty)
                    : "restarted"), errorMessage);
        }
        return ("Internal error in Event", errorMessage);
    }

    /// <summary>
    /// M957: raise an event, see GCodes::RaiseEvent (GCodes2.cpp:4834-4836, GCodes3.cpp:1566-1601). Without B the board is the main board (CAN address 0)
    /// </summary>
    private ActResult RaiseEvent(FakeGCodeBuffer gb, FakeCode code)
    {
        if (!code.HasParameter('E'))
        {
            throw new FakeExpressionException("missing parameter 'E'");
        }
        string name = GetString(gb, code, 'E');
        if (name.Length == 0)
        {
            throw new FakeExpressionException("expected a non-empty string");
        }

        // EventType(const char*) compares the names with strcmp (NamedEnumLookup, RRFLibraries NamedEnum.cpp)
        int type = Array.IndexOf(EventTypeNames, name.Replace('-', '_'));
        if (type < 0)
        {
            return HandleResult(gb, CodeResult.Error, "Invalid event type");
        }

        // GetLimitedUIValue('D', 256) (GCodeBuffer.cpp:687-700)
        if (!code.HasParameter('D'))
        {
            throw new FakeExpressionException("missing parameter 'D'");
        }
        uint deviceNumber = GetUInt(gb, code, 'D');
        if (deviceNumber >= 256)
        {
            throw new FakeExpressionException("parameter 'D' too high");
        }
        uint param = code.HasParameter('P') ? GetUInt(gb, code, 'P') : 0;
        uint boardAddress = code.HasParameter('B') ? GetUInt(gb, code, 'B') : 0;
        string text = code.HasParameter('S') ? GetString(gb, code, 'S') : string.Empty;

        return AddEvent((FakeEventType)type, param, boardAddress, deviceNumber, text)
            ? HandleResult(gb, CodeResult.Ok, string.Empty)
            : HandleResult(gb, CodeResult.Warning, "a similar event is already queued");
    }

    /// <summary>
    /// Process the event that the Autopause channel has started, see GCodes::ProcessEvent (GCodes3.cpp:1605-1658): if the macro of the event exists in the
    /// system directory, it runs with the parameters D, B, P and S, else the default action follows
    /// </summary>
    private void ProcessEvent(FakeGCodeBuffer gb)
    {
        (string text, MessageTypeFlags mt) = GetEventTextDescription();
        FakeEvent? ev = CurrentEvent;
        string macroName = (ev is not null) ? EventTypeNames[(int)ev.Type].Replace('_', '-') + ".g" : string.Empty;
        SysFileExists(gb, macroName, exists =>
        {
            if (exists && ev is not null)
            {
                // Event::GetParameters (Event.cpp:120-129) and the S parameter (GCodes3.cpp:1620-1625)
                Dictionary<string, object?> parameters = new()
                {
                    ["D"] = (int)ev.DeviceNumber,
                    ["B"] = (int)ev.BoardAddress,
                    ["P"] = (int)ev.Param,
                    ["S"] = text
                };
                gb.MachineState.State = FakeMachineState.MachineStateKind.FinishedProcessingEvent;
                bool? started = DoFileMacro(gb, macroName, false, AsyncSystemMacroCode, parameters, null, found =>
                {
                    if (!found)
                    {
                        DoDefaultEventAction(gb, text, mt);
                    }
                });
                if (started is null || started.Value)
                {
                    return;
                }
            }
            DoDefaultEventAction(gb, text, mt);
        });
    }

    /// <summary>
    /// Default action of an event without a macro, see GCodes3.cpp:1636-1657. The message of a pausing event goes to HTTP only, so not to the SBC
    /// (Platform.cpp:3270-3282). The alert opens a message box of mode 1 (RepRap::SendSimpleAlert, RepRap.cpp:2374-2418), whose text goes to USB, Telnet
    /// and aux only
    /// </summary>
    private void DoDefaultEventAction(FakeGCodeBuffer gb, string text, MessageTypeFlags mt)
    {
        if (GetDefaultPauseReason() is null)
        {
            MessageF(mt, text + "\n");
            FinishedProcessingEvent();
            return;
        }

        SendAlert(text, IsReallyPrinting ? "Printing paused" : "Event notification", 1, 0F, 0, null);
        if (IsReallyPrinting)
        {
            gb.MachineState.State = FakeMachineState.MachineStateKind.ProcessingEvent;
        }
        else
        {
            FinishedProcessingEvent();
        }
    }
    #endregion

    #region File operations
    /// <summary>
    /// Buffer whose mutex the main task holds while it waits for a file operation, see SbcInterface::DoFileOperation
    /// </summary>
    private FakeGCodeBuffer? _fileOperationOwner;

    /// <summary>
    /// Rest of the main task once the SBC has answered the file operation
    /// </summary>
    private Action<bool>? _fileOperationContinuation;

    /// <summary>
    /// Whether the main task waits for the result of a file operation
    /// </summary>
    private bool IsWaitingForFileOperation => _fileOperationContinuation is not null && firmware.IsFileOperationPending;

    /// <summary>
    /// Whether the main task holds the mutex of a buffer while it waits for a file operation
    /// </summary>
    /// <param name="gb">G-code buffer</param>
    /// <returns>Whether the mutex is held</returns>
    public bool HoldsMutexForFileOperation(FakeGCodeBuffer gb) => _fileOperationContinuation is not null && _fileOperationOwner == gb;

    /// <summary>
    /// Continue the main task once the SBC has answered its file operation
    /// </summary>
    public void ContinueFileOperation()
    {
        if (_fileOperationContinuation is not null && firmware.TakeFileOperationResult(out bool result))
        {
            Action<bool> continuation = _fileOperationContinuation;
            _fileOperationContinuation = null;
            _fileOperationOwner = null;
            continuation(result);
        }
    }

    /// <summary>
    /// Start a file operation on the SBC and wait for its result, see SbcInterface::DoFileOperation. Without a connection it fails at once
    /// (SbcInterface.cpp:2397-2400, :2419-2422)
    /// </summary>
    private void StartFileOperation(FakeGCodeBuffer owner, FirmwareRequest request, string path, Action<bool> continuation)
    {
        if (!firmware.IsConnectedForMainTask)
        {
            continuation(false);
            return;
        }
        firmware.StartFileOperation(request, path);
        _fileOperationOwner = owner;
        _fileOperationContinuation = continuation;
    }

    /// <summary>
    /// Check if a file exists in the system directory, see Platform::SysFileExists and MassStorage::FileExists (Platform.cpp:3929-3933, MassStorage.cpp:
    /// 1259-1266, SbcInterface.cpp:2394-2414)
    /// </summary>
    private void SysFileExists(FakeGCodeBuffer owner, string fileName, Action<bool> continuation) =>
        StartFileOperation(owner, FirmwareRequest.CheckFileExists, CombineName(SysDir, fileName), continuation);

    /// <summary>
    /// Delete a file in the system directory, see Platform::DeleteSysFile with messageUnlessMissing (Platform.cpp:3904-3908, MassStorage.cpp:845-857)
    /// </summary>
    private void DeleteSysFile(FakeGCodeBuffer owner, string fileName, Action then)
    {
        string path = CombineName(SysDir, fileName);
        StartFileOperation(owner, FirmwareRequest.DeleteFileOrDirectory, path, success =>
        {
            if (!success)
            {
                MessageF(MessageTypeFlags.GenericMessage | MessageTypeFlags.LogWarn | MessageTypeFlags.ErrorMessageFlag, $"Failed to delete file {path}\n");
            }
            then();
        });
    }
    #endregion
}
