using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using DuetAPI;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using DuetControlServer.Link.Protocol.Shared;
using NUnit.Framework;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Fork-only (Meltingplot): the expression evaluator of the fake firmware follows RRF's ExpressionParser. Line numbers without a file name
/// refer to src/GCodes/GCodeBuffer/ExpressionParser.cpp of RRF 00da63feb (the pin of firmware/RepRapFirmware), "wiki" to
/// User_manual/Reference/Gcode_meta_commands.md of Duet3D/wiki-content
/// </summary>
[TestFixture]
public class FakeExpressionEvaluatorRrfTests
{
    /// <summary>
    /// Firmware state of the tests. The object model is resolved by whole paths like FakeObjectModel.TryGetValue, a null value in the
    /// middle of a path ends the lookup
    /// </summary>
    private class Context : FakeExpressionContext
    {
        public Dictionary<string, object?> Parameters { get; } = new() { ["S"] = 10, ["T"] = "text" };

        public Dictionary<string, object?> Globals { get; } = new() { ["g"] = 7, ["list"] = new object?[] { 1, 2 } };

        public Dictionary<string, object?> Locals { get; } = new()
        {
            ["a"] = new object?[] { 1, 2, 3 },
            ["nested"] = new object?[] { new object?[] { 1, 2 }, new object?[] { 3, 4 } },
            ["s"] = "abc",
            ["i"] = 5,
            ["u"] = 3000000000U,
            ["f"] = 2.5F,
            ["c"] = 'x',
            ["n"] = null,
            ["e"] = Array.Empty<object?>(),
            ["strs"] = new object?[] { "a", 'b' },
            ["objs"] = new object?[] { new Dictionary<string, object?> { ["k"] = 1 } },
            ["nan"] = float.NaN
        };

        public Dictionary<string, object?> ObjectModel { get; } = new()
        {
            ["state"] = new Dictionary<string, object?> { ["status"] = "idle", ["nothing"] = null, ["upTime"] = 100 },
            ["move"] = new Dictionary<string, object?>
            {
                ["axes"] = new object?[]
                {
                    new Dictionary<string, object?> { ["letter"] = 'X', ["homed"] = true },
                    new Dictionary<string, object?> { ["letter"] = 'Y', ["homed"] = false }
                }
            },
            ["heat"] = new Dictionary<string, object?> { ["heaters"] = new object?[] { new Dictionary<string, object?> { ["current"] = 25.5 } } },
            ["job"] = new Dictionary<string, object?> { ["file"] = new Dictionary<string, object?> { ["customInfo"] = new Dictionary<string, object?> { ["material"] = "PLA" } } },
            ["global"] = new Dictionary<string, object?> { ["g"] = 7 },
            ["boards"] = new object?[] { null }
        };

        public override bool TryGetVariable(string kind, string name, out object? value) => kind switch
        {
            "param" => Parameters.TryGetValue(name, out value),
            "global" => Globals.TryGetValue(name, out value),
            "var" => Locals.TryGetValue(name, out value),
            _ => TryGetObjectModelValue($"{kind}.{name}", out value)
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
                    int index = int.Parse(part[1..^1]);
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
            "result" => 1,
            "line" => 12,
            _ => base.GetNamedConstant(name)
        };
    }

    /// <summary>
    /// Context whose fileexists() and fileread() answer like DSF would, to check the arguments RRF passes on
    /// </summary>
    private sealed class SbcFunctionContext : Context
    {
        public List<(string name, object?[] arguments)> Calls { get; } = [];

        public override object? CallSbcFunction(string name, object?[] arguments)
        {
            Calls.Add((name, arguments));
            return (name == "fileexists") ? true : new object?[] { 1, 2 };
        }
    }

    private Context _context = null!;

    [SetUp]
    public void SetUp() => _context = new Context();

    /// <summary>
    /// Evaluate an expression. A float comes back as a plain float: the digit count of RrfFloat is checked by FakeExpressionEvaluatorDiffTests
    /// </summary>
    private object? Evaluate(string expression) => WithoutDigits(new FakeExpressionEvaluator(_context).Evaluate(expression));

    private static object? WithoutDigits(object? value) => value switch
    {
        RrfFloat f => f.Value,
        object?[] array => array.Select(WithoutDigits).ToArray(),
        _ => value
    };

    private void AssertResult(string expression, object? expected) => AssertValue(Evaluate(expression), expected, expression);

    private void AssertError(string expression, string message) =>
        Assert.That(() => Evaluate(expression), Throws.TypeOf<FakeExpressionException>().With.Message.EqualTo(message), expression);

    private void AssertGap(string expression) =>
        Assert.That(() => Evaluate(expression), Throws.TypeOf<FakeExpressionException>().With.Message.StartsWith(FakeExpressionContext.GapPrefix), expression);

    /// <summary>
    /// Check a value including its type, the type is part of RRF's semantics (e.g. 6 / 3 is a float)
    /// </summary>
    private static void AssertValue(object? actual, object? expected, string what)
    {
        if (expected is object?[] expectedArray)
        {
            Assert.That(actual, Is.InstanceOf<object?[]>(), what);
            object?[] actualArray = (object?[])actual!;
            Assert.That(actualArray, Has.Length.EqualTo(expectedArray.Length), what);
            for (int i = 0; i < expectedArray.Length; i++)
            {
                AssertValue(actualArray[i], expectedArray[i], $"{what} [{i}]");
            }
            return;
        }
        Assert.That(actual?.GetType(), Is.EqualTo(expected?.GetType()), $"type of {what}");
        Assert.That(actual, Is.EqualTo(expected), what);
    }

