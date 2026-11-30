using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using DuetAPI;
using DuetControlServer.Codes;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using DuetControlServer.Link.Protocol.Shared;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Code = DuetControlServer.Commands.Code;

namespace UnitTests.FakeFirmware;

/// <summary>
/// M291, M292, the message box queue, state.messageBox and the named constant input of the fake firmware, driven directly like LinkService
/// does. Each test names the RRF code at 00da63feb (Meltingplot fork) that the emulated behaviour rests on: src/GCodes/GCodes7.cpp (GC7),
/// src/Platform/MessageBox.cpp (MB), src/GCodes/GCodeBuffer/GCodeBuffer.cpp (GB) and src/GCodes/GCodeBuffer/ExpressionParser.cpp (EP)
/// </summary>
[TestFixture]
public class FakeFirmwareMessageBoxTests
{
    private ServiceProvider _provider = null!;
    private FakeFirmware _firmware = null!;

    [SetUp]
    public void SetUp()
    {
        // Only the code factory is needed, so the link adapter of these services does nothing
        _provider = DcsServices.Build();
        _firmware = new FakeFirmware();
        _firmware.Connect();
    }

    [TearDown]
    public void TearDown() => _provider.Dispose();

    private Code MakeCode(CodeChannel channel, string text)
    {
        Code code = _provider.GetRequiredService<CodeFactory>().Create();
        code.Channel = channel;
        using StringReader reader = new(text);
        DuetAPI.Commands.Code.Parse(reader, code);
        return code;
    }

    /// <summary>
    /// Perform transfers and read the delivered packets like LinkService does
    /// </summary>
    /// <param name="count">Number of transfers</param>
    /// <returns>Delivered packets except buffer updates</returns>
    private List<FakePacket> Transfers(int count = 4)
    {
        List<FakePacket> result = [];
        for (int i = 0; i < count; i++)
        {
            _firmware.PerformFullTransfer();
            result.AddRange(_firmware.GetSentPackets().Where(packet => packet.Transfer == _firmware.TransferCount && packet.Request != Request.CodeBufferUpdate));
            for (int j = 0; j < _firmware.PacketsToRead; j++)
            {
                _firmware.ReadNextPacket();
            }
        }
        return result;
    }

    /// <summary>
    /// Send a code and perform the transfers that it takes to run it
    /// </summary>
    private List<FakePacket> Run(CodeChannel channel, string text)
    {
        Assert.That(_firmware.WriteCode(MakeCode(channel, text), 0), Is.True);
        return Transfers();
    }

    /// <summary>
    /// Evaluate an expression on a channel like DSF does with the EvaluateExpression request
    /// </summary>
    private object? Evaluate(CodeChannel channel, string expression)
    {
        Assert.That(_firmware.WriteEvaluateExpression(channel, expression, 0), Is.True);
        return Transfers().Single(packet => packet.Request == Request.EvaluationResult).Value;
    }

    private JsonNode? StateMessageBox => _firmware.ObjectModel.Get("state.messageBox");

    private static FakePacket CodeReply(List<FakePacket> packets) => packets.Single(packet => packet.IsCodeReply);

