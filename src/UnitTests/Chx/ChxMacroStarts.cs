using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.Commands;
using DuetControlServer.Codes;
using DuetControlServer.Files;
using Microsoft.Extensions.DependencyInjection;
using UnitTests.FakeFirmware;

namespace UnitTests.Chx;

/// <summary>
/// How a file of chx350-config is started in the macro smoke run U10 (design/job-path-regression-plan.md): the way RRF, DSF or DWC start it on the
/// printer, read from their code at RRF 00da63feb, DSF and DWC (Meltingplot forks). <see cref="For"/> picks the start of a file by its path
/// </summary>
public sealed class ChxMacroStart
{
    /// <summary>
    /// Kind of file, e.g. "trigger" or "DWC macro"
    /// </summary>
    public required string Kind { get; init; }

    /// <summary>
    /// How the file is started, with the source lines it rests on
    /// </summary>
    public required string Description { get; init; }

    /// <summary>
    /// Object model the run starts from. The default is <see cref="ChxConfig.LabPrinterStartModel"/>
    /// </summary>
    public Func<JsonObject> Model { get; init; } = ChxConfig.LabPrinterStartModel;

    /// <summary>
    /// Start the file and wait until it has ended. The result is the reply of the start code, if there is one
    /// </summary>
    public required Func<ChxSmokeRun, Task<string>> RunAsync { get; init; }

    /// <summary>
    /// Job file of the print starts, relative to the gcodes directory
    /// </summary>
    public const string JobFile = "chx-smoke.gcode";

    /// <summary>
    /// The job of the print starts. The fake firmware holds its first move until the test lets it go, so that a pause finds the print running
    /// </summary>
    private const string JobContent = "G1 X400 Y300 F6000\nG1 X410 Y310\n";

    /// <summary>
    /// Events of RRF whose macros the configuration has, with the device and parameter the run raises them with. The macro of an event is its
    /// name with '-' for '_' (Event.cpp:108-117 at RRF 00da63feb)
    /// </summary>
    private static readonly Dictionary<string, (FakeEventType Type, uint Device, uint Param, uint Board, string What)> Events = new()
    {
        ["driver-error.g"] = (FakeEventType.DriverError, 0, 0, 0, "driver 0.0"),
        ["driver-stall.g"] = (FakeEventType.DriverStall, 0, 0, 0, "driver 0.0"),
        ["driver-warning.g"] = (FakeEventType.DriverWarning, 0, 0, 0, "driver 0.0"),
        ["expansion-reconnect.g"] = (FakeEventType.ExpansionReconnect, 0, 1, 20, "board 20 (TOOL1LC) reconnected"),
        ["expansion-timeout.g"] = (FakeEventType.ExpansionTimeout, 0, 0, 20, "board 20 (TOOL1LC)"),
        ["filament-error.g"] = (FakeEventType.FilamentError, 0, 4, 0, "extruder 0, tooLittleMovement"),
        ["heater-fault.g"] = (FakeEventType.HeaterFault, 1, 1, 0, "heater 1, temperature rising too slowly")
    };

