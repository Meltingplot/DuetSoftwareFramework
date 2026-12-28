using System;
using System.Collections.Generic;
using DuetAPI;
using DuetControlServer.Link.Protocol.Shared;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Emulated G-code buffer of one channel, mirroring the SBC-related parts of RRF's GCodeBuffer (src/GCodes/GCodeBuffer/GCodeBuffer.cpp/.h)
/// </summary>
/// <param name="channel">Code channel</param>
internal sealed class FakeGCodeBuffer(CodeChannel channel)
{
    /// <summary>
    /// Maximum depth of the stack, see MaxStackDepth in RRF's Configuration.h
    /// </summary>
    private const int MaxStackDepth = 10;

    /// <summary>
    /// Code channel of this buffer
    /// </summary>
    public CodeChannel Channel { get; } = channel;

    /// <summary>
    /// Current (latest) machine state
    /// </summary>
    public FakeMachineState MachineState { get; private set; } = new();

    #region Code being executed
    /// <summary>
    /// Code being executed or null if the buffer is idle
    /// </summary>
    public FakeCode? CurrentCode { get; private set; }

    /// <summary>
    /// Whether the current code is being executed (GCodeBufferState::executing, GCodeBuffer::IsExecuting). A binary code from DSF is executing from the
    /// start: SbcInterface::FillBuffer decodes it at once, and BinaryParser::DecodeCommand ends in executing (SbcInterface.cpp:2386-2389,
    /// BinaryParser.cpp:145-185 at RRF 00da63feb; a code that does not fit is executing from BinaryParser::Put, :44-48, :62-66). A text code is only
    /// ready after StringParser::DecodeCommand (StringParser.cpp:1123) and executing once a call has returned "not finished" (GCodeBuffer.cpp:1043-1057)
    /// </summary>
    public bool IsExecuting { get; private set; }

    /// <summary>
    /// Whether ActOnCode has returned "not finished" for the current code. RRF keeps no such state, the fake uses it to log each code once and to report
    /// the first call of a code that does not finish as a change of state
    /// </summary>
    public bool HasReturnedNotFinished { get; private set; }

    /// <summary>
    /// Macro call of the current code that waits for DSF, see <see cref="FakeGCodes"/>
    /// </summary>
    public FakeGCodes.MacroCall? PendingMacroCall { get; set; }

    /// <summary>
    /// Result of the last code, see GCodeBuffer::SetLastResult
    /// </summary>
    public CodeResult LastResult { get; set; } = CodeResult.Ok;

    /// <summary>
    /// Whether this channel has commanded motion since it last waited for standstill, see GCodeBuffer::motionCommanded (GCodeBuffer.h:343-345, :419),
    /// set by GCodes::FinaliseMove (GCodes.cpp:3455) and cleared once the wait for standstill has ended (GCodes.cpp:2095)
    /// </summary>
    public bool MotionCommanded { get; set; }

    /// <summary>
    /// Value of the last M292 that released this buffer, the named constant input (GCodeBuffer::m291Result, GCodeBuffer.h:397, ExpressionParser.cpp:1884-1893
    /// at RRF 00da63feb). Null until then and after a cancel, the default value after a box timed out
    /// </summary>
    public object? M291Result { get; private set; }
    #endregion

    #region SBC flags (see the HAS_SBC_INTERFACE members of GCodeBuffer)
    /// <summary>
    /// Whether the main task waits in RequestMacroFile for DSF to answer a macro request
    /// </summary>
    public bool IsWaitingForMacro { get; private set; }

    /// <summary>
    /// Macro file that is yet to be requested from DSF
    /// </summary>
    public string? RequestedMacroFile { get; private set; }

    /// <summary>
    /// Whether a macro has just been started and no code of it has been received yet
    /// </summary>
    public bool HasJustStartedMacro { get; private set; }

    /// <summary>
    /// Whether DSF could not start the requested macro
    /// </summary>
    public bool MacroFileError { get; private set; }

    /// <summary>
    /// Whether DSF reported the requested macro as empty
    /// </summary>
    public bool IsMacroEmpty { get; private set; }

    /// <summary>
    /// Whether RRF closed the macro and DSF has yet to be told (MacroFileClosed)
    /// </summary>
    public bool IsMacroFileClosed { get; private set; }

