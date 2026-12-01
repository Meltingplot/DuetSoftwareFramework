using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NUnit.Framework;
using UnitTests.Chx;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Fork-only (Meltingplot): differential test of the fake firmware's expression evaluator against RRF's real ExpressionParser. The corpora in
/// ExpressionDiff/ were evaluated by the host harness Tools/expression-diff of the RRF pin (00da63feb), whose output is checked in next to them
/// (*.rrf.txt, made by ExpressionDiff/regenerate.sh), so CI does not build RRF. Each line must give the same type, value text or error message
/// here. ExpressionDiff/README.md describes the line format and the shared setup of variables and object model values, which
/// <see cref="HarnessContext"/> holds for the fake side
/// </summary>
[TestFixture]
public class FakeExpressionEvaluatorDiffTests
{
    private static string CorpusDirectory => Path.Combine(ChxConfig.RepositoryRoot, "src", "UnitTests", "FakeFirmware", "ExpressionDiff");

    /// <summary>
    /// The state the RRF harness evaluates every expression in: the global variables and job.file.customInfo of Initialise(), the variables,
    /// parameters and named constants of SetUpBuffer(), and the object model tables of Tools/expression-fuzz/expression_fuzz.cpp, without the
    /// values the fake cannot hold (date/time, IP and MAC addresses, driver IDs, bitmaps, expansion board details, sysDir, a time that
    /// changes). Floats carry the digit count RRF gives them there
    /// </summary>
    internal sealed class HarnessContext : FakeExpressionContext
    {
        private static RrfFloat F(float value, int digits) => new(value, digits);

        private static readonly Dictionary<string, object?> Globals = new()
        {
            ["count"] = 3,
            ["name"] = "global name",
            ["temps"] = new object?[] { F(1.5F, 1), F(2.25F, 2), -4 },
            ["matrix"] = new object?[] { new object?[] { 1, 2 }, new object?[] { 3, "four" }, Array.Empty<object?>() },
            ["flag"] = true,
            ["nothing"] = null
        };

        private static readonly Dictionary<string, object?> CustomInfo = new() { ["slicer"] = "PrusaSlicer 2.9", ["layers"] = 120 };

        private static readonly Dictionary<string, object?> Locals = new()
        {
            ["i"] = 7,
            ["f"] = F(0.1F, 1),
            ["s"] = "hello",
            ["c"] = 'Q',
            ["list"] = new object?[] { 10, 20, 30 },
            ["strs"] = new object?[] { "a", "bc" },
            ["big"] = 2147483647
        };

        private static readonly Dictionary<string, object?> Parameters = new()
        {
            ["S"] = 100,
            ["P"] = "0:/macros/x.g",
            ["A"] = new object?[] { F(1F, 1), F(2F, 1) }
        };

        private static Dictionary<string, object?> Axis(int index, char letter, float userPosition, float max, bool homed) => new()
        {
            ["homed"] = homed,
            ["letter"] = letter,
            ["max"] = F(max, 1),
            ["userPosition"] = F(userPosition, 3),
            ["workplaceOffsets"] = Enumerable.Range(0, 9).Select(i => (object?)F(i * (float)index, 3)).ToArray()
        };

        private static Dictionary<string, object?> Tool(int number, string name) => new()
        {
            ["name"] = name,
            ["number"] = number,
            ["offsets"] = new object?[] { F(0F, 2), F(0.5F, 2), F(1F, 2) }
        };

        private static Dictionary<string, object?> Heater(float current, string name) => new()
        {
            ["current"] = F(current, 1),
            ["name"] = name,
            ["state"] = "active"
        };

