using EpsilonCore.Machines;
using EpsilonCore.Machines.Faults;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Sets whether faults of one type may be cleared automatically (for example by a trigger) instead of only by a person.
/// Logs a warning whenever it allows a fault type that <see cref="FaultPolicy.Default"/> doesn't, so the startup script
/// records every weakened safety setting. Takes effect when it resolves, like any other setup command.
/// </summary>
/// <param name="FaultType">The fault type to change.</param>
/// <param name="AutoClearable">True to allow faults of this type to be cleared automatically.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetFaultPolicyCommand(FaultType FaultType, bool AutoClearable, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description =>
        $"{(AutoClearable ? "Allow" : "Disallow")} automatic clearing of {FaultType} faults";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (initialMachine.FaultPolicy.CanAutoClear(FaultType) == AutoClearable)
            return QueuedCommand.Unnecessary(this,
                $"{FaultType} faults are already {(AutoClearable ? "allowed" : "not allowed")} to be cleared automatically");

        MachineStatePredicted resultantMachine = initialMachine with
        {
            FaultPolicy = initialMachine.FaultPolicy.With(FaultType, AutoClearable)
        };

        if (AutoClearable && !FaultPolicy.Default.CanAutoClear(FaultType))
            return QueuedCommand.Warning(this,
                $"{FaultType} faults are now allowed to be cleared automatically, which is less cautious than the default",
                initialMachine,
                resultantMachine);

        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}
