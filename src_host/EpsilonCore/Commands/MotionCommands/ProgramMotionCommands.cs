using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Compensation;
using EpsilonCore.Motion.Kinematics;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Commands.MotionCommands;

/// <summary>
/// Waits with the machine at rest (G-code's <c>G4</c>): every board gets a <see cref="CommandCode.DWELL"/>, so the
/// commands after it start that much later.
/// </summary>
/// <param name="Duration">How long to wait. Must not be negative; zero is unnecessary.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record DwellCommand(Duration Duration, CommandSource? Source = null) : IScheduledCommand
{
    /// <summary>
    /// The longest dwell accepted.
    /// </summary>
    private static readonly Duration MaxDuration = Duration.FromHours(24);

    /// <inheritdoc />
    public string Description => $"Dwell for {Duration}";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (!double.IsFinite(Duration.Seconds) || Duration < Duration.Zero || Duration > MaxDuration)
            return QueuedCommand.Error(this, $"A dwell must be from 0 to {MaxDuration} but was {Duration}");
        if (Duration <= Duration.Zero)
            return QueuedCommand.Unnecessary(this, "A dwell of no time is unnecessary");

        return (QueuedCommand.Success(this, initialMachine, initialMachine) with { ExpectedDuration = Duration })
            .WithMessages([.. initialMachine.Entities.Boards.Values.DistinctBy(board => board.CommunicatorId)
                .Select(board => BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.DWELL), Duration))]);
    }
}

/// <summary>
/// Waits until the moves before it have finished (G-code's <c>M400</c>, and <c>M2</c> at a program's end): it needs
/// the machine at rest and takes no time, so the commands after it start once the motion has settled. Sends nothing.
/// </summary>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record WaitForMovesCommand(CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => "Wait for the moves to finish";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine) =>
        QueuedCommand.Success(this, initialMachine, initialMachine);
}

