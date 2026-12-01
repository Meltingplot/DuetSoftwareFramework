using System.Collections.Generic;
using DuetAPI;
using DuetAPI.Commands;
using DuetControlServer.Link.Protocol.Shared;

namespace UnitTests.FakeFirmware;

/// <summary>
/// Background macros of the fake firmware: daemon.g on the Daemon channel (<see cref="FakeFirmware.EmulateDaemon"/>), the expression triggers of
/// M581.1 (<see cref="FakeFirmware.EmulateExpressionTriggers"/>) and M118, with which daemon.g reports. Ground truth is RRF 00da63feb (Meltingplot fork)
/// </summary>
internal sealed partial class FakeGCodes
{
    #region daemon.g
    /// <summary>
    /// Whether daemon.g has been started once, see GCodes::daemonRunning
    /// </summary>
    private bool _daemonRunning;

    /// <summary>
    /// Whether DSF has reported daemon.g missing. The fake does not look for it again, see <see cref="StartDaemon"/>
    /// </summary>
    private bool _daemonMissing;

    /// <summary>
    /// Start daemon.g on the idle Daemon channel, see the DaemonGCode() branch of GCodes::SpinGCodeBuffer (GCodes.cpp:710-728): once RRF has processed
    /// its configuration and the channel runs no macro, it waits 1 s (10 s after the first start) and runs daemon.g as an asynchronous system macro,
    /// without an error if the file does not exist. The channel takes no other codes at its base level. Like G4, the wait is not waited for: with
    /// <see cref="FakeFirmware.EmulateMachine"/> the clock moves on by it. A missing daemon.g is looked for only once, because RRF looks again every
    /// 10 s of real time, which the clock of the fake does not have
    /// </summary>
    /// <param name="gb">Daemon channel</param>
    /// <returns>Whether the state of the channel has changed</returns>
    private bool StartDaemon(FakeGCodeBuffer gb)
    {
        if (_daemonMissing || firmware.ProcessingConfig || gb.MachineState.Previous is not null || gb.IsDoingFile || gb.PendingMacroCall is not null)
        {
            return false;
        }

        if (firmware.EmulateMachine)
        {
            SetClock(_clockMs + (_daemonRunning ? 10000 : 1000));
        }
        _daemonRunning = true;
        DoFileMacro(gb, "daemon.g", false, AsyncSystemMacroCode, [], null, found => _daemonMissing = !found);
        return true;
    }
    #endregion

    #region M118
    /// <summary>
    /// M118, see GCodes2.cpp:2233-2344: send the S text with a line feed as a message to the destination of P (0 generic, the default, 1 USB, 2 aux,
    /// 3 HTTP, 4 Telnet). L sets the log level of the message (0 off, 1 warn, 2 info, 3 debug, LogLevel in CANlib RRF3Common.h:149), and without P
    /// the message goes to the log only (GCodes2.cpp:2289-2313, MessageType.h:76-101); in SBC mode RRF still sends it to DSF unless it is not logged
    /// (Platform.cpp:3319-3330, see <see cref="FakeFirmware.PlatformMessage"/>). daemon.g reports its warnings and the net-feed watchdog with it
    /// (daemon.g:82, :356). Not emulated: P5 to P7 and MQTT
    /// </summary>
    private ActResult EchoMessage(FakeGCodeBuffer gb, FakeCode code)
    {
        if (!code.HasParameter('S'))
        {
            throw new FakeExpressionException("missing parameter 'S'");
        }
        string message = GetString(gb, code, 'S');
        MessageTypeFlags type = MessageTypeFlags.GenericMessage;
        if (code.HasParameter('P'))
        {
            int destination = GetInt(gb, code, 'P');
            switch (destination)
            {
                case 0:
                    break;
                case 1:
                    type = MessageTypeFlags.UsbMessage;
                    break;
                case 2:
                    type = MessageTypeFlags.AuxMessage;
                    break;
                case 3:
                    type = MessageTypeFlags.HttpMessage;
                    break;
                case 4:
                    type = MessageTypeFlags.TelnetMessage;
                    break;
                case 5:
                case 6:
                case 7:
                    firmware.LogUnemulated($"{code} (destination)");
                    return HandleResult(gb, CodeResult.Ok, string.Empty);
                default:
                    return HandleResult(gb, CodeResult.Error, $"Invalid message type: {destination}");
            }
        }
        if (code.HasParameter('L'))
        {
            if (!code.HasParameter('P'))
            {
                type = MessageTypeFlags.NoDestinationMessage;
            }
            uint logLevel = GetUInt(gb, code, 'L');
            if (logLevel >= 4)
            {
                throw new FakeExpressionException("parameter 'L' too high");
            }
            type = logLevel switch
            {
                0 => type | MessageTypeFlags.LogOff,
                1 => (type & ~MessageTypeFlags.LogOff) | MessageTypeFlags.LogWarn,
                2 => (type & ~MessageTypeFlags.LogOff) | MessageTypeFlags.LogInfo,
                _ => type & ~MessageTypeFlags.LogOff
            };
        }
        firmware.PlatformMessage(type, message + "\n", null);
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }
    #endregion

    #region Expression triggers
    /// <summary>
    /// Trigger on an expression, see TriggerItem with an expression (TriggerItem.cpp:78-193)
    /// </summary>
    private sealed class ExpressionTrigger
    {
        /// <summary>
        /// Expression of P
        /// </summary>
        public string Expression { get; set; } = string.Empty;

        /// <summary>
        /// Enable condition of R: 0 always, 1 only while printing, 2 only while not printing, -1 disabled
        /// </summary>
        public int Condition { get; set; }

        /// <summary>
        /// Time in ms the expression has to stay true before the trigger fires (D)
        /// </summary>
        public long ConfirmMilliseconds { get; set; }