        private static readonly Dictionary<string, object?> ObjectModel = new()
        {
            ["boards"] = new object?[] { new Dictionary<string, object?> { ["canAddress"] = 0 }, new Dictionary<string, object?> { ["canAddress"] = 1 } },
            ["heat"] = new Dictionary<string, object?>
            {
                ["bedHeaters"] = new object?[] { -1, 0, 1, 2 },
                ["coldExtrudeTemperature"] = F(160F, 1),
                ["heaters"] = new object?[] { Heater(60.25F, "bed"), null, Heater(215F, "nozzle") }
            },
            ["job"] = new Dictionary<string, object?>
            {
                ["file"] = new Dictionary<string, object?> { ["fileName"] = "0:/gcodes/fuzz.gcode", ["size"] = 5000000000UL },
                ["filePosition"] = 4000000000U,
                ["lastFileName"] = null,
                ["layer"] = 2147483647
            },
            ["move"] = new Dictionary<string, object?>
            {
                ["axes"] = new object?[] { Axis(0, 'X', 10.125F, 350F, true), Axis(1, 'Y', -2.5F, 350F, true), Axis(2, 'Z', 0F, 300F, false) },
                ["extruders"] = Array.Empty<object?>(),
                ["speedFactor"] = F(1F, 2)
            },
            ["network"] = new Dictionary<string, object?>
            {
                ["interfaces"] = new object?[] { new Dictionary<string, object?> { ["speed"] = null } },
                ["name"] = "fuzz printer"
            },
            ["state"] = new Dictionary<string, object?>
            {
                ["gpOut"] = Array.Empty<object?>(),
                ["names"] = new object?[] { "T0", null, "T2 with a long name of 40 characters ...." },
                ["nextTool"] = -1,
                ["status"] = "idle",
                ["upTime"] = 12345,
                ["uptime64"] = 0x00FFFFFFFFFFFFFFUL
            },
            ["tools"] = new object?[] { Tool(0, "T0"), null, Tool(2, "T2 with a long name of 40 characters ....") }
        };

        public override bool TryGetVariable(string kind, string name, out object? value) => kind switch
        {
            "param" => Parameters.TryGetValue(name, out value),
            "global" => Globals.TryGetValue(name, out value),
            "var" => Locals.TryGetValue(name, out value),
            _ => CustomInfo.TryGetValue(name, out value)
        };

        public override bool TryGetObjectModelValue(string path, out object? value)
        {
            value = ObjectModel;
            foreach (string part in path.Replace("[", ".[").Split('.'))
            {
                if (value is null)
                {
                    return false;
                }
                if (part.StartsWith('['))
                {
                    int index = int.Parse(part[1..^1], CultureInfo.InvariantCulture);
                    if (value is not object?[] array || index < 0 || index >= array.Length)
                    {
                        return false;
                    }
                    value = array[index];
                }
                else if (value is not Dictionary<string, object?> obj || !obj.TryGetValue(part, out value))
                {
                    return false;
                }
            }
            return true;
        }

        public override object? GetNamedConstant(string name) => name switch
        {
            "iterations" => 2,
            "line" => 42,
            "result" => 1,          // the last result of the harness buffer is a warning (ExpressionParser.cpp:1847-1878)
            "input" => 1,
            _ => base.GetNamedConstant(name)
        };
    }

    /// <summary>
    /// Read the expressions of a corpus: every line except empty ones and those that start with //, as the RRF harness reads them
    /// </summary>
    private static List<string> ReadExpressions(string path) =>
        [.. System.IO.File.ReadAllLines(path, Encoding.UTF8).Where(line => line.Length > 0 && !line.StartsWith("//", StringComparison.Ordinal))];

    /// <summary>
    /// Line of a value in the format of the RRF harness (ExpressionDiff/README.md)
    /// </summary>
    private static string Canonical(object? value)
    {
        string type = value switch
        {
            null => "null",
            bool => "bool",
            char => "char",
            int => "int",
            uint => "uint",
            ulong => "uint64",
            RrfFloat f => $"float({f.Digits.ToString(CultureInfo.InvariantCulture)})",
            string => "string",
            object?[] => "array",
            Dictionary<string, object?> => "object",
            _ => value.GetType().Name
        };
        return $"{type} {FakeExpressionEvaluator.AppendAsString(value)}";
    }

    private static string EvaluateLine(string expression)
    {
        try
        {
            return Canonical(new FakeExpressionEvaluator(new HarnessContext()).Evaluate(expression));
        }
        catch (FakeExpressionException e)
        {
            return $"error {e.Message}";
        }
    }

    private static string ParseLine(string expression)
    {
        try
        {
            new FakeExpressionEvaluator(new HarnessContext()).Parse(expression);
            return "parsed";
        }
        catch (FakeExpressionException e)
        {
            return $"error {e.Message}";
        }
    }

