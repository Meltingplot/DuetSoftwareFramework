using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetControlServer.Codes;
using DuetControlServer.Codes.Handlers;
using DuetControlServer.Files;
using DuetControlServer.Link;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;
using UnitTests.FakeFirmware;
using Code = DuetControlServer.Commands.Code;
using FirmwareRequest = DuetControlServer.Link.Protocol.FirmwareRequests.Request;
using SbcRequest = DuetControlServer.Link.Protocol.SbcRequests.Request;

namespace UnitTests.Codes;

/// <summary>
/// K34 of design/open-findings.md: M0 from another channel for a job that is paused or that a feed hold (M25.1) has stopped
/// </summary>
/// <remarks>
/// RRF decides whether the M0 cancels the job. It ends the print in one step with AbortFile for the job channels, flagged as a cancelled job
/// (GCodes::DiscardJobReadAhead), and DSF ends the job when it gets that (Processor.FilesAborted). The tests let another M24 overtake the M0 and the other
/// way round, by holding the codes in DSF after their handlers have run.
/// </remarks>
[TestFixture, FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class HeldJobCancel
{
    private const string JobFile = "job.g";

    private readonly TaskCompletionSource _m0Processed = NewSignal(), _releaseM0 = NewSignal();
    private readonly TaskCompletionSource _m24Processed = NewSignal(), _releaseM24 = NewSignal();
    private readonly TaskCompletionSource _macroEndReached = NewSignal(), _releaseMacroEnd = NewSignal();
    private volatile bool _dwellDone, _holdM24;

    private string? _cancelMacro;
    private FakeFirmwareHost? _host;
    private JobInvariants? _invariants;

    private FakeFirmwareHost Host => _host!;

    private FakeFirmware.FakeFirmware Firmware => Host.Firmware;

    private JobInvariants Invariants => _invariants!;

    private JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [TearDown]
    public async Task TearDown()
    {
        _releaseM0.TrySetResult();
        _releaseM24.TrySetResult();
        _releaseMacroEnd.TrySetResult();
        _dwellDone = true;
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }
    }

    /// <summary>
    /// Start a job. G4 does not complete until <see cref="_dwellDone"/> is set, M39 on File waits in DSF for <see cref="_releaseMacroEnd"/>, M0 from
    /// Telnet waits in DSF for <see cref="_releaseM0"/> once its handler has run, and so does M24 from HTTP for <see cref="_releaseM24"/> after
    /// <see cref="_holdM24"/> has been set
    /// </summary>
    private async Task StartJobAsync(string job, string macro)
    {
        static bool IsM0(Code code) => code.Channel == CodeChannel.Telnet && code.MajorNumber == 0;
        bool isHeldM24(Code code) => _holdM24 && code.Channel == CodeChannel.HTTP && code.MajorNumber == 24;
        static bool IsMacroEnd(Code code) => code.Channel == CodeChannel.File && code.MajorNumber == 39;

        _host = await FakeFirmwareHost.StartAsync(configureFirmware: firmware => firmware.EmulatePrinting = true,
            configureServices: services => services.AddKeyedSingleton<ICodeHandler>(Keys.MCodes, (provider, _) => new HoldingCodeHandler(
                new HoldingCodeHandler(new HoldingCodeHandler(ActivatorUtilities.CreateInstance<MCodeHandler>(provider), IsM0, _m0Processed, _releaseM0.Task, true),
                    isHeldM24, _m24Processed, _releaseM24.Task, true),
                IsMacroEnd, _macroEndReached, _releaseMacroEnd.Task)));
        _invariants = JobInvariants.Attach(Host);
        Firmware.OnCode("G4", _ => _dwellDone ? FakeReply.Ok() : FakeReply.NotFinished);
        Host.WriteMacro("k34.g", macro);
        if (_cancelMacro is not null)
        {
            Host.WriteMacro("cancel.g", _cancelMacro);
        }
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", JobFile), job);
        Assert.That(await Host.ExecuteAsync($"M32 \"{JobFile}\""), Does.StartWith($"File {JobFile} selected for printing"));
    }

    private async Task FeedHoldAsync()
    {
        await Host.ExecuteAsync("M25.1");
        Assert.That(Firmware.FeedHoldActive, Is.True);
    }

    /// <summary>
    /// Start the job and hold it at its dwell, with the next code of the job in RRF
    /// </summary>
    private async Task HoldJobAtItsDwellAsync(string job, string macro, string nextCode)
    {
        await StartJobAsync(job, macro);
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.File)?.Text == "G4 P1" &&
            firmware.GetReceivedCodes(CodeChannel.File).Any(code => code.Text == nextCode), FakeFirmwareHost.DefaultTimeout), Is.True, $"RRF did not get {nextCode} during the dwell");
        await FeedHoldAsync();
    }

    /// <summary>
    /// Pause the job at its dwell
    /// </summary>
    private async Task PauseJobAtItsDwellAsync()
    {
        await StartJobAsync("G4 P1\nG1 X2\nG1 X3\n", "");
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.File)?.Text == "G4 P1", FakeFirmwareHost.DefaultTimeout), Is.True);
        Task<string> m25 = Host.StartCode("M25", CodeChannel.USB);
        Assert.That(Firmware.WaitUntil(firmware => firmware.PauseState != FakePauseState.NotPaused, FakeFirmwareHost.DefaultTimeout), Is.True);
        _dwellDone = true;
        Assert.That(await m25.WaitAsync(FakeFirmwareHost.DefaultTimeout), Does.StartWith("Printing paused"));
        await Host.Model.WaitForFullUpdateAsync().WaitAsync(FakeFirmwareHost.DefaultTimeout);
        Assert.That(Jobs.IsPaused, Is.True);
    }

    /// <summary>
    /// Send an M24 from HTTP and wait until its handler has run, with the M24 still in DSF
    /// </summary>
    private async Task<Task<string>> StartResumeAsync()
    {
        _holdM24 = true;
        Task<string> m24 = Host.StartCode("M24");
        await _m24Processed.Task.WaitAsync(FakeFirmwareHost.DefaultTimeout);
        return m24;
    }

    /// <summary>
    /// Send the M0 and wait until its handler has run, with the M0 still in DSF
    /// </summary>
    private async Task<Task<string>> StartCancelAsync()
    {
        Task<string> m0 = Host.StartCode("M0", CodeChannel.Telnet);
        await _m0Processed.Task.WaitAsync(FakeFirmwareHost.DefaultTimeout);
        return m0;
    }

    private int PacketsOfFile(FirmwareRequest request) =>
        Firmware.GetSentPackets().Count(packet => packet.Channel == CodeChannel.File && packet.Request == request && !packet.JobCancelled);

    private static object[][] JobsWithAMacro =>
    [
        ["M98 P\"k34.g\"\nG1 X2\n", "G4 P1\nM99\n", "M99", FirmwareRequest.AbortFile],
        ["G4 P1\nM98 P\"k34.g\"\nG1 X2\n", "G1 X5\n", "M98 P\"k34.g\"", FirmwareRequest.ExecuteMacro]
    ];

    /// <summary>
    /// Without a release, RRF still holds the job when it gets the M0, and both sides end the job
    /// </summary>
    [TestCaseSource(nameof(JobsWithAMacro))]
    public async Task CancelOfAHeldJobEndsItOnBothSides(string job, string macro, string nextCode, FirmwareRequest request)
    {
        await HoldJobAtItsDwellAsync(job, macro, nextCode);
        int packets = PacketsOfFile(request);
        _releaseM0.SetResult();
        Assert.That(await Host.ExecuteAsync("M0", CodeChannel.Telnet), Is.EqualTo("\n"));
        _dwellDone = true;
        await Invariants.AssertEndAsync();
        Assert.That(PacketsOfFile(request), Is.EqualTo(packets), $"RRF ran {nextCode} of the cancelled job");
    }

    /// <summary>
    /// The hold is released before RRF gets the M0. RRF refuses the M0 then and goes on with the job, so DSF must still have it
    /// </summary>
    [TestCaseSource(nameof(JobsWithAMacro))]
    public async Task CancelAfterTheReleaseLeavesBothSidesInTheSameState(string job, string macro, string nextCode, FirmwareRequest request)
    {
        await HoldJobAtItsDwellAsync(job, macro, nextCode);
        Task<string> m0 = await StartCancelAsync();
        Assert.That(await Host.ExecuteAsync("M24"), Is.EqualTo("\n"));
        _dwellDone = true;
        _releaseM0.SetResult();
        await AssertBothSidesAgreeAsync(await m0.WaitAsync(FakeFirmwareHost.DefaultTimeout));
    }

    /// <summary>
    /// Wait until DSF and RRF agree whether there is a job. A job that both still have must run to its end
    /// </summary>
    private async Task AssertBothSidesAgreeAsync(string answer)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (Jobs.IsFileSelected != Firmware.IsPrinting && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        Assert.That(Jobs.IsFileSelected, Is.EqualTo(Firmware.IsPrinting), $"Only one of DSF (actual) and RRF (expected) has a job, answer to the M0: {answer}");
        if (answer.Contains("Pause the print before attempting to cancel it"))
        {
            await Invariants.AssertEndAsync(JobFile);
        }
        else
        {
            await Invariants.AssertEndAsync();
        }
    }

    /// <summary>
    /// The macro of the job has ended in DSF, and RRF gets MacroCompleted during the hold, so it closes the macro only after the release. DSF must
    /// still have the macro then, else the closal pops its base level: "Stack underrun on channel File" ends the link thread (Processor.cs:364-370)
    /// </summary>
    [Test]
    public async Task MacroClosedAfterTheReleaseKeepsTheLinkAlive()
    {
        await StartJobAsync("M98 P\"k34.g\"\nG1 X2\n", "G1 X5\nM39\n");
        await _macroEndReached.Task.WaitAsync(FakeFirmwareHost.DefaultTimeout);
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.File).Any(code => code.Text == "G1 X5"), FakeFirmwareHost.DefaultTimeout), Is.True,
            "RRF did not run the macro");
        await FeedHoldAsync();
        int completed = Firmware.GetReceivedRequests().Count(IsMacroCompleted);
        _releaseMacroEnd.SetResult();
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetReceivedRequests().Count(IsMacroCompleted) > completed, FakeFirmwareHost.DefaultTimeout), Is.True,
            "DSF did not report the end of the macro");

        Task<string> m0 = await StartCancelAsync();
        Assert.That(PacketsOfFile(FirmwareRequest.MacroFileClosed), Is.Zero, "RRF closed the macro during the hold");
        Task link = Host.Services.GetServices<IHostedService>().OfType<LinkService>().Single().ExecuteTask!;
        await Task.WhenAny(link, Host.StartCode("M24")).WaitAsync(FakeFirmwareHost.DefaultTimeout);
        _releaseM0.SetResult();
        await Task.WhenAny(link, m0).WaitAsync(FakeFirmwareHost.DefaultTimeout);
        Assert.That(link.Exception?.InnerException?.Message, Is.Null, "The link thread has ended");
        await AssertBothSidesAgreeAsync(await m0);

        static bool IsMacroCompleted(FakeSbcRequest request) => request.Request == SbcRequest.MacroCompleted && request.Channel == CodeChannel.File;
    }

    /// <summary>
    /// RRF gets an M24 before the M0 and resumes the job, so it refuses the M0
    /// </summary>
    [Test]
    public async Task CancelOfAPausedJobAfterItsResumeIsRefused()
    {
        await PauseJobAtItsDwellAsync();
        Task<string> m24 = await StartResumeAsync(), m0 = await StartCancelAsync();
        _releaseM24.SetResult();
        await m24.WaitAsync(FakeFirmwareHost.DefaultTimeout);
        _releaseM0.SetResult();
        string answer = await m0.WaitAsync(FakeFirmwareHost.DefaultTimeout);
        Assert.That(answer, Does.Contain("Pause the print before attempting to cancel it"));
        await AssertBothSidesAgreeAsync(answer);
    }

    /// <summary>
    /// RRF gets the M0 before an M24 that DSF has accepted for the paused job. The M24 must not start a print that DSF does not have
    /// </summary>
    [Test]
    public async Task ResumeWhileThePausedJobIsBeingCancelledIsRefused()
    {
        bool cancelMacroDone = false;
        _cancelMacro = "M42 P0 S1\n";
        await PauseJobAtItsDwellAsync();
        Firmware.OnCode("M42", _ => Volatile.Read(ref cancelMacroDone) ? FakeReply.Ok() : FakeReply.NotFinished);
        Task<string> m24 = await StartResumeAsync();
        _releaseM0.SetResult();
        Task<string> m0 = Host.StartCode("M0", CodeChannel.Telnet);
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.Telnet)?.Text == "M42 P0 S1", FakeFirmwareHost.DefaultTimeout), Is.True, "cancel.g did not run");
        _releaseM24.SetResult();
        Assert.That(await m24.WaitAsync(FakeFirmwareHost.DefaultTimeout), Is.EqualTo("Error: M24: Cannot print, because no file is selected!\n"));
        Volatile.Write(ref cancelMacroDone, true);
        await AssertBothSidesAgreeAsync(await m0.WaitAsync(FakeFirmwareHost.DefaultTimeout));
    }

    /// <summary>
    /// The job ends as cancelled while cancel.g runs, and DSF does not report an abort to RRF: StopPrint would run again there and drop what cancel.g has
    /// queued (GCodes.cpp:602-605, :5363-5410)
    /// </summary>
    [TestCase(true), TestCase(false)]
    public async Task CancelMacroRunsUndisturbed(bool held)
    {
        bool cancelMacroDone = false;
        _cancelMacro = "M42 P0 S1\n";
        if (held)
        {
            await HoldJobAtItsDwellAsync("G4 P1\nG1 X2\n", "", "G1 X2");
        }
        else
        {
            await PauseJobAtItsDwellAsync();
        }
        Firmware.OnCode("M42", _ => Volatile.Read(ref cancelMacroDone) ? FakeReply.Ok() : FakeReply.NotFinished);
        _releaseM0.SetResult();
        Task<string> m0 = Host.StartCode("M0", CodeChannel.Telnet);
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetCurrentCode(CodeChannel.Telnet)?.Text == "M42 P0 S1", FakeFirmwareHost.DefaultTimeout), Is.True, "cancel.g did not run");

        DateTime deadline = DateTime.UtcNow + FakeFirmwareHost.DefaultTimeout;
        while (Jobs.IsFileSelected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        Assert.That(Jobs.IsFileSelected, Is.False, "DSF did not end the job while cancel.g was running");
        await Host.Model.WaitForFullUpdateAsync().WaitAsync(FakeFirmwareHost.DefaultTimeout);
        Assert.That(Firmware.GetReceivedRequests().Any(request => request.Request == SbcRequest.PrintStopped), Is.False, "DSF reported the end of the job to RRF");
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.Cancelling));
        using (await Host.Model.AccessReadOnlyAsync())
        {
            Assert.That((Host.Model.Job.LastFileCancelled, Host.Model.Job.LastFileAborted), Is.EqualTo((true, false)));
        }

        Volatile.Write(ref cancelMacroDone, true);
        Assert.That(await m0.WaitAsync(FakeFirmwareHost.DefaultTimeout), Is.EqualTo("\n"));
        await Invariants.AssertEndAsync();
    }
}