/// <summary>
/// Enables or disables stepper drivers with the machine at rest (G-code's <c>M17</c>, <c>M18</c> and <c>M84</c>), with a
/// <see cref="CommandCode.SET_MOTORS_ENABLED"/> to each board. With axes, it acts on every actuator of the kinematics
/// those axes belong to (a SCARA's X moves both arm joints). Disabling loses the actuators' positions, so it unhomes the
/// axes of those kinematics (extruders' filament axes, which are never homed, keep their positions). A disabled driver
/// is enabled again by the next move that uses it.
/// </summary>
/// <param name="Enabled">True to enable the drivers, false to disable them.</param>
/// <param name="AxesLinear">Ids of linear axes whose kinematics' actuators to act on, or null.</param>
/// <param name="AxesRotational">Ids of rotational axes whose kinematics' actuators to act on, or null. With neither, every
/// actuator is acted on.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetMotorsEnabledCommand(
    bool Enabled,
    IImmutableSet<uint>? AxesLinear = null,
    IImmutableSet<uint>? AxesRotational = null,
    CommandSource? Source = null) : IScheduledCommand
{
    /// <inheritdoc />
    public string Description => (Enabled ? "Enable" : "Disable") + (IsAll ? " every motor" : " the motors of some axes");

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <summary>
    /// True if every actuator is acted on.
    /// </summary>
    private bool IsAll => (AxesLinear is null || AxesLinear.Count <= 0) && (AxesRotational is null || AxesRotational.Count <= 0);

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        CompositeKinematicSystem system = initialMachine.MotionSystem.CompositeKinematicSystem;
        List<IActuator> actuators = [];
        HashSet<uint> unhomeLinear = [];
        HashSet<uint> unhomeRotational = [];
        if (IsAll)
        {
            actuators.AddRange(initialMachine.Entities.ActuatorsLinear.Values);
            actuators.AddRange(initialMachine.Entities.ActuatorsRotational.Values);
            unhomeLinear.UnionWith(initialMachine.Entities.AxesLinear.Keys);
            unhomeRotational.UnionWith(initialMachine.Entities.AxesRotational.Keys);
        }
        else
        {
            IEnumerable<(uint Id, bool IsLinear)> axes = [.. (AxesLinear ?? []).Select(id => (id, true)),
                .. (AxesRotational ?? []).Select(id => (id, false))];
            foreach ((uint axisId, bool isLinear) in axes)
            {
                if (system.FindKinematicsOfAxis(axisId, isLinear) is not { } found)
                    return QueuedCommand.Error(this, $"{(isLinear ? "Linear" : "Rotational")} axis {axisId} isn't part of the kinematics of machine '{initialMachine.Name}'");
                IKinematics kinematics = found.Kinematics;
                actuators.AddRange(system.ActuatorsLinear.Skip(found.FirstActuatorLinear).Take((int)kinematics.ActuatorLinearCount));
                actuators.AddRange(system.ActuatorsRotational.Skip(found.FirstActuatorRotational).Take((int)kinematics.ActuatorRotationalCount));
                unhomeLinear.UnionWith(system.AxisIdsLinear.Skip(found.FirstAxisLinear).Take((int)kinematics.AxisLinearCount));
                unhomeRotational.UnionWith(system.AxisIdsRotational.Skip(found.FirstAxisRotational).Take((int)kinematics.AxisRotationalCount));
            }
        }

        // One message per board with a mask of its steppers.
        Dictionary<uint, byte> masks = [];
        foreach (IActuator actuator in actuators)
        {
            if (actuator is not IStepper { BoardStepper: byte stepper } || actuator.BoardId < 0 ||
                !initialMachine.Entities.Boards.TryGetValue((uint)actuator.BoardId, out Board? board))
                continue;
            masks[board.CommunicatorId] = (byte)(masks.GetValueOrDefault(board.CommunicatorId) | (1 << stepper));
        }

        MachineStatePredicted resultantMachine = initialMachine;
        if (!Enabled)
        {
            // A disabled stepper loses its position; filament axes are never homed and keep theirs.
            resultantMachine = initialMachine.WithAxes(
                initialMachine.Entities.AxesLinear.ToImmutableDictionary(pair => pair.Key, pair =>
                    unhomeLinear.Contains(pair.Key) && !initialMachine.Entities.IsExtrusionAxis(pair.Key) ? pair.Value with { Pos = null } : pair.Value),
                initialMachine.Entities.AxesRotational.ToImmutableDictionary(pair => pair.Key, pair =>
                    unhomeRotational.Contains(pair.Key) ? pair.Value with { Pos = null } : pair.Value));
        }

        return QueuedCommand.Success(this, initialMachine, resultantMachine).WithMessages(
            [.. masks.Select(pair => BoardMessage.Encode(pair.Key, nameof(CommandCode.SET_MOTORS_ENABLED), pair.Value, Enabled))]);
    }
}