    /// <summary>
    /// A blocking box waits for M292 from another channel. M292 R closes it, stores the value for input on the waiting channel (GC7:120-155,
    /// :157-172, GB:1405-1424, EP:1884-1893) and makes the SBC task send MessageAcknowledged (SbcInterface.cpp:1765-1769); M291 then ends with the
    /// result of the box (GCodes4.cpp:1978-1981). input stays until the next M292 that releases the channel
    /// </summary>
    [Test]
    public void ChoiceReachesInputOfTheWaitingChannel()
    {
        Assert.That(Evaluate(CodeChannel.Telnet, "input"), Is.Null, "input before any box (GCodeBuffer.h:397)");

        // RepRap::SendAlert logs the box (RepRap.cpp:2381), then the SBC task announces the wait (SbcInterface.cpp:1753-1763)
        List<FakePacket> packets = Run(CodeChannel.Telnet, "M291 P\"Pick\" R\"Title\" S4 K{\"a\",\"b\",\"c\"} F1 J2");
        Assert.That(packets.Select(packet => packet.Request), Is.EqualTo(new[] { Request.Message, Request.WaitForAcknowledgement }));
        Assert.That(packets[0].Text, Is.EqualTo("M291: - Title - Pick"));
        Assert.That(packets[0].MessageType, Is.EqualTo(MessageTypeFlags.LogInfo));
        Assert.That(packets[1].Channel, Is.EqualTo(CodeChannel.Telnet));
        FakeMessageBox box = _firmware.GetMessageBoxes().Single();
        Assert.That(box.Mode, Is.EqualTo(4));
        Assert.That(box.Choices, Is.EqualTo(new[] { "a", "b", "c" }));
        Assert.That(box.Default, Is.EqualTo(1));
        Assert.That(box.CanCancel, Is.True, "J2 shows a cancel button (GC7:34-40)");
        Assert.That(box.ShouldAbort, Is.False);

        packets = Run(CodeChannel.HTTP, $"M292 R{{2}} S{box.Seq}");
        Assert.That(packets.Single(packet => packet.Request == Request.MessageAcknowledged).Channel, Is.EqualTo(CodeChannel.Telnet));
        Assert.That(packets.Where(packet => packet.IsCodeReply).Select(packet => packet.RelatedCode?.Command), Is.EquivalentTo(new[] { "M292", "M291" }));
        Assert.That(_firmware.MessageBoxCount, Is.Zero);

        Assert.That(Evaluate(CodeChannel.Telnet, "input"), Is.EqualTo(2));
        Assert.That(Evaluate(CodeChannel.Telnet, "result"), Is.EqualTo(0));
        Assert.That(Evaluate(CodeChannel.HTTP, "input"), Is.Null, "only the waiting channel gets the value (GB:1408-1414)");

        Run(CodeChannel.Telnet, "G4 P1");
        Assert.That(Evaluate(CodeChannel.Telnet, "input"), Is.EqualTo(2), "input is kept until the next box");
    }

    /// <summary>
    /// The value of R keeps the type of its expression (GC7:130-134, BinaryParser.cpp:704-719): an integer for mode 5, a float for mode 6 and a
    /// string with "" escapes for mode 7. RRF does not check it against the limits, DWC does
    /// </summary>
    [TestCase("S5 L1 H10 F3", "{7}", 7)]
    [TestCase("S5 L1 H10 F3", "{70}", 70)]
    [TestCase("S6 L0.5 H3 F1.24", "{2.5}", 2.5F)]
    [TestCase("S7 L1 H40", "{\"say \"\"hi\"\"\"}", "say \"hi\"")]
    public void ValueReachesInput(string parameters, string answer, object expected)
    {
        Run(CodeChannel.USB, $"M291 P\"Value\" {parameters} J2");
        uint seq = _firmware.GetMessageBoxes().Single().Seq;
        Run(CodeChannel.HTTP, $"M292 R{answer} S{seq}");
        Assert.That(Evaluate(CodeChannel.USB, "input"), Is.EqualTo(expected));
        Assert.That(Evaluate(CodeChannel.USB, "result"), Is.EqualTo(0));
    }

    /// <summary>
    /// Cancelling a box with J2 sets result to -1 and input to null and lets the channel go on (GC7:136-154, GB:1412-1417): M292 P1 passes
    /// an empty value and ignores R (GC7:129-134). M292 itself returns -1 as well
    /// </summary>
    [Test]
    public void CancelWithJ2SetsResultAndClearsInput()
    {
        Run(CodeChannel.USB, "M291 P\"Value\" S5 F3 J2");
        Run(CodeChannel.HTTP, $"M292 R{{9}} S{_firmware.GetMessageBoxes().Single().Seq}");
        Assert.That(Evaluate(CodeChannel.USB, "input"), Is.EqualTo(9));

        Run(CodeChannel.USB, "M291 P\"Value\" S5 F3 J2");
        List<FakePacket> packets = Run(CodeChannel.HTTP, $"M292 P1 R{{5}} S{_firmware.GetMessageBoxes().Single().Seq}");
        Assert.That(packets.Any(packet => packet.Request == Request.MessageAcknowledged && packet.Channel == CodeChannel.USB), Is.True);
        Assert.That(packets.Any(packet => packet.Request == Request.AbortFile), Is.False);
        Assert.That(Evaluate(CodeChannel.USB, "result"), Is.EqualTo(-1));
        Assert.That(Evaluate(CodeChannel.USB, "input"), Is.Null);
        Assert.That(Evaluate(CodeChannel.HTTP, "result"), Is.EqualTo(-1));
    }

