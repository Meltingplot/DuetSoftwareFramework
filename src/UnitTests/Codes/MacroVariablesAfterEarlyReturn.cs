using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using NUnit.Framework;
using UnitTests.FakeFirmware;

namespace UnitTests.Codes;

/// <summary>
/// Local variables of a macro that returns early with M99 while the read-ahead of DSF has already reached the end of a block with local variables
/// </summary>
/// <remarks>
/// <para>
/// A var opens a block that lives until the indentation drops below it or the file ends (CodeFile.AddLocalVariable, CodeFile.ExpectLocalVariable).
/// MacroFile reads ahead up to BufferedMacroCodes codes (MacroFile.cs:401). When the read-ahead gets to the end of such a block, it waits for the
/// codes read so far (CodeFile.ReadCodeAsync) and then ends the block, which deletes its variables in RRF because macros are not rewindable
/// (CodeFile.EndCodeBlockAsync, DeleteLocalVariablesAsync).
/// </para>
/// <para>
/// One of the codes it waited for can be an M99. In SBC mode RRF executes it with GCodeBuffer::AbortFile(false) (RRF GCodes.cpp:3894-3903), which
/// pops the frame of the macro and its variables (GCodeBuffer.cpp:1207-1225, :1178-1197) before it asks DSF to abort the file. DSF closes the macro
/// (Processor.FilesAborted, MacroFile.Abort) and the wait ends. RRF deletes a local variable in the current frame (SbcInterface.cpp:1225-1267,
/// GCodeBuffer::GetVariables), which is then the frame of the caller, so deleting the variables of the closed macro deleted the ones of the caller
/// with the same names and the caller failed with "unknown variable".
/// </para>
/// <para>
/// The firmware frames, the M99 abort and the delete request are emulated by the fake firmware (FakeGCodeBuffer.AbortFile, PopState, GetVariables,
/// FakeFirmware DeleteLocalVariable). The tests record the variables of the current frame when each G4 runs, so they show the values that the
/// codes of the caller see.
/// </para>
/// </remarks>
[TestFixture]
public class MacroVariablesAfterEarlyReturn
{
    private FakeFirmwareHost _host = null!;

    /// <summary>
    /// Variables the tests look at
    /// </summary>
    private static readonly string[] VariableNames = ["tool", "speed", "depth"];

    /// <summary>
    /// G4 codes in the order RRF executed them, each with the local variables of the current frame when it ran
    /// </summary>
    private readonly List<(string Code, Dictionary<string, object?> Variables)> _dwells = [];

    [SetUp]
    public async Task SetUp()
    {
        _host = await FakeFirmwareHost.StartAsync();
        _dwells.Clear();
        _host.Firmware.OnCode("G4", code =>
        {
            // Called with the firmware locked, which TryGetLocalVariable takes again on the same thread
            Dictionary<string, object?> variables = [];
            foreach (string name in VariableNames)
            {
                if (_host.Firmware.TryGetLocalVariable(CodeChannel.HTTP, name, out object? value))
                {
                    variables[name] = value;
                }
            }
            lock (_dwells)
            {
                _dwells.Add((code.Text, variables));
            }
            return null;
        });
    }

    [TearDown]
    public async Task TearDown() => await _host.DisposeAsync();

    /// <summary>
    /// Error messages that DSF output to the object model, e.g. for a failed condition while reading a macro (MacroFile.cs:424-425)
    /// </summary>
    private async Task<string[]> ErrorMessagesAsync()
    {
        using (await _host.Model.AccessReadOnlyAsync())
        {
            return [.. _host.Model.Messages.Where(message => message.Type == MessageType.Error).Select(message => message.Content)];
        }
    }

    /// <summary>
    /// Codes that RRF executed on the HTTP channel
    /// </summary>
    private string[] Executed() => [.. _host.Firmware.GetExecutedCodes(CodeChannel.HTTP).Select(code => code.Text)];

    /// <summary>
    /// Local variables of the current frame when the given G4 ran
    /// </summary>
    private Dictionary<string, object?>[] VariablesAt(string code)
    {
        lock (_dwells)
        {
            return [.. _dwells.Where(dwell => dwell.Code == code).Select(dwell => dwell.Variables)];
        }
    }

    /// <summary>
    /// Variables as the fake firmware stores numbers, which it evaluates as double
    /// </summary>
    private static Dictionary<string, object?> Vars(params (string Name, double Value)[] variables) => variables.ToDictionary(variable => variable.Name, variable => (object?)variable.Value);

