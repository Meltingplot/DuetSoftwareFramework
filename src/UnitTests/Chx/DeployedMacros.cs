using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.Commands;
using DuetControlServer;
using NUnit.Framework;
using Code = DuetAPI.Commands.Code;

namespace UnitTests.Chx;

/// <summary>
/// The lab printer's macros in the form the image installs them (<see cref="ChxConfig.Deploy"/>): DSF must read every line of every file.
/// This is the parser part of the macro smoke U10 of design/job-path-regression-plan.md. It needs no fake firmware, so a pin that DSF cannot
/// read fails here before any scenario runs
/// </summary>
[TestFixture]
public class DeployedMacros
{
    private string _directory = string.Empty;

    [OneTimeSetUp]
    public void DeployConfiguration()
    {
        _directory = Path.Combine(Path.GetTempPath(), "dsf-chx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        ChxConfig.Deploy(_directory);
    }

    [OneTimeTearDown]
    public void DeleteConfiguration()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }

    /// <summary>
    /// Parse every code of a file as CodeFile.ReadCodeAsync does it (Files/CodeFile.cs:74 for the buffer, :404-411 for the loop)
    /// </summary>
    private static async Task<int> ParseAsync(string path)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read);
        CodeParserBuffer buffer = new(new Settings().FileBufferSize, true) { EnforceLineNumbers = true };
        Code code = new();
        int codes = 0;
        while (true)
        {
            code.Reset();
            bool codeRead;
            do
            {
                codeRead = await Code.ParseAsync(stream, code, buffer);
            }
            while (!codeRead && buffer.GetPosition(stream) < stream.Length);
            if (!codeRead)
            {
                return codes;
            }
            codes++;
        }
    }

    [Test]
    public async Task DsfReadsEveryDeployedFile()
    {
        List<string> failures = [];
        int files = 0, codes = 0;
        foreach (string directory in new[] { "sys", "macros", "filaments" })
        {
            foreach (string file in Directory.EnumerateFiles(Path.Combine(_directory, directory), "*", SearchOption.AllDirectories))
            {
                if (Array.IndexOf(System.IO.File.ReadAllBytes(file), (byte)0) >= 0)
                {
                    continue;
                }
                files++;
                try
                {
                    codes += await ParseAsync(file);
                }
                catch (CodeParserException e)
                {
                    failures.Add($"{Path.GetRelativePath(_directory, file)}: {e.Message}");
                }
            }
        }

        Assert.That(failures, Is.Empty, "DSF cannot read these files of the pinned chx350-config in the form the image installs them");
        TestContext.Out.WriteLine($"{files} files, {codes} codes");
        Assert.That(files, Is.GreaterThan(100), "The deployed configuration looks incomplete");
    }

    [Test]
    public void LabPrinterModelMatchesThePin()
    {
        // The snapshot must come from a printer that ran the pinned configuration: sys/meltingplot/globals.g of the pin creates these globals
        System.Text.Json.Nodes.JsonObject model = ChxConfig.LabPrinterModel();
        Assert.That(model.ContainsKey("network") || model.ContainsKey("sbc"), Is.False, "DSF-owned keys do not belong in the snapshot");
        System.Text.Json.Nodes.JsonObject globals = model["global"]!.AsObject();
        Assert.That(globals.ContainsKey("mfm_feed_min_ratio") && globals.ContainsKey("mfm_recovery_relapses") && globals.ContainsKey("machine_mode"), Is.True);
        Assert.That(System.IO.File.ReadAllText(Path.Combine(ChxConfig.Directory, "sys", "meltingplot", "globals.g")), Does.Contain("global mfm_feed_min_ratio"));
        Assert.That(model["boards"]![0]!["firmwareVersion"]!.GetValue<string>(), Is.EqualTo("3.7.1-rc.1+mp.1"));
    }

    [Test]
    public void DeployedMacrosCarryLineNumbersAndCrcs()
    {
        // filament-error.g:164-165 of the pin, the M24 and M99 of ST1, as the printer runs them
        string[] lines = System.IO.File.ReadAllLines(Path.Combine(_directory, "sys", "filament-error.g"));
        Assert.That(lines[163].Trim(), Does.Match(@"^N164 M24 \*\d{5}$"));
        Assert.That(lines[164].Trim(), Does.Match(@"^N165 M99 \*\d{5}$"));

        // A flipped bit in a deployed line is rejected, so the test above really reads through the CRC check
        string corrupted = Path.Combine(_directory, "corrupted.g");
        System.IO.File.WriteAllLines(corrupted, [.. lines[..163], lines[163].Replace("M24", "M25")]);
        Assert.That(async () => await ParseAsync(corrupted), Throws.InstanceOf<CodeParserException>());

        // dsf-config.g stays as it is (mp-dsf-configure:85-87)
        Assert.That(System.IO.File.ReadAllText(Path.Combine(_directory, "sys", "dsf-config.g")),
                    Is.EqualTo(System.IO.File.ReadAllText(Path.Combine(ChxConfig.Directory, "sys", "dsf-config.g"))));
    }
}
