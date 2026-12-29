using EpsilonCore.Commands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Machines;
using System.Collections.Immutable;

namespace EpsilonCore.Motion.Kinematics;

/// <summary>
/// One kinematics of a machine as it was added, kept in <see cref="Entities.Kinematics"/> by its
/// <see cref="KinematicsKey"/>: the <see cref="IKinematics"/>, the actuators and axes it joins (in the order it expects
/// them) and its endstop sets. The machine's <see cref="CompositeKinematicSystem"/> is built from these, so each fact is
/// stored once. An extruder's (<see cref="ExtruderId"/>) is added by <see cref="AddExtruderCommand"/> and recreated
/// through it.
/// </summary>
/// <param name="Id">The kinematics' id: the order it was added in, which is the order the composite system runs them.</param>
/// <param name="Kinematics">The kinematics.</param>
/// <param name="ActuatorIdsLinear">The ids of its linear actuators, in the order it expects them.</param>
/// <param name="ActuatorIdsRotational">The ids of its rotational actuators, in the order it expects them.</param>
/// <param name="AxisIdsLinear">The ids of its linear axes, in the order it expects them.</param>
/// <param name="AxisIdsRotational">The ids of its rotational axes, in the order it expects them.</param>
/// <param name="EndstopSets">Its endstop sets: set i homes its actuator i and its axis i, counting the linear ones
/// first.</param>
/// <param name="ExtruderId">The extruder it belongs to, or null if it isn't an extruder's.</param>
public sealed record KinematicsDefinition(
    uint Id,
    IKinematics Kinematics,
    IImmutableList<uint> ActuatorIdsLinear,
    IImmutableList<uint> ActuatorIdsRotational,
    IImmutableList<uint> AxisIdsLinear,
    IImmutableList<uint> AxisIdsRotational,
    IImmutableList<EndstopSet> EndstopSets,
    uint? ExtruderId = null) : IEntity
{
    /// <inheritdoc />
    public string Name => Kinematics.Name;

    /// <summary>
    /// The command that recreates the kinematics: an <see cref="AddKinematicsCommand"/> with its id, or, for an
    /// extruder's, an error, since <see cref="AddExtruderCommand"/> recreates it.
    /// </summary>
    /// <returns>The command, or an <see cref="InvalidOperationException"/> for an extruder's kinematics.</returns>
    public GenericHelpers.Result<ICommand> ToSetupCommand() => ExtruderId is uint extruder
        ? new InvalidOperationException($"Kinematics '{Name}' belongs to extruder {extruder}, which recreates it")
        : new AddKinematicsCommand(Kinematics, ActuatorIdsLinear, ActuatorIdsRotational, AxisIdsLinear, AxisIdsRotational, EndstopSets)
        {
            Id = Id,
        };

    /// <summary>
    /// Compares two definitions by their contents, lists included.
    /// </summary>
    /// <param name="other">The other definition.</param>
    /// <returns>True if they hold the same kinematics, ids and endstop sets.</returns>
    public bool Equals(KinematicsDefinition? other) =>
        other is not null && Id == other.Id && Equals(Kinematics, other.Kinematics) && ExtruderId == other.ExtruderId &&
        ActuatorIdsLinear.SequenceEqual(other.ActuatorIdsLinear) && ActuatorIdsRotational.SequenceEqual(other.ActuatorIdsRotational) &&
        AxisIdsLinear.SequenceEqual(other.AxisIdsLinear) && AxisIdsRotational.SequenceEqual(other.AxisIdsRotational) &&
        EndstopSets.SequenceEqual(other.EndstopSets);

    /// <summary>
    /// A hash of the id and kinematics, consistent with <see cref="Equals(KinematicsDefinition?)"/>.
    /// </summary>
    /// <returns>The hash.</returns>
    public override int GetHashCode() => HashCode.Combine(Id, Kinematics, ExtruderId);
}