    /// <summary>
    /// Whether DSF has yet to be told about aborted files (AbortFile)
    /// </summary>
    public bool IsAbortRequested { get; private set; }

    /// <summary>
    /// Whether all files have been aborted
    /// </summary>
    public bool IsAbortAllRequested { get; private set; }

    /// <summary>
    /// Whether all files have been aborted because the user has cancelled the job (GCodeBuffer::jobCancelled)
    /// </summary>
    public bool IsJobCancelled { get; private set; }

    /// <summary>
    /// Whether DSF has yet to be told about a blocking message box (WaitForAcknowledgement)
    /// </summary>
    public bool IsMessagePromptPending { get; private set; }

    /// <summary>
    /// Whether DSF has yet to be told about an acknowledged message box (MessageAcknowledged)
    /// </summary>
    public bool IsMessageAcknowledged { get; private set; }

    /// <summary>
    /// Whether the buffered codes of this channel are discarded at the next transfer (accessed only by the SBC task)
    /// </summary>
    public bool IsInvalidated { get; set; }

    /// <summary>
    /// Whether InvalidateChannel could not get the mutex of this buffer, so the next one is a resent copy (accessed only by the SBC task,
    /// RRF Meltingplot/RepRapFirmware#46)
    /// </summary>
    public bool IsInvalidationPending { get; set; }

    /// <summary>
    /// Whether DSF has dropped the code being executed when it invalidated the channel, so its replies are surplus (RRF Meltingplot/RepRapFirmware#46)
    /// </summary>
    public bool IsCodeReplySurplus { get; set; }

    /// <summary>
    /// Flag the replies of the code being executed as surplus where a channel abort records or applies it (RRF #46, SbcInterface.cpp:991, :2009),
    /// but only if they would go out untagged: the stamp of the latest frame, which the replies carry, is invalid or the channel epoch is unknown.
    /// A reply with a valid stamp while the epoch is known goes out, and DSF decides by its tag (decision of 2026-11-10), as DSF's v7 windows act only
    /// on untagged packets. The models without the epoch never know an epoch, so for them every such code is flagged as before
    /// </summary>
    public void MarkCodeReplySurplus()
    {
        if (!IsEpochKnown || CodeEpoch is null)
        {
            IsCodeReplySurplus = true;
        }
    }

    /// <summary>
    /// Whether the SBC task has recorded an abort of this channel that the main task has yet to apply (abortRecorded, the byte of invalidationPending
    /// renamed, design/sbc-link-v8-requirements.md CE-7). The SBC task sets it, the main task takes it before the routine. Not used by
    /// <see cref="FakeRrfModel.V7"/>
    /// </summary>
    public bool IsAbortRecorded { get; set; }

    /// <summary>
    /// Whether the connection that the stamps of the frames belong to has been lost (connectionEndRecorded, GCodeBuffer.h:420-421). The Epoch model's
    /// InvalidateResources sets it together with <see cref="IsAbortRecorded"/>, the main task takes both at the apply and then voids the stamps
    /// (<see cref="EndConnectionOfCodes"/>). Until then the stamps count as invalid (<see cref="CodeEpoch"/>)
    /// </summary>
    public bool IsConnectionEndRecorded { get; set; }

    /// <summary>
    /// Epoch of the code on the latest frame (GCodeBuffer::GetCodeEpoch, GCodeBuffer.cpp:349-352), null if it is invalid or the connection it belongs to
    /// has been lost and the apply has not voided it yet. Replies and the requests of the code are tagged with it
    /// </summary>
    public byte? CodeEpoch => IsConnectionEndRecorded ? null : MachineState.CodeEpoch;

    /// <summary>
    /// Epoch of the channel (6 bits), valid if <see cref="IsEpochKnown"/>. RRF keeps it in one byte per channel with the two flags below (CE-4, CE-24)
    /// </summary>
    public byte Epoch { get; set; }

    /// <summary>
    /// Whether RRF knows the epoch of the channel, from the first tagged DSF packet of the channel in this connection (adopt rule, CE-4)
    /// </summary>
    public bool IsEpochKnown { get; set; }