    #region Literals
    // ParseNumber (:1673-1693) with NumericConverter::Accumulate, FitsInInt32 and FitsInUint32 (RRFLibraries src/General/NumericConverter.cpp:29-298):
    // an integer is an int if it fits, else a uint if it fits, else a float; hex and binary literals (wiki :300)
    [TestCase("0", 0)]
    [TestCase("42", 42)]
    [TestCase("007", 7)]
    [TestCase("2147483647", 2147483647)]
    [TestCase("2147483648", 2147483648U)]
    [TestCase("4294967295", 4294967295U)]
    [TestCase("4294967296", 4294967296F)]
    [TestCase("0x1F", 31)]
    [TestCase("0XfF", 255)]
    [TestCase("0b101", 5)]
    [TestCase("0B11", 3)]
    [TestCase("0x55555555", 0x55555555)]
    [TestCase("0xAAAAAAAA", 0xAAAAAAAAU)]
    [TestCase("0x", 0)]
    [TestCase("1.5", 1.5F)]
    [TestCase("1.", 1F)]
    [TestCase("1e3", 1000F)]
    [TestCase("1.5E-1", 0.15F)]
    [TestCase("2e+1", 20F)]
    [TestCase("0e5", 0F)]
    public void Numbers(string expression, object expected) => AssertResult(expression, expected);

    // ParseNumber fails only on an exponent without digits (:1676-1679); a leading '.' is no expression (:290-304); a hex or binary
    // literal stops at the first character that is not a digit of its base
    [TestCase("1e", "expected exponent digits")]
    [TestCase("1e+", "expected exponent digits")]
    [TestCase(".5", "expected an expression")]
    [TestCase("0b2", "unexpected characters after expression")]
    [TestCase("1.2.3", "unexpected characters after expression")]
    public void NumberErrors(string expression, string message) => AssertError(expression, message);

    // ParseQuotedString (:2552-2593): "" is a double quote, '' a single quote and 'X a lower case letter; ParseCharacter (:2595-2605); wiki :302-306
    [TestCase("\"abc\"", "abc")]
    [TestCase("\"\"", "")]
    [TestCase("\"a\"\"b\"", "a\"b")]
    [TestCase("\"It''s\"", "It's")]
    [TestCase("\"'A'B\"", "ab")]
    [TestCase("\"a'1\"", "a'1")]
    [TestCase("'x'", 'x')]
    [TestCase("' '", ' ')]
    public void StringsAndCharacters(string expression, object expected) => AssertResult(expression, expected);

    [TestCase("'xy'", "expected \"'\"")]
    [TestCase("\"abc", "control character in string")]
    [TestCase("\"a\tb\"", "control character in string")]
    public void StringErrors(string expression, string message) => AssertError(expression, message);

    [Test]
    public void StringLength()
    {
        // A string literal holds at most MaxStringExpressionLength characters (:2586-2591, Configuration.h:165)
        AssertResult($"\"{new string('a', 256)}\"", new string('a', 256));
        AssertError($"\"{new string('a', 257)}\"", "string too long");
    }
    #endregion

    #region Operators
    // Unary operators (:206-288) and ApplyLengthOperator (:1620-1662). Unary + converts a uint (an enumeration) to an int, unary - takes
    // only int and float
    [TestCase("-5", -5)]
    [TestCase("-var.f", -2.5F)]
    [TestCase("+5", 5)]
    [TestCase("+1.5", 1.5F)]
    [TestCase("+var.u", -1294967296)]
    [TestCase("+4294967295", -1)]
    [TestCase("!false", true)]
    [TestCase("!!true", true)]
    [TestCase("#var.a", 3)]
    [TestCase("#\"abcd\"", 4)]
    [TestCase("#(var.a)", 3)]
    [TestCase("# var.s", 3)]
    [TestCase("#{1, 2}", 2)]
    [TestCase("#var.e", 0)]
    [TestCase("3 * -2", -6)]
    public void UnaryOperators(string expression, object expected) => AssertResult(expression, expected);

    [TestCase("-\"a\"", "expected numeric value after '-'")]
    [TestCase("-var.u", "expected numeric value after '-'")]
    [TestCase("-2147483648", "expected numeric value after '-'")]
    [TestCase("-true", "expected numeric value after '-'")]
    [TestCase("+true", "expected numeric or enumeration value after '+'")]
    [TestCase("+\"1\"", "expected numeric or enumeration value after '+'")]
    [TestCase("!1", "expected Boolean operand")]
    [TestCase("#5", "operand of # is not an array or string")]
    [TestCase("#'c'", "operand of # is not an array or string")]
    [TestCase("#var.i", "operand of # is not an array or string")]
    [TestCase("-", "expected an expression")]
    public void UnaryOperatorErrors(string expression, string message) => AssertError(expression, message);

    // + - * on balanced numeric types, / always gives a float (:500-597, BalanceNumericTypes :1022-1051, wiki :411-440)
    [TestCase("10 - 2 - 3", 5)]
    [TestCase("2 + 3 * 4 / 2", 8F)]
    [TestCase("7 / 2", 3.5F)]
    [TestCase("6 / 3", 2F)]
    [TestCase("1 / 0", float.PositiveInfinity)]
    [TestCase("var.i * 1.5", 7.5F)]
    [TestCase("var.u * 2", 6E9F)]
    [TestCase("var.u - var.u", 0F)]
    [TestCase("2147483647 + 1", int.MinValue)]
    [TestCase("1 +\t2", 3)]
    public void Arithmetic(string expression, object expected) => AssertResult(expression, expected);

    // Only space and tab are white space (SkipWhiteSpace, :2614-2622)
    [TestCase("1 + \"a\"", "expected numeric operands")]
    [TestCase("true * 2", "expected numeric operands")]
    [TestCase("null + 1", "expected numeric operands")]
    [TestCase("\"a\" / 2", "expected numeric operand")]
    [TestCase("1 +", "expected an expression")]
    [TestCase("1 +\n2", "expected an expression")]
    [TestCase("1 2", "unexpected characters after expression")]
    public void ArithmeticErrors(string expression, string message) => AssertError(expression, message);

    // Comparisons (:600-726) after BalanceTypes (:1408-1459): uint becomes float, a char is compared with a string as a string, null equals
    // only null (wiki :431)
    [TestCase("1 < 2", true)]
    [TestCase("2 <= 2", true)]
    [TestCase("3 > 2.5", true)]
    [TestCase("2 >= 3", false)]
    [TestCase("true > false", true)]
    [TestCase("false < true", true)]
    [TestCase("true < true", false)]
    [TestCase("var.u > 1", true)]
    [TestCase("var.u == 3000000000", true)]
    [TestCase("1 == 1.0", true)]
    [TestCase("var.i != 5", false)]
    [TestCase("\"a\" == \"a\"", true)]
    [TestCase("\"a\" = \"b\"", false)]
    [TestCase("var.c == 'x'", true)]
    [TestCase("'x' == \"x\"", true)]
    [TestCase("\"x\" != 'x'", false)]
    [TestCase("null == null", true)]
    [TestCase("var.n = null", true)]
    [TestCase("1 == null", false)]
    [TestCase("null != 0", true)]
    [TestCase("move.axes[0].homed == true", true)]
    public void Comparisons(string expression, bool expected) => AssertResult(expression, expected);

