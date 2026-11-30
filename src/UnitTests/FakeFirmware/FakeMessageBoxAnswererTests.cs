using System;
using System.Linq;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using NUnit.Framework;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Macros with blocking message boxes run against DSF and the fake firmware, the boxes answered by <see cref="FakeMessageBoxAnswerer"/> the way DWC
/// answers them: from state.messageBox with M292 on the HTTP channel (DWC MessageBoxDialog.vue:264-288). The firmware side follows RRF 00da63feb
/// (GCodes7.cpp, MessageBox.cpp, GCodeBuffer.cpp:1405-1424, ExpressionParser.cpp:1884-1893)
/// </summary>
[TestFixture]
public class FakeMessageBoxAnswererTests
{
    private FakeFirmwareHost _host = null!;

    [SetUp]
    public async Task SetUp() => _host = await FakeFirmwareHost.StartAsync();

    [TearDown]
    public async Task TearDown() => await _host.DisposeAsync();

    private object? Global(string name) => _host.Firmware.ObjectModel.TryGetGlobal(name, out object? value) ? value : "<missing>";

    private string[] ExecutedM292() => [.. _host.Firmware.GetExecutedCodes(CodeChannel.HTTP).Where(code => code.Command == "M292").Select(code => code.Text)];

    private void AssertIdle()
    {
        foreach (CodeChannel channel in Enum.GetValues<CodeChannel>().Where(channel => channel != CodeChannel.Unknown))
        {
            Assert.That(_host.Firmware.WaitUntil(firmware => firmware.IsIdle(channel), FakeFirmwareHost.DefaultTimeout), Is.True, $"{channel} is busy: {string.Join(", ", _host.Firmware.GetBusyReasons(channel))}");
        }
        Assert.That(_host.Firmware.MessageBoxCount, Is.Zero);
        Assert.That(_host.Firmware.GetUnemulated(), Is.Empty);
    }

    /// <summary>
    /// Every mode the CHX uses, answered with what DWC preselects. The non-blocking box at the head is closed first, else DWC would not show the
    /// boxes behind it (it shows state.messageBox, the head of the queue, RepRap.cpp:361). input gives the choice, the number and the string to the
    /// macro (GCodeBuffer.cpp:1414, ExpressionParser.cpp:1884-1893)
    /// </summary>
    [Test]
    public async Task MacroWithBlockingBoxesRunsThroughWithTheDefaults()
    {
        _host.WriteMacro("ask.g", """
            M291 P"Working" R"Progress" S1 T0
            M291 P"Ready?" S2
            M291 P"Go on?" S3 J2
            M291 P"Pick" S4 K{"a","b","c"} F2 J2
            if result != 0
              abort "choice cancelled"
            global choice = input
            M291 P"Count" S5 L1 H10 F7 J2
            global count = input
            M291 P"Diameter" S6 L0.1 H2 F0.4 J2
            global diameter = input
            M291 P"Name" S7 L3 H10 J2
            global name = input

            """);
        await using FakeMessageBoxAnswerer answerer = _host.AnswerMessageBoxes();

        Assert.That(await _host.ExecuteAsync("M98 P\"ask.g\""), Is.EqualTo("\n"));

        Assert.That(answerer.Fault, Is.Null);
        string[] expectedCodes = ["M292 S1", "M292 S2", "M292 S3", "M292 R{2} S4", "M292 R{7} S5", "M292 R{0.4} S6", "M292 R{\"xxx\"} S7"];
        Assert.That(answerer.Answered.Select(item => item.Code), Is.EqualTo(expectedCodes));
        Assert.That(answerer.Answered.Select(item => item.Box.Mode), Is.EqualTo(Enum.GetValues<MessageBoxMode>().Skip(1)));
        Assert.That(ExecutedM292(), Is.EqualTo(expectedCodes));
        Assert.That(Global("choice"), Is.EqualTo(2));
        Assert.That(Global("count"), Is.EqualTo(7));
        Assert.That(Global("diameter"), Is.EqualTo(0.4F));
        Assert.That(Global("name"), Is.EqualTo("xxx"));
        AssertIdle();
    }

