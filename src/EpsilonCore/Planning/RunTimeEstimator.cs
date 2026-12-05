using EpsilonCore.Commands;
using EpsilonCore.Machines;
using UnitsNet;

namespace EpsilonCore.Planning;

/// <summary>
/// Adds up the run time of planned commands, in order. Scheduled commands and solved moves use their
/// <see cref="QueuedCommand.ExpectedDuration"/>; <see cref="IConditionalCommand"/>s use
/// <see cref="IConditionalCommand.EstimateDuration"/> with a <see cref="ThermalEstimate"/> that follows the heaters
/// over the estimated time. Instant commands and user inputs count as 0 s.
/// Not thread safe.
/// </summary>
/// <param name="measuredTemperature">Returns a thermometer's measured temperature, or null if it has none.</param>
public sealed class RunTimeEstimator(Func<uint, Temperature?> measuredTemperature)
{
    /// <summary>
    /// The modelled temperatures.
    /// </summary>
    public ThermalEstimate Thermal { get; } = new(measuredTemperature);

    /// <summary>
    /// Total estimated run time of every command passed to <see cref="Estimate"/>.
    /// </summary>
    public Duration Total { get; private set; } = Duration.Zero;

    /// <summary>
    /// Estimates a planned command's run time, adds it to <see cref="Total"/> and lets the modelled heaters run for
    /// that long. Call it in the order the commands run, after their moves are solved.
    /// </summary>
    /// <param name="queuedCommand">A planned command.</param>
    /// <returns>The command, with <see cref="QueuedCommand.EstimatedDuration"/> set if it is conditional.</returns>
    public QueuedCommand Estimate(QueuedCommand queuedCommand)
    {
        MachineStatePredicted? machine = queuedCommand.InitialMachine ?? queuedCommand.ResultantMachine;
        Duration duration = queuedCommand.Command is IConditionalCommand conditionalCommand
            ? conditionalCommand.EstimateDuration(queuedCommand, Thermal)
            : queuedCommand.ExpectedDuration;
        if (duration < Duration.Zero)
            duration = Duration.Zero;

        if (machine is not null)
            Thermal.Advance(machine, duration);
        Total += duration;

        return queuedCommand.Command is IConditionalCommand
            ? queuedCommand with { EstimatedDuration = duration }
            : queuedCommand;
    }
}