    /// <summary>
    /// M292 P1 cancels a box of any mode, also one without a cancel button (GC7:129, :136-143), and with the default J the channel aborts
    /// (GCodes.cpp:627-643). Outside a file there is nothing to abort, GCodeBuffer::AbortFile acts only while a file runs (GB:1207-1209). The wiki
    /// says that P is ignored unless the box has mode 3 (Gcodes.md, M292). The macro case is in FakeMessageBoxAnswererTests
    /// </summary>
    [Test]
    public void CancelOfABoxWithoutCancelButtonIsTaken()
    {
        Run(CodeChannel.Telnet, "M291 P\"Ready?\" S2");
        Assert.That(_firmware.GetMessageBoxes().Single().CanCancel, Is.False);

        List<FakePacket> packets = Run(CodeChannel.HTTP, "M292 P1 S1");
        Assert.That(packets.Any(packet => packet.Text == "M292: cancelled=true shouldAbort=true"), Is.True, string.Join(" | ", packets.Select(packet => packet.Text)));
        Assert.That(packets.Single(packet => packet.Request == Request.MessageAcknowledged).Channel, Is.EqualTo(CodeChannel.Telnet));
        Assert.That(packets.Any(packet => packet.Request == Request.AbortFile), Is.False);
        Assert.That(_firmware.MessageBoxCount, Is.Zero);
    }

    /// <summary>
    /// A blocking box releases the movement lock of its channel after pushing its frame, also a lock that the frame below took, so that DWC, PanelDue
    /// or another channel can move while it waits (GC7:105-113, UnlockMovement and UnlockResource at GCodes.cpp:5706-5731). The frame below keeps its
    /// flag (GCodes.cpp:5727), but closing the box does not take the lock back: another channel that locked meanwhile keeps it
    /// </summary>
    [Test]
    public void BlockingBoxReleasesTheMovementLock()
    {
        Assert.That(_firmware.WriteLockAllMovementSystemsAndWaitForStandstill(CodeChannel.Telnet, 0), Is.True);
        Assert.That(Transfers().Any(packet => packet.Request == Request.Locked && packet.Channel == CodeChannel.Telnet), Is.True);
        Assert.That(_firmware.MovementLockOwner, Is.EqualTo(CodeChannel.Telnet));

        Run(CodeChannel.Telnet, "M291 P\"Ready?\" S2");
        Assert.That(_firmware.MovementLockOwner, Is.Null, "M291 S2 keeps the lock of its channel");

        Assert.That(_firmware.WriteLockAllMovementSystemsAndWaitForStandstill(CodeChannel.HTTP, 0), Is.True);
        Assert.That(Transfers().Any(packet => packet.Request == Request.Locked && packet.Channel == CodeChannel.HTTP), Is.True, "Another channel cannot lock while the box waits");

        List<FakePacket> packets = Run(CodeChannel.USB, $"M292 S{_firmware.GetMessageBoxes().Single().Seq}");
        Assert.That(packets.Single(packet => packet.Request == Request.MessageAcknowledged).Channel, Is.EqualTo(CodeChannel.Telnet));
        Assert.That(_firmware.MovementLockOwner, Is.EqualTo(CodeChannel.HTTP));
    }

    /// <summary>
    /// The head of the queue is state.messageBox with the fields of MessageBox's object model table (MB:17-30, RepRap.cpp:361); each change
    /// increments the sequence number of state (RepRap.cpp:2380, MB:150). The timeout counts for modes 0 and 1 and boxes with a cancel button
    /// (MB:111), the default of modes 0 and 1 is 10 s (GC7:30-32); jog buttons come from the axis letters of modes 2 and 3 (GC7:57-65)
    /// </summary>
    [Test]
    public void HeadOfTheQueueIsStateMessageBox()
    {
        Assert.That(StateMessageBox, Is.Null);
        int seq = _firmware.ObjectModel.GetSeq("state");

        Run(CodeChannel.Telnet, "M291 P\"Info\" R\"Title\"");
        JsonObject info = StateMessageBox!.AsObject();
        Assert.That(info.ToJsonString(), Is.EqualTo("""{"axisControls":null,"cancelButton":false,"choices":null,"default":null,"max":null,"message":"Info","min":null,"mode":1,"seq":1,"timeout":10000,"title":"Title"}"""));
        Assert.That(_firmware.ObjectModel.GetSeq("state"), Is.GreaterThan(seq));

        // Behind the head, a blocking box with jog buttons for X and Z and a timeout it does not use
        Run(CodeChannel.USB, "M291 P\"Jog\" S2 X1 Y0 Z1 T5");
        Assert.That(StateMessageBox!["seq"]!.GetValue<uint>(), Is.EqualTo(1));
        FakeMessageBox jog = _firmware.GetMessageBoxes()[1];
        Assert.That(jog.AxisControls, Is.EqualTo(0b101));
        Assert.That(jog.Timeout, Is.Zero);

        seq = _firmware.ObjectModel.GetSeq("state");
        Run(CodeChannel.HTTP, "M292 S1");
        Assert.That(StateMessageBox!.ToJsonString(), Is.EqualTo("""{"axisControls":5,"cancelButton":false,"choices":null,"default":null,"max":null,"message":"Jog","min":null,"mode":2,"seq":2,"timeout":0,"title":""}"""));
        Assert.That(_firmware.ObjectModel.GetSeq("state"), Is.GreaterThan(seq));

        Run(CodeChannel.HTTP, "M292 S2");
        Assert.That(StateMessageBox, Is.Null);

        Run(CodeChannel.USB, "M291 P\"Number\" S6 L0.5 H3 F1.25 J1 T5");
        Assert.That(StateMessageBox!.ToJsonString(), Is.EqualTo("""{"axisControls":null,"cancelButton":true,"choices":null,"default":1.25,"max":3,"message":"Number","min":0.5,"mode":6,"seq":3,"timeout":5000,"title":""}"""));
    }

