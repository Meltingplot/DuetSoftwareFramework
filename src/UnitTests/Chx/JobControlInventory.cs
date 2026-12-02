using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace UnitTests.Chx;

/// <summary>
/// Inventory of the job control in the lab printer's macros (section 3 of design/job-path-regression-plan.md). Every line of the pinned
/// chx350-config that pauses, resumes, stops or aborts, raises an event or starts a macro on another channel, and every M99 right after such
/// a line, must be listed here with its pattern J1 to J8. A new pin that adds, moves or removes such a line fails this test until the list is
/// updated, so a new use of the job control shows up in the pull request of the pin (K3), before it meets DSF on a printer (L4)
/// </summary>
/// <remarks>
/// Patterns: J1 event macro pauses with M25, J2 event macro resumes with M24 and returns with M99, J4 start.g or print/prepare.g ends the job
/// start with M0 or M2 (and returns with M99), J5 daemon.g raises an event with M957, J6 a macro starts a macro on another channel with M98.1,
/// J8 abort in a macro. J3 (pause.g runs the recovery while the status is "pausing") and J7 (operator codes from DWC or the panel) have no line
/// of their own. M112 is left out on purpose (section 3: no emergency stop loops on the lab printer)
/// </remarks>
[TestFixture]
public class JobControlInventory
{
    private sealed record Entry(string Pattern, string File, int Line, string Code);

    private static readonly Entry[] Inventory =
    [
        new("J5", "sys/daemon.g", 361, "M957"),
        new("J1", "sys/driver-error.g", 20, "M25"),
        new("J1", "sys/expansion-reconnect.g", 4, "M25"),
        new("J1", "sys/expansion-timeout.g", 4, "M25"),
        new("J1", "sys/filament-error.g", 132, "M25"),
        new("J1", "sys/filament-error.g", 145, "M25"),
        new("J2", "sys/filament-error.g", 164, "M24"),
        new("J2", "sys/filament-error.g", 165, "M99"),
        new("J1", "sys/filament-error.g", 175, "M25"),
        new("J1", "sys/heater-fault.g", 7, "M25"),
        new("J8", "sys/homeall.g", 7, "abort"),
        new("J8", "sys/homeu.g", 12, "abort"),
        new("J8", "sys/homex.g", 27, "abort"),
        new("J8", "sys/homey.g", 36, "abort"),
        new("J8", "sys/homez.g", 7, "abort"),
        new("J4", "sys/meltingplot/print/prepare.g", 16, "M2"),
        new("J4", "sys/meltingplot/print/prepare.g", 20, "M2"),
        new("J4", "sys/meltingplot/print/prepare.g", 21, "M99"),
        new("J4", "sys/meltingplot/print/prepare.g", 46, "M0"),
        new("J4", "sys/meltingplot/print/prepare.g", 47, "M99"),
        new("J4", "sys/meltingplot/print/prepare.g", 61, "M0"),
        new("J4", "sys/meltingplot/print/prepare.g", 62, "M99"),
        new("J4", "sys/meltingplot/print/prepare.g", 71, "M0"),
        new("J4", "sys/meltingplot/print/prepare.g", 72, "M99"),
        new("J4", "sys/meltingplot/print/prepare.g", 77, "M0"),
        new("J4", "sys/meltingplot/print/prepare.g", 78, "M99"),
        new("J4", "sys/meltingplot/print/prepare.g", 112, "M0"),
        new("J4", "sys/meltingplot/print/prepare.g", 113, "M99"),
        new("J6", "sys/meltingplot/self-test/tick.g", 56, "M98.1"),
        new("J4", "sys/start.g", 7, "M2"),
        new("J4", "sys/start.g", 11, "M2"),
        new("J4", "sys/start.g", 12, "M99"),
        new("J4", "sys/start.g", 35, "M0"),
        new("J4", "sys/start.g", 36, "M99"),
        new("J4", "sys/start.g", 44, "M0"),
        new("J4", "sys/start.g", 45, "M99"),
        new("J4", "sys/start.g", 59, "M0"),
        new("J4", "sys/start.g", 60, "M99"),
        new("J4", "sys/start.g", 88, "M0"),
        new("J4", "sys/start.g", 89, "M99"),
    ];