    /// <summary>
    /// Abort gate: set where RRF writes a tagged AbortFile(all), cleared by the record of the InvalidateChannel DSF answers it with (CE-24). While it is
    /// set, every DSF packet of the channel except InvalidateChannel is dropped
    /// </summary>
    public bool IsGated { get; set; }

    /// <summary>
    /// Start the channel at epoch 0 when the SBC starts a connection (first marker), or forget the epoch when the connection is lost, see
    /// GCodeBuffer::ResetChannelEpoch (GCodeBuffer.cpp:330-336). Either way there is no gate. The stamps of the frames are left alone: none is valid at
    /// boot, and after a lost connection InvalidateResources has recorded the end of the connection, whose apply voids them
    /// </summary>
    /// <param name="known">Whether the epoch is known (0) from here on</param>
    public void ResetChannelEpoch(bool known)
    {
        Epoch = 0;
        IsEpochKnown = known;
        IsGated = false;
    }

    /// <summary>
    /// Apply the end of the connection that the codes on every frame belong to: their stamps are void, and none of their replies goes to DSF, see
    /// GCodeBuffer::EndConnectionOfCodes (GCodeBuffer.cpp:343 at RRF 78a997f74). Only the main task changes the frames
    /// </summary>
    public void EndConnectionOfCodes()
    {
        for (FakeMachineState? ms = MachineState; ms is not null; ms = ms.Previous)
        {
            ms.CodeEpoch = null;
            ms.IsCodeOfEndedConnection = true;
        }
    }

    /// <summary>
    /// Whether the code being executed belongs to a connection that has ended, so that none of its replies goes to DSF, see
    /// GCodeBuffer::IsCodeOfEndedConnection (GCodeBuffer.cpp:354 at RRF 78a997f74). Between the record of the end and its apply this holds for every
    /// frame
    /// </summary>
    public bool IsCodeOfEndedConnection => IsConnectionEndRecorded || MachineState.IsCodeOfEndedConnection;

    /// <summary>
    /// Whether the buffer is completely idle, see GCodeBuffer::IsCompletelyIdle (GCodeBuffer.cpp:951-954): the state of the latest frame is normal and
    /// the buffer is neither ready nor executing. A text code that DSF executes (executingOnSbc) counts as idle, one that is yet to be sent does not,
    /// because RRF runs it again on every spin until it has gone out (GCodes2.cpp:603-606)
    /// </summary>
    public bool IsCompletelyIdle => MachineState.State == FakeMachineState.MachineStateKind.Normal && CurrentCode is null && !IsSendRequested;

    /// <summary>
    /// Whether a macro request has yet to be sent to DSF
    /// </summary>
    public bool IsMacroRequestPending => RequestedMacroFile is not null;

    /// <summary>
    /// Whether the last macro was requested by a code
    /// </summary>
    public bool IsMacroStartedByCode => MachineState.MacroStartedByCode;

    /// <summary>
    /// Called when the macro request has been sent
    /// </summary>
    public void MacroRequestSent() => RequestedMacroFile = null;

    /// <summary>
    /// Called when DSF has been told about the closed macro file
    /// </summary>
    public void MacroFileClosedSent() => IsMacroFileClosed = false;

    /// <summary>
    /// Called when DSF has been told about the aborted files
    /// </summary>
    public void FileAbortSent() => IsAbortRequested = IsAbortAllRequested = IsJobCancelled = false;

    /// <summary>
    /// Called when DSF has been told about the blocking message box
    /// </summary>
    public void MessagePromptSent() => IsMessagePromptPending = false;

    /// <summary>
    /// Called when DSF has been told about the acknowledged message box
    /// </summary>
    public void MessageAcknowledgementSent() => IsMessageAcknowledged = false;

    /// <summary>
    /// Text code that RRF passes on to DSF (DoCode) because it cannot run it itself, see the default case of GCodes::HandleMcode
    /// (GCodes2.cpp:600-606). Null if there is none
    /// </summary>
    public string? SbcCode { get; private set; }

    /// <summary>
    /// Whether the text code is yet to be sent to DSF (sendToSbc, GCodeBuffer.h:416)
    /// </summary>
    public bool IsSendRequested { get; private set; }

    /// <summary>
    /// Whether DSF executes the text code (GCodeBufferState::executingOnSbc, GCodeBuffer::IsExecutingOnSbc)
    /// </summary>
    public bool IsExecutingOnSbc { get; private set; }

