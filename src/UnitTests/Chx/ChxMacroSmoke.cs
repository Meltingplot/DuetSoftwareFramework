using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NUnit.Framework;

namespace UnitTests.Chx;

/// <summary>
/// Macro smoke run U10 of design/job-path-regression-plan.md: every file under sys and macros of the pinned chx350-config runs once against the fake
/// firmware, started the way the printer starts it (<see cref="ChxMacroStart"/>), from the object model of the lab printer, with message boxes
/// answered like DWC. Only DSF is checked (<see cref="ChxMacroSmokeRunner"/>). The classes of all files are checked in as
/// ChxMacroSmoke.expected.txt next to this file, so a pin bump or a DSF change that changes a class or a reason shows up as a diff
/// </summary>
[TestFixture]
public class ChxMacroSmoke
{
    /// <summary>
    /// Environment variable that rewrites the expectation list with the classes of this run
    /// </summary>
    public const string UpdateVariable = "DSF_CHX_SMOKE_UPDATE";

    /// <summary>
    /// Environment variable that names the one file <see cref="RunOne"/> runs
    /// </summary>
    public const string FileVariable = "DSF_CHX_SMOKE_FILE";

    private string _deployed = string.Empty;

    private static string ExpectationFile => Path.Combine(ChxConfig.RepositoryRoot, "src", "UnitTests", "Chx", "ChxMacroSmoke.expected.txt");

    [OneTimeSetUp]
    public void DeployConfiguration()
    {
        _deployed = Path.Combine(Path.GetTempPath(), "dsf-chx-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_deployed);
        ChxMacroSmokeRunner.Deploy(_deployed);
    }

    [OneTimeTearDown]
    public void DeleteConfiguration()
    {
        if (Directory.Exists(_deployed))
        {
            Directory.Delete(_deployed, true);
        }
    }

    [Test]
    public async Task EveryFileMatchesTheExpectation()
    {
        Stopwatch total = Stopwatch.StartNew();
        List<ChxSmokeResult> results = [];
        foreach (string file in ChxMacroSmokeRunner.Files())
        {
            ChxSmokeResult result = await ChxMacroSmokeRunner.RunAsync(_deployed, file, ChxMacroSmokeRunner.DefaultDeadline);
            results.Add(result);
            await TestContext.Progress.WriteLineAsync($"{result.Duration.TotalSeconds,6:F2} s {result.ExpectationLine}");
        }

        string report = Report(results, total.Elapsed);
        await System.IO.File.WriteAllTextAsync(Path.Combine(TestContext.CurrentContext.WorkDirectory, "chx-macro-smoke.txt"), report);
        await TestContext.Out.WriteLineAsync(report);

        string[] actual = [.. results.Select(result => result.ExpectationLine)];
        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            await System.IO.File.WriteAllLinesAsync(ExpectationFile, [.. Header, .. actual]);
            Assert.Ignore($"{ExpectationFile} rewritten");
        }

        string[] expected = [.. (await System.IO.File.ReadAllLinesAsync(ExpectationFile)).Where(line => line.Length > 0 && !line.StartsWith('#'))];
        string[] added = [.. actual.Except(expected)], removed = [.. expected.Except(actual)];
        Assert.That(added.Length + removed.Length, Is.Zero,
            $"The macro smoke run differs from {Path.GetFileName(ExpectationFile)}. Check each change: a new DSF failure is a finding (design/open-findings.md), " +
            $"a gap or wait that went away is progress. Rewrite the list with {UpdateVariable}=1.{Environment.NewLine}" +
            $"Now:{Environment.NewLine}  {string.Join(Environment.NewLine + "  ", added)}{Environment.NewLine}" +
            $"Was:{Environment.NewLine}  {string.Join(Environment.NewLine + "  ", removed)}");
    }

    [Test]
    [Explicit("Runs the file named by DSF_CHX_SMOKE_FILE and prints the DSF log, the packets and the codes")]
    public async Task RunOne()
    {
        string file = Environment.GetEnvironmentVariable(FileVariable) ?? throw new InvalidOperationException($"Set {FileVariable}, e.g. sys/homex.g");
        StringWriter log = new();
        ChxSmokeResult result = await ChxMacroSmokeRunner.RunAsync(_deployed, file, ChxMacroSmokeRunner.DefaultDeadline, log);
        await TestContext.Out.WriteLineAsync(log.ToString());
        await TestContext.Out.WriteLineAsync(Report([result], result.Duration));
    }

