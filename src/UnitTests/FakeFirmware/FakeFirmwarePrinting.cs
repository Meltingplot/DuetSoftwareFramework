using System;
using DuetAPI;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using DuetControlServer.Link.Protocol.Shared;
using FirmwareRequest = DuetControlServer.Link.Protocol.FirmwareRequests.Request;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Pause state of the print, see enum PauseState (GCodes.h:70-78 at RRF 00da63feb)
/// </summary>
public enum FakePauseState
{
    NotPaused = 0,
    Pausing,
    Paused,
    Resuming,
    Cancelling
}

/// <summary>
/// Event types in the order of their priority, see EventType in CANlib RRF3Common.h:326-332 at c9120ff14. M957 takes their names in snake case, e.g.
/// "filament_error", and the macro of an event is the name with '-' for '_', e.g. filament-error.g (Event.cpp:108-117 at RRF 00da63feb)
/// </summary>
public enum FakeEventType
{
    MainBoardPowerFail = 0,
    ExpansionReconnect,
    ExpansionTimeout,
    HeaterFault,
    DriverError,
    FilamentError,
    DriverStall,
    DriverWarning,
    McuTemperatureWarning,
    Overvoltage,
    Undervoltage,
    BoardTemperatureWarning,
    BoardOverTemperature
}

/// <summary>
/// Printing, pausing and events of the fake firmware: the test API and the SBC task part (PrintPaused, PrintStopped and the file operations that RRF
/// asks DSF for). Ground truth is RRF 00da63feb (Meltingplot fork)
/// </summary>
public sealed partial class FakeFirmware
{
    #region Test API
    /// <summary>
    /// Emulate print files like RRF does in SBC mode: M0, M1, M2, M23, M24, M25, M26, M32, M37 P, M226 and M601, PrintStopped, the end of a print with
    /// resurrect.g and stop.g, cancelling a paused or held print, simulating a file, the print states of state.status and job.layer from the layer
    /// comments that DSF forwards (FakeGCodesComments.cs). Without it these codes succeed with an empty reply or the result of a test handler, as
    /// before. Events (M957 and <see cref="RaiseEvent"/>) are always emulated
    /// </summary>
    public bool EmulatePrinting
    {
        get
        {
            lock (_lock)
            {
                return _emulatePrinting;
            }
        }
        set
        {
            lock (_lock)
            {
                _emulatePrinting = value;
            }
        }
    }
    private bool _emulatePrinting;

    /// <summary>
    /// Pause state of the print (GCodes::pauseState)
    /// </summary>
    public FakePauseState PauseState
    {
        get
        {
            lock (_lock)
            {
                return _gcodes.Pause;
            }
        }
    }

    /// <summary>
    /// How often the main task has asked the SBC task to report a pause since the start (SbcInterface::ReportPause). The fake writes requests that
    /// come in one spin as one PrintPaused, but RRF writes two PrintPaused if the SBC task runs between them, so a test checks the requests
    /// </summary>
    public int PauseReportRequests
    {
        get
        {
            lock (_lock)
            {
                return _pauseReportRequests;
            }
        }
    }
    private int _pauseReportRequests;

    /// <summary>
    /// Whether a print is being processed (PrintMonitor::IsPrinting)
    /// </summary>
    public bool IsPrinting
    {
        get
        {
            lock (_lock)
            {
                return _gcodes.IsPrinting;
            }
        }
    }

    /// <summary>
    /// File name of the print while one is processed (PrintMonitor::GetPrintingFilename)
    /// </summary>
    public string? PrintingFileName
    {
        get
        {
            lock (_lock)
            {
                return _gcodes.PrintingFileName;
            }
        }
    }

    /// <summary>
    /// Whether a pause command waits for the print file to end its macro, see GCodes::deferredPauseCommandPending (GCodes2.cpp:1390-1397). An M25
    /// from another channel waits for it in GCodeState::doingDeferredPause (GCodes4.cpp:551-556)
    /// </summary>
    public bool IsDeferredPausePending
    {
        get
        {
            lock (_lock)
            {
                return _gcodes.IsDeferredPausePending;
            }
        }
    }

    /// <summary>
    /// Whether a feed hold of M25.1 is active (Move::IsFeedHoldActive)
    /// </summary>
    public bool FeedHoldActive
    {
        get
        {
            lock (_lock)
            {
                return _gcodes.FeedHoldActive;
            }
        }
    }

    /// <summary>
    /// Whether the main task waits for the result of a file operation that it asked DSF for (CheckFileExists, DeleteFileOrDirectory)
    /// </summary>
    public bool FileOperationPending
    {
        get
        {
            lock (_lock)
            {
                return IsFileOperationPending;
            }
        }
    }