    /// <summary>
    /// Pass a text code on to DSF, see GCodeBuffer::SendToSbc. A text code clears lastCodeFromSbc (GCodeBuffer::Put, GCodeBuffer.cpp:294)
    /// </summary>
    /// <param name="code">Text of the code</param>
    public void SendToSbc(string code)
    {
        MachineState.LastCodeFromSbc = false;
        _isBinary = false;
        SbcCode = code;
        IsSendRequested = true;
    }

    /// <summary>
    /// The text code has been sent to DSF, see GCodeBuffer::SentToSbc (GCodeBuffer.h:447-452)
    /// </summary>
    public void SentToSbc()
    {
        IsSendRequested = false;
        IsExecutingOnSbc = true;
    }
    #endregion

    /// <summary>
    /// Whether this is one of the job file channels
    /// </summary>
    public bool IsFileChannel => Channel is CodeChannel.File or CodeChannel.File2;

    /// <summary>
    /// Get the original machine state before anything was pushed
    /// </summary>
    public FakeMachineState OriginalMachineState
    {
        get
        {
            FakeMachineState ms = MachineState;
            while (ms.Previous is not null)
            {
                ms = ms.Previous;
            }
            return ms;
        }
    }

    /// <summary>
    /// Frame holding the local variables, see GCodeBuffer::GetVariables
    /// </summary>
    public FakeMachineState VariablesFrame
    {
        get
        {
            FakeMachineState ms = MachineState;
            while (ms.LocalPush && ms.Previous is not null)
            {
                ms = ms.Previous;
            }
            return ms;
        }
    }

    /// <summary>
    /// Frame of the file being executed, see GCodeBuffer::CurrentFileMachineState
    /// </summary>
    public FakeMachineState CurrentFileMachineState => VariablesFrame;

    /// <summary>
    /// Get the response message type, see GCodeBuffer::GetResponseMessageType and the GCodeBuffer instances created in GCodes::GCodes
    /// </summary>
    public MessageTypeFlags ResponseMessageType
    {
        get
        {
            if (MachineState.LastCodeFromSbc)
            {
                // The epoch of the code goes into the free bits 18-23 and 26, which WriteCodeReply moves into the header (CE-11). It is the stamp of the
                // latest frame
                uint epochBits = (CodeEpoch is byte epoch) ? ((uint)epoch << FakeTag.TypeEpochShift) | FakeTag.TypeEpochValid : 0;
                return (MessageTypeFlags)((1u << (int)Channel) | epochBits) | MessageTypeFlags.BinaryCodeReplyFlag;
            }
            return Channel switch
            {
                CodeChannel.HTTP => MessageTypeFlags.HttpMessage,
                CodeChannel.Telnet => MessageTypeFlags.TelnetMessage,
                CodeChannel.USB => MessageTypeFlags.UsbMessage,
                CodeChannel.USB2 => MessageTypeFlags.Usb2Message,
                CodeChannel.Aux => MessageTypeFlags.AuxMessage,
                CodeChannel.Aux2 => MessageTypeFlags.Aux2Message,
                CodeChannel.LCD => MessageTypeFlags.LcdMessage,
                _ => MessageTypeFlags.GenericMessage
            };
        }
    }

    /// <summary>
    /// Whether a file is being executed, see GCodeBuffer::IsDoingFile
    /// </summary>
    public bool IsDoingFile => MachineState.DoingFile || IsMacroRequestPending || IsMacroFileClosed;

    /// <summary>
    /// Whether a macro file is being executed, see GCodeBuffer::IsDoingFileMacro
    /// </summary>
    /// <param name="unlessClosed">Whether to ignore a file that has been closed internally</param>
    /// <returns>Whether a macro file is being executed</returns>
    public bool IsDoingFileMacro(bool unlessClosed = false) => MachineState.DoingFileMacro || IsMacroRequestPending || (IsMacroFileClosed && !unlessClosed);

    /// <summary>
    /// Whether the current file has finished, see GCodeBuffer::IsFileFinished
    /// </summary>
    public bool IsFileFinished => MachineState.FileFinished;

