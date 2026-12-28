using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer;
using DuetControlServer.Link.Adapter;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using DuetControlServer.Link.Protocol.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using FirmwareRequest = DuetControlServer.Link.Protocol.FirmwareRequests.Request;
using SbcRequest = DuetControlServer.Link.Protocol.SbcRequests.Request;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Link adapter that emulates RepRapFirmware's side of the SBC protocol, so the real LinkService and the DCS code pipelines can run in-process.
/// <para>
/// Transfer model: Write* calls queue requests for the next transfer. <see cref="PerformFullTransfer"/> delivers the packets that the
/// emulated RRF wrote after the previous transfer, then lets the emulated SBC task process the new requests and write the packets for
/// the next transfer (SbcInterface::ExchangeData), and finally runs the emulated main task (GCodes::Spin), whose replies go out after
/// the following transfer. This is the order in which RRF handles a transfer, so replies, macro requests and abort requests reach DSF
/// in the same order and with the same latency as on real hardware with one interleaving of the two RRF tasks.
/// </para>
/// <para>
/// Ground truth is RRF 3.7.0+1.mp.5 (Meltingplot fork, 03a87245b): src/SBC/SbcInterface.cpp, src/GCodes/GCodes*.cpp and
/// src/GCodes/GCodeBuffer/GCodeBuffer.cpp. Packets are passed as objects, there is no binary encoding and the transfer buffer size is not limited
/// </para>
/// <para>
/// Channel aborts follow <see cref="Model"/>: the InvalidateChannel handler of fork RRF 0dccb9efe (<see cref="FakeRrfModel.V7"/>), the record by the SBC
/// task and the apply by the main task of design/sbc-link-v8-requirements.md (<see cref="FakeRrfModel.RecordApply"/>), or that plus the channel epoch
/// (<see cref="FakeRrfModel.Epoch"/>, the default), whose tags travel in the header field resendPacketId (<see cref="FakePacket.Tag"/>). The fake
/// has one loop for both RRF tasks, so the record happens while the SBC task reads the requests of a transfer and the apply at the start of the main
/// task's spin that follows; <see cref="ApplyDelay"/> puts transfers in between
/// </para>
/// <para>
/// Emulated: code buffer and buffer updates, code replies with RRF's flags, macro requests (M98, system macros), pending triggers and their
/// macros (GCodes::CheckTriggers, see <see cref="FireTrigger"/>), macro completion and M99 aborts, message boxes (M291/M292 with their queue, state.messageBox and input, see FakeGCodesMessageBox.cs), M409, the result variables of M260/M261, expression evaluation, local and global variables,
/// movement locks, channel invalidation, emergency stop, reset, resend requests, the mutex hand-over between RRF's SBC and main tasks
/// while a code waits for a macro, text codes that RRF passes on to DSF (DoCode, see <see cref="PassCodeToSbc"/>), RRF's own abort of all files
/// (see <see cref="AbortAllFiles"/>) and main firmware updates through the SBC IAP program (FakeFirmwareIap.cs).
/// </para>
/// <para>
/// Also emulated, based on RRF 00da63feb (FakeGCodesPrinting.cs, FakeFirmwarePrinting.cs): events (M957, <see cref="RaiseEvent"/>) with their macros
/// on the Autopause channel and their default actions, the CheckFileExists and DeleteFileOrDirectory requests that they and the end of a print need,
/// and with <see cref="EmulatePrinting"/> the print codes M0, M1, M2, M23, M24, M25, M25.1, M26, M32, M37 P, M226 and M601: pause.g and resume.g only
/// when all axes are homed, deferred pauses while the print file runs a macro, the pausing and resuming states, PrintPaused with the file positions and
/// the reason, PrintStopped, the end of a print (resurrect.g, stop.g), cancelling a paused or held print (cancel.g or stop.g), simulating a file and
/// the print states of state.status. The pause positions and the M25 reason of upstream 98f07e791 (in the RRF fork from 2943dcaab) are followed: the
/// job file position at the start of a print and after an asynchronous pause, and M25 in the print file pausing with reason gcode.
/// Not emulated: file requests other than those, motion and positions (the pause coordinates come from move.axes[].userPosition), heaters, M600, the
/// resume file (SaveResumeInfo), restartable macros, a forked File2 stream (M606), the simulation modes of M37 S, the voltage monitor, timeouts, the
/// binary protocol and its transfer buffer limits. Codes without a test handler succeed with an empty reply
/// </para>
/// </summary>
public sealed partial class FakeFirmware : ILinkAdapter
{
    /// <summary>
    /// Size of RRF's code buffer, see SbcCodeBufferSize in SbcMessageFormats.h
    /// </summary>
    private const int SbcCodeBufferSize = 4096;

    /// <summary>
    /// Delay of a transfer when nothing is going on. RRF waits up to SbcTransferDelay (25ms) then, the fake uses its burst mode delay to keep tests fast
    /// </summary>
    private static readonly TimeSpan IdleTransferDelay = TimeSpan.FromMilliseconds(2);

    /// <summary>
    /// Requests that SPI.cs still writes while a packet of the same type is being resent
    /// </summary>
    private static readonly HashSet<SbcRequest> RequestsWithoutResendCheck = [SbcRequest.EmergencyStop, SbcRequest.Reset, SbcRequest.LockAllMovementSystemsAndWaitForStandstill, SbcRequest.SetLastCodeResult, SbcRequest.ObjectModelKeyChanged];

    /// <summary>
    /// Lock around the emulated firmware. ILinkAdapter calls come from the LinkService thread, test calls from other threads
    /// </summary>
    private readonly object _lock = new();

    /// <summary>
    /// Maximum size of a binary code
    /// </summary>
    private readonly int _maxCodeLength;

    /// <summary>
    /// Emulated main task
    /// </summary>
    private readonly FakeGCodes _gcodes;

    /// <summary>
    /// Create a fake firmware with default settings
    /// </summary>
    public FakeFirmware() : this(Options.Create(new Settings())) { }

    /// <summary>
    /// Create a fake firmware
    /// </summary>
    /// <param name="settings">DCS settings</param>
    public FakeFirmware(IOptions<Settings> settings)
    {
        _maxCodeLength = settings.Value.MaxCodeBufferSize;
        _gcodes = new FakeGCodes(this);
    }

    #region Test API
    /// <summary>
    /// Logger for the packets exchanged with DSF (debug level)
    /// </summary>
    public ILogger Logger { get; set; } = NullLogger.Instance;

    /// <summary>
    /// RRF that the fake models. Set it before DSF connects
    /// </summary>
    public FakeRrfModel Model { get; set; } = FakeRrfModel.Epoch;

    /// <summary>
    /// Number of transfers that RRF's main task needs after the SBC task recorded a channel abort to reach the top of its next spin, where it applies
    /// the abort (CE-7). The rest of a pass can be long, e.g. while the main task waits for an expansion board (Q38). 0 applies it in the transfer of the record
    /// </summary>
    public int ApplyDelay
    {
        get
        {
            lock (_lock)
            {
                return _applyDelay;
            }
        }
        set
        {
            lock (_lock)
            {
                _applyDelay = value;
            }
        }
    }
    private int _applyDelay;

    /// <summary>
    /// Whether the fork catch code of RRF #46 (codeReplySurplus, GCodeBuffer.h:405) suppresses the replies of a code that DSF dropped at its abort.
    /// It stays until milestone E3 (CE-7), switch it off to model E3. With the channel epoch it acts only on a code whose replies would go out
    /// untagged (<see cref="FakeGCodeBuffer.MarkCodeReplySurplus"/>)
    /// </summary>
    public bool CodeReplySurplus { get; set; } = true;

    /// <summary>
    /// Whether the SBC task has recorded an abort of a channel that the main task has yet to apply
    /// </summary>
    /// <param name="channel">Code channel</param>
    /// <returns>Whether the abort is recorded but not applied</returns>
    public bool IsAbortRecorded(CodeChannel channel)
    {
        lock (_lock)
        {
            return _gcodes[channel].IsAbortRecorded;
        }
    }

    /// <summary>
    /// Longest time from the record of a channel abort to its apply, in transfers (CE-20 counts it in ms)
    /// </summary>
    public int MaxRecordToApply
    {
        get
        {
            lock (_lock)
            {
                return _gcodes.MaxRecordToApply;
            }
        }
    }

    /// <summary>
    /// Channel that holds the movement lock, or null if none does
    /// </summary>
    public CodeChannel? MovementLockOwner
    {
        get
        {
            lock (_lock)
            {
                return _gcodes.MovementLockOwner?.Channel;
            }
        }
    }

    /// <summary>
    /// Emulate a lost connection to the SBC that RRF notices while it keeps running, see the connection loss in SbcInterface::TaskLoop
    /// (SbcInterface.cpp:194-229 at 4d687cec0): RRF is no longer connected (isConnected), ends the connection (EndConnection, :282-298: emergency stop
    /// and InvalidateResources) and lets the main task run before it processes new data. The main task spins once here, without a connection, so a
    /// macro that it requests now fails at once (RequestMacroFile, GCodeBuffer.cpp:1298-1302). The next transfer connects again. DSF sees the
    /// connection reset
    /// </summary>
    public void SimulateConnectionLoss()
    {
        lock (_lock)
        {
            _connected = false;
            EndConnection();
            _gcodes.Spin();
            _hadReset = true;
        }
    }

    /// <summary>
    /// Emulate that DSF ends the connection while RRF keeps running and notices nothing, e.g. when the link stalls for longer than DSF waits but not as
    /// long as RRF waits (SbcConnectionTimeout). DSF sees the connection reset and starts a new connection, whose first packet carries the first marker
    /// </summary>
    public void SimulateDsfConnectionEnd()
    {
        lock (_lock)
        {
            _hadReset = true;
        }
    }

    /// <summary>
    /// Whether RRF counts the SBC as connected (SbcInterface::isConnected): false after it noticed a lost connection, true again when the next transfer
    /// completes (SbcInterface.cpp:194-196, :248-253). The first marker of a new connection that RRF still runs does not change it
    /// </summary>
    internal bool IsConnected
    {
        get
        {
            lock (_lock)
            {
                return _connected;
            }
        }
    }
    private bool _connected = true;

    /// <summary>
    /// <see cref="IsConnected"/> for the emulated main task, which runs with the firmware locked
    /// </summary>
    internal bool IsConnectedForMainTask => _connected;

    /// <summary>
    /// Emulate that the SBC task reads DSF's first marker on the connection that it still runs while the main task is in the middle of a code, e.g. from
    /// the handler of that code: the SBC task records the end of the connection at once, before the code replies and before the main task applies it
    /// at its next spin. Then the SBC task handles the packet as the first one of the new connection
    /// </summary>
    internal void SimulateFirstMarkerWhileTheMainTaskRuns()
    {
        lock (_lock)
        {
            ReadFirstMarker();
            _sbcPacketRead = true;
        }
    }

    /// <summary>
    /// Act on DSF's first marker (SbcInterface.cpp:333-357 at 4d687cec0): end the connection as a lost one if a packet of it has been read already (owner
    /// decision D-B of 2026-11-10), then start every channel at epoch 0. Every channel starts at epoch 0, which DSF's epochs are at that event, not
    /// unknown as CE-4 said: then RRF tags the packets of a channel before DSF has sent anything on it (Q34). An InvalidateChannel with the marker then
    /// moves its channel on as usual. The stamps are left alone: none is valid at boot, and after a loss InvalidateResources has recorded the end of
    /// the connection
    /// </summary>
    private void ReadFirstMarker()
    {
        if (_sbcPacketRead)
        {
            EndConnection();
        }
        foreach (FakeGCodeBuffer buffer in _gcodes.Buffers)
        {
            buffer.ResetChannelEpoch(true);
        }
    }

    /// <summary>
    /// End the connection as lost, see SbcInterface::EndConnection (SbcInterface.cpp:282-298): emergency stop and InvalidateResources. The disconnect
    /// counter and the wait for the main task are not modelled
    /// </summary>
    private void EndConnection()
    {
        _repRapStopped = true;
        _gcodes.RequestEmergencyStop();
        InvalidateResources();
    }

