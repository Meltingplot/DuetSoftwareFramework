using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Error of the fake expression evaluator, the counterpart of RRF's GCodeException
/// </summary>
/// <param name="message">Error message</param>
internal sealed class FakeExpressionException(string message) : Exception(message);

/// <summary>
/// What the expression evaluator needs from the firmware: variables, object model values, the named constants that depend on the
/// channel, and the random numbers. The defaults find nothing and report the gaps of the fake firmware
/// </summary>
internal class FakeExpressionContext
{
    /// <summary>
    /// Prefix of the messages about constructs that the fake firmware does not emulate, so that a test can tell them from RRF errors
    /// </summary>
    public const string GapPrefix = "FakeFirmware: ";

    /// <summary>
    /// Look up a variable or parameter, see GetVariableValue (ExpressionParser.cpp:2447-2548)
    /// </summary>
    /// <param name="kind">"param", "global", "var" or "job.file.customInfo" (ExpressionParser.cpp:2375-2413)</param>
    /// <param name="name">Name without prefix and indices</param>
    /// <param name="value">Value of the variable</param>
    /// <returns>Whether the variable exists</returns>
    public virtual bool TryGetVariable(string kind, string name, out object? value)
    {
        value = null;
        return false;
    }

    /// <summary>
    /// Look up an object model value, see RepRap::GetObjectValueUsingTableNumber (ExpressionParser.cpp:2423-2425)
    /// </summary>
    /// <param name="path">Path with indices, e.g. move.axes[0].letter</param>
    /// <param name="value">Value</param>
    /// <returns>Whether the value exists</returns>
    public virtual bool TryGetObjectModelValue(string path, out object? value)
    {
        value = null;
        return false;
    }

    /// <summary>
    /// Get a named constant that depends on the channel: iterations, line, result or input (ExpressionParser.cpp:1829-1893)
    /// </summary>
    /// <param name="name">Name of the constant</param>
    /// <returns>Value</returns>
    /// <exception cref="FakeExpressionException">The constant is not available</exception>
    public virtual object? GetNamedConstant(string name) => throw new FakeExpressionException($"{GapPrefix}named constant '{name}' is not emulated");

    /// <summary>
    /// Call fileexists() or fileread(). In SBC mode DSF evaluates them and puts the result into the expression before it goes to the
    /// firmware (DSF Codes/Meta/Functions.cs:28-29, Expressions.cs:932-958), so the fake firmware does not emulate them
    /// </summary>
    /// <param name="name">Name of the function</param>
    /// <param name="arguments">Evaluated arguments</param>
    /// <returns>Result</returns>
    /// <exception cref="FakeExpressionException">The function is not available</exception>
    public virtual object? CallSbcFunction(string name, object?[] arguments) =>
        throw new FakeExpressionException($"{GapPrefix}{name}() reached the firmware, but DSF evaluates it in SBC mode (Functions.cs:28-29), so it is not emulated");

    /// <summary>
    /// Random number generator of random(), seeded so that tests are repeatable. RRF uses a hardware random number generator
    /// where the MCU has one (wiki Gcode_meta_commands.md, notes on the random function)
    /// </summary>
    public Random Random { get; init; } = new(0);
}

/// <summary>
/// Evaluator for the meta G-code expressions that reach RepRapFirmware, a port of RRF's ExpressionParser
/// (src/GCodes/GCodeBuffer/ExpressionParser.cpp of the RRF pinned in DSF 3.7.1-rc.1+mp.1, commit 00da63feb). Line numbers below refer to
/// that file unless another file is named.
/// <para>
/// <b>Who evaluates what in SBC mode.</b> Only what DSF passes on reaches the fake firmware (DSF files are under src/DuetControlServer):
/// <list type="bullet">
/// <item>DSF evaluates an if/elif/while/echo/abort expression itself when it consists only of literals, true/false/null/pi, iterations,
/// line, object model fields that the SBC owns and the built-in functions of its port of the parser (Codes/Meta/Expressions.cs:1086-1104,
/// Codes/Meta/Parsing/MetaExpressionParser.cs:839-872 and :916-1040). Variables (var, global, param), result, input and all other object
/// model fields belong to the firmware (MetaExpressionParser.cs:862-865, Expressions.cs:1192-1249), so such an expression goes to the firmware.</item>
/// <item>Before it does, DSF replaces iterations and line by numbers (Expressions.cs:371-374, :715-729, :784-796), object model fields
/// that the SBC owns by their values (:731-757, :964-1000), and calls its own exists() for SBC fields, fileexists() and fileread() and
/// puts the results in (Codes/Meta/Functions.cs:27-29, :45-56, Expressions.cs:931-955). Arrays become {a,b,} literals or vector(0,0),
/// characters 'c', and strings get "" and '' escapes (Expressions.cs:510-639).</item>
/// <item>What remains reaches RRF as an EvaluateExpression request (conditions, echo, abort, M98.1 parameters and triggers:
/// Files/CodeFile.cs:555, Codes/Handlers/KeywordHandler.cs:139 and :166, Codes/Handlers/MCodeHandler.cs:668, Model/SbcTriggerService.cs:220
/// and :293), as the expression of a SetVariable request (var, global and set only get the SBC substitution, KeywordHandler.cs:261 and
/// :279, and set passes the indices of the variable name on, :265; DSF also sends exists(var.x) ? var.x : null when it hides block
/// variables, CodeFile.cs:706), or as a {...} parameter of a G/M/T-code that RRF evaluates when it runs the code
/// (Commands/Generic/Code.cs:246, Expressions.cs:470-480).</item>
/// </list>
/// So the fake firmware needs everything of RRF's ExpressionParser except iterations, line, fileexists() and fileread(). iterations
/// raises the RRF error for use outside a loop (DSF runs the loops), and fileexists()/fileread() raise a gap error
/// (<see cref="FakeExpressionContext.CallSbcFunction"/>).
/// </para>
/// <para>
/// <b>Values</b> are int (Int32), uint (Uint32), float, bool, string, char, null, object?[] (arrays) and Dictionary&lt;string, object?&gt;
/// (object model objects). Values of type double, long or ulong from the object model are treated as float and Uint64.
/// </para>
/// <para>
/// <b>Not emulated</b>, with an error that starts with <see cref="FakeExpressionContext.GapPrefix"/>: datetime() and DateTime values,
/// fileexists()/fileread() (see above) and object model objects stored in variables. The named constant input is the value of the last
/// M292 that released the channel (:1884-1893, FakeGCodesMessageBox.cs), a test answers boxes with
/// <see cref="FakeFirmwareHost.AnswerMessageBoxes"/>. <b>Known differences</b>:
/// floats carry no digit count (ExpressionValue::param), so a float converted to a string gets the fewest decimals (at most 7) that keep its
/// value instead of the count RRF tracks (GetFloatFormatString, RepRapFirmware.cpp:168-204), e.g. "2.0" for 6/3 where RRF prints
/// "2.0000000"; object model arrays are plain arrays, so min()/max() with one object model array argument work where RRF reports
/// "operand is not an array" (:2073-2081); the stack limit "Expression nesting too deep" (:2669-2676) is not checked. Error messages carry
/// the RRF text without a column, like those of SBC evaluation requests (ExpressionParser(gb, text) uses column -1, :93-96)
/// </para>
/// </summary>
internal sealed class FakeExpressionEvaluator
{
    /// <summary>
    /// Binary operators and their priorities (ParseInternal, :188-191)
    /// </summary>
    private const string Operators = "?^&|!=<>+-*/";
    private static readonly int[] Priorities = [1, 2, 3, 3, 4, 4, 4, 4, 5, 5, 6, 6];
    private const int UnaryPriority = 10;

    /// <summary>
    /// Largest array: ArrayHandle::Allocate refuses more elements than fit into one heap block of 2048 bytes (src/Platform/ArrayHandle.cpp:22-31,
    /// Heap.h:20): (2048 - 4) / 8 bytes per ExpressionValue
    /// </summary>
    internal const int MaxArrayElements = 255;

    /// <summary>
    /// Largest array literal, MaxLiteralArrayElements (src/Config/Configuration.h:280)
    /// </summary>
    internal const int MaxLiteralArrayElements = 40;

    /// <summary>
    /// Largest number of elements fileread() returns, MaxFileReadArrayElements (src/Config/Configuration.h:281)
    /// </summary>
    internal const int MaxFileReadArrayElements = 40;

