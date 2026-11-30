using System.Collections.Generic;
using System.IO;
using System.Linq;
using DuetAPI;
using DuetControlServer.Codes;
using DuetControlServer.Link.Protocol.FirmwareRequests;
using DuetControlServer.Link.Protocol.Shared;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Code = DuetControlServer.Commands.Code;
using SbcRequest = DuetControlServer.Link.Protocol.SbcRequests.Request;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Rules of the RRF side of the channel epoch (milestone E2, design/sbc-link-v8-requirements.md draft 8) as the fake firmware models them, driven
/// directly like LinkService does, with tags written by the test: the adopt rule and the first marker (CE-4), the tag sources (CE-9, CE-11, CE-12),
/// the filter of stale DSF packets (CE-10), the receipt of InvalidateChannel by its tag (CE-7) and the abort gate (CE-24)
/// </summary>
[TestFixture]
public class FakeFirmwareEpoch
{
    private ServiceProvider _provider = null!;
    private FakeFirmware _firmware = null!;
    private readonly List<FakePacket> _delivered = [];

    [SetUp]
    public void SetUp()
    {
        _provider = DcsServices.Build();
        _firmware = new FakeFirmware { Model = FakeRrfModel.Epoch };
        _firmware.Connect();
        _delivered.Clear();
    }

    [TearDown]
    public void TearDown() => _provider.Dispose();

    #region Helpers
    private static ushort T(int epoch) => FakeTag.Of(epoch);

    private static ushort Marker(int epoch) => (ushort)(FakeTag.Of(epoch) | FakeTag.FirstMarker);

    private Code MakeCode(CodeChannel channel, string text)
    {
        Code code = _provider.GetRequiredService<CodeFactory>().Create();
        code.Channel = channel;
        using StringReader reader = new(text);
        DuetAPI.Commands.Code.Parse(reader, code);
        return code;
    }

    private List<FakePacket> Transfer()
    {
        _firmware.PerformFullTransfer();
        List<FakePacket> packets = [.. _firmware.GetSentPackets().Where(packet => packet.Transfer == _firmware.TransferCount && packet.Request != Request.CodeBufferUpdate)];
        for (int i = 0; i < _firmware.PacketsToRead; i++)
        {
            PacketHeader header = _firmware.ReadNextPacket()!.Value;
            if ((Request)header.Request == Request.ResendPacket)
            {
                _firmware.ResendPacket(header, out _, out _);
            }
        }
        _delivered.AddRange(packets);
        return packets;
    }

    private void TransferUntil(System.Func<bool> condition, string description, int maxTransfers = 10)
    {
        for (int i = 0; i < maxTransfers && !condition(); i++)
        {
            Transfer();
        }
        Assert.That(condition(), Is.True, description);
    }

    private void Transfers(int count)
    {
        for (int i = 0; i < count; i++)
        {
            Transfer();
        }
    }

    private FakePacket[] Delivered(Request request, CodeChannel channel) => [.. _delivered.Where(packet => packet.Request == request && packet.Channel == channel)];

    private FakePacket[] Replies(string text) => [.. _delivered.Where(packet => packet.IsCodeReply && packet.Text == text)];

    private static int Sum(Dictionary<(CodeChannel Channel, SbcRequest Request), int> counter, CodeChannel channel, SbcRequest request) =>
        counter.GetValueOrDefault((channel, request));

    /// <summary>
    /// Let the channel know an epoch, from an InvalidateChannel while the epoch is unknown
    /// </summary>
    private void KnowEpoch(CodeChannel channel, int epoch)
    {
        Assert.That(_firmware.WriteInvalidateChannel(channel, T(epoch)), Is.True);
        Transfer();
    }
    #endregion

    [Test]
    public void AdoptsTheEpochOfTheFirstTaggedPacketOfAChannel()
    {
        // CE-4: while the epoch of a channel is unknown, the first tagged DSF packet of the channel sets it, whatever its type. Then RRF tags
        _firmware.OnCode("G4", code => FakeReply.Ok($"reply of {code.Text}"));
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P1"), T(5)), Is.True);
        TransferUntil(() => Replies("reply of G4 P1").Length == 1, "G4 P1 did not reply");
        Assert.That(Replies("reply of G4 P1")[0].Tag, Is.EqualTo(T(5)), "The reply does not carry the epoch of its code (CE-11)");
        Assert.That((uint)Replies("reply of G4 P1")[0].MessageType & FakeTag.TypeEpochBits, Is.Zero, "The epoch bits of MessageType went out (CE-11)");
    }

