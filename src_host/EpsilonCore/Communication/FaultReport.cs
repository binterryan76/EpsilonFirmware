using EpsilonCore.Commands;
using EpsilonCore.Machines.Faults;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Immutable;

namespace EpsilonCore.Communication;

/// <summary>
/// Why a board faulted, from a <see cref="CommandCode.FAULT_REPORT"/>. The board sends one per fault before the
/// <see cref="CommandCode.STATUS_REPORT"/> that says it is <see cref="BoardRunState.Faulted"/>.
/// </summary>
/// <param name="Type">The fault type the code maps to; <see cref="FaultType.BoardFault"/> for a code this host doesn't
/// know.</param>
/// <param name="Code">The code's name in the <c>FAULT</c> enum of <c>protocol.def</c>, or its number if unnamed.</param>
/// <param name="Entity">What faulted: a temperature controller, thermometer pin or actuator id, depending on the
/// code.</param>
/// <param name="Tick">The board's clock tick when the fault was detected.</param>
/// <param name="Detail">A code-specific number, 0 if none.</param>
public sealed record FaultReport(FaultType Type, string Code, ulong Entity, ulong Tick, long Detail)
{
    /// <summary>
    /// The fault type of each code in the <c>FAULT</c> enum of <c>protocol.def</c>, by name, so the numbers live only
    /// in <c>protocol.def</c>.
    /// </summary>
    public static ImmutableDictionary<string, FaultType> FaultTypes { get; } = new Dictionary<string, FaultType>
    {
        ["HEATER_RUNAWAY"] = FaultType.HeaterRunaway,
        ["HEATER_UNREACHABLE"] = FaultType.HeaterUnreachable,
        ["THERMISTOR_OPEN"] = FaultType.ThermistorOpen,
        ["MOTOR_OVERCURRENT"] = FaultType.MotorOvercurrent,
        ["DRIVER_UNREACHABLE"] = FaultType.DriverUnreachable,
        // The host didn't deliver the next MOVE in time.
        ["RAN_DRY"] = FaultType.CommunicationFailed,
    }.ToImmutableDictionary();

    /// <summary>
    /// Reads a <see cref="CommandCode.FAULT_REPORT"/>.
    /// </summary>
    /// <param name="message">The decoded message.</param>
    /// <returns>The report, or an error if the message isn't a <see cref="CommandCode.FAULT_REPORT"/>.</returns>
    public static Result<FaultReport> FromMessage(DecodedMessage message)
    {
        if (message.Definition.Code != (byte)CommandCode.FAULT_REPORT)
            return new ArgumentException($"{message.Definition.Name} isn't a {nameof(CommandCode.FAULT_REPORT)}.");

        ulong number = message["code"].Bits;
        FieldDefinition codeField = (FieldDefinition)message.Definition.Items.First(item => item.Name == "code");
        string? name = codeField.Enum?.NameOf(number);
        FaultType type = name is not null && FaultTypes.TryGetValue(name, out FaultType known) ? known : FaultType.BoardFault;
        return new FaultReport(type, name ?? number.ToString(), message["entity"].Bits, message["tick"].Bits,
            (long)message["detail"].Bits);
    }

    /// <summary>
    /// Describes the fault for the log.
    /// </summary>
    /// <param name="source">The board's name.</param>
    /// <returns>The description, such as "Board reported HEATER_RUNAWAY (entity 1)". A
    /// <c>DRIVER_UNREACHABLE</c> also says why each attempt failed (<see cref="Actuator.Tmc2209.DescribeWriteFailure"/>).</returns>
    public string Describe(string source) => Code == "DRIVER_UNREACHABLE"
        ? $"{source} reported {Code} (stepper {Entity}: {Actuator.Tmc2209.DescribeWriteFailure(Detail)})"
        : $"{source} reported {Code} (entity {Entity}{(Detail != 0 ? $", detail {Detail}" : "")})";
}
