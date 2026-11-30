using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetControlServer.Files;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Machine emulation of the fake firmware with <see cref="FakeFirmware.EmulateMachine"/>, run against DSF. Each test names the RRF code at 00da63feb
/// (Meltingplot fork) that the emulated behaviour rests on
/// </summary>
[TestFixture]
public class FakeFirmwareMachineTests
{
    /// <summary>
    /// A machine with three homed axes, one extruder and tool 0 with heater 1, at Z 10 and an uptime of 100 s
    /// </summary>
    private const string Machine = """
        {
            "heat": {
                "heaters": [
                    null,
                    { "active": 0, "current": 20, "max": 300, "min": -273.1, "standby": 0, "state": "off" }
                ]
            },
            "move": {
                "axes": [
                    { "letter": "X", "homed": true, "visible": true, "min": 0, "max": 200, "machinePosition": 0, "userPosition": 0 },
                    { "letter": "Y", "homed": true, "visible": true, "min": 0, "max": 200, "machinePosition": 0, "userPosition": 0 },
                    { "letter": "Z", "homed": true, "visible": true, "min": 0, "max": 100, "machinePosition": 10, "userPosition": 10 }
                ],
                "extruders": [ { "filament": "PLA", "position": 0 } ],
                "virtualEPos": 0
            },
            "tools": [
                {
                    "active": [0], "extruders": [0], "filamentExtruder": 0, "heaters": [1], "isRetracted": false, "mix": [1], "number": 0,
                    "retraction": { "extraRestart": 0, "length": 0, "speed": 20, "unretractSpeed": 20, "zHop": 0 },
                    "standby": [0], "state": "off"
                }
            ]
        }
        """;

    private FakeFirmwareHost? _host;
    private ManualResetEventSlim? _release;

    private FakeFirmwareHost Host => _host!;

    private FakeFirmware Firmware => Host.Firmware;

    private FakeObjectModel Model => Firmware.ObjectModel;

    private JobProcessor Jobs => Host.Services.GetRequiredService<JobProcessor>();

    [TearDown]
    public async Task TearDown()
    {
        _release?.Set();
        if (_host is not null)
        {
            await _host.DisposeAsync();
            _host = null;
        }
        _release?.Dispose();
        _release = null;
    }

    /// <summary>
    /// Start DSF with the machine of <see cref="Machine"/>, printing emulated as well
    /// </summary>
    /// <param name="change">Optional change of the model before the emulation reads it</param>
    private async Task StartAsync(Action<FakeObjectModel>? change = null)
    {
        _host = await FakeFirmwareHost.StartAsync(configureFirmware: firmware =>
        {
            firmware.EmulatePrinting = true;
            foreach ((string key, JsonNode? value) in JsonNode.Parse(Machine)!.AsObject())
            {
                firmware.ObjectModel.Set(key, value);
            }
            firmware.ObjectModel.Set("state.currentTool", -1);
            firmware.ObjectModel.Set("state.previousTool", -1);
            firmware.ObjectModel.Set("state.upTime", 100);
            firmware.ObjectModel.Set("state.msUpTime", 0);
            change?.Invoke(firmware.ObjectModel);
            firmware.EmulateMachine = true;
        }, configureSettings: settings => settings.BufferedPrintCodes = 1);
    }

    private double Number(string path) => Model.GetNumber(path) ?? double.NaN;

    private double[] UserPosition => [.. Enumerable.Range(0, 3).Select(axis => Number($"move.axes[{axis}].userPosition"))];

    private double[] MachinePosition => [.. Enumerable.Range(0, 3).Select(axis => Number($"move.axes[{axis}].machinePosition"))];

    private string[] MacroRequests(CodeChannel channel) =>
        [.. Firmware.GetSentPackets().Where(packet => packet.Request == Request.ExecuteMacro && packet.Channel == channel).Select(packet => packet.Text)];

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

