using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Commands.MotionCommands;

/// <summary>
/// Command to move the machine to the specified position.
/// </summary>
public record MoveCommand : IScheduledCommand
{
    /// <summary>
    /// Final positions of the linear axes involved in the move.
    /// </summary>
    public IImmutableDictionary<uint, Length> PositionsLinear { get; private init; }

    /// <summary>
    /// Requested speed of the linear axes involved in the move.
    /// A move needs a linear or a rotational speed for its axes: with neither it is refused when queued.
    /// </summary>
    public Speed? RequestedSpeedLinear { get; private init; }

    /// <summary>
    /// Final positions of the rotational axes involved in the move.
    /// </summary>
    public IImmutableDictionary<uint, Angle> PositionsRotational { get; private init; }

    /// <summary>
    /// Requested speed of the rotational axes involved in the move.
    /// A move needs a linear or a rotational speed for its axes: with neither it is refused when queued.
    /// </summary>
    public RotationalSpeed? RequestedSpeedRotational { get; private init; }

    /// <summary>
    /// The toolhead's acceleration limit for this move (from G-code's <c>M204</c>), or null for only the actuators'
    /// limits. Scaled by the speed factor squared; each actuator still keeps to its own limits.
    /// </summary>
    public Acceleration? RequestedAcceleration { get; private init; }

    /// <inheritdoc />
    public CommandSource? Source { get; private init; } = null;

    /// <summary>
    /// Indicates whether the move is absolute or relative. 
    /// If true, the positions are the final position of the move.
    /// If false, they are relative to the current position.
    /// </summary>
    public bool AbsoluteMove { get; private init; } = true;

    /// <inheritdoc />
    public string Description { get; private init; }

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <summary>
    /// Split linear moves into many small segments of this size.
    /// </summary>
    private static readonly Length segmentDistanceLinear = Length.FromMillimeters(0.1);

    /// <summary>
    /// Split rotational moves into many small segments of this size.
    /// </summary>
    private static readonly Angle segmentDistanceRotational = Angle.FromDegrees(0.1);

    private MoveCommand(
        IImmutableDictionary<uint, Length>? linearPositions,
        Speed? requestedSpeedLinear,
        IImmutableDictionary<uint, Angle>? rotationalPositions,
        RotationalSpeed? requestedSpeedRotational,
        bool absoluteMove,
        CommandSource? source,
        Acceleration? requestedAcceleration)
    {
        RequestedAcceleration = requestedAcceleration;
        PositionsLinear = linearPositions is null ? ImmutableDictionary<uint, Length>.Empty : linearPositions;
        RequestedSpeedLinear = requestedSpeedLinear;
        PositionsRotational = rotationalPositions is null ? ImmutableDictionary<uint, Angle>.Empty : rotationalPositions;
        RequestedSpeedRotational = requestedSpeedRotational;
        Description = GetMoveDescription(linearPositions, requestedSpeedLinear, rotationalPositions, requestedSpeedRotational);
        Source = source;
        AbsoluteMove = absoluteMove;
    }

    /// <summary>
    /// Returns either a new <see cref="MoveCommand"/> or an error if the inputs are invalid.
    /// </summary>
    /// <param name="linearPositions"></param>
    /// <param name="requestedSpeedLinear"></param>
    /// <param name="rotationalPositions"></param>
    /// <param name="requestedSpeedRotational"></param>
    /// <param name="absoluteMove"></param>
    /// <param name="source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
    /// <param name="requestedAcceleration"><inheritdoc cref="RequestedAcceleration" path="/summary"/></param>
    /// <returns></returns>
    public static Result<MoveCommand> New(
        IImmutableDictionary<uint, Length>? linearPositions = null,
        Speed? requestedSpeedLinear = null,
        IImmutableDictionary<uint, Angle>? rotationalPositions = null,
        RotationalSpeed? requestedSpeedRotational = null,
        bool absoluteMove = true,
        CommandSource? source = null,
        Acceleration? requestedAcceleration = null)
    {
        if (requestedAcceleration is Acceleration acceleration && !(acceleration > Acceleration.Zero))
            return new ArgumentException("A move's acceleration must be positive.");

        if ((linearPositions is null || linearPositions.Count <= 0) &&
           (rotationalPositions is null || rotationalPositions.Count <= 0))
            return new ArgumentException("Move contains no linear positions nor rotational positions.");

        if (requestedSpeedLinear < Speed.Zero || requestedSpeedRotational < RotationalSpeed.Zero)
            return new ArgumentException("Move cannot have a negative speed.");

        return new MoveCommand(
            linearPositions,
            requestedSpeedLinear,
            rotationalPositions,
            requestedSpeedRotational,
            absoluteMove,
            source,
            requestedAcceleration);
    }

