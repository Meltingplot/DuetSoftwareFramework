using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using DuetAPI.Commands;
using DuetControlServer.Link.Protocol.Shared;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Message box in the queue of the fake firmware, see class MessageBox (src/Platform/MessageBox.h:27-83 at RRF 00da63feb)
/// </summary>
public sealed record FakeMessageBox
{
    /// <summary>
    /// Sequence number, counted up from 1 for each box (MessageBox.h:66)
    /// </summary>
    public uint Seq { get; init; }

    /// <summary>
    /// Mode, the S parameter of M291
    /// </summary>
    public int Mode { get; init; }

    /// <summary>
    /// Message text
    /// </summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>
    /// Title
    /// </summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>
    /// Whether the box has a cancel button: always in mode 3, never below, else from J (MessageBox.cpp:102-110, GCodes7.cpp:34-40)
    /// </summary>
    public bool CanCancel { get; init; }

    /// <summary>
    /// Whether cancelling the box aborts the macro that opened it (J0 or J1, the default)
    /// </summary>
    public bool ShouldAbort { get; init; } = true;

    /// <summary>
    /// Timeout in ms, 0 if none (MessageBox.cpp:111). The fake does not time boxes out after it
    /// </summary>
    public int Timeout { get; init; }

    /// <summary>
    /// Bitmap of the axes with jog buttons (modes 2 and 3)
    /// </summary>
    public long AxisControls { get; init; }

    /// <summary>
    /// Choices of mode 4, or null
    /// </summary>
    public IReadOnlyList<string>? Choices { get; init; }

    /// <summary>
    /// Default value from F, or null: the index of the default choice in mode 4, an int in mode 5, a float in mode 6 and a string in mode 7
    /// </summary>
    public object? Default { get; init; }

    /// <summary>
    /// Lower limit from L, or null: an int in modes 5 and 7, a float in mode 6
    /// </summary>
    public object? Min { get; init; }

    /// <summary>
    /// Upper limit from H, or null: an int in modes 5 and 7, a float in mode 6
    /// </summary>
    public object? Max { get; init; }

    /// <summary>
    /// Whether the box blocks the code that opened it (MessageBox.h:48)
    /// </summary>
    public bool IsBlocking => Mode >= 2;
}

/// <summary>
/// M291, M292 and the message box queue of the emulated main task, after RRF 00da63feb (Meltingplot fork): src/GCodes/GCodes7.cpp,
/// src/Platform/MessageBox.cpp, RepRap::SendAlert (src/Platform/RepRap.cpp:2374-2418) and GCodeBuffer::MessageAcknowledged
/// (src/GCodes/GCodeBuffer/GCodeBuffer.cpp:1405-1424).
/// <para>
/// In SBC mode a box is answered by a client: RRF publishes the head of its queue as state.messageBox (RepRap.cpp:361, MessageBox.cpp:17-30),
/// DSF reads it with the object model, and DWC answers with M292 on the HTTP channel (DWC MessageBoxDialog.vue:264-288, DSF
/// MachineEndpoints.cs:187). The main task closes the box, releases the waiting channels and stores the value of R for input; the SBC task then
/// sends MessageAcknowledged to DSF (SbcInterface.cpp:1765-1769). DSF itself never answers a box, it only passes M292 on (SimpleCode.cs:121-125).
/// <see cref="FakeFirmwareHost.AnswerMessageBoxes"/> plays the client.
/// </para>
/// <para>
/// Not emulated: timeouts (MessageBox::CheckTimeout, RepRap.cpp:808-811) and the cut of the timeouts of older non-blocking boxes to 1 s
/// (MessageBox.cpp:69-77), so a box leaves the queue only by M292, by a reset or when the queue is full (MessageBox.cpp:50-90); the text RRF echoes
/// to USB, Telnet and aux channels (RepRap.cpp:2383-2407); the length limits of message, title and string default; the string types of RRF
/// (CString from the object model, HeapString): K is accepted whenever all elements are strings, where RRF requires heap strings
/// (ExpressionValue::IsHeapStringArrayType, ObjectModel.cpp:385-402) and keeps a CString element of an array literal as it is
/// (ExpressionParser.cpp:1009-1019, ArrayHandle.cpp:47-61); manual probing boxes (GCodes6.cpp:149-157)
/// </para>
/// </summary>
internal sealed partial class FakeGCodes
{
    /// <summary>
    /// Largest number of queued message boxes, MaxMessageBoxes (src/Config/Configuration.h:91)
    /// </summary>
    private const int MaxMessageBoxes = 8;

