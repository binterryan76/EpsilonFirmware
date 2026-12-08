using EpsilonCore.Boards;
using EpsilonCore.Communication;
using EpsilonCore.Machines;
using EpsilonCore.Thermal;
using GenericHelpers;
using System.Diagnostics;

namespace EpsilonCore.Commands.ThermalCommands;

/// <summary>
/// Turns off the heater of a temperature controller (<see cref="Heater.Activated"/> becomes false). Off is not the same
/// as a target of 0 °C: a machine in a room below freezing would have to heat to reach that.
/// <see cref="SetTargetTempCommand"/> turns the heater on again. Temperature offsets don't apply while it is off, and a
/// <see cref="WaitForTempCommand"/> on it is refused.
/// </summary>
/// <param name="TempControllerIndex">Id of the temperature controller whose heater turns off.</param>
/// <param name="LineNumber">Line of the program the command came from, if any.</param>
public record TurnHeaterOffCommand(uint TempControllerIndex, uint? LineNumber = null) : IScheduledCommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Turn off the heater of temperature controller {TempControllerIndex}";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (!initialMachine.Entities.TempControllers.TryGetValue(TempControllerIndex, out TempController? tempController))
            return QueuedCommand.TempControllerNotAssignedToMachine(this, TempControllerIndex, initialMachine.Name);

        if (!initialMachine.Entities.Boards.TryGetValue(tempController.BoardId, out Board? board))
            return QueuedCommand.Error(this, $"Machine '{initialMachine.Name}' doesn't contain board {tempController.BoardId} but that is the board the temperature controller belongs to");

        if (!initialMachine.Entities.Heaters.TryGetValue(tempController.HeaterId, out Heater? heater))
            return QueuedCommand.Error(this, $"Machine '{initialMachine.Name}' doesn't contain heater {tempController.HeaterId} used by temperature controller {TempControllerIndex}");

        if (!heater.Activated)
            return QueuedCommand.Unnecessary(this, $"Heater '{heater.Name}' is already off");

        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with
            {
                Heaters = initialMachine.Entities.Heaters.SetItem(tempController.HeaterId, heater with { Activated = false }),
            }
        };

        Result<DataPacket> dataPacket = DataPacket.New(
            board.CommunicatorId,
            0,
            CommandCode.TURN_HEATER_OFF,
            board.ToByteArray(TempControllerIndex));

        Debug.Assert(dataPacket.IsSuccess);

        return QueuedCommand.Success(this, initialMachine, resultantMachine, [dataPacket.Value])
            .WithMessages([BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.TURN_HEATER_OFF), TempControllerIndex)]);
    }
}
