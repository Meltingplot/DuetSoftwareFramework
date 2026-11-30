using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.Commands;

namespace UnitTests.Chx;

/// <summary>
/// An expression of a G-code file in the form DSF passes it on (before DSF replaces SBC fields, iterations, line and its own functions)
/// </summary>
/// <param name="File">File relative to <see cref="ChxConfig.Directory"/></param>
/// <param name="Line">Line number</param>
/// <param name="Source">Where the expression comes from, e.g. "if", "set index" or "M291 P"</param>
/// <param name="Text">Expression text</param>
internal sealed record ChxExpression(string File, long Line, string Source, string Text);

/// <summary>
/// Fork-only (Meltingplot): extract the expressions of a G-code file of the lab printer's configuration as DSF reads them. The file is parsed with the code parser of
/// DSF (DuetAPI Code.ParseAsync with a file buffer like DSF Files/CodeFile.cs:74 and :410), so comments are already removed, and each code is split like DSF does:
/// <list type="bullet">
/// <item>if, elif, while: the whole keyword argument (CodeFile.cs:555, Expressions.cs:455-462)</item>
/// <item>var, global, set: the text after the first '=' (KeywordHandler.cs:261, Expressions.cs:449-454), and for set every index expression
/// of the variable name, which RRF evaluates on its own (SbcInterface.cpp:1086-1125 in RRF)</item>
/// <item>echo: the file name of a redirection (KeywordHandler.cs:69-137) and each comma-separated expression (Expressions.cs:100-180, :427-440)</item>
/// <item>abort: the keyword argument if there is one (Expressions.cs:442-446)</item>
/// <item>G/M/T-codes: each parameter that is an expression, braces included, as RRF gets it (Expressions.cs:465-480)</item>
/// </list>
/// </summary>
internal static class ChxExpressionExtractor
{
    /// <summary>
    /// Extract the expressions of a file
    /// </summary>
    /// <param name="file">File relative to <see cref="ChxConfig.Directory"/></param>
    /// <param name="parserErrors">Errors of the DSF code parser, which ends the file like it ends a macro in DSF</param>
    /// <returns>Expressions of the file</returns>
    public static async Task<List<ChxExpression>> ExtractAsync(string file, List<string> parserErrors)
    {
        List<ChxExpression> result = [];
        await using FileStream stream = new(Path.Combine(ChxConfig.Directory, file), FileMode.Open, FileAccess.Read);
        CodeParserBuffer buffer = new(8192, true) { EnforceLineNumbers = true };
        Code code = new();
        while (buffer.GetPosition(stream) < stream.Length)
        {
            code.Reset();
            try
            {
                if (!await Code.ParseAsync(stream, code, buffer))
                {
                    continue;
                }
            }
            catch (CodeParserException e)
            {
                parserErrors.Add($"{file}:{code.LineNumber}: {e.Message}");
                break;
            }
            AddExpressions(file, code, result);
        }
        return result;
    }

    private static void AddExpressions(string file, Code code, List<ChxExpression> result)
    {
        long line = code.LineNumber ?? 0;
        void add(string source, string text)
        {
            text = text.Trim();
            if (text.Length > 0)
            {
                result.Add(new ChxExpression(file, line, source, text));
            }
        }

        if (code.Type == CodeType.Keyword)
        {
            string argument = code.KeywordArgument ?? string.Empty;
            switch (code.Keyword)
            {
                case KeywordType.If:
                    add("if", argument);
                    break;

                case KeywordType.ElseIf:
                    add("elif", argument);
                    break;

                case KeywordType.While:
                    add("while", argument);
                    break;

                case KeywordType.Abort:
                    add("abort", argument);
                    break;

                case KeywordType.Var:
                case KeywordType.Global:
                case KeywordType.Set:
                    {
                        int equalsIndex = argument.IndexOf('=');
                        if (equalsIndex < 0)
                        {
                            break;
                        }
                        string keyword = code.Keyword.ToString().ToLowerInvariant();
                        if (code.Keyword == KeywordType.Set)
                        {
                            foreach (string index in GetIndexExpressions(argument[..equalsIndex]))
                            {
                                add("set index", index);
                            }
                        }
                        add(keyword, argument[(equalsIndex + 1)..]);
                        break;
                    }

                case KeywordType.Echo:
                    {
                        string echoArgument = argument.TrimStart();
                        if (echoArgument.StartsWith('>'))
                        {
                            echoArgument = echoArgument.TrimStart('>').TrimStart();
                            int end = GetRedirectionEnd(echoArgument);
                            add("echo file", echoArgument[..end]);
                            echoArgument = echoArgument[end..];
                        }
                        foreach (string expression in SplitExpression(echoArgument))
                        {
                            add("echo", expression);
                        }
                        break;
                    }
            }
        }
        else if (code.Type is CodeType.GCode or CodeType.MCode or CodeType.TCode)
        {
            string codeName = code.Type switch
            {
                CodeType.GCode => "G",
                CodeType.MCode => "M",
                _ => "T"
            } + ((code.MajorNumber is int major) ? major.ToString() : string.Empty) + ((code.MinorNumber >= 0) ? "." + code.MinorNumber : string.Empty);
            foreach (CodeParameter parameter in code.Parameters)
            {
                if (parameter.IsExpression)
                {
                    add($"{codeName} {parameter.Letter}", (string)parameter!);
                }
            }
        }
    }