    /// <summary>
    /// Default timeout of modes 0 and 1 in seconds, DefaultMessageTimeout (Configuration.h:79)
    /// </summary>
    private const float DefaultMessageTimeout = 10F;

    /// <summary>
    /// Last message box sequence number (MessageBox::nextSeq, MessageBox.cpp:40)
    /// </summary>
    private uint _lastMessageBoxSeq;

    /// <summary>
    /// Open message boxes, the head first (MessageBox::mboxList)
    /// </summary>
    public List<FakeMessageBox> MessageBoxes { get; } = [];

    /// <summary>
    /// Limits, default and choices of a message box, see struct MessageBoxLimits (MessageBox.h:15-25)
    /// </summary>
    private sealed class MessageBoxLimits
    {
        public object? Min { get; set; }
        public object? Max { get; set; }
        public object? Default { get; set; }
        public string[]? Choices { get; set; }
        public bool CanCancel { get; set; }
        public bool ShouldAbort { get; set; } = true;
    }

    /// <summary>
    /// Run M291, see GCodes::DoMessageBox (GCodes7.cpp:14-118)
    /// </summary>
    private ActResult DoMessageBox(FakeGCodeBuffer gb, FakeCode code)
    {
        MustSee(code, 'P');
        string message = GetQuotedString(gb, code, 'P', false);
        string title = code.HasParameter('R') ? GetQuotedString(gb, code, 'R', false) : string.Empty;
        int mode = code.HasParameter('S') ? (int)GetLimitedUIValue(gb, code, 'S', 8) : 1;
        float timeout = (mode <= 1) ? DefaultMessageTimeout : 0F;
        if (code.HasParameter('T'))
        {
            timeout = GetNonNegativeFValue(gb, code, 'T');
        }

        MessageBoxLimits limits = new();
        if (code.HasParameter('J'))
        {
            uint j = GetLimitedUIValue(gb, code, 'J', 3);
            limits.CanCancel = j > 0;
            limits.ShouldAbort = j < 2;
        }

        long axisControls = 0;
        switch (mode)
        {
            case 0:
                if (timeout <= 0F)
                {
                    return HandleResult(gb, CodeResult.Error, "Attempt to create a message box that cannot be dismissed");
                }
                break;

            case 2:
            case 3:
                // Jog buttons for the axes whose letter has a value above 0 (GCodes7.cpp:57-65), the letters come from move.axes[]
                for (int axis = 0; axis < Model.GetCount("move.axes"); axis++)
                {
                    string? letter = Model.GetString($"move.axes[{axis}].letter");
                    if (letter is { Length: 1 } && code.HasParameter(letter[0]) && GetIValue(gb, code, letter[0]) > 0)
                    {
                        axisControls |= 1L << axis;
                    }
                }
                break;

            case 4:
                MustSee(code, 'K');
                if (GetExpression(gb, code, 'K') is object?[] choices && choices.All(item => item is string))
                {
                    limits.Choices = [.. choices.Cast<string>()];
                    if (code.HasParameter('F'))
                    {
                        limits.Default = (int)GetUIValue(gb, code, 'F');
                    }
                    break;
                }
                return HandleResult(gb, CodeResult.Error, "K parameter must be an array of strings");

            case 5:
                GetIntegerLimits(gb, code, limits, false);
                break;

            case 6:
                GetFloatLimits(gb, code, limits);
                break;

            case 7:
                GetIntegerLimits(gb, code, limits, true);
                break;
        }

        // Show the box. A blocking one pushes a frame and waits, in SBC mode in the state that ends M291 when the box is closed (GCodes7.cpp:99-114).
        // It releases the movement lock of the channel, also one that a frame below took, so that other channels can move while it waits (:110-113)
        uint seq = SendAlert(message, title, mode, timeout, axisControls, limits);
        if (mode >= 2)
        {
            gb.MachineState.State = FakeMachineState.MachineStateKind.WaitingForAcknowledgement;
            gb.MachineState.StateCode = code;
            if (Push(gb, true))
            {
                UnlockMovement(gb);
                gb.WaitForAcknowledgement(seq);
            }
        }
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// Read L, H and F of modes 5 and 7, see MessageBoxLimits::GetIntegerLimits (MessageBox.cpp:203-241). A string default counts with its length
    /// in bytes (strlen)
    /// </summary>
    private void GetIntegerLimits(FakeGCodeBuffer gb, FakeCode code, MessageBoxLimits limits, bool defaultIsString)
    {
        bool gotLowerLimit = code.HasParameter('L'), gotUpperLimit = code.HasParameter('H');
        int low = gotLowerLimit ? GetIValue(gb, code, 'L') : 0;
        int high = gotUpperLimit ? GetIValue(gb, code, 'H') : 0;
        if (gotLowerLimit)
        {
            if (gotUpperLimit && low > high)
            {
                throw new FakeExpressionException("H value must not be less than L value");
            }
            limits.Min = low;
        }
        if (gotUpperLimit)
        {
            limits.Max = high;
        }
        if (code.HasParameter('F'))
        {
            int defaultValue;
            if (defaultIsString)
            {
                string stringDefault = GetQuotedString(gb, code, 'F', true);
                defaultValue = Encoding.UTF8.GetByteCount(stringDefault);
                limits.Default = stringDefault;
            }
            else
            {
                defaultValue = GetIValue(gb, code, 'F');
                limits.Default = defaultValue;
            }
            if ((gotLowerLimit && defaultValue < low) || (gotUpperLimit && defaultValue > high))
            {
                throw new FakeExpressionException("default value is outside limits");
            }
        }
    }

    /// <summary>
    /// Read L, H and F of mode 6, see MessageBoxLimits::GetFloatLimits (MessageBox.cpp:243-270)
    /// </summary>
    private void GetFloatLimits(FakeGCodeBuffer gb, FakeCode code, MessageBoxLimits limits)
    {
        bool gotLowerLimit = code.HasParameter('L'), gotUpperLimit = code.HasParameter('H');
        float low = gotLowerLimit ? GetFValue(gb, code, 'L') : 0F;
        float high = gotUpperLimit ? GetFValue(gb, code, 'H') : 0F;
        if (gotLowerLimit)
        {
            if (gotUpperLimit && low > high)
            {
                throw new FakeExpressionException("H value must not be less than L value");
            }
            limits.Min = low;
        }
        if (gotUpperLimit)
        {
            limits.Max = high;
        }
        if (code.HasParameter('F'))
        {
            float defaultValue = GetFValue(gb, code, 'F');
            if ((gotLowerLimit && defaultValue < low) || (gotUpperLimit && defaultValue > high))
            {
                throw new FakeExpressionException("default value is outside limits");
            }
            limits.Default = defaultValue;
        }
    }

    /// <summary>
    /// Run M292, see GCodes::AcknowledgeMessage (GCodes7.cpp:120-155) and MessageBox::Acknowledge (MessageBox.cpp:127-158). S0 or no S closes the
    /// head of the queue, whatever its mode. Only the M292 of a blocking box releases the waiting channels, and it passes its own S on, so M292
    /// without S releases every channel that waits for a box
    /// </summary>
    private ActResult AcknowledgeMessage(FakeGCodeBuffer gb, FakeCode code)
    {
        uint seq = code.HasParameter('S') ? GetUIValue(gb, code, 'S') : 0;
        bool cancelled = code.HasParameter('P') && GetIValue(gb, code, 'P') == 1;
        object? result = (!cancelled && code.HasParameter('R')) ? GetExpression(gb, code, 'R') : null;

        // MessageBox::Acknowledge leaves shouldAbort unset if no message box is open, the fake uses the default of MessageBoxLimits
        bool shouldAbort = true;
        FakeMessageBox? messageBox = MessageBoxes.FirstOrDefault(item => seq == 0 || item.Seq == seq);
        if (messageBox is not null)
        {
            MessageBoxes.Remove(messageBox);
            PublishMessageBox();
            shouldAbort = messageBox.ShouldAbort;
            if (messageBox.IsBlocking)
            {
                MessageBoxClosed(cancelled, shouldAbort, true, seq, result);
            }
        }

        // -1 if cancelled without the abort, which would abort the macro before the value can be read (GCodes7.cpp:151-154)
        return HandleResult(gb, (cancelled && !shouldAbort) ? CodeResult.M291Cancelled : CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// Queue a message box and publish the head of the queue, see RepRap::SendAlert (RepRap.cpp:2374-2381) and MessageBox::Create
    /// (MessageBox.cpp:48-120). A full queue drops its oldest non-blocking box, or the head if all boxes block, as if they had timed out
    /// </summary>
    /// <param name="message">Message</param>
    /// <param name="title">Title</param>
    /// <param name="mode">Mode</param>
    /// <param name="timeout">Timeout in seconds</param>
    /// <param name="axisControls">Axes with jog buttons</param>
    /// <param name="limits">Limits, choices and the J flags, or null for the defaults</param>
    /// <returns>Sequence number of the new box</returns>
    private uint SendAlert(string message, string title, int mode, float timeout, long axisControls, MessageBoxLimits? limits)
    {
        for (int i = 0; i < MessageBoxes.Count;)
        {
            FakeMessageBox item = MessageBoxes[i];
            if (!item.IsBlocking && MessageBoxes.Count >= MaxMessageBoxes)
            {
                MessageBoxes.RemoveAt(i);
                TimeOutMessageBox(item);
            }
            else
            {
                i++;
            }
        }
        if (MessageBoxes.Count >= MaxMessageBoxes)
        {
            FakeMessageBox head = MessageBoxes[0];
            MessageBoxes.RemoveAt(0);
            TimeOutMessageBox(head);
        }

        limits ??= new();
        bool canCancel = (mode == 3) || (mode > 3 && limits.CanCancel);
        FakeMessageBox messageBox = new()
        {
            Seq = ++_lastMessageBoxSeq,
            Mode = mode,
            Message = message,
            Title = title,
            CanCancel = canCancel,
            ShouldAbort = limits.ShouldAbort,
            Timeout = (mode <= 1 || canCancel) ? (int)Math.Round(Math.Max(timeout, 0F) * 1000.0, MidpointRounding.ToEven) : 0,
            AxisControls = axisControls,
            Choices = limits.Choices,
            Default = limits.Default,
            Min = limits.Min,
            Max = limits.Max
        };
        MessageBoxes.Add(messageBox);
        PublishMessageBox();
        firmware.PlatformMessage(MessageTypeFlags.LogInfo, $"M291: - {((title.Length > 0) ? title : "[no title]")} - {message}", null);
        return messageBox.Seq;
    }

    /// <summary>
    /// Drop a box that has left the queue without M292, see MessageBox::TimeOut (MessageBox.cpp:181-190): a blocking box counts as cancelled if it
    /// has a cancel button, and input gets its default value
    /// </summary>
    private void TimeOutMessageBox(FakeMessageBox messageBox)
    {
        if (messageBox.IsBlocking)
        {
            MessageBoxClosed(messageBox.CanCancel, messageBox.ShouldAbort, false, messageBox.Seq, messageBox.Default);
        }
    }

    /// <summary>
    /// A blocking box has been closed, release the channels that wait for it, see GCodes::MessageBoxClosed (GCodes7.cpp:157-172)
    /// </summary>
    /// <param name="cancelled">Whether the box was cancelled</param>
    /// <param name="shouldAbort">Whether cancelling the box aborts the macro</param>
    /// <param name="m292">Whether M292 closed the box</param>
    /// <param name="seq">S parameter of M292 or the sequence number of the box that timed out</param>
    /// <param name="result">Value of R, or the default of a box that timed out, for input</param>
    private void MessageBoxClosed(bool cancelled, bool shouldAbort, bool m292, uint seq, object? result)
    {
        firmware.PlatformMessage(MessageTypeFlags.LogInfo,
            $"{(m292 ? "M292" : "Message box timed out")}: cancelled={(cancelled ? "true" : "false")} shouldAbort={(shouldAbort ? "true" : "false")}", null);
        foreach (FakeGCodeBuffer target in Buffers)
        {
            target.MessageAcknowledged(cancelled, shouldAbort, seq, result);
        }
    }

    /// <summary>
    /// Publish the head of the queue as state.messageBox and increment the sequence number of state, see the messageBox entry of the state table
    /// (RepRap.cpp:361), the object model table of MessageBox (MessageBox.cpp:17-30) and the StateUpdated calls (RepRap.cpp:2380, MessageBox.cpp:150)
    /// </summary>
    private void PublishMessageBox()
    {
        FakeMessageBox? head = MessageBoxes.FirstOrDefault();
        if (head is null)
        {
            Model.Set("state.messageBox", null);
            return;
        }

        Model.Set("state.messageBox", new JsonObject
        {
            ["axisControls"] = (head.Mode is 2 or 3) ? JsonValue.Create(head.AxisControls) : null,
            ["cancelButton"] = head.CanCancel,
            ["choices"] = (head.Mode == 4 && head.Choices is not null) ? new JsonArray([.. head.Choices.Select(choice => JsonValue.Create(choice))]) : null,
            ["default"] = (head.Mode >= 4) ? FakeObjectModel.ToNode(head.Default) : null,
            ["max"] = (head.Mode >= 5) ? FakeObjectModel.ToNode(head.Max) : null,
            ["message"] = head.Message,
            ["min"] = (head.Mode >= 5) ? FakeObjectModel.ToNode(head.Min) : null,
            ["mode"] = head.Mode,
            ["seq"] = head.Seq,
            ["timeout"] = head.Timeout,
            ["title"] = head.Title
        });
    }

    /// <summary>
    /// Clear the queue after a firmware reset, after which RRF starts without a box and counts the sequence numbers from 1 again (MessageBox.cpp:40, :66)
    /// </summary>
    private void ResetMessageBoxes()
    {
        _lastMessageBoxSeq = 0;
        if (MessageBoxes.Count > 0)
        {
            MessageBoxes.Clear();
            PublishMessageBox();
        }
    }

    #region Parameters as BinaryParser reads them
    /// <summary>
    /// Throw if a parameter is missing, see GCodeBuffer::MustSee (GCodeBuffer.cpp:578-584)
    /// </summary>
    private static void MustSee(FakeCode code, char letter)
    {
        if (!code.HasParameter(letter))
        {
            throw new FakeExpressionException($"missing parameter '{letter}'");
        }
    }

    /// <summary>
    /// Get a signed integer, see BinaryParser::GetIValue (BinaryParser.cpp:294-326): a float is truncated, an expression must give an integer
    /// </summary>
    private int GetIValue(FakeGCodeBuffer gb, FakeCode code, char letter)
    {
        CodeParameter parameter = code.GetParameter(letter)!;
        if (parameter.IsExpression)
        {
            object? value = Evaluate(gb, (string)parameter!);
            FakeExpressionEvaluator.ConvertToInteger(ref value, true);
            return (int)value!;
        }
        if (parameter.Type == typeof(float))
        {
            return (int)(float)parameter;
        }
        if (parameter.Type == typeof(int))
        {
            return (int)parameter;
        }
        if (parameter.Type == typeof(uint))
        {
            return (int)(uint)parameter;
        }
        throw new FakeExpressionException($"expected number after '{letter}'");
    }

    /// <summary>
    /// Get an unsigned integer, see BinaryParser::GetUIValue (BinaryParser.cpp:328-368)
    /// </summary>
    private uint GetUIValue(FakeGCodeBuffer gb, FakeCode code, char letter)
    {
        CodeParameter parameter = code.GetParameter(letter)!;
        if (parameter.IsExpression)
        {
            object? value = Evaluate(gb, (string)parameter!);
            FakeExpressionEvaluator.ConvertToUnsigned(ref value, true);
            return (uint)value!;
        }
        if (parameter.Type == typeof(float) && (float)parameter >= 0F)
        {
            return (uint)(float)parameter;
        }
        if (parameter.Type == typeof(int) && (int)parameter >= 0)
        {
            return (uint)(int)parameter;
        }
        if (parameter.Type == typeof(uint))
        {
            return (uint)parameter;
        }
        throw new FakeExpressionException($"expected non-negative integer after '{letter}'");
    }

    /// <summary>
    /// Get an unsigned integer below a limit, see GCodeBuffer::GetLimitedUIValue (GCodeBuffer.cpp:687-700)
    /// </summary>
    private uint GetLimitedUIValue(FakeGCodeBuffer gb, FakeCode code, char letter, uint maxValuePlusOne)
    {
        uint value = GetUIValue(gb, code, letter);
        if (value >= maxValuePlusOne)
        {
            throw new FakeExpressionException($"parameter '{letter}' too high");
        }
        return value;
    }

    /// <summary>
    /// Get a float, see BinaryParser::GetFValue (BinaryParser.cpp:260-292)
    /// </summary>
    private float GetFValue(FakeGCodeBuffer gb, FakeCode code, char letter)
    {
        CodeParameter parameter = code.GetParameter(letter)!;
        if (parameter.IsExpression)
        {
            object? value = Evaluate(gb, (string)parameter!);
            FakeExpressionEvaluator.ConvertToFloat(ref value, true);
            return ((RrfFloat)value!).Value;
        }
        if (parameter.Type == typeof(float))
        {
            return (float)parameter;
        }
        if (parameter.Type == typeof(int))
        {
            return (int)parameter;
        }
        if (parameter.Type == typeof(uint))
        {
            return (uint)parameter;
        }
        throw new FakeExpressionException($"expected number after '{letter}'");
    }

    /// <summary>
    /// Get a float that is not negative, see GCodeBuffer::GetNonNegativeFValue (GCodeBuffer.cpp:614-624)
    /// </summary>
    private float GetNonNegativeFValue(FakeGCodeBuffer gb, FakeCode code, char letter)
    {
        float value = GetFValue(gb, code, letter);
        return (value >= 0F) ? value : throw new FakeExpressionException("value must be not less than zero");
    }

    /// <summary>
    /// Get a string, see BinaryParser::GetPossiblyQuotedString (BinaryParser.cpp:573-605), which GetQuotedString calls (BinaryParser.h:98-102)
    /// </summary>
    private string GetQuotedString(FakeGCodeBuffer gb, FakeCode code, char letter, bool allowEmpty)
    {
        CodeParameter parameter = code.GetParameter(letter)!;
        string value;
        if (parameter.IsExpression)
        {
            value = FakeExpressionEvaluator.AppendAsString(Evaluate(gb, (string)parameter!));
        }
        else if (parameter.Type == typeof(string))
        {
            value = (string)parameter!;
        }
        else
        {
            throw new FakeExpressionException("expected a string expression");
        }

        if (!allowEmpty && value.Length == 0)
        {
            throw new FakeExpressionException("expected a non-empty string");
        }
        return value;
    }

    /// <summary>
    /// Get the value of a {...} parameter, see BinaryParser::GetExpression (BinaryParser.cpp:704-719)
    /// </summary>
    private object? GetExpression(FakeGCodeBuffer gb, FakeCode code, char letter)
    {
        CodeParameter parameter = code.GetParameter(letter)!;
        return parameter.IsExpression ? Evaluate(gb, (string)parameter!) : throw new FakeExpressionException("expected an expression inside { }");
    }
    #endregion
}
