using EpsilonCore.Actuator;
using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Adds a kinematics to a machine as a <see cref="KinematicsDefinition"/> in <see cref="Entities.Kinematics"/>, and
/// builds the machine's <see cref="CompositeKinematicSystem"/> again from them. A single machine has only one
/// <see cref="MotionSystem"/> and <see cref="CompositeKinematicSystem"/> but can contain multiple
/// <see cref="IKinematics"/>.
/// </summary>
/// <param name="Kinematics">Kinematic to add.</param>
/// <param name="ActuatorIdsLinear">The ids of the <see cref="IActuatorLinear"/>s used by the <paramref name="Kinematics"/>.</param>
/// <param name="ActuatorIdsRotational">The ids of the <see cref="IActuatorRotational"/>s used by the <paramref name="Kinematics"/>.</param>
/// <param name="AxisIdsLinear">The ids of the <see cref="AxisLinear"/>s used by the <paramref name="Kinematics"/>.</param>
/// <param name="AxisIdsRotational">The ids of the <see cref="AxisRotational"/>s used by the <paramref name="Kinematics"/>.</param>
/// <param name="EndstopSets">The <see cref="EndstopSet"/>s used by the <paramref name="Kinematics"/>.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record AddKinematicsCommand(
    IKinematics Kinematics,
    IReadOnlyList<uint> ActuatorIdsLinear,
    IReadOnlyList<uint> ActuatorIdsRotational,
    IReadOnlyList<uint> AxisIdsLinear,
    IReadOnlyList<uint> AxisIdsRotational,
    IReadOnlyList<EndstopSet> EndstopSets,
    CommandSource? Source = null)
    : ICommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Add kinematics '{Kinematics.Name}' to a motion system";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <summary>
    /// The kinematics' id, which sets the order kinematics run in, or null for the next free id (the order they are
    /// added in). Given by <see cref="KinematicsDefinition.ToSetupCommand"/> so a recreated machine keeps its ids.
    /// </summary>
    public uint? Id { get; init; }

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        KinematicsDefinition definition = new(
            Id ?? initialMachine.Entities.Kinematics.NextId(),
            Kinematics,
            [.. ActuatorIdsLinear],
            [.. ActuatorIdsRotational],
            [.. AxisIdsLinear],
            [.. AxisIdsRotational],
            [.. EndstopSets]);
        Result<MachineStatePredicted> added = Add(initialMachine, definition);
        return added.IsError
            ? QueuedCommand.Error(this, added.Exception.Message)
            : QueuedCommand.Success(this, initialMachine, added.Value!);
    }

    /// <summary>
    /// Adds a kinematics to a machine and builds its composite system again, keeping its compensations.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="definition">The kinematics, with its id.</param>
    /// <returns>The machine with it, or an <see cref="ArgumentException"/> saying why it can't be added.</returns>
    internal static Result<MachineStatePredicted> Add(MachineStatePredicted machine, KinematicsDefinition definition)
    {
        Result valid = CompositeKinematicSystem.Validate(machine.Entities, definition, machine.Name);
        if (valid.IsError)
            return valid.Exception;
        Entities entities = machine.Entities with { Kinematics = machine.Entities.Kinematics.Add(definition.Id, definition) };
        return machine with
        {
            Entities = entities,
            MotionSystem = machine.MotionSystem with
            {
                CompositeKinematicSystem = CompositeKinematicSystem.Build(entities, machine.MotionSystem.CompositeKinematicSystem.Compensations),
            },
        };
    }
}