    [TestCase("\"a\" < \"b\"", "expected numeric or Boolean operands to comparison operator")]
    [TestCase("'a' > 'b'", "expected numeric or Boolean operands to comparison operator")]
    [TestCase("1 = \"1\"", "cannot convert operands to same type")]
    [TestCase("true = 1", "cannot convert operands to same type")]
    [TestCase("move.axes[0] == move.axes[1]", "cannot compare objects")]
    [TestCase("var.a == var.a", "unexpected operand type to equality operator")]
    [TestCase("1 ! 2", "expected '='")]
    public void ComparisonErrors(string expression, string message) => AssertError(expression, message);

    // && || and ?: evaluate only the operand they need (:455-498); the third operand of ?: may be another conditional
    [TestCase("true && false", false)]
    [TestCase("true & true", true)]
    [TestCase("false || true", true)]
    [TestCase("false | false", false)]
    [TestCase("false && var.missing", false)]
    [TestCase("true || var.missing", true)]
    [TestCase("false && 1", false)]
    [TestCase("1 < 2 && 2 < 3", true)]
    [TestCase("!true || true", true)]
    public void LogicalOperators(string expression, bool expected) => AssertResult(expression, expected);

    [TestCase("true ? 1 : var.missing", 1)]
    [TestCase("false ? var.missing : 2", 2)]
    [TestCase("true ? 1 : 2 ? 3 : 4", 1)]
    [TestCase("false ? 1 : true ? 3 : 4", 3)]
    public void ConditionalOperator(string expression, int expected) => AssertResult(expression, expected);

    [TestCase("1 && true", "expected Boolean operand")]
    [TestCase("true && 1", "expected Boolean operand")]
    [TestCase("1 ? 2 : 3", "expected Boolean operand")]
    [TestCase("true ? 1", "expected ':'")]
    public void LogicalOperatorErrors(string expression, string message) => AssertError(expression, message);

    // ^ concatenates two arrays, anything else is converted with AppendAsString (Concat :740-833, ObjectModel.cpp:29-200): array elements
    // are quoted, objects are {object}, floats use GetFloatFormatString (RepRapFirmware.cpp:168-204) with their digit count. 0.05 has 2 digits,
    // so it is printed with %.2g, which RRFLibraries' printf turns into %.3f (SafeVsnprintf.cpp:480-488)
    [TestCase("\"a\" ^ 1", "a1")]
    [TestCase("1 ^ 2", "12")]
    [TestCase("2.5 ^ \"\"", "2.5")]
    [TestCase("\"\" ^ 0.05", "0.050")]
    [TestCase("\"\" ^ (1 / 3)", "0.3333333")]
    [TestCase("true ^ null", "truenull")]
    [TestCase("var.c ^ var.s", "xabc")]
    [TestCase("var.u ^ \"\"", "3000000000")]
    [TestCase("\"v\" ^ var.a", "v[1,2,3]")]
    [TestCase("\"\" ^ var.strs", "[\"a\",'b']")]
    [TestCase("\"\" ^ {1.5, null, true}", "[1.5,null,true]")]
    [TestCase("\"\" ^ move.axes[0]", "{object}")]
    public void Concatenation(string expression, string expected) => AssertResult(expression, expected);

    [Test]
    public void ArrayConcatenation()
    {
        AssertResult("var.a ^ {4, 5}", new object?[] { 1, 2, 3, 4, 5 });
        AssertResult("[] ^ []", Array.Empty<object?>());

        // ArrayHandle::Allocate refuses more than 255 elements (src/Platform/ArrayHandle.cpp:22-31)
        AssertResult("#(vector(200, 0) ^ vector(55, 0))", 255);
        AssertError("vector(200, 0) ^ vector(56, 0)", "Array too large");
    }

    [Test]
    public void ConcatenationIsTruncated()
    {
        // The result is built in a String<MaxStringExpressionLength> (:828-832), which drops what does not fit
        object? result = Evaluate($"\"{new string('a', 200)}\" ^ \"{new string('b', 100)}\"");
        Assert.That(result, Is.EqualTo(new string('a', 200) + new string('b', 56)));
    }
    #endregion

    #region Arrays and indices
    // ParseExpectKet (:98-141): ( ) holds a simple expression, [ ] an array that may be empty, { } a simple expression or an array of two
    // or more elements or one element with a trailing comma; ParseGeneralArray (:981-1020); wiki :378-409
    [Test]
    public void ArrayLiterals()
    {
        AssertResult("{1, 2}", new object?[] { 1, 2 });
        AssertResult("{1,}", new object?[] { 1 });
        AssertResult("{1}", 1);
        AssertResult("(1)", 1);
        AssertResult("[1]", new object?[] { 1 });
        AssertResult("[]", Array.Empty<object?>());
        AssertResult("[1, 2,]", new object?[] { 1, 2 });
        AssertResult("{ 1 , \"a\" , 'c' , null , {2, 3} }", new object?[] { 1, "a", 'c', null, new object?[] { 2, 3 } });
        AssertResult("{" + string.Join(",", Enumerable.Repeat("0", 40)) + "}", Enumerable.Repeat<object?>(0, 40).ToArray());
        AssertError("{" + string.Join(",", Enumerable.Repeat("0", 41)) + "}", "too many array elements");
    }

    // Index expressions after an operand that is not an identifier (:307-402)
    [Test]
    public void IndexedOperands()
    {
        AssertResult("{1, 2}[1]", 2);
        AssertResult("[[1, 2], [3]][0][1]", 2);
        AssertResult("\"abc\"[1]", 'b');
        AssertResult("(var.s)[0]", 'a');
        AssertResult("take(var.a, 2)[1]", 2);
    }