/// <summary>
/// Makes axes read as the given positions without moving them (G-code's <c>G92</c>), by changing the program's offsets
/// (<see cref="ProgramOffsets"/>, the first of <see cref="CompositeKinematicSystem.Compensations"/>): the machine stays
/// where it is and later positions are counted from there. The axes must be homed (extruders' filament axes always
/// are). Travel limits still apply to where the axes really are. Sends nothing.
/// </summary>
/// <param name="Linear">The positions linear axes are to read as, by axis id.</param>
/// <param name="Rotational">The positions rotational axes are to read as, by axis id.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetAxisPositionsCommand(
    IImmutableDictionary<uint, Length> Linear,
    IImmutableDictionary<uint, Angle> Rotational,
    CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => $"Set axis positions ({string.Join(", ", [.. Linear.Select(pair => $"linear axis {pair.Key}: {pair.Value}"), .. Rotational.Select(pair => $"rotational axis {pair.Key}: {pair.Value}")])})";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (Linear.Count <= 0 && Rotational.Count <= 0)
            return QueuedCommand.Unnecessary(this, "No axis positions were given");

        CompositeKinematicSystem system = initialMachine.MotionSystem.CompositeKinematicSystem;
        ProgramOffsets offsets = system.ProgramOffsets;
        ImmutableDictionary<uint, Length>.Builder linear = offsets.Linear.ToImmutableDictionary().ToBuilder();
        ImmutableDictionary<uint, Angle>.Builder rotational = offsets.Rotational.ToImmutableDictionary().ToBuilder();

        // Logical + offset is where the axis is in the machine's own coordinates; the new offset makes that the target.
        foreach ((uint axisId, Length target) in Linear)
        {
            if (!initialMachine.Entities.AxesLinear.TryGetValue(axisId, out AxisLinear? axis) || !system.AxisIdsLinear.Contains(axisId))
                return QueuedCommand.Error(this, $"Linear axis {axisId} isn't part of the kinematics of machine '{initialMachine.Name}'");
            if (axis.Pos is not Length position)
                return QueuedCommand.Error(this, $"Linear axis '{axis.Name}' must be homed before its position can be set");
            linear[axisId] = position + offsets.OffsetOf(axisId) - target;
        }
        foreach ((uint axisId, Angle target) in Rotational)
        {
            if (!initialMachine.Entities.AxesRotational.TryGetValue(axisId, out AxisRotational? axis) || !system.AxisIdsRotational.Contains(axisId))
                return QueuedCommand.Error(this, $"Rotational axis {axisId} isn't part of the kinematics of machine '{initialMachine.Name}'");
            if (axis.Pos is not Angle position)
                return QueuedCommand.Error(this, $"Rotational axis '{axis.Name}' must be homed before its position can be set");
            rotational[axisId] = position + offsets.RotationalOffsetOf(axisId) - target;
        }

        Result<MachineStatePredicted> result = SetBedMeshCommand.KeepPhysicalPositions(initialMachine, system,
            system.WithCompensation(new ProgramOffsets(linear.ToImmutable(), rotational.ToImmutable())));
        return result.IsError
            ? QueuedCommand.Error(this, result.Exception.Message)
            : QueuedCommand.Success(this, initialMachine, result.Value!);
    }
}

/// <summary>
/// Removes axes' program offsets (set with <see cref="SetAxisPositionsCommand"/>), so they read as where they are in
/// the machine's own coordinates again. G-code's <c>G28</c> does this before homing. Sends nothing.
/// </summary>
/// <param name="AxesLinear">Ids of linear axes to reset, or null.</param>
/// <param name="AxesRotational">Ids of rotational axes to reset, or null. With neither, every axis is reset.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record ResetProgramOffsetsCommand(
    IImmutableSet<uint>? AxesLinear = null,
    IImmutableSet<uint>? AxesRotational = null,
    CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => "Reset program offsets";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        CompositeKinematicSystem system = initialMachine.MotionSystem.CompositeKinematicSystem;
        ProgramOffsets offsets = system.ProgramOffsets;
        bool all = (AxesLinear is null || AxesLinear.Count <= 0) && (AxesRotational is null || AxesRotational.Count <= 0);
        ProgramOffsets reset = all ? ProgramOffsets.None : new ProgramOffsets(
            offsets.Linear.RemoveRange(AxesLinear ?? []), offsets.Rotational.RemoveRange(AxesRotational ?? []));
        if (reset == offsets || (reset.IsEmpty && offsets.IsEmpty))
            return QueuedCommand.Success(this, initialMachine, initialMachine);

        Result<MachineStatePredicted> result = SetBedMeshCommand.KeepPhysicalPositions(initialMachine, system,
            system.WithCompensation(reset.IsEmpty ? null : reset));
        return result.IsError
            ? QueuedCommand.Error(this, result.Exception.Message)
            : QueuedCommand.Success(this, initialMachine, result.Value!);
    }
}