    /// <summary>
    /// Get the start of a file
    /// </summary>
    /// <param name="file">File relative to the configuration, e.g. "sys/homex.g"</param>
    /// <returns>Start</returns>
    public static ChxMacroStart For(string file)
    {
        string name = Path.GetFileName(file);
        if (file.StartsWith("macros/", StringComparison.Ordinal))
        {
            // DWC's macro list sends M98 P"<directory>/<file>" (MacroList.vue:298 of the DWC fork), which reaches DSF as a code on HTTP
            return M98("DWC macro", "M98 P on HTTP, as the macro list of DWC sends it (MacroList.vue:298)", "0:/" + file, CodeChannel.HTTP);
        }
        if (Path.GetDirectoryName(file) != "sys")
        {
            return CalledMacro(file);
        }

        Match trigger = Regex.Match(name, @"^trigger(\d+)\.g$");
        if (trigger.Success)
        {
            int number = int.Parse(trigger.Groups[1].Value, CultureInfo.InvariantCulture);
            return new ChxMacroStart
            {
                Kind = "trigger",
                Description = $"trigger {number} fires, RRF requests {name} on Trigger (GCodes.cpp:1118-1121)",
                RunAsync = async run =>
                {
                    run.Firmware.FireTrigger(number);
                    await run.WaitForMacroRequestAsync(name);
                    await run.WaitForFirmwareIdleAsync();
                    return string.Empty;
                }
            };
        }

        if (Events.TryGetValue(name, out var ev))
        {
            return new ChxMacroStart
            {
                Kind = "event",
                Description = $"event {ev.Type} ({ev.What}), RRF runs {name} on Autopause with D, B, P and S (GCodes3.cpp:1605-1631)",
                RunAsync = async run =>
                {
                    run.Firmware.RaiseEvent(ev.Type, ev.Device, ev.Param, string.Empty, ev.Board);
                    await run.WaitForMacroRequestAsync(name);
                    await run.WaitForFirmwareIdleAsync();
                    return string.Empty;
                }
            };
        }

        Match home = Regex.Match(name, @"^home([a-z]+)\.g$");
        if (home.Success)
        {
            string axes = (home.Groups[1].Value == "all") ? string.Empty : " " + home.Groups[1].Value.ToUpperInvariant();
            return Code("homing", $"G28{axes} on HTTP, RRF requests {name} in the homing states (GCodes2.cpp:418-429, GCodes.cpp:3922-3949, " +
                "GCodes4.cpp:358-413, Kinematics.cpp:176-201)", $"G28{axes}");
        }

        switch (name)
        {
            case "config.g":
                return new ChxMacroStart
                {
                    Kind = "boot",
                    Description = "boot model without globals (RepRap.h:248 keeps them in RAM), RRF requests config.g on Trigger and reports \"starting\" " +
                        "until it ends (RepRap.cpp:635-654, :706-718, GCodes.cpp:415-423)",
                    Model = BootModel,
                    RunAsync = async run =>
                    {
                        run.Firmware.ProcessingConfig = true;
                        run.Firmware.RequestMacro(CodeChannel.Trigger, name);
                        await run.WaitForMacroRequestAsync(name);
                        await run.WaitForFirmwareIdleAsync(CodeChannel.Trigger);
                        run.Firmware.ProcessingConfig = false;
                        await run.WaitForFirmwareIdleAsync();
                        return string.Empty;
                    }
                };

            case "dsf-config.g":
                return new ChxMacroStart
                {
                    Kind = "DSF start",
                    Description = "DSF runs it with an asynchronous M98 P\"dsf-config.g\" on SBC after the plugins (StartPlugins.cs:126-139)",
                    RunAsync = async run =>
                    {
                        // Built like StartPlugins.cs:129-138
                        DuetControlServer.Commands.Code code = run.Host.Services.GetRequiredService<CodeFactory>().Create();
                        code.Channel = CodeChannel.SBC;
                        code.Flags = CodeFlags.Asynchronous;
                        code.Type = CodeType.MCode;
                        code.MajorNumber = 98;
                        code.Parameters = [new('P', "dsf-config.g")];
                        await code.ExecuteAsync().WaitAsync(run.Token);

                        // The asynchronous code returns at once, so wait for the macro to start before waiting for its end
                        await run.WaitForMacroRequestAsync(name);
                        await run.WaitForDsfIdleAsync();
                        await run.WaitForFirmwareIdleAsync(CodeChannel.SBC);
                        return string.Empty;
                    }
                };

            case "daemon.g":
                return new ChxMacroStart
                {
                    Kind = "daemon",
                    Description = "RRF requests daemon.g on Daemon (GCodes.cpp:715-727); after two passes of its loop (G4 P100, daemon.g:417) the run " +
                        "sets global.daemon_reload, which ends the loop (daemon.g:57, globals.g:638)",
                    RunAsync = async run =>
                    {
                        run.Firmware.RequestMacro(CodeChannel.Daemon, name);
                        await run.WaitForMacroRequestAsync(name);
                        await run.WaitForAsync(() => run.Firmware.GetReceivedCodes(CodeChannel.Daemon).Count(code => code.Text == "G4 P100") >= 2);
                        string reply = await run.CodeAsync("set global.daemon_reload = true");
                        await run.WaitForFirmwareIdleAsync();
                        return reply;
                    }
                };

            case "tfree0.g":
                return Code("tool change", "T-1 on HTTP with tool 0 selected by T0 P0 first, RRF runs tfree0.g in toolChange0 (GCodes2.cpp:4978-5085, " +
                    "GCodes4.cpp:427-440)", "T0 P0", "T-1");

            case "tpre0.g":
                return Code("tool change", "T0 P2 on HTTP, RRF runs only tpre0.g of the tool change (Tool.h:37-40, GCodes4.cpp:459-467)", "T0 P2");

            case "tpost0.g":
                return Code("tool change", "T0 P4 on HTTP, RRF runs only tpost0.g of the tool change (Tool.h:37-40, GCodes4.cpp:512-520)", "T0 P4");

            case "bed.g":
                return Code("bed", "G32 on HTTP, RRF runs bed.g (GCodes2.cpp:547)", "G32");

            case "mesh.g":
                return Code("mesh", "G29 on HTTP, RRF runs mesh.g when G29 has no S (GCodes2.cpp:447)", "G29");

            case "M240.g":
                return Code("custom code", "M240 on HTTP: RRF has no M240, so TryMacroFile runs M240.g (GCodes2.cpp:4934-4940, :4955-4973)", "M240");

            case "start.g":
                return Print("start.g runs when M32 starts a job (GCodes.cpp:4084-4088), the job runs to its end with stop.g", PrintStep.Start);

            case "stop.g":
                return Print("stop.g runs at the normal end of a job (GCodes.cpp:4966-5125 StopPrint, GCodes4.cpp:836-849)", PrintStep.Start);

            case "pause.g":
                return Print("M25 on HTTP while the job runs, RRF runs pause.g (GCodes4.cpp:558-566), the job stays paused", PrintStep.Pause);

            case "resume.g":
                return Print("M24 on HTTP after the pause, RRF runs resume.g (GCodes2.cpp:1227-1277), the job runs to its end", PrintStep.Resume);

            case "cancel.g":
                return Print("M0 on HTTP while the job is paused, RRF runs cancel.g (GCodes2.cpp:835-858, Gcodes.md:1373)", PrintStep.Cancel);

            case "resurrect-prologue.g":
                return new ChxMacroStart
                {
                    Kind = "resume after power failure",
                    Description = "resurrect.g, run by M916 (GCodes2.cpp:4750-4766), calls it with M98 and the machine positions (GCodes.cpp:1706-1712): " +
                        "M98 P\"resurrect-prologue.g\" with the axes of the model on HTTP",
                    RunAsync = run => run.CodeAsync("M98 P\"resurrect-prologue.g\" " + string.Join(" ", ResurrectAxes(run)))
                };

            case "sleep.g":
                return M98("unused", "nothing starts it: M1 behaves like M0 since RRF 3.5 (Gcodes.md:1405-1407, GCodes2.cpp:816-870), M98 P on HTTP",
                    name, CodeChannel.HTTP);
        }
        return CalledMacro(file);
    }

