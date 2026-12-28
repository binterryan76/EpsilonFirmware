using EpsilonCore.Actuator;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Shaping;
using System.Collections.Immutable;
using EpsilonMotion;
using UnitsNet;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Sets or removes an actuator's <see cref="InputShaper"/> (<see cref="Motion.MotionSystem.InputShapers"/>), applied to
/// its stepper's motion by <see cref="EpsilonMotion.TrajectoryEncoder"/> from the next motion on. It changes how the
/// stepper's motion is filtered, so it brings the machine to rest first. Extruders' actuators aren't shaped. Warns when
/// the boards' stop tail (the slowest stepper's <see cref="StepperLimits.StopTailSeconds"/>) is shorter than the
/// shaper's period, since a stop isn't shaped and rings. Sends nothing.
/// </summary>
/// <param name="Actuator">The actuator.</param>
/// <param name="Shaper">The shaper, or null to remove the actuator's shaper.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetInputShaperCommand(ActuatorKey Actuator, InputShaper? Shaper, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => Shaper is InputShaper shaper
        ? $"Shape {(Actuator.IsLinear ? "linear" : "rotational")} actuator {Actuator.Id} with {shaper.Type} at {shaper.Frequency}"
        : $"Stop shaping {(Actuator.IsLinear ? "linear" : "rotational")} actuator {Actuator.Id}";

    /// <summary>
    /// Always true: a stepper's filter only changes at rest.
    /// </summary>
    public bool RequiresZeroVelocity => true;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        Entities entities = initialMachine.Entities;
        IActuator? actuator = Actuator.IsLinear
            ? entities.ActuatorsLinear.GetValueOrDefault(Actuator.Id)
            : entities.ActuatorsRotational.GetValueOrDefault(Actuator.Id);
        string kind = Actuator.IsLinear ? "Linear" : "Rotational";
        if (actuator is null)
            return QueuedCommand.Error(this, $"{kind} actuator {Actuator.Id} doesn't exist in machine '{initialMachine.Name}'");
        if (Actuator.IsLinear && entities.Extruders.Values.Any(extruder => extruder.ActuatorId == Actuator.Id))
            return QueuedCommand.Error(this, $"Actuator '{actuator.Name}' drives an extruder, and extruders aren't input shaped");

        IImmutableDictionary<ActuatorKey, InputShaper> shapers = initialMachine.MotionSystem.InputShapers;
        string? warning = null;
        if (Shaper is InputShaper shaper)
        {
            if (!(shaper.Frequency > Frequency.Zero) || shaper.Frequency > InputShaper.MaxFrequency)
                return QueuedCommand.Error(this, $"An input shaper's frequency must be above 0 and at most {InputShaper.MaxFrequency}");
            if (!(shaper.DampingRatio >= 0 && shaper.DampingRatio < 1))
                return QueuedCommand.Error(this, "An input shaper's damping ratio must be at least 0 and below 1");
            if (!Enum.IsDefined(shaper.Type))
                return QueuedCommand.Error(this, $"Unknown input shaper type {shaper.Type}");
            if (shapers.TryGetValue(Actuator, out InputShaper? current) && current == shaper)
                return QueuedCommand.Unnecessary(this, $"Actuator '{actuator.Name}' already has this input shaper");

            double stopTail = StepperSetup.DrivenSteppers(initialMachine.Entities).Select(stepper => stepper.Limits.StopTailSeconds)
                .DefaultIfEmpty(0).Max();
            if (stopTail < 1 / shaper.Frequency.Hertz)
                warning = $"The stop tail ({stopTail * 1000:0.#} ms) is shorter than the period of actuator '{actuator.Name}''s " +
                    $"shaper ({1000 / shaper.Frequency.Hertz:0.#} ms): stops aren't shaped, so they will ring";
            shapers = shapers.SetItem(Actuator, shaper);
        }
        else
        {
            if (!shapers.ContainsKey(Actuator))
                return QueuedCommand.Unnecessary(this, $"Actuator '{actuator.Name}' has no input shaper");
            shapers = shapers.Remove(Actuator);
        }

        MachineStatePredicted resultantMachine = initialMachine with
        {
            MotionSystem = initialMachine.MotionSystem with { InputShapers = shapers },
        };
        return warning is null
            ? QueuedCommand.Success(this, initialMachine, resultantMachine)
            : QueuedCommand.Warning(this, warning, initialMachine, resultantMachine);
    }
}