    private static void Compare(string corpus, Func<string, string> run)
    {
        List<string> expressions = ReadExpressions(Path.Combine(CorpusDirectory, corpus + ".txt"));
        string[] expected = System.IO.File.ReadAllLines(Path.Combine(CorpusDirectory, corpus + ".rrf.txt"), Encoding.UTF8);
        Assert.That(expected, Has.Length.EqualTo(expressions.Count), $"{corpus}.rrf.txt does not belong to {corpus}.txt, run regenerate.sh");

        StringBuilder differences = new();
        int matched = 0;
        for (int i = 0; i < expressions.Count; i++)
        {
            string actual = run(expressions[i]);
            if (actual == expected[i])
            {
                matched++;
            }
            else
            {
                differences.AppendLine($"  {expressions[i]}\n    RRF:  {expected[i]}\n    fake: {actual}");
            }
        }
        TestContext.Out.WriteLine($"{corpus}: {matched} of {expressions.Count} lines match RRF");
        Assert.That(differences.ToString(), Is.Empty, $"{expressions.Count - matched} of {expressions.Count} lines of {corpus} differ from RRF");
    }

    [TestCase("cases")]
    [TestCase("chx-evaluate")]
    public void EvaluatesLikeRrf(string corpus) => Compare(corpus, EvaluateLine);

    [Test]
    public void ParsesLikeRrf() => Compare("chx-parse", ParseLine);

    #region Corpus of the CHX configuration
    /// <summary>
    /// Directories of the configuration with G-code files, as in <see cref="ChxExpressionCoverage"/>
    /// </summary>
    private static readonly string[] GCodeDirectories = ["sys", "macros", "filaments"];

    /// <summary>
    /// Functions whose value the two sides cannot share: DSF evaluates fileexists() and fileread() in SBC mode, the fake does not emulate
    /// datetime(), and random() draws from different generators
    /// </summary>
    private static readonly Regex UnsharedFunction = new(@"(?<![A-Za-z0-9_.])(fileexists|fileread|datetime|random)\s*\(", RegexOptions.Compiled);

    /// <summary>
    /// An identifier that is not a function name or one of the constants true, false, null and pi, i.e. a variable, a parameter, an object model
    /// value, iterations, line, result or input. Numbers like 1e3 and 0x1F do not count
    /// </summary>
    private static readonly Regex StateIdentifier = new(@"(?<![A-Za-z0-9_.])(?!(?:true|false|null|pi)(?![A-Za-z0-9_.]))(?>[A-Za-z][A-Za-z0-9_.]*)(?!\s*\()", RegexOptions.Compiled);

    private static string StripLiterals(string expression) => Regex.Replace(expression, "\"(?:[^\"]|\"\")*\"|'[^']*'", "\"\"");

    /// <summary>
    /// Write the corpora of the CHX configuration at its pin: chx-parse.txt with every distinct expression, which the test parses without
    /// evaluating it, and chx-evaluate.txt with those that depend on no state (no variables, object model values or channel constants)
    /// and call no function whose value the sides cannot share. Run regenerate.sh afterwards for the RRF output
    /// </summary>
    [Test]
    [Explicit("Writes the CHX corpora of ExpressionDiff/ from the pinned configuration")]
    public async Task WriteChxCorpora()
    {
        List<string> parserErrors = [];
        SortedSet<string> expressions = new(StringComparer.Ordinal);
        foreach (string file in ChxConfig.TextFiles(GCodeDirectories))
        {
            foreach (ChxExpression expression in await ChxExpressionExtractor.ExtractAsync(file, parserErrors))
            {
                if (expression.Text.Length > 0 && !expression.Text.StartsWith("//", StringComparison.Ordinal) && !expression.Text.Contains('\n'))
                {
                    expressions.Add(expression.Text);
                }
            }
        }

        string header = $"// Generated by FakeExpressionEvaluatorDiffTests.WriteChxCorpora from the expressions of config/chx350-config ({string.Join(", ", GCodeDirectories)}).";
        await System.IO.File.WriteAllLinesAsync(Path.Combine(CorpusDirectory, "chx-parse.txt"),
            [header, "// Every distinct expression, parsed without evaluation (-parse of the RRF harness).", .. expressions], new UTF8Encoding(false));
        await System.IO.File.WriteAllLinesAsync(Path.Combine(CorpusDirectory, "chx-evaluate.txt"),
            [header, "// The distinct expressions without variables, object model values, channel constants and fileexists/fileread/datetime/random.",
             .. expressions.Where(expression => !UnsharedFunction.IsMatch(StripLiterals(expression)) && !StateIdentifier.IsMatch(StripLiterals(expression)))],
            new UTF8Encoding(false));
    }
    #endregion
}