    /// <summary>
    /// The parameters are checked like RRF does, and a refused M291 opens no box: GC7:16-97, MB:203-270, the limits of S, J and T
    /// (GCodeBuffer.cpp:614-624, :687-700), strings (BinaryParser.cpp:573-605), expressions (BinaryParser.cpp:704-719) and integer
    /// expressions (EP:1492-1520)
    /// </summary>
    [TestCase("M291 S2", "missing parameter 'P'")]
    [TestCase("M291 P\"\" S2", "expected a non-empty string")]
    [TestCase("M291 P\"x\" S0 T0", "Attempt to create a message box that cannot be dismissed")]
    [TestCase("M291 P\"x\" S8", "parameter 'S' too high")]
    [TestCase("M291 P\"x\" S2 J3", "parameter 'J' too high")]
    [TestCase("M291 P\"x\" S1 T-1", "value must be not less than zero")]
    [TestCase("M291 P\"x\" S4", "missing parameter 'K'")]
    [TestCase("M291 P\"x\" S4 K\"a\"", "expected an expression inside { }")]
    [TestCase("M291 P\"x\" S4 K{1,2}", "K parameter must be an array of strings")]
    [TestCase("M291 P\"x\" S5 L5 H1", "H value must not be less than L value")]
    [TestCase("M291 P\"x\" S5 L1 H5 F9", "default value is outside limits")]
    [TestCase("M291 P\"x\" S5 L{1.5}", "expected integer value")]
    [TestCase("M291 P\"x\" S6 L0.5 H1.5 F2", "default value is outside limits")]
    [TestCase("M291 P\"x\" S7 L2 H4 F\"a\"", "default value is outside limits")]
    public void ParametersAreCheckedLikeRrf(string code, string error)
    {
        FakePacket reply = CodeReply(Run(CodeChannel.HTTP, code));
        Assert.That(reply.MessageType.HasFlag(MessageTypeFlags.ErrorMessageFlag), Is.True);
        Assert.That(reply.Text, Does.Contain(error));
        Assert.That(_firmware.MessageBoxCount, Is.Zero);
        Assert.That(StateMessageBox, Is.Null);
    }

    /// <summary>
    /// Only S0 with T0 is refused, without T mode 0 gets the default timeout of 10 s (GC7:30-32, :45-50)
    /// </summary>
    [Test]
    public void ModeZeroWithoutTimeoutGetsTheDefault()
    {
        FakePacket reply = CodeReply(Run(CodeChannel.HTTP, "M291 P\"x\" S0"));
        Assert.That(reply.MessageType.HasFlag(MessageTypeFlags.ErrorMessageFlag), Is.False);
        Assert.That(_firmware.GetMessageBoxes().Single().Timeout, Is.EqualTo(10000));
    }

    /// <summary>
    /// M292 needs R inside { } (BinaryParser.cpp:704-719) and evaluates it before it looks for the box (GC7:130-134)
    /// </summary>
    [Test]
    public void ResultOfM292MustBeAnExpression()
    {
        Run(CodeChannel.USB, "M291 P\"Value\" S5 J2");
        FakePacket reply = CodeReply(Run(CodeChannel.HTTP, "M292 R5 S1"));
        Assert.That(reply.Text, Does.Contain("expected an expression inside { }"));
        Assert.That(_firmware.MessageBoxCount, Is.EqualTo(1));
    }

