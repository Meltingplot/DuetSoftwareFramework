using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace UnitTests.Codes;

/// <summary>
/// Tripwire for the lifetime of cancellation tokens in the job and macro path (design/job-path-regression-plan.md, U6).
/// Five bugs since 2026-11-23 came from a token that an abort, an M99, a pause or a channel invalidation cancelled while the effect of a code that
/// RRF had already executed still depended on it (L7, 91555b8fc, upstream 4f333e8cc, ST1, ST2). ST1 came with a new await in upstream ae85dd5b5.
/// </summary>
/// <remarks>
/// <para>
/// The test lists every await of a call that takes a CancellationToken and every statement that touches a token or a token source in the files
/// below, and compares the list with CancellationTokenInventory.md next to this file. Each entry there says whose token it is, who can cancel it and
/// when, and why that is harmless or what goes wrong. A new or changed site fails the test until someone has classified it, and a site that is gone
/// fails it until its entry is removed. The test decides nothing, it forces the look.
/// </para>
/// <para>
/// A site is identified by file, member, kind, enclosing switch case and its normalised text (TokenSiteScanner), not by its line, so that unrelated
/// edits do not touch the list. Line numbers in the failure message are for the reader only.
/// </para>
/// </remarks>
[TestFixture]
public class CancellationTokenInventory
{
    /// <summary>
    /// Files to scan, relative to src/DuetControlServer. Null scans every member, else the named methods and what they call in the same file
    /// </summary>
    private static readonly (string Pattern, string[]? RootMethods)[] Scope =
    [
        ("Codes/Handlers/*.cs", ["CodeExecutedAsync"]),
        ("Codes/Pipelines/Executed.cs", null),
        ("Files/JobProcessor.cs", null),
        ("Files/MacroFile.cs", null)
    ];

    /// <summary>
    /// The src directory of the repository, found from the test directory upwards by src/DuetSoftwareFramework.sln
    /// </summary>
    private static string SourceDirectory
    {
        get
        {
            for (DirectoryInfo? dir = new(TestContext.CurrentContext.TestDirectory); dir is not null; dir = dir.Parent)
            {
                if (System.IO.File.Exists(Path.Combine(dir.FullName, "DuetSoftwareFramework.sln")))
                {
                    return dir.FullName;
                }
            }
            throw new FileNotFoundException($"DuetSoftwareFramework.sln not found above {TestContext.CurrentContext.TestDirectory}");
        }
    }

    /// <summary>
    /// Path of the checked-in list
    /// </summary>
    private static string InventoryPath => Path.Combine(SourceDirectory, "UnitTests", "Codes", "CancellationTokenInventory.md");

    /// <summary>
    /// Scan the DSF source
    /// </summary>
    private static TokenSiteScanner.ScanResult ScanDsf()
    {
        string dcsDirectory = Path.Combine(SourceDirectory, "DuetControlServer");
        List<TokenSiteScanner.SourceFile> files = [];
        foreach ((string pattern, string[]? rootMethods) in Scope)
        {
            string directory = Path.Combine(dcsDirectory, Path.GetDirectoryName(pattern)!);
            foreach (string path in Directory.GetFiles(directory, Path.GetFileName(pattern)).Order(StringComparer.Ordinal))
            {
                string relativePath = Path.GetRelativePath(dcsDirectory, path).Replace(Path.DirectorySeparatorChar, '/');
                files.Add(new TokenSiteScanner.SourceFile(relativePath, System.IO.File.ReadAllText(path), rootMethods));
            }
        }
        return TokenSiteScanner.Scan(files, TokenSiteScanner.GetReferences(TestContext.CurrentContext.TestDirectory));
    }