    [Test]
    public async Task FileLevelVariableOfTheCallerAfterM99InABlock()
    {
        // The read-ahead of callee.g reads G4 P2 after the M99 and then the end of the file, which ends the block of "var tool"
        _host.WriteMacro("callee.g", "var tool = 2\nif true\n  M99\nG4 P2\n");
        _host.WriteMacro("caller.g", "var tool = 1\nM98 P\"callee.g\"\nif var.tool == 1\n  G4 P3\nG4 P4\nG4 P5\nif var.tool == 1\n  G4 P6\nG4 P{var.tool}\n");

        Assert.That(await _host.ExecuteAsync("M98 P\"caller.g\""), Is.EqualTo("\n"));
        Assert.That(await ErrorMessagesAsync(), Is.Empty);
        Assert.That(Executed(), Is.EqualTo(new[] { "M98 P\"caller.g\"", "M98 P\"callee.g\"", "M99", "G4 P3", "G4 P4", "G4 P5", "G4 P6", "G4 P{var.tool}" }));
        foreach (string code in new[] { "G4 P3", "G4 P4", "G4 P5", "G4 P6", "G4 P{var.tool}" })
        {
            Assert.That(VariablesAt(code), Is.EqualTo(new[] { Vars(("tool", 1)) }), code);
        }
        Assert.That(_host.Firmware.GetStackDepth(CodeChannel.HTTP), Is.Zero);
    }

    [TestCase("var tool = 2\nvar speed = 20\nif true\n  var depth = 3\n  if var.depth == 3\n    M99\n", new[] { "M99" },
        TestName = "M99 as the last code of the file in a nested block")]
    [TestCase("var tool = 2\nvar speed = 20\nif true\n  var depth = 3\n  if var.depth == 3\n    M99\n  G4 P21\nG4 P22\n", new[] { "M99" },
        TestName = "M99 in a nested block followed by codes at lower indentation")]
    [TestCase("var tool = 2\nvar speed = 20\nwhile true\n  var depth = 3\n  if iterations == 1\n    M99\n  G4 P21\n", new[] { "G4 P21", "M99" },
        TestName = "M99 in the second iteration of a loop at the end of the file")]
    public async Task SameNameVariablesOfTheCallerAfterM99InANestedBlock(string callee, string[] calleeCodes)
    {
        // With the M99 as the last code, the end of the file ends all blocks at once. With codes after it, the lower indentation ends the block of "var depth".
        // In the loop, the end of the file ends the block of "var depth" before the loop restarts
        _host.WriteMacro("callee.g", callee);
        _host.WriteMacro("caller.g", "var tool = 1\nvar speed = 10\nvar depth = 30\nM98 P\"callee.g\"\nif var.tool == 1 && var.speed == 10 && var.depth == 30\n  G4 P3\nG4 P4\n");

        Assert.That(await _host.ExecuteAsync("M98 P\"caller.g\""), Is.EqualTo("\n"));
        Assert.That(await ErrorMessagesAsync(), Is.Empty);
        Assert.That(Executed(), Is.EqualTo(new[] { "M98 P\"caller.g\"", "M98 P\"callee.g\"" }.Concat(calleeCodes).Concat(["G4 P3", "G4 P4"])));
        Assert.That(VariablesAt("G4 P3"), Is.EqualTo(new[] { Vars(("tool", 1), ("speed", 10), ("depth", 30)) }));
        Assert.That(VariablesAt("G4 P4"), Is.EqualTo(new[] { Vars(("tool", 1), ("speed", 10), ("depth", 30)) }));
        Assert.That(_host.Firmware.GetStackDepth(CodeChannel.HTTP), Is.Zero);
    }

    [Test]
    public async Task VariablesOfACalleeThatRunsToItsEnd()
    {
        // Without M99 the callee still deletes the variables of each block it ends in its own frame: each loop iteration declares "speed" again,
        // and after the loop the callee no longer sees it. The caller keeps its own variables of the same names
        _host.WriteMacro("callee.g", "var tool = 2\nwhile iterations < 2\n  var speed = 20 + iterations\n  G4 P21\nG4 P22\n");
        _host.WriteMacro("caller.g", "var tool = 1\nvar speed = 10\nM98 P\"callee.g\"\nif var.tool == 1 && var.speed == 10\n  G4 P3\nG4 P4\n");

        Assert.That(await _host.ExecuteAsync("M98 P\"caller.g\""), Is.EqualTo("\n"));
        Assert.That(await ErrorMessagesAsync(), Is.Empty);
        Assert.That(Executed(), Is.EqualTo(new[] { "M98 P\"caller.g\"", "M98 P\"callee.g\"", "G4 P21", "G4 P21", "G4 P22", "G4 P3", "G4 P4" }));
        Assert.That(VariablesAt("G4 P21"), Is.EqualTo(new[] { Vars(("tool", 2), ("speed", 20)), Vars(("tool", 2), ("speed", 21)) }));
        Assert.That(VariablesAt("G4 P22"), Is.EqualTo(new[] { Vars(("tool", 2)) }));
        Assert.That(VariablesAt("G4 P3"), Is.EqualTo(new[] { Vars(("tool", 1), ("speed", 10)) }));
        Assert.That(VariablesAt("G4 P4"), Is.EqualTo(new[] { Vars(("tool", 1), ("speed", 10)) }));
        Assert.That(_host.Firmware.GetStackDepth(CodeChannel.HTTP), Is.Zero);
    }
}
