using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Chx;

/// <summary>
/// Fork-only (Meltingplot): measure how many expressions of the lab printer's configuration (chx350-config) the expression evaluator of
/// the fake firmware can parse, as the precondition of the macro smoke test U10 in design/job-path-regression-plan.md.
/// Every expression is parsed the way RRF parses an expression it does not evaluate (evaluate = false in ExpressionParser.cpp): identifiers
/// are not looked up, so the check covers the syntax and the constructs, not the values. The named constants and file functions that DSF
/// replaces before an expression reaches the firmware (iterations, line, fileexists, fileread) get dummy values, see
/// <see cref="FakeExpressionEvaluator"/> for the split. A failure is a gap of the fake firmware, an error in the configuration or a
/// construct that RRF refuses also when it does not evaluate it; the report lists them by cause
/// </summary>
[TestFixture]
public class ChxExpressionCoverage
{
    /// <summary>
    /// Directories of the configuration with G-code files: system files and macros, DWC macros (also without extension) and filament macros
    /// </summary>
    private static readonly string[] GCodeDirectories = ["sys", "macros", "filaments"];

    /// <summary>
    /// Context of the measurement: DSF replaces iterations, line, fileexists() and fileread() before RRF sees an expression
    /// (Expressions.cs:371-374, :715-729, :931-955), so they get dummy values here. The RRF constants result and input are channel state,
    /// so they get dummy values as well
    /// </summary>
    private sealed class DummyContext : FakeExpressionContext
    {
        public override object? GetNamedConstant(string name) => name switch
        {
            "iterations" => 0,
            "line" => 1,
            "result" => 0,
            "input" => 0,
            _ => base.GetNamedConstant(name)
        };

        public override object? CallSbcFunction(string name, object?[] arguments) => name switch
        {
            "fileexists" => false,
            "fileread" => new object?[] { null },
            _ => base.CallSbcFunction(name, arguments)
        };
    }

    /// <summary>
    /// Parse an expression with the evaluator of the fake firmware
    /// </summary>
    /// <param name="expression">Expression to parse</param>
    /// <returns>Error message or null if the expression could be parsed</returns>
    internal static string? ParseWithFakeEvaluator(string expression)
    {
        try
        {
            new FakeExpressionEvaluator(new DummyContext()).Parse(expression);
            return null;
        }
        catch (FakeExpressionException e)
        {
            return e.Message;
        }
    }

    [Test]
    [Explicit("It measures and reports, it checks nothing")]
    public async Task ParseAllExpressions()
    {
        string report = await MeasureAsync(ParseWithFakeEvaluator);
        await TestContext.Out.WriteLineAsync(report);
        await System.IO.File.WriteAllTextAsync(Path.Combine(TestContext.CurrentContext.WorkDirectory, "chx-expression-coverage.txt"), report);
    }

    /// <summary>
    /// Extract all expressions of the configuration and parse them
    /// </summary>
    /// <param name="parse">Parse function returning the error message or null</param>
    /// <returns>Report</returns>
    internal static async Task<string> MeasureAsync(Func<string, string?> parse)
    {
        IReadOnlyList<string> files = ChxConfig.TextFiles(GCodeDirectories);
        List<string> parserErrors = [];
        List<ChxExpression> expressions = [];
        foreach (string file in files)
        {
            expressions.AddRange(await ChxExpressionExtractor.ExtractAsync(file, parserErrors));
        }

        List<(ChxExpression expression, string error)> failures = [];
        foreach (ChxExpression expression in expressions)
        {
            if (parse(expression.Text) is string error)
            {
                failures.Add((expression, error));
            }
        }

        StringBuilder report = new();
        int failedFiles = failures.Select(failure => failure.expression.File).Distinct().Count();
        report.AppendLine($"chx350-config at {ChxConfig.Directory}");
        report.AppendLine($"Files: {files.Count} ({string.Join(", ", GCodeDirectories.Select(dir => $"{dir} {files.Count(file => file.StartsWith(dir + "/", StringComparison.Ordinal))}"))}), {failedFiles} with failures");
        report.AppendLine($"Expressions: {expressions.Count}, parsed {expressions.Count - failures.Count}, failed {failures.Count} ({100.0 * (expressions.Count - failures.Count) / Math.Max(1, expressions.Count):F1} % parsed)");
        report.AppendLine("By source: " + string.Join(", ", expressions.GroupBy(expression => SourceKind(expression.Source)).OrderByDescending(group => group.Count())
            .Select(group => $"{group.Key} {group.Count()} ({group.Count(expression => failures.Any(failure => ReferenceEquals(failure.expression, expression)))} failed)")));
        report.AppendLine("Functions used: " + string.Join(", ", expressions.SelectMany(expression => FunctionNames(expression.Text)).GroupBy(name => name)
            .OrderByDescending(group => group.Count()).Select(group => $"{group.Key} {group.Count()}")));
        report.AppendLine("Named constants used: " + string.Join(", ", expressions.SelectMany(expression => NamedConstantNames(expression.Text)).GroupBy(name => name)
            .OrderByDescending(group => group.Count()).Select(group => $"{group.Key} {group.Count()}")));
        if (parserErrors.Count > 0)
        {
            report.AppendLine($"DSF code parser errors ({parserErrors.Count}), each ends its file:");
            foreach (string error in parserErrors)
            {
                report.AppendLine("  " + error);
            }
        }

        report.AppendLine();
        report.AppendLine("Failures by cause:");
        foreach (IGrouping<string, (ChxExpression expression, string error)> group in failures.GroupBy(failure => Cause(failure.error)).OrderByDescending(group => group.Count()))
        {
            report.AppendLine($"  {group.Count(),5}  {group.Key}");
            foreach ((ChxExpression expression, string error) in group.Take(5))
            {
                report.AppendLine($"           {expression.File}:{expression.Line} [{expression.Source}] {Shorten(expression.Text)}  -> {error}");
            }
        }
        return report.ToString();
    }

    private static string SourceKind(string source) => source.Contains(' ') && source[0] is 'G' or 'M' or 'T' ? "G/M/T parameter" : source;

    private static readonly Regex FunctionCall = new(@"(?<![A-Za-z0-9_.])([a-z][a-z0-9]*)\s*\(", RegexOptions.Compiled);

    private static IEnumerable<string> FunctionNames(string expression) =>
        FunctionCall.Matches(StripStrings(expression)).Select(match => match.Groups[1].Value);

    private static readonly Regex NamedConstant = new(@"(?<![A-Za-z0-9_.'])(iterations|line|result|input)(?![A-Za-z0-9_.(])", RegexOptions.Compiled);

    private static IEnumerable<string> NamedConstantNames(string expression) =>
        NamedConstant.Matches(StripStrings(expression)).Select(match => match.Groups[1].Value);

    private static string StripStrings(string expression) => Regex.Replace(expression, "\"(?:[^\"]|\"\")*\"", "\"\"");

    private static string Cause(string error) => Regex.Replace(Regex.Replace(error, "'[^']*'", "'…'"), @"\d+", "N");

    private static string Shorten(string text) => (text.Length <= 140) ? text : text[..137] + "...";
}