    /// <summary>
    /// Binding from phase 4 of the plan (design/job-path-regression-plan.md, section 7: "U6: Token-Liste verbindlich"). Until then the list is the
    /// inventory of phase 2 and this test runs only on request. To switch it on, remove the Explicit attribute
    /// </summary>
    [Test]
    [Explicit("U6 becomes binding in phase 4 of design/job-path-regression-plan.md; remove this attribute to switch the tripwire on")]
    public void EverySiteIsClassified()
    {
        TokenSiteScanner.ScanResult scan = ScanDsf();
        Assert.That(scan.BindingErrors, Is.Empty, "The scanner could not bind the source, so it may miss sites");

        Dictionary<string, InventoryEntry> entries = ReadInventory(System.IO.File.ReadAllLines(InventoryPath), out List<string> formatErrors);
        Assert.That(formatErrors, Is.Empty, "CancellationTokenInventory.md is malformed");

        List<TokenSite> unclassified = [.. scan.Sites.Where(site => !entries.ContainsKey(site.Key))];
        HashSet<string> siteKeys = [.. scan.Sites.Select(site => site.Key)];
        List<InventoryEntry> stale = [.. entries.Values.Where(entry => !siteKeys.Contains(entry.Key))];

        StringBuilder message = new();
        if (unclassified.Count > 0)
        {
            message.AppendLine($"{unclassified.Count} site(s) are not classified. Add them to CancellationTokenInventory.md with whose token it is, who can cancel it and when, and why that is harmless or what goes wrong:");
            message.AppendLine(string.Join(Environment.NewLine, unclassified.Select(site => $"  {site.File}:{site.Line}: {site.Key}")));
            message.AppendLine(FormatSkeleton(unclassified));
        }
        if (stale.Count > 0)
        {
            message.AppendLine($"{stale.Count} entry/entries of CancellationTokenInventory.md match no site any more. If the code changed, classify the new site; remove the entry once its site is gone:");
            foreach (InventoryEntry entry in stale)
            {
                message.AppendLine($"  line {entry.Line}: {entry.Key}");
            }
        }
        Assert.That(message.Length, Is.Zero, message.ToString());
    }

    /// <summary>
    /// The scanner itself must not depend on the explicit test: it finds every kind of site and keeps the keys when unrelated code moves
    /// </summary>
    [Test]
    public void ScannerKeysSurviveUnrelatedEdits()
    {
        const string original = """
            using System.Threading;
            using System.Threading.Tasks;

            public sealed class Sample
            {
                private CancellationTokenSource _cts = new();

                public CancellationToken Token => _cts.Token;

                public async Task RunAsync(int number, CancellationToken cancellationToken)
                {
                    switch (number)
                    {
                        case 1:
                            await Task.Delay(10, cancellationToken);
                            break;
                        case 2:
                            await Task.Delay(10, cancellationToken);
                            await Task.Delay(10, cancellationToken);
                            break;
                    }
                    await Task.Yield();
                    await WaitAsync();
                    if (_cts.IsCancellationRequested) { return; }
                    _cts.Cancel();
                }

                private static Task WaitAsync(CancellationToken cancellationToken = default) => Task.Delay(10, cancellationToken);
            }
            """;

        // Comments, blank lines, other formatting, a new member and another statement in front of the sites
        const string edited = """
            using System.Threading;
            using System.Threading.Tasks;

            public sealed class Sample
            {
                // A comment
                private int _unrelated;

                private CancellationTokenSource _cts = new();

                public CancellationToken Token => _cts.Token;

                public async Task RunAsync(int number,
                    CancellationToken cancellationToken)
                {
                    _unrelated++;
                    switch (number)
                    {
                        case 1:
                            // Wait a bit
                            await Task.Delay(10,   cancellationToken);
                            break;

                        case 2:
                            await Task.Delay(10, cancellationToken);
                            await Task.Delay(10, cancellationToken);   // twice
                            break;
                    }
                    await Task.Yield();
                    await WaitAsync();
                    if (_cts.IsCancellationRequested)
                    {
                        return;
                    }
                    _cts.Cancel();
                }

                private static Task WaitAsync(CancellationToken cancellationToken = default) => Task.Delay(10, cancellationToken);
            }
            """;

        List<string> originalKeys = ScanSample(original);
        Assert.That(originalKeys, Is.EqualTo(new[]
        {
            "Sample.cs | Sample._cts | field |  | private CancellationTokenSource _cts = new();",
            "Sample.cs | Sample.Token | property |  | public CancellationToken Token => _cts.Token;",
            "Sample.cs | Sample.RunAsync | param |  | CancellationToken cancellationToken",
            "Sample.cs | Sample.RunAsync | await | case 1 | await Task.Delay(10, cancellationToken)",
            "Sample.cs | Sample.RunAsync | await | case 2 | await Task.Delay(10, cancellationToken)",
            "Sample.cs | Sample.RunAsync | await | case 2 | await Task.Delay(10, cancellationToken) #2",
            "Sample.cs | Sample.RunAsync | await |  | await WaitAsync()",
            "Sample.cs | Sample.RunAsync | token |  | if (_cts.IsCancellationRequested) { }",
            "Sample.cs | Sample.RunAsync | token |  | _cts.Cancel();",
            "Sample.cs | Sample.WaitAsync | param |  | CancellationToken cancellationToken = default",
            "Sample.cs | Sample.WaitAsync | token |  | => Task.Delay(10, cancellationToken)"
        }));
        Assert.That(ScanSample(edited), Is.EqualTo(originalKeys));
    }