    /// <summary>
    /// Get the contents of the top-level square brackets of a variable name
    /// </summary>
    private static IEnumerable<string> GetIndexExpressions(string varName)
    {
        int depth = 0, start = 0;
        bool inString = false;
        for (int i = 0; i < varName.Length; i++)
        {
            char c = varName[i];
            if (inString)
            {
                inString = c != '"';
            }
            else if (c == '"')
            {
                inString = true;
            }
            else if (c == '[')
            {
                if (depth++ == 0)
                {
                    start = i + 1;
                }
            }
            else if (c == ']' && depth > 0 && --depth == 0)
            {
                yield return varName[start..i];
            }
        }
    }

    /// <summary>
    /// Find the end of the file name of an echo redirection, see KeywordHandler.cs:77-134
    /// </summary>
    private static int GetRedirectionEnd(string argument)
    {
        int numCurlyBraces = 0;
        bool inSingleQuotes = false, startedSingleQuote = false, inDoubleQuotes = false;
        for (int i = 0; i < argument.Length; i++)
        {
            char c = argument[i];
            bool isComplete = false;
            if (inSingleQuotes)
            {
                if (c == '\'' && !startedSingleQuote)
                {
                    inSingleQuotes = false;
                    isComplete = numCurlyBraces == 0;
                }
                startedSingleQuote = false;
            }
            else if (inDoubleQuotes)
            {
                if (c == '"')
                {
                    inDoubleQuotes = false;
                    isComplete = numCurlyBraces == 0;
                }
            }
            else if (c == '\'')
            {
                inSingleQuotes = startedSingleQuote = true;
            }
            else if (c == '"')
            {
                inDoubleQuotes = true;
            }
            else if (c == '{')
            {
                numCurlyBraces++;
            }
            else if (c == '}')
            {
                numCurlyBraces--;
                isComplete = numCurlyBraces == 0;
            }
            else if (char.IsWhiteSpace(c))
            {
                isComplete = numCurlyBraces == 0;
            }

            if (isComplete)
            {
                return i + 1;
            }
        }
        return argument.Length;
    }

    /// <summary>
    /// Split a comma-separated list of expressions at the top level, see Expressions.SplitExpression (Expressions.cs:100-180)
    /// </summary>
    internal static IEnumerable<string> SplitExpression(string expression)
    {
        int depth = 0;
        StringBuilder current = new();
        bool inSingleQuotes = false, inDoubleQuotes = false;
        char lastC = '\0';
        for (int i = 0; i < expression.Length; i++)
        {
            char c = expression[i];
            if (inSingleQuotes)
            {
                if (lastC != '\'' && c == '\'')
                {
                    inSingleQuotes = false;
                }
                current.Append(c);
            }
            else if (inDoubleQuotes)
            {
                current.Append(c);
                if (c == '"')
                {
                    if (i + 1 < expression.Length && expression[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inDoubleQuotes = false;
                    }
                }
            }
            else if (c == '\'')
            {
                inSingleQuotes = true;
                current.Append(c);
            }
            else if (c == '"')
            {
                inDoubleQuotes = true;
                current.Append(c);
            }
            else if (c == ',' && depth == 0)
            {
                yield return current.ToString().Trim();
                current.Clear();
            }
            else
            {
                if (c is '{' or '[' or '(')
                {
                    depth++;
                }
                else if (c is '}' or ']' or ')')
                {
                    depth--;
                }
                current.Append(c);
            }
            lastC = c;
        }

        if (current.Length > 0)
        {
            yield return current.ToString().Trim();
        }
    }
}