    /// <summary>
    /// DWC escapes the string of mode 7 with "" and '' (MessageBoxDialog.vue:272), RRF reads both back (ExpressionParser.cpp:2549-2592)
    /// </summary>
    [Test]
    public async Task StringAnswerKeepsItsQuotes()
    {
        const string text = "it's \"ok\"";
        _host.WriteMacro("name.g", "M291 P\"Name\" S7 L1 H20 J2\nglobal name = input\n");
        await using FakeMessageBoxAnswerer answerer = _host.AnswerMessageBoxes(box => MessageBoxAnswer.Enter(text));

        Assert.That(await _host.ExecuteAsync("M98 P\"name.g\""), Is.EqualTo("\n"));

        Assert.That(answerer.Answered.Single().Code, Is.EqualTo("M292 R{\"it''s \"\"ok\"\"\"} S1"));
        Assert.That(Global("name"), Is.EqualTo(text));
        AssertIdle();
    }

    /// <summary>
    /// Cancel with J2 lets the macro go on with result -1 and input null (GCodes7.cpp:151-154, GCodeBuffer.cpp:1412-1417, wiki Gcodes.md M291 J)
    /// </summary>
    [Test]
    public async Task CancelWithJ2GoesOnWithResultMinusOne()
    {
        _host.WriteMacro("count.g", """
            M291 P"Count" S5 L1 H10 F7 J2
            global cancelled = (result == -1)
            global noInput = (input == null)

            """);
        await using FakeMessageBoxAnswerer answerer = _host.AnswerMessageBoxes(box => MessageBoxAnswer.Cancel);

        Assert.That(await _host.ExecuteAsync("M98 P\"count.g\""), Is.EqualTo("\n"));

        Assert.That(answerer.Answered.Single().Code, Is.EqualTo("M292 P1 S1"));
        Assert.That(Global("cancelled"), Is.EqualTo(true));
        Assert.That(Global("noInput"), Is.EqualTo(true));
        AssertIdle();
    }

    /// <summary>
    /// Cancel with J1 aborts the macro (GCodes.cpp:627-648 at RRF 00da63feb): DSF gets AbortFile and the code after the box does not run
    /// </summary>
    [Test]
    public async Task CancelWithJ1AbortsTheMacro()
    {
        _host.WriteMacro("pick.g", "M291 P\"Pick\" S4 K{\"a\",\"b\"} J1\nglobal after = 1\n");
        await using FakeMessageBoxAnswerer answerer = _host.AnswerMessageBoxes(box => MessageBoxAnswer.Cancel);

        Assert.That(await _host.ExecuteAsync("M98 P\"pick.g\""), Does.Not.StartWith("Error"));

        Assert.That(answerer.Answered.Single().Code, Is.EqualTo("M292 P1 S1"));
        Assert.That(_host.Firmware.GetSentPackets().Any(packet => packet.Request == Request.AbortFile), Is.True);
        Assert.That(Global("after"), Is.EqualTo("<missing>"));
        AssertIdle();
    }

    /// <summary>
    /// In a nested macro, cancel with J1 ends only the macro of the box: RRF pops one macro level like M99 and tells DSF with AbortFile without
    /// abortAll (GCodes.cpp:632-645, FileMacroCyclesReturn :3894-3918), and the calling macro goes on. The wiki says that J1 terminates "the
    /// entire file stack" (Gcodes.md, M291 notes)
    /// </summary>
    [Test]
    public async Task CancelWithJ1EndsOnlyTheMacroOfTheBox()
    {
        _host.WriteMacro("inner.g", "M291 P\"Pick\" S4 K{\"a\",\"b\"} J1\nglobal afterBox = 1\n");
        _host.WriteMacro("outer.g", "M98 P\"inner.g\"\nglobal afterInner = 1\n");
        await using FakeMessageBoxAnswerer answerer = _host.AnswerMessageBoxes(box => MessageBoxAnswer.Cancel);

        Assert.That(await _host.ExecuteAsync("M98 P\"outer.g\""), Does.Not.StartWith("Error"));

        FakePacket abort = _host.Firmware.GetSentPackets().Single(packet => packet.Request == Request.AbortFile);
        Assert.That(abort.AbortAll, Is.False);
        Assert.That(Global("afterBox"), Is.EqualTo("<missing>"));
        Assert.That(Global("afterInner"), Is.EqualTo(1));
        AssertIdle();
    }