    /// <summary>
    /// Absolute and relative moves (GCodes.cpp:2574-2632), F kept in the frame (GCodes.cpp:2181-2184), G90/G91 (GCodes2.cpp:624-632). A macro frame is
    /// a copy of its caller's (GCodeMachineState.cpp:41-53) and is dropped at its end, so its G91 and F do not leak (GCodeMachineState.cpp:336-345)
    /// </summary>
    [Test]
    public async Task MovesFollowTheModalStateOfTheirFrame()
    {
        await StartAsync();
        await Host.ExecuteAsync("G90");
        await Host.ExecuteAsync("G1 X10 Y20 F600");
        Assert.That(UserPosition, Is.EqualTo(new[] { 10.0, 20, 10 }));
        Assert.That(MachinePosition, Is.EqualTo(new[] { 10.0, 20, 10 }));

        Host.WriteMacro("relative.g", "G91\nG1 X1 F100\nG1 Z-2\n");
        await Host.ExecuteAsync("M98 P\"relative.g\"");
        Assert.That(UserPosition, Is.EqualTo(new[] { 11.0, 20, 8 }));

        await Host.ExecuteAsync("G1 X5");
        Assert.That(UserPosition, Is.EqualTo(new[] { 5.0, 20, 8 }), "G91 of the macro leaked");
    }

    /// <summary>
    /// A move fails with "insufficient axes homed" if it names an axis that is not homed, without moving any axis (GCodes.cpp:2680-2684)
    /// </summary>
    [Test]
    public async Task MoveOfAnAxisThatIsNotHomedFails()
    {
        await StartAsync(model => model.Set("move.axes[2].homed", false));
        Assert.That(await Host.ExecuteAsync("G1 X5 Z20 F600"), Does.Contain("insufficient axes homed"));
        Assert.That(UserPosition, Is.EqualTo(new[] { 0.0, 0, 10 }));
        await Host.ExecuteAsync("G1 X5");
        Assert.That(UserPosition, Is.EqualTo(new[] { 5.0, 0, 10 }));
    }

    /// <summary>
    /// The clock: a move adds its length over its feed rate, G4 starts after the queued moves (GCodes.cpp:4100-4133) and M400 waits for them
    /// (GCodes5.cpp:63-65). state.upTime and state.msUpTime report it (RepRap.cpp:362, :382)
    /// </summary>
    [Test]
    public async Task MovesAndDwellsAdvanceTheClock()
    {
        await StartAsync();
        Assert.That(Firmware.MachineClockMilliseconds, Is.EqualTo(100_000));
        await Host.ExecuteAsync("G1 X60 F600");
        Assert.That(Firmware.MachineClockMilliseconds, Is.EqualTo(100_000), "A move does not wait for itself");
        await Host.ExecuteAsync("G4 P500");
        Assert.That(Firmware.MachineClockMilliseconds, Is.EqualTo(106_500));
        await Host.ExecuteAsync("G1 X0 Y80");
        await Host.ExecuteAsync("M400");
        Assert.That(Firmware.MachineClockMilliseconds, Is.EqualTo(116_500));
        Assert.That(Number("state.upTime"), Is.EqualTo(116));
        Assert.That(Number("state.msUpTime"), Is.EqualTo(500));
    }

    /// <summary>
    /// T-codes (GCodes2.cpp:4978-5085) with the tool change states (GCodes4.cpp:415-542): restore point 2 with the old tool, state.previousTool, the
    /// old tool on standby and the new one active (Tool.cpp:612-643), and the macros that P allows (Tool.h:37-40). T R takes the tool of a restore point.
    /// The macros exist, so RRF does not fall back to tfree.g, tpre.g or tpost.g (GCodes4.cpp:435-438, :463-466, :516-519), which is not emulated
    /// </summary>
    [Test]
    public async Task TCodesChangeTheToolWithItsMacros()
    {
        await StartAsync();
        foreach (string macro in new[] { "tfree0.g", "tpre0.g", "tpost0.g" })
        {
            Host.WriteMacro(macro, string.Empty);
        }
        await Host.ExecuteAsync("M568 P0 R150 S200");
        await Host.ExecuteAsync("G1 X50 F1200");
        await Host.ExecuteAsync("T0");
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(new[] { "tpre0.g", "tpost0.g" }));
        Assert.That(Number("state.currentTool"), Is.Zero);
        Assert.That(Number("state.previousTool"), Is.EqualTo(-1));
        Assert.That(Model.GetString("tools[0].state"), Is.EqualTo("active"));
        Assert.That(Model.GetString("heat.heaters[1].state"), Is.EqualTo("active"));
        Assert.That(Number("heat.heaters[1].active"), Is.EqualTo(200));
        Assert.That(Number("state.restorePoints[2].coords[0]"), Is.EqualTo(50));
        Assert.That(Number("state.restorePoints[2].toolNumber"), Is.EqualTo(-1));
        Assert.That(Number("state.restorePoints[2].feedRate"), Is.EqualTo(1200));

