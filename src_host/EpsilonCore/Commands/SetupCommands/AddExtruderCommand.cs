using EpsilonCore.Extrusion;
using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Adds an <see cref="Extruder"/> to a machine and joins its axis and actuator to the machine's
/// <see cref="CompositeKinematicSystem"/> through a one-to-one <see cref="KinematicsExtruder"/>. The axis and actuator
/// must already be added (<see cref="AddLinearAxisCommand"/>, <see cref="AddActuatorLinearCommand"/>) and not be part of
/// other kinematics. An extruder isn't homed: if its axis has no position it starts at 0.
/// </summary>
/// <param name="Extruder">The extruder to add.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record AddExtruderCommand(Extruder Extruder, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Add extruder '{Extruder.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        Entities entities = initialMachine.Entities;
        if (!entities.AxesLinear.TryGetValue(Extruder.AxisId, out AxisLinear? axis))
            return QueuedCommand.Error(this, $"Linear axis {Extruder.AxisId} of extruder '{Extruder.Name}' doesn't exist in machine '{initialMachine.Name}'");
        if (axis.KeepsPositionWhenUnpowered == false)
            return QueuedCommand.Error(this, $"Linear axis '{axis.Name}' of extruder '{Extruder.Name}' is set not to keep its position when unpowered, but a filament axis can't be homed");
        if (!entities.ActuatorsLinear.ContainsKey(Extruder.ActuatorId))
            return QueuedCommand.Error(this, $"Linear actuator {Extruder.ActuatorId} of extruder '{Extruder.Name}' doesn't exist in machine '{initialMachine.Name}'");
        if (initialMachine.MotionSystem.InputShapers.ContainsKey(new Motion.Shaping.ActuatorKey(true, Extruder.ActuatorId)))
            return QueuedCommand.Error(this, $"Linear actuator {Extruder.ActuatorId} of extruder '{Extruder.Name}' is input shaped, and extruders aren't");
        if (Extruder.HeaterId is uint heaterId && !entities.Heaters.ContainsKey(heaterId))
            return QueuedCommand.Error(this, $"Heater {heaterId} of extruder '{Extruder.Name}' doesn't exist in machine '{initialMachine.Name}'");
        if (Extruder.PressureAdvance < Duration.Zero)
            return QueuedCommand.Error(this, $"Extruder '{Extruder.Name}' can't have a negative pressure advance");
        if (Extruder.PressureAdvanceSmoothTime <= Duration.Zero || Extruder.PressureAdvanceSmoothTime > Extruder.MaxPressureAdvanceSmoothTime)
            return QueuedCommand.Error(this,
                $"The pressure advance smooth time of extruder '{Extruder.Name}' must be above 0 and at most {Extruder.MaxPressureAdvanceSmoothTime}");
        if (!(Extruder.FlowMultiplier > 0))
            return QueuedCommand.Error(this, $"Extruder '{Extruder.Name}' must have a positive flow multiplier");

        uint id = entities.Extruders.NextId();
        Result<MachineStatePredicted> withKinematics = AddKinematicsCommand.Add(initialMachine, new KinematicsDefinition(
            entities.Kinematics.NextId(), new KinematicsExtruder(Extruder.Name), [Extruder.ActuatorId], [], [Extruder.AxisId], [], [],
            ExtruderId: id));
        if (withKinematics.IsError)
            return QueuedCommand.Error(this, withKinematics.Exception.Message);

        Entities withEntities = withKinematics.Value!.Entities;
        MachineStatePredicted resultantMachine = withKinematics.Value! with
        {
            Entities = withEntities with
            {
                Extruders = withEntities.Extruders.Add(id, Extruder with { Id = id }),
                AxesLinear = axis.Pos is null
                    ? withEntities.AxesLinear.SetItem(axis.Id, axis with { Pos = Length.Zero })
                    : withEntities.AxesLinear,
            },
        };

        if (entities.Extruders.Values.Any(extruder => extruder.Name == Extruder.Name))
            return QueuedCommand.Warning(this,
                $"An extruder with the same name '{Extruder.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine,
                resultantMachine);

        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}
