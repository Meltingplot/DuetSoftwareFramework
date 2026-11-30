# Cancellation token inventory

This is the checked-in list for U6 in design/job-path-regression-plan.md. CancellationTokenInventory.cs next to this file compares it with the
DSF source. It has one entry per site in the scanned files: every await of a call that takes a CancellationToken, and every statement that
touches a token or a token source. Each entry says whose token it is, who can cancel it and when, and why that is harmless or what goes wrong.

Format: "## file", "### member", then one "#### kind [switch case] #n: `normalised text`" per site followed by "- Token:", "- Cancelled by:"
and "- Verdict:". A verdict starts with "Harmless" or "Finding". Lines indented by two spaces continue a field. The test matches entries by
file, member, kind, switch case and text. Line numbers refer to v3.7-dev bce9fa841 and are only there for the reader. RRF references are to
the RRF fork at 00da63feb, the pin of firmware/RepRapFirmware.

Tokens, by their source:

- Macro token: MacroFile._cts (MacroFile.cs:57, 62), linked to ApplicationStopping (:135, :171, :214) and given to every code of the macro
  (:346). It is cancelled only by MacroFile.Abort (:241). Callers of Abort: RRF's request to abort the last file, i.e. M99 or an error in RRF
  (Link/Channel/Processor.cs:816-873); abort of all files (:954-991); a pause on File/File2, which pops the macros
  (Processor.PrintPaused :1750-1762, Pop :398); channel invalidation (:1814-1845); a discarded File2 copy (:592); a code that failed with
  anything but an OperationCanceledException (Commands/Generic/Code.cs:354-359); the macro itself after a failed flush, code or read
  (MacroFile.cs:391, :464, :474).
- Job token: JobProcessor._cancellationTokenSource (JobProcessor.cs:155), taken by DoFilePrint (:462, :497, :726) and given to every job
  code (:515). It is cancelled and replaced by Pause (:978-980), Cancel (:1026-1028) and Abort (:1047-1049). Pause comes from RRF's pause
  notification (Link/LinkService.cs:1038-1044, with the job lock held). Cancel comes from M0/M1/M2 (MCodeHandler.cs:130-133) and from
  SelectFileAsync while a file is selected (JobProcessor.cs:333). Abort comes from file aborts on File/File2 (Processor.cs:904-907, :943-946,
  :1012-1015), invalidation (LinkService.cs:1738-1741), DCS stop (:245-248) and read errors (JobProcessor.cs:597, :760, :956).
- Channel token: CodeProcessor.CancellationTokenSources[channel] (CodeProcessor.cs:315). Codes from clients, from the firmware and codes without
  a file get it (Commands/Generic/Code.cs:153-161), and so does Code.ResetCancellationToken (Code.cs:105-111). It is cancelled only by
  CodeProcessor.CancelPending (CodeProcessor.cs:321-333), called from Processor.Invalidate (Processor.cs:1859). That happens on emergency stop,
  at the end of the connection, on reset (LinkService.InvalidateCodes :1732-1748) and on DCS stop (LinkInterface.cs:742-765). The first three
  also abort the job (LinkService.cs:1738-1741), and DCS stop aborts it first (:245-248).
- Code token: whichever of these the code carries. Prioritized codes get ApplicationStopping instead (Code.cs:160).
- Stopping token: ApplicationStopping, or the stoppingToken of a hosted service. Only DCS shutdown cancels it.

Facts that most verdicts use:

- JobProcessor._lock is a Nito.AsyncEx.AsyncLock (JobProcessor.cs:5, :94). ObjectModel uses a Nito AsyncReaderWriterLock and the Nito AsyncLock
  _updateLock (ObjectModel.cs:63). CodeFile._lock is DuetSharedLibrary.AsyncLock (CodeFile.cs:50). All of them grant a free lock even with a
  cancelled token and cancel only a wait for a held lock (UnitTests/Utility/AsyncLockCancelledToken.cs).
- ObjectModel.WaitForFullUpdateAsync always waits for the next full update cycle (ObjectModel.cs:638-648). A token wait there spans a whole
  cycle, so a cancel during it is likely, not a matter of a narrow race.
- Executed.ProcessCodeAsync calls the handlers at Executed.cs:88-96, outside the try of :166. An exception from a handler, including an
  OperationCanceledException, skips interception (:169), the reply that RRF waits for on IsFromFirmware codes (:173-176) and SetFinished. It
  goes to PipelineStackItem.cs:85-88, which logs Error "Failed to process code in stage Executed" and calls Code.SetException. That is the
  journal signature of ST1 and breaks invariant I4 of the plan unless the code was aborted on purpose.

Findings, all of the ST1 shape: RRF has executed the code, and the step that DSF owes afterwards waits with a token that an abort cancels.
TK1 and TK2 are fixed by switching to the channel token in the Executed stage, as M24 and M606 S1 do.