    /// <summary>
    /// Scan a sample class and return the keys of its sites
    /// </summary>
    private static List<string> ScanSample(string source)
    {
        TokenSiteScanner.ScanResult scan = TokenSiteScanner.Scan([new TokenSiteScanner.SourceFile("Sample.cs", source, null)], TokenSiteScanner.GetReferences(TestContext.CurrentContext.TestDirectory));
        Assert.That(scan.BindingErrors, Is.Empty);
        return [.. scan.Sites.Select(site => site.Key)];
    }

    /// <summary>
    /// The list parses and every entry is filled in, also while the tripwire is not switched on
    /// </summary>
    [Test]
    public void InventoryIsWellFormed()
    {
        Dictionary<string, InventoryEntry> entries = ReadInventory(System.IO.File.ReadAllLines(InventoryPath), out List<string> formatErrors);
        Assert.That(formatErrors, Is.Empty);
        Assert.That(entries, Is.Not.Empty);
    }

    /// <summary>
    /// Classified site of CancellationTokenInventory.md
    /// </summary>
    /// <param name="Key">Key of the site, see <see cref="TokenSite.Key"/></param>
    /// <param name="Line">Line of the entry in the file</param>
    private sealed record InventoryEntry(string Key, int Line)
    {
        public string Token { get; set; } = string.Empty;
        public string CancelledBy { get; set; } = string.Empty;
        public string Verdict { get; set; } = string.Empty;
    }

    /// <summary>
    /// Header of an entry: kind, optional scope in brackets, optional ordinal, then the text in backticks
    /// </summary>
    private static readonly Regex EntryHeader = new(@"^#### (?<kind>[a-z]+)(?: \[(?<scope>.*?)\])?(?: #(?<ordinal>\d+))?: `(?<text>.*)`\s*$", RegexOptions.Compiled);

    /// <summary>
    /// Field of an entry
    /// </summary>
    private static readonly Regex EntryField = new(@"^- (?<name>Token|Cancelled by|Verdict): (?<value>.*)$", RegexOptions.Compiled);

    /// <summary>
    /// Words a verdict starts with
    /// </summary>
    private static readonly string[] Verdicts = ["Harmless", "Finding"];

