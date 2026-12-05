using EpsilonCore.Boards;
using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Machines;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Command to add a new <see cref="Boards.Endstop"/> to a <see cref="MachineStatePredicted"/>.
/// </summary>
/// <param name="Endstop"></param>
/// <param name="LineNumber"></param>
public record AddEndstopCommand(
    Endstop Endstop,
    uint? LineNumber = null) : ICommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Add endstop '{Endstop.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (IsLiveAdjustable(initialMachine, Endstop.Pin))
            return QueuedCommand.Error(this,
                $"Pin '{Endstop.Pin.Name}' is live adjustable, so it can't be used by endstop '{Endstop.Name}': homing depends on it");

        Endstop endstopToAdd = Endstop with
        {
            Id = initialMachine.Entities.Endstops.NextId()
        };


        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with
            {
                Endstops = initialMachine.Entities.Endstops.Add(endstopToAdd.Id, endstopToAdd),
            }
        };

        if (initialMachine.Entities.Endstops.ContainsEntityWithName(endstopToAdd.Name))
            return QueuedCommand.Warning(this,
                $"An endstop with the same name '{endstopToAdd.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine,
                resultantMachine);

        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }

    /// <summary>
    /// True if a pin, as the machine knows it, may be overridden live.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="pin">The pin.</param>
    /// <returns>True if the pin is live adjustable.</returns>
    internal static bool IsLiveAdjustable(MachineStatePredicted machine, IPin pin) =>
        pin.LiveAdjustable || (machine.Entities.Pins.TryGetValue(pin.Id, out Pin? known) && known.LiveAdjustable);
}