    [TestCase("{1, 2}[2]", "array index out of bounds")]
    [TestCase("\"abc\"[3]", "array index out of bounds")]
    [TestCase("{1, 2}[-1]", "expected non-negative integer")]
    [TestCase("{1, 2}[1.0]", "expected non-negative integer")]
    [TestCase("5[0]", "left operand of [ ] is not an array or string")]
    [TestCase("{1, 2}[0", "expected ']'")]
    [TestCase("{1, 2", "expected '}'")]
    [TestCase("[1", "expected ']'")]
    [TestCase("(1", "expected ')'")]
    [TestCase("(1, 2)", "expected ')'")]
    [TestCase("{}", "expected an expression")]
    public void ArrayErrors(string expression, string message) => AssertError(expression, message);
    #endregion

    #region Identifiers
    // ParseIdentifierExpression reads index expressions into the identifier (:1743-1793), white space ends an identifier only before
    // another identifier character; variables and parameters (:2371-2413) with GetVariableValue (:2447-2548)
    [TestCase("var.a[0]", 1)]
    [TestCase("var.a[1+1]", 3)]
    [TestCase("var.a [1]", 2)]
    [TestCase("var .i", 5)]
    [TestCase("var.nested[1][0]", 3)]
    [TestCase("#var.nested[0]", 2)]
    [TestCase("global.g", 7)]
    [TestCase("global.list[1]", 2)]
    [TestCase("#global.list", 2)]
    [TestCase("param.S", 10)]
    [TestCase("job.file.customInfo.material", "PLA")]
    public void Variables(string expression, object expected) => AssertResult(expression, expected);

    [Test]
    public void NullVariable() => Assert.That(Evaluate("var.n"), Is.Null);

    [TestCase("var.zz", "unknown variable 'zz'")]
    [TestCase("global.zz", "unknown variable 'zz'")]
    [TestCase("param.X", "unknown parameter 'X'")]
    [TestCase("var.zz[0]", "unknown variable 'zz'")]
    [TestCase("var.a[3]", "array index out of bounds")]
    [TestCase("var.a[-1]", "array index out of bounds")]
    [TestCase("var.a[1.5]", "expected integer expression")]
    [TestCase("var.a[0", "expected ']'")]
    [TestCase("var.s[0]", "Cannot index into variable or parameter 's' of non-array type")]
    [TestCase("var.a[0][0]", "Cannot index into variable or parameter 'a' of non-array type")]
    [TestCase("var.a[0].x", "Error indexing into nested arrays")]
    [TestCase("var.nested[0][0][0][0][0][0]", "Too many indices")]
    [TestCase("var.i b", "unexpected characters after expression")]
    public void VariableErrors(string expression, string message) => AssertError(expression, message);

    [Test]
    public void IdentifierLength()
    {
        // The identifier is collected in a String<MaxVariableNameLength> (:1740, :1771-1774, Configuration.h:144)
        AssertError("var." + new string('x', 116), $"unknown variable '{new string('x', 116)}'");
        AssertError("var." + new string('x', 117), "variable name too long");
    }

    [Test]
    public void ObjectInVariableIsAGap() => AssertGap("var.objs[0].k");

    // Object model values (:2423-2425, GetObjectValueUsingTableNumber and GetObjectValue, ObjectModel.cpp:1294-1642). RRF 3.7 gives null
    // for a path that goes on after a null value (ObjectModel.cpp:1612-1619, wiki :313); strings can be indexed (:1555-1611)
    [TestCase("state.status", "idle")]
    [TestCase("move.axes[1].letter", 'Y')]
    [TestCase("#move.axes", 2)]
    [TestCase("heat.heaters[0].current", 25.5F)]
    [TestCase("state.status[1]", 'd')]
    [TestCase("#state.status", 4)]
    public void ObjectModelValues(string expression, object expected) => AssertResult(expression, expected);

    [TestCase("state.nothing")]
    [TestCase("boards[0].name")]
    public void ObjectModelNull(string expression) => Assert.That(Evaluate(expression), Is.Null);

    // The message names the rest of the selector from the unknown key up to the next index (ObjectModel.cpp:1294-1301, :1334-1341)
    [TestCase("state.missing", "unknown value 'missing'")]
    [TestCase("foo.bar", "unknown value 'foo.bar'")]
    [TestCase("move.axes[0].foo[1]", "unknown value 'foo'")]
    [TestCase("move.axes[5].letter", "array index out of bounds")]
    [TestCase("state.status[9]", "array index out of bounds")]
    [TestCase("move.axes.letter", "missing array index")]
    [TestCase("state.status.x", "'.' operator applied to primitive type")]
    [TestCase("state.upTime[0]", "object is not an array")]
    [TestCase("state.status[0][0]", "object is not an array")]
    [TestCase("state[0]", "object is not an array")]
    [TestCase("#state.upTime", "object is not an array")]
    [TestCase("#state", "object is not an array")]
    public void ObjectModelErrors(string expression, string message) => AssertError(expression, message);

    // exists() (:1919-1929): true for var and param (:2415-2421), for existing variables (GetVariableValue) and for object model values that
    // are not null (ObjectModel.cpp:1346-1351); exists(#x) asks whether x can be counted; indices out of range give false (wiki :465)
    [TestCase("exists(var)")]
    [TestCase("exists(param)")]
    [TestCase("exists(global)")]
    [TestCase("exists( var.i )")]
    [TestCase("exists(var.n)")]
    [TestCase("exists(global.g)")]
    [TestCase("exists(param.S)")]
    [TestCase("exists(var.a[2])")]
    [TestCase("exists(var.nested[1][1])")]
    [TestCase("exists(#var.a)")]
    [TestCase("exists(#var.s)")]
    [TestCase("exists(#var.nested[0])")]
    [TestCase("exists(state.status)")]
    [TestCase("exists(move.axes[1].letter)")]
    [TestCase("exists(#move.axes)")]
    [TestCase("exists(state.status[3])")]
    public void ExistsIsTrue(string expression) => AssertResult(expression, true);