        await Host.ExecuteAsync("T-1");
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(new[] { "tpre0.g", "tpost0.g", "tfree0.g" }));
        Assert.That(Number("state.currentTool"), Is.EqualTo(-1));
        Assert.That(Number("state.previousTool"), Is.Zero);
        Assert.That(Model.GetString("tools[0].state"), Is.EqualTo("standby"));
        Assert.That(Model.GetString("heat.heaters[1].state"), Is.EqualTo("standby"));
        Assert.That(Number("heat.heaters[1].standby"), Is.EqualTo(150));
        Assert.That(Number("state.restorePoints[2].toolNumber"), Is.Zero);

        // G1 R2 moves relative to the restore point, only on the named axes (GCodes.cpp:2608-2614)
        await Host.ExecuteAsync("G1 X100 Y30");
        await Host.ExecuteAsync("G1 R2 X0");
        Assert.That(UserPosition, Is.EqualTo(new[] { 50.0, 30, 10 }));

        await Host.ExecuteAsync("T R2 P0");
        Assert.That(Number("state.currentTool"), Is.Zero);
        await Host.ExecuteAsync("T-1 P0");
        Assert.That(Number("state.currentTool"), Is.EqualTo(-1));
        Assert.That(MacroRequests(CodeChannel.HTTP), Has.Length.EqualTo(3), "P0 ran tool change macros");
    }

    /// <summary>
    /// M568 (GCodes.cpp:4161-4290, Tool.cpp:797-831) and M116 (GCodes2.cpp:2082-2223): heating takes no time, a heater that is on reaches its set
    /// temperature during the wait
    /// </summary>
    [Test]
    public async Task M568AndM116SetAndReachToolTemperatures()
    {
        await StartAsync();
        Assert.That(await Host.ExecuteAsync("M568 P0 S300"), Does.Contain("Requested temperature out of range"));
        await Host.ExecuteAsync("M568 P0 R150 S200 A2");
        Assert.That(Model.GetString("heat.heaters[1].state"), Is.EqualTo("active"));
        Assert.That(Number("tools[0].active[0]"), Is.EqualTo(200));
        Assert.That(Number("tools[0].standby[0]"), Is.EqualTo(150));
        Assert.That(Number("heat.heaters[1].current"), Is.EqualTo(20));
        await Host.ExecuteAsync("M116 P0");
        Assert.That(Number("heat.heaters[1].current"), Is.EqualTo(200));
        Assert.That(await Host.ExecuteAsync("M568 P0"), Does.Contain("Tool 0: active/standby temperature(s) 200.0/150.0"));
        await Host.ExecuteAsync("M568 P0 A1");
        Assert.That(Model.GetString("heat.heaters[1].state"), Is.EqualTo("standby"));
        await Host.ExecuteAsync("M568 P0 A0");
        Assert.That(Model.GetString("heat.heaters[1].state"), Is.EqualTo("off"));
        Assert.That(await Host.ExecuteAsync("M568 S100"), Does.Contain("No tool number given and no current tool"));
    }

    /// <summary>
    /// M116 without parameters waits for the heaters of every tool and then for the bed and chamber heaters of every slot (GCodes2.cpp:2186-2220,
    /// Heat::SlowHeatersAtSetTemperatures at Heat.cpp:618-641, slots from heat.bedHeaterMapping and heat.chamberHeaterMapping at Heat.cpp:108-130).
    /// A heater in none of them is not waited for, and one that is off stays as it is (Heat::HeaterAtSetTemperature, Heat.cpp:644-670)
    /// </summary>
    [Test]
    public async Task M116WithoutParametersWaitsForEveryToolAndTheBedAndChamberHeaters()
    {
        await StartAsync(model => model.Set("heat", JsonNode.Parse("""
            {
                "bedHeaterMapping": [ [0, 4] ],
                "chamberHeaterMapping": [ [], [2] ],
                "heaters": [
                    { "active": 60, "current": 20, "max": 120, "min": -273.1, "standby": 0, "state": "active" },
                    { "active": 0, "current": 20, "max": 300, "min": -273.1, "standby": 0, "state": "off" },
                    { "active": 0, "current": 20, "max": 80, "min": -273.1, "standby": 40, "state": "standby" },
                    { "active": 100, "current": 20, "max": 300, "min": -273.1, "standby": 0, "state": "active" },
                    { "active": 50, "current": 20, "max": 120, "min": -273.1, "standby": 0, "state": "off" }
                ]
            }
            """)));
        await Host.ExecuteAsync("M568 P0 S200 A2");

        await Host.ExecuteAsync("M116");
        Assert.That(Number("heat.heaters[1].current"), Is.EqualTo(200), "tool heater");
        Assert.That(Number("heat.heaters[0].current"), Is.EqualTo(60), "bed heater");
        Assert.That(Number("heat.heaters[2].current"), Is.EqualTo(40), "chamber heater on standby");
        Assert.That(Number("heat.heaters[3].current"), Is.EqualTo(20), "heater of no tool, bed or chamber");
        Assert.That(Number("heat.heaters[4].current"), Is.EqualTo(20), "bed heater that is off");
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// E moves the drives of the current tool, relative with M83 and against the virtual extruder position with M82 (GCodes.cpp:2204-2303,
    /// GCodes2.cpp:1691-1699). An extruder-only move takes its time at the feed rate
    /// </summary>
    [Test]
    public async Task ExtrusionFollowsTheExtruderMode()
    {
        await StartAsync();
        await Host.ExecuteAsync("T0 P0");
        await Host.ExecuteAsync("M83");
        await Host.ExecuteAsync("G1 E2 F60");
        Assert.That(Number("move.extruders[0].position"), Is.EqualTo(2));
        Assert.That(Number("move.virtualEPos"), Is.EqualTo(2));
        await Host.ExecuteAsync("M82");
        await Host.ExecuteAsync("G1 E5");
        await Host.ExecuteAsync("G1 E1");
        Assert.That(Number("move.extruders[0].position"), Is.EqualTo(1));
        Assert.That(Number("move.virtualEPos"), Is.EqualTo(1));
        await Host.ExecuteAsync("M400");
        Assert.That(Firmware.MachineClockMilliseconds, Is.EqualTo(100_000 + (2 + 3 + 4) * 1000));
    }

    /// <summary>
    /// M207 (GCodes2.cpp:2858-2877, Tool.cpp:903-944) and G10/G11 without parameters (GCodes.cpp:4759-4856, GCodes4.cpp:1793-1860): the retraction moves
    /// the drives and hops Z, as far as the axis maximum allows; the hop is a tool offset in Z, so the user position stays
    /// </summary>
    [Test]
    public async Task FirmwareRetractionMovesTheExtruderAndHopsZ()
    {
        await StartAsync();
        await Host.ExecuteAsync("T0 P0");
        await Host.ExecuteAsync("M207 S1 R0.5 F600 T300 Z0.4");
        Assert.That(Number("tools[0].retraction.length"), Is.EqualTo(1));
        Assert.That(Number("tools[0].retraction.extraRestart"), Is.EqualTo(0.5));
        Assert.That(Number("tools[0].retraction.speed"), Is.EqualTo(10));
        Assert.That(Number("tools[0].retraction.unretractSpeed"), Is.EqualTo(5));
        Assert.That(Number("tools[0].retraction.zHop"), Is.EqualTo(0.4));

        await Host.ExecuteAsync("G10");
        Assert.That(Number("move.extruders[0].position"), Is.EqualTo(-1));
        Assert.That(MachinePosition[2], Is.EqualTo(10.4));
        Assert.That(UserPosition[2], Is.EqualTo(10));
        Assert.That(Model.GetBool("tools[0].isRetracted"), Is.True);
        await Host.ExecuteAsync("G10");
        Assert.That(Number("move.extruders[0].position"), Is.EqualTo(-1), "A retracted tool retracted again");

        await Host.ExecuteAsync("G11");
        Assert.That(Number("move.extruders[0].position"), Is.EqualTo(0.5));
        Assert.That(MachinePosition[2], Is.EqualTo(10));
        Assert.That(Model.GetBool("tools[0].isRetracted"), Is.False);

        // GCodes4.cpp:1808-1824
        await Host.ExecuteAsync("G1 Z99.8 F6000");
        await Host.ExecuteAsync("G10");
        Assert.That(MachinePosition[2], Is.EqualTo(100));
        Assert.That(UserPosition[2], Is.EqualTo(99.8));
    }

    /// <summary>
    /// M703 runs config.g of the filament of the current tool (GCodes2.cpp:4529-4548) and fails without a tool
    /// </summary>
    [Test]
    public async Task M703RunsTheFilamentConfiguration()
    {
        await StartAsync();
        Assert.That(await Host.ExecuteAsync("M703"), Does.Contain("No tool selected"));
        Directory.CreateDirectory(Path.Combine(Host.BaseDirectory, "filaments", "PLA"));
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "filaments", "PLA", "config.g"), "M207 S2\n");
        await Host.ExecuteAsync("T0 P0");
        await Host.ExecuteAsync("M703");
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(new[] { "0:/filaments/PLA/config.g" }));
        Assert.That(Number("tools[0].retraction.length"), Is.EqualTo(2));
    }

    /// <summary>
    /// The pause restore point takes the user position, the feed rate of File, the virtual extruder position and the tool (GCodes.cpp:1295-1331, :1372,
    /// RawMove.cpp:305-331); the resume moves back to it, Z last (GCodes4.cpp:613-695), and takes back the virtual extruder position (RawMove.cpp:334-343).
    /// While RRF prints, job.file.fileName names the file (PrintMonitor.cpp:89)
    /// </summary>
    [Test]
    public async Task PauseAndResumeRestoreThePosition()
    {
        await StartAsync();
        _release = new ManualResetEventSlim();
        ManualResetEventSlim release = _release;
        Firmware.OnCode("G4", code => (code.Channel == CodeChannel.File && !release.IsSet) ? FakeReply.NotFinished : null);
        Host.WriteMacro("pause.g", "G91\nG1 Z20\nG90\nG1 X150 Y150 E-3\n");
        Host.WriteMacro("resume.g", "G1 E3\n");
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", "job.g"), "T0 P0\nM83\nG1 X10 Y20 Z5 E1 F1200\nG4 P10\nG1 X20\n");
        await Host.ExecuteAsync("M32 \"job.g\"");
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.File).Any(code => code.Text == "G4 P10"), FakeFirmwareHost.DefaultTimeout), Is.True);
        Assert.That(Model.GetString("job.file.fileName"), Is.EqualTo("0:/gcodes/job.g"));

        await Host.ExecuteAsync("M25");
        Assert.That(Firmware.WaitUntil(firmware => firmware.PauseState == FakePauseState.Paused, FakeFirmwareHost.DefaultTimeout), Is.True);
        Assert.That(Enumerable.Range(0, 3).Select(axis => Number($"state.restorePoints[1].coords[{axis}]")), Is.EqualTo(new[] { 10.0, 20, 5 }));
        Assert.That(Number("state.restorePoints[1].feedRate"), Is.EqualTo(1200));
        Assert.That(Number("state.restorePoints[1].extruderPos"), Is.EqualTo(1));
        Assert.That(Number("state.restorePoints[1].toolNumber"), Is.Zero);
        Assert.That(UserPosition, Is.EqualTo(new[] { 150.0, 150, 25 }));

        release.Set();
        await Host.ExecuteAsync("M24");
        Assert.That(UserPosition, Is.EqualTo(new[] { 10.0, 20, 5 }));
        Assert.That(Number("move.virtualEPos"), Is.EqualTo(1));
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "DSF did not finish the job");
        Assert.That(Firmware.WaitUntil(firmware => !firmware.IsPrinting, FakeFirmwareHost.DefaultTimeout), Is.True);
        Assert.That(Firmware.WaitUntil(firmware => firmware.ObjectModel.Get("job.file.fileName") is null, FakeFirmwareHost.DefaultTimeout), Is.True);
        Assert.That(Firmware.GetStatusHistory().Select(change => change.Status), Is.EqualTo(new[] { "idle", "processing", "pausing", "paused", "resuming", "processing", "idle" }));
    }

    /// <summary>
    /// When the print stops, the current tool loses its Z hop into the user position and its retracted state (GCodes.cpp:5008-5014)
    /// </summary>
    [Test]
    public async Task StopEndsTheRetractionOfTheCurrentTool()
    {
        await StartAsync();
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", "job.g"), "T0 P0\nM207 S1 Z0.5\nG10\n");
        await Host.ExecuteAsync("M32 \"job.g\"");
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "DSF did not finish the job");
        Assert.That(Firmware.WaitUntil(firmware => !firmware.IsPrinting, FakeFirmwareHost.DefaultTimeout), Is.True);
        Assert.That(MachinePosition[2], Is.EqualTo(10.5));
        Assert.That(UserPosition[2], Is.EqualTo(10.5));
        Assert.That(Model.GetBool("tools[0].isRetracted"), Is.False);
        Assert.That(Number("move.extruders[0].position"), Is.EqualTo(-1), "The stop unretracted");
    }
}
