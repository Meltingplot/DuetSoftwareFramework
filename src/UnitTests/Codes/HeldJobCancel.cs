using System;
using System.IO;
using System.Linq;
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
/// K34 of design/open-findings.md: M0 from another channel for a job that a feed hold (M25.1) has stopped
/// </summary>
/// <remarks>
/// <para>
/// DSF checks RRF's status, pops the job channels as for a pause and cancels the job (MCodeHandler.cs:132-157, LinkInterface.cs:598-608), and only then
/// sends the M0. RRF drops its side when it executes the M0 (GCodes2.cpp:849-859, GCodes3.cpp:1415-1439 at RRF cabed34a9). The epoch of File does not
/// change, so DSF takes everything RRF sends for the job in between as current (Processor.IsStale).
/// </para>
/// <para>
/// RRF runs nothing on File while the hold is active (GCodes.cpp:716-727), so the window needs a release of the hold (M24 from another channel here)
/// that reaches RRF between DSF's check and the M0. The tests hold the M0 in DSF after its handler has run to keep the window open.
/// </para>
/// </remarks>
[TestFixture, FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class HeldJobCancel
{
    private const string JobFile = "job.g";

    private const string Reason = "K34: M0 for a held job ends the job in DSF before RRF has taken the M0, without a new epoch";

    private readonly TaskCompletionSource _m0Processed = NewSignal(), _releaseM0 = NewSignal();
    private readonly TaskCompletionSource _macroEndReached = NewSignal(), _releaseMacroEnd = NewSignal();
    private volatile bool _dwellDone;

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
        _releaseMacroEnd.TrySetResult();
        _dwellDone = true;
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }
    }

    /// <summary>
    /// Start a job. G4 does not complete until <see cref="_dwellDone"/> is set, M39 on File waits in DSF for <see cref="_releaseMacroEnd"/>, and M0 from
    /// Telnet waits in DSF for <see cref="_releaseM0"/> once its handler has run
    /// </summary>
    private async Task StartJobAsync(string job, string macro)
    {
        static bool IsM0(Code code) => code.Channel == CodeChannel.Telnet && code.MajorNumber == 0;
        static bool IsMacroEnd(Code code) => code.Channel == CodeChannel.File && code.MajorNumber == 39;

        _host = await FakeFirmwareHost.StartAsync(configureFirmware: firmware => firmware.EmulatePrinting = true,
            configureServices: services => services.AddKeyedSingleton<ICodeHandler>(Keys.MCodes, (provider, _) => new HoldingCodeHandler(
                new HoldingCodeHandler(ActivatorUtilities.CreateInstance<MCodeHandler>(provider), IsM0, _m0Processed, _releaseM0.Task, true),
                IsMacroEnd, _macroEndReached, _releaseMacroEnd.Task)));
        _invariants = JobInvariants.Attach(Host);
        Firmware.OnCode("G4", _ => _dwellDone ? FakeReply.Ok() : FakeReply.NotFinished);
        Host.WriteMacro("k34.g", macro);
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
    /// Send the M0 and wait until DSF has ended the job, with the M0 still in DSF
    /// </summary>
    private async Task<Task<string>> StartCancelAsync()
    {
        Task<string> m0 = Host.StartCode("M0", CodeChannel.Telnet);
        await _m0Processed.Task.WaitAsync(FakeFirmwareHost.DefaultTimeout);
        return m0;
    }

    private int PacketsOfFile(FirmwareRequest request) => Firmware.GetSentPackets().Count(packet => packet.Channel == CodeChannel.File && packet.Request == request);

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
    /// The hold is released before RRF gets the M0. RRF refuses the M0 then and goes on with the job (GCodes2.cpp:849, :881-885), so DSF must still have it
    /// </summary>
    [TestCaseSource(nameof(JobsWithAMacro)), Explicit(Reason)]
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
    /// The macro of the job has ended in DSF, and RRF gets MacroCompleted during the hold, so it closes the macro only after the release. DSF has popped
    /// the macro by then, and the closal pops its base level: "Stack underrun on channel File" ends the link thread (Processor.cs:364-370)
    /// </summary>
    [Test, Explicit(Reason)]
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
}
