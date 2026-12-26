using EpsilonCore.Commands;
using EpsilonCore.Machines;
using EpsilonMotion;

namespace EpsilonCore.Planning;

/// <summary>
/// A slice of a machine's motion: one <c>MOVE</c> for each board with a stepper that moves, all covering the same
/// stretch of time. Made by the <see cref="TrajectoryEncoder"/> from the continuous, smoothed motion of every stepper,
/// so slices don't line up with move commands: one slice may hold many short moves, and a long move spans several.
/// Slices are what boards number, acknowledge, complete and cancel; move commands are points in time on the stream of
/// slices and resolve once the slice that passes their end has completed. A slice is only ever made by the planner:
/// it can't be queued.
/// </summary>
/// <param name="Start">When the slice starts on the encoder's clock, in seconds.</param>
/// <param name="End">When the slice ends on the encoder's clock, in seconds.</param>
public sealed record TrajectorySlice(double Start, double End) : ICommand
{
    /// <summary>
    /// Describes the slice by its stretch of the encoder's clock.
    /// </summary>
    public string Description => $"Trajectory slice from {Start:0.####} s to {End:0.####} s";

    /// <summary>
    /// Slices don't come from a program line.
    /// </summary>
    public CommandSource? Source => null;

    /// <summary>
    /// Slices carry the motion on, so they never need the machine at rest.
    /// </summary>
    public bool RequiresZeroVelocity => false;

    /// <summary>
    /// Refuses: slices are made by the <see cref="TrajectoryEncoder"/>, not queued.
    /// </summary>
    /// <param name="initialMachine">Unused.</param>
    /// <returns>An error.</returns>
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine) =>
        QueuedCommand.Error(this, "Trajectory slices are made by the motion planner and can't be queued");
}
