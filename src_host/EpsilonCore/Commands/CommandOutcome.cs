using EpsilonCore.Communication;
using GenericHelpers;
using System.Collections.Immutable;

namespace EpsilonCore.Commands;

/// <summary>
/// How a queued command ended on a board.
/// </summary>
public enum CommandOutcomeStatus : byte
{
    /// <summary>
    /// The command finished normally (for example the endstop triggered or the temperature was reached).
    /// </summary>
    Success = 0,

    /// <summary>
    /// The command's condition wasn't met before its timeout.
    /// </summary>
    TimedOut = 1,

    /// <summary>
    /// The command failed on the board.
    /// </summary>
    Failed = 2,
}

/// <summary>
/// The result of one board's part of a queued command, reported with either <see cref="CommandCode.COMMAND_COMPLETE"/>
/// or <see cref="CommandCode.COMMAND_RESULT"/>.
/// </summary>
/// <param name="CommunicatorId">The communicator the result came from.</param>
/// <param name="CommandNumber">The board's number for the command: the count of queued commands sent to it before
/// this one since its link session started.</param>
/// <param name="Status">How the command ended.</param>
/// <param name="CompletionTick">Board clock tick when the command finished.</param>
/// <param name="Data">The command's <c>RESULT</c> data from <c>protocol.def</c> (for example a measured temperature),
/// decoded with <see cref="CommunicationSchema.DecodeResult"/>. Empty for <see cref="CommandCode.COMMAND_COMPLETE"/>.</param>
public record CommandOutcome(
    uint CommunicatorId,
    ulong CommandNumber,
    CommandOutcomeStatus Status,
    ulong CompletionTick,
    ImmutableArray<byte> Data)
{
    /// <summary>
    /// Builds the outcome of a decoded <see cref="CommandCode.COMMAND_COMPLETE"/> or
    /// <see cref="CommandCode.COMMAND_RESULT"/>.
    /// </summary>
    /// <param name="communicatorId">The communicator the message came from.</param>
    /// <param name="commandNumber">The message's command number, extended to 64 bits.</param>
    /// <param name="message">The decoded message.</param>
    /// <returns>The outcome, or an error if the message is neither or its status is unknown.</returns>
    public static Result<CommandOutcome> FromMessage(uint communicatorId, ulong commandNumber, DecodedMessage message)
    {
        ulong completionTick = message["completion_tick"].Bits;
        if (message.Definition.Name == nameof(CommandCode.COMMAND_COMPLETE))
            return new CommandOutcome(communicatorId, commandNumber, CommandOutcomeStatus.Success, completionTick, []);

        if (message.Definition.Name != nameof(CommandCode.COMMAND_RESULT))
            return new ArgumentException($"{message.Definition.Name} isn't a command outcome.");

        ulong status = message["status"].Bits;
        if (status > byte.MaxValue || !Enum.IsDefined(typeof(CommandOutcomeStatus), (byte)status))
            return new ArgumentException($"Unrecognized {nameof(CommandOutcomeStatus)} {status}.");

        return new CommandOutcome(communicatorId, commandNumber, (CommandOutcomeStatus)status, completionTick,
            message["data"].Data);
    }
}
