using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NUnit.Framework;

namespace UnitTests.Chx;

/// <summary>
/// The configuration of the lab printer (chx350-config), pinned as the submodule config/chx350-config (K1 of design/job-path-regression-plan.md).
/// The pin is the commit that the printer image ships (meltingplot/chx350-config in rpi-image-gen, Tim 2026-11-30, D7), so the tests read the
/// macros the printer runs, not copies of them (K2). A new pin comes in a pull request of its own, which runs these tests (K3)
/// </summary>
public static class ChxConfig
{
    /// <summary>
    /// Path of the submodule relative to the repository root
    /// </summary>
    public const string SubmodulePath = "config/chx350-config";

    /// <summary>
    /// Environment variable that points the tests at another checkout of chx350-config, e.g. the one of a pull request in chx350-config (K4)
    /// </summary>
    public const string DirectoryVariable = "DSF_CHX_CONFIG";

    private static readonly Lazy<string> _directory = new(FindDirectory);

    /// <summary>
    /// Root directory of the configuration, it holds sys/, macros/ and filaments/
    /// </summary>
    public static string Directory => _directory.Value;

    /// <summary>
    /// Text files of the configuration below the given directories, as paths relative to <see cref="Directory"/> with forward slashes,
    /// in ordinal order. Binary files (with a NUL byte) are left out
    /// </summary>
    /// <param name="directories">Directories relative to <see cref="Directory"/></param>
    /// <returns>Relative paths</returns>
    public static IReadOnlyList<string> TextFiles(params string[] directories)
    {
        List<string> files = [];
        foreach (string directory in directories)
        {
            string root = Path.Combine(Directory, directory);
            if (!System.IO.Directory.Exists(root))
            {
                continue;
            }
            foreach (string file in System.IO.Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (!System.IO.File.ReadAllBytes(file).Contains((byte)0))
                {
                    files.Add(Path.GetRelativePath(Directory, file).Replace('\\', '/'));
                }
            }
        }
        files.Sort(StringComparer.Ordinal);
        return files;
    }

    /// <summary>
    /// Lines of a file of the configuration
    /// </summary>
    /// <param name="relativePath">Path relative to <see cref="Directory"/></param>
    /// <returns>Lines, the first one has the index 0</returns>
    public static string[] ReadLines(string relativePath) => System.IO.File.ReadAllLines(Path.Combine(Directory, relativePath));

    /// <summary>
    /// Files the image keeps out of the line number and CRC pass: sys/dsf-config.g, whose M586 C'*' cannot take a line number, and the
    /// machine-owned files of protected.list (rpi-image-gen meltingplot/layer/mp-dsf.d/bin/mp-dsf-configure:85-100 and the protected.list of the
    /// mp-dsf assets, f8cf9df). The globs of protected.list below filaments/ are left out, because the pass covers only sys and macros
    /// </summary>
    private static readonly string[] FilesWithoutCrc = ["sys/dsf-config.g", "sys/config-override.g", "sys/overrides/*", "sys/generated/*"];

    /// <summary>
    /// Copy the configuration onto the virtual SD card of a test in the form the printer image installs it (K2 of
    /// design/job-path-regression-plan.md): sys and macros with a line number and a CRC-16 on every G-code line, written by the pin's own
    /// tools/gcode_crc.py as rpi-image-gen does (mp-dsf-configure:82-105, "add sys macros --crc --strict"), and filaments as they are
    /// (mp-dsf-configure:71-77 copies sys, macros and filaments). DSF checks the line numbers and CRCs while it reads a file, so a test
    /// that runs the macros without them would take another path through the parser than the printer
    /// </summary>
    /// <param name="baseDirectory">Base directory of the virtual SD card</param>
    public static void Deploy(string baseDirectory)
    {
        List<string> arguments = ["-I", Path.Combine(Directory, "tools", "gcode_crc.py"), "add", "sys", "macros", "--crc", "--strict", "-q", "-o", baseDirectory];
        foreach (string pattern in FilesWithoutCrc)
        {
            arguments.Add("-x");
            arguments.Add(pattern);
        }

        ProcessStartInfo startInfo = new("python3", arguments) { WorkingDirectory = Directory, RedirectStandardOutput = true, RedirectStandardError = true };
        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("Cannot start python3");
        Task<string> output = process.StandardOutput.ReadToEndAsync(), error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill();
            Assert.Fail("gcode_crc.py did not finish within 60 s");
        }
        if (process.ExitCode != 0)
        {
            Assert.Fail($"gcode_crc.py add failed with exit code {process.ExitCode}: {error.Result}{output.Result}");
        }

        string filaments = Path.Combine(Directory, "filaments");
        foreach (string file in System.IO.Directory.EnumerateFiles(filaments, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(baseDirectory, "filaments", Path.GetRelativePath(filaments, file));
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            System.IO.File.Copy(file, target, true);
        }
    }