    /// <summary>
    /// Number of queued events, including the one being processed
    /// </summary>
    public int QueuedEventCount
    {
        get
        {
            lock (_lock)
            {
                return _gcodes.QueuedEventCount;
            }
        }
    }

    /// <summary>
    /// Raise an event as a sensor, driver or expansion board does, see Event::AddEvent (Event.cpp:37-78 at RRF 00da63feb). The Autopause channel
    /// processes it in the next spin of the main task (GCodes.cpp:703-708, GCodes::ProcessEvent in GCodes3.cpp:1605-1658): RRF asks DSF whether the
    /// macro of the event exists in the system directory and runs it with the parameters D, B, P and S if so; otherwise it takes the default action
    /// </summary>
    /// <param name="type">Event type</param>
    /// <param name="deviceNumber">Device number, e.g. the extruder of a filament error (8 bits in RRF)</param>
    /// <param name="param">Parameter, e.g. the FilamentSensorStatus of a filament error (16 bits in RRF)</param>
    /// <param name="text">Extra text (at most 50 characters in RRF)</param>
    /// <param name="boardAddress">CAN address of the board</param>
    /// <returns>False if a similar event is queued or being processed</returns>
    public bool RaiseEvent(FakeEventType type, uint deviceNumber, uint param = 0, string text = "", uint boardAddress = 0)
    {
        lock (_lock)
        {
            return _gcodes.AddEvent(type, param, boardAddress, deviceNumber, text);
        }
    }
    #endregion

    #region SBC task state
    /// <summary>
    /// Whether the SBC task has to write PrintPaused, see SbcInterface::reportPause
    /// </summary>
    private bool _reportPause;

    /// <summary>
    /// Pause positions and reason that the main task has set (SbcInterface::SetPauseReason, SbcInterface.h:193-200 at RRF 00da63feb)
    /// </summary>
    private long? _pauseFilePosition, _pauseFilePosition2;
    private PrintPausedReason _pauseReason;

    /// <summary>
    /// Whether DSF has aborted the print or the connection has been lost, see SbcInterface::printAborted
    /// </summary>
    private bool _printAborted;

    /// <summary>
    /// File operation that the main task waits for, see SbcInterface::fileOperation, fileOperationPending and fileSuccess
    /// </summary>
    private sealed class FileOperation(FirmwareRequest request, string path)
    {
        public FirmwareRequest Request { get; } = request;
        public string Path { get; } = path;
        public bool Written { get; set; }
        public bool? Result { get; set; }
    }
    private FileOperation? _fileOperation;

    /// <summary>
    /// Reset the SBC task part of printing after a firmware reset
    /// </summary>
    private void ResetPrinting()
    {
        _reportPause = _printAborted = false;
        _pauseFilePosition = _pauseFilePosition2 = null;
        _pauseReason = PrintPausedReason.User;
        _fileOperation = null;
    }
    #endregion

    #region Interface for the emulated main task
    /// <summary>
    /// Maximum size of a binary code, for codes that the main task builds itself
    /// </summary>
    internal int MaxCodeLength => _maxCodeLength;

    /// <summary>
    /// Set the positions and the reason of the next pause report, see SbcInterface::SetPauseReason (SbcInterface.h:193-200 at RRF 00da63feb)
    /// </summary>
    internal void SetPauseReason(long? position, long? position2, PrintPausedReason reason)
    {
        _pauseFilePosition = position;
        _pauseFilePosition2 = position2;
        _pauseReason = reason;
    }

    /// <summary>
    /// Let the SBC task report the pause, see SbcInterface::ReportPause (SbcInterface.h:211-214 at RRF 00da63feb)
    /// </summary>
    internal void ReportPause()
    {
        _reportPause = true;
        _pauseReportRequests++;
    }

    /// <summary>
    /// Drop a pause report because DSF aborts the print, see the apply of a recorded abort of a print file channel (SbcInterface.cpp:2118-2123 at RRF
    /// 00da63feb)
    /// </summary>
    internal void ClearPauseReport() => _reportPause = false;

    /// <summary>
    /// Check and clear whether the print has been aborted by DSF, see SbcInterface::IsPrintAborted (SbcInterface.h:216-225 at RRF 00da63feb)
    /// </summary>
    internal bool IsPrintAborted()
    {
        bool result = _printAborted;
        _printAborted = false;
        return result;
    }

    /// <summary>
    /// Hand a file operation to the SBC task, see SbcInterface::PostFileOperation (SbcInterface.cpp:2705-2716 at RRF 00da63feb)
    /// </summary>
    internal void StartFileOperation(FirmwareRequest request, string path) => _fileOperation = new FileOperation(request, path);

