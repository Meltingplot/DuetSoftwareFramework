using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer.Codes;
using DuetControlServer.Codes.Meta;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using UnitTests.FakeFirmware;
using Code = DuetControlServer.Commands.Code;

namespace UnitTests.Codes;

/// <summary>
/// Floating-point values that DSF writes into an expression for RRF (finding EV2 of design/open-findings.md). RRF reads a number without a decimal
/// point or an exponent as an integer (ExpressionParser.cpp:1673-1693 at RRF 00da63feb, NumericConverter.cpp:290-301 at RRFLibraries 8bfd1fe6f),
/// so DSF must write a float that is a whole number with a decimal point. RRF reads an exponent (NumericConverter.cpp:243-285) and has no literal
/// for NaN or infinity. The fake firmware's port of ParseNumber stands in for RRF where a test reads a literal back
/// </summary>
[TestFixture]
public class SbcFloatLiterals
{
    private FakeFirmwareHost _host = null!;

    [SetUp]
    public async Task SetUp()
    {
        _host = await FakeFirmwareHost.StartAsync();
        using (await _host.Model.AccessReadWriteAsync())
        {
            _host.Model.Job.Layers.Clear();
            _host.Model.Job.Layers.Add(new Layer { Height = 2F });
        }
    }

    [TearDown]
    public async Task TearDown() => await _host.DisposeAsync();

    private Expressions Expressions => _host.Services.GetRequiredService<Expressions>();

    private Code CreateCode()
    {
        Code code = _host.Services.GetRequiredService<CodeFactory>().Create();
        code.Channel = CodeChannel.HTTP;
        return code;
    }

    /// <summary>
    /// Substitute the SBC fields of an expression like DSF does before it passes a code to RRF (Expressions.EvaluateAsync with evaluateAll false)
    /// </summary>
    private Task<string> SubstituteAsync(string expression) => Expressions.EvaluateExpressionToStringAsync(CreateCode(), expression, true, false);

    private async Task SetHeightAsync(float height)
    {
        using (await _host.Model.AccessReadWriteAsync())
        {
            _host.Model.Job.Layers[0].Height = height;
        }
    }

    /// <summary>
    /// Read a literal the way RRF does, with the fake firmware's port of ExpressionParser::ParseNumber
    /// </summary>
    private static object? ReadLikeFirmware(string literal) => new FakeExpressionEvaluator(new FakeExpressionContext()).Evaluate(literal);

    private static IEnumerable<TestCaseData> Floats()
    {
        yield return new TestCaseData(2F, "2.0").SetName("WholeNumber");
        yield return new TestCaseData(-2F, "-2.0").SetName("NegativeWholeNumber");
        yield return new TestCaseData(0.5F, "0.5").SetName("Fraction");
        yield return new TestCaseData(123456789F, "123456790.0").SetName("WholeNumberAbove2To24");   // the float is 123456792, the integer 123456790 would not be
        yield return new TestCaseData(1E20F, "1E+20").SetName("Large");
        yield return new TestCaseData(1.5E-5F, "1.5E-05").SetName("Small");
        yield return new TestCaseData(float.MaxValue, "3.4028235E+38").SetName("MaxValue");
        yield return new TestCaseData(float.Epsilon, "1E-45").SetName("Denormal");
    }

    [TestCaseSource(nameof(Floats))]
    public async Task SbcFloatIsWrittenAsFloat(float value, string literal)
    {
        await SetHeightAsync(value);
        Assert.That(await SubstituteAsync("job.layers[0].height"), Is.EqualTo(literal));
        Assert.That(ReadLikeFirmware(literal), Is.TypeOf<RrfFloat>().And.Property(nameof(RrfFloat.Value)).EqualTo(value), "RRF reads a float with the same value");
    }

    [Test]
    public async Task FirmwareComputesWithFloat()
    {
        // RRF converts the float to a string with its digits (AppendAsString, ObjectModel.cpp:52-54), and multiplies two ints as ints
        // (ExpressionParser.cpp:575-586). The firmware field makes DSF pass the expression on instead of evaluating it itself
        Assert.That(await _host.ExecuteAsync("echo job.layers[0].height ^ move.axes[0].letter, job.layers[0].height * 3 ^ move.axes[0].letter"), Is.EqualTo("2.0X 6.0X\n"));
    }

    [Test]
    public async Task FirmwareRefusesFloatAsIndex()
    {
        // Behaviour change: RRF refuses an index that is not an int (ExpressionParser.cpp:1758-1764), now also one computed from an SBC float.
        // DSF's own evaluator did so before (MetaExpressionParser.ParseIdentifierExpression), so echo already gave this error. global only gets
        // the SBC fields substituted (KeywordHandler), so RRF evaluates the index
        Assert.That(await _host.ExecuteAsync("echo move.axes[job.layers[0].height - 2].letter"), Does.StartWith("Error: ").And.Contain("expected integer expression"));
        Assert.That(await _host.ExecuteAsync("global g = move.axes[job.layers[0].height - 2].letter"), Does.StartWith("Error: ").And.Contain("expected integer expression"));
    }