    /// <summary>
    /// M292 without S closes the head of the queue but passes 0 on, so it releases every channel that waits for a box and gives each the value
    /// (GC7:123-142, MB:139, GB:1408). The box of the second channel stays open and becomes the head
    /// </summary>
    [Test]
    public void M292WithoutSeqReleasesEveryWaitingChannel()
    {
        Run(CodeChannel.Telnet, "M291 P\"first\" S5 J2");
        Run(CodeChannel.USB, "M291 P\"second\" S5 J2");

        List<FakePacket> packets = Run(CodeChannel.HTTP, "M292 R{4}");
        Assert.That(packets.Where(packet => packet.Request == Request.MessageAcknowledged).Select(packet => packet.Channel), Is.EquivalentTo(new[] { CodeChannel.Telnet, CodeChannel.USB }));
        Assert.That(Evaluate(CodeChannel.Telnet, "input"), Is.EqualTo(4));
        Assert.That(Evaluate(CodeChannel.USB, "input"), Is.EqualTo(4));
        Assert.That(_firmware.GetMessageBoxes().Single().Message, Is.EqualTo("second"));
        Assert.That(StateMessageBox!["message"]!.GetValue<string>(), Is.EqualTo("second"));
    }

    /// <summary>
    /// A full queue (MaxMessageBoxes 8, Configuration.h:91) drops its oldest non-blocking box when a new one comes (MB:50-80)
    /// </summary>
    [Test]
    public void FullQueueDropsTheOldestNonBlockingBox()
    {
        for (int i = 1; i <= 9; i++)
        {
            Run(CodeChannel.HTTP, $"M291 P\"box {i}\" S1");
        }
        Assert.That(_firmware.GetMessageBoxes().Select(box => box.Message), Is.EqualTo(Enumerable.Range(2, 8).Select(i => $"box {i}")));
        Assert.That(StateMessageBox!["message"]!.GetValue<string>(), Is.EqualTo("box 2"));
    }

    /// <summary>
    /// If all eight boxes block, a new one times the head out (MB:82-90): the box counts as cancelled if it has a cancel button and input gets
    /// its default (MB:181-190, GC7:157-172)
    /// </summary>
    [Test]
    public void FullQueueOfBlockingBoxesTimesOutTheHead()
    {
        CodeChannel[] channels = [CodeChannel.Telnet, CodeChannel.USB, CodeChannel.Aux, CodeChannel.Queue, CodeChannel.LCD, CodeChannel.SBC, CodeChannel.Aux2, CodeChannel.USB2];
        Run(channels[0], "M291 P\"box 1\" S5 F7 J2");
        foreach (CodeChannel channel in channels.Skip(1))
        {
            Run(channel, "M291 P\"more\" S2");
        }
        Assert.That(_firmware.MessageBoxCount, Is.EqualTo(8));

        List<FakePacket> packets = Run(CodeChannel.HTTP, "M291 P\"box 9\" S1");
        Assert.That(packets.Any(packet => packet.Request == Request.MessageAcknowledged && packet.Channel == CodeChannel.Telnet), Is.True);
        Assert.That(packets.Any(packet => packet.Text.Contains("Message box timed out: cancelled=true shouldAbort=false")), Is.True);
        Assert.That(Evaluate(CodeChannel.Telnet, "result"), Is.EqualTo(-1));
        Assert.That(Evaluate(CodeChannel.Telnet, "input"), Is.EqualTo(7));
        Assert.That(_firmware.GetMessageBoxes().Select(box => box.Seq), Is.EqualTo(Enumerable.Range(2, 8).Select(i => (uint)i)));
    }

    /// <summary>
    /// After a reset RRF starts without a box and counts the sequence numbers from 1 again (MB:40, :66)
    /// </summary>
    [Test]
    public void ResetClearsTheQueue()
    {
        Run(CodeChannel.HTTP, "M291 P\"box\" S1");
        _firmware.SimulateReset();
        _firmware.Connect();
        Assert.That(_firmware.MessageBoxCount, Is.Zero);
        Assert.That(StateMessageBox, Is.Null);

        Run(CodeChannel.HTTP, "M291 P\"box\" S1");
        Assert.That(_firmware.GetMessageBoxes().Single().Seq, Is.EqualTo(1));
    }
}