    /// <summary>
    /// Store a binary code from DSF, see GCodeBuffer::PutBinary
    /// </summary>
    /// <param name="code">Code to execute</param>
    public void PutBinary(FakeCode code)
    {
        MachineState.LastCodeFromSbc = true;
        HasJustStartedMacro = false;
        IsCodeReplySurplus = false;     // the dropped code has finished, or this code belongs to a macro that the dropped code has started since
        MachineState.CodeEpoch = code.Stamp;    // FillBuffer carries the stamp of the ring over to the latest frame (CE-9)
        MachineState.IsCodeOfEndedConnection = false;
        CurrentCode = code;
        IsExecuting = true;             // FillBuffer decodes the code, which leaves it executing (BinaryParser.cpp:184)
        HasReturnedNotFinished = false;

        // The header of the code stays in the buffer until the next code, so its file position is that of the last code fetched (BinaryParser::Put and
        // BinaryParser::GetFilePosition, BinaryParser.cpp:33-75, :788-791 at RRF 00da63feb; DSF sets HasFilePosition for a code with a position,
        // Writer.cs:118-121)
        _isBinary = _hasBinaryHeader = true;
        _binaryFilePosition = code.FilePosition;
    }

    #region Print file positions
    /// <summary>
    /// Whether the code in the buffer is binary (isBinaryBuffer, GCodeBuffer.h:440): set by PutBinary, cleared by a text code (GCodeBuffer.cpp:299, :406,
    /// :417)
    /// </summary>
    private bool _isBinary;

    /// <summary>
    /// Whether the binary parser has a header (BinaryParser::bufferLength != 0). Neither Init nor SetFinished clears it (BinaryParser.cpp:24-29)
    /// </summary>
    private bool _hasBinaryHeader;

    /// <summary>
    /// File position in the header of the last binary code, null if it has none
    /// </summary>
    private long? _binaryFilePosition;

    /// <summary>
    /// File position of the parser in use, see PARSER_OPERATION(GetFilePosition()) (GCodeBuffer.cpp:28): the binary parser returns the position in its
    /// header (BinaryParser.cpp:788-791), the string parser always returns noFilePosition in SBC mode (StringParser.cpp:1263-1283)
    /// </summary>
    /// <returns>File position or null for noFilePosition</returns>
    private long? GetParserFilePosition() => (_isBinary && _hasBinaryHeader) ? _binaryFilePosition : null;

    /// <summary>
    /// Position of the print file when the job file started a macro from its base level, null for noFilePosition (printFilePositionAtMacroStart,
    /// GCodeBuffer.cpp:105 sets it to 0 at start)
    /// </summary>
    public long? PrintFilePositionAtMacroStart { get; private set; } = 0;

    /// <summary>
    /// Get the position of the code being executed in the job file, see GCodeBuffer::GetJobFilePosition (GCodeBuffer.cpp:1441-1444)
    /// </summary>
    /// <returns>File position or null for noFilePosition</returns>
    public long? GetJobFilePosition() => (IsFileChannel && !IsDoingFileMacro()) ? GetParserFilePosition() : null;

    /// <summary>
    /// Get the position in the print file, the one before the macro while a macro runs, see GCodeBuffer::GetPrintingFilePosition in SBC mode
    /// (GCodeBuffer.cpp:1448-1471)
    /// </summary>
    /// <returns>File position or null for noFilePosition</returns>
    public long? GetPrintingFilePosition() => IsDoingFileMacro() ? PrintFilePositionAtMacroStart : GetJobFilePosition();

    /// <summary>
    /// Remember the position of the job file before it starts a macro, see GCodeBuffer::SavePrintingFilePosition (GCodeBuffer.cpp:1473-1476)
    /// </summary>
    public void SavePrintingFilePosition() => PrintFilePositionAtMacroStart = GetParserFilePosition();

    /// <summary>
    /// Set the file position that a pause reports until DSF sends the next code, see GCodeBuffer::SetSbcJobFilePosition (GCodeBuffer.cpp:1599-1610 at
    /// RRF 2943dcaab, from upstream 98f07e791). It changes the header of the binary parser only (BinaryParser::SetFilePosition, BinaryParser.cpp:793-807)
    /// </summary>
    /// <param name="position">File position or null for noFilePosition</param>
    public void SetSbcJobFilePosition(long? position)
    {
        if (_isBinary && _hasBinaryHeader)
        {
            _binaryFilePosition = position;
        }
    }

