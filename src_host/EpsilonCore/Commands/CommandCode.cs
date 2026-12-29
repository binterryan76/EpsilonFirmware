using EpsilonCore.Helpers; using GenericHelpers;

namespace EpsilonCore.Commands;

/// <summary>
/// The code that starts each message. These values must match the messages in <c>protocol.def</c>, which defines
/// their fields (see the "Communication Protocol" page of the Obsidian documentation).
/// Note: These values should never exceed byte.MaxValue.
///
/// Ranges:
/// <list type="bullet">
/// <item>1-127: Queued commands (host to board). They are stored in the board's command buffer, run in order,
/// travel behind a <see cref="EpsilonProtocol.CommandTiming"/> prefix, and their completion is reported by the cumulative
/// <see cref="PROGRESS"/> (and, for conditional commands, <see cref="COMMAND_RESULT"/> first).</item>
/// <item>128-191: Immediate commands (host to board). The board acts on them as soon as they are received,
/// they never enter the command buffer and are never answered with a completion message.</item>
/// <item>240-255: Messages from the board to the host.</item>
/// </list>
/// </summary>
public enum CommandCode
{
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member
    // Queued commands (host to board).
    MOVE = 1,
    MOVE_INTO_ENDSTOPS = 2,
    PROBE = 4,
    DWELL = 5,
    SET_TIME_SCALE = 3,
    CONFIG_STEPPER = 10,
    CONFIG_STOP_TAIL = 11,
    CONFIG_TMC_UART = 12,
    TMC_WRITE = 13,
    CONFIG_THERMISTOR = 14,
    CONFIG_HEATER = 15,
    CONFIG_TEMPERATURE_FAN = 16,
    SET_TARGET_TEMP = 20,
    WAIT_FOR_TEMP = 21,
    TURN_HEATER_OFF = 22,
    SET_MOTORS_ENABLED = 23,
    QUEUED_SET_PIN_OUTPUT = 24,
    QUEUED_EMERGENCY_STOP = 25,

    /// <summary>
    /// Does nothing and takes no time: completes once the board reaches it.
    /// </summary>
    MARKER = 26,
    BLINK_PIN = 100,

    // Immediate commands (host to board).
    EMERGENCY_STOP = 128,
    PAUSE = 129,
    RESUME = 130,
    CLEAR_FAULTS = 131,
    BABYSTEP = 132,
    STATUS_QUERY = 133,
    CLOCK_SYNC_REQUEST = 134,
    SET_TIME_SCALE_NOW = 135,
    SET_TEMPERATURE_OFFSET = 136,
    SET_PIN_OUTPUT = 137,
    RESET = 138,
    IDENTIFY = 139,
    CANCEL_FROM = 140,
    HEATERS_OFF = 141,
    MOTORS_DISABLE = 142,
    WATCH_PIN = 143,

    // Messages from the board to the host.
    TEMPERATURES = 241,
    STEPPER_POSITIONS = 242,
    PIN_CHANGED = 243,
    FAULT_REPORT = 244,
    IDENTIFY_RESPONSE = 245,
    PIN_LIST = 246,
    PROGRESS = 247,
    CLOCK_SYNC_RESPONSE = 248,
    STATUS_REPORT = 249,
    COMMAND_RESULT = 250,
    DISPLAY_TEXT = 253,
    ERROR = 254,
#pragma warning restore CS1591 // Missing XML comment for publicly visible type or member
}

/// <summary>
/// Helpers for <see cref="CommandCode"/>.
/// </summary>
public static class CommandCodeHelpers
{
    /// <summary>
    /// First value of the immediate command range.
    /// </summary>
    public const byte IMMEDIATE_RANGE_START = 128;

    /// <summary>
    /// Last value of the immediate command range.
    /// </summary>
    public const byte IMMEDIATE_RANGE_END = 191;

    /// <summary>
    /// Converts a <see cref="byte"/> to a <see cref="CommandCode"/> if a corresponding value exists.
    /// </summary>
    /// <param name="commandCodeByte">The byte to convert.</param>
    /// <returns>The command code, or an error if the byte isn't a known command code.</returns>
    public static Result<CommandCode> ToCommandCode(this byte commandCodeByte)
    {
        if (Enum.IsDefined(typeof(CommandCode), (int)commandCodeByte))
            return (CommandCode)commandCodeByte;

        return new ArgumentException($"{nameof(CommandCode)} doesn't contain a value for {commandCodeByte}.");
    }

    /// <summary>
    /// Returns true if the board acts on this command as soon as it is received instead of queueing it.
    /// </summary>
    /// <param name="commandCode">The command code to check.</param>
    /// <returns>True for codes 128 to 191.</returns>
    public static bool IsImmediate(this CommandCode commandCode) =>
        (byte)commandCode >= IMMEDIATE_RANGE_START && (byte)commandCode <= IMMEDIATE_RANGE_END;

    /// <summary>
    /// Returns true if this command is stored in the board's command buffer and run in order.
    /// </summary>
    /// <param name="commandCode">The command code to check.</param>
    /// <returns>True for codes 1 to 127.</returns>
    public static bool IsQueued(this CommandCode commandCode) =>
        (byte)commandCode > 0 && (byte)commandCode < IMMEDIATE_RANGE_START;
}
