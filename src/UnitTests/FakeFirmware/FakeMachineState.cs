using System.Collections.Generic;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Stack frame of an emulated G-code buffer, mirroring the parts of RRF's GCodeMachineState that matter in SBC mode
/// </summary>
internal sealed class FakeMachineState
{
    /// <summary>
    /// States of the per-frame state machine that the fake emulates
    /// </summary>
    internal enum MachineStateKind
    {
        /// <summary>
        /// GCodeState::normal
        /// </summary>
        Normal,

        /// <summary>
        /// GCodeState::waitingForAcknowledgement, set by M291 in SBC mode before the message box frame is pushed
        /// </summary>
        WaitingForAcknowledgement,

        /// <summary>
        /// GCodeState::homing1: request the homing file of the lowest axis still to be homed (GCodes4.cpp:358-392)
        /// </summary>
        Homing1,

        /// <summary>
        /// GCodeState::homing2: the homing file has ended, check that it homed its axis (GCodes4.cpp:394-413)
        /// </summary>
        Homing2,

        /// <summary>
        /// GCodeState::toolChange0: run tfree of the old tool (GCodes4.cpp:415-441)
        /// </summary>
        ToolChange0,

        /// <summary>
        /// GCodeState::toolChange1: tfree has ended, run tpre of the new tool (GCodes4.cpp:443-469)
        /// </summary>
        ToolChange1,

        /// <summary>
        /// GCodeState::toolChange2: tpre has ended, select the new tool and run its tpost (GCodes4.cpp:471-522)
        /// </summary>
        ToolChange2,

        /// <summary>
        /// GCodeState::toolChangeComplete: tpost has ended, the T-code ends (GCodes4.cpp:524-542)
        /// </summary>
        ToolChangeComplete,

        /// <summary>
        /// GCodeState::doingDeferredPause: an M25 waits until the job file has taken its deferred pause command (GCodes4.cpp:551-556 at RRF 00da63feb)
        /// </summary>
        DoingDeferredPause,

        /// <summary>
        /// GCodeState::pausing1: lock the movement, advance to pausing2 and run pause.g if all axes are homed (GCodes4.cpp:558-567)
        /// </summary>
        Pausing1,

        /// <summary>
        /// GCodeState::pausing2: pause.g has ended, the print is paused and the pause is reported to the SBC (GCodes4.cpp:584-600)
        /// </summary>
        Pausing2,

        /// <summary>
        /// GCodeState::eventPausing1: as <see cref="Pausing1"/> for the default action of an event (GCodes4.cpp:558-567)
        /// </summary>
        EventPausing1,

        /// <summary>
        /// GCodeState::eventPausing2: the print is paused and the pause is reported, then the event is finished (GCodes4.cpp:602-611)
        /// </summary>
        EventPausing2,

        /// <summary>
        /// GCodeState::resuming1: resume.g has ended, restore the paused position (GCodes4.cpp:613-695)
        /// </summary>
        Resuming1,

        /// <summary>
        /// GCodeState::resuming2: restore the Z position that resuming1 left out (GCodes4.cpp:613-695)
        /// </summary>
        Resuming2,

        /// <summary>
        /// GCodeState::resuming3: the print is resumed (GCodes4.cpp:697-753)
        /// </summary>
        Resuming3,

        /// <summary>
        /// GCodeState::stopping: the print has finished, run stop.g as a system macro (GCodes4.cpp:836-849)
        /// </summary>
        Stopping,

        /// <summary>
        /// GCodeState::stoppingFromCode: as <see cref="Stopping"/> when a code of the job file has stopped it (GCodes4.cpp:836-849)
        /// </summary>
        StoppingFromCode,

        /// <summary>
        /// GCodeState::stopped: stop.g has ended, the print monitor stops (GCodes4.cpp:851-857)
        /// </summary>
        Stopped,

        /// <summary>
        /// GCodeState::startingCancel: an M0/M1/M2 has cancelled a paused or held print, run cancel.g or stop.g at standstill
        /// </summary>
        StartingCancel,

        /// <summary>
        /// GCodeState::cancelling: cancel.g or stop.g of an M0/M1/M2 that cancelled a paused print has ended, the pause state goes back to notPaused
        /// (GCodes4.cpp:755-760 at RRF 00da63feb)
        /// </summary>
        Cancelling,