    /// <summary>
    /// Object model of the fake firmware. Changes are reported to DSF via the sequence numbers
    /// </summary>
    public FakeObjectModel ObjectModel { get; } = new();

    /// <summary>
    /// Capabilities of the link the firmware offers in limits.sbcLinkCapabilities, or null for RRF without them
    /// </summary>
    public LinkCapabilities? OfferedLinkCapabilities
    {
        get => _offeredLinkCapabilities;
        set
        {
            _offeredLinkCapabilities = value;
            if (value is not null)
            {
                ObjectModel.Set("limits.sbcLinkCapabilities", JsonValue.Create((uint)value.Value));
                SetActiveLinkCapabilities(LinkCapabilities.None);
            }
        }
    }
    private LinkCapabilities? _offeredLinkCapabilities;

    /// <summary>
    /// Capabilities of the link that are active for the current connection
    /// </summary>
    public LinkCapabilities ActiveLinkCapabilities { get; private set; }

    /// <summary>
    /// Activation requests the firmware received
    /// </summary>
    public List<LinkCapabilities> LinkCapabilityRequests { get; } = [];

    private void SetActiveLinkCapabilities(LinkCapabilities capabilities)
    {
        ActiveLinkCapabilities = capabilities;
        if (_offeredLinkCapabilities is not null)
        {
            ObjectModel.Set("state.sbcLinkCapabilities", JsonValue.Create((uint)capabilities));
        }
    }

    /// <summary>
    /// Handlers for specific commands
    /// </summary>
    private readonly Dictionary<string, Func<FakeCode, FakeReply?>> _codeHandlers = [];

    /// <summary>
    /// Handler for all codes
    /// </summary>
    private Func<FakeCode, FakeReply?>? _anyCodeHandler;

    /// <summary>
    /// Register a handler for a command. It is called on the LinkService thread with the firmware locked, so it must not block.
    /// Return null to fall back to the emulated RRF behaviour, or <see cref="FakeReply.NotFinished"/> to be called again on the next spin
    /// </summary>
    /// <param name="command">Command without parameters, e.g. "G4" or "M581.1"</param>
    /// <param name="handler">Handler</param>
    public void OnCode(string command, Func<FakeCode, FakeReply?> handler)
    {
        lock (_lock)
        {
            _codeHandlers[command] = handler;
        }
    }

    /// <summary>
    /// Register a handler that is called for every code without a command handler, see <see cref="OnCode"/>
    /// </summary>
    /// <param name="handler">Handler</param>
    public void OnAnyCode(Func<FakeCode, FakeReply?> handler)
    {
        lock (_lock)
        {
            _anyCodeHandler = handler;
        }
    }

    /// <summary>
    /// Ask DSF to run a macro file as RRF does for config.g and trigger macros (DoFileMacro with AsyncSystemMacroCode).
    /// The request is started on the next spin of the main task once the channel is idle
    /// </summary>
    /// <param name="channel">Channel to run the macro on, e.g. Trigger</param>
    /// <param name="fileName">Macro file name as RRF requests it, e.g. "trigger5.g"</param>
    /// <param name="reportMissing">Whether RRF reports a missing file (true for trigger macros, false for config.g)</param>
    public void RequestMacro(CodeChannel channel, string fileName, bool reportMissing = false)
    {
        lock (_lock)
        {
            _gcodes.QueueMacroRequest(channel, fileName, reportMissing);
        }
    }

    /// <summary>
    /// Let a trigger fire as if its input had changed or its expression had become true and its enable condition was met
    /// (TriggerItem::Check). RRF marks the trigger as pending and the main task asks DSF for sys/triggerN.g on the trigger channel once that
    /// channel is free, the lowest pending trigger first. A trigger that fires again before its macro has been requested runs only once
    /// (GCodes::CheckTriggers, GCodes.cpp:981-1062)
    /// </summary>
    /// <param name="number">Trigger number from 2 up. Trigger 0 (emergency stop) and trigger 1 (pause) are not emulated</param>
    public void FireTrigger(int number)
    {
        lock (_lock)
        {
            _gcodes.SetTriggerPending(number);
        }
    }

    /// <summary>
    /// Let a channel pass a text code on to DSF, as RRF does for a code from PanelDue, USB or a trigger action that it cannot run itself
    /// (default case of GCodes::HandleMcode, GCodes2.cpp:600-606). The main task takes the code once the channel is idle, and the SBC task writes it
    /// as DoCode (SbcInterface.cpp:1613-1634). The channel stays busy until DSF sends a message to that channel alone, which is the result
    /// (SbcInterface.cpp:774-793)
    /// </summary>
    /// <param name="channel">Channel of the code</param>
    /// <param name="code">Text of the code</param>
    public void PassCodeToSbc(CodeChannel channel, string code)
    {
        lock (_lock)
        {
            _gcodes.QueueSbcCode(channel, code);
        }
    }

    /// <summary>
    /// Let the main task abort all files of a channel on its next spin, as GCodes::AbortPrint does after an error of the state machine
    /// (GCodes.cpp:3623-3640). The SBC task tells DSF with AbortFile(all) (SbcInterface.cpp:1541-1577). A channel without a file is left alone,
    /// see GCodeBuffer::AbortFile
    /// </summary>
    /// <param name="channel">Code channel</param>
    public void AbortAllFiles(CodeChannel channel)
    {
        lock (_lock)
        {
            _gcodes.QueueAbortAllFiles(channel);
        }
    }

    /// <summary>
    /// Get the messages DSF sent to the firmware, e.g. the results of the text codes RRF passed on
    /// </summary>
    /// <returns>Messages in order</returns>
    public IReadOnlyList<FakeSbcRequest> GetReceivedMessages()
    {
        lock (_lock)
        {
            return [.. _receivedMessages];
        }
    }

    /// <summary>
    /// Get the text codes that RRF passed on to DSF and that a message of DSF finished, with the text of that message
    /// </summary>
    /// <returns>Finished codes and the results that finished them, in order</returns>
    public IReadOnlyList<(string Code, string Result)> GetFinishedSbcCodes()
    {
        lock (_lock)
        {
            return [.. _finishedSbcCodes];
        }
    }

    /// <summary>
    /// Bitmap of the triggers that have fired and whose macros have not been requested yet (GCodes::triggersPending)
    /// </summary>
    public uint TriggersPending
    {
        get
        {
            lock (_lock)
            {
                return _gcodes.TriggersPending;
            }
        }
    }

    /// <summary>
    /// Send a message to DSF like Platform::Message does in SBC mode
    /// </summary>
    /// <param name="type">Message type flags</param>
    /// <param name="message">Message content</param>
    public void SendMessage(MessageTypeFlags type, string message)
    {
        lock (_lock)
        {
            PlatformMessage(type, message, null);
        }
    }

    /// <summary>
    /// Emulate a restart of RRF (e.g. by its watchdog) while DSF keeps running
    /// </summary>
    public void SimulateReset()
    {
        lock (_lock)
        {
            ResetFirmware();
        }
    }

    /// <summary>
    /// Number of transfers performed so far
    /// </summary>
    public int TransferCount
    {
        get
        {
            lock (_lock)
            {
                return _transferNumber;
            }
        }
    }

    /// <summary>
    /// Let the next attempts of the SBC task to lock the buffer of a channel fail, as when the main task does not release the buffer mutex within
    /// SbcYieldTimeout (SbcInterface.cpp:45, :888-900). RRF then asks DSF to send the request again (:1338-1341). While an M98 waits for its macro,
    /// the main task holds the mutex for the whole spin (GCodes.cpp:590, GCodeBuffer::RequestMacroFile releases only its own level)
    /// </summary>
    /// <param name="channel">Channel of the buffer</param>
    /// <param name="count">Number of attempts that fail</param>
    public void FailBufferLocks(CodeChannel channel, int count)
    {
        lock (_lock)
        {
            _failedBufferLocks[channel] = count;
        }
    }