    /// <summary>
    /// M292 P1 from another client cancels a box without cancel button as well (GC7:129, :136-143) and aborts the macro, because J defaults to 0
    /// (GC7:34-40, GCodes.cpp:627-643). DWC does not offer it (MessageBoxDialog.vue:76), and the wiki says that P is ignored unless the box has
    /// mode 3 (Gcodes.md, M292)
    /// </summary>
    [Test]
    public async Task CancelOfABoxWithoutCancelButtonAbortsTheMacro()
    {
        _host.WriteMacro("ready.g", "M291 P\"Ready?\" S2\nglobal after = 1\n");
        Task<string> macro = _host.StartCode("M98 P\"ready.g\"");
        Assert.That(await WaitForAsync(() => _host.Firmware.MessageBoxCount == 1), Is.True);

        Assert.That(await _host.ExecuteAsync("M292 P1 S1"), Is.EqualTo("\n"));

        Assert.That(await macro.WaitAsync(FakeFirmwareHost.DefaultTimeout), Does.Not.StartWith("Error"));
        Assert.That(_host.Firmware.GetSentPackets().Single(packet => packet.Request == Request.AbortFile).AbortAll, Is.False);
        Assert.That(Global("after"), Is.EqualTo("<missing>"));
        AssertIdle();
    }

    /// <summary>
    /// An answer DWC cannot give stops the answerer with a fault and leaves the box open: here Cancel on a box without cancel button
    /// (MessageBoxDialog.vue:76, :283-288)
    /// </summary>
    [Test]
    public async Task AnswerThatDwcCannotGiveIsAFault()
    {
        await using FakeMessageBoxAnswerer answerer = _host.AnswerMessageBoxes(box => MessageBoxAnswer.Cancel);
        Task<string> m291 = _host.StartCode("M291 P\"Ready?\" S2");

        Assert.That(await WaitForAsync(() => answerer.Fault is not null), Is.True);
        Assert.That(answerer.Fault, Is.TypeOf<InvalidOperationException>().With.Message.Contains("without a cancel button"));
        Assert.That(m291.IsCompleted, Is.False);
        Assert.That(_host.Firmware.MessageBoxCount, Is.EqualTo(1));

        Assert.That(await _host.ExecuteAsync("M292 S1"), Is.EqualTo("\n"));
        Assert.That(await m291.WaitAsync(FakeFirmwareHost.DefaultTimeout), Is.EqualTo("\n"));
    }

    /// <summary>
    /// DWC confirms only values inside the limits, and in mode 5 only integers (MessageBoxDialog.vue:222-231)
    /// </summary>
    [TestCase(11)]
    [TestCase(2.5)]
    public void ValueThatDwcRefusesIsRefused(double value)
    {
        MessageBox box = new() { Mode = MessageBoxMode.IntInput, Seq = 1, Min = 1, Max = 10 };
        Assert.That(() => FakeMessageBoxAnswerer.GetCode(box, MessageBoxAnswer.Enter(value)), Throws.InvalidOperationException);
        Assert.That(FakeMessageBoxAnswerer.GetCode(box, MessageBoxAnswer.Enter(10)), Is.EqualTo("M292 R{10} S1"));
    }

    /// <summary>
    /// A policy can leave a box open, then the code waits like without the answerer
    /// </summary>
    [Test]
    public async Task BoxLeftOpenKeepsWaiting()
    {
        await using FakeMessageBoxAnswerer answerer = _host.AnswerMessageBoxes(box => null);
        Task<string> m291 = _host.StartCode("M291 P\"Ready?\" S2");

        Assert.That(await WaitForAsync(() => answerer.Answered.Count == 1), Is.True);
        Assert.That(answerer.Answered.Single().Code, Is.Null);
        Assert.That(await Task.WhenAny(m291, Task.Delay(200)), Is.Not.SameAs(m291));

        Assert.That(await _host.ExecuteAsync("M292 S1"), Is.EqualTo("\n"));
        Assert.That(await m291.WaitAsync(FakeFirmwareHost.DefaultTimeout), Is.EqualTo("\n"));
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + FakeFirmwareHost.DefaultTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }
            await Task.Delay(10);
        }
        return true;
    }
}
