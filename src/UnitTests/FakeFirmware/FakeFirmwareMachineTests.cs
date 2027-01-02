using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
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

    /// <summary>
    /// Write a macro of a filament profile, 0:/filaments/name/file
    /// </summary>
    private void WriteFilamentMacro(string filament, string fileName, string content)
    {
        Directory.CreateDirectory(Path.Combine(Host.BaseDirectory, "filaments", filament));
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "filaments", filament, fileName), content);
    }

    /// <summary>
    /// M701 and M702 (GCodes.cpp:4861-4952) need a tool, report the loaded filament without S, refuse another filament while one is loaded and do nothing
    /// for the loaded one. The filament changes when the state machine takes the step after load.g or unload.g (GCodes4.cpp:1862-1886), so unload.g still
    /// sees the old filament and load.g none. P0 leaves the macro out (GCodeBuffer::TryGetBValue), M702 without a filament does nothing
    /// </summary>
    [Test]
    public async Task M701AndM702ChangeTheFilamentAfterTheirMacros()
    {
        await StartAsync();
        Assert.That(await Host.ExecuteAsync("M701 S\"PETG\""), Does.Contain("No tool selected"));
        await Host.ExecuteAsync("T0 P0");
        Assert.That(await Host.ExecuteAsync("M701"), Does.Contain("Loaded filament in the selected tool: PLA"));
        Assert.That(await Host.ExecuteAsync("M701 S\"PETG\""), Does.Contain("Unload the current filament before you attempt to load another one"));
        await Host.ExecuteAsync("M701 S\"pla\"");
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.Empty, "M701 of the loaded filament ran load.g");

        // Each macro records in the retraction settings whether it saw the filament it changes
        WriteFilamentMacro("PLA", "unload.g", "M207 S{move.extruders[0].filament == \"PLA\" ? 1 : 2}\n");
        WriteFilamentMacro("PETG", "load.g", "M207 R{move.extruders[0].filament == \"\" ? 1 : 2}\n");
        await Host.ExecuteAsync("M702");
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(new[] { "0:/filaments/PLA/unload.g" }));
        Assert.That(Model.GetString("move.extruders[0].filament"), Is.Empty);
        Assert.That(Number("tools[0].retraction.length"), Is.EqualTo(1), "unload.g did not see the filament it unloads");
        await Host.ExecuteAsync("M702");
        Assert.That(MacroRequests(CodeChannel.HTTP), Has.Length.EqualTo(1), "M702 without a filament ran a macro");
        Assert.That(await Host.ExecuteAsync("M701"), Does.Contain("No filament loaded in the selected tool"));

        Assert.That(await Host.ExecuteAsync("M701 S\"PE,TG\""), Does.Contain("Filament names must not contain commas"));
        await Host.ExecuteAsync("M701 S\"PETG\"");
        Assert.That(MacroRequests(CodeChannel.HTTP), Is.EqualTo(new[] { "0:/filaments/PLA/unload.g", "0:/filaments/PETG/load.g" }));
        Assert.That(Model.GetString("move.extruders[0].filament"), Is.EqualTo("PETG"));
        Assert.That(Number("tools[0].retraction.extraRestart"), Is.EqualTo(1), "load.g saw a filament");

        await Host.ExecuteAsync("M702 P0");
        Assert.That(Model.GetString("move.extruders[0].filament"), Is.Empty);
        await Host.ExecuteAsync("M701 S\"ABS\" P0");
        Assert.That(Model.GetString("move.extruders[0].filament"), Is.EqualTo("ABS"));
        Assert.That(MacroRequests(CodeChannel.HTTP), Has.Length.EqualTo(2), "P0 ran a macro");
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// M92 E (GCodes2.cpp:1739-1758): one value for every extruder (GCodeBuffer::GetFloatArray with doPad), S converts from that microstepping to the
    /// current one (Move2.cpp:162-178), the value is at least MinimumStepsPerMm (Configuration.h:45). AdjustEndpoint (GCodes.cpp:351-362) leaves the
    /// extruder position at 0
    /// </summary>
    [Test]
    public async Task M92ESetsTheStepsPerMmAndZeroesTheExtruderPosition()
    {
        await StartAsync(model =>
        {
            model.Set("move.extruders[0].stepsPerMm", 420);
            model.Set("move.extruders[0].microstepping", JsonNode.Parse("""{ "interpolated": true, "value": 16 }"""));
        });
        await Host.ExecuteAsync("T0 P0");
        await Host.ExecuteAsync("M83");
        await Host.ExecuteAsync("G1 E5 F600");
        Assert.That(Number("move.extruders[0].position"), Is.EqualTo(5));

        await Host.ExecuteAsync("M92 E831");
        Assert.That(Number("move.extruders[0].stepsPerMm"), Is.EqualTo(831));
        Assert.That(Number("move.extruders[0].position"), Is.Zero);
        await Host.ExecuteAsync("M92 E415 S8");
        Assert.That(Number("move.extruders[0].stepsPerMm"), Is.EqualTo(830));
        await Host.ExecuteAsync("M92 E0");
        Assert.That(Number("move.extruders[0].stepsPerMm"), Is.EqualTo(0.01));
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// M220 (GCodes2.cpp:2883-2910) and M221 (GCodes2.cpp:2912-2950) set move.speedFactor and move.extruders[].factor (Move.cpp:196, :292). They apply to
    /// moves that name an axis outside system macros (GCodes.cpp:2166): the feed rate (GCodes.cpp:2184-2188) and the extrusion (GCodes.cpp:2288-2290).
    /// An extruder-only move and a move of a tool change macro (GCodes.cpp:3848-3866) keep their values
    /// </summary>
    [Test]
    public async Task M220AndM221ScaleTheMovesWithAxesOutsideSystemMacros()
    {
        await StartAsync();
        Assert.That(await Host.ExecuteAsync("M221 S95"), Does.Contain("No tool selected"));
        Assert.That(await Host.ExecuteAsync("M220 S0.5"), Does.Contain("Invalid speed factor"));
        Assert.That(await Host.ExecuteAsync("M220 S-1"), Does.Contain("value must be greater than zero"));
        await Host.ExecuteAsync("M221 D0 S250");
        Assert.That(Number("move.extruders[0].factor"), Is.EqualTo(2));
        Host.WriteMacro("tpost0.g", "G1 X10 E2 F600\n");
        await Host.ExecuteAsync("M220 S50");
        await Host.ExecuteAsync("M221 D0 S50");
        Assert.That(Number("move.speedFactor"), Is.EqualTo(0.5));
        Assert.That(Number("move.extruders[0].factor"), Is.EqualTo(0.5));
        await Host.ExecuteAsync("M83");
        await Host.ExecuteAsync("T0");
        Assert.That(Number("move.extruders[0].position"), Is.EqualTo(2), "tpost0.g took the extrusion factor");

        await Host.ExecuteAsync("M400");
        long start = Firmware.MachineClockMilliseconds;
        await Host.ExecuteAsync("G1 X40 E2 F600");
        await Host.ExecuteAsync("M400");
        Assert.That(Number("move.extruders[0].position"), Is.EqualTo(3));
        Assert.That(Firmware.MachineClockMilliseconds - start, Is.EqualTo(6000), "30 mm at half of 600 mm/min");
        await Host.ExecuteAsync("G1 E2");
        Assert.That(Number("move.extruders[0].position"), Is.EqualTo(5), "An extruder-only move took the extrusion factor");

        await Host.ExecuteAsync("M221 S80");
        Assert.That(Number("move.extruders[0].factor"), Is.EqualTo(0.8));
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// M572 with one value (Move2.cpp:262-358): no negative value, the extruders of D or of the current tool, k0 = k1 and an infinite d, which the object
    /// model shows as null (ExtruderShaper.cpp:22-24, ObjectModel.cpp:1662-1665), and the obsolete pressureAdvance (Move.cpp:307)
    /// </summary>
    [Test]
    public async Task M572SetsThePressureAdvanceOfTheToolOrOfD()
    {
        await StartAsync();
        Assert.That(await Host.ExecuteAsync("M572 S-0.1"), Does.Contain("pressure advance values must be non-negative"));
        Assert.That(await Host.ExecuteAsync("M572 S0.05"), Does.Contain("No tool selected"));
        await Host.ExecuteAsync("T0 P0");
        await Host.ExecuteAsync("M572 S0.05");
        Assert.That(Number("move.extruders[0].pressAdv.k0"), Is.EqualTo(0.05));
        Assert.That(Number("move.extruders[0].pressAdv.k1"), Is.EqualTo(0.05));
        Assert.That(Model.Get("move.extruders[0].pressAdv.d"), Is.Null);
        Assert.That(Number("move.extruders[0].pressureAdvance"), Is.EqualTo(0.05));
        Assert.That(await Host.ExecuteAsync("M572 D1 S0.1"), Does.Contain("Invalid extruder number '1'"));
        await Host.ExecuteAsync("M572 D0 S0.02");
        Assert.That(Number("move.extruders[0].pressureAdvance"), Is.EqualTo(0.02));
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// M309 (GCodes2.cpp:3168-3173, Tool.cpp:950-986): the tool of P or the current one (GCodes.cpp:4136-4158), S and T padded to the heaters of the tool,
    /// A in ms, reported as tools[].feedForwardPwm, the obsolete feedForward, feedForwardTemp and feedForwardAdvance (Tool.cpp:113-116)
    /// </summary>
    [Test]
    public async Task M309SetsTheFeedForwardOfATool()
    {
        await StartAsync();
        Assert.That(await Host.ExecuteAsync("M309 S0.1"), Does.Contain("No tool number given and no current tool"));
        Assert.That(await Host.ExecuteAsync("M309 P1 S0.1"), Does.Contain("Invalid tool number"));
        await Host.ExecuteAsync("M309 P0 S0.04 T30 A120");
        Assert.That(Number("tools[0].feedForwardPwm[0]"), Is.EqualTo(0.04));
        Assert.That(Number("tools[0].feedForward[0]"), Is.EqualTo(0.04));
        Assert.That(Number("tools[0].feedForwardTemp[0]"), Is.EqualTo(30));
        Assert.That(Number("tools[0].feedForwardAdvance"), Is.EqualTo(120));
        await Host.ExecuteAsync("T0 P0");
        await Host.ExecuteAsync("M309 S0.02");
        Assert.That(Number("tools[0].feedForwardPwm[0]"), Is.EqualTo(0.02));
        Assert.That(Number("tools[0].feedForwardTemp[0]"), Is.EqualTo(30), "S changed T");
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// M591 for a rotating magnet monitor (GCodes2.cpp:4168-4173, FilamentMonitor.cpp:205-275, RotatingMagnetFilamentMonitor.cpp:129-174): D first, C only
    /// with P, P0 deletes the monitor, P3 without C deletes it and fails (FilamentMonitor.cpp:225-230, :283), P3 with C creates one with the defaults
    /// (RotatingMagnetFilamentMonitor.h:39-42), and an extruder without a monitor reports that
    /// </summary>
    [Test]
    public async Task M591ConfiguresARotatingMagnetMonitor()
    {
        await StartAsync(model => model.Set("sensors", JsonNode.Parse("""{ "filamentMonitors": [ null ] }""")));
        Assert.That(await Host.ExecuteAsync("M591 C\"20.io0.in\""), Does.Contain("missing parameter 'D'"));
        Assert.That(await Host.ExecuteAsync("M591 D0 C\"20.io0.in\""), Does.Contain("missing parameter 'P'"));
        Assert.That(await Host.ExecuteAsync("M591 D1 S1"), Does.Contain("parameter 'D' too high"));
        Assert.That(await Host.ExecuteAsync("M591 D0 S1"), Does.Contain("Extruder 0 has no filament sensor"));

        await Host.ExecuteAsync("M591 D0 P3 C\"20.io0.in\" S1");
        Assert.That(Model.GetString("sensors.filamentMonitors[0].type"), Is.EqualTo("rotatingMagnet"));
        Assert.That(Number("sensors.filamentMonitors[0].enableMode"), Is.EqualTo(1));
        Assert.That(Model.GetBool("sensors.filamentMonitors[0].enabled"), Is.True);
        Assert.That(Number("sensors.filamentMonitors[0].configured.mmPerRev"), Is.EqualTo(25.1));
        Assert.That(Number("sensors.filamentMonitors[0].configured.percentMin"), Is.EqualTo(60));
        Assert.That(Number("sensors.filamentMonitors[0].configured.percentMax"), Is.EqualTo(160));
        Assert.That(Number("sensors.filamentMonitors[0].configured.sampleDistance"), Is.EqualTo(3));
        Assert.That(Model.GetBool("sensors.filamentMonitors[0].configured.allMoves"), Is.False);

        await Host.ExecuteAsync("M591 D0 L25.3 E5 R70:180 A1 S2");
        Assert.That(Number("sensors.filamentMonitors[0].enableMode"), Is.EqualTo(2));
        Assert.That(Number("sensors.filamentMonitors[0].configured.mmPerRev"), Is.EqualTo(25.3));
        Assert.That(Number("sensors.filamentMonitors[0].configured.sampleDistance"), Is.EqualTo(5));
        Assert.That(Number("sensors.filamentMonitors[0].configured.percentMin"), Is.EqualTo(70));
        Assert.That(Number("sensors.filamentMonitors[0].configured.percentMax"), Is.EqualTo(180));
        Assert.That(Model.GetBool("sensors.filamentMonitors[0].configured.allMoves"), Is.True);
        await Host.ExecuteAsync("M591 D0 S0");
        Assert.That(Model.GetBool("sensors.filamentMonitors[0].enabled"), Is.False);

        await Host.ExecuteAsync("M591 D0 P0");
        Assert.That(Model.Get("sensors.filamentMonitors[0]"), Is.Null);
        await Host.ExecuteAsync("M591 D0 P3 C\"20.io0.in\"");
        Assert.That(Model.Get("sensors.filamentMonitors[0]"), Is.Not.Null);
        Assert.That(await Host.ExecuteAsync("M591 D0 P3"), Does.Contain("missing parameter 'C'"));
        Assert.That(Model.Get("sensors.filamentMonitors[0]"), Is.Null, "P3 without C kept the old monitor");
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// A monitor that follows the feed (FakeFirmware.FollowFilamentFeed) measures like the toolboard (Duet3Expansion 42e230588,
    /// RotatingMagnetFilamentMonitor.cpp:484-584 and :628-651): the wheel turns with every extrusion and by hand (position in 1024 counts per revolution
    /// of L), only printing moves count with A0 (DDA.cpp:491), the first 10 mm calibrate without live data, then avgPercentage is the ratio over all
    /// segments and lastPercentage that of the last one. S resets the measurement, and a monitor that is not set to S2 measures only while printing
    /// (FilamentMonitor.cpp:318-326 there)
    /// </summary>
    [Test]
    public async Task FilamentMonitorFollowsTheFeed()
    {
        await StartAsync(model => model.Set("sensors", JsonNode.Parse("""
            {
                "filamentMonitors": [
                    {
                        "configured": { "allMoves": false, "mmPerRev": 25.1, "percentMax": 160, "percentMin": 60, "sampleDistance": 3 },
                        "enableMode": 0, "enabled": false, "position": 100, "type": "rotatingMagnet"
                    }
                ]
            }
            """)));
        Firmware.FollowFilamentFeed(0, 0.75);
        await Host.ExecuteAsync("T0 P0");
        await Host.ExecuteAsync("M83");
        await Host.ExecuteAsync("M591 D0 S2 L32 E5");

        // 7.5 mm of filament at 32 mm per revolution are 240 counts. An extruder-only move turns the wheel but is no printing move
        await Host.ExecuteAsync("G1 E10 F600");
        Assert.That(Number("sensors.filamentMonitors[0].position"), Is.EqualTo(340));
        Assert.That(Model.Get("sensors.filamentMonitors[0].avgPercentage"), Is.Null);

        await Host.ExecuteAsync("G1 X10 E5");
        Assert.That(Model.Get("sensors.filamentMonitors[0].avgPercentage"), Is.Null, "Live data while calibrating");
        await Host.ExecuteAsync("G1 X20 E5");
        Assert.That(Number("sensors.filamentMonitors[0].position"), Is.EqualTo(580));
        Assert.That(Number("sensors.filamentMonitors[0].avgPercentage"), Is.EqualTo(75));
        Assert.That(Number("sensors.filamentMonitors[0].lastPercentage"), Is.EqualTo(75));

        Firmware.FollowFilamentFeed(0, 0.5);
        await Host.ExecuteAsync("G1 X30 E5");
        Assert.That(Number("sensors.filamentMonitors[0].avgPercentage"), Is.EqualTo(67));
        Assert.That(Number("sensors.filamentMonitors[0].lastPercentage"), Is.EqualTo(50));
        Assert.That(Number("sensors.filamentMonitors[0].minPercentage"), Is.EqualTo(50));
        Assert.That(Number("sensors.filamentMonitors[0].maxPercentage"), Is.EqualTo(75));

        Firmware.FeedFilamentByHand(0, 16);
        Assert.That(Number("sensors.filamentMonitors[0].position"), Is.EqualTo((660 + 512) % 1024));
        await Host.ExecuteAsync("M591 D0 A1");
        Assert.That(Number("sensors.filamentMonitors[0].avgPercentage"), Is.EqualTo(67), "A reset the measurement");

        await Host.ExecuteAsync("M591 D0 S1");
        Assert.That(Model.Get("sensors.filamentMonitors[0].avgPercentage"), Is.Null);
        await Host.ExecuteAsync("G1 X40 E10");
        await Host.ExecuteAsync("G1 X50 E10");
        Assert.That(Model.Get("sensors.filamentMonitors[0].avgPercentage"), Is.Null, "S1 measured without a print");
        Assert.That(Number("sensors.filamentMonitors[0].position"), Is.EqualTo((148 + 320) % 1024));
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// A monitor that follows the feed raises the filament_error event itself, as RRF does with the status of the toolboard (FilamentMonitor.cpp:474-488
    /// at RRF 00da63feb): P is tooLittleMovement (4) or tooMuchMovement (5) when the ratio of a compared segment lies outside R (D3E RMFM:548-582, also for
    /// the segment that ends the calibration), B the CAN address of the extruder's driver and D the extruder, and only while the monitor is enabled: S2
    /// always, S1 only while really printing (the toolboard does not even measure otherwise, D3E FM:318-326), S0 never (D3E RMFM:480). With the true
    /// steps per mm the ratio follows M92 E, which RRF passes on to the toolboard (GCodes2.cpp:1739-1771). totalExtrusion is the commanded extrusion
    /// in whole mm (D3E RMFM:639, Duet3DFilamentMonitor.cpp:296)
    /// </summary>
    [Test]
    public async Task FilamentMonitorReportsAFilamentError()
    {
        await StartAsync(model =>
        {
            model.Set("sensors", JsonNode.Parse("""
                {
                    "filamentMonitors": [
                        {
                            "configured": { "allMoves": false, "mmPerRev": 25.1, "percentMin": 60, "percentMax": 160, "sampleDistance": 5 },
                            "enableMode": 0, "enabled": false, "position": 0, "type": "rotatingMagnet"
                        }
                    ]
                }
                """));
            model.Set("move.extruders[0].driver", "20.0");
            model.Set("move.extruders[0].stepsPerMm", 800);
        });
        Host.WriteMacro("filament-error.g", "set global.errors = global.errors ^ \" D\" ^ param.D ^ \" B\" ^ param.B ^ \" P\" ^ param.P\n");
        await Host.ExecuteAsync("global errors = \"\"");
        string Errors() => Model.GetString("global.errors") ?? "?";
        Firmware.FollowFilamentFeed(0, 1.0, 800);
        await Host.ExecuteAsync("T0 P0");
        await Host.ExecuteAsync("M83");

        // S2: the segment that ends the calibration (two segments of E5) is compared already
        await Host.ExecuteAsync("M591 D0 S2");
        await Host.ExecuteAsync("M92 E400");
        await Host.ExecuteAsync("G1 X10 E10 F600");
        Assert.That(await WaitForAsync(() => Errors() == " D0 B20 P4"), Is.True, $"Events: {Errors()}");
        Assert.That(Number("sensors.filamentMonitors[0].lastPercentage"), Is.EqualTo(50), "M92 E400 halves the feed of a gear that needs 800 steps per mm");
        Assert.That(Number("sensors.filamentMonitors[0].totalExtrusion"), Is.EqualTo(10));
        await Host.ExecuteAsync("M92 E1600");
        await Host.ExecuteAsync("G1 X20 E5");
        Assert.That(await WaitForAsync(() => Errors() == " D0 B20 P4 D0 B20 P5"), Is.True, $"Events: {Errors()}");
        Assert.That(Number("sensors.filamentMonitors[0].lastPercentage"), Is.EqualTo(200));
        await Host.ExecuteAsync("M92 E800");
        await Host.ExecuteAsync("G1 X30 E5");
        Assert.That(Number("sensors.filamentMonitors[0].lastPercentage"), Is.EqualTo(100));
        Assert.That(Number("sensors.filamentMonitors[0].totalExtrusion"), Is.EqualTo(20));

        // In a print S0 measures without events and S1 reports
        System.IO.File.WriteAllText(Path.Combine(Host.BaseDirectory, "gcodes", "job.g"),
            "M83\nM591 D0 S0\nM92 E400\nG1 X40 E10\nG1 X50 E5\nM591 D0 S1\nG1 X60 E10\nM92 E800\nM591 D0 S0\n");
        await Host.ExecuteAsync("M32 \"job.g\"");
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "DSF did not finish the job");
        Assert.That(await WaitForAsync(() => Errors() == " D0 B20 P4 D0 B20 P5 D0 B20 P4"), Is.True, $"Events: {Errors()}");
        Assert.That(Firmware.WaitUntil(firmware => firmware.QueuedEventCount == 0, FakeFirmwareHost.DefaultTimeout), Is.True);
        Assert.That(Errors(), Is.EqualTo(" D0 B20 P4 D0 B20 P5 D0 B20 P4"), "S0 raised an event");
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// DSF forwards the comments that contain a chunk of FirmwareComments (Settings.cs:266-278, Code.cs:209-210) as Q0, and RRF takes the layer from
    /// them (GCodes3.cpp:1249-1370): "LAYER" counts from 0, "layer" from 1, "LAYER_CHANGE" counts up, a negative layer and a start string followed by a
    /// letter are ignored. job.layer is reported while the print runs and the layer is not 0 (PrintMonitor.cpp:79), and a new print starts at layer 0
    /// (PrintMonitor.cpp:346-351)
    /// </summary>
    [Test]
    public async Task JobLayerFollowsTheLayerComments()
    {
        await StartAsync();
        int released = 0;
        Firmware.OnCode("G4", code => (code.Channel == CodeChannel.File && int.Parse(code.Text[4..]) > Volatile.Read(ref released)) ? FakeReply.NotFinished : null);
        string job = Path.Combine(Host.BaseDirectory, "gcodes", "job.g");
        System.IO.File.WriteAllText(job, ";LAYER:0\nG4 P1\n; layer 5, z = 1.000\nG4 P2\n;LAYER_CHANGE\n;LAYER:-1\n;LAYERS:9\nG4 P3\n");
        await Host.ExecuteAsync("M32 \"job.g\"");
        Assert.That(await WaitForAsync(() => Model.GetNumber("job.layer") == 1), Is.True, $"job.layer {Model.Get("job.layer")}");
        Volatile.Write(ref released, 1);
        Assert.That(await WaitForAsync(() => Model.GetNumber("job.layer") == 5), Is.True, $"job.layer {Model.Get("job.layer")}");
        Volatile.Write(ref released, 2);
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.File).Any(code => code.Text == "G4 P3"), FakeFirmwareHost.DefaultTimeout), Is.True);
        Assert.That(Number("job.layer"), Is.EqualTo(6));
        Volatile.Write(ref released, 3);
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "DSF did not finish the job");
        Assert.That(Firmware.WaitUntil(firmware => !firmware.IsPrinting, FakeFirmwareHost.DefaultTimeout), Is.True);
        Assert.That(await WaitForAsync(() => !Model.HasValue("job.layer")), Is.True, "job.layer after the print");

        System.IO.File.WriteAllText(job, "G4 P4\n");
        Volatile.Write(ref released, 3);
        await Host.ExecuteAsync("M32 \"job.g\"");
        Assert.That(Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.File).Any(code => code.Text == "G4 P4"), FakeFirmwareHost.DefaultTimeout), Is.True);
        Assert.That(Firmware.IsPrinting, Is.True);
        Assert.That(Model.HasValue("job.layer"), Is.False, "The layer of the last print");
        Volatile.Write(ref released, 4);
        Assert.That(await WaitForAsync(() => !Jobs.IsFileSelected), Is.True, "DSF did not finish the job");
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// With EmulateDaemon the fake runs daemon.g on the Daemon channel 1 s after the start as an asynchronous system macro (GCodes.cpp:710-728), and
    /// daemon.g paces the clock: its G4 waits for no motion because daemon.g commanded none (GCodes.cpp:4100-4109), and a move waits while 2 s of motion
    /// are queued (DDARing.cpp:166-184). A G4 after a move of its own channel waits for standstill
    /// </summary>
    [Test]
    public async Task DaemonPacesTheClock()
    {
        await StartAsync();
        Host.WriteMacro("daemon.g", "while true\n  set global.ticks = global.ticks + 1\n  G4 P100\n");
        await Host.ExecuteAsync("global ticks = 0");
        long start = Firmware.MachineClockMilliseconds;
        Firmware.EmulateDaemon = true;
        Assert.That(await WaitForAsync(() => Model.GetNumber("global.ticks") >= 3), Is.True, "daemon.g does not run");
        Assert.That(MacroRequests(CodeChannel.Daemon), Is.EqualTo(new[] { "daemon.g" }));
        Assert.That(Firmware.WaitUntil(firmware =>
        {
            long ticks = (long)(firmware.ObjectModel.GetNumber("global.ticks") ?? 0);
            long elapsed = firmware.MachineClockMilliseconds - start - 1000;
            return elapsed == 100 * ticks || elapsed == 100 * (ticks - 1);
        }, FakeFirmwareHost.DefaultTimeout), Is.True, "Each pass of daemon.g did not move the clock on by its G4 P100");

        // 10 s of motion: the second move waits until the clock has run 8 s of the first one. The clock is taken when the fake processes each move,
        // because daemon.g moves it on in the meantime
        Dictionary<string, long> processed = [];
        Firmware.OnCode("G1", code =>
        {
            if (code.Channel == CodeChannel.HTTP)
            {
                processed[code.ToString()] = Firmware.MachineClockMilliseconds;
            }
            return null;
        });
        await Host.ExecuteAsync("G1 X100 F600");
        await Host.ExecuteAsync("G1 X0");
        long first = processed.Single(entry => entry.Key.Contains("X100", StringComparison.Ordinal)).Value;
        long second = processed.Single(entry => !entry.Key.Contains("X100", StringComparison.Ordinal)).Value;
        Assert.That(second - first, Is.InRange(8000, 8100), "The second move did not wait for room in the queue");
        await Host.ExecuteAsync("G4 P0");
        Assert.That(Firmware.MachineClockMilliseconds - first, Is.GreaterThanOrEqualTo(20000), "G4 after a move did not wait for standstill");
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// M118 sends the S text with a line feed to the destination of P, generic by default (GCodes2.cpp:2233-2344, MessageType.h:62)
    /// </summary>
    [Test]
    public async Task M118SendsItsTextAsAMessage()
    {
        await StartAsync();
        Assert.That(await Host.ExecuteAsync("M118 S\"first\""), Is.EqualTo("\n"));
        Assert.That(await Host.ExecuteAsync("M118 P3 S{\"second \" ^ 2}"), Is.EqualTo("\n"));
        Assert.That(await Host.ExecuteAsync("M118 P9 S\"third\""), Does.Contain("Invalid message type: 9"));
        FakePacket[] messages = [.. Firmware.GetSentPackets().Where(packet => packet.Request == Request.Message && packet.Text is "first\n" or "second 2\n")];
        Assert.That(messages.Select(packet => packet.Text), Is.EqualTo(new[] { "first\n", "second 2\n" }));
        Assert.That(messages.Select(packet => packet.MessageType), Is.EqualTo(new[] { MessageTypeFlags.GenericMessage, MessageTypeFlags.HttpMessage }));
    }

    /// <summary>
    /// M118 L sets the log level of the message, and without P the message goes to the log only (GCodes2.cpp:2289-2313, MessageType.h:76-101). In
    /// SBC mode RRF sends it to DSF unless it is neither generic nor logged (Platform.cpp:3319-3330)
    /// </summary>
    [Test]
    public async Task M118LogLevelSetsTheLogFlags()
    {
        await StartAsync();
        Assert.That(await Host.ExecuteAsync("M118 L1 S\"log warn\""), Is.EqualTo("\n"));
        Assert.That(await Host.ExecuteAsync("M118 P0 L2 S\"generic info\""), Is.EqualTo("\n"));
        Assert.That(await Host.ExecuteAsync("M118 P0 L0 S\"generic unlogged\""), Is.EqualTo("\n"));
        Assert.That(await Host.ExecuteAsync("M118 L0 S\"nowhere\""), Is.EqualTo("\n"));
        Assert.That(await Host.ExecuteAsync("M118 L4 S\"too high\""), Does.Contain("parameter 'L' too high"));
        FakePacket[] messages = [.. Firmware.GetSentPackets().Where(packet => packet.Request == Request.Message &&
            packet.Text is "log warn\n" or "generic info\n" or "generic unlogged\n" or "nowhere\n" or "too high\n")];
        Assert.That(messages.Select(packet => packet.Text), Is.EqualTo(new[] { "log warn\n", "generic info\n", "generic unlogged\n" }));
        Assert.That(messages.Select(packet => packet.MessageType), Is.EqualTo(new[]
        {
            MessageTypeFlags.LogWarn, MessageTypeFlags.GenericMessage | MessageTypeFlags.LogInfo, MessageTypeFlags.GenericMessage | MessageTypeFlags.LogOff
        }));
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// With EmulateExpressionTriggers, M581.1 configures a trigger on an expression (TriggerItem.cpp:196-420) that fires when the expression changes from
    /// false to true, checked in every spin of the main task (GCodes.cpp:1017-1025, TriggerItem.cpp:149-193), and R1 lets it fire only while printing
    /// </summary>
    [Test]
    public async Task ExpressionTriggerFiresOnTheRisingEdge()
    {
        await StartAsync();
        Firmware.EmulateExpressionTriggers = true;
        Host.WriteMacro("trigger7.g", "set global.fired = global.fired + 1\n");
        await Host.ExecuteAsync("global fired = 0");
        await Host.ExecuteAsync("global until = 0");
        Assert.That(await Host.ExecuteAsync("M581.1 T7 P\"global.until > 0 && state.upTime >= global.until\" R0"), Is.EqualTo("\n"));

        await Host.ExecuteAsync("set global.until = state.upTime + 2");
        await Host.ExecuteAsync("G4 S1");
        Assert.That(Number("global.fired"), Is.Zero, "The trigger fired early");
        await Host.ExecuteAsync("G4 S2");
        Assert.That(await WaitForAsync(() => Number("global.fired") == 1), Is.True, "The trigger did not fire");
        await Host.ExecuteAsync("G4 S1");
        Assert.That(Number("global.fired"), Is.EqualTo(1), "The trigger fired again without a new edge");

        await Host.ExecuteAsync("set global.until = 0");
        await Host.ExecuteAsync("G4 P10");
        await Host.ExecuteAsync("set global.until = 1");
        Assert.That(await WaitForAsync(() => Number("global.fired") == 2), Is.True, "The trigger did not fire on the second edge");

        // R1: only while printing
        await Host.ExecuteAsync("M581.1 T7 R1");
        await Host.ExecuteAsync("set global.until = 0");
        await Host.ExecuteAsync("G4 P10");
        await Host.ExecuteAsync("set global.until = 1");
        await Host.ExecuteAsync("G4 P10");
        Assert.That(Firmware.TriggersPending, Is.Zero);
        Assert.That(Number("global.fired"), Is.EqualTo(2), "R1 fired without a print");
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// M950 H reads its parameters as RRF does (Heat::ConfigureHeater, Heat.cpp:542-601 at RRF 723f70684): a list after W or Q fails like any value that is
    /// no number (BinaryParser.cpp:286-287, :378-379), and C needs T unless it is "nil"
    /// </summary>
    [TestCase("M950 H0 C\"nil\"", null)]
    [TestCase("M950 H0 C\"out7\" T0 Q0.5", null)]
    [TestCase("M950 H0 C\"out7\" T0 W1760", null)]
    [TestCase("M950 H0 C\"out7\" T0 W1760:230:0.4:1", "expected number after 'W'")]
    [TestCase("M950 H0 C\"out7\" T0 Q25:50", "expected non-negative integer after 'Q'")]
    [TestCase("M950 H0 C\"out7\" T0 W-1", "value must be not less than zero")]
    [TestCase("M950 H0 C\"out7\" W1760", "missing parameter 'T'")]
    public async Task HeaterParametersAreReadAsInRrf(string code, string? error)
    {
        await StartAsync();
        Assert.That(await Host.ExecuteAsync(code), (error is null) ? Is.EqualTo("\n") : Does.Contain("Error: M950: " + error));
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// M92 sets the steps/mm of axes and extruders together (GCodes2.cpp:1753-1799 at RRF 723f70684) and leaves the position of an axis as it is
    /// </summary>
    [Test]
    public async Task StepsPerMmOfAxesAreSet()
    {
        await StartAsync();
        Assert.That(await Host.ExecuteAsync("M92 X320 Z1600 E800"), Is.EqualTo("\n"));
        Assert.That(Number("move.axes[0].stepsPerMm"), Is.EqualTo(320));
        Assert.That(Number("move.axes[2].stepsPerMm"), Is.EqualTo(1600));
        Assert.That(Number("move.extruders[0].stepsPerMm"), Is.EqualTo(800));
        Assert.That(MachinePosition, Is.EqualTo(new[] { 0.0, 0.0, 10.0 }));
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// G10 with axis letters sets the tool offsets (GCodes.cpp:4552-4575 at RRF 723f70684). Only 0 is emulated, another offset is reported as a gap
    /// </summary>
    [Test]
    public async Task ToolOffsetsOfZeroAreSet()
    {
        await StartAsync(model => model.Set("tools[0].offsets", new JsonArray(1, 2, 3)));
        Assert.That(await Host.ExecuteAsync("G10 P0 X0 Z0"), Is.EqualTo("\n"));
        Assert.That(Model.Get("tools[0].offsets")!.ToJsonString(), Is.EqualTo("[0,2,0]"));
        Assert.That(Firmware.GetUnemulated(), Is.Empty);
        Assert.That(await Host.ExecuteAsync("G10 P1 X0"), Does.Contain("Invalid tool number"));
        await Host.ExecuteAsync("G10 P0 Y0.5");
        Assert.That(Firmware.GetUnemulated(), Has.Count.EqualTo(1));
    }

    /// <summary>
    /// GetMaxStackDepth reports the most frames a channel had above its base frame (GCodeBuffer::GetStackDepth, GCodeBuffer.cpp:1128-1136): each M98
    /// pushes one (GCodeBuffer::PushState, GCodeBuffer.cpp:1139-1145)
    /// </summary>
    [Test]
    public async Task MaxStackDepthCountsTheNestedMacros()
    {
        await StartAsync();
        Host.WriteMacro("one.g", "M98 P\"two.g\"\n");
        Host.WriteMacro("two.g", "M98 P\"three.g\"\n");
        Host.WriteMacro("three.g", "G4 P0\n");
        Assert.That(Firmware.GetMaxStackDepth(CodeChannel.HTTP), Is.Zero);
        await Host.ExecuteAsync("M98 P\"one.g\"");
        Assert.That(Firmware.GetMaxStackDepth(CodeChannel.HTTP), Is.EqualTo(3));
        Assert.That(Firmware.GetMaxStackDepth(CodeChannel.Telnet), Is.Zero);
    }
}