    /// <summary>
    /// Drop the code in the buffer because DSF replays the print file from a position, see GCodeBuffer::RestartFrom in SBC mode (GCodeBuffer.cpp:1584-1597
    /// at RRF 2943dcaab, from upstream 98f07e791): a pause before the first code from there arrives reports this position again
    /// </summary>
    /// <param name="position">File position or null for noFilePosition</param>
    public void RestartFrom(long? position)
    {
        SetSbcJobFilePosition(position);
        Init();
    }

    /// <summary>
    /// Mark the frames that run the print file as finished, see GCodeBuffer::SetPrintFinished (GCodeBuffer.cpp:1312-1328)
    /// </summary>
    public void SetPrintFinished()
    {
        int printFileId = OriginalMachineState.FileId;
        if (printFileId != 0)
        {
            for (FakeMachineState? ms = MachineState; ms is not null; ms = ms.Previous)
            {
                if (ms.FileId == printFileId)
                {
                    ms.FileFinished = true;
                }
            }
        }
        PrintFilePositionAtMacroStart = null;
    }

    /// <summary>
    /// Close the print file on every frame that runs it, see GCodeBuffer::ClosePrintFile in SBC mode (GCodeBuffer.cpp:1240-1257)
    /// </summary>
    public void ClosePrintFile()
    {
        int printFileId = OriginalMachineState.FileId;
        if (printFileId != 0)
        {
            for (FakeMachineState? ms = MachineState; ms is not null; ms = ms.Previous)
            {
                if (ms.FileId == printFileId)
                {
                    ms.FileId = 0;
                    ms.FileName = null;
                }
            }
        }
    }
    #endregion

    /// <summary>
    /// Put a text code into the buffer, see GCodeBuffer::PutAndDecode. A text code clears lastCodeFromSbc (GCodeBuffer.cpp:412-420)
    /// </summary>
    /// <param name="code">Code to execute</param>
    public void PutText(FakeCode code)
    {
        MachineState.LastCodeFromSbc = false;
        _isBinary = false;
        CurrentCode = code;
        IsExecuting = HasReturnedNotFinished = false;
    }

    /// <summary>
    /// Drop the code in the buffer, see GCodeBuffer::Init (GCodeBuffer.cpp:157-168): sendToSbc is cleared and both parsers start again, which ends an
    /// executing code without a reply. The file position of the binary parser stays (BinaryParser::Init, BinaryParser.cpp:24-29)
    /// </summary>
    public void Init()
    {
        CurrentCode = null;
        IsExecuting = HasReturnedNotFinished = false;
        SbcCode = null;
        IsSendRequested = IsExecutingOnSbc = false;
    }

    /// <summary>
    /// Mark the current code as (not) finished, see GCodeBuffer::SetFinished
    /// </summary>
    /// <param name="finished">Whether the code has finished</param>
    public void SetFinished(bool finished)
    {
        if (finished)
        {
            // This ends a text code passed on to DSF as well (sendToSbc = false and the parser's SetFinished, GCodeBuffer.cpp:1043-1057 at RRF 00da63feb)
            CurrentCode = null;
            IsExecuting = HasReturnedNotFinished = false;
            SbcCode = null;
            IsSendRequested = IsExecutingOnSbc = false;
        }
        else
        {
            IsExecuting = HasReturnedNotFinished = true;
        }
    }

    /// <summary>
    /// Largest stack depth this buffer has had, i.e. the most frames above the base frame after a push (GCodeBuffer::GetStackDepth, GCodeBuffer.cpp:1128-1136
    /// at RRF 00da63feb). RRF does not record it; tests read it to see how close a macro chain came to <see cref="MaxStackDepth"/>
    /// </summary>
    public int MaxStackDepthReached { get; private set; }

    /// <summary>
    /// Push a new frame, see GCodeBuffer::PushState
    /// </summary>
    /// <param name="withinSameFile">Whether this is a local push</param>
    /// <returns>Whether the frame could be pushed</returns>
    public bool PushState(bool withinSameFile)
    {
        int depth = 0;
        for (FakeMachineState ms = MachineState; ms.Previous is not null; ms = ms.Previous)
        {
            depth++;
        }
        if (depth >= MaxStackDepth)
        {
            return false;
        }

        MaxStackDepthReached = Math.Max(MaxStackDepthReached, depth + 1);
        MachineState = new FakeMachineState(MachineState, withinSameFile);
        if (!withinSameFile)
        {
            MachineState.InvokingCode = CurrentCode;
        }
        return true;
    }

