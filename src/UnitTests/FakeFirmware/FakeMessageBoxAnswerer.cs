using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer.Commands;
using Microsoft.Extensions.DependencyInjection;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Button a client presses on a message box, see the buttons of DWC's MessageBoxDialog.vue (DWC Meltingplot fork ba67293a, :65-78)
/// </summary>
public enum MessageBoxAnswerKind
{
    /// <summary>
    /// "Close" of mode 1, "OK" of modes 2 and 3
    /// </summary>
    Ok,

    /// <summary>
    /// "Cancel", shown only if state.messageBox.cancelButton is set
    /// </summary>
    Cancel,

    /// <summary>
    /// One of the choices of mode 4, by index
    /// </summary>
    Choice,

    /// <summary>
    /// "OK" of modes 5 to 7 with the value entered
    /// </summary>
    Value
}

/// <summary>
/// Answer of a client to a message box
/// </summary>
/// <param name="Kind">Button</param>
/// <param name="Value">Index of the choice, or the number or string entered</param>
public sealed record MessageBoxAnswer(MessageBoxAnswerKind Kind, object? Value = null)
{
    /// <summary>
    /// Press "Close" (mode 1) or "OK" (modes 2 and 3)
    /// </summary>
    public static MessageBoxAnswer Ok { get; } = new(MessageBoxAnswerKind.Ok);

    /// <summary>
    /// Press "Cancel"
    /// </summary>
    public static MessageBoxAnswer Cancel { get; } = new(MessageBoxAnswerKind.Cancel);

    /// <summary>
    /// Press the button of a choice (mode 4)
    /// </summary>
    /// <param name="index">Index of the choice</param>
    /// <returns>Answer</returns>
    public static MessageBoxAnswer Choice(int index) => new(MessageBoxAnswerKind.Choice, index);

    /// <summary>
    /// Enter a number (modes 5 and 6) or a string (mode 7) and press "OK"
    /// </summary>
    /// <param name="value">Value, an integer, a floating point number or a string</param>
    /// <returns>Answer</returns>
    public static MessageBoxAnswer Enter(object value) => new(MessageBoxAnswerKind.Value, value);
}

/// <summary>
/// A message box the answerer has seen, with the answer of the policy and the code sent for it
/// </summary>
/// <param name="Box">Copy of state.messageBox as DSF had it</param>
/// <param name="Answer">Answer of the policy, or null if it left the box open</param>
/// <param name="Code">M292 sent to DSF, or null</param>
public sealed record AnsweredMessageBox(MessageBox Box, MessageBoxAnswer? Answer, string? Code);

/// <summary>
/// Client that answers message boxes like DWC does, for tests that run macros with blocking boxes against the fake firmware.
/// <para>
/// In SBC mode only a client answers a box. RRF publishes the head of its queue as state.messageBox (RepRap.cpp:361, MessageBox.cpp:17-30 at RRF
/// 00da63feb), DSF reads it with the object model, and DWC shows it and sends M292 on the HTTP channel without waiting for the reply: POST
/// /machine/code?async=true (DWC MessageBoxDialog.vue:264-288, @duet3d/connectors RestConnector.js:516), which DSF's web server runs as a
/// SimpleCode on HTTP (DuetWebServer/Endpoints/MachineEndpoints.cs:187). The answerer does the same: it watches state.messageBox in the object
/// model of DSF, asks the policy once per box and sends the M292 that DWC would send as an asynchronous SimpleCode on HTTP. So DSF and the fake
/// firmware see the same codes and requests as with DWC and RRF. Like DWC it sees only the head of the queue.
/// </para>
/// <para>
/// An answer that DWC cannot give is a fault (<see cref="Fault"/>), and the answerer stops: a button that is not shown (Cancel without
/// cancelButton, nothing for mode 0, Ok on modes 4 to 7, a choice that does not exist) or a value that DWC refuses to confirm (not a number,
/// a fraction in mode 5, outside min and max, a string length outside min and max, MessageBoxDialog.vue:222-237).
/// </para>
/// </summary>
public sealed class FakeMessageBoxAnswerer : IAsyncDisposable
{
    /// <summary>
    /// Longest string DWC's input field takes when the box has no max (MessageBoxDialog.vue:60-61)
    /// </summary>
    private const int DefaultMaxStringLength = 100;

    /// <summary>
    /// Interval in which the answerer looks at the model even without an update, in ms
    /// </summary>
    private const int PollInterval = 50;

    private readonly FakeFirmwareHost _host;
    private readonly Func<MessageBox, MessageBoxAnswer?> _policy;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _task;
    private readonly List<AnsweredMessageBox> _answered = [];
    private Exception? _fault;