    /// <summary>
    /// Whether the main task still waits for the result of its file operation (SbcInterface::DoFileOperation, SbcInterface.cpp:2721-2735)
    /// </summary>
    internal bool IsFileOperationPending => _fileOperation is { Result: null };

    /// <summary>
    /// Take the result of the file operation once the SBC task has it
    /// </summary>
    /// <param name="result">Result (fileSuccess)</param>
    /// <returns>Whether the operation has completed</returns>
    internal bool TakeFileOperationResult(out bool result)
    {
        if (_fileOperation is { Result: bool value })
        {
            result = value;
            _fileOperation = null;
            return true;
        }
        result = false;
        return false;
    }

    /// <summary>
    /// Whether the main task holds the mutex of a buffer while it waits for a file operation
    /// </summary>
    private bool HoldsMutexForFileOperation(FakeGCodeBuffer gb) => _gcodes.HoldsMutexForFileOperation(gb);
    #endregion

    #region SBC task
    /// <summary>
    /// Handle PrintStopped, see SbcInterface.cpp:570-615 at RRF 00da63feb: an abort lets the main task stop the print and drops the buffered print codes,
    /// another reason marks the print files as finished, for which the SBC task needs the mutexes of both print file channels
    /// </summary>
    /// <returns>Whether the packet has been acknowledged</returns>
    private bool HandlePrintStopped(FakeSbcRequest request)
    {
        if (request.PrintStoppedReason == PrintStoppedReason.Abort)
        {
            _printAborted = true;
            InvalidateBufferedCodes(CodeChannel.File);
            InvalidateBufferedCodes(CodeChannel.File2);
            return true;
        }

        FakeGCodeBuffer fileGb = _gcodes[CodeChannel.File], file2Gb = _gcodes[CodeChannel.File2];
        if (fileGb.IsAbortRecorded || file2Gb.IsAbortRecorded)
        {
            return false;
        }
        if (!TryLockBuffer(fileGb) || !TryLockBuffer(file2Gb))
        {
            return false;
        }
        fileGb.SetPrintFinished();
        file2Gb.SetPrintFinished();
        return true;
    }

    /// <summary>
    /// Handle the result of a file operation, see the CheckFileExistsResult and FileDeleteResult cases (SbcInterface.cpp:1270-1296 at RRF 00da63feb).
    /// A result for another operation is ignored
    /// </summary>
    private void HandleFileOperationResult(FakeSbcRequest request)
    {
        FirmwareRequest expected = (request.Request == DuetControlServer.Link.Protocol.SbcRequests.Request.CheckFileExistsResult)
            ? FirmwareRequest.CheckFileExists : FirmwareRequest.DeleteFileOrDirectory;
        if (_fileOperation is { Result: null } operation && operation.Request == expected)
        {
            operation.Result = request.Flag;
        }
    }

    /// <summary>
    /// Write the pending file operation, see SbcInterface.cpp:1540-1547 at RRF 00da63feb. File requests carry no tag
    /// </summary>
    private void WriteFileOperation()
    {
        if (_fileOperation is { Written: false, Result: null } operation)
        {
            WritePacket(new FakePacket { Request = operation.Request, Text = operation.Path });
            operation.Written = true;
        }
    }

    /// <summary>
    /// Resolve a pending file operation as failed and let the main task stop the print after a lost connection, see SbcInterface::InvalidateResources
    /// (SbcInterface.cpp:1906-1922, :1947-1948 at RRF 00da63feb)
    /// </summary>
    private void InvalidatePrintResources()
    {
        if (_fileOperation is { Result: null } operation)
        {
            operation.Result = false;
        }
        _printAborted = true;
    }

    /// <summary>
    /// Write PrintPaused at the end of the exchange, but not while the abort of a print file channel is recorded, see SbcInterface.cpp:1815-1824 at RRF
    /// 3bda0cb5c. Every queued reply goes out before it, because DSF cancels the codes of the job when it receives it. It carries the epoch of the File channel
    /// </summary>
    /// <param name="fileAbortRecorded">Whether the abort of a print file channel is recorded</param>
    private void WritePrintPaused(bool fileAbortRecorded)
    {
        if (_reportPause && !fileAbortRecorded)
        {
            WriteQueuedCodeReplies();
            WritePacket(new FakePacket
            {
                Request = FirmwareRequest.PrintPaused,
                FilePosition = (uint)(_pauseFilePosition ?? Consts.NoFilePosition),
                FilePosition2 = (uint)(_pauseFilePosition2 ?? Consts.NoFilePosition),
                PauseReason = _pauseReason,
                Tag = ChannelTag(_gcodes[CodeChannel.File])
            });
            _reportPause = false;
        }
    }
    #endregion
}
