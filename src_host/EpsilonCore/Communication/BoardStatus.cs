using EpsilonCore.Commands;
using EpsilonProtocol;
using GenericHelpers;

namespace EpsilonCore.Communication;

/// <summary>
/// The state a board reports in a <see cref="CommandCode.STATUS_REPORT"/>.
/// </summary>
public enum BoardRunState : byte
{
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member
    Running = 0,
    Paused = 1,
    EmergencyStopped = 2,
    Faulted = 3,
#pragma warning restore CS1591 // Missing XML comment for publicly visible type or member
}

/// <summary>
/// A <see cref="CommandCode.STATUS_REPORT"/> received from a board.
/// </summary>
/// <param name="MachineId">Id of the machine queue the board belongs to.</param>
/// <param name="CommunicatorId">Id of the communicator the report came from.</param>
/// <param name="State">The board's state.</param>
/// <param name="LastCompletedCommandNumber">The number (see <see cref="CommandOutcome.CommandNumber"/>) of the last
/// queued command the board finished, or null if it hasn't finished any since its link session started.</param>
/// <param name="Moving">True while a stop tail is still running: the board reports again once its steppers are at
/// rest.</param>
public record BoardStatus(
    uint MachineId,
    uint CommunicatorId,
    BoardRunState State,
    ulong? LastCompletedCommandNumber,
    bool Moving = false)
{
    /// <summary>
    /// Builds the status from a decoded <see cref="CommandCode.STATUS_REPORT"/>.
    /// </summary>
    /// <param name="machineId">Id of the machine queue.</param>
    /// <param name="communicatorId">Id of the communicator the report came from.</param>
    /// <param name="message">The decoded message.</param>
    /// <param name="extendCommandNumber">Extends the report's 16-bit command number to 64 bits.</param>
    /// <returns>The status, or an error if the state is unknown.</returns>
    public static Result<BoardStatus> FromMessage(uint machineId, uint communicatorId, DecodedMessage message,
        Func<ushort, ulong> extendCommandNumber)
    {
        ulong state = message["state"].Bits;
        if (state > byte.MaxValue || !Enum.IsDefined(typeof(BoardRunState), (byte)state))
            return new ArgumentException($"Unrecognized {nameof(BoardRunState)} {state}.");

        return new BoardStatus(
            machineId,
            communicatorId,
            (BoardRunState)state,
            message["any_finished"].Bits != 0 ? extendCommandNumber((ushort)message["last_finished"].Bits) : null,
            message["moving"].Bits != 0);
    }
}