        /// <summary>
        /// Value of the expression at the last check (TriggerItem::exprResult)
        /// </summary>
        public bool Result { get; set; }

        /// <summary>
        /// Whether the expression has become true and waits for its confirmation (TriggerItem::confirming)
        /// </summary>
        public bool Confirming { get; set; }

        /// <summary>
        /// Clock when the expression became true (TriggerItem::whenBecameTrue)
        /// </summary>
        public long WhenBecameTrue { get; set; }
    }

    /// <summary>
    /// Configured expression triggers by number
    /// </summary>
    private readonly SortedDictionary<int, ExpressionTrigger> _expressionTriggers = [];

    /// <summary>
    /// M581.1, see TriggerItem::Configure (TriggerItem.cpp:196-420): T selects the trigger, P"expression" sets the expression and P-1 deletes the trigger,
    /// R the enable condition (0 for a new trigger) and D the confirmation time. The initial value of the expression is taken at once, so the trigger
    /// fires only when the expression changes from false to true (TriggerItem.cpp:369-388); an expression that cannot be evaluated is an error and
    /// clears the trigger. Not emulated: K (other actions than running triggerN.g), U (an action line), the report without parameters, locked triggers
    /// and the default of the enable condition of a trigger that was configured with M581 before
    /// </summary>
    private ActResult ConfigureExpressionTrigger(FakeGCodeBuffer gb, FakeCode code)
    {
        if (!code.HasParameter('T'))
        {
            throw new FakeExpressionException("missing parameter 'T'");
        }
        int number = (int)GetUInt(gb, code, 'T');
        if (number >= MaxTriggers)
        {
            throw new FakeExpressionException($"parameter 'T' too high");
        }
        if (code.HasParameter('K') || code.HasParameter('U') || !(code.HasParameter('P') || code.HasParameter('R') || code.HasParameter('D')))
        {
            firmware.LogUnemulated($"{code} (M581.1 without P, R or D, or with K or U)");
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }

        CodeParameter? p = code.GetParameter('P');
        if (p is not null && p.Type != typeof(string) && GetInt(gb, code, 'P') == -1)
        {
            _expressionTriggers.Remove(number);
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }

        bool isNew = !_expressionTriggers.TryGetValue(number, out ExpressionTrigger? trigger);
        trigger ??= new ExpressionTrigger();
        if (code.HasParameter('D'))
        {
            trigger.ConfirmMilliseconds = GetUInt(gb, code, 'D');
        }
        if (p is not null)
        {
            trigger.Expression = GetString(gb, code, 'P');
        }
        if (trigger.Expression.Length == 0)
        {
            // A trigger without expression or inputs is unused (TriggerItem::IsUnused), R does not apply to it
            return HandleResult(gb, CodeResult.Ok, string.Empty);
        }
        if (code.HasParameter('R'))
        {
            trigger.Condition = GetInt(gb, code, 'R');
        }
        else if (isNew)
        {
            trigger.Condition = 0;
        }

        trigger.Confirming = false;
        try
        {
            trigger.Result = EvaluateTriggerExpression(trigger);
        }
        catch (FakeExpressionException)
        {
            _expressionTriggers.Remove(number);
            throw;
        }
        _expressionTriggers[number] = trigger;
        return HandleResult(gb, CodeResult.Ok, string.Empty);
    }

    /// <summary>
    /// Evaluate the expression of a trigger like TriggerItem::EvaluateExpression, as a boolean. The fake evaluates it in the context of the Trigger
    /// channel, RRF without a channel
    /// </summary>
    private bool EvaluateTriggerExpression(ExpressionTrigger trigger) => Evaluate(this[CodeChannel.Trigger], trigger.Expression) switch
    {
        bool value => value,
        _ => throw new FakeExpressionException("expected a boolean expression")
    };

    /// <summary>
    /// Check the expression triggers that are not pending, see GCodes::CheckTriggers (GCodes.cpp:1017-1025) and TriggerItem::Check (TriggerItem.cpp:
    /// 149-193): a trigger fires once its expression has changed from false to true and stayed true for D ms of the clock, if the enable condition
    /// allows it (PrintMonitor::IsPrinting for R1 and R2). An expression that cannot be evaluated disables the trigger with an error message
    /// </summary>
    private void CheckExpressionTriggers()
    {
        if (!firmware.EmulateExpressionTriggers)
        {
            return;
        }

        foreach ((int number, ExpressionTrigger trigger) in _expressionTriggers)
        {
            if (trigger.Condition < 0 || (TriggersPending & (1u << number)) != 0)
            {
                continue;
            }

            bool triggered;
            try
            {
                bool oldValue = trigger.Result;
                trigger.Result = EvaluateTriggerExpression(trigger);
                if (!trigger.Result)
                {
                    trigger.Confirming = false;
                }
                else if (!oldValue && !trigger.Confirming)
                {
                    trigger.Confirming = true;
                    trigger.WhenBecameTrue = _clockMs;
                }
                triggered = trigger.Confirming && _clockMs - trigger.WhenBecameTrue >= trigger.ConfirmMilliseconds;
                if (triggered)
                {
                    trigger.Confirming = false;
                }
            }
            catch (FakeExpressionException e)
            {
                trigger.Condition = -1;
                firmware.PlatformMessage(MessageTypeFlags.ErrorMessageFlag | MessageTypeFlags.GenericMessage | MessageTypeFlags.LogWarn,
                    $"{e.Message}\nTrigger {number} disabled\n", null);
                continue;
            }

            if (triggered && (trigger.Condition == 0 || 2 - trigger.Condition == (IsPrinting ? 1 : 0)))
            {
                TriggersPending |= 1u << number;
            }
        }
    }
    #endregion
}
