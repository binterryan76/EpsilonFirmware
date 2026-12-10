using EpsilonCore.Commands;
using EpsilonCore.Machines;
using GenericHelpers;
using System.Diagnostics;
using UnitsNet;

namespace EpsilonCore.Planning;

/// <summary>
/// Estimates how long commands take to run by planning them with a <see cref="MotionPlanner"/> and adding up their
/// durations with a <see cref="RunTimeEstimator"/>. Only durations are kept: solved step data is discarded.
/// Commands after an unpredictable conditional command (such as homing) are planned from its predicted result.
///
/// It works in steps (<see cref="Advance"/>) so the <see cref="Engine.Planner"/> can preview a long program in spare
/// time, and more commands can be appended while it runs (<see cref="Append"/>). Each command's estimate is kept by
/// position, so the planner can subtract the commands it has already planned for real. Not thread safe.
/// </summary>
public sealed class RunTimePreview
{
    private readonly MotionPlanner motionPlanner;
    private readonly RunTimeEstimator estimator;
    private readonly Queue<ICommand> input = [];

    /// <summary>
    /// Positions (counted from the first command given to the preview) of planned commands not yet released by the
    /// <see cref="MotionPlanner"/>, in order. Each released command belongs to the front position.
    /// </summary>
    private readonly Queue<int> waitingPositions = [];

    private readonly List<double> secondsByPosition = [];
    private int nextPosition;

    /// <summary>
    /// Creates a preview.
    /// </summary>
    /// <param name="start">The machine before the first command.</param>
    /// <param name="commands">The commands to preview, in order.</param>
    /// <param name="measuredTemperature">Returns a thermometer's measured temperature, or null if it has none
    /// (then <see cref="Helpers.Constants.ESTIMATE_START_TEMPERATURE"/> is used).</param>
    /// <param name="speedFactor">The speed factor moves are solved at (see <see cref="MotionPlanner.SpeedFactor"/>).</param>
    public RunTimePreview(
        MachineStatePredicted start,
        IEnumerable<ICommand> commands,
        Func<uint, Temperature?> measuredTemperature,
        double speedFactor = 1.0)
    {
        motionPlanner = new MotionPlanner(start) { SpeedFactor = speedFactor, EncodeMoves = false };
        estimator = new RunTimeEstimator(measuredTemperature);
        Append(commands);
    }

    /// <summary>
    /// Raised on the thread calling <see cref="Advance"/> when a command's estimate becomes known: its position and
    /// its estimated seconds.
    /// </summary>
    public event Action<int, double>? CommandEstimated;

    /// <summary>
    /// Total estimated run time of the commands previewed so far.
    /// </summary>
    public Duration Total => estimator.Total;

    /// <summary>
    /// True once every command given so far has been previewed (or an invalid command stopped the preview).
    /// </summary>
    public bool IsComplete => Error is not null || (input.Count <= 0 && waitingPositions.Count <= 0);

    /// <summary>
    /// Why the preview stopped early, or null. The preview stops at the first invalid command; <see cref="Total"/>
    /// covers the commands before it.
    /// </summary>
    public string? Error { get; private set; }

    /// <summary>
    /// Number of commands given to the preview so far.
    /// </summary>
    public int CommandCount => nextPosition + input.Count;

    /// <summary>
    /// Number of commands the preview has planned so far (their estimates may still be waiting for moves to be solved).
    /// </summary>
    public int PreviewedCount => nextPosition;

    /// <summary>
    /// Estimates a whole program at once.
    /// </summary>
    /// <param name="start">The machine before the first command.</param>
    /// <param name="commands">The commands, in order.</param>
    /// <param name="measuredTemperature">Returns a thermometer's measured temperature, or null if it has none.</param>
    /// <param name="speedFactor">The speed factor moves are solved at (see <see cref="MotionPlanner.SpeedFactor"/>).</param>
    /// <returns>The estimated run time, or an error naming the first invalid command.</returns>
    public static Result<Duration> Estimate(
        MachineStatePredicted start,
        IEnumerable<ICommand> commands,
        Func<uint, Temperature?> measuredTemperature,
        double speedFactor = 1.0)
    {
        RunTimePreview preview = new(start, commands, measuredTemperature, speedFactor);
        preview.Advance(TimeSpan.MaxValue);
        return preview.Error is null ? preview.Total : new InvalidOperationException(preview.Error);
    }

    /// <summary>
    /// Adds commands after the ones already given.
    /// </summary>
    /// <param name="commands">The commands, in order.</param>
    public void Append(IEnumerable<ICommand> commands)
    {
        foreach (ICommand command in commands)
            input.Enqueue(command);
    }

    /// <summary>
    /// Returns the estimated seconds of the command at a position, or 0 if it isn't known yet.
    /// </summary>
    /// <param name="position">Position of the command, counted from the first command given to the preview.</param>
    /// <returns>The estimate in seconds.</returns>
    public double GetSeconds(int position) =>
        position >= 0 && position < secondsByPosition.Count ? secondsByPosition[position] : 0;

    /// <summary>
    /// Previews commands for up to <paramref name="budget"/>. Once every command has been planned, the waiting moves
    /// are solved too.
    /// </summary>
    /// <param name="budget">How long to work before returning.</param>
    /// <returns>True if the preview is complete.</returns>
    public bool Advance(TimeSpan budget)
    {
        long start = Stopwatch.GetTimestamp();
        while (!IsComplete)
        {
            if (input.Count <= 0)
            {
                EstimateReleased(motionPlanner.Flush());
                break;
            }

            ICommand command = input.Dequeue();
            int position = nextPosition++;
            secondsByPosition.Add(0);

            PlanStep step = motionPlanner.Plan(command);
            if (step.Kind == PlanStepKind.Planned)
                waitingPositions.Enqueue(position);
            EstimateReleased(step.ReadyToSend);

            if (step.Kind == PlanStepKind.Invalid)
            {
                string line = command.LineNumber is uint lineNumber ? $" (line {lineNumber})" : "";
                Error = $"'{command.Description}'{line} is invalid: {step.Error}";
                break;
            }

            if (Stopwatch.GetElapsedTime(start) >= budget)
                break;
        }

        return IsComplete;
    }

    /// <summary>
    /// Estimates released commands and records each one at its position.
    /// </summary>
    /// <param name="released">Commands released by the <see cref="MotionPlanner"/>, in order.</param>
    private void EstimateReleased(IReadOnlyList<QueuedCommand> released)
    {
        foreach (QueuedCommand queuedCommand in released)
        {
            double before = estimator.Total.Seconds;
            estimator.Estimate(queuedCommand);
            double seconds = estimator.Total.Seconds - before;

            if (waitingPositions.TryDequeue(out int position))
            {
                secondsByPosition[position] = seconds;
                CommandEstimated?.Invoke(position, seconds);
            }
        }
    }
}