    /// <summary>
    /// Longest string literal and string result, MaxStringExpressionLength (src/Config/Configuration.h:165)
    /// </summary>
    internal const int MaxStringExpressionLength = 256;

    /// <summary>
    /// Largest number of indices of an identifier or an indexed assignment, MaxExpressionArrayIndices (src/Config/Configuration.h:203)
    /// </summary>
    internal const int MaxExpressionArrayIndices = 5;

    /// <summary>
    /// Longest identifier, MaxVariableNameLength (src/Config/Configuration.h:144)
    /// </summary>
    internal const int MaxVariableNameLength = 120;

    /// <summary>
    /// Message of an index that is out of range, ArrayIndexOutOfRangeText (src/GCodes/GCodeException.h:21)
    /// </summary>
    internal const string ArrayIndexOutOfRange = "array index out of bounds";

    private const string InvalidExistsMessage = "invalid 'exists' expression";
    private const string ExpectedNonNegativeIntMessage = "expected non-negative integer";

    /// <summary>
    /// Named constants (NamedConstant, :82; NamedEnum skips the leading underscore of _false etc., RRFLibraries NamedEnum.cpp)
    /// </summary>
    private static readonly HashSet<string> NamedConstants = ["false", "iterations", "line", "null", "pi", "result", "true", "input"];

    /// <summary>
    /// Functions (Function, :83)
    /// </summary>
    private static readonly HashSet<string> Functions =
        ["abs", "acos", "asin", "atan", "atan2", "ceil", "cos", "datetime", "degrees", "drop", "exists", "exp", "fileexists", "fileread", "find",
         "floor", "isnan", "log", "max", "min", "mod", "pow", "radians", "random", "round", "sin", "sqrt", "square", "take", "tan", "vector"];

    private readonly FakeExpressionContext _context;
    private string _text = string.Empty;
    private int _pos, _end;

    /// <summary>
    /// Create an evaluator
    /// </summary>
    /// <param name="context">Firmware state the expressions refer to</param>
    public FakeExpressionEvaluator(FakeExpressionContext context) => _context = context;

    /// <summary>
    /// Create an evaluator that resolves identifiers with delegates. A variable is looked up by its name with prefix and without indices
    /// (e.g. var.x), an object model value by its path with indices (e.g. move.axes[0].letter)
    /// </summary>
    /// <param name="resolve">Resolve an identifier</param>
    /// <param name="exists">Check if an identifier exists</param>
    public FakeExpressionEvaluator(Func<string, object?> resolve, Func<string, bool> exists) : this(new DelegateContext(resolve, exists)) { }

    private sealed class DelegateContext(Func<string, object?> resolve, Func<string, bool> exists) : FakeExpressionContext
    {
        public override bool TryGetVariable(string kind, string name, out object? value) => TryGetObjectModelValue($"{kind}.{name}", out value);

        public override bool TryGetObjectModelValue(string path, out object? value)
        {
            value = exists(path) ? resolve(path) : null;
            return exists(path);
        }
    }

    #region Entry points
    /// <summary>
    /// Evaluate an expression like the EvaluateExpression request of the SBC interface does: Parse and CheckForExtraCharacters
    /// (src/SBC/SbcInterface.cpp:816-818)
    /// </summary>
    /// <param name="expression">Expression to evaluate</param>
    /// <param name="checkForExtraCharacters">Whether text after the expression is an error. The SetVariable request does not check it
    /// (SbcInterface.cpp:1157-1158)</param>
    /// <returns>Result</returns>
    /// <exception cref="FakeExpressionException">Failed to evaluate the expression</exception>
    public object? Evaluate(string expression, bool checkForExtraCharacters = true)
    {
        Start(expression, 0, expression.Length);
        object? result = ParseInternal(true, 0);
        if (checkForExtraCharacters)
        {
            CheckForExtraCharacters();
        }
        return result;
    }

    /// <summary>
    /// Parse an expression without evaluating it, as RRF does with evaluate = false (e.g. for the operand that &amp;&amp; skips).
    /// Identifiers are not looked up, but syntax errors, unknown functions and gaps of the fake firmware are reported
    /// </summary>
    /// <param name="expression">Expression to parse</param>
    /// <exception cref="FakeExpressionException">Failed to parse the expression</exception>
    public void Parse(string expression)
    {
        Start(expression, 0, expression.Length);
        ParseInternal(false, 0);
        CheckForExtraCharacters();
    }

    /// <summary>
    /// Evaluate the index expressions of a variable name in a SetVariable request (src/SBC/SbcInterface.cpp:1086-1127)
    /// </summary>
    /// <param name="varName">Full variable name, e.g. global.x[var.i][2]</param>
    /// <param name="shortVarName">Name without prefix and indices</param>
    /// <returns>Indices, empty if there are none</returns>
    /// <exception cref="FakeExpressionException">An index is invalid, with the message RRF sends back</exception>
    public uint[] ParseVariableIndices(string varName, out string shortVarName)
    {
        int prefixLength = varName.StartsWith("global.", StringComparison.Ordinal) ? "global.".Length : "var.".Length;
        shortVarName = varName[prefixLength..];
        int indexStart = shortVarName.IndexOf('[');
        if (indexStart < 0)
        {
            return [];
        }

        string name = shortVarName;
        shortVarName = name[..indexStart];
        List<uint> indices = [];
        do
        {
            if (indices.Count == MaxExpressionArrayIndices)
            {
                throw new FakeExpressionException($"too many array indices in '{varName}'");
            }

            // ParseUnsigned stops at the first character that does not continue the expression, GetEndptr returns its position
            Start(name, indexStart + 1, name.Length);
            object? index = ParseInternal(true, 0);
            ConvertToUnsigned(ref index, true);
            indexStart = _pos;
            if (indexStart >= name.Length || name[indexStart] != ']')
            {
                throw new FakeExpressionException($"missing ']' in '{varName}'");
            }
            indices.Add((uint)index!);
            indexStart++;
        }
        while (indexStart < name.Length && name[indexStart] == '[');
        return [.. indices];
    }
    #endregion

    #region Parser
    private void Start(string text, int start, int end)
    {
        _text = text;
        _pos = start;
        _end = end;
    }

    private char CurrentCharacter() => (_pos < _end) ? _text[_pos] : '\0';

    private void AdvancePointer()
    {
        if (_pos < _end)
        {
            _pos++;
        }
    }

    /// <summary>
    /// Skip spaces and tabs, see SkipWhiteSpace (:2614-2622)
    /// </summary>
    private char SkipWhiteSpace()
    {
        char c;
        while ((c = CurrentCharacter()) == ' ' || c == '\t')
        {
            _pos++;
        }
        return c;
    }

    private void CheckForExtraCharacters()
    {
        if (SkipWhiteSpace() != '\0')
        {
            throw new FakeExpressionException("unexpected characters after expression");
        }
    }

