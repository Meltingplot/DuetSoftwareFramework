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
/// Float value of the expression evaluator with its number of decimal digits: an RRF ExpressionValue of type Float keeps the digit count in
/// param (src/ObjectModel/ObjectModel.h:83-84). RRF uses it when it converts the value to text (GetFloatFormatString,
/// src/RepRapFirmware.cpp:168-204) and sends it to DSF with the value (src/SBC/DataTransfer.cpp:1740-1745)
/// </summary>
/// <param name="Value">Value</param>
/// <param name="Digits">Number of decimal digits; the parser gives 1 to 7 (MaxFloatDigitsDisplayedAfterPoint, src/RepRapFirmware.h:713)</param>
internal readonly record struct RrfFloat(float Value, int Digits)
{
    /// <summary>
    /// The value as RRF converts it to text (ExpressionValue::AppendAsString, src/ObjectModel/ObjectModel.cpp:52-54)
    /// </summary>
    /// <returns>Text</returns>
    public override string ToString() => FakeExpressionEvaluator.AppendAsString(this);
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
/// Files/CodeFile.cs:555, Codes/Handlers/KeywordHandler.cs:139 and :166, Codes/Handlers/MCodeHandler.cs:675, Model/SbcTriggerService.cs:346
/// for every evaluation of a trigger), as the expression of a SetVariable request (var, global and set only get the SBC substitution, KeywordHandler.cs:261 and
/// :279, and set passes the indices of the variable name on, :265; DSF also sends exists(var.x) ? var.x : null when it hides block
/// variables, CodeFile.cs:706), or as a {...} parameter of a G/M/T-code that RRF evaluates when it runs the code
/// (Commands/Generic/Code.cs:246, Expressions.cs:470-480).</item>
/// </list>
/// So the fake firmware needs everything of RRF's ExpressionParser except iterations, line, fileexists() and fileread(). iterations
/// raises the RRF error for use outside a loop (DSF runs the loops), and fileexists()/fileread() raise a gap error
/// (<see cref="FakeExpressionContext.CallSbcFunction"/>).
/// </para>
/// <para>
/// <b>Values</b> are int (Int32), uint (Uint32), ulong (Uint64), <see cref="RrfFloat"/> (Float with its digit count), bool, string, char,
/// null, object?[] (arrays) and Dictionary&lt;string, object?&gt; (object model objects). A value of type float, double or long from the
/// context is treated as a Float with the digit count of <see cref="FallbackDigits"/> and as Uint64. Inside the evaluator, arrays of the
/// object model are kept apart from heap arrays (<see cref="ObjectModelArray"/>), and strings hold one character per UTF-8 byte, because
/// RRF works on the bytes of the text DSF sends (#, indices, take, drop, find and the string length limits count bytes). The result of
/// <see cref="Evaluate"/> has plain arrays and strings again.
/// </para>
/// <para>
/// <b>Not emulated</b>, with an error that starts with <see cref="FakeExpressionContext.GapPrefix"/>: datetime() and DateTime values,
/// fileexists()/fileread() (see above) and object model objects stored in variables. The named constant input is the value of the last
/// M292 that released the channel (:1884-1893, FakeGCodesMessageBox.cs), a test answers boxes with
/// <see cref="FakeFirmwareHost.AnswerMessageBoxes"/>. <b>Known differences</b>: a float of the fake object model or of a global variable
/// (which the fake keeps in its object model as JSON) has no digit count, so it gets the one of <see cref="FallbackDigits"/>; the stack limit
/// "Expression nesting too deep" (:2669-2676) is not checked. Error messages carry the RRF text without a column, like those of SBC evaluation
/// requests (ExpressionParser(gb, text) uses column -1, :93-96). FakeExpressionEvaluatorDiffTests compares the evaluator with the real
/// ExpressionParser on a corpus of expressions.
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
    /// Largest number of decimal digits of a float, MaxFloatDigitsDisplayedAfterPoint (src/RepRapFirmware.h:713). ExpressionValue(float) and
    /// SetFloat(float) give it to a float without another count (src/ObjectModel/ObjectModel.h:83, :153), e.g. pi, a quotient or sin()
    /// </summary>
    internal const int MaxFloatDigits = 7;

    /// <summary>
    /// RadiansToDegrees and DegreesToRadians (src/RepRapFirmware.h:636-637). RRF is built with -fsingle-precision-constant
    /// (Makefiles/Duet3_MB6HC.mk), so 180.0/3.141592653589793 is a float division of float constants
    /// </summary>
    private const float RadiansToDegrees = 180.0F / 3.141592653589793F, DegreesToRadians = 3.141592653589793F / 180.0F;

    /// <summary>
    /// Array of the object model, an ExpressionValue of type ObjectModelArray. RRF treats it like a heap array (HeapArray) except where a function
    /// asks for a HeapArray: min() and max() with one operand (:2073-2081). take(), drop() and ^ copy its elements into a heap array
    /// (:1068-1207, Concat :740-833), and its elements that are arrays are arrays of the object model as well
    /// </summary>
    /// <param name="Items">Elements</param>
    private sealed record ObjectModelArray(object?[] Items);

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
        Start(ToByteString(expression));
        object? result = ParseInternal(true, 0);
        if (checkForExtraCharacters)
        {
            CheckForExtraCharacters();
        }
        return ToExternal(result);
    }

    /// <summary>
    /// Parse an expression without evaluating it, as RRF does with evaluate = false (e.g. for the operand that &amp;&amp; skips).
    /// Identifiers are not looked up, but syntax errors, unknown functions and gaps of the fake firmware are reported
    /// </summary>
    /// <param name="expression">Expression to parse</param>
    /// <exception cref="FakeExpressionException">Failed to parse the expression</exception>
    public void Parse(string expression)
    {
        Start(ToByteString(expression));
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

        string name = ToByteString(shortVarName);
        shortVarName = shortVarName[..indexStart];
        indexStart = name.IndexOf('[');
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
    private void Start(string text) => Start(text, 0, text.Length);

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
                    case RrfFloat f:
                        val = f with { Value = -f.Value };      // keeps the digit count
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
                    case int or RrfFloat:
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
                case object?[] or ObjectModelArray:
                    {
                        // HeapArray case and ApplyObjectModelArrayIndex (:139-161)
                        object?[] array = AsArray(val)!;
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
                    }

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
                if (val is RrfFloat a)
                {
                    // The larger digit count of the two (:529-530, :565-566, :579-580)
                    RrfFloat b = (RrfFloat)val2!;
                    return new RrfFloat(opChar switch { '+' => a.Value + b.Value, '-' => a.Value - b.Value, _ => a.Value * b.Value }, Math.Max(a.Digits, b.Digits));
                }
                {
                    int i1 = (int)val!, i2 = (int)val2!;
                    return unchecked(opChar switch { '+' => i1 + i2, '-' => i1 - i2, _ => i1 * i2 });
                }

            case '/':
                // :588-593
                ConvertToFloat(ref val, evaluate);
                ConvertToFloat(ref val2, evaluate);
                return new RrfFloat(((RrfFloat)val!).Value / ((RrfFloat)val2!).Value, MaxFloatDigits);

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
                        case RrfFloat f1:
                            result = (opChar == '>') ? f1.Value > ((RrfFloat)val2!).Value : f1.Value < ((RrfFloat)val2!).Value;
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
                            case RrfFloat f1:
                                result = f1.Value == ((RrfFloat)val2!).Value;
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
        if (AsArray(val) is object?[] array1 && AsArray(val2) is object?[] array2)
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
    /// Parse a number whose first character is a decimal digit (ParseNumber, :1672-1693): an int if it fits (FitsInInt32), else a uint if it
    /// fits (FitsInUint32), else a float with the digits after the point limited to 1..7. The number is read the way
    /// NumericConverter::Accumulate (RRFLibraries src/General/NumericConverter.cpp:29-288) reads it with AcceptSignedFloat | AcceptHex:
    /// lvalue * 2^twos * 5^fives with a 32-bit lvalue, 0x hex and 0b binary integers without point and exponent, and an exponent of at
    /// most 160 + a digit
    /// </summary>
    private object ParseNumber()
    {
        bool acceptFloat = true, hadDecimalPoint = false, hadExponent = false;
        uint numberBase = 10, lvalue = 0;
        int fives = 0, twos = 0;
        char c = CurrentCharacter();
        char NextChar()
        {
            AdvancePointer();
            return CurrentCharacter();
        }

        // The sign and white space checks of :37-56 never apply, the first character is a digit (ExpressionParser.cpp:290-293)
        if (c == '0')
        {
            // :58-75
            c = NextChar();
            if (char.ToUpperInvariant(c) == 'X')
            {
                numberBase = 16;
                acceptFloat = false;
                c = NextChar();
            }
            else if (char.ToUpperInvariant(c) == 'B')
            {
                numberBase = 2;
                acceptFloat = false;
                c = NextChar();
            }
        }

        // Leading zeros (:77-98)
        while (true)
        {
            if (c == '0')
            {
                    if (hadDecimalPoint)
                {
                    --fives;
                    --twos;
                }
            }
            else if (c == '.' && !hadDecimalPoint && acceptFloat)
            {
                hadDecimalPoint = true;
            }
            else
            {
                break;
            }
            c = NextChar();
        }

        // Digits (:100-236)
        bool overflowed = false;
        while (true)
        {
            if (char.IsAsciiHexDigit(c))
            {
                uint digit = (c <= '9') ? (uint)(c - '0') : (uint)(char.ToUpperInvariant(c) - 'A') + 10;
                if (digit >= numberBase)
                {
                    break;
                }
    
                switch (numberBase)
                {
                    case 2:
                        if (overflowed)
                        {
                            ++twos;
                        }
                        else if (lvalue <= uint.MaxValue / 2)
                        {
                            lvalue = (lvalue << 1) + digit;
                        }
                        else
                        {
                            overflowed = true;
                            ++twos;
                        }
                        break;

                    case 10:
                        if (overflowed)
                        {
                            if (!hadDecimalPoint)
                            {
                                ++fives;
                                ++twos;
                            }
                        }
                        else if (lvalue <= (uint.MaxValue - 9u) / 10u || lvalue <= (uint.MaxValue - digit) / 10u)
                        {
                            lvalue = (lvalue * 10u) + digit;
                            if (hadDecimalPoint)
                            {
                                --fives;
                                --twos;
                            }
                        }
                        else
                        {
                            overflowed = true;
                            uint fivesDigit = (digit + 1u) / 2u;
                            if (lvalue <= (uint.MaxValue - fivesDigit) / 5u)
                            {
                                lvalue = (lvalue * 5u) + fivesDigit;
                                if (hadDecimalPoint)
                                {
                                    --fives;
                                }
                                else
                                {
                                    ++twos;
                                }
                            }
                            else
                            {
                                uint twosDigit = (digit + 4u) / 5u;
                                if (lvalue <= (uint.MaxValue - twosDigit) / 2u)
                                {
                                    lvalue = (lvalue * 2u) + twosDigit;
                                    if (hadDecimalPoint)
                                    {
                                        --twos;
                                    }
                                    else
                                    {
                                        ++fives;
                                    }
                                }
                                else if (!hadDecimalPoint)
                                {
                                    ++fives;
                                    ++twos;
                                }
                            }
                        }
                        break;

                    default:
                        if (overflowed)
                        {
                            twos += 4;
                        }
                        else if (lvalue <= uint.MaxValue / 16)
                        {
                            lvalue = (lvalue << 4) + digit;
                        }
                        else
                        {
                            overflowed = true;
                            if (lvalue <= uint.MaxValue / 8)
                            {
                                lvalue = (lvalue << 3) | ((digit + 1u) >> 1);
                                ++twos;
                            }
                            else if (lvalue <= uint.MaxValue / 4)
                            {
                                lvalue = (lvalue << 2) | ((digit + 2u) >> 2);
                                twos += 2;
                            }
                            else if (lvalue <= uint.MaxValue / 2)
                            {
                                lvalue = (lvalue << 1) | ((digit + 4u) >> 3);
                                twos += 3;
                            }
                            else
                            {
                                twos += 4;
                            }
                        }
                        break;
                }
            }
            else if (c == '.' && !hadDecimalPoint && acceptFloat)
            {
                hadDecimalPoint = true;
            }
            else
            {
                break;
            }
            c = NextChar();
        }

        // Exponent (:243-285). "E or e not followed by a number" is the only way Accumulate can fail here (ExpressionParser.cpp:1676-1679)
        if (acceptFloat && char.ToUpperInvariant(c) == 'E')
        {
            c = NextChar();
            bool expNegative = c == '-';
            if (expNegative || c == '+')
            {
                c = NextChar();
            }
            if (!IsDigit(c))
            {
                throw new FakeExpressionException("expected exponent digits");
            }

            hadExponent = true;
            uint exponent = 0;
            while (IsDigit(c))
            {
                if (exponent < 160)
                {
                    exponent = (10u * exponent) + (uint)(c - '0');
                }
                c = NextChar();
            }
            twos += expNegative ? -(int)exponent : (int)exponent;
            fives += expNegative ? -(int)exponent : (int)exponent;
        }

        // FitsInInt32 and FitsInUint32 (:290-301), isNegative stays false
        if (!hadDecimalPoint && !hadExponent && twos == 0 && fives == 0)
        {
            return (lvalue <= int.MaxValue) ? (int)lvalue : lvalue;
        }

        // GetFloat (:328-363) and GetDigitsAfterPoint (:365-371)
        double dvalue = lvalue;
        int tens = Math.Min(twos, fives);
        while (tens < 0 && dvalue != 0.0)
        {
            int power = Math.Min(-tens, PowersOfTen.Length - 1);
            dvalue /= PowersOfTen[power];
            tens += power;
        }
        while (tens > 0 && !double.IsInfinity(dvalue))
        {
            int power = Math.Min(tens, PowersOfTen.Length - 1);
            dvalue *= PowersOfTen[power];
            tens -= power;
        }
        if (fives > twos)
        {
            dvalue *= 5;
        }
        else
        {
            for (int n = fives; n < twos && !double.IsInfinity(dvalue); ++n)
            {
                dvalue *= 2;
            }
        }
        int digitsAfterPoint = Math.Min(fives, twos);
        return new RrfFloat((float)dvalue, Math.Clamp((digitsAfterPoint < 0) ? -digitsAfterPoint : 0, 1, MaxFloatDigits));
    }

    /// <summary>
    /// PowersOfTen of NumericConverter.cpp:313-326
    /// </summary>
    private static readonly double[] PowersOfTen = [1.0, 10.0, 100.0, 1000.0, 10000.0, 100000.0, 1000000.0, 10000000.0, 100000000.0, 1000000000.0, 10000000000.0];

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
                "pi" => new RrfFloat(MathF.PI, MaxFloatDigits),     // SetFloat(Pi) (:1825-1827), Pi is (float)3.141592653589793 (src/RepRapFirmware.h:634)
                "iterations" or "line" or "result" or "input" => NormalizeVariable(_context.GetNamedConstant(name)),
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
            return EndOfSelector(NormalizeObjectModel(value), wantArrayLength, wantExists);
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
                parent = NormalizeObjectModel(child);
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

                case object?[] or ObjectModelArray:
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
            object?[] or ObjectModelArray => AsArray(value)!.Length,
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
                val = NormalizeVariable(val);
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
            val = NormalizeVariable(val);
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
                    case RrfFloat f:
                        return f with { Value = MathF.Abs(f.Value) };      // the digit count stays (:1945-1947)
                    default:
                        if (evaluate)
                        {
                            throw new FakeExpressionException("expected numeric operand");
                        }
                        return 0;
                }

            // These give a float with 7 digits (:1957-2019, :2269-2279). The fake uses .NET's MathF, the board newlib's libm, so the last bit of
            // a result may differ
            case "sin":
                return new RrfFloat(MathF.Sin(FloatOperand(rslt, evaluate)), MaxFloatDigits);
            case "cos":
                return new RrfFloat(MathF.Cos(FloatOperand(rslt, evaluate)), MaxFloatDigits);
            case "tan":
                return new RrfFloat(MathF.Tan(FloatOperand(rslt, evaluate)), MaxFloatDigits);
            case "asin":
                return new RrfFloat(MathF.Asin(FloatOperand(rslt, evaluate)), MaxFloatDigits);
            case "acos":
                return new RrfFloat(MathF.Acos(FloatOperand(rslt, evaluate)), MaxFloatDigits);
            case "atan":
                return new RrfFloat(MathF.Atan(FloatOperand(rslt, evaluate)), MaxFloatDigits);

            case "atan2":
                {
                    float y = FloatOperand(rslt, evaluate);
                    float x = FloatOperand(GetNextOperand(evaluate), evaluate);
                    return new RrfFloat(MathF.Atan2(y, x), MaxFloatDigits);
                }

            case "degrees":
                return new RrfFloat(FloatOperand(rslt, evaluate) * RadiansToDegrees, MaxFloatDigits);
            case "radians":
                return new RrfFloat(FloatOperand(rslt, evaluate) * DegreesToRadians, MaxFloatDigits);
            case "sqrt":
                return new RrfFloat(MathF.Sqrt(FloatOperand(rslt, evaluate)), MaxFloatDigits);
            case "square":
                {
                    // fsquare keeps the digit count of the operand (:2022-2025)
                    ConvertToFloat(ref rslt, evaluate);
                    RrfFloat f = (RrfFloat)rslt!;
                    return f with { Value = f.Value * f.Value };
                }
            case "isnan":
                return float.IsNaN(FloatOperand(rslt, evaluate));
            case "exp":
                return new RrfFloat(MathF.Exp(FloatOperand(rslt, evaluate)), MaxFloatDigits);
            case "log":
                return new RrfFloat(MathF.Log(FloatOperand(rslt, evaluate)), MaxFloatDigits);

            case "floor":
            case "ceil":
            case "round":
                {
                    // :2032-2047: int if the result fits into an int32, else the float with the digit count of the operand. round uses rintf,
                    // which rounds half to even
                    ConvertToFloat(ref rslt, evaluate);
                    RrfFloat operand = (RrfFloat)rslt!;
                    float f = name switch
                    {
                        "floor" => MathF.Floor(operand.Value),
                        "ceil" => MathF.Ceiling(operand.Value),
                        _ => MathF.Round(operand.Value, MidpointRounding.ToEven)
                    };
                    return (f < int.MaxValue && f >= int.MinValue) ? (object)(int)f : operand with { Value = f };
                }

            case "mod":
                {
                    // :2049-2067
                    object? next = GetNextOperand(evaluate);
                    BalanceNumericTypes(ref rslt, ref next, evaluate);
                    if (rslt is RrfFloat f)
                    {
                        return f with { Value = f.Value % ((RrfFloat)next!).Value };       // C# % on floats is fmodf, the digits stay those of the first operand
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
                    return evaluate ? NormalizeVariable(_context.CallSbcFunction(name, [ToExternal(rslt)])) : false;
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
                    return NormalizeVariable(_context.CallSbcFunction(name, [ToExternal(rslt), offset, length, delimiter]));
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
                    float result = MathF.Pow(((RrfFloat)rslt!).Value, ((RrfFloat)next!).Value);
                    if (integerResult && result < int.MaxValue && result >= int.MinValue)
                    {
                        return (int)MathF.Round(result, MidpointRounding.ToEven);      // lrintf
                    }
                    return new RrfFloat(result, MaxFloatDigits);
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
                        case object?[] or ObjectModelArray:
                            {
                                // Both give a new heap array (:1072-1108, :1135-1171)
                                object?[] array = AsArray(rslt)!;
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
            // Only a heap array, an array of the object model gives the error (:2073-2081)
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
                result = array[0];
            }
            for (int i = 1; i < array.Length; i++)
            {
                object? next = array[i];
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
        if (v1 is RrfFloat r1)
        {
            RrfFloat r2 = (RrfFloat)v2!;
            float f1 = r1.Value, f2 = r2.Value;
            v1 = new RrfFloat(isMax ? ((float.IsNaN(f1) || f1 > f2) ? f1 : f2) : ((float.IsNaN(f1) || f1 < f2) ? f1 : f2), Math.Max(r1.Digits, r2.Digits));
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
    /// Treat the scalar types that the fake object model and the callers may hand out like their RRF counterparts: float and double as a Float
    /// with the digit count of <see cref="FallbackDigits"/>, long as Uint64
    /// </summary>
    private static object? Normalize(object? value) => value switch
    {
        float f => new RrfFloat(f, FallbackDigits(f)),
        double d => new RrfFloat((float)d, FallbackDigits((float)d)),
        long l => (ulong)l,
        _ => value
    };

    /// <summary>
    /// Bring a value of the object model into the evaluator: scalars as <see cref="Normalize"/> does, strings as byte strings, and arrays as
    /// <see cref="ObjectModelArray"/>, also nested ones (an element of an ObjectModelArray entry is an ObjectModelArray again when it is an
    /// array, e.g. move.axes[0].workplaceOffsets). Objects stay, the evaluator asks the context for their members
    /// </summary>
    private static object? NormalizeObjectModel(object? value) => value switch
    {
        string s => ToByteString(s),
        object?[] array => new ObjectModelArray(array.Select(NormalizeObjectModel).ToArray()),
        _ => Normalize(value)
    };

    /// <summary>
    /// Bring the value of a variable, a parameter or a named constant into the evaluator: like <see cref="NormalizeObjectModel"/>, but arrays
    /// stay heap arrays, as Variable::MakeStorable makes them (src/ObjectModel/Variable.cpp:86-131)
    /// </summary>
    private static object? NormalizeVariable(object? value) => value switch
    {
        string s => ToByteString(s),
        object?[] array => array.Select(NormalizeVariable).ToArray(),
        _ => Normalize(value)
    };

    /// <summary>
    /// Turn a value of the evaluator back into the form its callers use: strings as .NET strings again, and every array as object?[].
    /// Floats stay <see cref="RrfFloat"/>
    /// </summary>
    private static object? ToExternal(object? value) => value switch
    {
        string s => FromByteString(s),
        object?[] array => array.Select(ToExternal).ToArray(),
        ObjectModelArray array => array.Items.Select(ToExternal).ToArray(),
        _ => value
    };

    /// <summary>
    /// The elements of a heap array or an array of the object model, else null
    /// </summary>
    private static object?[]? AsArray(object? value) => value switch
    {
        object?[] array => array,
        ObjectModelArray array => array.Items,
        _ => null
    };

    /// <summary>
    /// RRF handles strings as bytes: # counts bytes, find() returns a byte offset, take() and drop() cut bytes, and a string expression holds at
    /// most <see cref="MaxStringExpressionLength"/> bytes. The evaluator therefore holds one char per UTF-8 byte
    /// </summary>
    private static string ToByteString(string text)
    {
        foreach (char c in text)
        {
            if (c >= 0x80)
            {
                return Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(text));
            }
        }
        return text;
    }

    private static string FromByteString(string text)
    {
        foreach (char c in text)
        {
            if (c >= 0x80)
            {
                return Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(text));
            }
        }
        return text;
    }

    private static bool IsUint64(object? value) => value is ulong;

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

        if (val1 is RrfFloat)
        {
            ConvertToFloat(ref val2, evaluate);
        }
        else if (val2 is RrfFloat)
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
        else if (val1 is RrfFloat)
        {
            ConvertToFloat(ref val2, evaluate);
        }
        else if (val2 is RrfFloat)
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
    /// Convert a numeric value to a Float (ConvertToFloat, :1461-1490): a Float keeps its digit count, the others get 1
    /// </summary>
    internal static void ConvertToFloat(ref object? val, bool evaluate)
    {
        val = Normalize(val) switch
        {
            RrfFloat f => f,
            uint u => new RrfFloat(u, 1),
            ulong ul => new RrfFloat(ul, 1),
            int i => new RrfFloat(i, 1),
            _ => evaluate ? throw new FakeExpressionException("expected numeric operand") : new RrfFloat(0.0F, 1)
        };
    }

    private static float FloatOperand(object? val, bool evaluate)
    {
        ConvertToFloat(ref val, evaluate);
        return ((RrfFloat)val!).Value;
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
            case object?[] or ObjectModelArray:
                val = AsArray(val)!.Length;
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
    private static bool CanIndexOrCount(object? value) => value is string or object?[] or ObjectModelArray;

    /// <summary>
    /// Convert a value to a string like ExpressionValue::AppendAsString (src/ObjectModel/ObjectModel.cpp:30-200): a float with the format of
    /// GetFloatFormatString for its digit count (src/ObjectModel/ObjectModel.h:181), arrays of both kinds with quoted strings and characters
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
        RrfFloat f => FormatFloat(f.Value, f.Digits),
        object?[] or ObjectModelArray => "[" + string.Join(",", AsArray(value)!.Select(item => AppendAsString(item, true))) + "]",
        Dictionary<string, object?> => "{object}",
        DateTime => throw new FakeExpressionException($"{FakeExpressionContext.GapPrefix}datetime() and DateTime values are not emulated"),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        object other => other.ToString() ?? string.Empty
    };

    /// <summary>
    /// Smallest digit count from 1 to 7 whose text gives the float back, else 7. A float of the fake object model or of a global variable has no
    /// digit count (the fake keeps them in JSON), so it gets this one
    /// </summary>
    internal static int FallbackDigits(float f)
    {
        for (int digits = 1; digits < MaxFloatDigits; digits++)
        {
            if (float.TryParse(FormatFloat(f, digits), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) && parsed == f)
            {
                return digits;
            }
        }
        return MaxFloatDigits;
    }

    /// <summary>
    /// MaxValueToDisplayWithAllDecimals of GetFloatFormatString (src/RepRapFirmware.cpp:175)
    /// </summary>
    private static readonly float[] MaxValueToDisplayWithAllDecimals = [999999.9F, 99999.99F, 9999.99F, 999.99F, 99.99F, 9.99F, 0.99F];

    /// <summary>
    /// Format a float as str.catf(GetFloatFormatString(), (double)fVal) does (src/ObjectModel/ObjectModel.cpp:52-54): GetFloatFormatString
    /// (src/RepRapFirmware.cpp:167-204) picks %.Ng for values below 0.1 or above 999999.9 and else %.Nf with fewer decimals for larger values,
    /// and RRFLibraries' printf prints it (FormattedPrinter::PrintFloat, src/General/SafeVsnprintf.cpp:427-553), which is not the C library's
    /// </summary>
    internal static string FormatFloat(float val, int digits)
    {
        if (digits == 0 || digits > MaxFloatDigits)
        {
            digits = MaxFloatDigits;
        }
        if (MathF.Abs(val) < 0.1F || MathF.Abs(val) > MaxValueToDisplayWithAllDecimals[0])
        {
            return PrintFloat(val, 'g', digits);
        }
        while (MathF.Abs(val) > MaxValueToDisplayWithAllDecimals[digits - 1])
        {
            --digits;
        }
        return PrintFloat(val, 'f', digits);
    }

    /// <summary>
    /// FormattedPrinter::PrintFloat for %.Nf and %.Ng without flags and width (SafeVsnprintf.cpp:427-553). Unlike the C library it prints
    /// "+inf", keeps the trailing zeros of %g, uses %f for %g from the exponent -3 up to N + 3, writes the exponent without leading zeros and
    /// rounds half to even (llrint). RRFLibraries is built with -fsingle-precision-constant (Makefiles/SAME70.mk:35), so the constant
    /// 0.00001 of :461 is the float one
    /// </summary>
    private static string PrintFloat(double d, char formatLetter, int printLimit)
    {
        if (double.IsNaN(d))
        {
            return "nan";
        }
        if (double.IsInfinity(d))
        {
            return double.IsNegative(d) ? "-inf" : "+inf";
        }

        double ud = Math.Abs(d);
        if (ud > long.MaxValue && formatLetter == 'f')
        {
            formatLetter = 'e';
        }

        int exponent = 0;
        if (formatLetter is 'e' or 'g' && ud != 0.0)
        {
            while (ud >= 100000.0)
            {
                ud /= 100000.0;
                exponent += 5;
            }
            while (ud >= 10.0)
            {
                ud /= 10.0;
                ++exponent;
            }
            while (ud < (double)0.00001F)
            {
                ud *= 100000.0;
                exponent -= 5;
            }
            while (ud < 1.0)
            {
                ud *= 10.0;
                --exponent;
            }
        }

        if (formatLetter == 'g')
        {
            if (exponent >= -3 && exponent <= printLimit + 3)
            {
                formatLetter = 'f';
                ud = Math.Abs(d);
                printLimit = Math.Max(printLimit - exponent - 1, 0);
            }
            else
            {
                formatLetter = 'e';
            }
        }

        int digitsAfterPoint = 0;
        long limit = 10;
        while (digitsAfterPoint < printLimit && ud < (double)(long.MaxValue / 10) && limit <= long.MaxValue / 10)
        {
            ud *= 10.0;
            limit *= 10;
            ++digitsAfterPoint;
        }

        long u = (long)Math.Round(ud, MidpointRounding.ToEven);     // llrint
        StringBuilder text = new();
        if (formatLetter == 'e')
        {
            if (u >= limit)
            {
                u /= 10;
                ++exponent;
            }
            text.Insert(0, Math.Abs(exponent).ToString(CultureInfo.InvariantCulture)).Insert(0, (exponent < 0) ? "e-" : "e+");
        }

        if (digitsAfterPoint == 0)
        {
            --digitsAfterPoint;
        }
        do
        {
            if (digitsAfterPoint == 0)
            {
                text.Insert(0, '.');
            }
            --digitsAfterPoint;
            text.Insert(0, (char)('0' + (int)(u % 10)));
            u /= 10;
        }
        while (u != 0 || digitsAfterPoint >= 0);

        return double.IsNegative(d) ? "-" + text : text.ToString();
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
    /// (DSF Link/Protocol/Reader.cs:327-431). Other values are written in binary and keep their type (DataTransfer.cpp:1675-1832)
    /// </summary>
    /// <param name="value">Result of the evaluator</param>
    /// <returns>Value as DSF receives it</returns>
    internal static object? ToSbcResult(object? value) => value switch
    {
        object?[] array => ToJsonValue(array),
        RrfFloat f => f.Value,
        _ => value
    };

    private static object? ToJsonValue(object? value) => Normalize(value) switch
    {
        object?[] array => array.Select(ToJsonValue).ToArray(),
        Dictionary<string, object?> obj => obj.ToDictionary(item => item.Key, item => ToJsonValue(item.Value)),
        int i => (double)i,
        uint u => (double)u,
        ulong ul => (double)ul,
        RrfFloat f => (double)f.Value,
        char c => c.ToString(),
        var other => other
    };
    #endregion
}