    /// <summary>
    /// Start answering
    /// </summary>
    /// <param name="host">Host whose DSF object model is watched and whose DSF gets the codes</param>
    /// <param name="policy">Policy that answers a box, or returns null to leave it open</param>
    internal FakeMessageBoxAnswerer(FakeFirmwareHost host, Func<MessageBox, MessageBoxAnswer?> policy)
    {
        _host = host;
        _policy = policy;
        _task = Task.Run(RunAsync);
    }

    /// <summary>
    /// Boxes seen so far, in order
    /// </summary>
    public IReadOnlyList<AnsweredMessageBox> Answered
    {
        get
        {
            lock (_answered)
            {
                return [.. _answered];
            }
        }
    }

    /// <summary>
    /// Error that stopped the answerer, e.g. an answer DWC cannot give, or null
    /// </summary>
    public Exception? Fault => Volatile.Read(ref _fault);

    /// <summary>
    /// Policy that presses what DWC preselects: "Close" or "OK" in modes 1 to 3, the default choice (else the first one) in mode 4, and in
    /// modes 5 to 7 the value DWC puts into the field (the default if it has the right type, else 0 or "", MessageBoxDialog.vue:155-158) when DWC
    /// accepts it, else the nearest value it accepts (min, else max, for a string min characters "x"). Boxes of mode 0 have no button and stay open.
    /// Mode 1 boxes are closed as well, because the fake firmware does not time them out and DWC shows the next box only when the head is gone
    /// </summary>
    /// <param name="box">Message box</param>
    /// <returns>Answer, or null to leave the box open</returns>
    public static MessageBoxAnswer? AcceptDefaults(MessageBox box)
    {
        switch (box.Mode)
        {
            case MessageBoxMode.CloseOnly:
            case MessageBoxMode.OkOnly:
            case MessageBoxMode.OkCancel:
                return MessageBoxAnswer.Ok;

            case MessageBoxMode.MultipleChoice:
                int count = box.Choices?.Count ?? 0;
                if (TryGetNumber(box.Default, out double defaultChoice) && defaultChoice == Math.Floor(defaultChoice) && defaultChoice >= 0 && defaultChoice < count)
                {
                    return MessageBoxAnswer.Choice((int)defaultChoice);
                }
                return (count > 0) ? MessageBoxAnswer.Choice(0) : box.CancelButton ? MessageBoxAnswer.Cancel : null;

            case MessageBoxMode.IntInput:
            case MessageBoxMode.FloatInput:
                double number = TryGetNumber(box.Default, out double defaultNumber) ? defaultNumber : 0;
                if (!IsValidNumber(box, number))
                {
                    bool isInt = box.Mode == MessageBoxMode.IntInput;
                    number = (box.Min is not null) ? (isInt ? Math.Ceiling(ToDouble(box.Min.Value)) : ToDouble(box.Min.Value))
                        : (box.Max is not null) ? (isInt ? Math.Floor(ToDouble(box.Max.Value)) : ToDouble(box.Max.Value)) : 0;
                }
                return MessageBoxAnswer.Enter(number);

            case MessageBoxMode.StringInput:
                string text = (GetDefault(box.Default) as string) ?? string.Empty;
                if (!IsValidString(box, text))
                {
                    text = new string('x', Math.Max(0, (int)Math.Ceiling(box.Min ?? 0F)));
                }
                return MessageBoxAnswer.Enter(text);

            default:
                return null;
        }
    }

    /// <summary>
    /// Build the M292 that DWC sends for an answer (MessageBoxDialog.vue:264-288)
    /// </summary>
    /// <param name="box">Message box</param>
    /// <param name="answer">Answer</param>
    /// <returns>Code to send</returns>
    /// <exception cref="InvalidOperationException">DWC cannot give this answer</exception>
    public static string GetCode(MessageBox box, MessageBoxAnswer answer)
    {
        int seq = box.Seq;
        switch (answer.Kind)
        {
            case MessageBoxAnswerKind.Ok when box.Mode is MessageBoxMode.CloseOnly or MessageBoxMode.OkOnly or MessageBoxMode.OkCancel:
                return $"M292 S{seq}";

            case MessageBoxAnswerKind.Cancel when box.Mode != MessageBoxMode.NoButtons && box.CancelButton:
                return $"M292 P1 S{seq}";

            case MessageBoxAnswerKind.Choice when box.Mode == MessageBoxMode.MultipleChoice:
                int index = Convert.ToInt32(answer.Value, CultureInfo.InvariantCulture);
                if (index < 0 || index >= (box.Choices?.Count ?? 0))
                {
                    throw new InvalidOperationException($"Message box {seq} has no choice {index}");
                }
                return $"M292 R{{{index.ToString(CultureInfo.InvariantCulture)}}} S{seq}";

            case MessageBoxAnswerKind.Value when box.Mode is MessageBoxMode.IntInput or MessageBoxMode.FloatInput:
                if (!TryGetNumber(answer.Value, out double number) || !IsValidNumber(box, number))
                {
                    throw new InvalidOperationException($"DWC does not accept {answer.Value ?? "null"} for message box {seq} (mode {box.Mode}, min {box.Min}, max {box.Max})");
                }
                return $"M292 R{{{number.ToString("R", CultureInfo.InvariantCulture)}}} S{seq}";

            case MessageBoxAnswerKind.Value when box.Mode == MessageBoxMode.StringInput:
                if (answer.Value is not string text || !IsValidString(box, text))
                {
                    throw new InvalidOperationException($"DWC does not accept {answer.Value ?? "null"} for message box {seq} (min {box.Min}, max {box.Max})");
                }
                return $"M292 R{{\"{text.Replace("\"", "\"\"").Replace("'", "''")}\"}} S{seq}";