    private static bool IsAlpha(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';

    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    private static bool IsAlnum(char c) => IsAlpha(c) || IsDigit(c);

    /// <summary>
    /// Parse an operand and the binary operators after it with a higher priority than the given one, see ParseInternal (:185-735)
    /// </summary>
    private object? ParseInternal(bool evaluate, int priority)
    {
        object? val;
        char c = SkipWhiteSpace();
        switch (c)
        {
            case '"':
                val = ParseQuotedString();
                break;

            case '\'':
                val = ParseCharacter();
                break;

            case '-':
                // :206-224
                AdvancePointer();
                val = ParseInternal(evaluate, UnaryPriority);
                switch (val)
                {
                    case int i:
                        val = unchecked(-i);
                        break;
                    case float f:
                        val = -f;
                        break;
                    default:
                        if (evaluate)
                        {
                            throw new FakeExpressionException("expected numeric value after '-'");
                        }
                        break;
                }
                break;

            case '+':
                // :226-249
                AdvancePointer();
                val = ParseInternal(evaluate, UnaryPriority);
                switch (val)
                {
                    case uint u:
                        val = unchecked((int)u);
                        break;
                    case int or float:
                        break;
                    default:
                        if (evaluate)
                        {
                            throw new FakeExpressionException("expected numeric or enumeration value after '+'");
                        }
                        break;
                }
                break;

            case '#':
                // :251-265
                AdvancePointer();
                if (IsAlpha(SkipWhiteSpace()))
                {
                    val = ParseIdentifierExpression(evaluate, true, false);
                }
                else
                {
                    val = ParseInternal(evaluate, UnaryPriority);
                    ApplyLengthOperator(ref val, evaluate);
                }
                break;

            case '{':
                AdvancePointer();
                val = ParseExpectKet(evaluate, '}');
                break;

            case '[':
                AdvancePointer();
                val = ParseExpectKet(evaluate, ']');
                break;

            case '(':
                AdvancePointer();
                val = ParseExpectKet(evaluate, ')');
                break;

            case '!':
                // :282-288
                AdvancePointer();
                val = ParseInternal(evaluate, UnaryPriority);
                val = !ConvertToBool(val, evaluate);
                break;

            default:
                if (IsDigit(c))
                {
                    val = ParseNumber();
                }
                else if (IsAlpha(c))
                {
                    val = ParseIdentifierExpression(evaluate, false, false);
                }
                else
                {
                    throw new FakeExpressionException("expected an expression");
                }
                break;
        }

        // Trailing index expressions (:307-402)
        while (SkipWhiteSpace() == '[')
        {
            AdvancePointer();
            object? index = ParseInternal(evaluate, 0);
            ConvertToUnsigned(ref index, evaluate);
            uint indexValue = (uint)index!;
            if (CurrentCharacter() != ']')
            {
                throw new FakeExpressionException("expected ']'");
            }
            AdvancePointer();

            switch (val)
            {
                case object?[] array:
                    if (indexValue < array.Length)
                    {
                        val = array[indexValue];
                    }
                    else if (evaluate)
                    {
                        throw new FakeExpressionException(ArrayIndexOutOfRange);
                    }
                    else
                    {
                        val = null;
                    }
                    break;

                case string s:
                    if (indexValue < s.Length)
                    {
                        val = s[(int)indexValue];
                    }
                    else if (evaluate)
                    {
                        throw new FakeExpressionException(ArrayIndexOutOfRange);
                    }
                    else
                    {
                        val = null;
                    }
                    break;

                default:
                    if (evaluate)
                    {
                        throw new FakeExpressionException("left operand of [ ] is not an array or string");
                    }
                    val = null;
                    break;
            }
        }

        // Binary operators (:404-734)
        while (true)
        {
            char opChar = SkipWhiteSpace();
            int opIndex = (opChar == '\0') ? -1 : Operators.IndexOf(opChar);
            if (opIndex < 0 || Priorities[opIndex] <= priority)
            {
                return val;
            }
            int opPriority = Priorities[opIndex];
            AdvancePointer();

            // Handle >= <= and != (:427-444)
            bool invert = false;
            if (opChar == '!')
            {
                if (CurrentCharacter() != '=')
                {
                    throw new FakeExpressionException("expected '='");
                }
                invert = true;
                AdvancePointer();
                opChar = '=';
            }
            else if ((opChar == '>' || opChar == '<') && CurrentCharacter() == '=')
            {
                invert = true;
                AdvancePointer();
                opChar = (opChar == '>') ? '<' : '>';
            }

            // Allow == && || as alternatives to = & | (:446-450)
            if ((opChar == '=' || opChar == '&' || opChar == '|') && CurrentCharacter() == opChar)
            {
                AdvancePointer();
            }

            switch (opChar)
            {
                case '&':
                    {
                        // :455-467
                        bool left = ConvertToBool(val, evaluate);
                        object? val2 = ParseInternal(evaluate && left, opPriority);
                        val = left && ConvertToBool(val2, evaluate);
                        break;
                    }

                case '|':
                    {
                        // :469-481
                        bool left = ConvertToBool(val, evaluate);
                        object? val2 = ParseInternal(evaluate && !left, opPriority);
                        val = left || ConvertToBool(val2, evaluate);
                        break;
                    }

                case '?':
                    {
                        // :483-498
                        bool condition = ConvertToBool(val, evaluate);
                        object? second = ParseInternal(evaluate && condition, opPriority);
                        if (CurrentCharacter() != ':')
                        {
                            throw new FakeExpressionException("expected ':'");
                        }
                        AdvancePointer();
                        object? third = ParseInternal(evaluate && !condition, opPriority - 1);
                        return condition ? second : third;
                    }

                default:
                    {
                        object? val2 = ParseInternal(evaluate, opPriority);
                        val = ApplyBinaryOperator(opChar, invert, val, val2, evaluate);
                        break;
                    }
            }
        }
    }

    /// <summary>
    /// Apply a binary operator that evaluates both operands (:500-731)
    /// </summary>
    private object? ApplyBinaryOperator(char opChar, bool invert, object? val, object? val2, bool evaluate)
    {
        switch (opChar)
        {
            case '+':
            case '-':
            case '*':
                CheckNoDateTime(val);
                BalanceNumericTypes(ref val, ref val2, evaluate);
                if (val is float a)
                {
                    float b = (float)val2!;
                    return opChar switch { '+' => a + b, '-' => a - b, _ => a * b };
                }
                {
                    int i1 = (int)val!, i2 = (int)val2!;
                    return unchecked(opChar switch { '+' => i1 + i2, '-' => i1 - i2, _ => i1 * i2 });
                }

            case '/':
                ConvertToFloat(ref val, evaluate);
                ConvertToFloat(ref val2, evaluate);
                return (float)val! / (float)val2!;

            case '>':
            case '<':
                {
                    BalanceTypes(ref val, ref val2, evaluate);
                    bool result;
                    switch (val)
                    {
                        case int i1:
                            result = (opChar == '>') ? i1 > (int)val2! : i1 < (int)val2!;
                            break;
                        case float f1:
                            result = (opChar == '>') ? f1 > (float)val2! : f1 < (float)val2!;
                            break;
                        case bool b1:
                            result = (opChar == '>') ? (b1 && !(bool)val2!) : (!b1 && (bool)val2!);
                            break;
                        default:
                            if (evaluate)
                            {
                                throw new FakeExpressionException("expected numeric or Boolean operands to comparison operator");
                            }
                            result = false;
                            break;
                    }
                    return invert ? !result : result;
                }

            case '=':
                {
                    // :663-726
                    bool result;
                    if (val is null)
                    {
                        result = val2 is null;
                    }
                    else if (val2 is null)
                    {
                        result = false;
                    }
                    else
                    {
                        BalanceTypes(ref val, ref val2, evaluate);
                        switch (val)
                        {
                            case Dictionary<string, object?>:
                                throw new FakeExpressionException("cannot compare objects");
                            case int i1:
                                result = i1 == (int)val2!;
                                break;
                            case uint u1:
                                result = u1 == (uint)val2!;
                                break;
                            case float f1:
                                result = f1 == (float)val2!;
                                break;
                            case bool b1:
                                result = b1 == (bool)val2!;
                                break;
                            case string s1:
                                result = string.Equals(s1, (string)val2!, StringComparison.Ordinal);
                                break;
                            case char c1:
                                result = c1 == (char)val2!;
                                break;
                            default:
                                if (evaluate)
                                {
                                    throw new FakeExpressionException("unexpected operand type to equality operator");
                                }
                                result = false;
                                break;
                        }
                    }
                    return invert ? !result : result;
                }

            case '^':
                return Concat(val, val2);

            default:
                throw new InvalidOperationException($"Unexpected operator {opChar}");
        }
    }

    /// <summary>
    /// Concatenate two values: arrays to an array, anything else to a string (Concat, :740-833)
    /// </summary>
    private static object Concat(object? val, object? val2)
    {
        if (val is object?[] array1 && val2 is object?[] array2)
        {
            if (array1.Length + array2.Length > MaxArrayElements)
            {
                throw new FakeExpressionException("Array too large");
            }
            return array1.Concat(array2).ToArray();
        }

        // String<MaxStringExpressionLength> truncates what does not fit
        string result = AppendAsString(val) + AppendAsString(val2);
        return (result.Length > MaxStringExpressionLength) ? result[..MaxStringExpressionLength] : result;
    }

    /// <summary>
    /// Parse a bracketed expression after '(', '{' or '[' (ParseExpectKet, :98-141): ( ) holds a simple expression, [ ] an array that may be
    /// empty, and { } a simple expression or a non-empty array
    /// </summary>
    private object? ParseExpectKet(bool evaluate, char closingBracket)
    {
        SkipWhiteSpace();
        if (closingBracket == ']' && CurrentCharacter() == closingBracket)
        {
            AdvancePointer();
            return Array.Empty<object?>();
        }

        object? val = ParseInternal(evaluate, 0);
        if (CurrentCharacter() == closingBracket)
        {
            AdvancePointer();
            return (closingBracket == ']') ? new object?[] { val } : val;
        }
        if (CurrentCharacter() == ',' && (closingBracket == ']' || closingBracket == '}'))
        {
            return ParseGeneralArray(val, evaluate, closingBracket);
        }
        throw new FakeExpressionException($"expected '{closingBracket}'");
    }

    /// <summary>
    /// Parse the rest of an array literal after the first element and a comma (ParseGeneralArray, :981-1020)
    /// </summary>
    private object?[] ParseGeneralArray(object? firstElement, bool evaluate, char closingBracket)
    {
        List<object?> elements = [firstElement];
        do
        {
            if (elements.Count == MaxLiteralArrayElements)
            {
                throw new FakeExpressionException("too many array elements");
            }
            AdvancePointer();
            if (SkipWhiteSpace() == closingBracket)
            {
                break;
            }
            elements.Add(ParseInternal(evaluate, 0));
        }
        while (CurrentCharacter() == ',');

        if (CurrentCharacter() != closingBracket)
        {
            throw new FakeExpressionException($"expected '{closingBracket}'");
        }
        AdvancePointer();
        return [.. elements];
    }

    /// <summary>
    /// Parse a number, see ParseNumber (:1673-1693) and NumericConverter::Accumulate (RRFLibraries src/General/NumericConverter.cpp:29-283):
    /// decimal, 0x hex and 0b binary integers, numbers with a decimal point and/or an exponent. An integer without point and exponent is an
    /// int if it fits, else a uint if it fits (FitsInInt32, FitsInUint32), anything else a float
    /// </summary>
    private object ParseNumber()
    {
        int start = _pos;
        if (CurrentCharacter() == '0' && (PeekCharacter() is 'x' or 'X' or 'b' or 'B'))
        {
            int radix = (PeekCharacter() is 'x' or 'X') ? 16 : 2;
            _pos += 2;
            ulong value = 0;
            bool overflow = false;
            double approximation = 0;
            while (true)
            {
                int digit = HexDigitValue(CurrentCharacter());
                if (digit < 0 || digit >= radix)
                {
                    break;
                }
                approximation = approximation * radix + digit;
                if (!overflow)
                {
                    value = value * (ulong)radix + (ulong)digit;
                    overflow = value > uint.MaxValue;
                }
                _pos++;
            }
            return overflow ? (float)approximation : IntegerResult(value);
        }

        bool hadPoint = false, hadExponent = false;
        while (IsDigit(CurrentCharacter()) || (CurrentCharacter() == '.' && !hadPoint))
        {
            hadPoint |= CurrentCharacter() == '.';
            _pos++;
        }
        int mantissaEnd = _pos;
        if (CurrentCharacter() is 'e' or 'E')
        {
            _pos++;
            if (CurrentCharacter() is '+' or '-')
            {
                _pos++;
            }
            if (!IsDigit(CurrentCharacter()))
            {
                throw new FakeExpressionException("expected exponent digits");
            }
            while (IsDigit(CurrentCharacter()))
            {
                _pos++;
            }
            hadExponent = true;
        }

        string text = _text[start.._pos];
        if (!hadPoint && !hadExponent && ulong.TryParse(text[..(mantissaEnd - start)], NumberStyles.None, CultureInfo.InvariantCulture, out ulong intValue) && intValue <= uint.MaxValue)
        {
            return IntegerResult(intValue);
        }
        return float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    private static object IntegerResult(ulong value) => (value <= int.MaxValue) ? (int)value : (object)(uint)value;

    private char PeekCharacter() => (_pos + 1 < _end) ? _text[_pos + 1] : '\0';

    private static int HexDigitValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1
    };

    /// <summary>
    /// Parse a quoted string (ParseQuotedString, :2552-2593): "" stands for one double quote, '' for one single quote, and a single quote
    /// before a letter makes it lower case
    /// </summary>
    private string ParseQuotedString()
    {
        StringBuilder builder = new();
        AdvancePointer();
        while (true)
        {
            char c = CurrentCharacter();
            AdvancePointer();
            if (c < ' ')
            {
                throw new FakeExpressionException("control character in string");
            }
            if (c == '"')
            {
                if (CurrentCharacter() != c)
                {
                    return builder.ToString();
                }
                AdvancePointer();
            }
            else if (c == '\'')
            {
                if (IsAlpha(CurrentCharacter()))
                {
                    c = char.ToLowerInvariant(CurrentCharacter());
                    AdvancePointer();
                }
                else if (CurrentCharacter() == c)
                {
                    AdvancePointer();
                }
            }
            if (builder.Length == MaxStringExpressionLength)
            {
                throw new FakeExpressionException("string too long");
            }
            builder.Append(c);
        }
    }

    /// <summary>
    /// Parse a character literal (ParseCharacter, :2595-2605)
    /// </summary>
    private char ParseCharacter()
    {
        AdvancePointer();
        char c = CurrentCharacter();
        AdvancePointer();
        if (CurrentCharacter() != '\'')
        {
            throw new FakeExpressionException("expected \"'\"");
        }
        AdvancePointer();
        return c;
    }
    #endregion

    #region Identifiers and functions
    /// <summary>
    /// Parse an identifier expression: a named constant, a function call, a variable or an object model value (ParseIdentifierExpression, :1732-2433)
    /// </summary>
    private object? ParseIdentifierExpression(bool evaluate, bool applyLengthOperator, bool applyExists)
    {
        char c = CurrentCharacter();
        if (!IsAlpha(c))
        {
            throw new FakeExpressionException("expected an identifier");
        }

        // Read the identifier. Index expressions are evaluated and replaced by the marker '^' (:1743-1793)
        StringBuilder id = new();
        List<int> indices = [];
        bool isIdentifierCharacter = true;
        do
        {
            AdvancePointer();
            if (c == '[')
            {
                object? index = ParseInternal(evaluate, 0);
                if (CurrentCharacter() != ']')
                {
                    throw new FakeExpressionException("expected ']'");
                }
                if (index is not int)
                {
                    if (evaluate)
                    {
                        throw new FakeExpressionException("expected integer expression");
                    }
                    index = 0;
                }
                AdvancePointer();
                if (indices.Count == MaxExpressionArrayIndices)
                {
                    throw new FakeExpressionException("Too many indices");      // ObjectExplorationContext::ProvideIndex (ObjectModel.cpp:514-522)
                }
                indices.Add((int)index);
                c = '^';
            }
            if (id.Length == MaxVariableNameLength)
            {
                throw new FakeExpressionException("variable name too long");    // String<MaxVariableNameLength>::cat (:1771-1774)
            }
            id.Append(c);

            bool hadIdentifierSpace = false;
            while (true)
            {
                c = CurrentCharacter();
                if (c != ' ' && c != '\t')
                {
                    break;
                }
                hadIdentifierSpace = isIdentifierCharacter;
                AdvancePointer();
            }
            isIdentifierCharacter = IsAlnum(c) || c == '_';
            if (isIdentifierCharacter && hadIdentifierSpace)
            {
                break;
            }
        }
        while (isIdentifierCharacter || c == '.' || c == '[');
        string name = id.ToString();

        // Named constants (:1795-1905)
        if (NamedConstants.Contains(name))
        {
            if (applyExists)
            {
                throw new FakeExpressionException(InvalidExistsMessage);
            }
            object? constant = name switch
            {
                "true" => true,
                "false" => false,
                "null" => null,
                "pi" => MathF.PI,
                "iterations" or "line" or "result" or "input" => _context.GetNamedConstant(name),
                _ => throw new InvalidOperationException()
            };
            if (applyLengthOperator)
            {
                ApplyLengthOperator(ref constant, evaluate);
            }
            return constant;
        }

        // Function calls (:1907-2369)
        if (SkipWhiteSpace() == '(')
        {
            if (applyExists)
            {
                throw new FakeExpressionException(InvalidExistsMessage);
            }
            if (!Functions.Contains(name))
            {
                throw new FakeExpressionException("unknown function");
            }
            AdvancePointer();

            object? rslt;
            if (name == "exists")
            {
                bool applyLength = SkipWhiteSpace() == '#';
                if (applyLength)
                {
                    AdvancePointer();
                }
                rslt = ParseIdentifierExpression(evaluate, applyLength, true);
            }
            else
            {
                rslt = ParseInternal(evaluate, 0);
                rslt = EvaluateFunction(name, rslt, evaluate);
            }

            if (SkipWhiteSpace() != ')')
            {
                throw new FakeExpressionException("expected ')'");
            }
            AdvancePointer();

            if (applyLengthOperator)
            {
                ApplyLengthOperator(ref rslt, evaluate);
            }
            return rslt;
        }

        // An object model path that is not evaluated need not exist (:2371-2432)
        if (!evaluate)
        {
            return null;
        }

        foreach (string kind in (string[])["param", "global", "var", "job.file.customInfo"])
        {
            if (name.StartsWith(kind + ".", StringComparison.Ordinal))
            {
                return GetVariableValue(kind, name[(kind.Length + 1)..], indices, applyLengthOperator, applyExists);
            }
        }

        // exists(var) and exists(param) are true, exists(global) is true because global is a root key of the object model (:2415-2421)
        if (applyExists && name is "param" or "var")
        {
            return true;
        }

        // Object model value (ExpressionParser.cpp:2423-2425)
        return GetObjectModelValue(name, indices, applyLengthOperator, applyExists);
    }

    /// <summary>
    /// Get an object model value like RepRap::GetObjectValueUsingTableNumber and ObjectModel::GetObjectValue do (ObjectModel.cpp:1305-1642).
    /// The context resolves whole paths. If it does not find one, the path is walked from the root to find where and why it ends
    /// </summary>
    private object? GetObjectModelValue(string name, List<int> indices, bool wantArrayLength, bool wantExists)
    {
        if (_context.TryGetObjectModelValue(ToObjectModelPath(name, indices), out object? value))
        {
            return EndOfSelector(Normalize(value), wantArrayLength, wantExists);
        }

        object? parent = null;
        bool parentIsObject = true;                 // the root is an object
        string prefix = string.Empty;
        int pos = 0, indexNumber = 0;
        while (pos < name.Length)
        {
            bool isIndex = name[pos] == '^';
            int tokenStart = (name[pos] == '.') ? pos + 1 : pos, tokenEnd;
            string next;
            if (isIndex)
            {
                tokenEnd = pos + 1;
                next = $"{prefix}[{indices[indexNumber].ToString(CultureInfo.InvariantCulture)}]";
            }
            else
            {
                tokenEnd = name.IndexOfAny(['.', '^'], tokenStart);
                if (tokenEnd < 0)
                {
                    tokenEnd = name.Length;
                }
                next = (prefix.Length == 0) ? name[tokenStart..tokenEnd] : $"{prefix}.{name[tokenStart..tokenEnd]}";
            }

            if (_context.TryGetObjectModelValue(next, out object? child))
            {
                parent = Normalize(child);
                parentIsObject = parent is Dictionary<string, object?>;
                prefix = next;
                pos = tokenEnd;
                if (isIndex)
                {
                    indexNumber++;
                }
                continue;
            }

            if (parentIsObject)
            {
                if (isIndex)
                {
                    // An object is not an array (ObjectModel_tc case and the end of GetObjectValue, ObjectModel.cpp:1433-1443, :1629-1642)
                    return wantExists ? false : throw new FakeExpressionException("object is not an array");
                }

                // No such key (GetObjectValueUsingTableNumber, ObjectModel.cpp:1334-1341 and :1294-1301): the message names the rest of the selector up to the first index
                if (wantExists)
                {
                    return false;
                }
                int marker = name.IndexOf('^', tokenStart);
                throw new FakeExpressionException($"unknown value '{((marker < 0) ? name[tokenStart..] : name[tokenStart..marker])}'");
            }

            switch (parent)
            {
                case null:
                    // RRF 3.7 gives null for a selector that goes on after a null value (None case, ObjectModel.cpp:1612-1619)
                    return wantExists ? false : null;

                case object?[]:
                    // ObjectModelArray and HeapArray cases (ObjectModel.cpp:1356-1431): the index was out of range, else the context had found the value
                    if (!isIndex)
                    {
                        throw new FakeExpressionException("missing array index");
                    }
                    return wantExists ? false : throw new FakeExpressionException(ArrayIndexOutOfRange);

                case string s:
                    {
                        // CString and HeapString cases (ObjectModel.cpp:1555-1611)
                        if (!isIndex || (tokenEnd < name.Length && name[tokenEnd] == '.'))
                        {
                            throw new FakeExpressionException("'.' operator applied to primitive type");
                        }
                        if (tokenEnd < name.Length)
                        {
                            return wantExists ? false : throw new FakeExpressionException("object is not an array");
                        }
                        int index = indices[indexNumber];
                        bool inBounds = index >= 0 && index < s.Length;
                        if (wantExists)
                        {
                            return inBounds;
                        }
                        return inBounds ? s[index] : throw new FakeExpressionException(ArrayIndexOutOfRange);
                    }

                default:
                    // Other types (the default case and the end of GetObjectValue, ObjectModel.cpp:1620-1642)
                    if (isIndex)
                    {
                        return wantExists ? false : throw new FakeExpressionException("object is not an array");
                    }
                    throw new FakeExpressionException("'.' operator applied to primitive type");
            }
        }

        // The context found every part of the path but not the whole path
        return EndOfSelector(parent, wantArrayLength, wantExists);
    }

    /// <summary>
    /// Apply exists() or # at the end of an object model selector (ObjectModel.cpp:1346-1351 for exists, the type cases of GetObjectValue for #)
    /// </summary>
    private static object? EndOfSelector(object? value, bool wantArrayLength, bool wantExists)
    {
        if (wantExists)
        {
            return wantArrayLength ? CanIndexOrCount(value) : value is not null;
        }
        if (!wantArrayLength)
        {
            return value;
        }
        return value switch
        {
            string s => s.Length,
            object?[] array => array.Length,
            _ => throw new FakeExpressionException("object is not an array")
        };
    }

    private static string ToObjectModelPath(string name, List<int> indices)
    {
        StringBuilder path = new();
        int indexNumber = 0;
        foreach (char c in name)
        {
            if (c == '^')
            {
                path.Append('[').Append(indices[indexNumber++].ToString(CultureInfo.InvariantCulture)).Append(']');
            }
            else
            {
                path.Append(c);
            }
        }
        return path.ToString();
    }

    /// <summary>
    /// Get the value of a variable or of an element of it (GetVariableValue, :2447-2548)
    /// </summary>
    private object? GetVariableValue(string kind, string name, List<int> indices, bool wantArrayLength, bool wantExists)
    {
        bool isParameter = kind == "param";
        int pos = name.IndexOf('^');
        string shortName = (pos < 0) ? name : name[..pos];
        if (pos >= 0)
        {
            if (_context.TryGetVariable(kind, shortName, out object? val))
            {
                val = Normalize(val);
                int indexNumber = 0;
                while (val is object?[] array)
                {
                    int index = indices[indexNumber++];
                    if (index < 0 || index >= array.Length)
                    {
                        if (wantExists)
                        {
                            return false;
                        }
                        throw new FakeExpressionException(ArrayIndexOutOfRange);
                    }
                    object? elem = array[index];

                    pos++;
                    if (pos == name.Length)
                    {
                        if (wantExists)
                        {
                            return !wantArrayLength || CanIndexOrCount(elem);
                        }
                        if (wantArrayLength)
                        {
                            ApplyLengthOperator(ref elem, true);
                        }
                        return elem;
                    }
                    if (name[pos] == '^')
                    {
                        val = elem;
                        continue;
                    }
                    if (name[pos] == '.' && elem is Dictionary<string, object?>)
                    {
                        throw new FakeExpressionException($"{FakeExpressionContext.GapPrefix}object model values in variables are not emulated");
                    }
                    throw new FakeExpressionException("Error indexing into nested arrays");
                }

                // Indexing into a variable of non-array type (:2507-2513)
                if (wantExists)
                {
                    return false;
                }
                throw new FakeExpressionException($"Cannot index into variable or parameter '{shortName}' of non-array type");
            }
            if (wantExists)
            {
                return false;
            }
        }
        else
        {
            bool found = _context.TryGetVariable(kind, name, out object? val);
            val = Normalize(val);
            if (wantExists)
            {
                return found && (!wantArrayLength || CanIndexOrCount(val));
            }
            if (found)
            {
                if (wantArrayLength)
                {
                    ApplyLengthOperator(ref val, true);
                }
                return val;
            }
        }

        throw new FakeExpressionException(isParameter ? $"unknown parameter '{shortName}'" : $"unknown variable '{shortName}'");
    }

    /// <summary>
    /// Evaluate a function after its first operand has been parsed (:1935-2355)
    /// </summary>
    private object? EvaluateFunction(string name, object? rslt, bool evaluate)
    {
        switch (name)
        {
            case "abs":
                switch (rslt)
                {
                    case int i:
                        return (i < 0) ? unchecked(-i) : i;     // labs of the most negative int gives it back
                    case float f:
                        return MathF.Abs(f);
                    default:
                        if (evaluate)
                        {
                            throw new FakeExpressionException("expected numeric operand");
                        }
                        return 0;
                }

            case "sin":
                return MathF.Sin(FloatOperand(rslt, evaluate));
            case "cos":
                return MathF.Cos(FloatOperand(rslt, evaluate));
            case "tan":
                return MathF.Tan(FloatOperand(rslt, evaluate));
            case "asin":
                return MathF.Asin(FloatOperand(rslt, evaluate));
            case "acos":
                return MathF.Acos(FloatOperand(rslt, evaluate));
            case "atan":
                return MathF.Atan(FloatOperand(rslt, evaluate));

            case "atan2":
                {
                    float y = FloatOperand(rslt, evaluate);
                    float x = FloatOperand(GetNextOperand(evaluate), evaluate);
                    return MathF.Atan2(y, x);
                }

            case "degrees":
                return FloatOperand(rslt, evaluate) * (180.0F / MathF.PI);
            case "radians":
                return FloatOperand(rslt, evaluate) * (MathF.PI / 180.0F);
            case "sqrt":
                return MathF.Sqrt(FloatOperand(rslt, evaluate));
            case "square":
                {
                    float f = FloatOperand(rslt, evaluate);
                    return f * f;
                }
            case "isnan":
                return float.IsNaN(FloatOperand(rslt, evaluate));
            case "exp":
                return MathF.Exp(FloatOperand(rslt, evaluate));
            case "log":
                return MathF.Log(FloatOperand(rslt, evaluate));

            case "floor":
            case "ceil":
            case "round":
                {
                    // :2032-2047: int if the result fits into an int32, else float. round uses rintf, which rounds half to even
                    float f = FloatOperand(rslt, evaluate);
                    f = name switch
                    {
                        "floor" => MathF.Floor(f),
                        "ceil" => MathF.Ceiling(f),
                        _ => MathF.Round(f, MidpointRounding.ToEven)
                    };
                    return (f < int.MaxValue && f >= int.MinValue) ? (object)(int)f : f;
                }

            case "mod":
                {
                    // :2049-2067
                    object? next = GetNextOperand(evaluate);
                    BalanceNumericTypes(ref rslt, ref next, evaluate);
                    if (rslt is float f)
                    {
                        return f % (float)next!;       // C# % on floats is fmodf
                    }
                    int divisor = (int)next!;
                    return (divisor is 0 or -1) ? 0 : (int)rslt! % divisor;
                }

            case "max":
            case "min":
                return EvaluateMinOrMaxFunction(rslt, evaluate, name == "max");

            case "random":
                {
                    // :2120-2137
                    uint limit = 0;
                    if (rslt is uint u)
                    {
                        limit = u;
                    }
                    else if (rslt is int i && i > 0)
                    {
                        limit = (uint)i;
                    }
                    else if (evaluate)
                    {
                        throw new FakeExpressionException("expected positive integer");
                    }
                    return evaluate ? (int)(uint)_context.Random.NextInt64(limit) : 0;
                }

            case "datetime":
                throw new FakeExpressionException($"{FakeExpressionContext.GapPrefix}datetime() and DateTime values are not emulated");

            case "fileexists":
                {
                    // :2177-2197
                    ConvertToString(ref rslt, evaluate);
                    return evaluate ? _context.CallSbcFunction(name, [rslt]) : false;
                }

            case "fileread":
                {
                    // :2199-2237
                    if (evaluate && rslt is not string)
                    {
                        throw new FakeExpressionException("expected string operand");
                    }
                    object? offset = GetNextOperand(evaluate);
                    if (evaluate && (offset is not int offsetValue || offsetValue < 0))
                    {
                        throw new FakeExpressionException(ExpectedNonNegativeIntMessage);
                    }
                    object? length = GetNextOperand(evaluate);
                    if (evaluate && (length is not int lengthValue || lengthValue < 0))
                    {
                        throw new FakeExpressionException(ExpectedNonNegativeIntMessage);
                    }
                    object? delimiter = GetNextOperand(evaluate);
                    if (evaluate && delimiter is not char)
                    {
                        throw new FakeExpressionException("expected character operand");
                    }
                    if (!evaluate)
                    {
                        return null;
                    }
                    if ((int)length! > MaxFileReadArrayElements)
                    {
                        throw new FakeExpressionException("fileRead function: too many elements requested");
                    }
                    return _context.CallSbcFunction(name, [rslt, offset, length, delimiter]);
                }

            case "vector":
                {
                    // :2239-2267
                    if (evaluate && (rslt is not int count || count < 0))
                    {
                        throw new FakeExpressionException(ExpectedNonNegativeIntMessage);
                    }
                    object? value = GetNextOperand(evaluate);
                    if (!evaluate)
                    {
                        return null;
                    }
                    int numElements = (int)rslt!;
                    if (numElements > MaxArrayElements)
                    {
                        throw new FakeExpressionException("Array too large");
                    }

                    // The elements share the value like the handles in RRF do. Arrays are never changed in place (AssignIndexed copies them)
                    object?[] array = new object?[numElements];
                    Array.Fill(array, value);
                    return array;
                }

            case "pow":
                {
                    // :2281-2303
                    object? next = GetNextOperand(evaluate);
                    BalanceNumericTypes(ref rslt, ref next, evaluate);
                    bool integerResult = next is int exponent && exponent >= 0;
                    ConvertToFloat(ref rslt, evaluate);
                    ConvertToFloat(ref next, evaluate);
                    float result = MathF.Pow((float)rslt!, (float)next!);
                    if (integerResult && result < int.MaxValue && result >= int.MinValue)
                    {
                        return (int)MathF.Round(result, MidpointRounding.ToEven);      // lrintf
                    }
                    return result;
                }

            case "take":
            case "drop":
                {
                    // :2305-2323, EvaluateTake :1068-1129, EvaluateDrop :1131-1207
                    object? next = GetNextOperand(evaluate);
                    ConvertToUnsigned(ref next, evaluate);
                    uint count = (uint)next!;
                    switch (rslt)
                    {
                        case object?[] array:
                            {
                                int n = (int)Math.Min(count, (uint)array.Length);
                                return (name == "take") ? array[..n] : array[n..];
                            }
                        case string s:
                            {
                                int n = (int)Math.Min(count, (uint)s.Length);
                                return (name == "take") ? s[..n] : s[n..];
                            }
                        default:
                            if (evaluate)
                            {
                                throw new FakeExpressionException("first operand of function is not an array or string");
                            }
                            return null;
                    }
                }

            case "find":
                {
                    // :2325-2351, SetFindResult :1701-1726. SetFindResult reports incompatible operands also when nothing is evaluated
                    object? next = GetNextOperand(evaluate);
                    if (rslt is string s)
                    {
                        return next switch
                        {
                            char c => s.IndexOf(c),
                            string sub => s.IndexOf(sub, StringComparison.Ordinal),
                            _ => throw new FakeExpressionException("incompatible operand types")
                        };
                    }
                    if (evaluate)
                    {
                        throw new FakeExpressionException("first operand of function is not a string");
                    }
                    return null;
                }

            default:
                throw new InvalidOperationException($"Unhandled function {name}");
        }
    }

    /// <summary>
    /// Get the next operand of a function (GetNextOperand, :1386-1394)
    /// </summary>
    private object? GetNextOperand(bool evaluate)
    {
        if (SkipWhiteSpace() != ',')
        {
            throw new FakeExpressionException("expected ','");
        }
        AdvancePointer();
        return ParseInternal(evaluate, 0);
    }

    /// <summary>
    /// min() and max() with several operands or one array (:2069-2118)
    /// </summary>
    private object? EvaluateMinOrMaxFunction(object? rslt, bool evaluate, bool isMax)
    {
        if (SkipWhiteSpace() != ',')
        {
            if (rslt is not object?[] array)
            {
                if (evaluate)
                {
                    throw new FakeExpressionException("operand is not an array");
                }
                return 0;
            }

            object? result;
            if (array.Length == 0)
            {
                if (evaluate)
                {
                    throw new FakeExpressionException("array has no elements");
                }
                result = 0;
            }
            else
            {
                result = Normalize(array[0]);
            }
            for (int i = 1; i < array.Length; i++)
            {
                object? next = Normalize(array[i]);
                EvaluateMinOrMax(ref result, ref next, evaluate, isMax);
            }
            return result;
        }

        do
        {
            AdvancePointer();
            object? next = ParseInternal(evaluate, 0);
            EvaluateMinOrMax(ref rslt, ref next, evaluate, isMax);
        }
        while (SkipWhiteSpace() == ',');
        return rslt;
    }

    /// <summary>
    /// Balance two operands and keep the smaller or larger one in the first (EvaluateMinOrMax, :1054-1066). The float versions of min and
    /// max of RRFLibraries return a NaN in either position (src/General/SimpleMath.h:28-38), as the wiki says (Gcode_meta_commands.md:465)
    /// </summary>
    private void EvaluateMinOrMax(ref object? v1, ref object? v2, bool evaluate, bool isMax)
    {
        BalanceNumericTypes(ref v1, ref v2, evaluate);
        if (v1 is float f1)
        {
            float f2 = (float)v2!;
            v1 = isMax ? ((float.IsNaN(f1) || f1 > f2) ? f1 : f2) : ((float.IsNaN(f1) || f1 < f2) ? f1 : f2);
        }
        else
        {
            int i1 = (int)v1!, i2 = (int)v2!;
            v1 = isMax ? Math.Max(i1, i2) : Math.Min(i1, i2);
        }
    }
    #endregion

    #region Type conversions
    /// <summary>
    /// Treat the types that the fake object model may hand out like their RRF counterparts: double as float, long as Uint64
    /// </summary>
    private static object? Normalize(object? value) => value switch
    {
        double d => (float)d,
        long l => (ulong)l,
        _ => value
    };

    private static bool IsUint64(object? value) => value is ulong or long;

    private static void CheckNoDateTime(object? value)
    {
        if (value is DateTime)
        {
            throw new FakeExpressionException($"{FakeExpressionContext.GapPrefix}datetime() and DateTime values are not emulated");
        }
    }

    /// <summary>
    /// Balance two numeric operands to int or float (BalanceNumericTypes, :1022-1051)
    /// </summary>
    private static void BalanceNumericTypes(ref object? val1, ref object? val2, bool evaluate)
    {
        val1 = Normalize(val1);
        val2 = Normalize(val2);
        if (val1 is uint || IsUint64(val1))
        {
            ConvertToFloat(ref val1, evaluate);
        }
        if (val2 is uint || IsUint64(val2))
        {
            ConvertToFloat(ref val2, evaluate);
        }

        if (val1 is float)
        {
            ConvertToFloat(ref val2, evaluate);
        }
        else if (val2 is float)
        {
            ConvertToFloat(ref val1, evaluate);
        }
        else if (val1 is not int || val2 is not int)
        {
            if (evaluate)
            {
                throw new FakeExpressionException("expected numeric operands");
            }
            val1 = 0;
            val2 = 0;
        }
    }

    /// <summary>
    /// Balance the operands of a comparison (BalanceTypes, :1408-1459). Characters are converted to strings when compared with a string
    /// (TypeHasNoLiterals, :1398-1405)
    /// </summary>
    private static void BalanceTypes(ref object? val1, ref object? val2, bool evaluate)
    {
        val1 = Normalize(val1);
        val2 = Normalize(val2);
        CheckNoDateTime(val1);
        CheckNoDateTime(val2);
        if (val1 is uint || IsUint64(val1))
        {
            ConvertToFloat(ref val1, evaluate);
        }
        if (val2 is uint || IsUint64(val2))
        {
            ConvertToFloat(ref val2, evaluate);
        }

        if (val1?.GetType() == val2?.GetType())
        {
            // nothing to do
        }
        else if (val1 is float)
        {
            ConvertToFloat(ref val2, evaluate);
        }
        else if (val2 is float)
        {
            ConvertToFloat(ref val1, evaluate);
        }
        else if (val2 is string && val1 is char)
        {
            ConvertToString(ref val1, evaluate);
        }
        else if (val1 is string && val2 is char)
        {
            ConvertToString(ref val2, evaluate);
        }
        else
        {
            if (evaluate)
            {
                throw new FakeExpressionException("cannot convert operands to same type");
            }
            val1 = 0;
            val2 = 0;
        }
    }

    /// <summary>
    /// Convert a numeric value to float (ConvertToFloat, :1461-1490)
    /// </summary>
    internal static void ConvertToFloat(ref object? val, bool evaluate)
    {
        val = Normalize(val) switch
        {
            float f => f,
            uint u => (float)u,
            ulong ul => (float)ul,
            int i => (float)i,
            _ => evaluate ? throw new FakeExpressionException("expected numeric operand") : 0.0F
        };
    }

    private static float FloatOperand(object? val, bool evaluate)
    {
        ConvertToFloat(ref val, evaluate);
        return (float)val!;
    }

    /// <summary>
    /// Convert a value to a signed integer (ConvertToInteger, :1492-1520), as ParseInteger does for a {...} parameter
    /// that a code reads with GetIValue (:849-854, src/GCodes/GCodeBuffer/BinaryParser.cpp:313-319)
    /// </summary>
    internal static void ConvertToInteger(ref object? val, bool evaluate)
    {
        switch (val)
        {
            case int:
                break;
            case uint u when u <= int.MaxValue:
                val = (int)u;
                break;
            case uint:
                if (evaluate)
                {
                    throw new FakeExpressionException("unsigned integer too large");
                }
                val = 0;
                break;
            default:
                if (evaluate)
                {
                    throw new FakeExpressionException("expected integer value");
                }
                val = 0;
                break;
        }
    }

    /// <summary>
    /// Convert a value to an unsigned integer (ConvertToUnsigned, :1522-1543)
    /// </summary>
    internal static void ConvertToUnsigned(ref object? val, bool evaluate)
    {
        switch (val)
        {
            case uint:
                break;
            case int i when i >= 0:
                val = (uint)i;
                break;
            default:
                if (evaluate)
                {
                    throw new FakeExpressionException(ExpectedNonNegativeIntMessage);
                }
                val = 0U;
                break;
        }
    }

    /// <summary>
    /// Get a Boolean operand (ConvertToBool, :1545-1555)
    /// </summary>
    private static bool ConvertToBool(object? val, bool evaluate)
    {
        if (val is bool b)
        {
            return b;
        }
        if (evaluate)
        {
            throw new FakeExpressionException("expected Boolean operand");
        }
        return false;
    }

    /// <summary>
    /// Convert a value to a string (ConvertToString, :1557-1573)
    /// </summary>
    private static void ConvertToString(ref object? val, bool evaluate)
    {
        if (val is not string)
        {
            if (evaluate)
            {
                string s = AppendAsString(val);
                val = (s.Length > MaxStringExpressionLength) ? s[..MaxStringExpressionLength] : s;
            }
            else
            {
                val = string.Empty;
            }
        }
    }

    /// <summary>
    /// Apply the # operator (ApplyLengthOperator, :1620-1662)
    /// </summary>
    private static void ApplyLengthOperator(ref object? val, bool evaluate)
    {
        switch (val)
        {
            case string s:
                val = s.Length;
                break;
            case object?[] array:
                val = array.Length;
                break;
            default:
                if (evaluate)
                {
                    throw new FakeExpressionException("operand of # is not an array or string");
                }
                val = 0;
                break;
        }
    }

    /// <summary>
    /// Whether # and [ ] apply to a value (ExpressionValue::CanIndexOrCountBits, src/ObjectModel/ObjectModel.h:140-146)
    /// </summary>
    private static bool CanIndexOrCount(object? value) => value is string or object?[];

    /// <summary>
    /// Convert a value to a string like ExpressionValue::AppendAsString (src/ObjectModel/ObjectModel.cpp:30-200). Floats use RRF's format
    /// rule (GetFloatFormatString, src/RepRapFirmware.cpp:168-200) with the fewest decimals, at most 7, that keep the value, because the
    /// fake does not track the digit count of a float
    /// </summary>
    /// <param name="value">Value to convert</param>
    /// <param name="quoteStrings">Whether strings and characters are quoted, as they are inside arrays</param>
    /// <returns>String</returns>
    internal static string AppendAsString(object? value, bool quoteStrings = false) => Normalize(value) switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        char c => quoteStrings ? $"'{c}'" : c.ToString(),
        string s => quoteStrings ? $"\"{s}\"" : s,
        int i => i.ToString(CultureInfo.InvariantCulture),
        uint u => u.ToString(CultureInfo.InvariantCulture),
        ulong ul => ul.ToString(CultureInfo.InvariantCulture),
        float f => FormatFloat(f),
        object?[] array => "[" + string.Join(",", array.Select(item => AppendAsString(item, true))) + "]",
        Dictionary<string, object?> => "{object}",
        DateTime => throw new FakeExpressionException($"{FakeExpressionContext.GapPrefix}datetime() and DateTime values are not emulated"),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        object other => other.ToString() ?? string.Empty
    };