        /// <summary>
        /// GCodeState::processingEvent: the default action of an event pauses the print (GCodes4.cpp:1990-2003)
        /// </summary>
        ProcessingEvent,

        /// <summary>
        /// GCodeState::finishedProcessingEvent: the event is removed from the queue (GCodes4.cpp:2006-2010)
        /// </summary>
        FinishedProcessingEvent,

        /// <summary>
        /// GCodeState::loadingFilament: load.g of M701 has ended, the current tool takes the filament (GCodes4.cpp:1862-1873)
        /// </summary>
        LoadingFilament,

        /// <summary>
        /// GCodeState::unloadingFilament: unload.g of M702 has ended, the current tool has no filament any more (GCodes4.cpp:1875-1886)
        /// </summary>
        UnloadingFilament
    }

    /// <summary>
    /// Create the base frame of a G-code buffer
    /// </summary>
    public FakeMachineState() { }

    /// <summary>
    /// Push a new frame, see the GCodeMachineState(prev, withinSameFile) constructor
    /// </summary>
    /// <param name="previous">Previous frame</param>
    /// <param name="withinSameFile">Whether this is a local push (M120, message boxes)</param>
    public FakeMachineState(FakeMachineState previous, bool withinSameFile)
    {
        Previous = previous;
        LocalPush = withinSameFile;
        FileId = previous.FileId;
        FileName = previous.FileName;
        DoingFileMacro = previous.DoingFileMacro;
        LastCodeFromSbc = previous.LastCodeFromSbc;
        CodeEpoch = previous.CodeEpoch;
        IsCodeOfEndedConnection = previous.IsCodeOfEndedConnection;
        MacroStartedByCode = previous.MacroStartedByCode;
        FileFinished = previous.FileFinished;
        LockedMovement = previous.LockedMovement;
        FeedRate = previous.FeedRate;
        DrivesRelative = previous.DrivesRelative;
        AxesRelative = previous.AxesRelative;
        RunningSystemMacro = previous.RunningSystemMacro;
    }

    /// <summary>
    /// Previous frame or null if this is the base frame
    /// </summary>
    public FakeMachineState? Previous { get; }

    /// <summary>
    /// True if this frame was pushed within the same file, so it uses the variables of its parent
    /// </summary>
    public bool LocalPush { get; }

    /// <summary>
    /// ID of the file being executed or 0 (NoFileId) if none
    /// </summary>
    public int FileId { get; set; }

    /// <summary>
    /// Name of the file being executed
    /// </summary>
    public string? FileName { get; set; }

    /// <summary>
    /// Whether this frame runs a macro file
    /// </summary>
    public bool DoingFileMacro { get; set; }

    /// <summary>
    /// Whether the last code on this frame came from DSF in binary form
    /// </summary>
    public bool LastCodeFromSbc { get; set; }

    /// <summary>
    /// Epoch of the code from DSF that this frame runs or ran last (codeEpoch, CE-9), null if invalid. FillBuffer carries it over from the stamp of
    /// the code in the ring (PutBinary), a new frame takes it from the frame below as it takes <see cref="LastCodeFromSbc"/>. The replies of the
    /// frame and the requests of its codes carry it. It lives on the frame and not on the buffer (decision of 2026-11-10), so that the codes of a
    /// macro that a code of an older epoch starts after an abort do not overwrite the stamp of that code, which waits on the frame below: when the
    /// macro has ended, its next request and its final reply carry its own epoch again
    /// </summary>
    public byte? CodeEpoch { get; set; }

    /// <summary>
    /// Whether the code from DSF that this frame runs or ran last belongs to a connection that has ended, so that none of its replies goes to DSF
    /// (GCodeMachineState::codeOfEndedConnection, GCodeMachineState.h:283 at RRF 78a997f74). The apply of a lost connection sets it on every frame,
    /// PutBinary clears it on the frame that takes the next code, a new frame takes it from the frame below, and a pop brings back that of the caller
    /// </summary>
    public bool IsCodeOfEndedConnection { get; set; }

    /// <summary>
    /// Whether the last macro requested on this frame was started by a code
    /// </summary>
    public bool MacroStartedByCode { get; set; }

    /// <summary>
    /// Whether DSF has finished the file of this frame (MacroCompleted)
    /// </summary>
    public bool FileFinished { get; set; }