    [TestCase("exists(var.zz)")]
    [TestCase("exists(param.X)")]
    [TestCase("exists(global.zz)")]
    [TestCase("exists(var.a[3])")]
    [TestCase("exists(var.zz[0])")]
    [TestCase("exists(var.s[0])")]
    [TestCase("exists(var.i[0])")]
    [TestCase("exists(var.a[0][0])")]
    [TestCase("exists(#var.i)")]
    [TestCase("exists(state.nothing)")]
    [TestCase("exists(state.missing)")]
    [TestCase("exists(move.axes[5])")]
    [TestCase("exists(move.axes[5].letter)")]
    [TestCase("exists(boards[0].name)")]
    [TestCase("exists(state.status[9])")]
    [TestCase("exists(state.upTime[0])")]
    [TestCase("exists(#state.upTime)")]
    public void ExistsIsFalse(string expression) => AssertResult(expression, false);

    [TestCase("exists(true)", "invalid 'exists' expression")]
    [TestCase("exists(pi)", "invalid 'exists' expression")]
    [TestCase("exists(max(1, 2))", "invalid 'exists' expression")]
    [TestCase("exists(1)", "expected an identifier")]
    [TestCase("exists(var.i", "expected ')'")]
    [TestCase("exists(move.axes.letter)", "missing array index")]
    [TestCase("exists(state.status.x)", "'.' operator applied to primitive type")]
    public void ExistsErrors(string expression, string message) => AssertError(expression, message);

    // Named constants (:1795-1905); result, line, iterations and input come from the channel (see FakeChannelExpressionContext)
    [Test]
    public void NamedConstants()
    {
        AssertResult("true", true);
        AssertResult("false", false);
        Assert.That(Evaluate("null"), Is.Null);
        AssertResult("pi", MathF.PI);
        AssertResult("result", 1);
        AssertResult("line", 12);
        AssertError("#pi", "operand of # is not an array or string");
        AssertError("true2", "unknown value 'true2'");
        AssertGap("input");
        AssertGap("iterations");
    }
    #endregion

    #region Functions
    // Function names are a NamedEnum (:83, :1913-1920), unknown names are refused
    [TestCase("foo(1)", "unknown function")]
    [TestCase("Max(1, 2)", "unknown function")]
    [TestCase("max(1, 2", "expected ')'")]
    [TestCase("abs(1, 2)", "expected ')'")]
    [TestCase("atan2(1)", "expected ','")]
    public void FunctionErrors(string expression, string message) => AssertError(expression, message);

    // abs, the float functions, floor/ceil/round with an int result if it fits (rintf rounds half to even), mod with an int result 0 for
    // a divisor 0 (:1937-2067); wiki :447-485
    [TestCase("abs(-3)", 3)]
    [TestCase("abs(-2.5)", 2.5F)]
    [TestCase("sin(0)", 0F)]
    [TestCase("cos(0)", 1F)]
    [TestCase("sqrt(4)", 2F)]
    [TestCase("square(3)", 9F)]
    [TestCase("exp(0)", 1F)]
    [TestCase("log(1)", 0F)]
    [TestCase("isnan(var.nan)", true)]
    [TestCase("isnan(1)", false)]
    [TestCase("floor(2.7)", 2)]
    [TestCase("ceil(2.1)", 3)]
    [TestCase("round(2.5)", 2)]
    [TestCase("round(3.5)", 4)]
    [TestCase("round(-2.5)", -2)]
    [TestCase("floor(-0.5)", -1)]
    [TestCase("floor(3)", 3)]
    [TestCase("floor(3e9)", 3E9F)]
    [TestCase("mod(7, 3)", 1)]
    [TestCase("mod(-7, 3)", -1)]
    [TestCase("mod(7, 0)", 0)]
    [TestCase("mod(7.5, 2)", 1.5F)]
    [TestCase("mod(7, 2.5)", 2F)]
    public void NumericFunctions(string expression, object expected) => AssertResult(expression, expected);

    [Test]
    public void TrigonometricFunctions()
    {
        Assert.That(Evaluate("atan2(1, 1)"), Is.EqualTo(MathF.PI / 4).Within(1E-6));
        Assert.That(Evaluate("degrees(pi)"), Is.EqualTo(180F).Within(1E-4));
        Assert.That(Evaluate("radians(180)"), Is.EqualTo(MathF.PI).Within(1E-6));
        Assert.That(Evaluate("asin(1)"), Is.EqualTo(MathF.PI / 2).Within(1E-6));
        Assert.That(Evaluate("acos(1)"), Is.EqualTo(0F).Within(1E-6));
        Assert.That(Evaluate("atan(0)"), Is.EqualTo(0F));
        Assert.That(Evaluate("tan(0)"), Is.EqualTo(0F));
    }

    [TestCase("abs(\"a\")", "expected numeric operand")]
    [TestCase("sin(\"a\")", "expected numeric operand")]
    [TestCase("round(true)", "expected numeric operand")]
    [TestCase("mod(\"a\", 2)", "expected numeric operands")]
    public void NumericFunctionErrors(string expression, string message) => AssertError(expression, message);

    // min and max balance their operands (:2069-2118, EvaluateMinOrMax :1054-1066); with one argument it must be an array, which may hold
    // any value if it has one element; the float versions return NaN in either position (RRFLibraries src/General/SimpleMath.h:28-38, wiki :473-474)
    [TestCase("max(1, 2)", 2)]
    [TestCase("max(1, 2.5)", 2.5F)]
    [TestCase("max(3, 1, 2)", 3)]
    [TestCase("min(3, 1, 2)", 1)]
    [TestCase("max(1, 3000000000)", 3E9F)]
    [TestCase("max(var.a)", 3)]
    [TestCase("min({4, 2.5})", 2.5F)]
    [TestCase("max({7,})", 7)]
    [TestCase("max({\"a\",})", "a")]
    [TestCase("isnan(max(1.0, var.nan))", true)]
    [TestCase("isnan(max(var.nan, 1.0))", true)]
    [TestCase("isnan(min(1.0, var.nan))", true)]
    [TestCase("isnan(min(var.nan, 1.0))", true)]
    public void MinAndMax(string expression, object expected) => AssertResult(expression, expected);