    /// <summary>
    /// Hold the transfers after the given number of further transfers, so that a test can check what DSF does before its requests reach RRF
    /// </summary>
    /// <param name="transfers">Number of transfers to perform before holding</param>
    public void HoldTransfers(int transfers = 0)
    {
        lock (_lock)
        {
            _transfersAllowed = transfers;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>
    /// Let held transfers continue
    /// </summary>
    public void ReleaseTransfers()
    {
        lock (_lock)
        {
            _transfersAllowed = null;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>
    /// Whether LinkService waits for a held transfer
    /// </summary>
    public bool IsTransferHeld
    {
        get
        {
            lock (_lock)
            {
                return _transferHeld;
            }
        }
    }

    /// <summary>
    /// Let the main task stop once it has closed the next macro file of a channel, and hold the transfers after the one that tells DSF of the close.
    /// RRF pops a finished macro in one spin of its channel (GCodes.cpp:806-828 at RRF 00da63feb) and goes on with the state of the calling frame in
    /// the next one (:656-659), e.g. the end of a pause sequence (GCodes4.cpp:584-599), and its SBC task can exchange data in between. The fake spins
    /// until no channel can make progress (FakeGCodes.Spin), so it needs this to reach the order in which DSF learns of the close one transfer before
    /// the outcome of that next step. The hold lets a test check what DSF does in between; <see cref="ReleaseTransfers"/> ends it
    /// </summary>
    /// <param name="channel">Channel whose next macro close stops the main task</param>
    public void BreakAfterMacroFileClosed(CodeChannel channel)
    {
        lock (_lock)
        {
            _breakAfterMacroFileClosed = channel;
        }
    }
    private CodeChannel? _breakAfterMacroFileClosed, _holdAfterMacroFileClosed;

    /// <summary>
    /// Check and clear whether the main task stops after it has closed a macro file of the channel (<see cref="BreakAfterMacroFileClosed"/>)
    /// </summary>
    /// <param name="channel">Channel whose macro file has been closed</param>
    /// <returns>Whether the main task stops until the next transfer</returns>
    internal bool TakeBreakAfterMacroFileClosed(CodeChannel channel)
    {
        if (_breakAfterMacroFileClosed == channel)
        {
            _breakAfterMacroFileClosed = null;
            _holdAfterMacroFileClosed = channel;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Keep the replies to object model queries of the given key back until <see cref="ReleaseObjectModelReplies"/> is called, as if RRF took that
    /// long to answer them. LinkService sends only the query at the head of its queue and dequeues it when the reply arrives (LinkService.cs:507-517,
    /// :819-840), so this holds the update cycle of UpdateService that asked for the key, after it has read the live fields
    /// </summary>
    /// <param name="key">Key of the queries to hold, e.g. "global"</param>
    public void HoldObjectModelReplies(string key)
    {
        lock (_lock)
        {
            _holdModelKey = key;
        }
    }

    /// <summary>
    /// Whether the replies to object model queries are held (<see cref="HoldObjectModelReplies"/>), whether or not a query has come in yet
    /// </summary>
    public bool IsHoldingObjectModelReplies
    {
        get
        {
            lock (_lock)
            {
                return _holdModelKey is not null;
            }
        }
    }

    /// <summary>
    /// Number of object model queries whose replies are held
    /// </summary>
    public int HeldObjectModelRequests
    {
        get
        {
            lock (_lock)
            {
                return _heldModelRequests.Count;
            }
        }
    }

    /// <summary>
    /// Stop holding object model replies and answer the held queries from the current model in the next transfer
    /// </summary>
    public void ReleaseObjectModelReplies()
    {
        lock (_lock)
        {
            _holdModelKey = null;
            foreach (FakeSbcRequest request in _heldModelRequests)
            {
                AnswerObjectModelQuery(request);
            }
            _heldModelRequests.Clear();
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>
    /// Get the requests DSF wrote for the next transfer
    /// </summary>
    /// <returns>Requests in order</returns>
    public IReadOnlyList<FakeSbcRequest> GetPendingRequests()
    {
        lock (_lock)
        {
            return [.. _incoming];
        }
    }

    /// <summary>
    /// Get the packets the emulated RRF wrote for the next transfer
    /// </summary>
    /// <returns>Packets in order</returns>
    public IReadOnlyList<FakePacket> GetPendingPackets()
    {
        lock (_lock)
        {
            return [.. _txPackets];
        }
    }

    /// <summary>
    /// Whether a reset has happened that LinkService has not handled yet. It reads the reset via <see cref="HadReset"/> after a transfer and handles it
    /// before the next one (LinkService.Execute: Invalidate cancels every code that DSF holds), so a code started before that transfer may be cancelled
    /// </summary>
    public bool IsResetPending
    {
        get
        {
            lock (_lock)
            {
                return _hadReset || _handlingReset;
            }
        }
    }

    /// <summary>
    /// Whether an emergency stop has been performed since the last reset
    /// </summary>
    public bool IsEmergencyStopped
    {
        get
        {
            lock (_lock)
            {
                return _repRapStopped;
            }
        }
    }

    /// <summary>
    /// Whether RRF is still processing its configuration, which it reports as state.status "starting" (RepRap::GetStatusIndex, RepRap.cpp:1964 of
    /// RRF 3.7). In SBC mode RRF clears it as soon as it has started config.g (RepRap.cpp:623-654). False by default, as after the start of config.g
    /// </summary>
    public bool ProcessingConfig
    {
        get
        {
            lock (_lock)
            {
                return _processingConfig;
            }
        }
        set
        {
            lock (_lock)
            {
                _processingConfig = value;
                UpdateStatus();
            }
        }
    }
    private bool _processingConfig;

    /// <summary>
    /// Get the codes that DSF sent, including those RRF discarded
    /// </summary>
    /// <param name="channel">Optional channel to filter by</param>
    /// <returns>Received codes in order</returns>
    public IReadOnlyList<FakeCode> GetReceivedCodes(CodeChannel? channel = null)
    {
        lock (_lock)
        {
            return [.. _receivedCodes.Where(code => channel is null || code.Channel == channel)];
        }
    }

    /// <summary>
    /// Get the codes that the emulated main task executed
    /// </summary>
    /// <param name="channel">Optional channel to filter by</param>
    /// <returns>Executed codes in order</returns>
    public IReadOnlyList<FakeCode> GetExecutedCodes(CodeChannel? channel = null)
    {
        lock (_lock)
        {
            return [.. _executedCodes.Where(code => channel is null || code.Channel == channel)];
        }
    }

    /// <summary>
    /// Get the codes that RRF discarded because the channel was invalidated
    /// </summary>
    /// <param name="channel">Optional channel to filter by</param>
    /// <returns>Discarded codes in order</returns>
    public IReadOnlyList<FakeCode> GetDiscardedCodes(CodeChannel? channel = null)
    {
        lock (_lock)
        {
            return [.. _discardedCodes.Where(code => channel is null || code.Channel == channel)];
        }
    }

    /// <summary>
    /// Get the packets that have been delivered to DSF
    /// </summary>
    /// <returns>Packets in order</returns>
    public IReadOnlyList<FakePacket> GetSentPackets()
    {
        lock (_lock)
        {
            return [.. _sentPackets];
        }
    }

    /// <summary>
    /// Get the requests that DSF sent
    /// </summary>
    /// <returns>Requests in order</returns>
    public IReadOnlyList<FakeSbcRequest> GetReceivedRequests()
    {
        lock (_lock)
        {
            return [.. _receivedRequests];
        }
    }

    /// <summary>
    /// Get the situations the fake ran into but does not emulate. Tests can check this is empty
    /// </summary>
    /// <returns>Descriptions</returns>
    public IReadOnlyList<string> GetUnemulated()
    {
        lock (_lock)
        {
            return [.. _unemulated];
        }
    }

    /// <summary>
    /// Get a local variable of the current file frame of a channel
    /// </summary>
    /// <param name="channel">Code channel</param>
    /// <param name="name">Name of the variable without var prefix</param>
    /// <param name="value">Value of the variable</param>
    /// <returns>Whether the variable exists</returns>
    public bool TryGetLocalVariable(CodeChannel channel, string name, out object? value)
    {
        lock (_lock)
        {
            return _gcodes[channel].GetVariables().TryGetValue(name, out value);
        }
    }

    /// <summary>
    /// Set a local variable of the current file frame of a channel as a var code of that frame would, e.g. so that a later request of DSF
    /// that creates it is refused with "variable already exists" (SetVariable case of SbcInterface::ExchangeData)
    /// </summary>
    /// <param name="channel">Code channel</param>
    /// <param name="name">Name of the variable without var prefix</param>
    /// <param name="value">Value of the variable</param>
    public void SetLocalVariable(CodeChannel channel, string name, object? value)
    {
        lock (_lock)
        {
            _gcodes[channel].GetVariables()[name] = value;
        }
    }

    /// <summary>
    /// Get the stack depth of a channel
    /// </summary>
    /// <param name="channel">Code channel</param>
    /// <returns>Number of frames above the base frame</returns>
    public int GetStackDepth(CodeChannel channel)
    {
        lock (_lock)
        {
            int depth = 0;
            for (FakeMachineState ms = _gcodes[channel].MachineState; ms.Previous is not null; ms = ms.Previous)
            {
                depth++;
            }
            return depth;
        }
    }

    /// <summary>
    /// Get the largest stack depth a channel has had since the start of the firmware, see <see cref="FakeGCodeBuffer.MaxStackDepthReached"/>. RRF refuses
    /// a push at 10 frames above the base frame (MaxStackDepth, Configuration.h:243; GCodeBuffer::PushState, GCodeBuffer.cpp:1139-1145)
    /// </summary>
    /// <param name="channel">Code channel</param>
    /// <returns>Most frames above the base frame</returns>
    public int GetMaxStackDepth(CodeChannel channel)
    {
        lock (_lock)
        {
            return _gcodes[channel].MaxStackDepthReached;
        }
    }

    /// <summary>
    /// Whether a channel has nothing to do: no file on its stack, no macro request, no code being executed, no state machine step, no message box and
    /// no file abort that DSF has yet to be told about. For the trigger channel this means that the next pending trigger macro can be requested
    /// (GCodes::IsTriggerBusy, GCodes.cpp:423-433)
    /// </summary>
    /// <param name="channel">Code channel</param>
    /// <returns>Whether the channel is idle</returns>
    public bool IsIdle(CodeChannel channel) => GetBusyReasons(channel).Count == 0;

    /// <summary>
    /// Get what keeps a channel from being idle (<see cref="IsIdle"/>), one entry per condition
    /// </summary>
    /// <param name="channel">Code channel</param>
    /// <returns>Reasons, empty if the channel is idle</returns>
    public IReadOnlyList<string> GetBusyReasons(CodeChannel channel)
    {
        lock (_lock)
        {
            FakeGCodeBuffer gb = _gcodes[channel];
            List<string> reasons = [];
            if (gb.MachineState.DoingFile)
            {
                reasons.Add("doing a file");
            }
            if (gb.IsMacroRequestPending)
            {
                reasons.Add($"macro request {gb.RequestedMacroFile} pending");
            }
            if (gb.IsMacroFileClosed)
            {
                reasons.Add("macro file closed, MacroFileClosed not sent yet");
            }
            if (gb.IsWaitingForMacro)
            {
                reasons.Add("waiting for a macro");
            }
            if (gb.PendingMacroCall is not null)
            {
                reasons.Add("macro call pending");
            }
            if (gb.CurrentCode is not null)
            {
                reasons.Add($"executing {gb.CurrentCode}");
            }
            if (gb.MachineState.WaitingForAcknowledgement)
            {
                reasons.Add("waiting for acknowledgement");
            }
            if (gb.IsAbortRequested)
            {
                reasons.Add("file abort requested");
            }
            if (gb.MachineState.Previous is not null)
            {
                reasons.Add($"stack depth {GetStackDepth(channel)}");
            }
            if (gb.SbcCode is not null)
            {
                reasons.Add($"code {gb.SbcCode} executing on the SBC");
            }
            if (gb.IsAbortRecorded)
            {
                reasons.Add("channel abort recorded but not applied");
            }
            if (_gcodes.HasQueuedSbcCode(channel))
            {
                reasons.Add("code for the SBC queued");
            }
            if (gb.MachineState.State != FakeMachineState.MachineStateKind.Normal)
            {
                reasons.Add($"state {gb.MachineState.State}");
            }
            return reasons;
        }
    }

    /// <summary>
    /// Get the code that the emulated main task is executing on a channel
    /// </summary>
    /// <param name="channel">Code channel</param>
    /// <returns>Code being executed or null if there is none</returns>
    public FakeCode? GetCurrentCode(CodeChannel channel)
    {
        lock (_lock)
        {
            return _gcodes[channel].CurrentCode;
        }
    }

    /// <summary>
    /// Whether a tool change is in progress (GCodes::doingToolChange), see <see cref="FakeReply.ToolChange"/>
    /// </summary>
    public bool IsDoingToolChange
    {
        get
        {
            lock (_lock)
            {
                return _gcodes.DoingToolChange;
            }
        }
    }

    /// <summary>
    /// Axes that are homed (GCodes::axesHomed), see <see cref="FakeReply.Home"/>
    /// </summary>
    public IReadOnlyCollection<char> AxesHomed
    {
        get
        {
            lock (_lock)
            {
                return [.. _gcodes.AxesHomed];
            }
        }
    }

    /// <summary>
    /// Number of open message boxes
    /// </summary>
    public int MessageBoxCount
    {
        get
        {
            lock (_lock)
            {
                return _gcodes.MessageBoxes.Count;
            }
        }
    }

    /// <summary>
    /// Open message boxes, the head of the queue first, which RRF reports as state.messageBox (FakeGCodesMessageBox.cs)
    /// </summary>
    /// <returns>Copy of the queue</returns>
    public IReadOnlyList<FakeMessageBox> GetMessageBoxes()
    {
        lock (_lock)
        {
            return [.. _gcodes.MessageBoxes];
        }
    }

    /// <summary>
    /// Wait until a condition is met. The condition is checked after every transfer with the firmware locked
    /// </summary>
    /// <param name="condition">Condition to check</param>
    /// <param name="timeout">Maximum time to wait</param>
    /// <returns>Whether the condition was met in time</returns>
    public bool WaitUntil(Func<FakeFirmware, bool> condition, TimeSpan timeout)
    {
        DateTime end = DateTime.UtcNow + timeout;
        lock (_lock)
        {
            while (!condition(this))
            {
                TimeSpan remaining = end - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    return false;
                }
                Monitor.Wait(_lock, remaining);
            }
            return true;
        }
    }
    #endregion

    #region Firmware state
    // Transfer state
    private int _transferNumber;
    private int? _transfersAllowed;
    private bool _transferHeld;
    private List<FakeSbcRequest> _incoming = [];
    private List<FakePacket> _txPackets = [];
    private List<FakePacket> _rxPackets = [];
    private string? _holdModelKey;
    private readonly List<FakeSbcRequest> _heldModelRequests = [];
    private int _rxIndex;
    private FakePacket? _currentPacket;
    private readonly HashSet<SbcRequest> _requestsBeingResent = [];

    /// <summary>
    /// Number of further attempts of the SBC task to lock the buffer of a channel that fail
    /// </summary>
    private readonly Dictionary<CodeChannel, int> _failedBufferLocks = [];
    private bool _hadReset;

    /// <summary>
    /// Whether LinkService has read a reset via <see cref="HadReset"/> and has not started the next transfer yet, i.e. it is still handling the reset
    /// </summary>
    private bool _handlingReset;

    // SBC interface state
    private readonly List<FakeCode> _codeBuffer = [];
    private int _codeBufferUsed;
    private bool _sendBufferUpdate = true;
    private readonly List<(MessageTypeFlags type, StringBuilder text, FakeCode? code, bool isOutputBuffer)> _gcodeReply = [];
    private bool _repRapStopped;

    /// <summary>
    /// Whether the SBC task has read the header of a packet from DSF in this connection, of any type and with or without the first marker. It is false
    /// after boot and after a lost connection (InvalidateResources). While it is false, the RRF of milestone E2 writes nothing that belongs to a channel
    /// (decision of 2026-11-10): its first requests of a channel go out once it knows whether DSF tags, and with the marker of a DSF that tags they
    /// carry an epoch. Without the marker the epochs stay unknown and RRF writes untagged packets, as in v7
    /// </summary>
    private bool _sbcPacketRead;

    // Logs
    private readonly List<FakeCode> _receivedCodes = [], _executedCodes = [], _discardedCodes = [];
    private readonly List<FakePacket> _sentPackets = [];
    private readonly List<FakeSbcRequest> _receivedRequests = [];
    private readonly List<FakeSbcRequest> _receivedMessages = [];
    private readonly List<(string code, string result)> _finishedSbcCodes = [];
    private readonly List<string> _unemulated = [];

    /// <summary>
    /// Emulate a software reset of RRF: everything is lost except the seeded object model
    /// </summary>
    private void ResetFirmware()
    {
        _gcodes.Reset();
        ResetPrinting();
        _codeBuffer.Clear();
        _codeBufferUsed = 0;
        _gcodeReply.Clear();
        _txPackets.Clear();
        _heldModelRequests.Clear();
        _sendBufferUpdate = true;
        _repRapStopped = false;
        _sbcPacketRead = false;
        ObjectModel.ClearGlobals();
        SetActiveLinkCapabilities(LinkCapabilities.None);
        _hadReset = true;
    }
    #endregion

    #region Transfer
    /// <inheritdoc />
    public void Connect(CancellationToken cancellationToken = default) => PerformFullTransfer(true, cancellationToken);

    /// <inheritdoc />
    public int ProtocolVersion => Consts.ProtocolVersion;

    /// <inheritdoc />
    public bool PerformFullTransfer(bool connecting = false, CancellationToken cancellationToken = default)
    {
        bool busy;
        lock (_lock)
        {
            // LinkService has finished the iteration of its loop that handled a reset
            _handlingReset = false;

            // Wait while a test holds the transfers
            while (_transfersAllowed == 0 && !cancellationToken.IsCancellationRequested)
            {
                _transferHeld = true;
                Monitor.PulseAll(_lock);
                Monitor.Wait(_lock, 100);
            }
            _transferHeld = false;
            if (_transfersAllowed > 0)
            {
                _transfersAllowed--;
            }

            _transferNumber++;
            long timestamp = Stopwatch.GetTimestamp();
            _requestsBeingResent.Clear();
            _connected = true;

            // Deliver what the SBC task wrote after the previous transfer
            _rxPackets = _txPackets;
            _txPackets = [];
            _rxIndex = 0;
            _currentPacket = null;
            foreach (FakePacket packet in _rxPackets)
            {
                packet.Transfer = _transferNumber;
                packet.Timestamp = timestamp;
                if (packet.Request is not FirmwareRequest.ObjectModel and not FirmwareRequest.CodeBufferUpdate)
                {
                    Logger.LogDebug("RRF -> DSF: {Packet}", packet);
                }
            }
            _sentPackets.AddRange(_rxPackets);

            // Take the requests that DSF wrote since the previous transfer
            List<FakeSbcRequest> received = _incoming;
            _incoming = [];
            foreach (FakeSbcRequest request in received)
            {
                request.Transfer = _transferNumber;
                request.Timestamp = timestamp;
                if (request.Request is not SbcRequest.GetObjectModel)
                {
                    Logger.LogDebug("DSF -> RRF: {Request}", request);
                }
            }
            _receivedRequests.AddRange(received);

            // SBC task (SbcInterface::ExchangeData), then the main task until the next transfer (GCodes::Spin)
            ExchangeData(received);
            _gcodes.Spin();
            UpdateStatus();

            busy = received.Count > 0 || _rxPackets.Count > 0 || _txPackets.Count > 0 || _gcodeReply.Count > 0;
            Monitor.PulseAll(_lock);
        }

        if (!busy && !connecting)
        {
            cancellationToken.WaitHandle.WaitOne(IdleTransferDelay);
        }

        // The emulated transfer never loses the packets of DSF
        return true;
    }

    /// <inheritdoc />
    public double GetMaxFullTransferDelay() => 0;

    /// <inheritdoc />
    public bool HadReset()
    {
        lock (_lock)
        {
            bool result = _hadReset;
            _handlingReset |= result;
            _hadReset = false;
            return result;
        }
    }

    /// <summary>
    /// Update state.status, see RepRap::GetStatusIndex (RepRap.cpp:1963-1989 at RRF 00da63feb). Flashing, off (voltage monitor), returning to a held
    /// position and changingTool are not emulated, simulating only for M37 P. The print states need <see cref="EmulatePrinting"/> or <see cref="RaiseEvent"/>
    /// </summary>
    private void UpdateStatus()
    {
        string status = _processingConfig ? "starting"
            : _repRapStopped ? "halted"
            : _gcodes.FeedHoldActive ? "held"
            : (_gcodes.Pause == FakePauseState.Pausing) ? "pausing"
            : (_gcodes.Pause == FakePauseState.Resuming) ? "resuming"
            : (_gcodes.Pause == FakePauseState.Paused) ? "paused"
            : _gcodes.IsCancellingPrint ? "cancelling"
            : _gcodes.IsPrinting ? (_gcodes.IsSimulating ? "simulating" : "processing")
            : (_gcodes.DoingFileMacro || _gcodes.WaitingForAcknowledgement) ? "busy"
            : "idle";
        ObjectModel.SetComputedStatus(status);
        if (_statusHistory.Count == 0 || _statusHistory[^1].Status != status)
        {
            _statusHistory.Add(new FakeStatusChange(status, _sentPackets.Count + _txPackets.Count));
        }
        if (_emulatePrinting)
        {
            _gcodes.UpdateJobFileName();
            _gcodes.UpdateJobLayer();
            _gcodes.UpdateLastDuration();
            _gcodes.UpdateDuration();
        }
        if (_emulateMachine)
        {
            _gcodes.SpinFilamentMonitors();
        }
    }
    #endregion

    #region SBC task
    /// <summary>
    /// Process the requests of a transfer and write the packets for the next one, see SbcInterface::ExchangeData
    /// </summary>
    /// <param name="received">Requests from DSF</param>
    private void ExchangeData(List<FakeSbcRequest> received)
    {
        bool codeBufferAvailable = true;
        foreach (FakeSbcRequest request in received)
        {
            bool acknowledged = true;
            FakeGCodeBuffer? gb = (request.Channel < CodeChannel.Unknown) ? _gcodes[request.Channel] : null;

            // Only the RRF of milestone E2 reads the tags of DSF (CE-5), the others see 0 there
            ushort tag = (Model == FakeRrfModel.Epoch) ? request.Tag : (ushort)0;
            if ((tag & FakeTag.FirstMarker) != 0)
            {
                // DSF's first packet after it started or ended a connection, whatever its type, usually a GetObjectModel (CE-4). It acts before the packet
                // can be refused, because a copy does not carry it (CE-8; SbcInterface.cpp:333-357 at 4d687cec0). Read while a packet of this connection
                // has been read already, it means that DSF has ended the connection that RRF still runs (owner decision D-B of 2026-11-10): RRF ends it
                // as a lost one first, with the emergency stop and InvalidateResources, and then handles this packet as the first one of the new
                // connection. The message "Lost connection to SBC (the SBC has started a new connection)" is not modelled: it is a NetworkInfoMessage
                // (USB, aux, log), which does not go to the SBC (MessageType.h:62, :72, Platform.cpp:3254-3258)
                ReadFirstMarker();
            }
            _sbcPacketRead = true;
            if (DropByEpoch(request, gb, tag))
            {
                if (request.Request == SbcRequest.Code)
                {
                    request.Code!.ReceivedTimestamp = Stopwatch.GetTimestamp();
                    _receivedCodes.Add(request.Code!);
                    _discardedCodes.Add(request.Code!);
                }
                continue;
            }

            switch (request.Request)
            {
                case SbcRequest.EmergencyStop:
                    // RepRap::EmergencyStop stops at once, GCodes::EmergencyStop is carried out by the main task
                    _repRapStopped = true;
                    _gcodes.RequestEmergencyStop();
                    break;

                case SbcRequest.Reset:
                    // RRF performs a software reset, so nothing else is processed or sent
                    ResetFirmware();
                    return;

                case SbcRequest.Code:
                    acknowledged = StoreCode(request.Code!, gb!, tag, ref codeBufferAvailable);
                    break;

                case SbcRequest.GetObjectModel:
                    if (_holdModelKey is not null && request.Text == _holdModelKey)
                    {
                        _heldModelRequests.Add(request);
                    }
                    else
                    {
                        AnswerObjectModelQuery(request);
                    }
                    break;

                case SbcRequest.SetPrintFileInfo:
                    // PrintMonitor::SetPrintingFileInfo (SbcInterface.cpp:561-567, PrintMonitor.cpp:179-185 at RRF 00da63feb). The file info is not emulated
                    if (_emulatePrinting)
                    {
                        _gcodes.SetPrintingFileInfo(request.Text);
                    }
                    break;

                case SbcRequest.PrintStopped:
                    if (_emulatePrinting)
                    {
                        acknowledged = HandlePrintStopped(request);
                    }
                    else if (request.PrintStoppedReason == PrintStoppedReason.Abort)
                    {
                        // Without EmulatePrinting there are no print files to mark as finished and no print to stop
                        InvalidateBufferedCodes(CodeChannel.File);
                        InvalidateBufferedCodes(CodeChannel.File2);
                    }
                    break;

                case SbcRequest.CheckFileExistsResult:
                case SbcRequest.FileDeleteResult:
                    HandleFileOperationResult(request);
                    break;

                case SbcRequest.MacroCompleted:
                    if (gb!.IsWaitingForMacro && !gb.IsMacroRequestPending)
                    {
                        gb.ResolveMacroRequest(request.Flag, true);
                    }
                    else if (TryLockBuffer(gb))
                    {
                        if (request.Flag)
                        {
                            gb.CurrentFileMachineState.CloseFile();
                            gb.PopState(false);
                        }
                        else
                        {
                            gb.SetFileFinished();
                        }
                    }
                    else
                    {
                        acknowledged = false;
                    }
                    break;

                case SbcRequest.LockAllMovementSystemsAndWaitForStandstill:
                    if (TryLockBuffer(gb!) && _gcodes.LockAllMovementSystemsAndWaitForStandstill(gb!))
                    {
                        WritePacket(new FakePacket { Request = FirmwareRequest.Locked, Channel = request.Channel, Tag = AnswerTag(tag) });
                    }
                    else
                    {
                        acknowledged = false;
                    }
                    break;

                case SbcRequest.Unlock:
                    if (TryLockBuffer(gb!))
                    {
                        _gcodes.UnlockAll(gb!);
                    }
                    else
                    {
                        acknowledged = false;
                    }
                    break;

                case SbcRequest.EvaluateExpression:
                    if (TryLockBuffer(gb!))
                    {
                        object? result;
                        try
                        {
                            result = FakeExpressionEvaluator.ToSbcResult(_gcodes.Evaluate(gb!, request.Text));
                        }
                        catch (FakeExpressionException e)
                        {
                            // WriteEvaluationError sends the message as an expression, which DSF turns into an exception
                            result = new CodeParserException(e.Message);
                        }
                        WritePacket(new FakePacket { Request = FirmwareRequest.EvaluationResult, Channel = request.Channel, Text = request.Text, Value = result, Tag = AnswerTag(tag) });
                    }
                    else
                    {
                        acknowledged = false;
                    }
                    break;

                case SbcRequest.Message:
                    // A message to a single channel whose text code DSF executes is the result of that code and finishes it (SbcInterface.cpp:774-793).
                    // Output to other devices is not emulated, the fake records the message instead
                    if (!request.MessageFlags.HasFlag(MessageTypeFlags.PushFlag) && TryGetSingleChannel(request.MessageFlags, out CodeChannel destination))
                    {
                        FakeGCodeBuffer target = _gcodes[destination];
                        if (target.IsExecutingOnSbc)
                        {
                            if (!TryLockBuffer(target))
                            {
                                acknowledged = false;
                                break;
                            }
                            _finishedSbcCodes.Add((target.SbcCode!, request.Text));
                            target.SetFinished(true);
                        }
                    }
                    _receivedMessages.Add(request);
                    break;

                case SbcRequest.MacroStarted:
                    if (gb!.IsWaitingForMacro && !gb.IsMacroRequestPending)
                    {
                        gb.ResolveMacroRequest(false, false);
                    }
                    else if (request.Channel != CodeChannel.Daemon)
                    {
                        PlatformMessage(MessageTypeFlags.GenericMessage | MessageTypeFlags.LogWarn | MessageTypeFlags.WarningMessageFlag, $"Macro file has been started on channel {request.Channel} but none was requested\n", null);
                    }
                    break;

                case SbcRequest.InvalidateChannel when Model != FakeRrfModel.V7:
                    RecordAbort(gb!, tag);
                    break;

                case SbcRequest.InvalidateChannel:
                    // DSF drops every code it has sent on this channel, so the replies of a code that is still being executed are surplus. Only the
                    // first copy of the request flags that code, a resent copy would flag a code that has started since (RRF Meltingplot/RepRapFirmware#46)
                    bool firstCopy = !gb!.IsInvalidationPending;
                    if (gb.IsWaitingForMacro)
                    {
                        if (firstCopy && gb.IsMacroStartedByCode)
                        {
                            gb.IsCodeReplySurplus = true;
                        }

                        // A request that has not gone out yet is void as well (RRF Meltingplot/RepRapFirmware#43, as GCodeBuffer::Reset)
                        gb.MacroRequestSent();
                        gb.ResolveMacroRequest(true, false);
                    }
                    if (TryLockBuffer(gb))
                    {
                        gb.AbortFile(true, false);    // the V7 model is firmware without the clear of macroJustStarted (RRF 67e3c69f0)
                        gb.FileAbortSent();
                        // DSF has removed all its macro files, so a closal that has not gone out yet is void (RRF Meltingplot/RepRapFirmware#45, as GCodeBuffer::Reset)
                        gb.MacroFileClosedSent();
                        InvalidateBufferedCodes(request.Channel);

                        // A code that is still being executed replies on the level that AbortFile has left, see GCodeBuffer::IsCompletelyIdle
                        if (firstCopy && gb.MachineState.LastCodeFromSbc && (gb.CurrentCode is not null || gb.MachineState.State != FakeMachineState.MachineStateKind.Normal))
                        {
                            gb.IsCodeReplySurplus = true;
                        }
                        gb.IsInvalidationPending = false;
                    }
                    else
                    {
                        gb.IsInvalidationPending = true;
                        acknowledged = false;
                    }
                    break;

                case SbcRequest.SetVariable:
                    if (TryLockBuffer(gb!))
                    {
                        SetVariable(gb!, request.Flag, request.Text, request.Argument, AnswerTag(tag));
                    }
                    else
                    {
                        acknowledged = false;
                    }
                    break;

                case SbcRequest.DeleteLocalVariable:
                    if (TryLockBuffer(gb!))
                    {
                        gb!.GetVariables().Remove(request.Text);
                    }
                    else
                    {
                        acknowledged = false;
                    }
                    break;

                case SbcRequest.SetLastCodeResult:
                    if (TryLockBuffer(gb!))
                    {
                        gb!.LastResult = request.CodeResult;
                    }
                    else
                    {
                        acknowledged = false;
                    }
                    break;

                case SbcRequest.ObjectModelKeyChanged:
                    // See RepRap::NetworkUpdated and RepRap::VolumesUpdated
                    if (request.Text.Equals("network", StringComparison.OrdinalIgnoreCase))
                    {
                        ObjectModel.IncrementSeq("network");
                    }
                    else if (request.Text.Equals("volumes", StringComparison.OrdinalIgnoreCase))
                    {
                        ObjectModel.IncrementSeq("volumes");
                    }
                    break;

                case SbcRequest.ActivateLinkCapabilities:
                    // RRF without link capabilities reports an internal error for an unknown request (SbcInterface.cpp), which the tests check for
                    LinkCapabilityRequests.Add(request.LinkCapabilities);
                    if (_offeredLinkCapabilities is not null)
                    {
                        SetActiveLinkCapabilities(request.LinkCapabilities & _offeredLinkCapabilities.Value);
                    }
                    break;

                default:
                    // Results of other file operations: the fake requests none
                    break;
            }

            // Request the packet again if no response could be sent back
            if (!acknowledged)
            {
                WritePacket(new FakePacket { Request = FirmwareRequest.ResendPacket, ResendRequest = request });
            }
        }

        // Send code replies and generic messages
        WriteQueuedCodeReplies();

        // Notify DSF about the available buffer space
        if (!codeBufferAvailable || _sendBufferUpdate)
        {
            WritePacket(new FakePacket { Request = FirmwareRequest.CodeBufferUpdate, BufferSpace = (ushort)(SbcCodeBufferSize - _codeBufferUsed) });
            _sendBufferUpdate = false;
        }

        // Perform the next file operation if requested
        WriteFileOperation();

        // Nothing of a buffer whose abort is recorded is written before the main task has applied it (CE-12). A macro wait that began after the record
        // ends here with an error instead of a request, as the record ends one. This comes before the hold below, so that such a wait ends in this
        // exchange also before DSF's first packet of a new connection (SbcInterface.cpp:1611-1630 at 4d687cec0)
        bool fileAbortRecorded = false;
        foreach (FakeGCodeBuffer gb in _gcodes.Buffers)
        {
            if (gb.IsAbortRecorded && gb.IsWaitingForMacro)
            {
                gb.MacroRequestSent();
                gb.ResolveMacroRequest(true, false);
            }
            fileAbortRecorded |= gb.IsAbortRecorded && gb.IsFileChannel;
        }

        // Nothing of a channel is written before the SBC task has read DSF's first packet of the connection (milestone E2). It is held, not dropped
        if (Model == FakeRrfModel.Epoch && !_sbcPacketRead)
        {
            return;
        }

        // Deal with code channel requests
        foreach (FakeGCodeBuffer gb in _gcodes.Buffers)
        {
            // See above
            if (gb.IsAbortRecorded)
            {
                continue;
            }

            // Invalidate buffered codes if required. A print file channel stays invalidated until the pause has been reported (SbcInterface.cpp:1661-1670
            // at RRF 00da63feb)
            if (gb.IsInvalidated)
            {
                InvalidateBufferedCodes(gb.Channel);
                if (!_reportPause || !gb.IsFileChannel)
                {
                    gb.IsInvalidated = false;
                }
            }

            // Deal with macro files being closed
            if (gb.IsMacroFileClosed)
            {
                WritePacket(new FakePacket { Request = FirmwareRequest.MacroFileClosed, Channel = gb.Channel, Tag = ChannelTag(gb) });
                gb.MacroFileClosedSent();
                if (_holdAfterMacroFileClosed == gb.Channel)
                {
                    // The next transfer delivers the close, the one after it waits (BreakAfterMacroFileClosed)
                    _holdAfterMacroFileClosed = null;
                    _transfersAllowed = 1;
                }
            }

            // Handle blocking macro requests
            if (gb.IsWaitingForMacro && gb.IsMacroRequestPending)
            {
                WriteMacroRequest(gb);
                gb.MacroRequestSent();
                gb.IsInvalidated = true;
            }

            // Deal with other requests unless we are still waiting in a semaphore
            if (!gb.IsWaitingForMacro && TryLockBuffer(gb))
            {
                // Handle file abort requests. All queued replies must go out first because DSF attributes a single file abort to the first code it has buffered
                // and cancels all of them when all files are aborted (SbcInterface.cpp:1708-1712 at RRF 3bda0cb5c)
                if (gb.IsAbortRequested)
                {
                    WriteQueuedCodeReplies();

                    bool abortAll = gb.IsAbortAllRequested;
                    ushort abortTag = ChannelTag(gb);
                    WritePacket(new FakePacket { Request = FirmwareRequest.AbortFile, Channel = gb.Channel, AbortAll = abortAll, JobCancelled = gb.IsJobCancelled, Tag = abortTag });
                    if (abortAll && FakeTag.IsTagged(abortTag))
                    {
                        // A tagged abort of all files closes the gate until DSF answers it with InvalidateChannel(e+1) (CE-24)
                        gb.IsGated = true;
                    }

                    // Send back a final code reply for codes that started the last macros, else the corresponding code will never finish. Not for a code of
                    // a connection that has ended, which DSF does not know (SbcInterface.cpp:1726-1729 at RRF 78a997f74)
                    if (!abortAll && gb.MachineState.State == FakeMachineState.MachineStateKind.Normal &&
                        (!gb.MachineState.LastCodeFromSbc || gb.MachineState.MacroStartedByCode) && !IsReplyToCodeOfEndedConnection(gb.ResponseMessageType))
                    {
                        WriteCodeReply(gb.ResponseMessageType, string.Empty, null, gb.Channel);
                    }
                    gb.FileAbortSent();
                    gb.IsInvalidated = true;
                }

                // Handle blocking messages and their results
                if (gb.MachineState.WaitingForAcknowledgement && gb.IsMessagePromptPending)
                {
                    WriteQueuedCodeReplies();
                    WritePacket(new FakePacket { Request = FirmwareRequest.WaitForAcknowledgement, Channel = gb.Channel, Tag = ChannelTag(gb) });
                    gb.MessagePromptSent();
                    gb.IsInvalidated = true;
                }
                else if (gb.IsMessageAcknowledged)
                {
                    WritePacket(new FakePacket { Request = FirmwareRequest.MessageAcknowledged, Channel = gb.Channel, Tag = ChannelTag(gb) });
                    gb.MessageAcknowledgementSent();
                }

                // Handle non-blocking macro requests (e.g. daemon.g)
                if (gb.IsMacroRequestPending)
                {
                    WriteMacroRequest(gb);
                    gb.MacroRequestSent();
                    gb.IsInvalidated = true;
                }

                // Send pending firmware codes (SbcInterface.cpp:1613-1634). Explicit line numbers are not emulated
                if (gb.IsSendRequested)
                {
                    WritePacket(new FakePacket { Request = FirmwareRequest.DoCode, Channel = gb.Channel, Text = gb.SbcCode!, Tag = ChannelTag(gb) });
                    gb.SentToSbc();
                }
            }
        }

        // Send pause notification on demand
        WritePrintPaused(fileAbortRecorded);
    }

    /// <summary>
    /// Counters of the channel epoch (CE-20). Read them with <see cref="EpochCounterTotal"/> while DSF is connected
    /// </summary>
    public FakeEpochCounters EpochCounters { get; } = new();

    /// <summary>
    /// Sum of the counters of the channel epoch
    /// </summary>
    public int EpochCounterTotal
    {
        get
        {
            lock (_lock)
            {
                return EpochCounters.Total;
            }
        }
    }

    /// <summary>
    /// Requests whose tag the filter checks, in addition to the chunks of a DoCode result (CE-10). InvalidateChannel is decided by its record
    /// </summary>
    private static readonly HashSet<SbcRequest> FilteredRequests =
    [
        SbcRequest.Code, SbcRequest.MacroStarted, SbcRequest.MacroCompleted, SbcRequest.LockAllMovementSystemsAndWaitForStandstill, SbcRequest.Unlock,
        SbcRequest.EvaluateExpression, SbcRequest.SetVariable, SbcRequest.DeleteLocalVariable, SbcRequest.SetLastCodeResult
    ];

    /// <summary>
    /// Apply the adopt rule (CE-4), the gate (CE-24) and the filter of stale DSF packets (CE-10) to a request, before any side effect of it
    /// </summary>
    /// <param name="request">Request from DSF</param>
    /// <param name="gb">Buffer of the request's channel, if any</param>
    /// <param name="tag">Tag of the request as RRF reads it</param>
    /// <returns>Whether the request is dropped. A dropped request gets no answer and is not asked for again</returns>
    private bool DropByEpoch(FakeSbcRequest request, FakeGCodeBuffer? gb, ushort tag)
    {
        if (Model != FakeRrfModel.Epoch)
        {
            return false;
        }

        FakeGCodeBuffer? target = null;
        if (FilteredRequests.Contains(request.Request))
        {
            target = gb;
        }
        else if (request.Request == SbcRequest.Message && FakeTag.IsTagged(tag) && TryGetSingleChannel(request.MessageFlags, out CodeChannel destination))
        {
            // The chunks of a DoCode result carry the tag of their DoCode, other messages are untagged and not bound to a channel
            target = _gcodes[destination];
        }
        if (target is null)
        {
            return false;
        }

        // While the epoch of the channel is unknown, the first tagged packet of the channel sets it, whatever its type
        if (FakeTag.IsTagged(tag) && !target.IsEpochKnown)
        {
            target.Epoch = FakeTag.EpochOf(tag);
            target.IsEpochKnown = true;
        }

        if (target.IsGated)
        {
            EpochCounters.Count(EpochCounters.GateDrops, target.Channel, request.Request);
            return true;
        }
        if (FakeTag.IsTagged(tag) && FakeTag.EpochOf(tag) != target.Epoch)
        {
            EpochCounters.Count(FakeTag.Follows(FakeTag.EpochOf(tag), target.Epoch) ? EpochCounters.AheadDrops : EpochCounters.StaleDrops, target.Channel, request.Request);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Tag of an answer (Locked, EvaluationResult, VariableResult): the tag of the request it answers, without the first marker (CE-6). It is passed
    /// as a parameter, because each answer is written inside the handler of its request
    /// </summary>
    /// <param name="requestTag">Tag of the request as RRF read it</param>
    /// <returns>Tag of the answer</returns>
    private static ushort AnswerTag(ushort requestTag) => FakeTag.IsTagged(requestTag) ? FakeTag.Of(FakeTag.EpochOf(requestTag)) : (ushort)0;

    /// <summary>
    /// Tag source (2) of CE-9: the epoch of the channel when the SBC task writes the packet, none while the epoch is unknown
    /// </summary>
    /// <param name="gb">G-code buffer</param>
    /// <returns>Tag</returns>
    private ushort ChannelTag(FakeGCodeBuffer gb) => (Model == FakeRrfModel.Epoch && gb.IsEpochKnown) ? FakeTag.Of(gb.Epoch) : (ushort)0;

    /// <summary>
    /// Tag source (1) of CE-9: the epoch of the code that the packet belongs to, the stamp of the latest frame, none if it is invalid or the channel
    /// epoch unknown
    /// </summary>
    /// <param name="gb">G-code buffer</param>
    /// <returns>Tag</returns>
    private ushort CodeTag(FakeGCodeBuffer gb) => (Model == FakeRrfModel.Epoch && gb.IsEpochKnown && gb.CodeEpoch is byte epoch) ? FakeTag.Of(epoch) : (ushort)0;

    /// <summary>
    /// Write the pending macro request of a buffer (ExecuteMacro). The request of a code carries the stamp of that code (CE-9 source (1)). While the
    /// channel epoch is known, one of a code whose stamp is not that epoch (another epoch, or an invalid stamp) is written as a request without a code
    /// (fromCode false) with the channel epoch, so that DSF starts it as a system macro: such a code survived an abort or the end of a connection at the
    /// base level and goes on as in standalone RRF (decision of 2026-11-10, replaces CE-12 (b)). While the channel epoch is unknown the request is
    /// written as in v7, with fromCode as it is and untagged
    /// </summary>
    /// <param name="gb">G-code buffer</param>
    private void WriteMacroRequest(FakeGCodeBuffer gb)
    {
        bool fromCode = gb.IsMacroStartedByCode;
        ushort tag;
        if (!fromCode)
        {
            tag = ChannelTag(gb);
        }
        else if (Model == FakeRrfModel.Epoch && gb.IsEpochKnown && gb.CodeEpoch != gb.Epoch)
        {
            fromCode = false;
            tag = ChannelTag(gb);
        }
        else
        {
            tag = CodeTag(gb);
        }
        WritePacket(new FakePacket { Request = FirmwareRequest.ExecuteMacro, Channel = gb.Channel, Text = gb.RequestedMacroFile!, IsFromCode = fromCode, Tag = tag });
    }

    /// <summary>
    /// Record an abort of a channel on the SBC task (design/sbc-link-v8-requirements.md CE-7, "Record"). It takes no buffer mutex, so it is never
    /// refused. The main task applies it at the top of its next spin with <see cref="FakeGCodes.EndChannelWork"/>
    /// </summary>
    /// <param name="gb">G-code buffer of the channel</param>
    /// <param name="tag">Tag of the InvalidateChannel, the new epoch of the channel</param>
    private void RecordAbort(FakeGCodeBuffer gb, ushort tag)
    {
        // A tagged InvalidateChannel acts only if the epoch is unknown or the tag follows it (RFC 1982). An equal or preceding one is a repeat, e.g. of a
        // transfer that RRF processes twice, and is counted and ignored (CE-5, CE-7, FD-28). Its tag becomes the epoch and opens the gate (CE-24)
        if (FakeTag.IsTagged(tag))
        {
            byte epoch = FakeTag.EpochOf(tag);
            if (gb.IsEpochKnown && !FakeTag.Follows(epoch, gb.Epoch))
            {
                EpochCounters.Count(EpochCounters.Repeats, gb.Channel, SbcRequest.InvalidateChannel);
                return;
            }
            gb.Epoch = epoch;
            gb.IsEpochKnown = true;
        }
        gb.IsGated = false;

        // Purge the codes of the channel in the ring, the step the write phase does today (SbcInterface.cpp:1497-1504). A code of the new work is then
        // stored as usual and not dropped by the read-ahead rule (:376-380), whose cause the abort has voided
        InvalidateBufferedCodes(gb.Channel);

        // Until E3 the fork catch code of RRF #46 flags a code that waits for its macro (:886-889, :991 in the branch), unless its replies are tagged
        if (CodeReplySurplus && gb.IsWaitingForMacro && gb.IsMacroStartedByCode)
        {
            gb.MarkCodeReplySurplus();
        }
        RecordChannelAbort(gb, false);
    }

    /// <summary>
    /// Record the abort of a channel for the main task, see SbcInterface::RecordChannelAbort (SbcInterface.cpp:1936-1954 at 4d687cec0): when DSF aborts
    /// the channel and, in the Epoch model, for every channel when the connection is lost
    /// </summary>
    /// <param name="gb">G-code buffer of the channel</param>
    /// <param name="connectionLost">Whether the connection has been lost, so that the stamps of the frames are voided at the apply</param>
    private void RecordChannelAbort(FakeGCodeBuffer gb, bool connectionLost)
    {
        // The event that invalidated the buffer is void, the codes that DSF sends from now on are kept
        gb.IsInvalidated = false;

        // Flag the abort for the main task before the next packet is read
        gb.IsAbortRecorded = true;
        if (connectionLost)
        {
            gb.IsConnectionEndRecorded = true;
        }
        _gcodes.RequestApply(_applyDelay, _transferNumber);

        // End a macro wait with an error, so that a main task blocked in it returns (:893-894)
        if (gb.IsWaitingForMacro)
        {
            gb.MacroRequestSent();
            gb.ResolveMacroRequest(true, false);
        }
    }

    /// <summary>
    /// Invalidate the resources of the SBC interface after a lost connection, see SbcInterface::InvalidateResources (SbcInterface.cpp:1881-1930 at
    /// 4d687cec0). The RRF of E1 runs the routine of a channel abort on every buffer at once (CE-25), which also fixes K5. The RRF of E2 records the
    /// abort and the end of the connection on every buffer, because only the main task changes the stack of a buffer; the main task applies both at its
    /// next spin, after the emergency stop that the caller has requested. The epoch of every channel is unknown from here on
    /// </summary>
    private void InvalidateResources()
    {
        _sbcPacketRead = false;
        InvalidatePrintResources();
        _discardedCodes.AddRange(_codeBuffer);
        _codeBuffer.Clear();
        _codeBufferUsed = 0;
        _sendBufferUpdate = true;
        _txPackets.Clear();
        foreach (FakeGCodeBuffer gb in _gcodes.Buffers)
        {
            if (Model == FakeRrfModel.Epoch)
            {
                gb.ResetChannelEpoch(false);
                RecordChannelAbort(gb, true);
                continue;
            }

            if (gb.IsWaitingForMacro)
            {
                gb.ResolveMacroRequest(true, false);
            }

            // RRF takes the buffer mutex without a timeout here, and the main task finishes a code that waited for its macro before it releases it
            if (gb.PendingMacroCall is not null)
            {
                _gcodes.ContinueMacroCall(gb);
            }

            if (Model == FakeRrfModel.V7)
            {
                if (gb.IsExecutingOnSbc)
                {
                    gb.SetFinished(true);
                }
                gb.MacroRequestSent();
                gb.AbortFile(true, false);    // the V7 model is firmware without the clear of macroJustStarted (RRF 67e3c69f0)
                gb.FileAbortSent();
                gb.MessageAcknowledged(true, true, 0, null);
            }
            else
            {
                // E1 voided a closal that has not gone out and the invalidation in the routine itself
                gb.MacroFileClosedSent();
                gb.IsInvalidated = false;
                _gcodes.EndChannelWork(gb);
                gb.IsAbortRecorded = false;
                gb.IsCodeReplySurplus = false;
            }
            gb.ResetChannelEpoch(false);
        }

        // Queued replies are released after the record of the end of the connection, so that a reply of a code of the ended connection that the main
        // task queues meanwhile is either released here or dropped by PlatformMessage (SbcInterface.cpp:1921-1926 at RRF 78a997f74)
        _gcodeReply.Clear();
    }

    /// <summary>
    /// Try to take the mutex of a G-code buffer from the SBC task.
    /// While the main task waits in RequestMacroFile for a macro started by a code, it holds the mutex and the SBC task gives up
    /// after SbcYieldTimeout. Once the request has been resolved, the main task finishes that code before it releases the mutex.
    /// From milestone E1 the SBC task keeps off a buffer whose abort it has recorded until the main task has applied it (CE-7 (d)),
    /// so the packets that need the mutex are refused as for a busy one
    /// </summary>
    /// <param name="gb">G-code buffer</param>
    /// <returns>Whether the mutex could be taken</returns>
    private bool TryLockBuffer(FakeGCodeBuffer gb)
    {
        if (gb.IsAbortRecorded)
        {
            return false;
        }
        if (_failedBufferLocks.TryGetValue(gb.Channel, out int failures) && failures > 0)
        {
            _failedBufferLocks[gb.Channel] = failures - 1;
            return false;
        }
        if (gb.PendingMacroCall is { HoldsMutex: true })
        {
            if (gb.IsWaitingForMacro)
            {
                return false;
            }
            _gcodes.ContinueMacroCall(gb);
        }

        // A code of this buffer that waits for a macro on another buffer, e.g. the M32 that runs start.g on File, holds the mutex of this one
        foreach (FakeGCodeBuffer other in _gcodes.Buffers)
        {
            if (other.PendingMacroCall?.Caller == gb)
            {
                if (other.IsWaitingForMacro)
                {
                    return false;
                }
                _gcodes.ContinueMacroCall(other);
            }
        }

        // So does the main task while it waits for a file operation (SbcInterface::DoFileOperation)
        if (HoldsMutexForFileOperation(gb))
        {
            if (IsFileOperationPending)
            {
                return false;
            }
            _gcodes.ContinueFileOperation();
        }
        return true;
    }

    /// <summary>
    /// Store a code in the code buffer, see the Code case in SbcInterface::ExchangeData
    /// </summary>
    /// <param name="code">Code to store</param>
    /// <param name="gb">G-code buffer of the code's channel</param>
    /// <param name="codeBufferAvailable">Whether codes can still be stored in this transfer</param>
    /// <returns>Whether the packet has been acknowledged</returns>
    /// <param name="tag">Tag of the Code packet, which passed the filter</param>
    private bool StoreCode(FakeCode code, FakeGCodeBuffer gb, ushort tag, ref bool codeBufferAvailable)
    {
        code.ReceivedTimestamp = Stopwatch.GetTimestamp();
        _receivedCodes.Add(code);

        // Don't deal with codes that will be thrown away
        if (gb.IsInvalidated)
        {
            _discardedCodes.Add(code);
            return true;
        }

        // Check if a GB is waiting for a macro file to be started
        if (gb.IsWaitingForMacro && !gb.IsMacroRequestPending)
        {
            gb.ResolveMacroRequest(false, false);
        }

        // Don't process any more codes if we failed to store them last time
        if (!codeBufferAvailable)
        {
            _receivedCodes.Remove(code);
            return false;
        }

        // Make sure no existing codes are overwritten. The ring buffer and its fragmentation are not emulated
        int bufferedCodeSize = Consts.BufferedCodeHeaderSize + code.BinaryLength;
        if (bufferedCodeSize > SbcCodeBufferSize - _codeBufferUsed)
        {
            _receivedCodes.Remove(code);
            codeBufferAvailable = false;
            return false;
        }

        // Stamp the code with the epoch of its packet in the free padding of its header (CE-9)
        code.Stamp = FakeTag.IsTagged(tag) ? FakeTag.EpochOf(tag) : null;
        _codeBuffer.Add(code);
        _codeBufferUsed += bufferedCodeSize;
        _sendBufferUpdate = true;
        return true;
    }

    /// <summary>
    /// Fetch the next buffered code of a channel, see SbcInterface::FillBuffer
    /// </summary>
    /// <param name="gb">G-code buffer</param>
    /// <returns>Whether a code has been fetched</returns>
    internal bool FillBuffer(FakeGCodeBuffer gb)
    {
        if (gb.IsInvalidated || gb.IsMacroFileClosed || gb.IsMessageAcknowledged || gb.IsAbortRequested || (_reportPause && gb.IsFileChannel) ||
            (gb.MachineState.WaitingForAcknowledgement && gb.IsMessagePromptPending) || gb.IsAbortRecorded)
        {
            // Don't process codes that are supposed to be suspended. A recorded abort holds the codes as well, because within one spin the main task
            // fetches up to 8 codes without passing the guard of SpinGCodeBuffer again (CE-7 (b), GCodes.cpp:808-828)
            return false;
        }

        int index = _codeBuffer.FindIndex(code => code.Channel == gb.Channel);
        if (index < 0)
        {
            return false;
        }

        FakeCode code = _codeBuffer[index];
        _codeBuffer.RemoveAt(index);
        _codeBufferUsed -= Consts.BufferedCodeHeaderSize + code.BinaryLength;
        _sendBufferUpdate = true;
        gb.PutBinary(code);
        return true;
    }

    /// <summary>
    /// Discard the buffered codes of a channel, see SbcInterface::InvalidateBufferedCodes
    /// </summary>
    /// <param name="channel">Code channel</param>
    private void InvalidateBufferedCodes(CodeChannel channel)
    {
        foreach (FakeCode code in _codeBuffer.Where(code => code.Channel == channel).ToList())
        {
            _codeBuffer.Remove(code);
            _codeBufferUsed -= Consts.BufferedCodeHeaderSize + code.BinaryLength;
            _discardedCodes.Add(code);
            _sendBufferUpdate = true;
        }
    }

    /// <summary>
    /// Set a variable, see the SetVariable case in SbcInterface::ExchangeData (SbcInterface.cpp:1033-1222)
    /// </summary>
    /// <param name="gb">G-code buffer</param>
    /// <param name="createVariable">Whether the variable is created</param>
    /// <param name="varName">Name of the variable including global or var prefix</param>
    /// <param name="expression">Expression to assign</param>
    /// <param name="tag">Tag of the answer</param>
    private void SetVariable(FakeGCodeBuffer gb, bool createVariable, string varName, string expression, ushort tag)
    {
        void writeResult(object? value) => WritePacket(new FakePacket { Request = FirmwareRequest.VariableResult, Channel = gb.Channel, Text = varName, Value = value, Tag = tag });

        bool isGlobal = varName.StartsWith("global.");
        if (!isGlobal && !varName.StartsWith("var."))
        {
            writeResult(new CodeParserException("expected a global or local variable"));
            return;
        }

        string shortVarName = varName[(isGlobal ? "global.".Length : "var.".Length)..];
        uint[] indices = [];
        if (!createVariable && shortVarName.Contains('['))
        {
            // The indices are evaluated before the variable is looked up (SbcInterface.cpp:1086-1127)
            try
            {
                indices = _gcodes.CreateEvaluator(gb).ParseVariableIndices(varName, out shortVarName);
            }
            catch (FakeExpressionException e)
            {
                writeResult(new CodeParserException(e.Message));
                return;
            }
        }

        Dictionary<string, object?> localVariables = gb.GetVariables();
        bool exists = isGlobal ? ObjectModel.TryGetGlobal(shortVarName, out _) : localVariables.ContainsKey(shortVarName);
        if (createVariable && exists)
        {
            writeResult(new CodeParserException($"variable '{varName}' already exists"));
            return;
        }
        if (!createVariable && !exists)
        {
            writeResult(new CodeParserException($"unknown variable '{varName}'"));
            return;
        }

        object? value, newValue;
        try
        {
            // RRF parses the value without CheckForExtraCharacters (SbcInterface.cpp:1157-1158) and stores it like Variable::Assign and AssignIndexed do
            value = _gcodes.Evaluate(gb, expression, false);
            if (indices.Length == 0)
            {
                FakeExpressionEvaluator.CheckStorable(value);
                newValue = value;
            }
            else
            {
                object? oldValue = isGlobal ? (ObjectModel.TryGetGlobal(shortVarName, out object? global) ? global : null) : localVariables[shortVarName];
                newValue = FakeExpressionEvaluator.AssignIndexed(oldValue, value, indices);
            }
        }
        catch (FakeExpressionException e)
        {
            writeResult(new CodeParserException(e.Message));
            return;
        }

        if (isGlobal)
        {
            // This increments the global sequence number, see RepRap::GlobalUpdated
            ObjectModel.SetGlobal(shortVarName, newValue);
        }
        else
        {
            localVariables[shortVarName] = newValue;
        }
        writeResult(FakeExpressionEvaluator.ToSbcResult(value));       // the answer carries the assigned value (SbcInterface.cpp:1203-1205)
    }

    /// <summary>
    /// Write the queued code replies and messages, see SbcInterface::WriteQueuedCodeReplies
    /// </summary>
    private void WriteQueuedCodeReplies()
    {
        foreach (var (type, text, code, _) in _gcodeReply)
        {
            WriteCodeReply(type, text.ToString(), code, code?.Channel ?? CodeChannel.Unknown);
        }
        _gcodeReply.Clear();
    }

    /// <summary>
    /// Write a message, see DataTransfer::WriteCodeReply: the epoch of a code reply moves from the free MessageType bits into the header, and the bits
    /// are cleared in the type that goes out (CE-11)
    /// </summary>
    /// <param name="type">Message type, possibly with the epoch bits of GetResponseMessageType</param>
    /// <param name="text">Message text</param>
    /// <param name="code">Code the reply belongs to, if known</param>
    /// <param name="channel">Channel of the packet log</param>
    private void WriteCodeReply(MessageTypeFlags type, string text, FakeCode? code, CodeChannel channel)
    {
        uint bits = (uint)type & FakeTag.TypeEpochBits;
        ushort tag = ((bits & FakeTag.TypeEpochValid) != 0) ? FakeTag.Of((int)(bits >> FakeTag.TypeEpochShift)) : (ushort)0;
        WritePacket(new FakePacket { Request = FirmwareRequest.Message, MessageType = (MessageTypeFlags)((uint)type & ~FakeTag.TypeEpochBits), Text = text, RelatedCode = code, Channel = channel, Tag = tag });
    }

    /// <summary>
    /// Answer an object model query from the current model
    /// </summary>
    /// <param name="request">Query</param>
    private void AnswerObjectModelQuery(FakeSbcRequest request)
    {
        // state.status is a live function in RRF (RepRap::GetStatusIndex), e.g. an emergency stop in the same transfer reports halted
        UpdateStatus();
        WritePacket(new FakePacket { Request = FirmwareRequest.ObjectModel, Text = ObjectModel.GetModelResponse(request.Text, request.Argument) });
    }

    /// <summary>
    /// Write a packet for the next transfer
    /// </summary>
    /// <param name="packet">Packet to write</param>
    private void WritePacket(FakePacket packet)
    {
        packet.Id = (ushort)_txPackets.Count;
        _txPackets.Add(packet);
    }

    /// <summary>
    /// Get the channel of a message whose only destination is one code channel, as SbcInterface.cpp:774-793 checks with
    /// Bitmap::IsOnlyBitSet over the destination bits
    /// </summary>
    /// <param name="flags">Message flags</param>
    /// <param name="channel">Channel of the destination</param>
    /// <returns>Whether exactly one channel is the destination</returns>
    private static bool TryGetSingleChannel(MessageTypeFlags flags, out CodeChannel channel)
    {
        uint destinations = (uint)flags & ((1u << (int)CodeChannel.Unknown) - 1);
        if (destinations != 0 && (destinations & (destinations - 1)) == 0)
        {
            channel = (CodeChannel)System.Numerics.BitOperations.TrailingZeroCount(destinations);
            return true;
        }
        channel = CodeChannel.Unknown;
        return false;
    }
    #endregion

    /// <summary>
    /// Whether a message is a reply to a code from DSF that belongs to a connection that has ended (FakeGCodeBuffer.IsCodeOfEndedConnection), see
    /// SbcInterface::IsReplyToCodeOfEndedConnection (SbcInterface.cpp:2744 at RRF 78a997f74). None of its replies goes to DSF, whatever
    /// connection is up when it replies. Messages without the code reply flag are not affected
    /// </summary>
    /// <param name="type">Message type</param>
    /// <returns>Whether the message is dropped</returns>
    private bool IsReplyToCodeOfEndedConnection(MessageTypeFlags type) =>
        type.HasFlag(MessageTypeFlags.BinaryCodeReplyFlag) && TryGetSingleChannel(type, out CodeChannel channel) && _gcodes[channel].IsCodeOfEndedConnection;

    #region Interface for the emulated main task
    /// <summary>
    /// Output a message, see Platform::Message and SbcInterface::HandleGCodeReply. Only messages that go to the SBC are emulated. While no SBC is
    /// connected, it is dropped (SbcInterface.cpp:2676, :2716 at RRF 78a997f74), and so is a reply to a code of a connection that has ended
    /// (:2689, :2730)
    /// </summary>
    /// <param name="type">Message type</param>
    /// <param name="message">Message content</param>
    /// <param name="relatedCode">Code that the message belongs to, if any</param>
    /// <param name="isOutputBuffer">Whether the message comes in an output buffer, which is never combined with a previous one</param>
    internal void PlatformMessage(MessageTypeFlags type, string message, FakeCode? relatedCode, bool isOutputBuffer = false)
    {
        if (!type.HasFlag(MessageTypeFlags.BinaryCodeReplyFlag) && (type & MessageTypeFlags.GenericMessage) != MessageTypeFlags.GenericMessage &&
            (type & MessageTypeFlags.LogOff) == MessageTypeFlags.LogOff)
        {
            // Not for the SBC
            return;
        }
        if (!_connected || IsReplyToCodeOfEndedConnection(type))
        {
            return;
        }

        if (!isOutputBuffer && _gcodeReply.Count > 0)
        {
            var last = _gcodeReply[^1];
            if (!last.isOutputBuffer && last.text.Length > 0 && last.type == type && type.HasFlag(MessageTypeFlags.PushFlag))
            {
                // Try to save some space by combining segments that have the Push flag set
                last.text.Append(message);
                return;
            }
        }
        _gcodeReply.Add((type, new StringBuilder(message), relatedCode, isOutputBuffer));
    }

    /// <summary>
    /// Run the test handler of a code
    /// </summary>
    /// <param name="code">Code to handle</param>
    /// <returns>Reply or null if there is no handler or it falls back to the emulated behaviour</returns>
    internal FakeReply? RunCodeHandler(FakeCode code)
    {
        if (_codeHandlers.TryGetValue(code.Command, out Func<FakeCode, FakeReply?>? handler))
        {
            return handler(code);
        }
        return _anyCodeHandler?.Invoke(code);
    }

    /// <summary>
    /// Record that the main task started a code
    /// </summary>
    /// <param name="code">Code being executed</param>
    /// <param name="printing">Whether a print is being processed</param>
    internal void LogExecutedCode(FakeCode code, bool printing)
    {
        code.ExecutedTimestamp = Stopwatch.GetTimestamp();
        code.ExecutedWhilePrinting = printing;
        _executedCodes.Add(code);
    }

    /// <summary>
    /// Record something the fake does not emulate
    /// </summary>
    /// <param name="description">Description</param>
    internal void LogUnemulated(string description) => _unemulated.Add(description);
    #endregion

    #region Read functions
    /// <inheritdoc />
    public int PacketsToRead
    {
        get
        {
            lock (_lock)
            {
                return _rxPackets.Count;
            }
        }
    }

    /// <inheritdoc />
    public PacketHeader? ReadNextPacket()
    {
        lock (_lock)
        {
            if (_rxIndex >= _rxPackets.Count)
            {
                return null;
            }

            _currentPacket = _rxPackets[_rxIndex++];
            return new PacketHeader
            {
                Request = (ushort)_currentPacket.Request,
                Id = _currentPacket.Id,
                ResendPacketId = _currentPacket.ResendRequest?.Id ?? _currentPacket.Tag
            };
        }
    }

    /// <summary>
    /// Get the packet being read and check its type
    /// </summary>
    /// <param name="requests">Expected packet types</param>
    /// <returns>Current packet</returns>
    private FakePacket CurrentPacket(params FirmwareRequest[] requests)
    {
        lock (_lock)
        {
            if (_currentPacket is null || !requests.Contains(_currentPacket.Request))
            {
                throw new InvalidOperationException($"Expected a {string.Join('/', requests)} packet but got {_currentPacket?.Request.ToString() ?? "none"}");
            }
            return _currentPacket;
        }
    }

    /// <inheritdoc />
    public void ReadObjectModel(out ReadOnlySpan<byte> json) => json = Encoding.UTF8.GetBytes(CurrentPacket(FirmwareRequest.ObjectModel).Text);

    /// <inheritdoc />
    public void ReadCodeBufferUpdate(out ushort bufferSpace) => bufferSpace = CurrentPacket(FirmwareRequest.CodeBufferUpdate).BufferSpace;

    /// <inheritdoc />
    public void ReadMessage(out MessageTypeFlags messageType, out string reply)
    {
        FakePacket packet = CurrentPacket(FirmwareRequest.Message);
        messageType = packet.MessageType;
        reply = packet.Text;
    }

    /// <inheritdoc />
    public void ReadMacroRequest(out CodeChannel channel, out bool isSystemMacro, out string filename)
    {
        // LinkService passes this flag on as fromCode, which is what RRF writes into the packet
        FakePacket packet = CurrentPacket(FirmwareRequest.ExecuteMacro);
        channel = packet.Channel;
        isSystemMacro = packet.IsFromCode;
        filename = packet.Text;
    }

    /// <inheritdoc />
    public void ReadAbortFile(out CodeChannel channel, out bool abortAll, out bool jobCancelled)
    {
        FakePacket packet = CurrentPacket(FirmwareRequest.AbortFile);
        channel = packet.Channel;
        abortAll = packet.AbortAll;
        jobCancelled = packet.JobCancelled;
    }

    /// <inheritdoc />
    public void ReadPrintPaused(out uint filePosition, out uint filePosition2, out PrintPausedReason reason)
    {
        FakePacket packet = CurrentPacket(FirmwareRequest.PrintPaused);
        filePosition = packet.FilePosition;
        filePosition2 = packet.FilePosition2;
        reason = packet.PauseReason;
    }

    /// <inheritdoc />
    public void ReadCodeChannel(out CodeChannel channel) => channel = CurrentPacket(FirmwareRequest.Locked, FirmwareRequest.WaitForAcknowledgement, FirmwareRequest.MacroFileClosed, FirmwareRequest.MessageAcknowledged).Channel;

    /// <inheritdoc />
    public void ReadFileChunkRequest(out string filename, out uint offset, out int maxLength) => throw new NotSupportedException("The fake firmware does not request files");

    /// <inheritdoc />
    public void ReadEvaluationResult(out CodeChannel? channel, out string expression, out object? result)
    {
        FakePacket packet = CurrentPacket(FirmwareRequest.EvaluationResult, FirmwareRequest.VariableResult);
        channel = packet.Channel;
        expression = packet.Text;
        result = packet.Value;
    }

    /// <inheritdoc />
    public void ReadDoCode(out CodeChannel channel, out string code)
    {
        FakePacket packet = CurrentPacket(FirmwareRequest.DoCode);
        channel = packet.Channel;
        code = packet.Text;
    }

    /// <inheritdoc />
    public void ReadCheckFileExists(out string filename) => filename = CurrentPacket(FirmwareRequest.CheckFileExists).Text;

    /// <inheritdoc />
    public void ReadDeleteFileOrDirectory(out string filename) => filename = CurrentPacket(FirmwareRequest.DeleteFileOrDirectory).Text;

    /// <inheritdoc />
    public void ReadGetFileList(out string directory, out uint startIndex, out uint maxLength) => throw new NotSupportedException("The fake firmware does not request files");

    /// <inheritdoc />
    public void ReadOpenFile(out string filename, out bool forWriting, out bool append, out long preAllocSize) => throw new NotSupportedException("The fake firmware does not request files");

    /// <inheritdoc />
    public void ReadSeekFile(out uint handle, out long offset) => throw new NotSupportedException("The fake firmware does not request files");

    /// <inheritdoc />
    public void ReadTruncateFile(out uint handle) => throw new NotSupportedException("The fake firmware does not request files");

    /// <inheritdoc />
    public void ReadFileRequest(out uint handle, out int maxLength) => throw new NotSupportedException("The fake firmware does not request files");

    /// <inheritdoc />
    public void ReadWriteRequest(out uint handle, out ReadOnlySpan<byte> data) => throw new NotSupportedException("The fake firmware does not request files");

    /// <inheritdoc />
    public void ReadCloseFile(out uint handle) => throw new NotSupportedException("The fake firmware does not request files");

    /// <inheritdoc />
    public void DumpMalformedPacket() { }

    /// <inheritdoc />
    public void ResendPacket(PacketHeader packet, out DuetControlServer.Link.Protocol.SbcRequests.Request sbcRequest)
    {
        lock (_lock)
        {
            FakeSbcRequest original = CurrentPacket(FirmwareRequest.ResendPacket).ResendRequest ?? throw new ArgumentException($"Firmware requested resend for invalid packet #{packet.ResendPacketId}");
            AddRequest(original.CloneForResend());
            if (original.Request != SbcRequest.LockAllMovementSystemsAndWaitForStandstill)
            {
                _requestsBeingResent.Add(original.Request);
            }
            sbcRequest = original.Request;
        }
    }

    /// <inheritdoc />
    public bool IsBeingResent(DuetControlServer.Link.Protocol.SbcRequests.Request sbcRequest)
    {
        lock (_lock)
        {
            return _requestsBeingResent.Contains(sbcRequest);
        }
    }
    #endregion

    #region Write functions
    /// <summary>
    /// Queue a request for the next transfer
    /// </summary>
    /// <param name="request">Request to queue</param>
    /// <returns>Whether the request could be written</returns>
    private bool AddRequest(FakeSbcRequest request)
    {
        lock (_lock)
        {
            // Don't send a new request if another one of the same type is still pending, see SPI.cs
            if (_requestsBeingResent.Contains(request.Request) && !RequestsWithoutResendCheck.Contains(request.Request))
            {
                return false;
            }

            request.Id = (ushort)_incoming.Count;
            _incoming.Add(request);
            return true;
        }
    }

    /// <inheritdoc />
    public bool WriteEmergencyStop(ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.EmergencyStop, Tag = tag });

    /// <inheritdoc />
    public bool WriteReset(ushort tag)
    {
        lock (_lock)
        {
            // SPI.cs discards the other packets of this transfer
            _incoming.Clear();
            return AddRequest(new FakeSbcRequest { Request = SbcRequest.Reset, Tag = tag });
        }
    }

    /// <inheritdoc />
    public bool WriteCode(DuetControlServer.Commands.Code code, ushort tag)
    {
        lock (_lock)
        {
            if (_requestsBeingResent.Contains(SbcRequest.Code))
            {
                return false;
            }
            return AddRequest(new FakeSbcRequest { Request = SbcRequest.Code, Channel = code.Channel, Code = new FakeCode(code, _maxCodeLength), Tag = tag });
        }
    }

    /// <inheritdoc />
    public bool WriteGetObjectModel(string key, string flags, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.GetObjectModel, Text = key, Argument = flags, Tag = tag });

    /// <inheritdoc />
    public LinkCapabilities SupportedLinkCapabilities { get; set; } = LinkCapabilities.All;

    /// <inheritdoc />
    public bool WriteActivateLinkCapabilities(LinkCapabilities capabilities, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.ActivateLinkCapabilities, LinkCapabilities = capabilities, Tag = tag });

    /// <inheritdoc />
    public bool WritePrintFileInfo(GCodeFileInfo info, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.SetPrintFileInfo, Text = info.FileName, Tag = tag });

    /// <inheritdoc />
    public bool WritePrintStopped(PrintStoppedReason reason, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.PrintStopped, PrintStoppedReason = reason, Tag = tag });

    /// <inheritdoc />
    public bool WriteMacroCompleted(CodeChannel channel, bool error, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.MacroCompleted, Channel = channel, Flag = error, Tag = tag });

    /// <inheritdoc />
    public bool WriteLockAllMovementSystemsAndWaitForStandstill(CodeChannel channel, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.LockAllMovementSystemsAndWaitForStandstill, Channel = channel, Tag = tag });

    /// <inheritdoc />
    public bool WriteUnlock(CodeChannel channel, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.Unlock, Channel = channel, Tag = tag });

    /// <inheritdoc />
    public bool WriteFileChunk(Span<byte> data, long fileLength, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.FileChunk, Tag = tag });