    private static string GetPositionsString<TKey, TValue>(IImmutableDictionary<TKey, TValue> positions)
    {
        return string.Join(", ", positions.Select(kvp => $"(initialAxis {kvp.Key}: {kvp.Value})"));
    }

    private static string GetMoveDescription(
        IImmutableDictionary<uint, Length>? linearPositions,
        Speed? linearSpeed,
        IImmutableDictionary<uint, Angle>? rotationalPositions,
        RotationalSpeed? rotationalSpeed)
    {
        string speedString;
        if (linearSpeed.HasValue)
            speedString = "at " + linearSpeed.Value.ToString();
        else if (rotationalSpeed.HasValue)
            speedString = "at " + rotationalSpeed.Value.ToString();
        else
            speedString = "at current speed.";

        bool hasLinearPositions = linearPositions is not null && linearPositions.Any();
        bool hasRotationalPositions = rotationalPositions is not null && rotationalPositions.Any();
        string linearPositionsString = $"linear positions: {(linearPositions is not null ? GetPositionsString(linearPositions) : string.Empty)}";
        string rotationalPositionsString = $"rotational positions: {(rotationalPositions is not null ? GetPositionsString(rotationalPositions) : string.Empty)}";
        if (hasLinearPositions && hasRotationalPositions)
            return $"Move to {linearPositionsString} {rotationalPositionsString} {speedString}";
        else if (hasLinearPositions)
            return $"Move to {linearPositionsString} {speedString}";
        else if (hasRotationalPositions)
            return $"Move to {rotationalPositionsString} {speedString}";
        else
            return $"Move missing positions";
    }

    /// <summary>
    /// Returns a <see cref="Move"/> result that represents the move specified by this command, 
    /// using the current positions of the machine as the starting point.
    /// </summary>
    /// <param name="initialMachine"></param>
    /// <returns></returns>
    public Result<Move> GetMove(MachineStatePredicted initialMachine)
    {
        CompositeKinematicSystem kinematicSystem = initialMachine.MotionSystem.CompositeKinematicSystem;
        IImmutableList<AxisLinear> axesLinear = kinematicSystem.GetAxesLinear(initialMachine.Entities);
        IImmutableList<AxisRotational> axesRotational = kinematicSystem.GetAxesRotational(initialMachine.Entities);

        // Get the final positions of all axes involved in the move, using the current position if no new position is
        // specified. A relative move's values are distances from the current position (as in EnqueueCommandSpecific),
        // so an axis it moves must be homed.
        List<Length?> positionsFinalLinear = [];
        foreach (AxisLinear axis in axesLinear)
        {
            if (!PositionsLinear.TryGetValue(axis.Id, out Length pos))
                positionsFinalLinear.Add(axis.Pos);
            else if (AbsoluteMove)
                positionsFinalLinear.Add(pos);
            else if (axis.Pos is Length current)
                positionsFinalLinear.Add(current + pos);
            else
                return new ArgumentException($"Linear axis '{axis.Name}' must be homed before it can be moved.");
        }

        // Repeat with rotational axes.
        List<Angle?> positionsFinalRotational = [];
        foreach (AxisRotational axis in axesRotational)
        {
            if (!PositionsRotational.TryGetValue(axis.Id, out Angle pos))
                positionsFinalRotational.Add(axis.Pos);
            else if (AbsoluteMove)
                positionsFinalRotational.Add(pos);
            else if (axis.Pos is Angle current)
                positionsFinalRotational.Add(current + pos);
            else
                return new ArgumentException($"Rotational axis '{axis.Name}' must be homed before it can be moved.");
        }

        return Move.New(initialMachine.MotionSystem.Precisions,
            kinematicSystem,
            initialMachine.Entities,
            [.. axesLinear.Select(axis => axis.Pos)],
            [.. axesRotational.Select(axis => axis.Pos)],
            positionsFinalLinear,
            positionsFinalRotational,
            RequestedSpeedLinear,
            RequestedSpeedRotational,
            RequestedAcceleration,
            initialMachine.ProgramModes.SpeedFactor);
    }

