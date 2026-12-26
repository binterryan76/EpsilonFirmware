using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Command to add an <see cref="AxisLinear"/> to a <see cref="MachineStatePredicted"/>.
/// </summary>
/// <param name="Axis"></param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record AddLinearAxisCommand(AxisLinear Axis, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Add axis '{Axis.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        AxisLinear axisToAdd = Axis with
        {
            Id = initialMachine.Entities.AxesLinear.NextId()
        };

        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with
            {
                AxesLinear = initialMachine.Entities.AxesLinear.Add(axisToAdd.Id, axisToAdd)
            }
        };

        if (initialMachine.ContainsAxisName(axisToAdd.Name))
            return QueuedCommand.Warning(this,
                $"Machine '{initialMachine.Name}' already has an axis with the name '{axisToAdd.Name}'",
                initialMachine,
                resultantMachine);

        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}