    /// <summary>
    /// Pop the current frame, see GCodeBuffer::PopState
    /// </summary>
    /// <param name="withinSameFile">Whether only a local frame is popped</param>
    /// <returns>Whether a frame could be popped</returns>
    public bool PopState(bool withinSameFile)
    {
        bool poppedFileState;
        do
        {
            FakeMachineState ms = MachineState;
            if (ms.Previous is null)
            {
                ms.MessageAcknowledged = false;
                ms.WaitingForAcknowledgement = false;
                return false;
            }

            poppedFileState = !ms.LocalPush;
            MachineState = ms.Previous;
        }
        while (!withinSameFile && !poppedFileState);
        return true;
    }

    /// <summary>
    /// Abort the files being executed and flag the abort for DSF, see GCodeBuffer::AbortFile
    /// </summary>
    /// <param name="abortAll">Whether all files are aborted or only the last one</param>
    /// <param name="clearsJustStartedMacro">Whether the RRF of the model clears macroJustStarted here: a macro that has just been started and has had
    /// no code yet is closed as well, so the next reply of the code below it is no push message (RRF 67e3c69f0, GCodeBuffer.cpp:1198). Firmware without
    /// that fix leaves the flag set</param>
    /// <param name="jobCancelled">Whether the user has cancelled the job</param>
    public void AbortFile(bool abortAll, bool clearsJustStartedMacro, bool jobCancelled = false)
    {
        if (MachineState.DoingFile)
        {
            do
            {
                if (MachineState.DoingFile)
                {
                    MachineState.CloseFile();
                }
            }
            while (PopState(false) && abortAll);

            IsAbortRequested = true;
            IsAbortAllRequested = abortAll;
            IsJobCancelled = jobCancelled;
            if (clearsJustStartedMacro)
            {
                HasJustStartedMacro = false;
            }
        }
    }