- TK1, M121 (MCodeHandler.cs:1521-1540), fixed. With more than one motion system in use, the handler waits for a full update with the code token
  (:1537). RRF passes M121 to DSF only then (GCodes2.cpp:769), M596 raises that count (GCodes5.cpp:134; it starts at 1, GCodes.cpp:300) and
  move.motionSystems reports it (Move.cpp:119). An M99 right after the M121 aborts the macro and cancels the wait. The same happens on a pause,
  which pops the macros on File/File2, and on a pause during M121 in a job file. The cancel leaves the Error entry of ST1 (I4) and skips the
  object model sync. Nothing in src/DuetControlServer reads inputs[].active any more (ChannelProcessor.IsExecuting tracks the queue locally,
  ChannelProcessor.cs:75-88), so the only effect found is the error entry and an object model that stays older until the next cycle. Repro:
  TokenLifetimeFindings.M121FollowedByM99LeavesNoErrorInTheExecutedStage, failed before the fix and passes with it. Upstream v3.7-dev is unchanged here after the
  last sync. The CHX config (chx350-config origin/3.7 813c5b1) uses neither M121 nor M596.
- TK2, M32/M37 from a macro on a channel other than File/File2 (MCodeHandler.cs:1502-1519), fixed. ProcessAsync resets the token only for codes from
  File/File2 (:282-286), so the Resume that starts the selected job (JobProcessor.cs:993-1015) waits for the job lock with the macro token. If
  that lock is held when an M99 or another abort of the macro comes, the OperationCanceledException skips Resume. RRF has executed M32 and
  started the print, but the job task keeps waiting at JobProcessor.cs:787. This needs a held job lock. Its holders are the pause handling
  (LinkService.cs:1038), file aborts (Processor.cs:904, :943, :1012), job-related M-codes on other channels (MCodeHandler.cs:103, :130, :272,
  :301, :339, :376, :561) and M122 (JobProcessor.cs:1074). So it is a short race, not a sure failure. Repro:
  TokenLifetimeFindings.M32FollowedByM99StartsTheJobWhileTheJobLockIsHeld holds the lock from the test, failed before the fix and passes with it. Upstream is
  unchanged. The CHX config does not use M32, M37 or M23.
- TK3, M260/M261 with V (MCodeHandler.cs:1552-1563). The handler takes the lock of the code's file with the macro or job token before it
  records the new local variable (CodeFile.cs:665-683). The lock is held only while the reader parses a line (CodeFile.cs:397), while a macro
  is aborted, and during a rewind. If the token is cancelled in that window, DSF does not record the variable, so a later block end or rewind
  of the same file does not delete, hide or restore it (CodeFile.cs:192-243). The window is narrow and there is no repro (the test would have to
  hold the lock of the job file from outside). What RRF does with the stray variable was not checked. Upstream is unchanged. The CHX config
  does not use M260 or M261.

## Codes/Handlers/GCodeHandler.cs

### GCodeHandler.CodeExecutedAsync

#### param: `CancellationToken cancellationToken`
- Token: code token, passed by Executed.cs:88
- Cancelled by: as given for the code token above
- Verdict: Harmless, the method returns ValueTask.CompletedTask without looking at it (GCodeHandler.cs:26)

## Codes/Handlers/KeywordHandler.cs

### KeywordHandler.CodeExecutedAsync

#### param: `CancellationToken cancellationToken`
- Token: none in practice. Executed.ProcessCodeAsync has no case for keywords (Executed.cs:85-98), so nothing calls this method
- Cancelled by: nobody
- Verdict: Harmless, the method returns ValueTask.CompletedTask (KeywordHandler.cs:327)

## Codes/Handlers/MCodeHandler.cs

### MCodeHandler.CodeExecutedAsync

#### param: `CancellationToken cancellationToken`
- Token: code token, passed by Executed.cs:92
- Cancelled by: as given for the code token above: macro abort, job pause/cancel/abort or channel invalidation, depending on where the code
  came from
- Verdict: Harmless as a parameter. Cases 24, 0/1/32/37, 121 and 606 switch to the channel token first (:1479-1480, :1511-1512, :1525-1526,
  :1588-1589). The wait in case 260/261 still uses it and is finding TK3