            default:
                throw new InvalidOperationException($"DWC has no button for {answer.Kind} on message box {seq} of mode {box.Mode}" + ((answer.Kind == MessageBoxAnswerKind.Cancel) ? " without a cancel button" : string.Empty));
        }
    }

    /// <summary>
    /// Whether DWC confirms a number (canConfirm, MessageBoxDialog.vue:222-231)
    /// </summary>
    private static bool IsValidNumber(MessageBox box, double number) =>
        double.IsFinite(number) && (box.Mode != MessageBoxMode.IntInput || number == Math.Round(number)) &&
        (box.Min is null || number >= ToDouble(box.Min.Value)) && (box.Max is null || number <= ToDouble(box.Max.Value));

    /// <summary>
    /// Convert a float to the double that prints the same, as the JSON number DWC reads, so that 0.1F stays 0.1
    /// </summary>
    private static double ToDouble(float value) => double.Parse(value.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether DWC confirms a string (canConfirm, MessageBoxDialog.vue:233-235), which its field limits to max or 100 characters (:60-61)
    /// </summary>
    private static bool IsValidString(MessageBox box, string text) =>
        (box.Min is null || text.Length >= box.Min.Value) && (box.Max is null || text.Length <= box.Max.Value) && text.Length <= (int)(box.Max ?? DefaultMaxStringLength);

    /// <summary>
    /// Get the default value of a box, which DSF keeps as it was deserialized
    /// </summary>
    private static object? GetDefault(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        JsonElement { ValueKind: JsonValueKind.Number } element => element.GetDouble(),
        JsonElement => null,
        _ => value
    };

    /// <summary>
    /// Get a number from a default value or an answer
    /// </summary>
    private static bool TryGetNumber(object? value, out double number)
    {
        switch (GetDefault(value))
        {
            case float floatValue:
                number = ToDouble(floatValue);
                return true;
            case int or long or double or uint or decimal:
                number = Convert.ToDouble(GetDefault(value), CultureInfo.InvariantCulture);
                return true;
            default:
                number = 0;
                return false;
        }
    }

    /// <summary>
    /// Watch state.messageBox of DSF and answer each new head of the queue once
    /// </summary>
    private async Task RunAsync()
    {
        CancellationToken cancellationToken = _cts.Token;
        DuetControlServer.Model.ObjectModel model = _host.Model;
        int? lastSeq = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Task<bool> update = model.WaitForUpdateAsync(PollInterval, cancellationToken);

                MessageBox? box;
                using (await model.AccessReadOnlyAsync(cancellationToken))
                {
                    box = (MessageBox?)model.State.MessageBox?.Clone();
                }

                if (box is null)
                {
                    // A box with the same number after a reset of the firmware is a new one
                    lastSeq = null;
                }
                else if (box.Seq != lastSeq)
                {
                    lastSeq = box.Seq;
                    MessageBoxAnswer? answer = _policy(box);
                    string? code = (answer is null) ? null : GetCode(box, answer);
                    lock (_answered)
                    {
                        _answered.Add(new AnsweredMessageBox(box, answer, code));
                    }
                    if (code is not null)
                    {
                        await SendCodeAsync(code);
                    }
                }

                await update;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped
        }
        catch (Exception e)
        {
            Volatile.Write(ref _fault, e);
        }
    }

    /// <summary>
    /// Send a code like DWC does with noWait, see DuetWebServer/Endpoints/MachineEndpoints.cs:165-190
    /// </summary>
    private Task<string> SendCodeAsync(string code)
    {
        SimpleCode simpleCode = _host.Services.GetRequiredService<CommandFactory>().Create<SimpleCode>();
        simpleCode.Code = code;
        simpleCode.Channel = CodeChannel.HTTP;
        simpleCode.ExecuteAsynchronously = true;
        return simpleCode.ExecuteAsync();
    }

    /// <summary>
    /// Stop answering
    /// </summary>
    /// <returns>Asynchronous task</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _cts.Cancel();
            await _task;
            _cts.Dispose();
        }
    }

    /// <summary>
    /// Whether the answerer has been disposed
    /// </summary>
    private int _disposed;
}
