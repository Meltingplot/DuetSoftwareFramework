using System;
using DuetControlServer.Link.Protocol.Shared;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Fork-only (Meltingplot): the firmware state an expression of a channel refers to, see the identifier handling of RRF's
/// ExpressionParser (ParseIdentifierExpression and GetVariableValue in src/GCodes/GCodeBuffer/ExpressionParser.cpp)
/// </summary>
/// <param name="firmware">Fake firmware that holds the object model and the global variables</param>
/// <param name="gb">G-code buffer of the channel</param>
internal sealed class FakeChannelExpressionContext(FakeFirmware firmware, FakeGCodeBuffer gb) : FakeExpressionContext
{
    /// <inheritdoc/>
    public override bool TryGetVariable(string kind, string name, out object? value)
    {
        switch (kind)
        {
            case "param":
                // RRF keeps the parameters in the variables of the macro frame (ExpressionParser.cpp:2375-2386), the fake keeps them apart
                return gb.VariablesFrame.Parameters.TryGetValue(name, out value);
            case "global":
                return firmware.ObjectModel.TryGetGlobal(name, out value);
            case "var":
                return gb.GetVariables().TryGetValue(name, out value);
            default:
                // job.file.customInfo (ExpressionParser.cpp:2408-2413)
                return firmware.ObjectModel.TryGetValue($"{kind}.{name}", out value);
        }
    }

    /// <inheritdoc/>
    public override bool TryGetObjectModelValue(string path, out object? value) => firmware.ObjectModel.TryGetValue(path, out value);

    /// <inheritdoc/>
    public override object? GetNamedConstant(string name)
    {
        switch (name)
        {
            case "iterations":
                // DSF runs the loops in SBC mode, so RRF has no loop block and GetIterations returns -1 (GCodeMachineState.cpp:358-368,
                // ExpressionParser.cpp:1829-1845). DSF replaces iterations before an expression reaches RRF anyway (Expressions.cs:371-374, :713-728)
                throw new FakeExpressionException("'iterations' used when not inside a loop");

            case "result":
                // ExpressionParser.cpp:1847-1878
                return gb.LastResult switch
                {
                    CodeResult.Ok => 0,
                    CodeResult.Warning or CodeResult.WarningNotSupported => 1,
                    CodeResult.M291Cancelled => -1,
                    _ => 2
                };

            case "line":
                // GetLineNumber is the line number of the code from the SBC (ExpressionParser.cpp:1880-1882, BinaryParser.cpp:72). DSF replaces
                // line before an expression reaches RRF (Expressions.cs:371-374, :713-728), and the fake does not keep the number between codes
                if (gb.CurrentCode is FakeCode code)
                {
                    return (int)(code.LineNumber ?? 0);
                }
                throw new FakeExpressionException($"{GapPrefix}'line' outside of a code is not emulated");

            case "input":
                // RRF keeps the reply of the last M291 (GCodeBuffer::MessageAcknowledged, GCodeBuffer.cpp:1405-1425), the fake does not
                throw new FakeExpressionException($"{GapPrefix}named constant 'input' is not emulated (the fake does not keep the M291 reply)");

            default:
                return base.GetNamedConstant(name);
        }
    }
}