    /// <summary>
    /// Format a float with RRF's printf formats: %.Nf for values from 0.1 up to 999999.9 and %.Ng otherwise (GetFloatFormatString,
    /// RepRapFirmware.cpp:168-200), with the fewest digits N that give the float back
    /// </summary>
    private static string FormatFloat(float f)
    {
        float[] maxValueToDisplayWithAllDecimals = [999999.9F, 99999.99F, 9999.99F, 999.99F, 99.99F, 9.99F, 0.99F];
        for (int digits = 1; digits <= 7; digits++)
        {
            string text;
            if (float.IsNaN(f) || float.IsInfinity(f))
            {
                return float.IsNaN(f) ? "nan" : ((f > 0) ? "inf" : "-inf");
            }
            if (MathF.Abs(f) < 0.1F || MathF.Abs(f) > maxValueToDisplayWithAllDecimals[0])
            {
                text = FormatG(f, digits);
            }
            else
            {
                int decimals = digits;
                while (MathF.Abs(f) > maxValueToDisplayWithAllDecimals[decimals - 1])
                {
                    decimals--;
                }
                text = f.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
                if (decimals < digits)
                {
                    return text;        // more digits would not be printed either
                }
            }
            if (float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture) == f)
            {
                return text;
            }
        }
        return (MathF.Abs(f) < 0.1F || MathF.Abs(f) > maxValueToDisplayWithAllDecimals[0]) ? FormatG(f, 7) : f.ToString("F7", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// printf %.Ng: N significant digits, trailing zeros removed, exponent with at least two digits
    /// </summary>
    private static string FormatG(float f, int significantDigits)
    {
        if (f == 0)
        {
            return "0";
        }
        int exponent = (int)Math.Floor(Math.Log10(Math.Abs((double)f)));
        double rounded = Math.Round(f / Math.Pow(10, exponent), significantDigits - 1);
        if (Math.Abs(rounded) >= 10)
        {
            exponent++;
        }
        if (exponent < -4 || exponent >= significantDigits)
        {
            string mantissa = (f / Math.Pow(10, exponent)).ToString("F" + (significantDigits - 1).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            if (mantissa.Contains('.'))
            {
                mantissa = mantissa.TrimEnd('0').TrimEnd('.');
            }
            return $"{mantissa}e{((exponent < 0) ? '-' : '+')}{Math.Abs(exponent):00}";
        }
        string fixedText = ((double)f).ToString("F" + Math.Max(0, significantDigits - 1 - exponent).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        return fixedText.Contains('.') ? fixedText.TrimEnd('0').TrimEnd('.') : fixedText;
    }
    #endregion

    #region Variables
    /// <summary>
    /// Make a value storable in a variable (Variable::MakeStorable, src/ObjectModel/Variable.cpp:86-131): objects are refused, also inside arrays
    /// </summary>
    /// <param name="value">Value to store</param>
    /// <exception cref="FakeExpressionException">The value is or contains an object</exception>
    internal static void CheckStorable(object? value)
    {
        switch (value)
        {
            case Dictionary<string, object?>:
                throw new FakeExpressionException("Cannot assign a value of type 'object' to a variable");
            case object?[] array:
                foreach (object? item in array)
                {
                    CheckStorable(item);
                }
                break;
        }
    }

    /// <summary>
    /// Assign an element of an array variable, possibly nested (Variable::AssignIndexed, src/ObjectModel/Variable.cpp:70-79, and
    /// ArrayHandle::InternalAssignIndexed, src/Platform/ArrayHandle.cpp:72-99). The arrays on the path are copied, as MakeUnique does for shared ones
    /// </summary>
    /// <param name="variable">Current value of the variable</param>
    /// <param name="value">Value to assign</param>
    /// <param name="indices">Indices, at least one</param>
    /// <returns>New value of the variable</returns>
    /// <exception cref="FakeExpressionException">The variable is not an array or an index is out of range, with the RRF message</exception>
    internal static object?[] AssignIndexed(object? variable, object? value, uint[] indices)
    {
        if (variable is not object?[] array)
        {
            throw new FakeExpressionException("Expected an array expression");
        }
        CheckStorable(value);
        return AssignIndexed(array, value, indices, 0);
    }

    private static object?[] AssignIndexed(object?[] array, object? value, uint[] indices, int depth)
    {
        uint index = indices[depth];
        if (index >= array.Length)
        {
            throw new FakeExpressionException(ArrayIndexOutOfRange);
        }

        object?[] copy = (object?[])array.Clone();
        if (depth == indices.Length - 1)
        {
            copy[index] = value;
        }
        else if (copy[index] is object?[] inner)
        {
            copy[index] = AssignIndexed(inner, value, indices, depth + 1);
        }
        else
        {
            throw new FakeExpressionException("attempt to index into a non-array");
        }
        return copy;
    }

    /// <summary>
    /// Convert a JSON node of the fake object model to a value with the types of RRF: numbers keep int, uint and float also inside arrays and
    /// objects, unlike <see cref="FakeObjectModel.ToValue"/>, which converts like DSF reads an evaluation result
    /// </summary>
    /// <param name="node">JSON node</param>
    /// <returns>Value</returns>
    internal static object? FromJson(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonArray array:
                return array.Select(FromJson).ToArray();
            case JsonObject obj:
                return obj.ToDictionary(item => item.Key, item => FromJson(item.Value));
            case JsonValue value:
                // A value parsed from JSON holds a JsonElement, a value that the fake has set holds the CLR value (FakeObjectModel.ToNode)
                return value.GetValue<object>() switch
                {
                    JsonElement element => FromJsonElement(element),
                    double d => (float)d,
                    var other => other
                };
            default:
                return null;
        }
    }

    private static object? FromJsonElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => element.TryGetInt32(out int i) ? i : element.TryGetUInt32(out uint u) ? (object)u : (float)element.GetDouble(),
        JsonValueKind.Array => element.EnumerateArray().Select(FromJsonElement).ToArray(),
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(item => item.Name, item => FromJsonElement(item.Value)),
        _ => null
    };

    /// <summary>
    /// Convert the value of an evaluation or variable result to what DSF reads from the packet: RRF writes arrays as JSON
    /// (src/SBC/SbcInterface.cpp:819-835 and :1166-1180), and DSF reads JSON numbers as double and characters as strings
    /// (DSF Link/Protocol/Reader.cs:326-430). Other values are written in binary and keep their type (DataTransfer.cpp:1675-1832)
    /// </summary>
    /// <param name="value">Result of the evaluator</param>
    /// <returns>Value as DSF receives it</returns>
    internal static object? ToSbcResult(object? value) => (value is object?[] array) ? ToJsonValue(array) : value;

    private static object? ToJsonValue(object? value) => Normalize(value) switch
    {
        object?[] array => array.Select(ToJsonValue).ToArray(),
        Dictionary<string, object?> obj => obj.ToDictionary(item => item.Key, item => ToJsonValue(item.Value)),
        int i => (double)i,
        uint u => (double)u,
        ulong ul => (double)ul,
        float f => (double)f,
        char c => c.ToString(),
        var other => other
    };
    #endregion
}