    /// <summary>
    /// First command of a line, after an optional line number. RRF reads a comment from ';' to the end of the line
    /// </summary>
    private static readonly Regex JobControlCode = new(@"^\s*(?:N\d+\s+)?(M0|M1|M2|M24|M25|M226|M957|M98\.1)(?![\d.])", RegexOptions.Compiled);
    private static readonly Regex Abort = new(@"^\s*(?:N\d+\s+)?abort\b", RegexOptions.Compiled);
    private static readonly Regex Return = new(@"^\s*(?:N\d+\s+)?M99(?![\d.])", RegexOptions.Compiled);

    /// <summary>
    /// Job control lines of the macros in sys/ and macros/ (DWC macros have no file extension)
    /// </summary>
    private static List<(string File, int Line, string Code)> Scan()
    {
        List<(string File, int Line, string Code)> found = [];
        foreach (string file in ChxConfig.TextFiles("sys", "macros"))
        {
            bool afterJobControl = false;
            string[] lines = ChxConfig.ReadLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string command = lines[i].Split(';', 2)[0];
                if (string.IsNullOrWhiteSpace(command))
                {
                    continue;
                }

                string? code = JobControlCode.Match(command) is { Success: true } match ? match.Groups[1].Value
                    : Abort.IsMatch(command) ? "abort"
                    : (afterJobControl && Return.IsMatch(command)) ? "M99" : null;
                if (code is not null)
                {
                    found.Add((file, i + 1, code));
                }
                afterJobControl = code is not null and not "M99";
            }
        }
        return found;
    }

    [Test]
    public void EveryJobControlLineIsInTheInventory()
    {
        List<(string File, int Line, string Code)> found = Scan();
        HashSet<(string File, int Line, string Code)> listed = [.. Inventory.Select(entry => (entry.File, entry.Line, entry.Code))];

        string[] unlisted = [.. found.Where(line => !listed.Contains(line)).Select(line => $"{line.File}:{line.Line} {line.Code}")];
        string[] gone = [.. Inventory.Where(entry => !found.Contains((entry.File, entry.Line, entry.Code))).Select(entry => $"{entry.File}:{entry.Line} {entry.Code} ({entry.Pattern})")];
        if (unlisted.Length > 0 || gone.Length > 0)
        {
            // A line that only moved keeps its pattern in the proposal: the n-th line with a code in a file gets the pattern of the n-th listed one
            Dictionary<(string File, string Code), string[]> listedPatterns = Inventory.GroupBy(entry => (entry.File, entry.Code))
                .ToDictionary(group => group.Key, group => group.OrderBy(entry => entry.Line).Select(entry => entry.Pattern).ToArray());
            Dictionary<(string File, string Code), int> seen = [];
            string inventory = string.Join(Environment.NewLine, found.Select(line =>
            {
                int index = seen[(line.File, line.Code)] = seen.GetValueOrDefault((line.File, line.Code)) + 1;
                string[] candidates = listedPatterns.GetValueOrDefault((line.File, line.Code), []);
                bool sameCount = candidates.Length == found.Count(other => other.File == line.File && other.Code == line.Code);
                string pattern = sameCount ? candidates[index - 1] : "J?";
                return $"        new(\"{pattern}\", \"{line.File}\", {line.Line}, \"{line.Code}\"),";
            }));
            Assert.Fail($"The job control of the pinned chx350-config differs from the inventory (section 3 of design/job-path-regression-plan.md).{Environment.NewLine}" +
                        $"Not listed: {(unlisted.Length > 0 ? string.Join(", ", unlisted) : "none")}{Environment.NewLine}" +
                        $"No longer there: {(gone.Length > 0 ? string.Join(", ", gone) : "none")}{Environment.NewLine}" +
                        $"Give each new line its pattern J1 to J8, add a scenario for a new pattern, then replace the list with:{Environment.NewLine}{inventory}");
        }
    }

    [Test]
    public void InventoryIsSortedAndHasNoDuplicates()
    {
        string[] keys = [.. Inventory.Select(entry => $"{entry.File}\t{entry.Line:D6}\t{entry.Code}")];
        Assert.That(keys, Is.Ordered.Using((IComparer<string>)StringComparer.Ordinal), "Keep the inventory in the order of Scan, so that the list in a failure message can replace it");
        Assert.That(keys, Is.Unique);
    }
}
