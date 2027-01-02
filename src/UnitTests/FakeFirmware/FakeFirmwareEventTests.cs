using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetControlServer.Files;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using DuetControlServer.Link.Protocol.Shared;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Events of the fake firmware (M957 and <see cref="FakeFirmware.RaiseEvent"/>), run against DSF. Each test names the RRF code at 00da63feb
/// (Meltingplot fork) that the emulated behaviour rests on
/// </summary>
[TestFixture]
public class FakeFirmwareEventTests
{
    private FakeFirmwareHost? _host;
    private readonly ManualResetEventSlim _release = new();

    private FakeFirmwareHost Host => _host!;

    private FakeFirmware Firmware => Host.Firmware;

    private JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

    [TearDown]
    public async Task TearDown()
    {
        _release.Set();
        if (_host is not null)
        {
            await _host.DisposeAsync();
            _host = null;
        }
        _release.Reset();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown() => _release.Dispose();

    private async Task StartAsync(bool emulatePrinting = false)
    {
        _host = await FakeFirmwareHost.StartAsync(configureFirmware: firmware => firmware.EmulatePrinting = emulatePrinting, configureSettings: settings => settings.BufferedPrintCodes = 1);
    }

    /// <summary>
    /// Let a code return NotFinished until the test ends or <see cref="_release"/> is set
    /// </summary>
    private void HoldCode(string command) => Firmware.OnCode(command, _ => _release.IsSet ? FakeReply.Ok() : FakeReply.NotFinished);

    private bool WaitForFirmware(Func<FakeFirmware, bool> condition) => Firmware.WaitUntil(condition, FakeFirmwareHost.DefaultTimeout);

    private bool WaitForExecuted(CodeChannel channel, string code) => WaitForFirmware(firmware => firmware.GetExecutedCodes(channel).Any(item => item.Text == code));

    private static async Task<bool> WaitForAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + FakeFirmwareHost.DefaultTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }
            await Task.Delay(10);
        }
        return true;
    }

    private FakePacket[] SentPackets(Request request) => [.. Firmware.GetSentPackets().Where(packet => packet.Request == request)];

    private string[] MacroRequests(CodeChannel channel) => [.. SentPackets(Request.ExecuteMacro).Where(packet => packet.Channel == channel).Select(packet => packet.Text)];

    /// <summary>
    /// Event macro that stores its parameters in local variables and then waits in M42
    /// </summary>
    private const string ParameterMacro = "var d = param.D\nvar b = param.B\nvar p = param.P\nvar s = param.S\nM42 P1\n";

    private void AssertEventParameters(int d, int b, int p, string s)
    {
        Assert.That(WaitForExecuted(CodeChannel.Autopause, "M42 P1"), Is.True, "The event macro did not run");
        Assert.That(Firmware.TryGetLocalVariable(CodeChannel.Autopause, "d", out object? value) ? value : null, Is.EqualTo(d));
        Assert.That(Firmware.TryGetLocalVariable(CodeChannel.Autopause, "b", out value) ? value : null, Is.EqualTo(b));
        Assert.That(Firmware.TryGetLocalVariable(CodeChannel.Autopause, "p", out value) ? value : null, Is.EqualTo(p));
        Assert.That(Firmware.TryGetLocalVariable(CodeChannel.Autopause, "s", out value) ? value : null, Is.EqualTo(s));
    }

    /// <summary>
    /// An event is processed on the Autopause channel (GCodes.cpp:703-708): RRF asks DSF whether its macro exists in the system directory and runs it as
    /// a system macro with D, B, P and S, the text description (GCodes3.cpp:1605-1631, Event.cpp:108-129, :173-292). The filament status names come from
    /// FilamentSensorStatus (CANlib RRF3Common.h:139-147 at c9120ff14). The event is removed once the macro has ended (GCodes4.cpp:2005-2010)
    /// </summary>
    [Test]
    public async Task RaisedEventRunsItsMacroOnAutopause()
    {
        await StartAsync();
        Host.WriteMacro("filament-error.g", ParameterMacro);
        HoldCode("M42");

        Assert.That(Firmware.RaiseEvent(FakeEventType.FilamentError, 1, 3), Is.True);
        AssertEventParameters(1, 0, 3, "Filament error on extruder 1: noFilament");
        Assert.That(SentPackets(Request.CheckFileExists).Select(packet => packet.Text), Is.EqualTo(new[] { "0:/sys/filament-error.g" }));
        FakePacket request = SentPackets(Request.ExecuteMacro).Single();
        Assert.That(request.Channel, Is.EqualTo(CodeChannel.Autopause));
        Assert.That(request.Text, Is.EqualTo("filament-error.g"));
        Assert.That(request.IsFromCode, Is.False);
        Assert.That(Firmware.QueuedEventCount, Is.EqualTo(1));
        Assert.That(Firmware.ObjectModel.Get("state.status")?.GetValue<string>(), Is.EqualTo("busy"));

        // A similar event is not queued while the first one is being processed (Event.cpp:37-78)
        Assert.That(Firmware.RaiseEvent(FakeEventType.FilamentError, 1, 3), Is.False);
        Assert.That(Firmware.RaiseEvent(FakeEventType.FilamentError, 1, 4), Is.True);

        _release.Set();
        Assert.That(WaitForFirmware(firmware => firmware.QueuedEventCount == 0), Is.True, "The events were not finished");
        Assert.That(MacroRequests(CodeChannel.Autopause), Is.EqualTo(new[] { "filament-error.g", "filament-error.g" }));
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// M957 raises an event like a sensor does (GCodes3.cpp:1566-1601). The description of a heater fault appends the S text of M957
    /// (Event.cpp:180-185), and the description is the macro parameter S (GCodes3.cpp:1620-1625)
    /// </summary>
    [Test]
    public async Task M957RaisesAnEvent()
    {
        await StartAsync();
        Host.WriteMacro("heater-fault.g", ParameterMacro);
        HoldCode("M42");

        Assert.That(await Host.ExecuteAsync("M957 E\"heater-fault\" D2 P1 B0 S\"more\""), Is.EqualTo("\n"));
        AssertEventParameters(2, 0, 1, "Heater 2 fault: temperature rising too slowly (heater may need to be tuned): more");

        // GCodes3.cpp:1594-1600 and Event.cpp:37-78
        Assert.That(await Host.ExecuteAsync("M957 E\"heater_fault\" D2 P1"), Is.EqualTo("Warning: M957: a similar event is already queued\n"));
        _release.Set();
        Assert.That(WaitForFirmware(firmware => firmware.QueuedEventCount == 0), Is.True);
    }

    /// <summary>
    /// Errors of M957 (GCodes3.cpp:1569-1580, GCodeBuffer.cpp:578-584, :687-700)
    /// </summary>
    [TestCase("M957 D0", "missing parameter 'E'")]
    [TestCase("M957 E\"no-such-event\" D0", "Invalid event type")]
    [TestCase("M957 E\"heater-fault\"", "missing parameter 'D'")]
    [TestCase("M957 E\"heater-fault\" D256", "parameter 'D' too high")]
    public async Task M957Errors(string code, string error)
    {
        await StartAsync();
        Assert.That(await Host.ExecuteAsync(code), Does.Contain(error));
        Assert.That(Firmware.QueuedEventCount, Is.Zero);
    }

    /// <summary>
    /// Without its macro, an event that does not pause by default is only reported, as a warning for a driver stall (GCodes3.cpp:1636-1641,
    /// Event.cpp:132-156, :217-223)
    /// </summary>
    [Test]
    public async Task EventWithoutMacroIsReported()
    {
        await StartAsync();
        Assert.That(Firmware.RaiseEvent(FakeEventType.DriverStall, 2, boardAddress: 1), Is.True);
        Assert.That(WaitForFirmware(firmware => firmware.QueuedEventCount == 0), Is.True);
        Assert.That(WaitForFirmware(_ => SentPackets(Request.Message).Any(packet => packet.Text.Contains("stall"))), Is.True, "The message was not sent");

        FakePacket message = SentPackets(Request.Message).Single(packet => packet.Text.Contains("stall"));
        Assert.That(message.Text, Is.EqualTo("Driver 1.2 stall\n"));
        Assert.That(message.MessageType, Is.EqualTo(MessageTypeFlags.GenericMessage | MessageTypeFlags.LogWarn | MessageTypeFlags.WarningMessageFlag));
        Assert.That(SentPackets(Request.CheckFileExists).Select(packet => packet.Text), Is.EqualTo(new[] { "0:/sys/driver-stall.g" }));
        Assert.That(Firmware.MessageBoxCount, Is.Zero);
    }

    /// <summary>
    /// Without its macro, a pausing event opens an alert, which only pauses while a print is really running (GCodes3.cpp:1642-1656,
    /// RepRap.cpp:2374-2418)
    /// </summary>
    [Test]
    public async Task PausingEventWithoutMacroOutsideAPrintOnlyAlerts()
    {
        await StartAsync(emulatePrinting: true);
        Assert.That(Firmware.RaiseEvent(FakeEventType.HeaterFault, 1, 1), Is.True);
        Assert.That(WaitForFirmware(firmware => firmware.QueuedEventCount == 0), Is.True);
        Assert.That(Firmware.MessageBoxCount, Is.EqualTo(1));
        Assert.That(SentPackets(Request.PrintPaused), Is.Empty);
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.NotPaused));
    }

    /// <summary>
    /// Without its macro, a pausing event pauses a running print with its default reason: pause.g runs on Autopause, except for a driver error or a board
    /// over temperature, which go to eventPausing2 at once (GCodes3.cpp:1642-1656, GCodes4.cpp:558-567, :602-611, :1988-2010, Event.cpp:132-156)
    /// </summary>
    [TestCase(FakeEventType.FilamentError, PrintPausedReason.Filament, true)]
    [TestCase(FakeEventType.HeaterFault, PrintPausedReason.HeaterFault, true)]
    [TestCase(FakeEventType.DriverError, PrintPausedReason.DriverError, false)]
    [TestCase(FakeEventType.BoardOverTemperature, PrintPausedReason.BoardOverTemperature, false)]
    public async Task PausingEventWithoutMacroPausesThePrint(FakeEventType type, PrintPausedReason reason, bool runsPauseG)
    {
        await StartAsync(emulatePrinting: true);
        await Host.ExecuteAsync("G1 H1 X0 Y0 Z0");
        Host.WriteMacro("pause.g", "M118 S\"pause\"\n");
        HoldCode("G4");
        const string content = "G1 X1\nG4 P10\nG1 X2\n";
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", "job.g"), content);
        await Host.ExecuteAsync("M32 \"job.g\"");
        Assert.That(WaitForExecuted(CodeChannel.File, "G4 P10"), Is.True);

        Assert.That(Firmware.RaiseEvent(type, 0), Is.True);
        Assert.That(await WaitForAsync(() => Jobs.IsPaused), Is.True, "DSF did not pause the job");
        FakePacket paused = SentPackets(Request.PrintPaused).Single();
        Assert.That(paused.PauseReason, Is.EqualTo(reason));
        Assert.That(paused.FilePosition, Is.EqualTo((uint)content.IndexOf("G4 P10", StringComparison.Ordinal)));
        Assert.That(MacroRequests(CodeChannel.Autopause), Is.EqualTo(runsPauseG ? new[] { "pause.g" } : Array.Empty<string>()));
        Assert.That(WaitForFirmware(firmware => firmware.QueuedEventCount == 0), Is.True);
        Assert.That(Firmware.MessageBoxCount, Is.EqualTo(1));
        Assert.That(Firmware.PauseState, Is.EqualTo(FakePauseState.Paused));
    }
}