    [TestCase("max(1)", "operand is not an array")]
    [TestCase("max(var.e)", "array has no elements")]
    [TestCase("max(1, \"a\")", "expected numeric operands")]
    [TestCase("max({1, \"a\"})", "expected numeric operands")]
    public void MinAndMaxErrors(string expression, string message) => AssertError(expression, message);

    // pow gives an int if both operands are int, the exponent is not negative and the result fits (:2281-2303)
    [TestCase("pow(2, 10)", 1024)]
    [TestCase("pow(-2, 3)", -8)]
    [TestCase("pow(2, -1)", 0.5F)]
    [TestCase("pow(2.0, 2)", 4F)]
    [TestCase("pow(2, 31)", 2147483648F)]
    public void Power(string expression, object expected) => AssertResult(expression, expected);

    // vector shares the element value (:2239-2267), arrays are limited to 255 elements (src/Platform/ArrayHandle.cpp:22-31)
    [Test]
    public void Vector()
    {
        AssertResult("vector(3, 0)", new object?[] { 0, 0, 0 });
        AssertResult("vector(0, 1)", Array.Empty<object?>());
        AssertResult("vector(2, [1])", new object?[] { new object?[] { 1 }, new object?[] { 1 } });
        AssertResult("#vector(255, 0)", 255);
        AssertError("vector(256, 0)", "Array too large");
        AssertError("vector(-1, 0)", "expected non-negative integer");
        AssertError("vector(1.5, 0)", "expected non-negative integer");
        AssertError("vector(3)", "expected ','");
    }

    // take, drop (:2305-2323, EvaluateTake :1068-1129, EvaluateDrop :1131-1207) and find (:2325-2351, SetFindResult :1701-1726)
    [Test]
    public void TakeDropAndFind()
    {
        AssertResult("take(var.a, 2)", new object?[] { 1, 2 });
        AssertResult("take(var.a, 5)", new object?[] { 1, 2, 3 });
        AssertResult("drop(var.a, 1)", new object?[] { 2, 3 });
        AssertResult("drop(var.a, 5)", Array.Empty<object?>());
        AssertResult("take(\"abcdef\", 3)", "abc");
        AssertResult("drop(\"abc\", 1)", "bc");
        AssertResult("find(\"abcabc\", \"ca\")", 2);
        AssertResult("find(\"abc\", 'c')", 2);
        AssertResult("find(\"abc\", \"x\")", -1);
        AssertError("take(5, 1)", "first operand of function is not an array or string");
        AssertError("take(var.a, -1)", "expected non-negative integer");
        AssertError("find(\"abc\", 1)", "incompatible operand types");
        AssertError("find(var.a, 1)", "first operand of function is not a string");
    }

    // random (:2120-2137) draws from the context's generator, which a test can seed (wiki :478, :487-489)
    [Test]
    public void Random()
    {
        AssertResult("random(1)", 0);
        Context first = new() { Random = new Random(42) }, second = new() { Random = new Random(42) };
        int[] firstValues = [.. Enumerable.Range(0, 10).Select(_ => (int)new FakeExpressionEvaluator(first).Evaluate("random(1000)")!)];
        int[] secondValues = [.. Enumerable.Range(0, 10).Select(_ => (int)new FakeExpressionEvaluator(second).Evaluate("random(1000)")!)];
        Assert.That(firstValues, Is.EqualTo(secondValues));
        Assert.That(firstValues, Is.All.InRange(0, 999));
        Assert.That(Evaluate("random(3000000000)"), Is.TypeOf<int>());
        AssertError("random(0)", "expected positive integer");
        AssertError("random(-1)", "expected positive integer");
        AssertError("random(1.5)", "expected positive integer");
    }

    [Test]
    public void DateTimeIsAGap() => AssertGap("datetime(0)");

    // fileexists converts its operand to a string (:2177-2197), fileread checks its operands before it reads (:2199-2237, ReadArrayFromFile
    // :1212-1217). In SBC mode DSF calls both itself (DSF Codes/Meta/Functions.cs:27-29), so the fake leaves them to the context
    [Test]
    public void FileFunctions()
    {
        SbcFunctionContext context = new();
        _context = context;
        AssertResult("fileexists(\"0:/sys/config.g\")", true);
        AssertResult("fileexists(12)", true);
        AssertResult("fileread(\"a.csv\", 1, 3, ',')", new object?[] { 1, 2 });
        Assert.That(context.Calls.Select(call => call.name), Is.EqualTo(new[] { "fileexists", "fileexists", "fileread" }));
        Assert.That(context.Calls[0].arguments, Is.EqualTo(new object?[] { "0:/sys/config.g" }));
        Assert.That(context.Calls[1].arguments, Is.EqualTo(new object?[] { "12" }));
        Assert.That(context.Calls[2].arguments, Is.EqualTo(new object?[] { "a.csv", 1, 3, ',' }));

        AssertError("fileread(1, 0, 3, ',')", "expected string operand");
        AssertError("fileread(\"a\", -1, 3, ',')", "expected non-negative integer");
        AssertError("fileread(\"a\", 0, 1.5, ',')", "expected non-negative integer");
        AssertError("fileread(\"a\", 0, 3, \",\")", "expected character operand");
        AssertError("fileread(\"a\", 0, 41, ',')", "fileRead function: too many elements requested");
        Assert.That(context.Calls, Has.Count.EqualTo(3));

        _context = new Context();
        AssertGap("fileexists(\"0:/sys/config.g\")");
        AssertGap("fileread(\"a.csv\", 0, 3, ',')");
    }
    #endregion

    #region Parsing without evaluation
    // RRF parses the operands that it does not need with evaluate = false: identifiers are not looked up (:2371-2372), but the syntax is
    // checked, named constants are still read (:1795-1905) and find() still checks its operand types (SetFindResult :1701-1726)
    [Test]
    public void ParseWithoutEvaluation()
    {
        FakeExpressionEvaluator evaluator = new(_context);
        Assert.That(() => evaluator.Parse("false && var.missing[1].x"), Throws.Nothing);
        Assert.That(() => evaluator.Parse("var.zz + state.missing"), Throws.Nothing);
        Assert.That(() => evaluator.Parse("foo(1)"), Throws.TypeOf<FakeExpressionException>().With.Message.EqualTo("unknown function"));
        Assert.That(() => evaluator.Parse("1 +"), Throws.TypeOf<FakeExpressionException>().With.Message.EqualTo("expected an expression"));
        Assert.That(() => evaluator.Parse("1 2"), Throws.TypeOf<FakeExpressionException>().With.Message.EqualTo("unexpected characters after expression"));

        AssertError("false && find(\"abc\", take(var.s, 1)) == 0", "incompatible operand types");
        AssertGap("true || iterations > 0");
    }

