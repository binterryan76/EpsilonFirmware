using EpsilonCore.Boards;
using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonCore.Probing;
using GenericHelpers;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Adds a <see cref="ZProbe"/> to a machine. Its pin must have been added (and not be live adjustable), and its axes
/// must be linear axes of the machine's kinematics that aren't an extruder's.
/// </summary>
/// <param name="Probe">The probe.</param>
/// <param name="LineNumber">Optional line number of the command in a program.</param>
public record AddZProbeCommand(ZProbe Probe, uint? LineNumber = null) : ICommand
{
    /// <inheritdoc />
    public string Description => $"Add Z probe '{Probe.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (Probe.Debounce < UnitsNet.Duration.Zero || Probe.Debounce > Endstop.MaxDebounce)
            return QueuedCommand.Error(this, $"The debounce time of Z probe '{Probe.Name}' must be from 0 to {Endstop.MaxDebounce}");
        if (Probe.Speed <= UnitsNet.Speed.Zero || Probe.Acceleration <= UnitsNet.Acceleration.Zero)
            return QueuedCommand.Error(this, $"The speed and acceleration of Z probe '{Probe.Name}' must be positive");
        if (Probe.AxisIdX == Probe.AxisIdY || Probe.AxisIdX == Probe.AxisIdZ || Probe.AxisIdY == Probe.AxisIdZ)
            return QueuedCommand.Error(this, $"Z probe '{Probe.Name}' needs three different axes");

        foreach (uint axisId in (uint[])[Probe.AxisIdX, Probe.AxisIdY, Probe.AxisIdZ])
        {
            if (!initialMachine.MotionSystem.CompositeKinematicSystem.AxisIdsLinear.Contains(axisId))
                return QueuedCommand.Error(this, $"Linear axis {axisId} of Z probe '{Probe.Name}' isn't in the machine's kinematics");
            if (initialMachine.Entities.IsExtrusionAxis(axisId))
                return QueuedCommand.Error(this, $"Axis {axisId} of Z probe '{Probe.Name}' is an extruder's filament axis");
        }

        Result<Pin> pin = AddPinCommand.FindAdded(initialMachine, Probe.Pin);
        if (pin.IsError)
            return QueuedCommand.Error(this, pin.Exception.Message);
        if (pin.Value!.LiveAdjustable)
            return QueuedCommand.Error(this,
                $"Pin '{pin.Value.Name}' is live adjustable, so it can't be used by Z probe '{Probe.Name}': probing depends on it");

        ZProbe probe = Probe with { Id = initialMachine.Entities.ZProbes.NextId(), Pin = pin.Value };
        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with { ZProbes = initialMachine.Entities.ZProbes.Add(probe.Id, probe) },
        };

        if (initialMachine.Entities.ZProbes.ContainsEntityWithName(probe.Name))
            return QueuedCommand.Warning(this,
                $"A Z probe with the same name '{probe.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine, resultantMachine);

        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}