    /// <summary>
    /// config.g runs to its end and creates the bed heater once with a line that RRF accepts, with the firmware of the lab printer's snapshot and with the
    /// first one that has M950 W (RRF #135). The expectation list alone does not show that: a run that ends before the heaters is a pass there too
    /// </summary>
    /// <param name="firmwareVersion">boards[0].firmwareVersion, config.g may pick its lines by it</param>
    [TestCase("3.7.1-rc.1+mp.1")]
    [TestCase("3.7.1+1.mp.1")]
    public async Task ConfigCreatesTheBedHeaterAndRunsToItsEnd(string firmwareVersion)
    {
        StringWriter writer = new();
        ChxSmokeResult result = await ChxMacroSmokeRunner.RunAsync(_deployed, "sys/config.g", ChxMacroSmokeRunner.DefaultDeadline, writer,
            model => model["boards"]![0]!["firmwareVersion"] = firmwareVersion);
        string log = writer.ToString();

        Assert.That(result.Class, Is.EqualTo(ChxSmokeClass.Passed), string.Join(Environment.NewLine, result.Reasons) + Environment.NewLine + result.Details);
        Assert.That(result.EmergencyStop, Is.False, log);
        Assert.That(log, Does.Contain("Finished macro file config.g"));

        // config.g deletes heater 0 first (C"nil") and creates it once. It goes on after a line that fails, so the error is checked on its own
        string[] heaters = [.. Regex.Matches(log, @"^C Trigger \d+ (M950 H0 .*?)\r?$", RegexOptions.Multiline).Select(match => match.Groups[1].Value)];
        Assert.That(heaters, Has.Length.EqualTo(2), log);
        Assert.That(heaters[0], Is.EqualTo("M950 H0 C\"nil\""));
        Assert.That(heaters[1], Does.StartWith("M950 H0 C\"out7\" T0 "));
        Assert.That(log, Does.Not.Contain("M950:"));
    }

    private static readonly string[] Header =
    [
        "# Classes of the macro smoke run U10 (design/job-path-regression-plan.md, src/UnitTests/Chx/ChxMacroSmoke.cs) over the pinned chx350-config.",
        "# One line per file: file | class | reasons | first error (the first macro error DSF logged, left out after a DSF failure)",
        "# | emergency stop (the run stopped the machine, nothing after the M112 has run).",
        "# Classes: Passed (DSF ran the file cleanly, the file may stop at a macro error), FakeGap (the fake firmware cannot do a code or construct",
        "# the file reaches), ChxWaits (the file waits for a state the fake does not produce), DsfFailure (findings MS* in design/open-findings.md).",
        $"# Generated with {UpdateVariable}=1, check every change of a line before committing it.",
    ];

    /// <summary>
    /// Report of a run: counts per class, the files of each class with reason and outcome, the gaps by the number of files they block
    /// </summary>
    internal static string Report(IReadOnlyList<ChxSmokeResult> results, TimeSpan elapsed)
    {
        StringBuilder report = new();
        report.AppendLine($"chx350-config at {ChxConfig.Directory}: {results.Count} files in {elapsed.TotalSeconds:F1} s");
        report.AppendLine(string.Join(", ", Enum.GetValues<ChxSmokeClass>().Select(smokeClass => $"{smokeClass} {results.Count(result => result.Class == smokeClass)}")));
        report.AppendLine("By kind: " + string.Join(", ", results.GroupBy(result => result.Kind).OrderByDescending(group => group.Count())
            .Select(group => $"{group.Key} {group.Count()} ({group.Count(result => result.Class == ChxSmokeClass.Passed)} passed)")));

        foreach (ChxSmokeClass smokeClass in Enum.GetValues<ChxSmokeClass>().Reverse())
        {
            report.AppendLine();
            report.AppendLine($"{smokeClass}:");
            foreach (ChxSmokeResult result in results.Where(result => result.Class == smokeClass))
            {
                report.AppendLine($"  {result.File} [{result.Kind}, {result.Duration.TotalSeconds:F1} s]");
                foreach (string reason in result.Reasons)
                {
                    report.AppendLine($"      reason: {reason}");
                }
                if (result.Outcome.Length > 0)
                {
                    report.AppendLine($"      outcome: {result.Outcome}");
                }
                foreach (string note in result.Notes)
                {
                    report.AppendLine($"      note: {note}");
                }
                if (smokeClass != ChxSmokeClass.Passed && result.Details.Length > 0)
                {
                    report.AppendLine("      " + result.Details.ReplaceLineEndings(Environment.NewLine + "      "));
                }
            }
        }

        report.AppendLine();
        report.AppendLine("Fake firmware gaps by the number of files whose class they decide:");
        foreach (IGrouping<string, ChxSmokeResult> group in results.Where(result => result.Class == ChxSmokeClass.FakeGap)
            .SelectMany(result => result.Reasons.Select(GapKey).Distinct().Select(key => (key, result))).GroupBy(item => item.key, item => item.result).OrderByDescending(group => group.Count()))
        {
            report.AppendLine($"  {group.Count(),3}  {group.Key}: {string.Join(", ", group.Select(result => result.File))}");
        }
        return report.ToString();
    }

    /// <summary>
    /// Kind of a gap without the parameters of the code
    /// </summary>
    private static string GapKey(string reason)
    {
        int paren = reason.IndexOf(" (", StringComparison.Ordinal);
        if (paren > 0 && reason[0] is 'G' or 'M' or 'T')
        {
            return reason.Split(' ')[0] + reason[paren..];
        }
        return reason;
    }
}
