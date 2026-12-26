using EpsilonCore.Extrusion;
using EpsilonCore.Machines;
using UnitsNet;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Sets an <see cref="Extruder"/>'s <see cref="Extruder.PressureAdvance"/> (K) and, optionally, its
/// <see cref="Extruder.PressureAdvanceSmoothTime"/>, from the moves after it on (a calibration print can change K per
/// layer). A new K takes effect while moving: where it changes, the extruder's advance changes by the difference times
/// its speed, which the smoothing turns into a ramp. A new smooth time changes how the extruder's motion is smoothed,
/// so it brings the machine to rest first (<see cref="RequiresZeroVelocity"/>). Sends nothing.
/// </summary>
/// <param name="ExtruderId">Id of the extruder in <see cref="Entities.Extruders"/>.</param>
/// <param name="PressureAdvance">The new K: 0 or more.</param>
/// <param name="SmoothTime">The new smooth time (above 0, at most <see cref="Extruder.MaxPressureAdvanceSmoothTime"/>),
/// or null to keep the current one.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetPressureAdvanceCommand(uint ExtruderId, Duration PressureAdvance, Duration? SmoothTime = null,
    CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => SmoothTime is Duration smoothTime
        ? $"Set extruder {ExtruderId}'s pressure advance to {PressureAdvance.Seconds:0.####} s, smoothed over {smoothTime}"
        : $"Set extruder {ExtruderId}'s pressure advance to {PressureAdvance.Seconds:0.####} s";

    /// <summary>
    /// True if the command changes the smooth time, which can only change at rest.
    /// </summary>
    public bool RequiresZeroVelocity => SmoothTime is not null;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (!initialMachine.Entities.Extruders.TryGetValue(ExtruderId, out Extruder? extruder))
            return QueuedCommand.Error(this, $"Extruder {ExtruderId} doesn't exist in machine '{initialMachine.Name}'");
        if (PressureAdvance < Duration.Zero)
            return QueuedCommand.Error(this, $"Extruder '{extruder.Name}' can't have a negative pressure advance");
        if (SmoothTime is Duration smoothTime && (smoothTime <= Duration.Zero || smoothTime > Extruder.MaxPressureAdvanceSmoothTime))
            return QueuedCommand.Error(this,
                $"The pressure advance smooth time of extruder '{extruder.Name}' must be above 0 and at most {Extruder.MaxPressureAdvanceSmoothTime}");

        Extruder changed = extruder with
        {
            PressureAdvance = PressureAdvance,
            PressureAdvanceSmoothTime = SmoothTime ?? extruder.PressureAdvanceSmoothTime,
        };
        if (changed == extruder)
            return QueuedCommand.Unnecessary(this, $"Extruder '{extruder.Name}' already has these pressure advance settings");

        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with { Extruders = initialMachine.Entities.Extruders.SetItem(ExtruderId, changed) },
        };
        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}