    [Test]
    public void WritesNoTagWhileTheEpochIsUnknown()
    {
        // CE-4: towards an SBC whose first packet carries no marker (a stock DSF, or a DSF that did not notice the restart of RRF), a request before any
        // DSF packet of the channel (config.g at boot, RepRap.cpp:627-637) is untagged, not tagged with a start value
        _firmware.RequestMacro(CodeChannel.Trigger, "config.g");
        Assert.That(_firmware.WriteGetObjectModel("state", "v", 0), Is.True);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.Trigger).Length == 1, "config.g was not requested");
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.Trigger)[0].IsTagged, Is.False);
    }

    [Test]
    public void HoldsChannelPacketsUntilTheFirstSbcPacket()
    {
        // Decision of 2026-11-10: until RRF has read DSF's first packet of the connection, it writes nothing that belongs to a channel. config.g, which
        // RRF requests as soon as the SBC is connected (RepRap.cpp:627-637), waits for it and then carries epoch 0 of DSF's first marker
        _firmware.RequestMacro(CodeChannel.Trigger, "config.g");
        Transfers(3);
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.Trigger), Is.Empty, "config.g was requested before DSF's first packet");
        Assert.That(_firmware.IsIdle(CodeChannel.Trigger), Is.False, "The request was dropped");

        Assert.That(_firmware.WriteGetObjectModel("state", "v", FakeTag.FirstMarker), Is.True);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.Trigger).Length == 1, "config.g was not requested after DSF's first packet");
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.Trigger)[0].Tag, Is.EqualTo(T(0)));
    }

    [Test]
    public void HoldsChannelPacketsAgainAfterALostConnection()
    {
        // The flag ends with the connection (InvalidateResources). A system macro that RRF asks for once the next transfer has connected it again is
        // requested once DSF's first packet of the next connection has been read, with the epoch of its marker. Packets without a channel, such as the
        // buffer update, are not held. A request before that transfer fails at once, see MacroRequestedWhileNotConnectedFailsAtOnce
        Assert.That(_firmware.WriteGetObjectModel("state", "v", FakeTag.FirstMarker), Is.True);
        Transfer();
        _firmware.SimulateConnectionLoss();
        int lossTransfer = _firmware.TransferCount;
        Transfer();
        Assert.That(_firmware.IsConnected, Is.True);
        _firmware.RequestMacro(CodeChannel.Trigger, "trigger3.g", true);
        Transfers(3);
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.Trigger), Is.Empty, "trigger3.g was requested before DSF's first packet");
        Assert.That(_firmware.GetSentPackets().Any(packet => packet.Request == Request.CodeBufferUpdate && packet.Transfer > lossTransfer), Is.True,
            "The buffer update was held");

        Assert.That(_firmware.WriteGetObjectModel("state", "v", FakeTag.FirstMarker), Is.True);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.Trigger).Length == 1, "trigger3.g was not requested after DSF's first packet");
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.Trigger)[0].Tag, Is.EqualTo(T(0)));
    }

    [Test]
    public void FirstMarkerMakesEveryEpochZero()
    {
        // CE-4 with the decision of this implementation: DSF writes the first marker where all its epochs are 0, so RRF takes 0 for every channel instead
        // of forgetting them. An old epoch of a DSF that restarted unnoticed is gone, and the trigger channel, on which DSF sent nothing yet, tags with 0
        _firmware.OnCode("G4", code => FakeReply.Ok($"reply of {code.Text}"));
        KnowEpoch(CodeChannel.HTTP, 5);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.Telnet, "G4 P1"), Marker(0)), Is.True);
        Transfer();
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P2"), T(5)), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P3"), T(0)), Is.True);
        Transfers(3);
        Assert.That(_firmware.GetExecutedCodes(CodeChannel.HTTP).Select(code => code.Text), Is.EqualTo(new[] { "G4 P3" }));
        Assert.That(Sum(_firmware.EpochCounters.AheadDrops, CodeChannel.HTTP, SbcRequest.Code) + Sum(_firmware.EpochCounters.StaleDrops, CodeChannel.HTTP, SbcRequest.Code), Is.EqualTo(1));

        _firmware.FireTrigger(5);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.Trigger).Length == 1, "trigger5.g was not requested");
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.Trigger)[0].Tag, Is.EqualTo(T(0)));
    }

    [Test]
    public void DropsStaleAndAheadCodes()
    {
        // CE-10: a Code of another epoch, older or ahead, is dropped before it is stored and counted by its class (CE-5, CE-20)
        KnowEpoch(CodeChannel.HTTP, 3);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P2"), T(2)), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P4"), T(4)), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P3"), T(3)), Is.True);
        Transfers(3);
        Assert.That(_firmware.GetExecutedCodes(CodeChannel.HTTP).Select(code => code.Text), Is.EqualTo(new[] { "G4 P3" }));
        Assert.That(Sum(_firmware.EpochCounters.StaleDrops, CodeChannel.HTTP, SbcRequest.Code), Is.EqualTo(1));
        Assert.That(Sum(_firmware.EpochCounters.AheadDrops, CodeChannel.HTTP, SbcRequest.Code), Is.EqualTo(1));
        Assert.That(_delivered.Where(packet => packet.Request == Request.ResendPacket), Is.Empty, "A dropped packet was asked for again");
    }

    [Test]
    public void StaleMacroStartedDoesNotEndAMacroWait()
    {
        // CE-10: MacroStarted resolves a wait (SbcInterface.cpp:839-842), so a stale one must be dropped before that side effect
        KnowEpoch(CodeChannel.HTTP, 1);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "M98 P\"wait.g\""), T(1)), Is.True);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.HTTP).Length == 1, "M98 did not request its macro");
        Assert.That(_firmware.WriteMacroStarted(CodeChannel.HTTP, T(0)), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P1"), T(0)), Is.True);
        Transfers(2);
        Assert.That(_firmware.IsIdle(CodeChannel.HTTP), Is.False);
        Assert.That(_firmware.GetCurrentCode(CodeChannel.HTTP)?.Text, Is.EqualTo("M98 P\"wait.g\""), "The wait of M98 ended");
    }

    [Test]
    public void StaleRequestsGetNoAnswer()
    {
        // CE-10: Lock, EvaluateExpression and SetVariable of an older epoch act on nothing and get no answer; DSF has failed them (CE-25)
        KnowEpoch(CodeChannel.HTTP, 2);
        Assert.That(_firmware.WriteLockAllMovementSystemsAndWaitForStandstill(CodeChannel.HTTP, T(1)), Is.True);
        Assert.That(_firmware.WriteEvaluateExpression(CodeChannel.HTTP, "1+1", T(1)), Is.True);
        Assert.That(_firmware.WriteSetVariable(CodeChannel.HTTP, true, "global.stale", "1", T(1)), Is.True);
        Transfers(2);
        Assert.That(_delivered.Where(packet => packet.Request is Request.Locked or Request.EvaluationResult or Request.VariableResult), Is.Empty);
        Assert.That(_firmware.MovementLockOwner, Is.Null);
        Assert.That(_firmware.ObjectModel.TryGetGlobal("stale", out _), Is.False);
    }

    [Test]
    public void AnswersCarryTheTagOfTheirRequest()
    {
        // CE-6: Locked, EvaluationResult and VariableResult carry the tag of the request they answer, without the first marker
        Assert.That(_firmware.WriteLockAllMovementSystemsAndWaitForStandstill(CodeChannel.HTTP, Marker(0)), Is.True);
        Assert.That(_firmware.WriteEvaluateExpression(CodeChannel.HTTP, "1+1", T(0)), Is.True);
        Assert.That(_firmware.WriteSetVariable(CodeChannel.HTTP, true, "global.fresh", "1", T(0)), Is.True);
        Transfers(2);
        FakePacket[] answers = [.. _delivered.Where(packet => packet.Request is Request.Locked or Request.EvaluationResult or Request.VariableResult)];
        Assert.That(answers, Has.Length.EqualTo(3));
        Assert.That(answers.Select(packet => packet.Tag), Is.All.EqualTo(T(0)));
    }

    [Test]
    public void RepeatedInvalidateChannelIsIgnored()
    {
        // AC-15 (CE-7, FD-28): a transfer that RRF processes twice delivers the InvalidateChannel(e+1) twice. The second record is counted and ignored:
        // the code stored after the first stays and a macro wait begun after it is not ended
        KnowEpoch(CodeChannel.HTTP, 0);
        Assert.That(_firmware.WriteInvalidateChannel(CodeChannel.HTTP, T(1)), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "M98 P\"wait.g\""), T(1)), Is.True);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.HTTP).Length == 1, "M98 did not request its macro");
        Assert.That(_firmware.WriteInvalidateChannel(CodeChannel.HTTP, T(1)), Is.True);
        Transfers(2);
        Assert.That(Sum(_firmware.EpochCounters.Repeats, CodeChannel.HTTP, SbcRequest.InvalidateChannel), Is.EqualTo(1));
        Assert.That(_firmware.GetCurrentCode(CodeChannel.HTTP)?.Text, Is.EqualTo("M98 P\"wait.g\""), "The repeat ended the macro wait");
        Assert.That(_firmware.IsAbortRecorded(CodeChannel.HTTP), Is.False);
    }

    [Test]
    public void ReplyOfACodeThatSurvivedTheAbortKeepsItsEpoch()
    {
        // CE-9, CE-11: a code that still runs at the base level survives the abort; its reply carries its own epoch, so that DSF drops it. RRF #46 is
        // switched off here, as in E3, else the reply would not go out at all
        _firmware.CodeReplySurplus = false;
        bool release = false;
        _firmware.OnCode("G4", code => (code.Text == "G4 P5" && !release) ? FakeReply.NotFinished : FakeReply.Ok($"reply of {code.Text}"));
        KnowEpoch(CodeChannel.HTTP, 1);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P5"), T(1)), Is.True);
        TransferUntil(() => _firmware.GetCurrentCode(CodeChannel.HTTP)?.Text == "G4 P5", "G4 P5 did not start");
        Assert.That(_firmware.WriteInvalidateChannel(CodeChannel.HTTP, T(2)), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P6"), T(2)), Is.True);
        Transfer();
        release = true;
        TransferUntil(() => Replies("reply of G4 P6").Length == 1, "G4 P6 did not reply");
        Assert.That(Replies("reply of G4 P5").Single().Tag, Is.EqualTo(T(1)));
        Assert.That(Replies("reply of G4 P6").Single().Tag, Is.EqualTo(T(2)));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void CatchCodeSuppressesOnlyUntaggedReplies(bool tagged)
    {
        // Decision of 2026-11-10: RRF #46 (codeReplySurplus, on here) flags a code that still runs at the abort only if its replies would go out
        // untagged. With a tag the late reply goes out and DSF decides by it; towards a DSF that does not tag (here an untagged code and an untagged
        // InvalidateChannel, so the epoch stays unknown) it is suppressed as before
        bool release = false;
        _firmware.OnCode("G4", code => (code.Text == "G4 P5" && !release) ? FakeReply.NotFinished : FakeReply.Ok($"reply of {code.Text}"));
        if (tagged)
        {
            KnowEpoch(CodeChannel.HTTP, 1);
        }
        else
        {
            Assert.That(_firmware.WriteGetObjectModel("state", "v", 0), Is.True);
        }
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P5"), tagged ? T(1) : (ushort)0), Is.True);
        TransferUntil(() => _firmware.GetCurrentCode(CodeChannel.HTTP)?.Text == "G4 P5", "G4 P5 did not start");
        Assert.That(_firmware.WriteInvalidateChannel(CodeChannel.HTTP, tagged ? T(2) : (ushort)0), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P6"), tagged ? T(2) : (ushort)0), Is.True);
        Transfer();
        release = true;
        TransferUntil(() => Replies("reply of G4 P6").Length == 1, "G4 P6 did not reply");
        if (tagged)
        {
            Assert.That(Replies("reply of G4 P5").Single().Tag, Is.EqualTo(T(1)));
        }
        else
        {
            Assert.That(Replies("reply of G4 P5"), Is.Empty, "RRF #46 did not suppress the untagged late reply");
            Assert.That(Replies("reply of G4 P6").Single().IsTagged, Is.False);
        }
    }

    [Test]
    public void MacroRequestOfACodeOfAnOlderEpochIsASystemMacroRequest()
    {
        // Decision of 2026-11-10, replaces CE-12 (b): a code that survived the abort at the base level asks for a macro. The request goes out as one
        // without a code (fromCode false) with the channel epoch, so that DSF starts it as a system macro; the final reply of the code carries its own
        // old epoch
        _firmware.CodeReplySurplus = false;
        bool release = false;
        _firmware.OnCode("G28", _ => release ? FakeReply.CallMacro("homey.g") : FakeReply.NotFinished);
        KnowEpoch(CodeChannel.HTTP, 1);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G28"), T(1)), Is.True);
        TransferUntil(() => _firmware.GetCurrentCode(CodeChannel.HTTP)?.Text == "G28", "G28 did not start");
        Assert.That(_firmware.WriteInvalidateChannel(CodeChannel.HTTP, T(2)), Is.True);
        Transfer();
        release = true;
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.HTTP).Length == 1, "G28 did not request its macro");
        FakePacket request = Delivered(Request.ExecuteMacro, CodeChannel.HTTP)[0];
        Assert.That(request.IsFromCode, Is.False, "The request of the old code was written as one of a code");
        Assert.That(request.Tag, Is.EqualTo(T(2)));

        // DSF finds the macro empty; the code ends with its own epoch
        Assert.That(_firmware.WriteMacroCompleted(CodeChannel.HTTP, false, T(2)), Is.True);
        TransferUntil(() => _delivered.Any(packet => packet.IsCodeReply), "G28 did not end");
        Assert.That(_firmware.IsIdle(CodeChannel.HTTP), Is.True);
        Transfer();
        FakePacket[] replies = [.. _delivered.Where(packet => packet.IsCodeReply)];
        Assert.That(replies, Has.Length.EqualTo(1));
        Assert.That(replies[0].Tag, Is.EqualTo(T(1)));
    }

    [Test]
    public void ToolChangeEndsAfterAnAbortOfItsMacro()
    {
        // Owner decision of 2026-11-25 (takes upstream 0ca1dff6c, reverses LA-25 (C2, C3) and D-A of 2026-11-10): the routine of the abort cleans up
        // the state machine, which clears doingToolChange and sets the T-code to toolChangeComplete, so a T-code whose tfree the abort popped ends
        // without asking for tpre and tpost. Its final reply carries its old epoch and it releases the movement lock
        _firmware.CodeReplySurplus = false;
        _firmware.OnCode("T1", _ => FakeReply.ToolChange("tfree0.g", "tpre1.g", "tpost1.g"));
        _firmware.OnCode("G4", code => FakeReply.Ok($"reply of {code.Text}"));
        KnowEpoch(CodeChannel.HTTP, 1);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "T1"), T(1)), Is.True);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.HTTP).Length == 1, "T1 did not request tfree0.g");
        FakePacket tfree = Delivered(Request.ExecuteMacro, CodeChannel.HTTP)[0];
        Assert.That((tfree.Text, tfree.IsFromCode, tfree.Tag), Is.EqualTo(("tfree0.g", true, T(1))));
        Assert.That(_firmware.WriteMacroStarted(CodeChannel.HTTP, T(1)), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P1"), T(1)), Is.True);
        TransferUntil(() => Replies("reply of G4 P1").Length == 1, "tfree0.g did not run");
        Assert.That(_firmware.IsDoingToolChange, Is.True);

        // Abort inside tfree0.g: T1 ends with a reply of its own epoch and releases the movement lock
        int replies = _delivered.Count(packet => packet.IsCodeReply);
        Assert.That(_firmware.WriteInvalidateChannel(CodeChannel.HTTP, T(2)), Is.True);
        TransferUntil(() => _delivered.Count(packet => packet.IsCodeReply) > replies, "T1 did not end");
        Assert.That(_firmware.IsIdle(CodeChannel.HTTP), Is.True);
        Assert.That(_firmware.IsDoingToolChange, Is.False, "The routine did not clean up the state machine");
        FakePacket final = _delivered.Last(packet => packet.IsCodeReply);
        Assert.That((final.Text, final.Tag), Is.EqualTo((string.Empty, T(1))));
        Assert.That(_firmware.MovementLockOwner, Is.Null);
        Transfers(3);
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.HTTP), Has.Length.EqualTo(1), "T1 went on with tpre1.g");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void HomingCodeEndsWithAnErrorAfterAnAbort(bool codeBeforeAbort)
    {
        // Owner decision D-A of 2026-11-10: the routine of the abort leaves toBeHomed alone, the G28 at the base level goes on in homing2 (GCodes4.cpp:
        // 394-413) and, as homex.g homed nothing, ends with "Failed to home axes". The reply carries the old epoch, DSF shows it as a message. Also when the abort
        // comes between MacroStarted and the first code of the homing file the error is a final reply, because AbortFile clears macroJustStarted
        // (RRF 67e3c69f0)
        _firmware.CodeReplySurplus = false;
        _firmware.OnCode("G28", _ => FakeReply.Home('X', 'Y'));
        KnowEpoch(CodeChannel.HTTP, 1);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G28"), T(1)), Is.True);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.HTTP).Length == 1, "G28 did not request homex.g");
        FakePacket homex = Delivered(Request.ExecuteMacro, CodeChannel.HTTP)[0];
        Assert.That((homex.Text, homex.IsFromCode, homex.Tag), Is.EqualTo(("homex.g", true, T(1))));
        Assert.That(_firmware.WriteMacroStarted(CodeChannel.HTTP, T(1)), Is.True);
        if (codeBeforeAbort)
        {
            Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G91"), T(1)), Is.True);
        }
        Transfers(2);

        Assert.That(_firmware.WriteInvalidateChannel(CodeChannel.HTTP, T(2)), Is.True);
        TransferUntil(() => _delivered.Any(packet => packet.IsCodeReply && packet.Text.StartsWith("Failed to home axes")), "G28 did not end with an error");
        Assert.That(_firmware.IsIdle(CodeChannel.HTTP), Is.True);
        FakePacket reply = _delivered.Single(packet => packet.IsCodeReply && packet.Text.StartsWith("Failed to home axes"));
        Assert.That(reply.Tag, Is.EqualTo(T(1)));
        Assert.That(reply.MessageType.HasFlag(MessageTypeFlags.ErrorMessageFlag) && !reply.MessageType.HasFlag(MessageTypeFlags.PushFlag), Is.True);
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.HTTP), Has.Length.EqualTo(1), "G28 asked for another homing file");
        Assert.That(_firmware.MovementLockOwner, Is.Null);
    }

    [Test]
    public void FirmwareWithoutTheFixRepliesWithPushFlagAfterAnAbortBeforeTheFirstCode()
    {
        // V7 and RecordApply model firmware without RRF 67e3c69f0: an abort between MacroStarted and the first code of the homing file leaves
        // macroJustStarted set, so the error of the G28 goes out as a push message (GCodes.cpp:4468-4469)
        _firmware.Model = FakeRrfModel.RecordApply;
        _firmware.CodeReplySurplus = false;
        _firmware.OnCode("G28", _ => FakeReply.Home('X', 'Y'));
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G28"), 0), Is.True);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.HTTP).Length == 1, "G28 did not request homex.g");
        Assert.That(_firmware.WriteMacroStarted(CodeChannel.HTTP, 0), Is.True);
        Transfers(2);
        Assert.That(_firmware.WriteInvalidateChannel(CodeChannel.HTTP, 0), Is.True);
        TransferUntil(() => _delivered.Any(packet => packet.IsCodeReply && packet.Text.StartsWith("Failed to home axes")), "G28 did not end with an error");
        Assert.That(_delivered.Single(packet => packet.IsCodeReply && packet.Text.StartsWith("Failed to home axes")).MessageType.HasFlag(MessageTypeFlags.PushFlag), Is.True);
    }

    [Test]
    public void HomingCodeHomesItsAxesWithoutAnAbort()
    {
        // The model of G28 without an abort: home<axis>.g of each axis in turn, the G1 H1 in it homes the axis, the code ends with an empty reply
        _firmware.OnCode("G28", _ => FakeReply.Home('X', 'Y'));
        KnowEpoch(CodeChannel.HTTP, 1);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G28"), T(1)), Is.True);
        foreach ((string file, string move, int count) in new[] { ("homex.g", "G1 H1 X-300", 1), ("homey.g", "G1 H1 Y-300", 2) })
        {
            TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.HTTP).Length == count, $"G28 did not request {file}");
            Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.HTTP)[count - 1].Text, Is.EqualTo(file));
            Assert.That(_firmware.WriteMacroStarted(CodeChannel.HTTP, T(1)), Is.True);
            Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, move), T(1)), Is.True);
            Transfers(2);
            Assert.That(_firmware.WriteMacroCompleted(CodeChannel.HTTP, false, T(1)), Is.True);
        }
        TransferUntil(() => _firmware.IsIdle(CodeChannel.HTTP), "G28 did not end");
        Transfers(2);
        Assert.That(_delivered.Where(packet => packet.IsCodeReply && packet.Text.Length > 0), Is.Empty, "G28 failed");
        Assert.That(_delivered.Count(packet => packet.IsCodeReply), Is.EqualTo(3), "G28 did not reply");
        Assert.That(_firmware.AxesHomed, Is.EquivalentTo(new[] { 'X', 'Y' }));
    }

    [Test]
    public void HomingAllVisibleAxesRunsHomeall()
    {
        // G28 without axes homes all visible axes (GCodes.cpp:3941-3945 at RRF 00da63feb), and GetHomingFileName gives homeall.g when every visible axis
        // is to be homed (Kinematics.cpp:176-183). The default model has X, Y and Z, so G28 runs homeall.g once, which homes all of them
        _firmware.OnCode("G28", _ => FakeReply.Home('X', 'Y', 'Z'));
        KnowEpoch(CodeChannel.HTTP, 1);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G28"), T(1)), Is.True);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.HTTP).Length == 1, "G28 did not request homeall.g");
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.HTTP)[0].Text, Is.EqualTo("homeall.g"));
        Assert.That(_firmware.WriteMacroStarted(CodeChannel.HTTP, T(1)), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G1 H1 X-300 Y-300 Z-300"), T(1)), Is.True);
        Transfers(2);
        Assert.That(_firmware.WriteMacroCompleted(CodeChannel.HTTP, false, T(1)), Is.True);
        TransferUntil(() => _firmware.IsIdle(CodeChannel.HTTP), "G28 did not end");
        Transfers(2);
        Assert.That(_delivered.Where(packet => packet.IsCodeReply && packet.Text.Length > 0), Is.Empty, "G28 failed");
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.HTTP), Has.Length.EqualTo(1), "G28 asked for another homing file");
        Assert.That(_firmware.AxesHomed, Is.EquivalentTo(new[] { 'X', 'Y', 'Z' }));
    }

    [Test]
    public void HomingAllAxesButAHiddenOneRunsHomeall()
    {
        // Only the visible axes count (Kinematics.cpp:178-179, the lowest numVisibleAxes, M584 P in Gcodes.md:7392). Z is the last axis of the default
        // model, so hiding it (move.axes[].visible, Move.cpp:285) is what M584 P2 does, and G28 X Y runs homeall.g
        _firmware.ObjectModel.Set("move.axes[2].visible", System.Text.Json.Nodes.JsonValue.Create(false));
        _firmware.OnCode("G28", _ => FakeReply.Home('X', 'Y'));
        KnowEpoch(CodeChannel.HTTP, 1);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G28 X Y"), T(1)), Is.True);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.HTTP).Length == 1, "G28 did not request homeall.g");
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.HTTP)[0].Text, Is.EqualTo("homeall.g"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void SurvivingCodeAfterALostConnection(bool marker)
    {
        // Decision of 2026-11-10 (C2): a code that survives a lost connection (the emergency stop of the fork RRF and InvalidateResources, whose apply
        // voids the stamps) and asks for a macro once RRF is connected again waits for DSF's first packet of the next connection. With the marker the
        // epoch is 0 and known, and the request goes out as a system macro request with epoch 0. Without it (a stock DSF) the epoch stays unknown and
        // the request goes out as in v7. A G-code or T-code cannot show this any more: the stop fails a new G-code, and a state machine runs through its
        // macro requests in the main task's spin while RRF is not connected, where they fail at once (see SurvivingToolChangeEndsWithoutItsMacros...).
        // So the code here is a status request, which runs on after a stop, held by its handler until the test lets it ask for a macro
        bool release = false;
        _firmware.OnCode("M122", _ => release ? FakeReply.CallMacro("diag.g") : FakeReply.NotFinished);
        KnowEpoch(CodeChannel.HTTP, 1);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "M122"), T(1)), Is.True);
        TransferUntil(() => _firmware.GetCurrentCode(CodeChannel.HTTP)?.Text == "M122", "M122 did not start");

        _firmware.SimulateConnectionLoss();
        Transfer();
        Assert.That(_firmware.IsEmergencyStopped && _firmware.IsConnected && !_firmware.IsAbortRecorded(CodeChannel.HTTP), Is.True);
        release = true;
        Transfers(3);
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.HTTP), Is.Empty, "diag.g was requested before DSF's first packet");

        Assert.That(_firmware.WriteGetObjectModel("state", "v", marker ? FakeTag.FirstMarker : (ushort)0), Is.True);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.HTTP).Length == 1, "M122 did not ask for diag.g");
        FakePacket request = Delivered(Request.ExecuteMacro, CodeChannel.HTTP)[0];
        Assert.That((request.Text, request.IsFromCode, request.Tag), Is.EqualTo(marker ? ("diag.g", false, T(0)) : ("diag.g", true, (ushort)0)));
        Assert.That(_firmware.IsEmergencyStopped, Is.True, "The marker on the first packet after the loss made another stop (it only starts the connection)");
    }

    [Test]
    public void SurvivingToolChangeEndsWithoutItsMacrosWhileNotConnected()
    {
        // A T-code that survives a lost connection goes on in the main task's spin while RRF is not connected (the emergency stop's AbortPrint cleans up
        // its state machine but leaves its state). Its requests for tpre and tpost fail at once (RequestMacroFile, GCodeBuffer.cpp:1298-1302), so it ends
        // without them, and its final reply, made while RRF is not connected, is dropped (SbcInterface::HandleGCodeReply, SbcInterface.cpp:2673-2676)
        _firmware.OnCode("T1", _ => FakeReply.ToolChange("tfree0.g", "tpre1.g", "tpost1.g"));
        KnowEpoch(CodeChannel.HTTP, 1);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "T1"), T(1)), Is.True);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.HTTP).Length == 1, "T1 did not request tfree0.g");
        Assert.That(_firmware.WriteMacroStarted(CodeChannel.HTTP, T(1)), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G91"), T(1)), Is.True);
        Transfers(2);
        int delivered = _delivered.Count;

        _firmware.SimulateConnectionLoss();
        Assert.That(_firmware.IsIdle(CodeChannel.HTTP), Is.True, "T1 did not end while RRF was not connected");
        Assert.That(_firmware.IsDoingToolChange, Is.False);
        Transfers(3);
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.HTTP), Has.Length.EqualTo(1), "T1 asked for tpre1.g or tpost1.g");
        Assert.That(_delivered.Skip(delivered).Where(packet => packet.IsCodeReply), Is.Empty, "A reply made while RRF was not connected went out");
    }

    [Test]
    public void MacroRequestedWhileNotConnectedFailsAtOnce()
    {
        // Item 6 of the RRF author: RequestMacroFile returns false at once while RRF is not connected (GCodeBuffer.cpp:1298-1302). A system macro that the
        // main task asks for between a loss and the next transfer, here in its spin of the loss, fails instead of being held until DSF's first packet.
        // Its warning "Macro file trigger3.g not found" is made while RRF is not connected, so it is dropped (SbcInterface.cpp:2673-2676)
        Assert.That(_firmware.WriteGetObjectModel("state", "v", FakeTag.FirstMarker), Is.True);
        Transfer();
        _firmware.RequestMacro(CodeChannel.Trigger, "trigger3.g", true);
        _firmware.SimulateConnectionLoss();
        Assert.That(_firmware.IsIdle(CodeChannel.Trigger), Is.True, "The request waits");
        Transfers(2);
        Assert.That(_delivered.Any(packet => packet.Request == Request.Message && packet.Text.Contains("trigger3.g")), Is.False);

        Assert.That(_firmware.WriteGetObjectModel("state", "v", FakeTag.FirstMarker), Is.True);
        Transfers(3);
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.Trigger), Is.Empty);
    }

    [Test]
    public void MarkerOnARunningConnectionEndsItAsALostOne()
    {
        // Owner decision D-B: a first marker read while a packet of the connection has been read already means that DSF has ended the connection that RRF
        // still runs (SbcInterface.cpp:336-347). RRF stops the machine and ends the connection as a lost one (EndConnection, InvalidateResources) before
        // it handles the packet as the first one of the new connection: every channel at epoch 0 and known. A code of the old connection in the ring is
        // gone. The code that still runs belongs to the ended connection, so none of its replies goes to DSF (owner decision of 2026-11-10, option 1),
        // although an InvalidateChannel alone would not flag this tagged code (CatchCodeSuppressesOnlyUntaggedReplies)
        bool release = false;
        _firmware.OnCode("G4", code => (code.Text == "G4 P5" && !release) ? FakeReply.NotFinished : FakeReply.Ok($"reply of {code.Text}"));
        KnowEpoch(CodeChannel.HTTP, 3);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P5"), T(3)), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P6"), T(3)), Is.True);
        TransferUntil(() => _firmware.GetCurrentCode(CodeChannel.HTTP)?.Text == "G4 P5", "G4 P5 did not start");
        Assert.That(_firmware.IsEmergencyStopped, Is.False);

        Assert.That(_firmware.WriteGetObjectModel("state", "v", FakeTag.FirstMarker), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.Telnet, "G4 P7"), T(0)), Is.True);
        Transfer();
        Assert.That(_firmware.IsEmergencyStopped, Is.True, "The marker on a running connection did not end it");
        Assert.That(_firmware.GetDiscardedCodes(CodeChannel.HTTP).Select(code => code.Text), Is.EquivalentTo(new[] { "G4 P6" }));
        release = true;
        TransferUntil(() => _firmware.GetCurrentCode(CodeChannel.HTTP) is null, "G4 P5 did not end");
        Transfers(2);
        Assert.That(_delivered.Where(packet => packet.IsCodeReply && packet.RelatedCode?.Text == "G4 P5"), Is.Empty, "A reply of the ended connection went out");
        Assert.That(_firmware.GetExecutedCodes(CodeChannel.HTTP).Select(code => code.Text), Has.None.EqualTo("G4 P6"));

        // The new connection runs at epoch 0: a code of it is kept in the cleared ring and runs after the apply, here into the stop of the machine, and
        // its reply carries epoch 0
        Assert.That(_delivered.Any(packet => packet.Request == Request.ObjectModel), Is.True, "The GetObjectModel of the new connection was not answered");
        Assert.That(_firmware.GetDiscardedCodes(CodeChannel.Telnet), Is.Empty);
        TransferUntil(() => _delivered.Any(packet => packet.IsCodeReply && packet.RelatedCode?.Text == "G4 P7"), "G4 P7 did not run");
        Assert.That(_delivered.Single(packet => packet.IsCodeReply && packet.RelatedCode?.Text == "G4 P7").Tag, Is.EqualTo(T(0)));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void LostConnectionDecidesWhenItIsAppliedWithAnInvalidateChannel(bool invalidateFirst)
    {
        // Item 4 of the RRF author: the apply takes the record of an abort and the end of the connection together (SbcInterface.cpp:2044-2060). If both
        // are pending, the loss decides whatever their order: the code that still runs belongs to the ended connection, so none of its replies goes to
        // the SBC, until the next code is put on its level (owner decision of 2026-11-10, option 1; RRF 78a997f74). Before that decision the loss
        // cleared the flag of RRF #46 that the InvalidateChannel set for this untagged code of a DSF that does not tag, so its reply went out once. Now
        // the outcome is the one of the InvalidateChannel alone, but it comes from the mark of the ended connection, which drops also the replies of a
        // tagged code (MarkerOnARunningConnectionEndsItAsALostOne). What this asserts: in either order no reply of G4 P5 goes out, and the code after
        // it gets its own reply. The apply is delayed, so that both records meet
        bool release = false;
        _firmware.OnCode("G4", code => (code.Text == "G4 P5" && !release) ? FakeReply.NotFinished : FakeReply.Ok($"reply of {code.Text}"));
        _firmware.OnCode("M115", _ => FakeReply.Ok("reply of M115"));
        Assert.That(_firmware.WriteGetObjectModel("state", "v", 0), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P5"), 0), Is.True);
        TransferUntil(() => _firmware.GetCurrentCode(CodeChannel.HTTP)?.Text == "G4 P5", "G4 P5 did not start");
        _firmware.ApplyDelay = 3;
        if (invalidateFirst)
        {
            Assert.That(_firmware.WriteInvalidateChannel(CodeChannel.HTTP, 0), Is.True);
            Transfer();
            _firmware.SimulateConnectionLoss();
        }
        else
        {
            _firmware.SimulateConnectionLoss();
            Assert.That(_firmware.WriteInvalidateChannel(CodeChannel.HTTP, 0), Is.True);
            Transfer();
        }
        Assert.That(_firmware.IsAbortRecorded(CodeChannel.HTTP), Is.True, "The records did not meet");
        release = true;
        TransferUntil(() => !_firmware.IsAbortRecorded(CodeChannel.HTTP), "The abort was not applied");
        TransferUntil(() => _firmware.GetCurrentCode(CodeChannel.HTTP) is null, "G4 P5 did not end");
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "M115"), 0), Is.True);
        TransferUntil(() => _delivered.Any(packet => packet.IsCodeReply && packet.RelatedCode?.Text == "M115"), "M115 did not reply");
        Assert.That(_delivered.Where(packet => packet.IsCodeReply && packet.RelatedCode?.Text == "G4 P5"), Is.Empty, "A reply of the ended connection went out");
        Assert.That(_delivered.Single(packet => packet.IsCodeReply && packet.RelatedCode?.Text == "M115").Text, Is.EqualTo("reply of M115"));
    }

    [Test]
    public void ReplyMadeBetweenTheEndOfAConnectionAndItsApplyIsNotWritten()
    {
        // Owner decision of 2026-11-10 (option 1), RRF 78a997f74: from the record of the end of a connection to its apply every level of the buffer counts
        // as ended (connectionEndRecorded, GCodeBuffer::IsCodeOfEndedConnection), so a reply that the main task queues in between is dropped as well.
        // Here the SBC task reads DSF's first marker on the running connection while the handler of G4 P5 runs, which then ends the code with its final
        // reply. That reply is queued before the apply marks the levels, so only the record can drop it
        bool preempt = false;
        _firmware.OnCode("G4", code =>
        {
            if (code.Text != "G4 P5")
            {
                return FakeReply.Ok($"reply of {code.Text}");
            }
            if (!preempt)
            {
                return FakeReply.NotFinished;
            }
            _firmware.SimulateFirstMarkerWhileTheMainTaskRuns();
            return FakeReply.Ok("reply of the ended connection");
        });
        KnowEpoch(CodeChannel.HTTP, 3);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P5"), T(3)), Is.True);
        TransferUntil(() => _firmware.GetCurrentCode(CodeChannel.HTTP)?.Text == "G4 P5", "G4 P5 did not start");

        preempt = true;
        Transfer();
        Assert.That(_firmware.IsEmergencyStopped, Is.True, "The marker on the running connection did not end it");
        Assert.That(_firmware.GetCurrentCode(CodeChannel.HTTP), Is.Null, "G4 P5 did not end");
        Transfers(3);
        Assert.That(_delivered.Where(packet => packet.IsCodeReply && packet.RelatedCode?.Text == "G4 P5"), Is.Empty, "A reply of the ended connection went out");

        // The new connection runs at epoch 0, a code of it replies as usual
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P7"), T(0)), Is.True);
        TransferUntil(() => _delivered.Any(packet => packet.IsCodeReply && packet.RelatedCode?.Text == "G4 P7"), "G4 P7 did not reply");
        Assert.That(_delivered.Single(packet => packet.IsCodeReply && packet.RelatedCode?.Text == "G4 P7").Tag, Is.EqualTo(T(0)));
    }

    [Test]
    public void ToolChangeOfAnEndedConnectionEndsWithoutAReplyOfItsOwn()
    {
        // RRF 78a997f74: the mark of the ended connection lives on the level of the code. DSF ends the connection while RRF runs it, inside tfree0.g of
        // T1 (D-B, so RRF stays connected). The emergency stop of EndConnection pops tfree0.g, and its AbortStateMachine sets T1 to toolChangeComplete
        // (upstream 0ca1dff6c), so T1 ends without asking for tpre1.g and tpost1.g. Its final reply does not go to DSF, and a code of the new
        // connection replies as usual (a status request, which runs after the stop)
        _firmware.OnCode("T1", _ => FakeReply.ToolChange("tfree0.g", "tpre1.g", "tpost1.g"));
        _firmware.OnCode("G4", code => FakeReply.Ok($"reply of {code.Text}"));
        _firmware.OnCode("M115", _ => FakeReply.Ok("reply of M115"));
        KnowEpoch(CodeChannel.HTTP, 1);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "T1"), T(1)), Is.True);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.HTTP).Length == 1, "T1 did not request tfree0.g");
        Assert.That(_firmware.WriteMacroStarted(CodeChannel.HTTP, T(1)), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P1"), T(1)), Is.True);
        TransferUntil(() => Replies("reply of G4 P1").Length == 1, "tfree0.g did not run");

        // DSF's first marker on the running connection: T1 ends without a reply to DSF
        int delivered = _delivered.Count;
        Assert.That(_firmware.WriteGetObjectModel("state", "v", FakeTag.FirstMarker), Is.True);
        TransferUntil(() => _firmware.IsIdle(CodeChannel.HTTP), "T1 did not end");
        Assert.That(_firmware.IsEmergencyStopped, Is.True, "The marker on the running connection did not end it");
        Transfers(3);
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.HTTP), Has.Length.EqualTo(1), "T1 went on with tpre1.g");
        Assert.That(_delivered.Skip(delivered).Where(packet => packet.IsCodeReply), Is.Empty, "The final reply of T1 went out");
        Assert.That(_delivered.Where(packet => packet.IsCodeReply && packet.RelatedCode?.Text == "T1"), Is.Empty);

        // A code of the new connection replies
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "M115"), T(0)), Is.True);
        TransferUntil(() => Replies("reply of M115").Length == 1, "The code of the new connection did not reply");
        Assert.That(Replies("reply of M115")[0].Tag, Is.EqualTo(T(0)));
    }

    [Test]
    public void StackEventsCarryTheChannelEpochAtTheirWrite()
    {
        // CE-9 source (2): WaitForAcknowledgement of a box and the request of a trigger macro carry the channel epoch when the SBC task writes them
        KnowEpoch(CodeChannel.HTTP, 3);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "M291 P\"box\" S2"), T(3)), Is.True);
        TransferUntil(() => Delivered(Request.WaitForAcknowledgement, CodeChannel.HTTP).Length == 1, "The box was not opened");
        Assert.That(Delivered(Request.WaitForAcknowledgement, CodeChannel.HTTP)[0].Tag, Is.EqualTo(T(3)));

        KnowEpoch(CodeChannel.Trigger, 7);
        _firmware.FireTrigger(4);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.Trigger).Length == 1, "trigger4.g was not requested");
        Assert.That(Delivered(Request.ExecuteMacro, CodeChannel.Trigger)[0].Tag, Is.EqualTo(T(7)));
    }

    [Test]
    public void GateDropsDsfPacketsAfterATaggedAbortOfAllFiles()
    {
        // CE-24: RRF's own abort of all files closes the gate of the channel; DSF packets other than InvalidateChannel are dropped until DSF answers
        // with InvalidateChannel(e+1), which opens it again
        bool release = false;
        _firmware.OnCode("G4", code => (code.Text == "G4 P1" && !release) ? FakeReply.NotFinished : null);
        KnowEpoch(CodeChannel.HTTP, 1);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "M98 P\"macro.g\""), T(1)), Is.True);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.HTTP).Length == 1, "M98 did not request its macro");
        Assert.That(_firmware.WriteMacroStarted(CodeChannel.HTTP, T(1)), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P1"), T(1)), Is.True);
        TransferUntil(() => _firmware.GetCurrentCode(CodeChannel.HTTP)?.Text == "G4 P1", "The macro did not run");

        _firmware.AbortAllFiles(CodeChannel.HTTP);
        TransferUntil(() => Delivered(Request.AbortFile, CodeChannel.HTTP).Length == 1, "RRF did not abort the files");
        FakePacket abort = Delivered(Request.AbortFile, CodeChannel.HTTP)[0];
        Assert.That(abort.AbortAll && abort.Tag == T(1), Is.True);
        release = true;

        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P2"), T(1)), Is.True);
        Transfer();
        Assert.That(Sum(_firmware.EpochCounters.GateDrops, CodeChannel.HTTP, SbcRequest.Code), Is.EqualTo(1));

        Assert.That(_firmware.WriteInvalidateChannel(CodeChannel.HTTP, T(2)), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P3"), T(2)), Is.True);
        TransferUntil(() => _firmware.GetExecutedCodes(CodeChannel.HTTP).Any(code => code.Text == "G4 P3"), "The gate stayed closed");
        Assert.That(_firmware.GetExecutedCodes(CodeChannel.HTTP).Select(code => code.Text), Has.None.EqualTo("G4 P2"));
    }

    [Test]
    public void NoGateForAnUntaggedAbortOfAllFiles()
    {
        // CE-24: a DSF without tags answers no AbortFile(all) (V7-46), so an untagged one sets no gate that would never open again (FD-37, point 10)
        bool release = false;
        _firmware.OnCode("G4", code => (code.Text == "G4 P1" && !release) ? FakeReply.NotFinished : null);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "M98 P\"macro.g\""), 0), Is.True);
        TransferUntil(() => Delivered(Request.ExecuteMacro, CodeChannel.HTTP).Length == 1, "M98 did not request its macro");
        Assert.That(_firmware.WriteMacroStarted(CodeChannel.HTTP, 0), Is.True);
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P1"), 0), Is.True);
        TransferUntil(() => _firmware.GetCurrentCode(CodeChannel.HTTP)?.Text == "G4 P1", "The macro did not run");
        _firmware.AbortAllFiles(CodeChannel.HTTP);
        TransferUntil(() => Delivered(Request.AbortFile, CodeChannel.HTTP).Length == 1, "RRF did not abort the files");
        Assert.That(Delivered(Request.AbortFile, CodeChannel.HTTP)[0].IsTagged, Is.False);
        release = true;
        Assert.That(_firmware.WriteCode(MakeCode(CodeChannel.HTTP, "G4 P2"), 0), Is.True);
        TransferUntil(() => _firmware.GetExecutedCodes(CodeChannel.HTTP).Any(code => code.Text == "G4 P2"), "A gate dropped the code");
    }

    [Test]
    public void ResultOfADoCodeOfAnOlderEpochIsDropped()
    {
        // CE-6, CE-10, AC-14: the chunks of a DoCode result carry the tag of the DoCode. After the abort a stale result does not finish the newer DoCode
        KnowEpoch(CodeChannel.Aux, 1);
        _firmware.PassCodeToSbc(CodeChannel.Aux, "M929");
        TransferUntil(() => Delivered(Request.DoCode, CodeChannel.Aux).Length == 1, "M929 was not passed on");
        Assert.That(Delivered(Request.DoCode, CodeChannel.Aux)[0].Tag, Is.EqualTo(T(1)));
        Assert.That(_firmware.WriteInvalidateChannel(CodeChannel.Aux, T(2)), Is.True);
        Transfer();
        Assert.That(_firmware.IsIdle(CodeChannel.Aux), Is.True, "The apply did not end the DoCode (CE-25 (b))");

        _firmware.PassCodeToSbc(CodeChannel.Aux, "M111 P-1");
        TransferUntil(() => Delivered(Request.DoCode, CodeChannel.Aux).Length == 2, "M111 was not passed on");
        Assert.That(Delivered(Request.DoCode, CodeChannel.Aux)[1].Tag, Is.EqualTo(T(2)));
        Assert.That(_firmware.WriteMessage((MessageTypeFlags)(1 << (int)CodeChannel.Aux), "Event logging is disabled\n", T(1)), Is.True);
        Transfer();
        Assert.That(_firmware.GetFinishedSbcCodes(), Is.Empty, "The stale result finished the newer DoCode");
        Assert.That(Sum(_firmware.EpochCounters.StaleDrops, CodeChannel.Aux, SbcRequest.Message), Is.EqualTo(1));

        Assert.That(_firmware.WriteMessage((MessageTypeFlags)(1 << (int)CodeChannel.Aux), "Current DCS log level: Information\n", T(2)), Is.True);
        Transfer();
        Assert.That(_firmware.GetFinishedSbcCodes().Select(item => item.Code), Is.EqualTo(new[] { "M111 P-1" }));
    }

    [Test]
    public void CopyKeepsTheTagWithoutTheMarker()
    {
        // CE-8: a refused packet is written again with the tag of the original, but not with the first marker, which only the first packet of a
        // connection carries (CE-4)
        _firmware.FailBufferLocks(CodeChannel.HTTP, 1);
        Assert.That(_firmware.WriteEvaluateExpression(CodeChannel.HTTP, "1+1", Marker(0)), Is.True);
        TransferUntil(() => _delivered.Any(packet => packet.Request == Request.EvaluationResult), "The evaluation was not answered");
        FakeSbcRequest[] requests = [.. _firmware.GetReceivedRequests().Where(request => request.Request == SbcRequest.EvaluateExpression)];
        Assert.That(requests, Has.Length.EqualTo(2));
        Assert.That(requests[0].Tag, Is.EqualTo(Marker(0)));
        Assert.That(requests[1].Tag, Is.EqualTo(T(0)));
        Assert.That(_delivered.Single(packet => packet.Request == Request.EvaluationResult).Tag, Is.EqualTo(T(0)));
    }
}