    /// <summary>
    /// Flag the current macro file as finished, see GCodeBuffer::SetFileFinished
    /// </summary>
    public void SetFileFinished()
    {
        int macroFileId = 0, printFileId = OriginalMachineState.FileId;
        for (FakeMachineState? ms = MachineState; ms is not null; ms = ms.Previous)
        {
            if (macroFileId == 0 && ms.FileId != 0 && ms.FileId != printFileId && !ms.FileFinished)
            {
                macroFileId = ms.FileId;
            }

            if (macroFileId != 0)
            {
                if (ms.FileId == macroFileId)
                {
                    ms.FileFinished = true;
                }
                else
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Request a macro file from DSF, see GCodeBuffer::RequestMacroFile. Unlike RRF this does not block,
    /// the caller must check <see cref="IsWaitingForMacro"/> and continue once the request has been resolved
    /// </summary>
    /// <param name="fileName">Macro file to request</param>
    /// <param name="fromCode">Whether the macro is started by a code</param>
    /// <returns>True if the request blocks until DSF has answered it</returns>
    public bool RequestMacroFile(string fileName, bool fromCode)
    {
        HasJustStartedMacro = MacroFileError = IsMacroEmpty = false;
        MachineState.MacroStartedByCode = fromCode;
        RequestedMacroFile = fileName;

        // There is no need to block the main task if daemon.g is requested
        if (Channel != CodeChannel.Daemon || MachineState.DoingFileMacro)
        {
            IsWaitingForMacro = true;
            return true;
        }
        HasJustStartedMacro = true;
        return false;
    }

    /// <summary>
    /// Finish a macro request that has been resolved, see the end of GCodeBuffer::RequestMacroFile
    /// </summary>
    /// <returns>Whether the macro file could be started</returns>
    public bool FinishMacroRequest()
    {
        if (!MacroFileError)
        {
            HasJustStartedMacro = true;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Resolve the request for a macro file, see GCodeBuffer::ResolveMacroRequest
    /// </summary>
    /// <param name="hadError">Whether the macro could not be started</param>
    /// <param name="isEmpty">Whether the macro file is empty</param>
    public void ResolveMacroRequest(bool hadError, bool isEmpty)
    {
        MacroFileError = hadError;
        IsMacroEmpty = !hadError && isEmpty;
        IsWaitingForMacro = false;
    }

    /// <summary>
    /// Start a new file on the current frame, see GCodeBuffer::StartNewFile
    /// </summary>
    /// <param name="fileName">File name</param>
    public void StartNewFile(string fileName)
    {
        MachineState.FileName = fileName;
        MachineState.SetFileExecuting();
    }

    /// <summary>
    /// The current macro file has been closed by RRF and DSF needs to be told, see GCodeBuffer::MacroFileClosed
    /// </summary>
    public void MacroFileClosed()
    {
        MachineState.CloseFile();
        HasJustStartedMacro = false;
        IsMacroFileClosed = true;

        // The file position of the last code is no longer valid, so it is reset (GCodeBuffer.cpp:1391-1396 at RRF 00da63feb, BinaryParser::SetFilePosition
        // changes a header only, BinaryParser.cpp:793-807)
        if (_isBinary && _hasBinaryHeader)
        {
            _binaryFilePosition = (IsFileChannel && OriginalMachineState.DoingFile) ? PrintFilePositionAtMacroStart : null;
        }
    }

    /// <summary>
    /// Wait for a message box to be acknowledged, see GCodeBuffer::WaitForAcknowledgement
    /// </summary>
    /// <param name="seq">Sequence number of the message box</param>
    public void WaitForAcknowledgement(uint seq)
    {
        MachineState.MessageBoxSeq = seq;
        MachineState.WaitingForAcknowledgement = true;
        IsMessagePromptPending = true;
    }

    /// <summary>
    /// A message box has been acknowledged, see GCodeBuffer::MessageAcknowledged (GCodeBuffer.cpp:1405-1424 at RRF 00da63feb)
    /// </summary>
    /// <param name="cancelled">Whether the message box was cancelled</param>
    /// <param name="shouldAbort">Whether the macro is supposed to be aborted on cancellation</param>
    /// <param name="seq">Sequence number of the message box or 0</param>
    /// <param name="result">Value for the named constant input: R of M292, the default of a box that timed out, or null</param>
    public void MessageAcknowledged(bool cancelled, bool shouldAbort, uint seq, object? result)
    {
        for (FakeMachineState? ms = MachineState; ms is not null; ms = ms.Previous)
        {
            if (ms.WaitingForAcknowledgement && (seq == ms.MessageBoxSeq || seq == 0 || ms.MessageBoxSeq == 0))
            {
                ms.WaitingForAcknowledgement = false;
                ms.MessageAcknowledged = true;
                ms.MessageShouldAbort = cancelled && shouldAbort;
                M291Result = result;
                if (cancelled)
                {
                    LastResult = CodeResult.M291Cancelled;
                }
                IsMessageAcknowledged = !(cancelled && shouldAbort) || !ms.DoingFile;
            }
        }
    }

    /// <summary>
    /// Reset this buffer after a firmware reset
    /// </summary>
    public void Reset()
    {
        MachineState = new FakeMachineState();
        CurrentCode = null;
        IsExecuting = HasReturnedNotFinished = false;
        PendingMacroCall = null;
        LastResult = CodeResult.Ok;
        M291Result = null;
        IsWaitingForMacro = HasJustStartedMacro = MacroFileError = IsMacroEmpty = IsMacroFileClosed = false;
        IsAbortRequested = IsAbortAllRequested = IsJobCancelled = IsMessagePromptPending = IsMessageAcknowledged = IsInvalidated = IsInvalidationPending = IsCodeReplySurplus = false;
        IsAbortRecorded = IsConnectionEndRecorded = false;
        ResetChannelEpoch(false);
        RequestedMacroFile = null;
        SbcCode = null;
        IsSendRequested = IsExecutingOnSbc = false;
        _isBinary = _hasBinaryHeader = false;
        _binaryFilePosition = null;
        PrintFilePositionAtMacroStart = 0;
    }

    /// <summary>
    /// Get the variables of the current file frame
    /// </summary>
    /// <returns>Local variables</returns>
    public Dictionary<string, object?> GetVariables() => VariablesFrame.Variables;
}