    [Test]
    public void TextAfterTheExpression()
    {
        // EvaluateExpression checks for extra characters (SbcInterface.cpp:816-818), SetVariable does not (SbcInterface.cpp:1157-1158)
        AssertError("1 2", "unexpected characters after expression");
        Assert.That(new FakeExpressionEvaluator(_context).Evaluate("1 2", false), Is.EqualTo(1));
    }
    #endregion

    #region Variables
    // Index expressions of a SetVariable request (SbcInterface.cpp:1086-1127)
    [Test]
    public void VariableIndices()
    {
        FakeExpressionEvaluator evaluator = new(_context);
        Assert.That(evaluator.ParseVariableIndices("var.x[1]", out string name), Is.EqualTo(new uint[] { 1 }));
        Assert.That(name, Is.EqualTo("x"));
        Assert.That(evaluator.ParseVariableIndices("global.y[var.i][0]", out name), Is.EqualTo(new uint[] { 5, 0 }));
        Assert.That(name, Is.EqualTo("y"));
        Assert.That(evaluator.ParseVariableIndices("var.x", out name), Is.Empty);
        Assert.That(name, Is.EqualTo("x"));

        Assert.That(() => evaluator.ParseVariableIndices("var.x[-1]", out _), Throws.TypeOf<FakeExpressionException>().With.Message.EqualTo("expected non-negative integer"));
        Assert.That(() => evaluator.ParseVariableIndices("var.x[1", out _), Throws.TypeOf<FakeExpressionException>().With.Message.EqualTo("missing ']' in 'var.x[1'"));
        Assert.That(() => evaluator.ParseVariableIndices("var.x[1 2]", out _), Throws.TypeOf<FakeExpressionException>().With.Message.EqualTo("missing ']' in 'var.x[1 2]'"));
        Assert.That(() => evaluator.ParseVariableIndices("var.x[0][0][0][0][0][0]", out _),
            Throws.TypeOf<FakeExpressionException>().With.Message.EqualTo("too many array indices in 'var.x[0][0][0][0][0][0]'"));
    }

    // Variable::Assign/AssignIndexed and MakeStorable (src/ObjectModel/Variable.cpp:62-131), ArrayHandle::InternalAssignIndexed with
    // MakeUnique (src/Platform/ArrayHandle.cpp:72-99): the arrays on the path are copied, so arrays that share elements stay apart
    [Test]
    public void AssignIndexed()
    {
        object?[] array = [1, 2, 3];
        AssertValue(FakeExpressionEvaluator.AssignIndexed(array, 9, [1]), new object?[] { 1, 9, 3 }, "assigned");
        AssertValue(array, new object?[] { 1, 2, 3 }, "original");

        object? vector = Evaluate("vector(2, vector(2, 0))");
        AssertValue(FakeExpressionEvaluator.AssignIndexed(vector, 1, [0, 0]), new object?[] { new object?[] { 1, 0 }, new object?[] { 0, 0 } }, "nested");
        AssertValue(vector, new object?[] { new object?[] { 0, 0 }, new object?[] { 0, 0 } }, "original vector");

        Dictionary<string, object?> obj = [];
        Assert.That(() => FakeExpressionEvaluator.AssignIndexed(5, 1, [0]), Throws.TypeOf<FakeExpressionException>().With.Message.EqualTo("Expected an array expression"));
        Assert.That(() => FakeExpressionEvaluator.AssignIndexed(array, 1, [3]), Throws.TypeOf<FakeExpressionException>().With.Message.EqualTo("array index out of bounds"));
        Assert.That(() => FakeExpressionEvaluator.AssignIndexed(array, 1, [0, 0]), Throws.TypeOf<FakeExpressionException>().With.Message.EqualTo("attempt to index into a non-array"));
        Assert.That(() => FakeExpressionEvaluator.AssignIndexed(array, obj, [0]),
            Throws.TypeOf<FakeExpressionException>().With.Message.EqualTo("Cannot assign a value of type 'object' to a variable"));
        Assert.That(() => FakeExpressionEvaluator.CheckStorable(new object?[] { 1, obj }),
            Throws.TypeOf<FakeExpressionException>().With.Message.EqualTo("Cannot assign a value of type 'object' to a variable"));
    }

    [Test]
    public void JsonValuesKeepTheirTypes()
    {
        object? value = FakeExpressionEvaluator.FromJson(JsonNode.Parse("{\"i\":1,\"u\":3000000000,\"f\":1.0,\"s\":\"a\",\"b\":true,\"n\":null,\"a\":[1,2.5]}"));
        Dictionary<string, object?> obj = (Dictionary<string, object?>)value!;
        AssertValue(obj["i"], 1, "i");
        AssertValue(obj["u"], 3000000000U, "u");
        AssertValue(obj["f"], 1F, "f");
        AssertValue(obj["s"], "a", "s");
        AssertValue(obj["b"], true, "b");
        AssertValue(obj["n"], null, "n");
        AssertValue(obj["a"], new object?[] { 1, 2.5F }, "a");

        // Values that the fake object model has set (FakeObjectModel.ToNode)
        AssertValue(FakeExpressionEvaluator.FromJson(JsonValue.Create(2F)), 2F, "float");
        AssertValue(FakeExpressionEvaluator.FromJson(JsonValue.Create(3)), 3, "int");
        AssertValue(FakeExpressionEvaluator.FromJson(JsonValue.Create(3000000000U)), 3000000000U, "uint");
        AssertValue(FakeExpressionEvaluator.FromJson(JsonValue.Create(1.5)), 1.5F, "double");
    }

