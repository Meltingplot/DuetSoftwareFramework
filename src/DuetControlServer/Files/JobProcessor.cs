using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetControlServer.Utility;
using Nito.AsyncEx;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Code = DuetControlServer.Commands.Code;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using DuetControlServer.Codes;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Codes.Meta;
using DuetControlServer.Link;
using Microsoft.Extensions.Logging;

namespace DuetControlServer.Files;

/// <summary>
/// Main class dealing with job files
/// </summary>
[DiagnosticsPriority(-1)]
public class JobProcessor : BackgroundService, IAsyncDiagnostics
{
    /// <summary>
    /// Index of the pause restore point in the object model, matching PauseRestorePointNumber in RepRapFirmware
    /// </summary>
    private const int PauseRestorePointIndex = 1;

    // Private fields
    private readonly CodeProcessor _codeProcessor;
    private readonly CodeFactory _codeFactory;
    private readonly EventLogger _eventLogger;
    private readonly Expressions _expressions;
    private readonly FileFactory _fileFactory;
    private readonly Parser.FileInfoParser _fileInfoParser;
    private readonly LinkInterface _linkInterface;
    private readonly Model.ObjectModel _model;
    private readonly ILogger<JobProcessor> _logger;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly IOptions<Settings> _settings;

    /// <summary>
    /// Constructor of this class
    /// </summary>
    /// <param name="codeFactory">Code factory</param>
    /// <param name="codeProcessor">Code processor</param>
    /// <param name="eventLogger">Event logger</param>
    /// <param name="expressions">Expressions</param>
    /// <param name="fileFactory">File factory</param>
    /// <param name="fileInfoParser">File info parser</param>
    /// <param name="linkInterface">Link interface</param>
    /// <param name="model">Object Model</param>
    /// <param name="lifetime">Host application lifetime</param>
    /// <param name="logger">Logger</param>
    /// <param name="settings">Settings</param>
    public JobProcessor(CodeFactory codeFactory,
        CodeProcessor codeProcessor,
        EventLogger eventLogger,
        Expressions expressions,
        FileFactory fileFactory,
        Parser.FileInfoParser fileInfoParser,
        LinkInterface linkInterface,
        Model.ObjectModel model,
        IHostApplicationLifetime lifetime,
        ILogger<JobProcessor> logger,
        IOptions<Settings> settings)
    {
        _codeFactory = codeFactory;
        _codeProcessor = codeProcessor;
        _eventLogger = eventLogger;
        _expressions = expressions;
        _fileFactory = fileFactory;
        _fileInfoParser = fileInfoParser;
        _linkInterface = linkInterface;
        _model = model;
        _lifetime = lifetime;
        _logger = logger;
        _settings = settings;

        _resume = new(_lock);
        _finished = new(_lock);
        _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);
    }

    /// <summary>
    /// Lock around the print class
    /// </summary>
    private readonly AsyncLock _lock = new();

    /// <summary>
    /// Lock this class
    /// </summary>
    /// <returns>Disposable lock</returns>
    public IDisposable Lock() => _lock.Lock(_lifetime.ApplicationStopping);

    /// <summary>
    /// Lock this class
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Disposable lock</returns>
    public IDisposable Lock(CancellationToken cancellationToken) => _lock.Lock(cancellationToken);

    /// <summary>
    /// Lock this class asynchronously
    /// </summary>
    /// <returns>Disposable lock</returns>
    public AwaitableDisposable<IDisposable> LockAsync() => _lock.LockAsync(_lifetime.ApplicationStopping);

    /// <summary>
    /// Lock this class asynchronously
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Disposable lock</returns>
    public AwaitableDisposable<IDisposable> LockAsync(CancellationToken cancellationToken) => _lock.LockAsync(cancellationToken);

    /// <summary>
    /// Condition to trigger when the print is supposed to resume
    /// </summary>
    private readonly AsyncConditionVariable _resume;

    /// <summary>
    /// Condition to trigger when the print has finished
    /// </summary>
    private readonly AsyncConditionVariable _finished;

    /// <summary>
    /// First job file being read from
    /// </summary>
    private CodeFile? _file;

    /// <summary>
    /// Second job file being read from
    /// </summary>
    private CodeFile? _file2;

    /// <summary>
    /// Number of active job file streams. Two while the job file is forked, else one
    /// </summary>
    public int NumJobStreams => (_file2 is not null) ? 2 : 1;

    /// <summary>
    /// Second job task (if any)
    /// </summary>
    private Task? _secondFileTask;

    /// <summary>
    /// Internal cancellation token source used to cancel pending codes when necessary
    /// </summary>
    private CancellationTokenSource _cancellationTokenSource;

    /// <summary>
    /// Indicates if a file has been selected for printing
    /// </summary>
    public bool IsFileSelected => _file is not null;

    /// <summary>
    /// Indicates if a print is live
    /// </summary>
    public bool IsProcessing { get; private set; }

    /// <summary>
    /// Indicates if a job is running, from its start until it has ended and including any pauses, like RRF's PrintMonitor::IsPrinting
    /// </summary>
    /// <remarks>
    /// This is volatile to allow fast access without locking the class first
    /// </remarks>
    public bool IsJobRunning
    {
        get => _isJobRunning;
        private set => _isJobRunning = value;
    }
    private volatile bool _isJobRunning;

    /// <summary>
    /// Indicates if a file is being simulated
    /// </summary>
    /// <remarks>
    /// This is volatile to allow fast access without locking the class first
    /// </remarks>
    public bool IsSimulating
    {
        get => _isSimulating;
        private set => _isSimulating = value;
    }
    private volatile bool _isSimulating;

    /// <summary>
    /// Whether the simulated time is written back to the file when a simulation completes (cleared by M37 F0)
    /// </summary>
    public bool UpdateSimulatedTime { get; set; } = true;

    /// <summary>
    /// Indicates if the file print has been paused
    /// </summary>
    public bool IsPaused { get; private set; }

    /// <summary>
    /// Indicates if the file print has been cancelled
    /// </summary>
    public bool IsCancelled { get; private set; }

    /// <summary>
    /// Indicates if the print has been stopped by M0/M1/M2, in which case RRF has already run stop.g
    /// </summary>
    /// <remarks>
    /// This is volatile to allow fast access without locking the class first
    /// </remarks>
    public bool IsStoppedByCode
    {
        get => _isStoppedByCode;
        private set => _isStoppedByCode = value;
    }
    private volatile bool _isStoppedByCode;

    /// <summary>
    /// Indicates if the file print has been aborted
    /// </summary>
    public bool IsAborted { get; private set; }

    /// <summary>
    /// Defines the file position to be set by the Print task on pause
    /// </summary>
    private long? _pausePosition;

    /// <summary>
    /// Defines the second file position to be set by the Print task on pause
    /// </summary>
    private long? _pausePosition2;

    /// <summary>
    /// Reason why the print has been paused
    /// </summary>
    private PrintPausedReason _pauseReason;

    /// <summary>
    /// Set when a resume arrives while the file tasks may still be draining towards the pause, so it is not lost.
    /// Each file task consumes its own flag instead of waiting for a resume that already happened
    /// </summary>
    private bool _resumePending, _resumePending2;

    /// <summary>
    /// Get the current file position
    /// </summary>
    /// <param name="motionSystem">Motion system</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>File position</returns>
    public async Task<long> GetFilePositionAsync(int motionSystem, CancellationToken cancellationToken)
    {
        if (_file is not null && motionSystem == 0)
        {
            using (await _file.LockAsync(cancellationToken))
            {
                return _file.Position;
            }
        }

        if (_file2 is not null && motionSystem == 1)
        {
            using (await _file2.LockAsync(cancellationToken))
            {
                return _file2.Position;
            }
        }

        return 0;
    }

    /// <summary>
    /// Set the current file position
    /// </summary>
    /// <param name="motionSystem">Motion system</param>
    /// <param name="filePosition">New file position</param>
    /// <param name="lastGCode">Modal G0/G1/G2/G3 command in effect at the new file position, or -1 if unknown</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Task that completes when the firmware has processed the variable requests of the rewind, to be awaited after releasing the lock</returns>
    /// <remarks>
    /// The returned task must not be awaited while this class is locked, because the link task needs that lock to abort or pause a job
    /// before it gets to send the variable requests
    /// </remarks>
    public async Task<Task> SetFilePositionAsync(int motionSystem, long filePosition, int lastGCode = -1, CancellationToken cancellationToken = default)
    {
        Task variablesRewound = Task.CompletedTask;
        if (_file is not null && motionSystem == 0)
        {
            using (await _file.LockAsync(cancellationToken))
            {
                variablesRewound = _file.Rewind(filePosition, cancellationToken);
                _file.LastGCode = lastGCode;
            }
        }

        if (_file2 is not null && motionSystem == 1)
        {
            using (await _file2.LockAsync(cancellationToken))
            {
                variablesRewound = _file2.Rewind(filePosition, cancellationToken);
                _file2.LastGCode = lastGCode;
            }
        }
        _codeProcessor.ResolveSyncRequestsAfter(filePosition);
        return variablesRewound;
    }

    /// <summary>
    /// Returns the length of the file being printed in bytes
    /// </summary>
    public long FileLength => _file is not null ? _file.Length : 0;

    /// <summary>
    /// Select a new file to print asynchronously
    /// </summary>
    /// <param name="virtualFile">File to print</param>
    /// <param name="physicalFile">Physical file to print</param>
    /// <param name="simulating">Whether the file is being simulated</param>
    /// <param name="fromJobFile">Whether RRF has executed the M23 or M32 of the job file being printed that selects this file</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Task that completes when the firmware has been told about the file, to be awaited after releasing the lock</returns>
    /// <exception cref="ArgumentException">The name of the file is too long or the file is too big</exception>
    /// <remarks>
    /// This class has to be locked when this method is called
    /// </remarks>
    public async Task<Task> SelectFileAsync(string virtualFile, string physicalFile, bool simulating = false, bool fromJobFile = false, CancellationToken cancellationToken = default)
    {
        if (fromJobFile && IsFileSelected && _file!.IsClosed)
        {
            // The job has been aborted or cancelled since RRF executed the code, which has ended the print that the code started in RRF as well.
            // The next file goes with that job, as in Abort and Cancel
            return Task.CompletedTask;
        }

        GCodeFileInfo info = await ParseFileToPrintAsync(physicalFile);
        CodeFile file = _fileFactory.Create(virtualFile, physicalFile, CodeChannel.File);

        // A file being printed may start another file print
        if (IsFileSelected)
        {
            if (fromJobFile)
            {
                // RRF has executed the M23 or M32 of the job file that selects this file. M32 replaces the file being printed (GCodes2.cpp:1131-1190) and DSF
                // ends the job at M23 as well, so no more codes are read from it. The print loop starts this file or selects it when the task of that file has
                // ended, which waits for a resume first if RRF has paused meanwhile. Waiting for that task here would deadlock, because the code selecting this
                // file is still being executed
                _cancellationTokenSource.Cancel();
                _cancellationTokenSource.Dispose();
                _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);

                _file!.Close();
                _file2?.Close();

                _pendingFile = file;
                _pendingFileInfo = info;
                _pendingFileSimulating = simulating;
                return Task.CompletedTask;
            }
            Cancel();
            await _finished.WaitAsync(_lifetime.ApplicationStopping);
        }

        return await ApplyFileSelectionAsync(file, info, simulating, cancellationToken);
    }

    /// <summary>
    /// Analyze a file to print and check that it can be printed
    /// </summary>
    /// <param name="physicalFile">Physical file to print</param>
    /// <returns>Information about the file</returns>
    /// <exception cref="ArgumentException">The name of the file is too long or the file is too big</exception>
    public async Task<GCodeFileInfo> ParseFileToPrintAsync(string physicalFile)
    {
        // Analyze the file. RRF keeps its path for the object model and resurrect.g and cannot hold a longer one
        GCodeFileInfo info = await _fileInfoParser.ParseAsync(physicalFile, true);
        if (Encoding.UTF8.GetByteCount(info.FileName) > Consts.MaxFilePathLength)
        {
            throw new ArgumentException($"Filename too long (max {Consts.MaxFilePathLength} bytes)");
        }
        if (info.Size > uint.MaxValue)
        {
            // RepRapFirmware has 32-bit file positions, which it reports back when the job is paused, and does not take larger files either
            throw new ArgumentException($"File too big (max {uint.MaxValue} bytes)");
        }
        return info;
    }

    /// <summary>
    /// Apply a new file selection and tell the firmware about it
    /// </summary>
    /// <param name="file">File to print</param>
    /// <param name="info">Information about the file</param>
    /// <param name="simulating">Whether the file is being simulated</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Task that completes when the firmware has been told about the file, to be awaited after releasing the lock</returns>
    private async Task<Task> ApplyFileSelectionAsync(CodeFile file, GCodeFileInfo info, bool simulating, CancellationToken cancellationToken = default)
    {
        // Update the state
        IsCancelled = IsAborted = IsStoppedByCode = false;
        IsSimulating = simulating;
        _file = file;
        _pausePosition = _pausePosition2 = null;

        // Update the object model
        using (await _model.AccessReadWriteAsync())
        {
            _model.Job.File.Assign(info);
        }

        // Notify RepRapFirmware and start processing the file in the background
        _logger.LogInformation("Selected file {File}", file.FilePath.Virtual);
        return await _linkInterface.SetPrintFileInfo(info, cancellationToken);
    }

    /// <summary>
    /// File selected by the job file being printed, started when the current print has ended
    /// </summary>
    private CodeFile? _pendingFile;

    /// <summary>
    /// Information about the file waiting to be printed
    /// </summary>
    private GCodeFileInfo? _pendingFileInfo;

    /// <summary>
    /// Whether the file waiting to be printed is going to be simulated
    /// </summary>
    private bool _pendingFileSimulating;

    /// <summary>
    /// Whether the print loop may start the next print without waiting for a resume request.
    /// While a file is pending, this is set when RRF has started its print, i.e. has executed the M32 that selected it or an M24 after it
    /// </summary>
    private bool _startPendingFile;

    /// <summary>
    /// Fork the file being processed to execute concurrently
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Message result</returns>
    /// <remarks>
    /// This class must not be locked when this method is called. Copying the channel state takes the channel
    /// locks, which the link task holds while it waits for this class to abort or pause a job
    /// </remarks>
    public async Task<Message> ForkAsync(CancellationToken cancellationToken)
    {
        using (await LockAsync(cancellationToken))
        {
            if (_file is null)
            {
                return new Message(MessageType.Error, "No file is selected");
            }

            // Ignore the command if already forked
            if (_file2 is not null)
            {
                return new Message();
            }
        }

        // Copy the stack in case this is invoked from a macro file.
        // We need to pass the macro file position as well if applicable to resume the second macro file from the right position
        await _linkInterface.CopyStateAsync(CodeChannel.File, CodeChannel.File2, cancellationToken);

        using (await LockAsync(cancellationToken))
        {
            if (_file is not null && _file2 is null)
            {
                // Start printing using the second file channel if applicable.
                // Lock the file here because the copy constructor copies the parser state, which the reader changes while it holds this lock
                using (await _file.LockAsync(cancellationToken))
                {
                    _file2 = _fileFactory.Create(_file, CodeChannel.File2);
                }
            }
        }
        return new Message();
    }

    /// <summary>
    /// Start the second file job if applicable
    /// </summary>
    public void StartSecondJob()
    {
        if (IsProcessing && _file2 is not null && _secondFileTask is null)
        {
            _secondFileTask = DoFilePrint(_file2);
        }
    }

    /// <summary>
    /// Check if the object model reports that RRF is pausing, i.e. running pause.g before it reports the pause
    /// </summary>
    /// <returns>Whether RRF is pausing</returns>
    private async Task<bool> IsFirmwarePausingAsync()
    {
        using (await _model.AccessReadOnlyAsync(_lifetime.ApplicationStopping))
        {
            return _model.State.Status == MachineStatus.Pausing;
        }
    }

    /// <summary>
    /// Check if a code ends the file it comes from once RRF has executed it: M0/M1/M2 stop the print (GCodes2.cpp:787-806), M32 replaces
    /// the file being printed (GCodes2.cpp:1131-1190), and DSF ends the job at M23 as well (see SelectFileAsync)
    /// </summary>
    /// <param name="code">Code read from the file</param>
    /// <returns>Whether the code ends the file</returns>
    private static bool EndsFile(Code code) => code.Type == CodeType.MCode && code.MajorNumber is 0 or 1 or 2 or 23 or 32;

    /// <summary>
    /// Print from the given file and send resulting codes to the specified channel
    /// </summary>
    /// <param name="file">File to read from</param>
    /// <returns>Asynchronous task</returns>
    private async Task DoFilePrint(CodeFile file)
    {
        // Get the cancellation token and drop a stale pending resume from before this task started
        CancellationToken cancellationToken;
        using (await LockAsync())
        {
            cancellationToken = _cancellationTokenSource.Token;
            if (file.Channel == CodeChannel.File)
            {
                _resumePending = false;
            }
            else
            {
                _resumePending2 = false;
            }
        }

        // Use a code pool for print files
        Queue<Code> codePool = new();
        for (int i = 0; i < Math.Max(_settings.Value.BufferedPrintCodes, 1); i++)
        {
            codePool.Enqueue(_codeFactory.Create());
        }

        // Copy the full stack and assign the job file so flush requests are properly handled
        _codeProcessor.SetJobFile(file.Channel, file);

        // Process the file being printed
        Queue<Code> codes = new();
        long currentFilePosition = file.Position;
        bool readFailed = false;
        do
        {
            // Fill up the code buffer, but do not read past a code that ends the file before it is done. The codes after it are not part of the print,
            // and a pause before RRF has executed it drops it, so this file has to send it again after the resume
            while (!codes.Any(EndsFile) && codePool.TryDequeue(out Code? sharedCode))
            {
                // Stop reading codes if the print has been paused or aborted
                using (await LockAsync())
                {
                    if (IsPaused || IsAborted)
                    {
                        cancellationToken = _cancellationTokenSource.Token;
                        codePool.Enqueue(sharedCode);
                        break;
                    }
                }

                // Try to read the next code
                Code? readCode = null;
                try
                {
                    try
                    {
                        readCode = await file.ReadCodeAsync(sharedCode);
                        if (readCode is null)
                        {
                            codePool.Enqueue(sharedCode);
                            break;
                        }
                        readCode.CancellationToken = cancellationToken;
                    }
                    catch
                    {
                        codePool.Enqueue(sharedCode);
                        throw;
                    }

                    readCode.Flags |= CodeFlags.Asynchronous;
                    codes.Enqueue(readCode);
                    await readCode.ExecuteAsync();
                }
                catch (Exception e)
                {
                    using (await LockAsync())
                    {
                        if (!IsAborted)
                        {
                            if (e is not OperationCanceledException)
                            {
                                if (e is AggregateException ae)
                                {
                                    e = ae.InnerException!;
                                }
                                await _eventLogger.LogOutputAsync(MessageType.Error, $"in file {Path.GetFileName(file.FilePath.Physical)} line {readCode?.LineNumber ?? file.LineNumber}: {e.Message}");
                                _logger.LogError(e, "Error in job file (channel {Channel}) line {LineNumber}: {Message}", file.Channel, readCode?.LineNumber ?? file.LineNumber, e.Message);
                            }

                            // Stop reading, but let the codes before the failing line finish, as RRF executes them before it reads that line.
                            // Aborting the job now would cancel them, so it is aborted when they are done
                            file.Close();
                            readFailed = true;
                        }
                    }
                }
            }

            // Is there anything more to do?
            if (codes.TryDequeue(out Code? code))
            {
                try
                {
                    try
                    {
                        // Logging of regular messages is done by the code itself, no need to take care of it here
                        await code.Task;

                        // Keep track of the file position. Comments are resolved internally and finish even when the
                        // print is paused, so they must not advance the position past the point RRF actually stopped at
                        if (!code.IsNonFirmwareComment)
                        {
                            currentFilePosition = (code.FilePosition ?? 0L) + (code.Length ?? 0L);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Code has been cancelled, don't log this. This can happen when the file being printed is exchanged, when a
                        // pausable macro is interrupted, or when a code interceptor attempted to intercept a code on an inactive channel
                    }
                    catch (Exception e)
                    {
                        if (e is AggregateException ae)
                        {
                            e = ae.InnerException!;
                        }
                        await _eventLogger.LogOutputAsync(MessageType.Error, $"in file {Path.GetFileName(file.FilePath.Physical)} line {code.LineNumber ?? 0}: {e.Message}");
                        _logger.LogError(e, "Error in job file (channel {Channel}) line {LineNumber}: {Message}", file.Channel, code.LineNumber ?? 0, e.Message);
                    }
                }
                finally
                {
                    // Code has finished, add it back to the code pool
                    codePool.Enqueue(code);
                }
            }
            else
            {
                if (readFailed)
                {
                    readFailed = false;
                    using (await LockAsync())
                    {
                        Abort();
                    }
                }

                // Resolve pending sync requests waiting for this particular file channel
                _codeProcessor.PurgeSyncRequestsFor(file);

                // Flush one last time in case plugins inserted codes at the end of a print file.
                // Do this only if the job finished successfully, else we may get stuck in a deadlock
                try
                {
                    await _codeProcessor.FlushAsync(file);
                }
                catch (OperationCanceledException)
                {
                    // ignored
                }

                // Codes complete when the firmware has queued them, so it may still be executing moves
                // from this file that a pause can rewind into. Wait for them to finish before treating
                // the job as complete, else a late pause notification would hit an already closed job
                bool waitForMoves;
                using (await LockAsync())
                {
                    waitForMoves = !IsPaused && !IsAborted && !file.IsClosed;
                }
                if (waitForMoves)
                {
                    try
                    {
                        Code waitCode = _codeFactory.Create();
                        waitCode.Channel = file.Channel;
                        waitCode.Type = CodeType.MCode;
                        waitCode.MajorNumber = 400;
                        await waitCode.ExecuteAsync();

                        // A pause deferred behind that wait executes the moment it completes and its pause
                        // notification trails the M400 reply on the link, so process past it before deciding
                        await _model.WaitForFullUpdateAsync(_lifetime.ApplicationStopping);

                        // RRF reports a pause only once pause.g has run (GCodes4.cpp:584-599), so a pause that it takes after that wait is
                        // still in progress while it reports pausing. Wait until it is done, and for one more update to process its notification
                        if (await IsFirmwarePausingAsync())
                        {
                            do
                            {
                                await _model.WaitForFullUpdateAsync(_lifetime.ApplicationStopping);
                            }
                            while (await IsFirmwarePausingAsync());
                            await _model.WaitForFullUpdateAsync(_lifetime.ApplicationStopping);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // cancelled by a pause or abort arriving in the meantime, the checks below deal with it
                    }
                }

                // A rewind invalidates the read-ahead state and with it the modal G0/G1/G2/G3 command that Fanuc and
                // LaserWeb style files repeat, so pick up the one the firmware recorded with its pause restore point.
                // The pause notification arrives before the object model carries that restore point, hence the update
                // wait - which must not run under our own lock because the link task takes it to report a pause
                bool isPausing;
                using (await LockAsync())
                {
                    isPausing = IsPaused || (file.Channel == CodeChannel.File ? _resumePending : _resumePending2);
                }

                int pauseGCommandNumber = -1;
                if (isPausing)
                {
                    try
                    {
                        await _model.WaitForFullUpdateAsync(_lifetime.ApplicationStopping);
                        using (await _model.AccessReadOnlyAsync(_lifetime.ApplicationStopping))
                        {
                            int motionSystem = (file.Channel == CodeChannel.File) ? 0 : 1;
                            if (motionSystem < _model.Move.MotionSystems.Count && _model.Move.MotionSystems[motionSystem].RestorePoints.Count > PauseRestorePointIndex)
                            {
                                pauseGCommandNumber = _model.Move.MotionSystems[motionSystem].RestorePoints[PauseRestorePointIndex].GCommandNumber;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // shutting down, the rewind below falls back to no modal command
                    }
                }

                Task variablesRewound;
                using (await LockAsync())
                {
                    // The pending flag catches a task that is still draining when a resume already cleared IsPaused,
                    // else it would treat the job as finished without ever rewinding its file
                    if (IsPaused || (file.Channel == CodeChannel.File ? _resumePending : _resumePending2))
                    {
                        // Adjust the file position for this motion system. Each MS may have advanced its file
                        // independently between sync points, so rewind to the firmware-reported pause offset
                        // for this channel (falling back to the last code we executed if RRF didn't supply one)
                        long? msPausePosition = (file.Channel == CodeChannel.File) ? _pausePosition : _pausePosition2;
                        currentFilePosition = msPausePosition ?? currentFilePosition;
                        variablesRewound = await SetFilePositionAsync(file.Channel == CodeChannel.File ? 0 : 1, currentFilePosition, pauseGCommandNumber);
                        _codeProcessor.JobFileRewound(file.Channel, currentFilePosition);
                        _logger.LogInformation("Job on {Channel} has been paused at byte {Offset}, reason {PauseReason}", file.Channel, (msPausePosition is null) ? $"{currentFilePosition} (no fpos from firmware)" : currentFilePosition.ToString(), _pauseReason);

                        // Wait for the print to be resumed unless that already happened while we were still draining
                        IsProcessing = false;
                        if (file.Channel == CodeChannel.File ? _resumePending : _resumePending2)
                        {
                            IsPaused = false;
                        }
                        else
                        {
                            // While the job is paused its position is where this file carries on, which the firmware cannot tell
                            if (file.Channel == CodeChannel.File)
                            {
                                _model.PausedJobFilePosition = currentFilePosition;
                            }
                            try
                            {
                                await _resume.WaitAsync(_lifetime.ApplicationStopping);
                            }
                            finally
                            {
                                if (file.Channel == CodeChannel.File)
                                {
                                    _model.PausedJobFilePosition = -1L;
                                }
                            }
                        }

                        // Consume the pending resume of this channel in both cases so it cannot trigger a bogus second pause later
                        if (file.Channel == CodeChannel.File)
                        {
                            _resumePending = false;
                        }
                        else
                        {
                            _resumePending2 = false;
                        }

                        // A pause reported while this task waited has cancelled the token it took when it saw the first pause
                        cancellationToken = _cancellationTokenSource.Token;

                        // Reassign the file being printed unless the print is aborted
                        if (!IsAborted && !IsCancelled)
                        {
                            IsProcessing = true;
                            _codeProcessor.SetJobFile(file.Channel, file);
                        }
                    }
                    else
                    {
                        // No more codes available - print must have finished
                        break;
                    }
                }

                // Codes read after the rewind must not reach the firmware before its variable requests. Wait for them outside the lock,
                // because the link task takes it to report a pause or an abort before it gets to send them. A request that fails leaves
                // the local variables out of step with the file, so it ends the job as a read error does unless the file is closed already
                try
                {
                    await variablesRewound;
                }
                catch (Exception e)
                {
                    using (await LockAsync())
                    {
                        if (!file.IsClosed)
                        {
                            if (e is not OperationCanceledException)
                            {
                                await _eventLogger.LogOutputAsync(MessageType.Error, $"in file {Path.GetFileName(file.FilePath.Physical)}: {e.Message}");
                                _logger.LogError(e, "Failed to rewind the local variables of the job file (channel {Channel}): {Message}", file.Channel, e.Message);
                            }
                            Abort();
                        }
                    }
                }
            }
        } while (!_lifetime.ApplicationStopping.IsCancellationRequested);

        // No longer printing
        _codeProcessor.SetJobFile(file.Channel, null);
    }

    /// <summary>
    /// Wait for the firmware to stop the print after it has been told that the job file is complete.
    /// The firmware has the last word on that: a pause that starts before it gets there leaves the job paused at the end of the file,
    /// from where it can still be resumed or cancelled, so the job file must remain selected until the firmware reports that it is no longer printing
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Asynchronous task</returns>
    private async Task WaitForFirmwareToStopPrintAsync(CancellationToken cancellationToken)
    {
        do
        {
            await _model.WaitForFullUpdateAsync(cancellationToken);
            using (await LockAsync(cancellationToken))
            {
                if (IsAborted)
                {
                    break;
                }

                // No file task is left that could process a resume request
                if (IsPaused)
                {
                    IsProcessing = false;
                }
            }

            using (await _model.AccessReadOnlyAsync(cancellationToken))
            {
                if (_model.Job.Duration is null)
                {
                    break;
                }
            }
        } while (true);
    }

    /// <summary>
    /// Perform actual print jobs
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            do
            {
                // Wait for the next print to start
                bool startingNewPrint;
                using (await LockAsync(stoppingToken))
                {
                    // A file selected by the previous job is already waiting to be printed
                    if (!_startPendingFile)
                    {
                        await _resume.WaitAsync(stoppingToken);
                    }
                    _startPendingFile = false;

                    // A stop code cancels a selected job only once RRF has started its print (a code of the File channel, e.g. of start.g,
                    // GCodes.cpp:4120-4128) or while the job is paused or held (MCodeHandler.cs:123-152). It may close the file before the start code
                    // of the job has woken this loop, so the print still starts here and ends as stopped by that code, as when the loop came first
                    startingNewPrint = !_file!.IsClosed || IsStoppedByCode;
                    IsProcessing = IsJobRunning = startingNewPrint;
                }

                // Deal with the file print
                if (startingNewPrint)
                {
                    _logger.LogInformation("Starting file print");

                    // A print runs its file and the files that it chains to with M32 (see GoOnWithChainedFileAsync)
                    do
                    {
                        // The file input reader always starts un-forked and on motion system 0, mirroring RRF at the start of a print.
                        // A job that was cancelled may have left another motion system selected
                        _codeProcessor.SetFileStreamsForked(false);
                        _codeProcessor.ResetCommandedQueue();

                        // Start the main job
                        Task fileTask = DoFilePrint(_file);

                        // In case a forked print is supposed to start, start it here
                        using (await LockAsync(stoppingToken))
                        {
                            if (_file2 is not null && _secondFileTask is null)
                            {
                                _secondFileTask = DoFilePrint(_file2);
                            }
                        }

                        // Run the main job
                        await fileTask;

                        // Wait for the forked job to complete (if any)
                        Task? secondFileTask;
                        using (await LockAsync(stoppingToken))
                        {
                            secondFileTask = _secondFileTask;
                            _secondFileTask = null;
                        }

                        if (secondFileTask is not null)
                        {
                            await secondFileTask;
                        }
                    }
                    while (await GoOnWithChainedFileAsync(stoppingToken));

                    // Get the last print result. The files stop early if the application shuts down, so the job must not be reported as finished then
                    bool isCancelled, isAborted, isSimulating, updateSimulatedTime;
                    string physicalFileName;
                    using (await LockAsync(stoppingToken))
                    {
                        isCancelled = IsCancelled;
                        isAborted = IsAborted || _lifetime.ApplicationStopping.IsCancellationRequested;
                        isSimulating = IsSimulating;
                        updateSimulatedTime = UpdateSimulatedTime;
                        physicalFileName = _file.FilePath.Physical;
                    }

                    // Notify RRF
                    try
                    {
                        if (!isCancelled && !isAborted)
                        {
                            await _linkInterface.StopPrintAsync(PrintStoppedReason.NormalCompletion, stoppingToken);
                            await WaitForFirmwareToStopPrintAsync(stoppingToken);
                            using (await LockAsync(stoppingToken))
                            {
                                isCancelled = IsCancelled;
                                isAborted = IsAborted;
                            }
                        }

                        if (isCancelled)
                        {
                            // Prints are cancelled by M0/M1/M2 which is processed by RRF
                            _logger.LogInformation("Cancelled job file");
                        }
                        else if (isAborted)
                        {
                            await _linkInterface.StopPrintAsync(PrintStoppedReason.Abort, stoppingToken);
                            _logger.LogInformation("Aborted job file");
                        }
                        else
                        {
                            _logger.LogInformation("Finished job file");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // SPI link lost while attempting to notify RRF, don't attempt anything else next
                        isAborted = true;
                    }

                    // Update special fields that are not available in RRF. The file name is cleared right away too, because RRF does
                    // not report the end of a job when the connection has been lost
                    using (await _model.AccessReadWriteAsync(stoppingToken))
                    {
                        _model.Job.File.FileName = null;
                        _model.Job.File.CustomInfo.Clear();
                        _model.Job.LastFileAborted = isAborted;
                        _model.Job.LastFileCancelled = isCancelled;
                        _model.Job.LastFileSimulated = isSimulating;
                    }

                    // Update the last simulated time
                    if (isSimulating && updateSimulatedTime && !isAborted && !isCancelled)
                    {
                        // Wait for the simulation time to be available
                        int? lastDuration = null;
                        int upTime = 0;
                        while (!_lifetime.ApplicationStopping.IsCancellationRequested)
                        {
                            await _model.WaitForFullUpdateAsync(stoppingToken);
                            using (await _model.AccessReadOnlyAsync(stoppingToken))
                            {
                                if (_model.State.UpTime < upTime || _model.Job.LastDuration is not null)
                                {
                                    lastDuration = _model.Job.LastDuration;
                                    break;
                                }
                                upTime = _model.State.UpTime;
                            }
                        }

                        // Try to update the last simulated time
                        if (lastDuration > 0)
                        {
                            try
                            {
                                await _fileInfoParser.UpdateSimulatedTimeAsync(physicalFileName, lastDuration.Value, stoppingToken);
                            }
                            catch (Exception e) when (e is not OperationCanceledException)
                            {
                                // The file may have been deleted or may not be writable
                                _logger.LogWarning(e, "Failed to update simulation time of {File}", physicalFileName);
                            }
                        }
                        else
                        {
                            _logger.LogWarning("Failed to update simulation time because it was not set in the object model");
                        }
                    }
                }

                // Discard the File2 state that M606 copied if the job ended before RRF forked, else the next job cannot fork.
                // Do this before taking the job lock because the channel processors lock the channel before the job
                await _linkInterface.DiscardCopiedStateAsync(CodeChannel.File2, stoppingToken);

                Task fileInfoSent = Task.CompletedTask;
                using (await LockAsync(stoppingToken))
                {
                    // We are no longer printing a file...
                    _finished.NotifyAll();

                    // Dispose of the files
                    _file!.Dispose();
                    _file2?.Dispose();
                    _file = _file2 = null;

                    // End, un-forking the file input reader like RRF does when a print stops
                    _codeProcessor.SetFileStreamsForked(false);
                    IsProcessing = IsJobRunning = IsSimulating = IsPaused = false;

                    // Select the file that the job just finished asked for with M23 or M32
                    if (_pendingFile is not null)
                    {
                        fileInfoSent = await ApplyFileSelectionAsync(_pendingFile, _pendingFileInfo!, _pendingFileSimulating, stoppingToken);
                        _pendingFile = null;
                        _pendingFileInfo = null;
                    }
                }

                try
                {
                    await fileInfoSent;
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    // An emergency stop or a controller reset invalidates the request before it is sent and aborts the newly selected file as well
                }
            } while (!stoppingToken.IsCancellationRequested);
        }
        catch (OperationCanceledException)
        {
            // expected on shutdown
        }
    }

    /// <summary>
    /// Go on with the file that the file just printed has chained to with M32 (or M23 and M24), once RRF has started its print. RRF prints it in the
    /// same print: standalone RRF replaces the file being printed with it (GCodes.cpp:4075-4076), and in SBC mode StartPrinting gives the base frame of
    /// File the file ID of the print again (GCodes.cpp:4082, GCodeBuffer.cpp:422-430, GCodeMachineState.cpp:195-208). So the print neither ends nor stops
    /// processing in between, and an abort or a cancellation before the chained file starts ends the print as one during any other file does
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Whether the print goes on with the chained file</returns>
    private async Task<bool> GoOnWithChainedFileAsync(CancellationToken cancellationToken)
    {
        // Discard the File2 state that M606 copied if the file ended before RRF forked, as at the end of a print
        await _linkInterface.DiscardCopiedStateAsync(CodeChannel.File2, cancellationToken);

        Task fileInfoSent;
        using (await LockAsync(cancellationToken))
        {
            if (_pendingFile is null || !_startPendingFile)
            {
                return false;
            }
            _logger.LogInformation("Finished job file, the print goes on with {File}", _pendingFile.FilePath.Virtual);

            // IsProcessing stays set, so clients cannot select another file meanwhile, and so does IsPaused, because a pause that RRF has reported
            // since the file ended has paused the print
            _file!.Dispose();
            _file2?.Dispose();
            _file2 = null;
            fileInfoSent = await ApplyFileSelectionAsync(_pendingFile, _pendingFileInfo!, _pendingFileSimulating, cancellationToken);
            _pendingFile = null;
            _pendingFileInfo = null;
            _startPendingFile = false;
        }

        try
        {
            await fileInfoSent;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // RRF did not get the file because the link was reset or lost meanwhile, which aborts the print
            using (await LockAsync(cancellationToken))
            {
                Abort();
            }
        }

        // An abort or a cancellation since then has closed the chained file, which ends the print
        using (await LockAsync(cancellationToken))
        {
            return !_file!.IsClosed;
        }
    }

    /// <summary>
    /// Called when the print is being paused
    /// </summary>
    /// <param name="filePosition">File position where the print was paused</param>
    /// <param name="filePosition2">File position of the second motion system where the print was paused</param>
    /// <param name="pauseReason">Reason why the print has been paused</param>
    public void Pause(long? filePosition, long? filePosition2, PrintPausedReason pauseReason)
    {
        if (IsFileSelected)
        {
            _cancellationTokenSource.Cancel();
            _cancellationTokenSource.Dispose();
            _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);

            IsPaused = true;
            _resumePending = _resumePending2 = false;
            _pausePosition = filePosition;
            _pausePosition2 = filePosition2;
            _pauseReason = pauseReason;
        }
    }

    /// <summary>
    /// Resume a file print
    /// </summary>
    public void Resume()
    {
        if (_pendingFile is not null)
        {
            // Still finishing the print that selected the next file, which the print loop starts once it is done.
            // A pause may have stopped that print's task before it got there, so it is resumed below like any other
            _startPendingFile = true;
        }

        if (IsFileSelected)
        {
            if (IsPaused)
            {
                // A file task may still be draining towards the pause and would wait forever after processing it
                _resumePending = _resumePending2 = true;
            }
            if (!IsProcessing)
            {
                IsPaused = false;
                _resume.NotifyAll();
            }
        }
    }

    /// <summary>
    /// Cancel the current print (e.g. when M0/M1 is called)
    /// </summary>
    /// <param name="stoppedByCode">Whether M0/M1/M2 is stopping the print, which RRF has already acted on</param>
    /// <param name="cancelledWhileHeld">Whether the user cancelled a job that a feed hold had stopped, which counts as a cancellation like one from the paused state</param>
    public void Cancel(bool stoppedByCode = false, bool cancelledWhileHeld = false)
    {
        if (IsFileSelected)
        {
            _cancellationTokenSource.Cancel();
            _cancellationTokenSource.Dispose();
            _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);

            _file!.Close();
            _file2?.Close();

            IsCancelled = IsPaused || cancelledWhileHeld;
            IsStoppedByCode = stoppedByCode;
            if (_pendingFile is not null)
            {
                // The next file goes with the job that selected it as in Abort, because RRF cancels the print that the M32 has started
                _pendingFile = null;
                _pendingFileInfo = null;
                _startPendingFile = false;
            }
            Resume();
        }
    }

    /// <summary>
    /// Abort the current print asynchronously. This is called when the print could not complete as expected
    /// </summary>
    /// <returns>Asynchronous task</returns>
    public void Abort()
    {
        if (IsFileSelected)
        {
            _cancellationTokenSource.Cancel();
            _cancellationTokenSource.Dispose();
            _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);

            _file!.Close();
            _file2?.Close();

            IsAborted = true;
            if (_pendingFile is not null)
            {
                // The next file goes with the job that selected it, and so does the request to start it
                _pendingFile = null;
                _pendingFileInfo = null;
                _startPendingFile = false;
            }
            Resume();
        }
    }

    /// <summary>
    /// Print diagnostics of this class
    /// </summary>
    /// <param name="builder">String builder</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Asynchronous task</returns>
    public async ValueTask PrintDiagnosticsAsync(StringBuilder builder, CancellationToken cancellationToken)
    {
        using (await _lock.LockAsync(cancellationToken))
        {
            if (IsFileSelected)
            {
                builder.Append($"File {_file!.FilePath.Virtual} is selected");
                if (IsProcessing)
                {
                    builder.Append(", processing");
                }
                if (IsSimulating)
                {
                    builder.Append(", simulating");
                }
                if (IsPaused)
                {
                    builder.Append(", paused");
                }
                if (IsCancelled)
                {
                    builder.Append(", cancelled");
                }
                if (IsAborted)
                {
                    builder.Append(", aborted");
                }
                builder.AppendLine();
            }
        }
    }
}