    /// <summary>
    /// Object model of the lab printer, the starting state for runs of the real macros (U10, U11 of design/job-path-regression-plan.md).
    /// Read once with GET /machine/status on 2026-11-30 10:16 UTC while the printer was idle with all axes homed: DSF 3.7.1-rc.1+mp.2,
    /// RRF and expansion boards 3.7.1-rc.1+mp.1, chx350-config 813c5b1 (the pin). Only the keys RRF provides in SBC mode are kept
    /// (boards, fans, global, heat, inputs, job, ledStrips, limits, move, sensors, spindles, state, tools), and the unique IDs of the boards
    /// are replaced. A new snapshot belongs in the pull request of a new pin
    /// </summary>
    /// <returns>Object model keys as JSON</returns>
    public static JsonObject LabPrinterModel()
    {
        string path = Path.Combine(RepositoryRoot, "src", "UnitTests", "Chx", "lab-printer-model.json");
        return JsonNode.Parse(System.IO.File.ReadAllText(path))!.AsObject();
    }

    /// <summary>
    /// Object model of the lab printer (<see cref="LabPrinterModel"/>) with the values of the lab run M-5 where the snapshot, taken after it, differs.
    /// Runs of the real macros start from it (U10, U11 of design/job-path-regression-plan.md):
    /// <list type="bullet">
    /// <item>The weekly self-test is due in the snapshot (self_test_done[1] is 59.8 h old, interval 40 h), so start.g would run it before the job
    /// (weekly-before-job.g N11-N12). In the lab run it was not: weekly-before-job.g returned with M99. It is marked as done just now.</item>
    /// <item>The filament of extruder 0 is "PLA NX2 matt", which has no profile in the pin. tpost0.g regenerates and runs the profile of the loaded
    /// filament (filament-profile/regenerate.g:25-35 writes its config.g, and its config-override.g if missing), so the model loads the shipped
    /// "PLA NX2 matt 0.8mm" instead (M207 S0.4 R0.05 F1250 T1250 Z0.6 in its config-override.g:2, where the lab printer had S0.1 and Z0.1 according to
    /// tools[0].retraction).</item>
    /// <item>Tool 0 is retracted in the snapshot, by the G10 of the job's end code: StopPrint undoes a retraction only for the current tool
    /// (GCodes.cpp:5008-5014 at RRF 00da63feb) and print/finish.g had deselected it. At the start of the lab run it was not, see the Z of 395.1 in the
    /// recovery (Z hop 0.1 by the G10 of pause.g).</item>
    /// <item>Globals that sys/meltingplot/globals.g of the pin declares at boot and the snapshot (chx350-config 813c5b1) predates get the value
    /// globals.g gives them: filament_config_only (globals.g:430, 1c31da3, one entry per input channel) and filament_rest_temp (globals.g:434, 123e874).
    /// The lab printer does not run a pin with them yet, so a new snapshot would not have them either.</item>
    /// </list>
    /// </summary>
    /// <returns>Object model keys as JSON</returns>
    public static JsonObject LabPrinterStartModel()
    {
        JsonObject model = LabPrinterModel();
        JsonObject global = model["global"]!.AsObject();
        double now = global["operating_time_base"]!.GetValue<double>() + model["state"]!["upTime"]!.GetValue<double>();
        global["self_test_done"]![1] = now;
        model["move"]!["extruders"]![0]!["filament"] = "PLA NX2 matt 0.8mm";
        model["tools"]![0]!["isRetracted"] = false;
        global["filament_config_only"] = new JsonArray([.. model["inputs"]!.AsArray().Select(_ => (JsonNode?)false)]);
        global["filament_rest_temp"] = new JsonArray(0, 0);
        return model;
    }

    /// <summary>
    /// Root of the DSF repository, found above the test directory by src/DuetSoftwareFramework.sln
    /// </summary>
    public static string RepositoryRoot => _repositoryRoot.Value;

    private static readonly Lazy<string> _repositoryRoot = new(() =>
    {
        for (DirectoryInfo? directory = new(TestContext.CurrentContext.TestDirectory); directory is not null; directory = directory.Parent)
        {
            if (System.IO.File.Exists(Path.Combine(directory.FullName, "src", "DuetSoftwareFramework.sln")))
            {
                return directory.FullName;
            }
        }
        Assert.Fail($"Cannot find the repository root above {TestContext.CurrentContext.TestDirectory}");
        return string.Empty;
    });

    private static string FindDirectory()
    {
        if (Environment.GetEnvironmentVariable(DirectoryVariable) is { Length: > 0 } path)
        {
            return Path.GetFullPath(path);
        }

        string config = Path.Combine(RepositoryRoot, SubmodulePath);
        if (!System.IO.File.Exists(Path.Combine(config, "sys", "config.g")))
        {
            Assert.Fail($"The pinned chx350-config is missing. Check it out with: git submodule update --init {SubmodulePath}");
        }
        return config;
    }
}