    /// <summary>
    /// Parse CancellationTokenInventory.md. "## file" and "### member" headings group the entries, "#### kind [scope] #n: `text`" starts one,
    /// and the lines "- Token:", "- Cancelled by:" and "- Verdict:" fill it. Lines indented by two spaces continue the previous field
    /// </summary>
    private static Dictionary<string, InventoryEntry> ReadInventory(string[] lines, out List<string> errors)
    {
        Dictionary<string, InventoryEntry> entries = [];
        errors = [];

        string? file = null, member = null;
        InventoryEntry? entry = null;
        string? lastField = null;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                file = line[3..].Trim().Trim('`');
                member = null;
                entry = null;
            }
            else if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                member = line[4..].Trim().Trim('`');
                entry = null;
            }
            else if (line.StartsWith("#### ", StringComparison.Ordinal))
            {
                Match match = EntryHeader.Match(line);
                if (!match.Success || file is null || member is null)
                {
                    errors.Add($"line {i + 1}: malformed entry header or entry outside a file and member heading: {line}");
                    entry = null;
                    continue;
                }

                int ordinal = match.Groups["ordinal"].Success ? int.Parse(match.Groups["ordinal"].Value) : 1;
                TokenSite site = new(file, member, match.Groups["kind"].Value, match.Groups["scope"].Value, match.Groups["text"].Value, ordinal, 0);
                entry = new InventoryEntry(site.Key, i + 1);
                if (!entries.TryAdd(site.Key, entry))
                {
                    errors.Add($"line {i + 1}: duplicate entry {site.Key}");
                }
                lastField = null;
            }
            else if (entry is not null && EntryField.Match(line) is { Success: true } field)
            {
                lastField = field.Groups["name"].Value;
                SetField(entry, lastField, field.Groups["value"].Value.Trim());
            }
            else if (entry is not null && lastField is not null && line.StartsWith("  ", StringComparison.Ordinal) && line.Trim().Length > 0)
            {
                SetField(entry, lastField, GetField(entry, lastField) + " " + line.Trim());
            }
        }

        foreach (InventoryEntry item in entries.Values)
        {
            if (item.Token.Length == 0 || item.CancelledBy.Length == 0 || item.Verdict.Length == 0)
            {
                errors.Add($"line {item.Line}: Token, Cancelled by and Verdict must be filled in: {item.Key}");
            }
            else if (!Verdicts.Any(verdict => item.Verdict.StartsWith(verdict, StringComparison.Ordinal)))
            {
                errors.Add($"line {item.Line}: the verdict must start with {string.Join(" or ", Verdicts)}: {item.Key}");
            }
        }
        return entries;
    }

    private static void SetField(InventoryEntry entry, string name, string value)
    {
        switch (name)
        {
            case "Token": entry.Token = value; break;
            case "Cancelled by": entry.CancelledBy = value; break;
            default: entry.Verdict = value; break;
        }
    }

    private static string GetField(InventoryEntry entry, string name) => name switch
    {
        "Token" => entry.Token,
        "Cancelled by" => entry.CancelledBy,
        _ => entry.Verdict
    };

    /// <summary>
    /// Format sites as entries to paste into CancellationTokenInventory.md
    /// </summary>
    private static string FormatSkeleton(IEnumerable<TokenSite> sites)
    {
        StringBuilder builder = new();
        string? file = null, member = null;
        foreach (TokenSite site in sites)
        {
            if (site.File != file)
            {
                file = site.File;
                member = null;
                builder.AppendLine().AppendLine($"## {file}");
            }
            if (site.Member != member)
            {
                member = site.Member;
                builder.AppendLine().AppendLine($"### {member}");
            }

            string scope = (site.Scope.Length > 0) ? $" [{site.Scope}]" : string.Empty;
            string ordinal = (site.Ordinal > 1) ? $" #{site.Ordinal}" : string.Empty;
            builder.AppendLine().AppendLine($"#### {site.Kind}{scope}{ordinal}: `{site.Text}`");
            builder.AppendLine("- Token: ");
            builder.AppendLine("- Cancelled by: ");
            builder.AppendLine("- Verdict: ");
        }
        return builder.ToString();
    }
}