    /// <inheritdoc />
    public bool WriteEvaluateExpression(CodeChannel channel, string expression, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.EvaluateExpression, Channel = channel, Text = expression, Tag = tag });

    /// <inheritdoc />
    public bool WriteMessage(MessageTypeFlags flags, string message, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.Message, Channel = CodeChannel.Unknown, MessageFlags = flags, Text = message, Tag = tag });

    /// <inheritdoc />
    public bool WriteMacroStarted(CodeChannel channel, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.MacroStarted, Channel = channel, Tag = tag });

    /// <inheritdoc />
    public bool WriteInvalidateChannel(CodeChannel channel, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.InvalidateChannel, Channel = channel, Tag = tag });

    /// <inheritdoc />
    public bool WriteSetVariable(CodeChannel channel, bool createVariable, string varName, string expression, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.SetVariable, Channel = channel, Flag = createVariable, Text = varName, Argument = expression, Tag = tag });

    /// <inheritdoc />
    public bool WriteDeleteLocalVariable(CodeChannel channel, string varName, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.DeleteLocalVariable, Channel = channel, Text = varName, Tag = tag });

    /// <inheritdoc />
    public bool WriteCheckFileExistsResult(bool exists, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.CheckFileExistsResult, Flag = exists, Tag = tag });

    /// <inheritdoc />
    public bool WriteFileDeleteResult(bool success, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.FileDeleteResult, Flag = success, Tag = tag });

    /// <inheritdoc />
    public bool WriteFileListResult(IList<FileSystemInfo> entries, bool endOfList, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.FileListResult, Flag = endOfList, Tag = tag });

    /// <inheritdoc />
    public bool WriteOpenFileResult(uint fileHandle, long length, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.OpenFileResult, Tag = tag });

    /// <inheritdoc />
    public bool WriteFileReadResult(Span<byte> data, int bytesRead, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.FileReadResult, Tag = tag });

    /// <inheritdoc />
    public bool WriteFileWriteResult(bool success, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.FileWriteResult, Flag = success, Tag = tag });

    /// <inheritdoc />
    public bool WriteFileSeekResult(bool success, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.FileSeekResult, Flag = success, Tag = tag });

    /// <inheritdoc />
    public bool WriteFileTruncateResult(bool success, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.FileTruncateResult, Flag = success, Tag = tag });

    /// <inheritdoc />
    public bool WriteSetLastCodeResult(CodeChannel channel, CodeResult result, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.SetLastCodeResult, Channel = channel, CodeResult = result, Tag = tag });

    /// <inheritdoc />
    public bool WriteObjectModelKeyChanged(string key, ushort tag) => AddRequest(new FakeSbcRequest { Request = SbcRequest.ObjectModelKeyChanged, Text = key, Tag = tag });
    #endregion
}