    /// <summary>
    /// The generic move algorithm works like this:
    ///     Figure out which axes are involved in the move by seeing which ones have a non-zero distance travelled.
    ///     Figure out which kinematic system each initialAxis belongs to.
    ///     Split move into many small segments (about 0.1 mm or 0.1 degrees).
    ///         We split it into small enough segments to assume that their won't be any crazy jumps in velocity between two adjacent segments.
    ///     For each kinematic system involved, solve the inverse kinematics at each of the segment end points to get the actuator positions.
    ///     Determine which actuator will limit the acceleration for each segment.
    ///     Set that actuator's acceleration to it's maximum value.
    ///     Determine what the other actuator's acceleration will be.
    ///         This is done by making sure the ratio of distances, velocities, and accelerations matches for each component of the move.
    ///         This is because distance travelled in a constant acceleration move is linear with both velocity and acceleration. 
    ///             ΔX = (Vi * Δt) + (0.5 * A * (Δt)^2)
    ///     Determine the time it will take to travel that segment.
    ///         Δt = (-(Vi^2) -+ (Vi^2 + (2 * A * ΔX))^0.5) / A
    ///     Determine what the final velocities will be at each segment.
    ///     If any final velocities exceed that actuator's maximum velocity, change all accelerations to zero and recompute the time using constant velocity.
    ///         Δt = ΔX / V
    ///     Now that there are times for each intermediate point, group sets of intermediate points into constant acceleration segments with a given tolerance.
    ///         Basically we will draw a parabola through the first point, the last point and best fit all the points between keeping the max error below a threshold.
    ///         We will include as many points as possible in a given segment.
    ///         Each segment will need to be sent to the microcontroller as a move segment with constant acceleration.
    /// </summary>
    /// <param name="initialMachine"></param>
    /// <returns></returns>
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        //StringBuilder output = new();
        //output.AppendLine("Duration,Angle Proximal,Angle Distal,Accel Proximal,Accel Distal,Vel Proximal,VelDistal");
        //for (int i = 0; i < moveSegments.IntermediatePosCount - 1; i++)
        //{
        //    output.AppendLine($"{moveSegments.Times[i].Seconds},{moveSegments.ActuatorInfosRotational[0].Positions[i].Degrees},{moveSegments.ActuatorInfosRotational[1].Positions[i].Degrees},{moveSegments.ActuatorInfosRotational[0].SegmentAccelerations[i].DegreesPerSecondSquared},{moveSegments.ActuatorInfosRotational[1].SegmentAccelerations[i].DegreesPerSecondSquared},{moveSegments.ActuatorInfosRotational[0].Velocities[i].DegreesPerSecond},{moveSegments.ActuatorInfosRotational[1].Velocities[i].DegreesPerSecond}");
        //}
        //File.WriteAllText("C:\\Users\\binte\\Downloads\\points.csv", output.ToString());
        //
        //stopwatch.Stop();
        //long millis = stopwatch.ElapsedMilliseconds;

        IImmutableDictionary<uint, AxisLinear> resultantLinearAxes = initialMachine.Entities.AxesLinear;
        foreach ((uint axisId, Length finalPosOrDistance) in PositionsLinear)
        {
            bool success = resultantLinearAxes.TryGetValue(axisId, out AxisLinear? initialAxis);

            if (!success || initialAxis is null)
                return QueuedCommand.Error(this, $"Axis {axisId} does not exist in machine '{initialMachine.Name}'.");

            if (initialAxis.Pos is null)
                return QueuedCommand.Error(this, $"Axis {axisId} '{initialAxis.Name}' has not been homed.");

            Length finalPos = AbsoluteMove ? finalPosOrDistance : initialAxis.Pos.Value + finalPosOrDistance;
            resultantLinearAxes = resultantLinearAxes.SetItem(axisId, initialAxis with { Pos = finalPos });
        }

        IImmutableDictionary<uint, AxisRotational> resultantRotationalAxes = initialMachine.Entities.AxesRotational;
        foreach ((uint axisId, Angle finalPosOrDistance) in PositionsRotational)
        {
            bool success = resultantRotationalAxes.TryGetValue(axisId, out AxisRotational? initialAxis);

            if (!success || initialAxis is null)
                return QueuedCommand.Error(this, $"Axis {axisId} does not exist in machine '{initialMachine.Name}'.");

            if (initialAxis.Pos is null)
                return QueuedCommand.Error(this, $"Axis {axisId} '{initialAxis.Name}' has not been homed.");

            Angle finalPos = AbsoluteMove ? finalPosOrDistance : initialAxis.Pos.Value + finalPosOrDistance;
            resultantRotationalAxes = resultantRotationalAxes.SetItem(axisId, initialAxis with { Pos = finalPos });
        }

        // A move to where the machine already is (such as the first point of a probe pattern it starts at) is skipped.
        MotionSystemPrecisions precisions = initialMachine.MotionSystem.Precisions;
        bool goesNowhere =
            PositionsLinear.Keys.All(id => resultantLinearAxes[id].Pos!.Value.Equals(
                initialMachine.Entities.AxesLinear[id].Pos!.Value, precisions.PrecisionLinear)) &&
            PositionsRotational.Keys.All(id => resultantRotationalAxes[id].Pos!.Value.Equals(
                initialMachine.Entities.AxesRotational[id].Pos!.Value, precisions.PrecisionRotational));
        if (goesNowhere)
            return QueuedCommand.Unnecessary(this, "The machine is already at the move's target.");

        MachineStatePredicted resultantMachine = initialMachine.WithAxes(resultantLinearAxes, resultantRotationalAxes);

        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}