    /// <summary>
    /// Object model at boot: the lab printer without global variables, which RRF keeps in RAM (RepRap.h:248), so config.g and globals.g can declare them
    /// </summary>
    private static JsonObject BootModel()
    {
        JsonObject model = ChxConfig.LabPrinterStartModel();
        model["global"] = new JsonObject();
        return model;
    }

    /// <summary>
    /// A file that other files call with M98. It runs with the parameters of its first call in the configuration whose values are literals, or
    /// without parameters if there is none
    /// </summary>
    private static ChxMacroStart CalledMacro(string file)
    {
        string? parameters = LiteralCallParameters(file);
        bool boot = Path.GetFileName(file) == "globals.g";
        return new ChxMacroStart
        {
            Kind = "called macro",
            Description = (boot ? "boot model without globals (config.g calls it at boot), " : string.Empty) + "called by M98 from other files: M98 P on HTTP" +
                ((parameters is null) ? " without parameters" : $" with {parameters} as in the configuration"),
            Model = boot ? BootModel : ChxConfig.LabPrinterStartModel,
            RunAsync = run => run.CodeAsync($"M98 P\"0:/{file}\"" + ((parameters is null) ? string.Empty : " " + parameters))
        };
    }

    /// <summary>
    /// Start a file with M98
    /// </summary>
    private static ChxMacroStart M98(string kind, string description, string path, CodeChannel channel) => new()
    {
        Kind = kind,
        Description = description,
        RunAsync = run => run.CodeAsync($"M98 P\"{path}\"", channel)
    };

    /// <summary>
    /// Start a file with codes on HTTP, one after the other
    /// </summary>
    private static ChxMacroStart Code(string kind, string description, params string[] codes) => new()
    {
        Kind = kind,
        Description = description,
        RunAsync = async run =>
        {
            string reply = string.Empty;
            foreach (string code in codes)
            {
                reply += await run.CodeAsync(code);
            }
            await run.WaitForFirmwareIdleAsync();
            return reply;
        }
    };

    /// <summary>
    /// Steps of a print run
    /// </summary>
    private enum PrintStep
    {
        Start,
        Pause,
        Resume,
        Cancel
    }