    [Test]
    public async Task VariableGetsFloat()
    {
        // KeywordHandler substitutes the SBC fields and sends the rest with SetVariable, so RRF evaluates the value
        Assert.That(await _host.ExecuteAsync("global g = job.layers[0].height"), Is.EqualTo("\n"));
        Assert.That(_host.Firmware.ObjectModel.TryGetGlobal("g", out object? value), Is.True);
        Assert.That(value, Is.TypeOf<float>().And.EqualTo(2F));
        Assert.That(await _host.ExecuteAsync("echo global.g ^ \"\""), Is.EqualTo("2.0\n"));
    }

    [Test]
    public async Task InvariantCulture()
    {
        // A JSON number below the top level of plugin data is a double unless it is an int (Filter.cs:662-672), and a double went out in the
        // culture of the process (obj.ToString() at the end of Expressions.ObjectToString)
        using (await _host.Model.AccessReadWriteAsync())
        {
            _host.Model.Plugins["P"] = new Plugin { Id = "P" };
            _host.Model.Plugins["P"]!.Data["o"] = JsonDocument.Parse("{\"half\":2.5,\"whole\":2.0}").RootElement.Clone();
        }

        CultureInfo culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            Assert.That(await SubstituteAsync("plugins.P.data.o.half"), Is.EqualTo("2.5"));
            Assert.That(await SubstituteAsync("plugins.P.data.o.whole"), Is.EqualTo("2.0"));
            await SetHeightAsync(2.5F);
            Assert.That(await SubstituteAsync("job.layers[0].height"), Is.EqualTo("2.5"));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Test]
    public async Task OtherFloatingPointTypes()
    {
        // DSF has float, double (e.g. sbc.uptime, JSON numbers) and decimal (floats from RRF, Reader.cs:263-266) values. RRF knows only float
        // (ExpressionValue), so each of them is written as a float. A custom function result goes through the same conversion as an SBC field
        object? result = null;
        Expressions.CustomFunctions["testvalue"] = (_, _, _) => Task.FromResult(result);

        result = 2.0;
        Assert.That(await SubstituteAsync("testvalue()"), Is.EqualTo("2.0"));
        result = 2M;
        Assert.That(await SubstituteAsync("testvalue()"), Is.EqualTo("2.0"));
        result = new float[] { 2F, 2.5F };
        Assert.That(await SubstituteAsync("testvalue()"), Is.EqualTo("{2.0,2.5}"));
        result = new object?[] { 2F, 2.5, 3M, 4 };
        Assert.That(await SubstituteAsync("testvalue()"), Is.EqualTo("{2.0,2.5,3.0,4}"));
    }

    [Test]
    public async Task ValueOfM98Point1Parameter()
    {
        // M98.1 evaluates the expressions of its parameters on the calling channel and passes the values on as expressions, so that the macro
        // gets them with the same types as from M98 (MCodeHandler.cs:664-676)
        Assert.That(await Expressions.EvaluateExpressionToStringAsync(CreateCode(), "{2.0}", false, true), Is.EqualTo("2.0"));
        Assert.That(await Expressions.EvaluateExpressionToStringAsync(CreateCode(), "{{4 / 2, 1.5}}", false, true), Is.EqualTo("{2.0,1.5}"));
    }

    [Test]
    public async Task MacroGetsFloatFromM98Point1()
    {
        // As from M98 P"values.g" A{2.0}, where RRF evaluates the parameter itself. M400 holds the macro, so that its variable can be read
        using ManualResetEventSlim release = new();
        _host.Firmware.OnCode("M400", _ => release.IsSet ? FakeReply.Ok() : FakeReply.NotFinished);
        _host.WriteMacro("values.g", "var v = param.A\nM400\n");
        try
        {
            Assert.That(await _host.ExecuteAsync("M98.1 S0 P\"values.g\" A{2.0}", CodeChannel.Telnet), Is.EqualTo("\n"));
            Assert.That(_host.Firmware.WaitUntil(firmware => firmware.GetExecutedCodes(CodeChannel.HTTP).Any(code => code.Text == "M400"), FakeFirmwareHost.DefaultTimeout), Is.True, "the macro did not start");
            Assert.That(_host.Firmware.TryGetLocalVariable(CodeChannel.HTTP, "v", out object? value), Is.True);
            Assert.That(value, Is.TypeOf<RrfFloat>().And.Property(nameof(RrfFloat.Value)).EqualTo(2F));
        }
        finally
        {
            release.Set();
        }
        Assert.That(_host.Firmware.WaitUntil(firmware => firmware.GetStackDepth(CodeChannel.HTTP) == 0, FakeFirmwareHost.DefaultTimeout), Is.True, "the macro did not finish");
    }

    [Test]
    public async Task NaNAndInfinityAsBefore()
    {
        // RRF has no literal for them: NumericConverter reads digits only (NumericConverter.cpp:29-288), and NaN or Infinity is an unknown value
        await SetHeightAsync(float.NaN);
        Assert.That(await SubstituteAsync("job.layers[0].height"), Is.EqualTo("NaN"));
        await SetHeightAsync(float.NegativeInfinity);
        Assert.That(await SubstituteAsync("job.layers[0].height"), Is.EqualTo("-Infinity"));
        Assert.That(() => ReadLikeFirmware("NaN"), Throws.InstanceOf<FakeExpressionException>().With.Message.EqualTo("unknown value 'NaN'"));
    }
}