    [Test]
    public void ArraysReachDsfAsJson()
    {
        // RRF sends arrays as JSON (SbcInterface.cpp:819-835), DSF reads the numbers as double and characters as strings (DSF Link/Protocol/Reader.cs)
        AssertValue(FakeExpressionEvaluator.ToSbcResult(new object?[] { 1, 'c', 2.5F, "s", null, new object?[] { 2U } }),
            new object?[] { 1.0, "c", 2.5, "s", null, new object?[] { 2.0 } }, "array");
        AssertValue(FakeExpressionEvaluator.ToSbcResult(5), 5, "scalar");
    }
    #endregion

    #region Fake firmware
    private FakeFirmware _firmware = null!;

    private List<FakePacket> NextPackets()
    {
        for (int i = 0; i < 5; i++)
        {
            _firmware.PerformFullTransfer();
            List<FakePacket> packets = [.. _firmware.GetSentPackets().Where(packet => packet.Transfer == _firmware.TransferCount && packet.Request != Request.CodeBufferUpdate)];
            for (int j = 0; j < _firmware.PacketsToRead; j++)
            {
                _firmware.ReadNextPacket();
            }
            if (packets.Count > 0)
            {
                return packets;
            }
        }
        return [];
    }

    private object? SetVariable(bool create, string varName, string expression, CodeChannel channel = CodeChannel.HTTP)
    {
        Assert.That(_firmware.WriteSetVariable(channel, create, varName, expression, 0), Is.True);
        FakePacket packet = NextPackets().Single();
        Assert.That(packet.Request, Is.EqualTo(Request.VariableResult));
        return packet.Value;
    }

    private object? EvaluateOnFirmware(string expression, CodeChannel channel = CodeChannel.HTTP)
    {
        Assert.That(_firmware.WriteEvaluateExpression(channel, expression, 0), Is.True);
        FakePacket packet = NextPackets().Single();
        Assert.That(packet.Request, Is.EqualTo(Request.EvaluationResult));
        return packet.Value;
    }

    [Test]
    public void FirmwareAssignsArrayElements()
    {
        _firmware = new FakeFirmware();
        _firmware.Connect();

        // The answer carries the value, arrays as DSF reads them from JSON (SbcInterface.cpp:1157-1206)
        AssertValue(SetVariable(true, "var.x", "{1, 2, 3}"), new object?[] { 1.0, 2.0, 3.0 }, "answer");
        AssertValue(SetVariable(false, "var.x[1]", "9"), 9, "answer");
        Assert.That(_firmware.TryGetLocalVariable(CodeChannel.HTTP, "x", out object? local), Is.True);
        AssertValue(local, new object?[] { 1, 9, 3 }, "var.x");

        SetVariable(true, "global.v", "vector(2, vector(2, 0))");
        SetVariable(false, "global.v[1][0]", "5");
        Assert.That(_firmware.ObjectModel.TryGetGlobal("v", out object? global), Is.True);
        AssertValue(global, new object?[] { new object?[] { 0, 0 }, new object?[] { 5, 0 } }, "global.v");

        Assert.That(SetVariable(false, "var.x[3]", "1"), Is.TypeOf<CodeParserException>().With.Message.EqualTo("array index out of bounds"));
        Assert.That(SetVariable(false, "var.x[var.zz]", "1"), Is.TypeOf<CodeParserException>().With.Message.EqualTo("unknown variable 'zz'"));
        Assert.That(SetVariable(false, "var.y[0]", "1"), Is.TypeOf<CodeParserException>().With.Message.EqualTo("unknown variable 'var.y[0]'"));
        Assert.That(SetVariable(true, "var.o", "move"), Is.TypeOf<CodeParserException>().With.Message.EqualTo("Cannot assign a value of type 'object' to a variable"));
    }

    [Test]
    public void FirmwareNamedConstants()
    {
        _firmware = new FakeFirmware();
        _firmware.Connect();

        // result maps the last code result (ExpressionParser.cpp:1847-1878), iterations fails because DSF runs the loops (:1829-1845)
        Assert.That(EvaluateOnFirmware("result"), Is.EqualTo(0));
        Assert.That(_firmware.WriteSetLastCodeResult(CodeChannel.HTTP, CodeResult.Warning, 0), Is.True);
        NextPackets();
        Assert.That(EvaluateOnFirmware("result"), Is.EqualTo(1));
        Assert.That(EvaluateOnFirmware("iterations"), Is.TypeOf<CodeParserException>().With.Message.EqualTo("'iterations' used when not inside a loop"));
        // input is the value of the last M292 that released the channel, null before (:1884-1893, GCodeBuffer.h:397), see FakeFirmwareMessageBoxTests
        Assert.That(EvaluateOnFirmware("input"), Is.Null);
        AssertValue(EvaluateOnFirmware("{1, 'c'}"), new object?[] { 1.0, "c" }, "array");
    }

    [Test]
    public void FirmwareThisInputIsTheChannelOfTheRequest()
    {
        _firmware = new FakeFirmware();
        _firmware.Connect();

        // state.thisInput is the channel of the G-code buffer the expression is parsed for (RepRap.cpp:380), the one of the SBC request for
        // EvaluateExpression and SetVariable (SbcInterface.cpp:788-817, :1038, :1165). chx350-config 1c31da3 indexes a global with it
        // (operating-mode/automatic.g:28-31)
        Assert.That(EvaluateOnFirmware("state.thisInput"), Is.EqualTo((int)CodeChannel.HTTP));
        Assert.That(EvaluateOnFirmware("state.thisInput", CodeChannel.Daemon), Is.EqualTo((int)CodeChannel.Daemon));
        Assert.That(EvaluateOnFirmware("state.thisInput < 15", CodeChannel.USB2), Is.EqualTo(true));

        SetVariable(true, "global.only", "vector(15, false)");
        SetVariable(false, "global.only[state.thisInput]", "state.thisInput == 9", CodeChannel.Daemon);
        Assert.That(_firmware.ObjectModel.TryGetGlobal("only", out object? only), Is.True);
        Assert.That(((object?[])only!).Select((value, index) => (value, index)).Where(entry => entry.value is true).Select(entry => entry.index),
            Is.EqualTo(new[] { (int)CodeChannel.Daemon }));
    }
    #endregion
}
