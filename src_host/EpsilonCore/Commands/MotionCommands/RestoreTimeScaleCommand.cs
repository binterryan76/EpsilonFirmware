using EpsilonCore.Boards;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Communication;
using EpsilonCore.Machines;

namespace EpsilonCore.Commands.MotionCommands;

/// <summary>
/// Returns every board's virtual clock rate (k) to 1 where it runs in the queue. The engine plans it in front of the
/// first move replanned after a <see cref="SetSpeedFactorCommand"/> slowed the frozen moves, so those moves run at the
/// new speed factor without being slowed again. It is never planned again after a pause or reset, because the boards
/// return k to 1 whenever they discard their queues.
/// </summary>
internal sealed record RestoreTimeScaleCommand : IScheduledCommand
{
    /// <inheritdoc />
    public string Description => "Return the boards' virtual clock to full speed";

    /// <inheritdoc />
    public uint? LineNumber => null;

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <summary>
    /// Creates a <see cref="CommandCode.SET_TIME_SCALE"/> packet for every board of the machine.
    /// </summary>
    /// <param name="initialMachine">The machine before the command.</param>
    /// <returns>The command, which doesn't change the machine.</returns>
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        List<DataPacket> dataPackets = [];
        List<GenericHelpers.Result<BoardMessage>> messages = [];
        foreach (Board board in initialMachine.Entities.Boards.Values.DistinctBy(board => board.CommunicatorId))
        {
            GenericHelpers.Result<DataPacket> dataPacket = SetSpeedFactorCommand.CreateTimeScalePacket(board, CommandCode.SET_TIME_SCALE, 1.0);
            if (dataPacket.IsError)
                return QueuedCommand.Error(this, dataPacket.Exception.Message);
            dataPackets.Add(dataPacket.Value);
            messages.Add(SetSpeedFactorCommand.CreateTimeScaleMessage(board, CommandCode.SET_TIME_SCALE, 1.0));
        }

        return QueuedCommand.Success(this, initialMachine, initialMachine, [.. dataPackets]).WithMessages(messages);
    }
}