    /// <summary>
    /// Whether a blocking message box is waiting for acknowledgement on this frame
    /// </summary>
    public bool WaitingForAcknowledgement { get; set; }

    /// <summary>
    /// Whether the message box of this frame has been acknowledged
    /// </summary>
    public bool MessageAcknowledged { get; set; }

    /// <summary>
    /// Whether the message box was cancelled and the macro must be aborted
    /// </summary>
    public bool MessageShouldAbort { get; set; }

    /// <summary>
    /// Sequence number of the message box this frame waits for
    /// </summary>
    public uint MessageBoxSeq { get; set; }

    /// <summary>
    /// State of the state machine
    /// </summary>
    public MachineStateKind State { get; set; } = MachineStateKind.Normal;

    /// <summary>
    /// Whether this frame holds the movement lock (lockedResources)
    /// </summary>
    public bool LockedMovement { get; set; }

    /// <summary>
    /// Feed rate in mm/min that the next move without F parameter uses (feedRate). A new frame starts with DefaultFeedRate (GCodeMachineState.cpp:16,
    /// Configuration.h:215 at RRF 00da63feb), a pushed one copies it (GCodeMachineState.cpp:41). Only used with <see cref="FakeFirmware.EmulateMachine"/>
    /// </summary>
    public double FeedRate { get; set; } = 3000.0;

    /// <summary>
    /// Whether extruder moves are relative (drivesRelative, M83). False in a new frame (GCodeMachineState.cpp:21), copied by a push (GCodeMachineState.cpp:53).
    /// Only used with <see cref="FakeFirmware.EmulateMachine"/>
    /// </summary>
    public bool DrivesRelative { get; set; }

    /// <summary>
    /// Whether axis moves are relative (axesRelative, G91). False in a new frame (GCodeMachineState.cpp:21), copied by a push (GCodeMachineState.cpp:53).
    /// Only used with <see cref="FakeFirmware.EmulateMachine"/>
    /// </summary>
    public bool AxesRelative { get; set; }

    /// <summary>
    /// Whether this frame runs a system macro or a macro that one calls (runningSystemMacro, GCodeMachineState.h:267): set for the macros of a tool
    /// change, the system helper and async system macros, G29, G32, M501 and M502 (GCodes.cpp:3848-3866 at RRF 00da63feb) and copied by a push
    /// (GCodeMachineState.cpp:55). M220 and M221 do not apply to its moves (GCodes.cpp:2166)
    /// </summary>
    public bool RunningSystemMacro { get; set; }

    /// <summary>
    /// Code that pushed this frame, used to attribute the final macro reply in the packet log
    /// </summary>
    public FakeCode? InvokingCode { get; set; }

    /// <summary>
    /// Code that put this frame into a non-normal state, used to attribute the final reply in the packet log
    /// </summary>
    public FakeCode? StateCode { get; set; }

    /// <summary>
    /// Macros of the tool change that this frame runs, tfree, tpre and tpost, null for one that is not run. RRF derives them from the tool numbers of
    /// the movement state (GCodes4.cpp:431-438, :459-466, :512-519)
    /// </summary>
    public string?[] ToolChangeMacros { get; set; } = [];

    /// <summary>
    /// Local variables of this frame
    /// </summary>
    public Dictionary<string, object?> Variables { get; } = [];

    /// <summary>
    /// Macro parameters of this frame
    /// </summary>
    public Dictionary<string, object?> Parameters { get; } = [];

    /// <summary>
    /// Whether a file is being executed, see GCodeMachineState::DoingFile
    /// </summary>
    public bool DoingFile => FileId != 0;

    /// <summary>
    /// Mark a new file as executing, see GCodeMachineState::SetFileExecuting
    /// </summary>
    public void SetFileExecuting()
    {
        FileId = (Previous?.FileId ?? 0) + 1;
        FileFinished = false;
    }

    /// <summary>
    /// Close the file of this frame and of the frames below that run the same file, see GCodeMachineState::CloseFile
    /// </summary>
    public void CloseFile()
    {
        if (FileId != 0)
        {
            int lastFileId = FileId;
            for (FakeMachineState? ms = this; ms is not null; ms = ms.Previous)
            {
                if (ms.FileId == lastFileId)
                {
                    ms.FileId = 0;
                    ms.FileFinished = false;
                    ms.FileName = null;
                }
            }
        }
    }
}