#### token [case 24]: `code.ResetCancellationToken();`
- Token: switches the M24 to the channel token (Code.cs:105-111)
- Cancelled by: channel invalidation only (CodeProcessor.cs:321-333), which also aborts the job (LinkService.cs:1738-1741, :245-248)
- Verdict: Harmless. This is the ST1 fix (fork cb2d9bf48, PR #272, taken upstream as d1ce82a3c): an M99 or a macro abort after the M24 can no
  longer cancel the waits below

#### token [case 24]: `cancellationToken = code.CancellationToken;`
- Token: the channel token just set at :1479
- Cancelled by: channel invalidation only
- Verdict: Harmless, part of the ST1 fix, so the three waits below use the channel token

#### await [case 24]: `await jobProcessor.LockAsync(cancellationToken)`
- Token: channel token (:1479-1480)
- Cancelled by: channel invalidation, i.e. emergency stop, end of the connection, reset or DCS stop
- Verdict: Harmless. Each of those also aborts the job (LinkService.cs:1738-1741, :245-248), so a skipped Resume no longer matters. The
  Error entry of PipelineStackItem.cs:85-88 can still appear then, for a code that was aborted on purpose, which I4 allows

#### await [case 24]: `await model.WaitForFullUpdateAsync(cancellationToken)`
- Token: channel token (:1479-1480)
- Cancelled by: channel invalidation
- Verdict: Harmless for the same reason as the lock above. Before the ST1 fix this was the macro token, and an M99 right after the M24 cancelled
  the wait (ST1, MacroResumeBeforeM99.cs)

#### await [case 24]: `await model.AccessReadOnlyAsync(cancellationToken)`
- Token: channel token (:1479-1480)
- Cancelled by: channel invalidation
- Verdict: Harmless for the same reason as the lock above

#### token [case 0, case 1, case 32, case 37]: `code.ResetCancellationToken();`
- Token: switches the code to the channel token (Code.cs:105-111)
- Cancelled by: channel invalidation only (CodeProcessor.cs:321-333), which also aborts the job (LinkService.cs:1738-1741, :245-248)
- Verdict: Harmless. This is the fix of TK2: RRF has executed the code, so an M99 or a macro abort right after it can no longer skip the
  Resume below. Idempotent for M24, which jumps here with the channel token already set (:1479-1480)

#### token [case 0, case 1, case 32, case 37]: `cancellationToken = code.CancellationToken;`
- Token: the channel token just set at :1511
- Cancelled by: channel invalidation only
- Verdict: Harmless, part of the TK2 fix, so the lock wait below uses the channel token

#### await [case 0, case 1, case 32, case 37]: `await jobProcessor.LockAsync(cancellationToken)`
- Token: channel token (:1511-1512)
- Cancelled by: channel invalidation, i.e. emergency stop, end of the connection, reset or DCS stop
- Verdict: Harmless. Each of those also aborts the job (LinkService.cs:1738-1741, :245-248), so a skipped Resume no longer matters. Before
  the fix of TK2 this was the code token, and M32/M37 from a macro outside File/File2 kept the macro token: an M99 while another holder had
  the job lock skipped Resume (JobProcessor.cs:993-1015) after RRF had started the print, and the job task kept waiting at :787 (repro
  TokenLifetimeFindings.M32FollowedByM99StartsTheJobWhileTheJobLockIsHeld). M37 P from the job still never gets here: SelectFileAsync has
  cancelled its job token (JobProcessor.cs:333), so it is dropped before RRF (PipelineStackItem.cs:75-79, TK4 in design/open-findings.md)

#### token [case 121]: `code.ResetCancellationToken();`
- Token: switches the code to the channel token (Code.cs:105-111)
- Cancelled by: channel invalidation only, which also aborts the job
- Verdict: Harmless. This is the fix of TK1: RRF has popped the stack, so an M99 or a macro abort right after the M121 can no longer cancel
  the model sync below

#### token [case 121]: `cancellationToken = code.CancellationToken;`
- Token: the channel token just set at :1525
- Cancelled by: channel invalidation only
- Verdict: Harmless, part of the TK1 fix, so the two waits below use the channel token

#### await [case 121]: `await model.AccessReadOnlyAsync(cancellationToken)`
- Token: channel token (:1525-1526)
- Cancelled by: channel invalidation
- Verdict: Harmless. Channel invalidation also aborts the job and its macros. Before the fix of TK1 this was the code token, and the reader
  lock could be cancelled while a writer held the model lock

#### await [case 121]: `await model.WaitForFullUpdateAsync(cancellationToken)`
- Token: channel token (:1525-1526)
- Cancelled by: channel invalidation
- Verdict: Harmless for the same reason. Before the fix of TK1 this was the code token: the wait spans the next full update cycle
  (ObjectModel.cs:638-648), so an M99 right after the M121 cancelled it, as in ST1, with the Error "Failed to process code in stage Executed"
  (PipelineStackItem.cs:85-88) and a skipped model sync. Repro TokenLifetimeFindings.M121FollowedByM99LeavesNoErrorInTheExecutedStage

#### await [case 260, case 261]: `await code.File.LockAsync(cancellationToken)`
- Token: code token. code.File is set only for codes from a file (CodeFile.cs:393), so this is the macro token or the job token
- Cancelled by: macro abort (M99, pause on File/File2, errors) or job pause/cancel/abort, while the lock of the file is held by the reader
  (CodeFile.cs:397), an abort or a rewind
- Verdict: Finding TK3: the local variable is not recorded (CodeFile.cs:665-683), so a later block end or rewind of the file does not handle
  it (CodeFile.cs:192-243). The window is narrow and there is no repro

#### token [case 606]: `code.ResetCancellationToken();`
- Token: switches the M606 S1 to the channel token (Code.cs:105-111)
- Cancelled by: channel invalidation only, which also aborts the job
- Verdict: Harmless. Upstream 425ef509d added it (in the fork since the sync merge 0757b9d9d, PR #275): a pause right after RRF has forked must not cancel the
  start of the second job

#### token [case 606]: `cancellationToken = code.CancellationToken;`
- Token: the channel token just set at :1588
- Cancelled by: channel invalidation only
- Verdict: Harmless, part of the same upstream change, so the two waits below use the channel token

#### await [case 606]: `await model.WaitForFullUpdateAsync(cancellationToken)`
- Token: channel token (:1588-1589)
- Cancelled by: channel invalidation
- Verdict: Harmless. Invalidation aborts the job (LinkService.cs:1738-1741), so the second job is not needed any more

#### await [case 606]: `await jobProcessor.LockAsync(cancellationToken)`
- Token: channel token (:1588-1589)
- Cancelled by: channel invalidation
- Verdict: Harmless for the same reason as the wait above

## Codes/Handlers/TCodeHandler.cs

### TCodeHandler.CodeExecutedAsync

#### param: `CancellationToken cancellationToken`
- Token: code token, passed by Executed.cs:96
- Cancelled by: as given for the code token above
- Verdict: Harmless, the method returns ValueTask.CompletedTask without looking at it (TCodeHandler.cs:26)

## Codes/Pipelines/Executed.cs

### Executed.ProcessCodeAsync

#### await [case CodeType.GCode]: `await _gCodes.CodeExecutedAsync(code, code.CancellationToken)`
- Token: code token
- Cancelled by: as given for the code token above
- Verdict: Harmless, GCodeHandler ignores the token. The call sits outside the try of :166, see the facts above

#### await [case CodeType.MCode]: `await _mCodes.CodeExecutedAsync(code, code.CancellationToken)`
- Token: code token
- Cancelled by: as given for the code token above
- Verdict: Harmless as a call; the waits it leads to are classified under MCodeHandler.CodeExecutedAsync (TK1-TK3). This call sits outside
  the try of :166, so a cancelled wait in the handler also skips interception, the reply to RRF for IsFromFirmware codes (:173-176) and
  SetFinished, and logs an error (PipelineStackItem.cs:85-88). File positions no longer depend on the token since :80-82

#### await [case CodeType.TCode]: `await _tCodes.CodeExecutedAsync(code, code.CancellationToken)`
- Token: code token
- Cancelled by: as given for the code token above
- Verdict: Harmless, TCodeHandler ignores the token

#### await: `await IPC.Processors.CodeInterception.InterceptAsync(code, InterceptionMode.Executed)`
- Token: none, the default of CodeInterception.cs:346
- Cancelled by: nobody
- Verdict: Harmless, no token is passed

#### await: `await _eventLogger.LogOutputAsync(code.Result)`
- Token: none, the default of Logger.cs:401
- Cancelled by: nobody
- Verdict: Harmless, no token is passed

#### await: `await _model.OutputAsync(code.Result, _lifetime.ApplicationStopping)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, only shutdown drops the output

#### token: `if ((e is OperationCanceledException) != _lifetime.ApplicationStopping.IsCancellationRequested) { }`
- Token: reads the stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless. Inside the try it keeps an expected OperationCanceledException at shutdown out of the log. It does not cover the handler
  calls at :88-96, which are outside the try

### Executed.FlushAsync

#### param: `CancellationToken cancellationToken = default`
- Token: the token of the caller of a flush by file: ChannelProcessor.cs:267 gets it from CodeProcessor.FlushAsync(file) (CodeProcessor.cs:143),
  which JobProcessor (:608) and MacroFile (:387) call without one
- Cancelled by: nobody for those callers
- Verdict: Harmless, a cancelled flush returns false (PipelineStackItem.cs:159-173) before the code it flushes for reaches RRF

#### token: `=> _stackItem.FlushAsync(cancellationToken)`
- Token: as for the parameter above
- Cancelled by: as for the parameter above
- Verdict: Harmless, passes it on to PipelineStackItem.FlushAsync

#### param #2: `CancellationToken cancellationToken = default`
- Token: the token of the caller of a flush by code (ChannelProcessor.cs:291), i.e. the code token of a code in ProcessAsync (e.g.
  MCodeHandler.cs:97, :255)
- Cancelled by: as given for the code token above
- Verdict: Harmless: the flush runs before the code goes to RRF, and a cancel cancels the code before RRF sees it (MCodeHandler.cs:292
  "throw new OperationCanceledException()")

#### token #2: `=> _stackItem.FlushAsync(cancellationToken)`
- Token: as for the parameter above
- Cancelled by: as for the parameter above
- Verdict: Harmless, passes it on to PipelineStackItem.FlushAsync

## Files/JobProcessor.cs

### JobProcessor..ctor

#### token: `_cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);`
- Token: creates the first job token source, linked to ApplicationStopping
- Cancelled by: Pause, Cancel, Abort (:978, :1026, :1047) and DCS shutdown
- Verdict: Harmless, initialisation

### JobProcessor.Lock

#### token: `=> _lock.Lock(_lifetime.ApplicationStopping)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless. This overload is used by the link task for pause and abort (LinkService.cs:1038, :1738, Processor.cs:904, :943)

#### param: `CancellationToken cancellationToken`
- Token: the caller's token. No caller in src passes one
- Cancelled by: the caller
- Verdict: Harmless, the caller has to deal with its own cancel

#### token: `=> _lock.Lock(cancellationToken)`
- Token: as for the parameter above
- Cancelled by: the caller
- Verdict: Harmless, passes it on to the Nito lock (free lock taken even when cancelled)

### JobProcessor.LockAsync

#### token: `=> _lock.LockAsync(_lifetime.ApplicationStopping)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, used by DoFilePrint and Processor.cs:1012

#### param: `CancellationToken cancellationToken`
- Token: the caller's token. In MCodeHandler it is the code token (MCodeHandler.cs:103, :130, :272, :301, :339, :376, :561, :1483, :1514,
  :1597). In ForkAsync it is the M606 token (:407, :425), in ExecuteAsync the stopping token (:782 and others) and in LinkService.cs:245 the
  stopping token
- Cancelled by: the caller's canceller
- Verdict: Harmless as a pass-through. The callers in the Executed stage are the entries under MCodeHandler.CodeExecutedAsync (TK2 at
  :1514). The ProcessAsync callers run before RRF has the code, and a cancel cancels the code for RRF as well

#### token: `=> _lock.LockAsync(cancellationToken)`
- Token: as for the parameter above
- Cancelled by: the caller's canceller
- Verdict: Harmless, passes it on to the Nito lock (free lock taken even when cancelled)

### JobProcessor._cancellationTokenSource

#### field: `private CancellationTokenSource _cancellationTokenSource;`
- Token: the job token source
- Cancelled by: Pause (:978), Cancel (:1026), Abort (:1047), each replacing it under the job lock. Callers are listed with the job token above
- Verdict: Harmless as a field. A reader must take the token under the job lock and take it again after a pause, as DoFilePrint does since
  the ST2 fix (:726)

### JobProcessor.GetFilePositionAsync

#### param: `CancellationToken cancellationToken`
- Token: the code token of M27 (MCodeHandler.cs:380)
- Cancelled by: as given for the code token above
- Verdict: Harmless: it runs in ProcessAsync, and a cancel drops the M27 before RRF

#### await: `await _file.LockAsync(cancellationToken)`
- Token: the code token of M27
- Cancelled by: as given for the code token above
- Verdict: Harmless, read only, in ProcessAsync

#### await: `await _file2.LockAsync(cancellationToken)`
- Token: the code token of M27
- Cancelled by: as given for the code token above
- Verdict: Harmless, read only, in ProcessAsync

### JobProcessor.SetFilePositionAsync

#### param: `CancellationToken cancellationToken = default`
- Token: the code token of M26 (MCodeHandler.cs:354), e.g. the macro token of resurrect.g. DoFilePrint passes none (:686)
- Cancelled by: as given for the code token above
- Verdict: Harmless for the job path: M26 runs it in ProcessAsync, and a cancel drops the M26 before RRF. The seek itself is synchronous
  (CodeFile.cs:192-243); the token only cancels the variable requests of the rewind. The macro that sent the M26 is being aborted then, so
  its following codes do not run either

#### await: `await _file.LockAsync(cancellationToken)`
- Token: as for the parameter above
- Cancelled by: as for the parameter above
- Verdict: Harmless, as for the parameter above

#### token: `variablesRewound = _file.Rewind(filePosition, cancellationToken);`
- Token: as for the parameter above
- Cancelled by: as for the parameter above
- Verdict: Harmless, as for the parameter above. The caller awaits the variable requests after it has released the lock (MCodeHandler.cs:357,
  JobProcessor.cs:747)

#### await: `await _file2.LockAsync(cancellationToken)`
- Token: as for the parameter above
- Cancelled by: as for the parameter above
- Verdict: Harmless, as for the parameter above

#### token: `variablesRewound = _file2.Rewind(filePosition, cancellationToken);`
- Token: as for the parameter above
- Cancelled by: as for the parameter above
- Verdict: Harmless, as for the parameter above

### JobProcessor.SelectFileAsync

#### param: `CancellationToken cancellationToken = default`
- Token: the code token of M23/M32 (MCodeHandler.cs:278) or M37 (:568)
- Cancelled by: as given for the code token above
- Verdict: Harmless for the Executed stage: it runs in ProcessAsync, before RRF has the code. If a macro is aborted during it, the file can
  stay selected without M32. The next selection cancels it (:331-343)

#### await: `await _fileInfoParser.ParseAsync(physicalFile, true)`
- Token: none, the default of FileInfoParser.cs:62
- Cancelled by: nobody
- Verdict: Harmless, no token is passed

#### await: `await _finished.WaitAsync(_lifetime.ApplicationStopping)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, only shutdown ends the wait for the old job

#### await: `await ApplyFileSelectionAsync(file, info, simulating, cancellationToken)`
- Token: the M23/M32/M37 code token
- Cancelled by: as given for the code token above
- Verdict: Harmless, see ApplyFileSelectionAsync

### JobProcessor.ApplyFileSelectionAsync

#### param: `CancellationToken cancellationToken = default`
- Token: the code token from SelectFileAsync (:346), or the stopping token from ExecuteAsync (:940)
- Cancelled by: as given for those tokens above
- Verdict: Harmless. The state is set (:360-368) before the only wait that takes the token, and that wait cancels only the waiting for the file info. The request
  stays queued for RRF (LinkInterface.cs:404-412)

#### await: `await _linkInterface.SetPrintFileInfo(info, cancellationToken)`
- Token: as for the parameter above
- Cancelled by: as for the parameter above
- Verdict: Harmless, as for the parameter above. A cancelled wait here only cancels the code that selected the file, in ProcessAsync

### JobProcessor.ForkAsync

#### param: `CancellationToken cancellationToken`
- Token: the code token of M606 S1 from the job (MCodeHandler.cs:1184, :1196), i.e. the job token
- Cancelled by: job pause, cancel or abort
- Verdict: Harmless for the ST1 shape: it runs in ProcessAsync, and a cancel drops the M606 before RRF, so RRF does not fork. If a pause
  comes after the copy at :423, File2 keeps a copied state without _file2. ExecuteAsync discards that state when the job ends (:920). The
  case where the M606 came from a macro and the same job forks again before that was not analysed (CopyState requires an empty stack,
  Processor.cs:530-533)

#### await: `await LockAsync(cancellationToken)`
- Token: M606 job token
- Cancelled by: job pause, cancel or abort
- Verdict: Harmless, as for the parameter above

#### await: `await _linkInterface.CopyStateAsync(CodeChannel.File, CodeChannel.File2, cancellationToken)`
- Token: M606 job token
- Cancelled by: job pause, cancel or abort
- Verdict: Harmless, as for the parameter above (it takes only the channel locks, LinkInterface.cs:317-326)

#### await #2: `await LockAsync(cancellationToken)`
- Token: M606 job token
- Cancelled by: job pause, cancel or abort. The pause holds the job lock while it cancels (LinkService.cs:1038-1044), so this is the likely
  place to see the cancel
- Verdict: Harmless, as for the parameter above

#### await: `await _file.LockAsync(cancellationToken)`
- Token: M606 job token
- Cancelled by: job pause, cancel or abort
- Verdict: Harmless, as for the parameter above

### JobProcessor.DoFilePrint

#### token: `CancellationToken cancellationToken;`
- Token: local copy of the job token
- Cancelled by: as given for the job token above
- Verdict: Harmless, declaration

#### token: `cancellationToken = _cancellationTokenSource.Token;`
- Token: the job token, taken under the job lock when the task starts
- Cancelled by: as given for the job token above
- Verdict: Harmless, intended: a pause, cancel or abort is meant to cancel the codes of the job before RRF gets them

#### token: `do { } while (!_lifetime.ApplicationStopping.IsCancellationRequested);`
- Token: reads the stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, the loop ends at shutdown

#### token #2: `cancellationToken = _cancellationTokenSource.Token;`
- Token: the job token current at the pause or abort
- Cancelled by: as given for the job token above
- Verdict: Harmless. Codes read after a resume get the token that is current then, not the one the pause cancelled

#### await: `await file.ReadCodeAsync(sharedCode)`
- Token: none, the default of CodeFile.cs:377
- Cancelled by: nobody
- Verdict: Harmless, no token is passed

#### token: `readCode.CancellationToken = cancellationToken;`
- Token: the job token, given to the code
- Cancelled by: as given for the job token above
- Verdict: Harmless here; the waits that use it later are the entries under MCodeHandler.CodeExecutedAsync. Job codes whose Executed handler
  must not be cancelled switch to the channel token: M0/M1 (MCodeHandler.cs:137-140), M32 (:282-286), M24 (:1479), M606 S1 (:1588). M121
  (TK1) and M260/M261 (TK3) do not

#### await: `await readCode.ExecuteAsync()`
- Token: none passed. The code keeps the job token from :515 (Code.cs:153-161)
- Cancelled by: as given for the job token above
- Verdict: Harmless, the code is asynchronous (:523), so this only starts it (Code.cs:162-171)

#### await: `await _eventLogger.LogOutputAsync(MessageType.Error, $"in file {Path.GetFileName(file.FilePath.Physical)} line {readCode?.LineNumber ?? file.LineNumber}: {e.Message}")`
- Token: none, the default of Logger.cs:425
- Cancelled by: nobody
- Verdict: Harmless, no token is passed

#### await: `await _eventLogger.LogOutputAsync(MessageType.Error, $"in file {Path.GetFileName(file.FilePath.Physical)} line {code.LineNumber ?? 0}: {e.Message}")`
- Token: none, the default of Logger.cs:425
- Cancelled by: nobody
- Verdict: Harmless, no token is passed

#### await: `await _codeProcessor.FlushAsync(file)`
- Token: none, the default of CodeProcessor.cs:143
- Cancelled by: nobody. A flush can still return false or throw when the channel is invalidated, which :610-613 catches
- Verdict: Harmless, no token is passed

#### await: `await waitCode.ExecuteAsync()`
- Token: none passed. The M400 gets the channel token of File (Code.cs:158-161)
- Cancelled by: channel invalidation. A pause cancels the code itself (Processor.PrintPaused, InvalidateRegular :1768-1804)
- Verdict: Harmless, :637-640 catches the cancel and the checks after it handle pause and abort

#### await: `await _model.WaitForFullUpdateAsync(_lifetime.ApplicationStopping)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, only shutdown ends it, and :637-640 catches that

#### await #2: `await _model.WaitForFullUpdateAsync(_lifetime.ApplicationStopping)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, :668-671 catches it and the rewind falls back to no modal command

#### await: `await _model.AccessReadOnlyAsync(_lifetime.ApplicationStopping)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, as for the wait above

#### await: `await SetFilePositionAsync(file.Channel == CodeChannel.File ? 0 : 1, newFilePosition, pauseGCommandNumber)`
- Token: none, the default of :273
- Cancelled by: nobody
- Verdict: Harmless, the rewind after a pause cannot be cancelled. Its variable requests are awaited outside the lock (:745-762)

#### await: `await _resume.WaitAsync(_lifetime.ApplicationStopping)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, a paused job waits for Resume or Abort (:993-1015, :1043-1064), which both notify _resume

#### token #3: `cancellationToken = _cancellationTokenSource.Token;`
- Token: the job token current after the resume
- Cancelled by: as given for the job token above
- Verdict: Harmless. This is the ST2 fix: a second pause during the wait has cancelled the token taken at the first one, so the token is
  taken again here

#### await: `await _eventLogger.LogOutputAsync(MessageType.Error, $"in file {Path.GetFileName(file.FilePath.Physical)}: {e.Message}")`
- Token: none, the default of Logger.cs:425
- Cancelled by: nobody
- Verdict: Harmless, no token is passed

### JobProcessor.ExecuteAsync

#### param: `CancellationToken stoppingToken`
- Token: stopping token of the hosted service
- Cancelled by: DCS shutdown
- Verdict: Harmless, shutdown only

#### token: `do { } while (!stoppingToken.IsCancellationRequested);`
- Token: reads the stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, the loop ends at shutdown

#### await: `await LockAsync(stoppingToken)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, shutdown only; :962-965 catches it

#### await: `await _resume.WaitAsync(stoppingToken)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless. The job starts with Resume (:993-1015), called from the Executed stage of M0/M1/M24/M32/M37 (MCodeHandler.cs:1514-1518),
  so the next job depends on TK2

#### await #2: `await LockAsync(stoppingToken)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, shutdown only

#### await #3: `await LockAsync(stoppingToken)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, shutdown only

#### await #4: `await LockAsync(stoppingToken)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, shutdown only

#### await: `await _linkInterface.StopPrintAsync(PrintStoppedReason.Abort, stoppingToken)`
- Token: stopping token. The request itself is cancelled by link invalidation (LinkInterface.cs:651-665)
- Cancelled by: DCS shutdown; link invalidation cancels the request
- Verdict: Harmless, :861-865 catches it and counts the job as aborted

#### await: `await _linkInterface.StopPrintAsync(PrintStoppedReason.NormalCompletion, stoppingToken)`
- Token: stopping token, as above
- Cancelled by: DCS shutdown; link invalidation cancels the request
- Verdict: Harmless, :861-865 catches it

#### await: `await _model.AccessReadWriteAsync(stoppingToken)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, shutdown only

#### token: `while (!_lifetime.ApplicationStopping.IsCancellationRequested) { }`
- Token: reads the stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, ends the wait for the simulated time at shutdown

#### await: `await _model.WaitForFullUpdateAsync(stoppingToken)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, shutdown only

#### await: `await _model.AccessReadOnlyAsync(stoppingToken)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, shutdown only

#### await: `await _fileInfoParser.UpdateSimulatedTimeAsync(physicalFileName, lastDuration.Value, stoppingToken)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, shutdown only

#### await: `await _linkInterface.DiscardCopiedStateAsync(CodeChannel.File2, stoppingToken)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, shutdown only

#### await #5: `await LockAsync(stoppingToken)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, shutdown only

#### await: `await ApplyFileSelectionAsync(_pendingFile, _pendingFileInfo!, _pendingFileSimulating, stoppingToken)`
- Token: stopping token. Link invalidation cancels the file info request itself (LinkInterface.cs:654-659)
- Cancelled by: DCS shutdown; link invalidation cancels the request
- Verdict: Harmless, :950-959 handles a cancelled request by aborting the pending job

#### token: `catch (OperationCanceledException)when (!stoppingToken.IsCancellationRequested) { }`
- Token: reads the stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, it separates a cancelled file info request from shutdown

#### await #6: `await LockAsync(stoppingToken)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, shutdown only

### JobProcessor.Pause

#### token: `_cancellationTokenSource.Cancel();`
- Token: cancels the job token
- Cancelled by: this is the canceller. Called by LinkService.HandlePrintPaused under the job lock (LinkService.cs:1038-1044)
- Verdict: Harmless in itself, a pause has to cancel the job codes RRF has not executed. It is the canceller in TK1 (M121 in the job) and TK3
  for job codes

#### token: `_cancellationTokenSource.Dispose();`
- Token: disposes the old job token source
- Cancelled by: not applicable
- Verdict: Harmless. Tokens already handed out stay cancelled. DoFilePrint takes the new token under the lock (:497, :726)

#### token: `_cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);`
- Token: creates the next job token source
- Cancelled by: the next Pause, Cancel or Abort
- Verdict: Harmless, swap under the job lock

### JobProcessor.Cancel

#### token: `_cancellationTokenSource.Cancel();`
- Token: cancels the job token
- Cancelled by: this is the canceller. Called by M0/M1/M2 in ProcessAsync (MCodeHandler.cs:130-133) and by SelectFileAsync (:333)
- Verdict: Harmless in itself. M0/M1 and M32 from File/File2 switch their own token to the channel token afterwards (MCodeHandler.cs:137-140,
  :282-286). M37 from the job does not, so the M37 is dropped before RRF, see the aside in the report

#### token: `_cancellationTokenSource.Dispose();`
- Token: disposes the old job token source
- Cancelled by: not applicable
- Verdict: Harmless, as in Pause

#### token: `_cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);`
- Token: creates the next job token source
- Cancelled by: the next Pause, Cancel or Abort
- Verdict: Harmless, swap under the job lock

### JobProcessor.Abort

#### token: `_cancellationTokenSource.Cancel();`
- Token: cancels the job token
- Cancelled by: this is the canceller. Callers are listed with the job token above
- Verdict: Harmless, an aborted job ends

#### token: `_cancellationTokenSource.Dispose();`
- Token: disposes the old job token source
- Cancelled by: not applicable
- Verdict: Harmless, as in Pause

#### token: `_cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);`
- Token: creates the next job token source
- Cancelled by: the next Pause, Cancel or Abort
- Verdict: Harmless, swap under the job lock

### JobProcessor.PrintDiagnosticsAsync

#### param: `CancellationToken cancellationToken`
- Token: a timeout token of DiagnosticsProvider (Utility/DiagnosticsProvider.cs:103-106)
- Cancelled by: the diagnostics timeout
- Verdict: Harmless, :107-110 there reports the timeout in the M122 output

#### await: `await _lock.LockAsync(cancellationToken)`
- Token: as for the parameter above
- Cancelled by: the diagnostics timeout
- Verdict: Harmless, as for the parameter above. It holds the job lock while it prints, which is one of the holders TK2 needs

## Files/MacroFile.cs

### MacroFile._cts

#### field: `private readonly CancellationTokenSource _cts;`
- Token: the macro token source
- Cancelled by: MacroFile.Abort only (:241); callers are listed with the macro token above
- Verdict: Harmless as a field. Every code of the macro carries its token, so an abort reaches codes that RRF has already executed: ST1, TK1,
  TK2, TK3

### MacroFile.CancellationToken

#### property: `public CancellationToken CancellationToken => _cts.Token;`
- Token: the macro token
- Cancelled by: MacroFile.Abort
- Verdict: Harmless as an accessor. Its only reader is :346

### MacroFile..ctor

#### token: `_cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);`
- Token: creates the macro token source of a macro started by a code (constructor at :120)
- Cancelled by: MacroFile.Abort, DCS shutdown
- Verdict: Harmless, initialisation

#### token #2: `_cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);`
- Token: creates the macro token source of a macro without a start code, e.g. a system macro (constructor at :158)
- Cancelled by: MacroFile.Abort, DCS shutdown
- Verdict: Harmless, initialisation

#### token #3: `_cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);`
- Token: creates the macro token source of a copy for File2 (copy constructor at :194, used by Processor.CopyState for M606)
- Cancelled by: MacroFile.Abort, DCS shutdown
- Verdict: Harmless, initialisation. The copy does not share the token of the macro it copies

### MacroFile.Abort

#### token: `_cts.Cancel();`
- Token: cancels the macro token
- Cancelled by: this is the canceller. Callers are listed with the macro token above. The usual one is RRF's file abort request after M99
  (Processor.cs:816-873)
- Verdict: Harmless in itself, an aborted macro must not send more codes. It is the canceller of ST1 and of TK1, TK2 and TK3. It also
  reaches codes that RRF has already executed and that wait in the Executed stage

### MacroFile.ReadCodeAsync

#### await [default]: `await base.ReadCodeAsync()`
- Token: none, the default of CodeFile.cs:377
- Cancelled by: nobody
- Verdict: Harmless, no token is passed

#### await: `await base.ReadCodeAsync()`
- Token: none, the default of CodeFile.cs:377
- Cancelled by: nobody
- Verdict: Harmless, no token is passed

#### token: `result.CancellationToken = CancellationToken;`
- Token: the macro token, given to every code of the macro
- Cancelled by: MacroFile.Abort
- Verdict: Harmless here. The waits that use it later are the entries under MCodeHandler.CodeExecutedAsync. Codes whose Executed handler must
  not be cancelled have to switch to the channel token there, as M24 does (:1479). M121 (TK1), M32/M37 (TK2) and M260/M261 (TK3) do not

### MacroFile.RunAsync

#### await: `await _codeProcessor.FlushAsync(this)`
- Token: none, the default of CodeProcessor.cs:143
- Cancelled by: nobody
- Verdict: Harmless, a failed flush aborts the macro (:387-393)

#### await: `await LockAsync(_lifetime.ApplicationStopping)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, shutdown only

#### token: `do { } while (!_lifetime.ApplicationStopping.IsCancellationRequested);`
- Token: reads the stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, the loop ends at shutdown

#### await: `await readCode.ExecuteAsync()`
- Token: none passed. The code keeps the macro token from :346 (Code.cs:153-161)
- Cancelled by: MacroFile.Abort
- Verdict: Harmless, the code is asynchronous (:347), so this only starts it (Code.cs:162-171)

#### await: `await _eventLogger.LogOutputAsync(MessageType.Error, $"in file {Path.GetFileName(FilePath.Physical)} line {LineNumber}: {e.Message}")`
- Token: none, the default of Logger.cs:425
- Cancelled by: nobody
- Verdict: Harmless, no token is passed

#### await: `await _eventLogger.LogOutputAsync(MessageType.Error, $"in file {Path.GetFileName(FilePath.Physical)} line {code.LineNumber ?? 0}: {e.Message}")`
- Token: none, the default of Logger.cs:425
- Cancelled by: nobody
- Verdict: Harmless, no token is passed. A code that ended with an OperationCanceledException is not logged here (:450) and aborts the
  macro (:462-465), which is aborted already in TK1-TK3

#### await #2: `await LockAsync(_lifetime.ApplicationStopping)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, shutdown only

#### await #3: `await LockAsync(_lifetime.ApplicationStopping)`
- Token: stopping token
- Cancelled by: DCS shutdown
- Verdict: Harmless, shutdown only

#### await: `await LockAsync(CancellationToken.None)`
- Token: none
- Cancelled by: nobody
- Verdict: Harmless, the cleanup in finally must not be skipped

### MacroFile.Dispose

#### token: `_cts.Dispose();`
- Token: disposes the macro token source
- Cancelled by: not applicable
- Verdict: Harmless. Dispose does not cancel, and the stack pops a macro only after its codes are done or after it has been aborted