    /// <summary>
    /// Run a job: M32 on HTTP as DWC starts a job, then pause it with M25 and resume it with M24 or cancel it with M0 as DWC's buttons do
    /// </summary>
    private static ChxMacroStart Print(string description, PrintStep last) => new()
    {
        Kind = "print",
        Description = description,
        RunAsync = async run =>
        {
            FakeFirmware.FakeFirmware firmware = run.Firmware;
            bool holdJob = last != PrintStep.Start;
            firmware.OnCode("G1", code => (holdJob && code.Channel == CodeChannel.File && !code.IsFromMacro) ? FakeReply.NotFinished : null);
            await System.IO.File.WriteAllTextAsync(Path.Combine(run.Host.BaseDirectory, "gcodes", JobFile), JobContent);
            run.JobFile = JobFile;

            string reply = await run.CodeAsync($"M32 \"{JobFile}\"");
            if (last == PrintStep.Start)
            {
                await run.WaitForJobEndAsync();
                return reply;
            }

            // Pause while the first move of the job is held
            await run.WaitForAsync(() => !run.JobEnded && firmware.GetCurrentCode(CodeChannel.File)?.Text.StartsWith("G1 X400", StringComparison.Ordinal) == true ||
                                         run.JobEnded);
            if (run.JobEnded)
            {
                return reply + "job ended before the pause";
            }
            // The M25 reply comes before the PrintPaused request in the same transfer, and DSF refuses M0 from HTTP until its job is paused
            // (MCodeHandler.cs:128-138), so wait for the pause in RRF and in DSF as JobFiles.CancelPausedJob does
            reply += await run.CodeAsync("M25");
            JobProcessor jobs = run.Host.Services.GetRequiredService<JobProcessor>();
            await run.WaitForAsync(() => firmware.PauseState == FakePauseState.Paused && jobs.IsPaused || run.JobEnded);
            holdJob = false;
            if (last == PrintStep.Pause || run.JobEnded)
            {
                run.JobPaused = !run.JobEnded;
                await run.WaitForFirmwareIdleAsync(CodeChannel.HTTP);
                return reply;
            }

            reply += await run.CodeAsync((last == PrintStep.Resume) ? "M24" : "M0");
            if (last == PrintStep.Cancel && firmware.GetUnemulated().Any(code => code.StartsWith("M0 ", StringComparison.Ordinal)))
            {
                // The fake did not cancel (FakeGCodesPrinting.cs, StopOrCancelPrint leaves a print stopped by a feed hold to TryHandlePrintCode), so
                // the job stays paused and cancel.g does not run: a gap, no wait
                run.JobPaused = true;
                return reply;
            }
            await run.WaitForJobEndAsync();
            return reply;
        }
    };

    /// <summary>
    /// Axis parameters of the resurrect-prologue.g call, " X%.3f" per visible axis with its machine position (GCodes.cpp:1708-1712)
    /// </summary>
    private static IEnumerable<string> ResurrectAxes(ChxSmokeRun run)
    {
        int axes = run.Firmware.ObjectModel.Get("move.axes")!.AsArray().Count;
        for (int axis = 0; axis < axes; axis++)
        {
            string letter = run.Firmware.ObjectModel.GetString($"move.axes[{axis}].letter") ?? "?";
            double position = run.Firmware.ObjectModel.Get($"move.axes[{axis}].machinePosition")?.GetValue<double>() ?? 0.0;
            yield return letter + position.ToString("F3", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Parameters of the first call of a file in the configuration whose parameter values are literals: quoted strings and numbers, no expressions
    /// </summary>
    /// <param name="file">Called file relative to the configuration</param>
    /// <returns>Parameters as written in the call, or null if there is no such call</returns>
    internal static string? LiteralCallParameters(string file)
    {
        Regex call = new("^\\s*M98\\s+P\"0:/" + Regex.Escape(file) + "\"(?<rest>[^;]*)");
        foreach (string caller in ChxConfig.TextFiles("sys", "macros", "filaments"))
        {
            foreach (string line in ChxConfig.ReadLines(caller))
            {
                Match match = call.Match(line);
                if (match.Success)
                {
                    string rest = match.Groups["rest"].Value.Trim();
                    if (rest.Length > 0 && Regex.IsMatch(rest, "^([A-Z](\"[^\"{}]*\"|-?[0-9.]+)\\s*)+$"))
                    {
                        return rest;
                    }
                }
            }
        }
        return null;
    }
}
