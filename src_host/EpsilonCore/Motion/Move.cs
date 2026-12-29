using EpsilonCore.Actuator;
using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using System.Collections.Immutable;
using System.Diagnostics;
using UnitsNet;
using UnitsNetHelpers;
using static System.Math;

namespace EpsilonCore.Motion;

/// <summary>
/// Represents a move for all axes of the <see cref="MachineStatePredicted"/>'s <see cref="CompositeKinematicSystem"/>.
/// A <see cref="Move"/> is composed of many sample points from the start point to the end point: spaced evenly along
/// the path, with more wherever an actuator moves far between two of them (near a singularity of the kinematics).
/// A <see cref="Move"/> is composed of many segments going between each adjacent pair of points.
/// These points and segments are used to calculate the inverse kinematics at each point so we can 
/// determine how far the motors need to move and what accelerations and speeds can be used.
/// </summary>
public class Move
{
    /// <summary>
    /// The most times a step between two evenly spaced points is halved where the actuators move far (see
    /// <see cref="ActuatorsMoveFar"/>): down to 1/2^16 of the step. Near a SCARA arm's stretched-out singularity a
    /// joint turns as the square root of the distance, so the first step needs about 12 halvings.
    /// </summary>
    private const int MAX_REFINEMENT_DEPTH = 16;

    /// <summary>
    /// Linear moves will be broken into segments of this length.
    /// </summary>
    private static readonly Length moveSegmentLengthLinear = Length.FromMillimeters(0.1);

    /// <summary>
    /// Rotational moves will be broken into segments of this angle.
    /// </summary>
    private static readonly Angle moveSegmentLengthRotational = Angle.FromDegrees(0.1);

    /// <summary>
    /// The furthest a rotational actuator may turn between two neighbouring points before the step between them is
    /// halved.
    /// </summary>
    private static readonly Angle refinedSegmentAngle = Angle.FromDegrees(0.25);

    /// <summary>
    /// The furthest a linear actuator may travel between two neighbouring points before the step between them is
    /// halved.
    /// </summary>
    private static readonly Length refinedSegmentLength = Length.FromMillimeters(0.25);

    /// <summary>
    /// This tells the move what positional tolerance is acceptable when sampling points along the path from
    /// the first point in <see cref="Points"/> to the last point.
    /// </summary>
    public MotionSystemPrecisions Precisions { get; }

    /// <summary>
    /// This stores a reference to the <see cref="MachineStatePredicted"/>'s <see cref="CompositeKinematicSystem"/> at the time 
    /// the move was created to be used when solving the step pulse times.
    /// </summary>
    public CompositeKinematicSystem KinematicSystem { get; }

    /// <summary>
    /// List of all the sample points.
    /// The first point is the initial position of the move.
    /// The final point is the final position of the move.
    /// </summary>
    public IList<MovePoint> Points { get; set; }

    /// <summary>
    /// List of all the segments between adjacent pairs of sample points.
    /// There will always be at least one segment.
    /// There will always be exactly one more point than the number of segments.
    /// </summary>
    //public IList<MoveSegment> Segments { get; set; }

    /// <summary>
    /// Requested top linear speed to reach when moving from the initial position to the final position.
    /// </summary>
    public Speed? RequestedSpeedLinear { get; }

    /// <summary>
    /// Requested top rotational speed to reach when moving from the initial position to the final position.
    /// </summary>
    public RotationalSpeed? RequestedSpeedRotational { get; }

    /// <summary>
    /// The toolhead's acceleration limit along the path (G-code's <c>M204</c>), or null for only the actuators' limits.
    /// It applies to a path measured along linear axes (<see cref="PathIsLinear"/>) and is scaled by the speed factor
    /// squared, like the actuators' quality accelerations; each actuator still keeps to its own limits.
    /// </summary>
    public Acceleration? RequestedAcceleration { get; init; }

    /// <summary>
    /// The program's speed factor (<see cref="Machines.ProgramModes.SpeedFactor"/>) when the move was made: the move is
    /// solved at it times the speed factor it is solved with.
    /// </summary>
    public double ProgramSpeedFactor { get; init; } = 1.0;

    /// <summary>
    /// Total direct distance from the initial position to the final position of the linear axes, leaving out
    /// extruders' filament axes (<see cref="CompositeKinematicSystem.ExtrusionAxesLinear"/>), so
    /// <see cref="RequestedSpeedLinear"/> is the toolhead's speed, as F is in G-code. A move of filament axes only
    /// uses their distance, so the requested speed is the filament speed.
    /// </summary>
    public Length AxisHypotenuseDistanceLinear { get; }

    /// <summary>
    /// Total direct distance from the initial position to the final position of the rotational moves.
    /// </summary>
    public Angle AxisHypotenuseDistanceRotational { get; }

    /// <summary>
    /// Distance traveled by each <see cref="AxisLinear"/>.
    /// </summary>
    public List<Length?> AxisComponentDistancesLinear { get; }

    /// <summary>
    /// Distance traveled by each <see cref="AxisRotational"/>.
    /// </summary>
    public List<Angle?> AxisComponentDistancesRotational { get; }

    /// <summary>
    /// List of indicies of <see cref="Points"/> to closely approximate the true actuator trajectories.
    /// This simplified list of points is much faster to send to the microcontroller and still keeps the
    /// tolerance of the move within an acceptable range.
    /// </summary>
    public IReadOnlyList<int> SimplifiedPointIndicies { get; set; } = [];

    /// <summary>
    /// The path velocity (ds/dt) the move starts at. Zero by default. Set it to continue from a move that is already
    /// running, for example after replanning moves outside the frozen window. The solver keeps it if the move can still
    /// slow down to its end velocity from it, and otherwise starts as fast as it can.
    /// </summary>
    public Frequency StartDsDt { get; set; } = Frequency.Zero;

    /// <summary>
    /// True if the move's path is measured along its linear axes (it moves one besides an extruder's filament axis,
    /// or only filament axes), false if only along its rotational axes. Path speed carries over a junction only
    /// between two moves measured the same way.
    /// </summary>
    public bool PathIsLinear => AxisHypotenuseDistanceLinear > Precisions.PrecisionLinear;

    /// <summary>
    /// The path's length: <see cref="AxisHypotenuseDistanceLinear"/> in meters if <see cref="PathIsLinear"/>, otherwise
    /// <see cref="AxisHypotenuseDistanceRotational"/> in radians. The path speed (the toolhead's speed) is ds/dt times
    /// this, so it is what stays the same on both sides of a junction.
    /// </summary>
    public double PathLength => PathIsLinear ? AxisHypotenuseDistanceLinear.Meters : AxisHypotenuseDistanceRotational.Radians;

    /// <summary>
    /// The path velocity (ds/dt) the move ends at, once solved.
    /// </summary>
    public Frequency EndDsDt => Points[^1].ActualDsDt;

    /// <summary>
    /// The fastest ds/dt at each point that the start velocity allows, from <see cref="SolveForward"/>.
    /// </summary>
    private Frequency[] forwardDsDt = [];

    /// <summary>
    /// The fastest ds/dt at each point that still lets the move slow to its end velocity, from
    /// <see cref="SolveBackward"/>.
    /// </summary>
    private Frequency[] backwardDsDt = [];

    /// <summary>
    /// Each linear actuator's speed limit for this solve, from <see cref="SetActuatorLimits"/>.
    /// </summary>
    private Speed[] speedLimitsLinear = [];

    /// <summary>
    /// Each rotational actuator's speed limit for this solve, from <see cref="SetActuatorLimits"/>.
    /// </summary>
    private RotationalSpeed[] speedLimitsRotational = [];

    /// <summary>
    /// Each linear actuator's acceleration limit for this solve, from <see cref="SetActuatorLimits"/>.
    /// </summary>
    private Acceleration[] accelerationLimitsLinear = [];

    /// <summary>
    /// Each rotational actuator's acceleration limit for this solve, from <see cref="SetActuatorLimits"/>.
    /// </summary>
    private RotationalAcceleration[] accelerationLimitsRotational = [];

    /// <summary>
    /// The limit on d²s/dt² from <see cref="RequestedAcceleration"/> for this solve (infinite without one), from
    /// <see cref="SetActuatorLimits"/>.
    /// </summary>
    private double pathAccelerationLimit = double.PositiveInfinity;

    private Move(
        MotionSystemPrecisions precisions,
        CompositeKinematicSystem kinematicSystem,
        Speed? requestedSpeedLinear,
        RotationalSpeed? requestedSpeedRotational,
        List<Length?> axisComponentDistancesLinear,
        List<Angle?> axisComponentDistancesRotational,
        Length axisHypotenuseDistanceLinear,
        Angle axisHypotenuseDistanceRotational,
        IList<MovePoint> points)
    {
        Precisions = precisions;
        KinematicSystem = kinematicSystem;
        RequestedSpeedLinear = requestedSpeedLinear;
        RequestedSpeedRotational = requestedSpeedRotational;
        AxisComponentDistancesLinear = axisComponentDistancesLinear;
        AxisComponentDistancesRotational = axisComponentDistancesRotational;
        AxisHypotenuseDistanceLinear = axisHypotenuseDistanceLinear;
        AxisHypotenuseDistanceRotational = axisHypotenuseDistanceRotational;
        Points = points;
    }

    /// <summary>
    /// Creates a new <see cref="Move"/> object and automatically sets the sample points and segments.
    /// It does many checks to ensure the inputs have the same number of axes as the <see cref="MachineStatePredicted"/>'s
    /// <see cref="CompositeKinematicSystem"/> degrees of freedom, etc.
    /// This will set every member property on initialization.
    /// It will also calculate the inverse kinematics at every point.
    /// Will assign the axis and actuator positions of every point.
    /// </summary>
    /// <param name="precisions"><inheritdoc cref="Move.Precisions"/></param>
    /// <param name="kinematicSystem"><inheritdoc cref="Move.KinematicSystem"/></param>
    /// <param name="entities">The entities of the machine that owns <paramref name="kinematicSystem"/>, used to look up its axes.</param>
    /// <param name="initialAxisPositionsLinear">Initial positions of all the <see cref="MachineStatePredicted"/>'s <see cref="AxisLinear"/>s.</param>
    /// <param name="initialAxisPositionsRotational">Initial positions of all the <see cref="MachineStatePredicted"/>'s <see cref="AxisRotational"/>s.</param>
    /// <param name="finalAxisPositionsLinear">Final positions of all the <see cref="MachineStatePredicted"/>'s <see cref="AxisLinear"/>s.</param>
    /// <param name="finalAxisPositionsRotational">Final positions of all the <see cref="MachineStatePredicted"/>'s <see cref="AxisRotational"/>s.</param>
    /// <param name="requestedSpeedLinear">Requested top linear speed to reach when moving from <paramref name="initialAxisPositionsLinear"/> to <paramref name="finalAxisPositionsLinear"/>.</param>
    /// <param name="requestedSpeedRotational">Requested top rotational speed to reach when moving from <paramref name="initialAxisPositionsRotational"/> to <paramref name="finalAxisPositionsRotational"/>.</param>
    /// <param name="requestedAcceleration"><inheritdoc cref="Move.RequestedAcceleration" path="/summary"/></param>
    /// <param name="programSpeedFactor"><inheritdoc cref="Move.ProgramSpeedFactor" path="/summary"/></param>
    /// <returns>The move, or an error if the inputs are invalid.</returns>
    /// <exception cref="KeyNotFoundException">Thrown if <paramref name="entities"/> doesn't contain the kinematic system's axes.</exception>
    public static Result<Move> New(
        MotionSystemPrecisions precisions,
        CompositeKinematicSystem kinematicSystem,
        Entities entities,
        IList<Length?> initialAxisPositionsLinear,
        IList<Angle?> initialAxisPositionsRotational,
        IList<Length?> finalAxisPositionsLinear,
        IList<Angle?> finalAxisPositionsRotational,
        Speed? requestedSpeedLinear,
        RotationalSpeed? requestedSpeedRotational,
        Acceleration? requestedAcceleration = null,
        double programSpeedFactor = 1.0)
    {
        IImmutableList<AxisLinear> axesLinear = kinematicSystem.GetAxesLinear(entities);
        IImmutableList<AxisRotational> axesRotational = kinematicSystem.GetAxesRotational(entities);

        if (initialAxisPositionsLinear.Count != axesLinear.Count)
            return new ArgumentException(
                $"The kinematics require {axesLinear.Count} initial linear axis positions but {initialAxisPositionsLinear.Count} were provided.");

        if (initialAxisPositionsRotational.Count != axesRotational.Count)
            return new ArgumentException(
                $"The kinematics require {axesRotational.Count} initial rotational axis positions but {initialAxisPositionsRotational.Count} were provided.");

        if (finalAxisPositionsLinear.Count != axesLinear.Count)
            return new ArgumentException(
                $"The kinematics require {axesLinear.Count} final linear axis positions but {finalAxisPositionsLinear.Count} were provided.");

        if (finalAxisPositionsRotational.Count != axesRotational.Count)
            return new ArgumentException(
                $"The kinematics require {axesRotational.Count} final rotational axis positions but {finalAxisPositionsRotational.Count} were provided.");

        if (requestedSpeedLinear is null && requestedSpeedRotational is null)
            return new ArgumentException(
                $"Moves require either a linear speed or rotational speed but none were provided.");

        if (axesLinear.Count <= 0 && axesRotational.Count <= 0)
            return new ArgumentException(
                $"Kinematics must have at least 1 axis, either linear or rotational.");

        bool canUseRequestedSpeedLinear = requestedSpeedLinear is not null && axesLinear.Count > 0;
        bool canUseRequestedSpeedRotational = requestedSpeedRotational is not null && axesRotational.Count > 0;

        if (!canUseRequestedSpeedLinear && !canUseRequestedSpeedRotational)
            return new ArgumentException(
                $"Kinematics must have at a linear axis and a requested linear speed or have a rotational axis and a rotational speed.");

        // Ensure destination of all axes are within their travel limits and affected axes are homed.
        for (int i = 0; i < axesLinear.Count; i++)
        {
            // Travel limits are where the axis really is: the program's offsets (G92) and the tool's offset are left
            // out of them.
            uint axisId = kinematicSystem.AxisIdsLinear[i];
            Length? destination = finalAxisPositionsLinear[i] + kinematicSystem.ProgramOffsets.OffsetOf(axisId)
                - (kinematicSystem.ToolOffset?.OffsetOf(axisId) ?? Length.Zero);
            AxisLinear axis = axesLinear[i];
            if (destination is not null && axis.PosOutOfRange(destination.Value))
                return new ArgumentException($"Final position ({destination}) for linear axis '{axis.Name}' is out of bounds.");

            // An unhomed axis the move leaves alone has no destination (nor start), and stays where it is.
            if (!axis.IsHomed && destination is not null)
                return new ArgumentException($"Linear axis '{axis.Name}' must be homed before it can be moved.");
        }

        for (int i = 0; i < axesRotational.Count; i++)
        {
            Angle? destination = finalAxisPositionsRotational[i] + kinematicSystem.ProgramOffsets.RotationalOffsetOf(kinematicSystem.AxisIdsRotational[i]);
            AxisRotational axis = axesRotational[i];
            if (destination is not null && axis.PosOutOfRange(destination.Value))
                return new ArgumentException($"Final position ({destination}) for rotational axis '{axis.Name}' is out of bounds.");

            // An unhomed axis the move leaves alone has no destination (nor start), and stays where it is.
            if (!axis.IsHomed && destination is not null)
                return new ArgumentException($"Rotational axis '{axis.Name}' must be homed before it can be moved.");
        }

        // get component distances
        // distance = final - initial
        List<Length?> axisComponentDistancesLinear = [.. finalAxisPositionsLinear.Zip(initialAxisPositionsLinear, (final, initial) => final - initial)];
        List<Angle?> axisComponentDistancesRotational = [.. finalAxisPositionsRotational.Zip(initialAxisPositionsRotational, (final, initial) => final - initial)];


        // get hypotenuse distances
        // hypotenuse distance = Sqrt(d1^2 + d2^2 + ...)
        // Filament axes are left out unless nothing else moves, so the requested speed is the toolhead's.
        IImmutableList<bool> extrusionAxes = kinematicSystem.ExtrusionAxesLinear;
        Length axisHypotenuseDistanceLinear = UnitsNetHelpers.Helpers.Distance(
            axisComponentDistancesLinear.Where((_, i) => !extrusionAxes[i]));
        if (axisHypotenuseDistanceLinear.Equals(Length.Zero, precisions.PrecisionLinear))
            axisHypotenuseDistanceLinear = UnitsNetHelpers.Helpers.Distance(axisComponentDistancesLinear);
        Angle axisHypotenuseDistanceRotational = UnitsNetHelpers.Helpers.Distance(axisComponentDistancesRotational);

        if (axisHypotenuseDistanceLinear.Equals(Length.Zero, precisions.PrecisionLinear) &&
           axisHypotenuseDistanceRotational.Equals(Angle.Zero, precisions.PrecisionRotational))
            return new ArgumentException(
                $"Move must have a distance of at least {precisions.PrecisionLinear} or {precisions.PrecisionRotational}.");

        int segmentCount = Max(
            (int)Ceiling(axisHypotenuseDistanceLinear / moveSegmentLengthLinear),
            (int)Ceiling(axisHypotenuseDistanceRotational / moveSegmentLengthRotational));

        int pointCount = segmentCount + 1;

        Debug.Assert(segmentCount > 0, "There must be at least one segment.");

        // Points at even steps along the path, then more wherever an actuator turns or travels far between two of
        // them (near a singularity of the kinematics, such as a SCARA arm stretched out, a short step of the path
        // swings a joint a long way), so the actuators' derivatives, and with them their speed and acceleration
        // limits, are sampled finely enough there.
        List<MovePoint> points = new(pointCount);
        for (int i = 0; i < pointCount; i++)
        {
            Result<MovePoint> point = CreatePoint((double)i / segmentCount, i == segmentCount);
            if (point.IsError)
                return point.Exception;
            if (i > 0)
            {
                Result refined = Refine(points[^1], point.Value!, 0);
                if (refined.IsError)
                    return refined.Exception;
            }
            points.Add(point.Value!);
        }

        // The point at a fraction of the path: its axis positions and the actuator positions inverse kinematics gives.
        // The last point is exactly the target, so the next move's first point (which starts there) gives the same
        // actuator positions.
        Result<MovePoint> CreatePoint(double pathRatio, bool isLast)
        {
            IImmutableList<Length?> currentAxisPositionsLinear = isLast
                ? [.. finalAxisPositionsLinear]
                : [.. axisComponentDistancesLinear.Zip(initialAxisPositionsLinear, (distance, initialPos) => initialPos + pathRatio * distance)];
            IImmutableList<Angle?> currentAxisPositionsRotational = isLast
                ? [.. finalAxisPositionsRotational]
                : [.. axisComponentDistancesRotational.Zip(initialAxisPositionsRotational, (distance, initialPos) => initialPos + pathRatio * distance)];

            Result<(IImmutableList<Length?>, IImmutableList<Angle?>)> inverseKinematics =
                kinematicSystem.InverseKinematics(currentAxisPositionsLinear, currentAxisPositionsRotational);
            if (inverseKinematics.IsError)
                return inverseKinematics.Exception;
            (IImmutableList<Length?> currentActuatorPositionsLinear,
             IImmutableList<Angle?> currentActuatorPositionsRotational) = inverseKinematics.Value;

            return new MovePoint(
                pathRatio,
                currentAxisPositionsLinear,
                currentAxisPositionsRotational,
                currentActuatorPositionsLinear,
                currentActuatorPositionsRotational);
        }

        // Adds points between two points (the first already in the list, the second not yet), halving the step until
        // no actuator moves more than the refined segment length between neighbours, or the step reaches the
        // deepest split.
        Result Refine(MovePoint from, MovePoint to, int depth)
        {
            if (depth >= MAX_REFINEMENT_DEPTH || !ActuatorsMoveFar(from, to))
                return Result.Success;
            Result<MovePoint> middle = CreatePoint((from.PathRatio + to.PathRatio) / 2, false);
            if (middle.IsError)
                return middle.Exception;
            Result first = Refine(from, middle.Value!, depth + 1);
            if (first.IsError)
                return first;
            points.Add(middle.Value!);
            return Refine(middle.Value!, to, depth + 1);
        }

        return new Move(
            precisions,
            kinematicSystem,
            requestedSpeedLinear,
            requestedSpeedRotational,
            axisComponentDistancesLinear,
            axisComponentDistancesRotational,
            axisHypotenuseDistanceLinear,
            axisHypotenuseDistanceRotational,
            points)
        {
            RequestedAcceleration = requestedAcceleration,
            ProgramSpeedFactor = programSpeedFactor,
        };
    }


    /// <summary>
    /// Checks whether any actuator moves further between two points than a refined segment allows
    /// (<see cref="refinedSegmentLength"/>, <see cref="refinedSegmentAngle"/>).
    /// </summary>
    /// <param name="from">The first point.</param>
    /// <param name="to">The second point.</param>
    /// <returns>True if the step between them should be split.</returns>
    private static bool ActuatorsMoveFar(MovePoint from, MovePoint to)
    {
        for (int i = 0; i < from.ActuatorPositionsLinear.Count; i++)
            if (from.ActuatorPositionsLinear[i] is Length a && to.ActuatorPositionsLinear[i] is Length b &&
                (b - a).Abs() > refinedSegmentLength)
                return true;
        for (int i = 0; i < from.ActuatorPositionsRotational.Count; i++)
            if (from.ActuatorPositionsRotational[i] is Angle a && to.ActuatorPositionsRotational[i] is Angle b &&
                (b - a).Abs() > refinedSegmentAngle)
                return true;
        return false;
    }

    /// <summary>
    /// Calculates each point's actuator derivatives and its <see cref="MovePoint.ActuatorLimitedDsDt"/>: the fastest path
    /// velocity the actuators' speed limits and the move's requested speed allow, at a speed factor S. The requested
    /// speed and each actuator's quality speed are multiplied by S, and each actuator's quality acceleration by S²,
    /// each capped by the actuator's absolute limit (see <see cref="SetActuatorLimits"/>).
    /// </summary>
    /// <param name="speedFactor">The speed factor S, such as the machine's live speed factor. Must be positive.</param>
    public void CalculateActuatorDerivativesAndVelocityLimits(double speedFactor = 1.0)
    {
        speedFactor *= ProgramSpeedFactor;
        SetActuatorLimits(speedFactor);
        CalculateActuatorDerivatives(Points);
        CalculateVelocityLimits(Points, speedLimitsLinear, speedLimitsRotational);
        ApplyRequestedSpeed(speedFactor);
    }

    /// <summary>
    /// Works out each actuator's limits at a speed factor S: its quality speed × S, capped by its
    /// <see cref="IActuatorLinear.MaxSpeed"/>, and its quality acceleration × S², capped by its
    /// <see cref="IActuatorLinear.MaxAcceleration"/>. Below the absolute limits the speed factor is then a pure time
    /// scale, the same motion the boards' time scale k gives.
    /// </summary>
    /// <param name="speedFactor">The speed factor S. Must be positive.</param>
    private void SetActuatorLimits(double speedFactor)
    {
        double accelerationFactor = speedFactor * speedFactor;
        speedLimitsLinear = [.. KinematicSystem.ActuatorsLinear.Select(actuator =>
            Min(actuator.QualitySpeed * speedFactor, actuator.MaxSpeed))];
        speedLimitsRotational = [.. KinematicSystem.ActuatorsRotational.Select(actuator =>
            Min(actuator.QualitySpeed * speedFactor, actuator.MaxSpeed))];
        accelerationLimitsLinear = [.. KinematicSystem.ActuatorsLinear.Select(actuator =>
            Min(actuator.QualityAcceleration * accelerationFactor, actuator.MaxAcceleration))];
        accelerationLimitsRotational = [.. KinematicSystem.ActuatorsRotational.Select(actuator =>
            Min(actuator.QualityAcceleration * accelerationFactor, actuator.MaxAcceleration))];

        // Along a straight line in axis space the toolhead's acceleration is d²s/dt² times the path's length.
        pathAccelerationLimit = RequestedAcceleration is Acceleration acceleration && PathIsLinear
            ? acceleration.MetersPerSecondSquared * accelerationFactor / AxisHypotenuseDistanceLinear.Meters
            : double.PositiveInfinity;
    }

    /// <summary>
    /// Returns the smaller of two quantities.
    /// </summary>
    /// <typeparam name="T">The quantity's type.</typeparam>
    /// <param name="a">One quantity.</param>
    /// <param name="b">The other.</param>
    /// <returns>The smaller one (<paramref name="a"/> if they are equal).</returns>
    private static T Min<T>(T a, T b) where T : IComparable<T> => a.CompareTo(b) <= 0 ? a : b;

    /// <summary>
    /// Makes sure the actuators' limits are set (at a speed factor of 1 if
    /// <see cref="CalculateActuatorDerivativesAndVelocityLimits"/> hasn't set them).
    /// </summary>
    private void EnsureActuatorLimits()
    {
        if (accelerationLimitsLinear.Length != KinematicSystem.ActuatorsLinear.Count ||
            accelerationLimitsRotational.Length != KinematicSystem.ActuatorsRotational.Count)
            SetActuatorLimits(1.0);
    }

    /// <summary>
    /// Solves the move on its own: calculates each point's <see cref="MovePoint.ActualDsDt"/>, starting at
    /// <see cref="StartDsDt"/> and ending at rest, and its time. <see cref="MoveQueue"/> solves moves together instead.
    /// </summary>
    public void CalculateDsDtValuesAndPointTimes()
    {
        SolveForward(StartDsDt);
        SolveBackward(Frequency.Zero);
        FinishSolving();
    }

    /// <summary>
    /// The forward (accelerating) pass: the fastest ds/dt at each point reachable from a start velocity within the
    /// actuators' accelerations and each point's <see cref="MovePoint.ActuatorLimitedDsDt"/>. A start velocity above
    /// the first point's limit is lowered to it.
    /// </summary>
    /// <param name="startDsDt">ds/dt at the first point.</param>
    /// <returns>The fastest ds/dt at the last point.</returns>
    internal Frequency SolveForward(Frequency startDsDt)
    {
        EnsureActuatorLimits();
        forwardDsDt = new Frequency[Points.Count];
        forwardDsDt[0] = UnitsNetHelpers.Helpers.Min(startDsDt, Points[0].ActuatorLimitedDsDt);
        for (int i = 0; i < Points.Count - 1; i++)
        {
            MovePoint currentPoint = Points[i];
            MovePoint nextPoint = Points[i + 1];
            double ds = nextPoint.PathRatio - currentPoint.PathRatio;
            Frequency2 maxPathD2sDt2 = CalculateMaxPathD2sDt2(
                currentPoint, forwardDsDt[i], accelerationLimitsLinear, accelerationLimitsRotational, pathAccelerationLimit, returnMinPathAcceleration: false);
            Frequency2 candidateNextD2sDt2 = forwardDsDt[i] * forwardDsDt[i] + 2.0 * maxPathD2sDt2 * ds;
            Frequency candidateNextDsDt = candidateNextD2sDt2 > Frequency2.Zero ? candidateNextD2sDt2.Sqrt() : Frequency.Zero;

            forwardDsDt[i + 1] = UnitsNetHelpers.Helpers.Min(candidateNextDsDt, nextPoint.ActuatorLimitedDsDt);
        }

        return forwardDsDt[^1];
    }

    /// <summary>
    /// The backward (decelerating) pass: the fastest ds/dt at each point from which the move can still slow to an end
    /// velocity within the actuators' accelerations and each point's <see cref="MovePoint.ActuatorLimitedDsDt"/>.
    /// </summary>
    /// <param name="endDsDt">ds/dt at the last point.</param>
    /// <returns>The fastest ds/dt at the first point.</returns>
    internal Frequency SolveBackward(Frequency endDsDt)
    {
        EnsureActuatorLimits();
        backwardDsDt = new Frequency[Points.Count];
        backwardDsDt[^1] = UnitsNetHelpers.Helpers.Min(endDsDt, Points[^1].ActuatorLimitedDsDt);
        for (int i = Points.Count - 1; i > 0; i--)
        {
            MovePoint previousPoint = Points[i - 1];
            MovePoint currentPoint = Points[i];

            double ds = currentPoint.PathRatio - previousPoint.PathRatio;
            Frequency2 minPathD2sDt2 = CalculateMaxPathD2sDt2(
                currentPoint, backwardDsDt[i], accelerationLimitsLinear, accelerationLimitsRotational, pathAccelerationLimit, returnMinPathAcceleration: true);
            Frequency2 minPathD2sDt2Magnitude = minPathD2sDt2.Abs();
            Frequency2 candidatePreviousD2sDt2 = backwardDsDt[i] * backwardDsDt[i] + 2.0 * minPathD2sDt2Magnitude * ds;
            Frequency candidatePreviousDsDt = candidatePreviousD2sDt2 > Frequency2.Zero ? candidatePreviousD2sDt2.Sqrt() : Frequency.Zero;

            backwardDsDt[i - 1] = UnitsNetHelpers.Helpers.Min(candidatePreviousDsDt, previousPoint.ActuatorLimitedDsDt);
        }

        return backwardDsDt[0];
    }

    /// <summary>
    /// Sets each point's <see cref="MovePoint.ActualDsDt"/> to the lower of the two passes (it must be reachable from
    /// the start and still able to slow to the end) and its time. Call after <see cref="SolveForward"/> and
    /// <see cref="SolveBackward"/>.
    /// </summary>
    internal void FinishSolving()
    {
        for (int i = 0; i < Points.Count; i++)
            Points[i].ActualDsDt = UnitsNetHelpers.Helpers.Min(forwardDsDt[i], backwardDsDt[i]);
        CalculateTimes(Points);
    }

    /// <summary>
    /// Limits every point's <see cref="MovePoint.ActuatorLimitedDsDt"/> so the path moves no faster than the requested
    /// speeds times <paramref name="speedFactor"/>. Axis positions change linearly with s, so the linear path speed is
    /// ds/dt times <see cref="AxisHypotenuseDistanceLinear"/> (and likewise for rotational axes).
    /// </summary>
    /// <param name="speedFactor">Multiplies the requested speeds. Must be positive.</param>
    private void ApplyRequestedSpeed(double speedFactor)
    {
        Frequency limit = Constants.LARGEST_FREQUENCY;
        if (RequestedSpeedLinear is Speed speedLinear && speedLinear > Speed.Zero && AxisHypotenuseDistanceLinear > Precisions.PrecisionLinear)
            limit = UnitsNetHelpers.Helpers.Min(limit, Frequency.FromHertz(
                speedLinear.MillimetersPerSecond * speedFactor / AxisHypotenuseDistanceLinear.Millimeters));

        if (RequestedSpeedRotational is RotationalSpeed speedRotational && speedRotational > RotationalSpeed.Zero && AxisHypotenuseDistanceRotational > Precisions.PrecisionRotational)
            limit = UnitsNetHelpers.Helpers.Min(limit, Frequency.FromHertz(
                speedRotational.RadiansPerSecond * speedFactor / AxisHypotenuseDistanceRotational.Radians));

        foreach (MovePoint point in Points)
            point.ActuatorLimitedDsDt = UnitsNetHelpers.Helpers.Min(point.ActuatorLimitedDsDt, limit);
    }

    /// <summary>
    /// Computes <see cref="MovePoint.ActuatorPositionDerivatives1Linear"/>,
    /// <see cref="MovePoint.ActuatorPositionDerivatives1Rotational"/>,
    /// <see cref="MovePoint.ActuatorPositionDerivatives2Linear"/>, and
    /// <see cref="MovePoint.ActuatorPositionDerivatives2Rotational"/> for every point.
    /// </summary>
    /// <param name="points"></param>
    private static void CalculateActuatorDerivatives(IList<MovePoint> points)
    {
        int actuatorCountLinear = points[0].ActuatorPositionsLinear.Count;
        int actuatorCountRotational = points[0].ActuatorPositionsRotational.Count;

        for (int iPoint = 0; iPoint < points.Count; iPoint++)
        {
            MovePoint currentPoint = points[iPoint];
            if (iPoint == 0)
            {
                // Derivatives of the first point are calculated with forward difference.
                // dƟ/ds ≈ (ƟNext - ƟCurrent) / (sNext - sCurrent).
                MovePoint nextPoint = points[iPoint + 1];
                double ds = nextPoint.PathRatio - currentPoint.PathRatio;

                // TODO: figure out what Claude means by this:
                // Second derivative at the very start of the move mainly matters when
                // path velocity is already nonzero there (e.g. a blended junction).
                // At a standstill start the curvature term drops out of the acceleration
                // constraint anyway (it is multiplied by velocity squared), so copying the
                // nearest interior estimate is a safe, simple approximation.

                for (int iActuator = 0; iActuator < actuatorCountLinear; iActuator++)
                {
                    Length? currentPos = currentPoint.ActuatorPositionsLinear[iActuator];
                    Length? nextPos = nextPoint.ActuatorPositionsLinear[iActuator];
                    currentPoint.ActuatorPositionDerivatives1Linear[iActuator] = (nextPos - currentPos) / ds;
                    currentPoint.ActuatorPositionDerivatives2Linear[iActuator] = currentPos.HasValue ? Length.Zero : null;
                }

                for (int iActuator = 0; iActuator < actuatorCountRotational; iActuator++)
                {
                    Angle? currentPos = currentPoint.ActuatorPositionsRotational[iActuator];
                    Angle? nextPos = nextPoint.ActuatorPositionsRotational[iActuator];
                    currentPoint.ActuatorPositionDerivatives1Rotational[iActuator] = (nextPos - currentPos) / ds;
                    currentPoint.ActuatorPositionDerivatives2Rotational[iActuator] = currentPos.HasValue ? Angle.Zero : null;
                }
            }
            else if (iPoint == points.Count - 1)
            {
                // Derivatives of the last point are calculated with backward difference.
                // dƟ/ds ≈ (ƟCurrent - ƟPrevious) / (sCurrent - sPrevious).
                MovePoint previousPoint = points[iPoint - 1];
                double ds = currentPoint.PathRatio - previousPoint.PathRatio;

                for (int iActuator = 0; iActuator < actuatorCountLinear; iActuator++)
                {
                    Length? currentPos = currentPoint.ActuatorPositionsLinear[iActuator];
                    Length? previousPos = previousPoint.ActuatorPositionsLinear[iActuator];
                    currentPoint.ActuatorPositionDerivatives1Linear[iActuator] = (currentPos - previousPos) / ds;
                    currentPoint.ActuatorPositionDerivatives2Linear[iActuator] = currentPos.HasValue ? Length.Zero : null;
                }

                for (int iActuator = 0; iActuator < actuatorCountRotational; iActuator++)
                {
                    Angle? currentPos = currentPoint.ActuatorPositionsRotational[iActuator];
                    Angle? previousPos = previousPoint.ActuatorPositionsRotational[iActuator];
                    currentPoint.ActuatorPositionDerivatives1Rotational[iActuator] = (currentPos - previousPos) / ds;
                    currentPoint.ActuatorPositionDerivatives2Rotational[iActuator] = currentPos.HasValue ? Angle.Zero : null;
                }
            }
            else
            {
                // Derivatives of all other points are calculated with central difference.
                // The spacing between points is constant in axis space but not in actuator space so
                // we will use the formula for unequal point spacing.
                MovePoint previousPoint = points[iPoint - 1];
                MovePoint nextPoint = points[iPoint + 1];
                double dsBehind = currentPoint.PathRatio - previousPoint.PathRatio;
                double dsAhead = nextPoint.PathRatio - currentPoint.PathRatio;

                for (int iActuator = 0; iActuator < actuatorCountLinear; iActuator++)
                {
                    Length? previousPos = previousPoint.ActuatorPositionsLinear[iActuator];
                    Length? currentPos = currentPoint.ActuatorPositionsLinear[iActuator];
                    Length? nextPos = nextPoint.ActuatorPositionsLinear[iActuator];
                    currentPoint.ActuatorPositionDerivatives1Linear[iActuator] =
                        (dsBehind * dsBehind * (nextPos - currentPos) + dsAhead * dsAhead * (currentPos - previousPos))
                            / (dsBehind * dsAhead * (dsBehind + dsAhead));
                    currentPoint.ActuatorPositionDerivatives2Linear[iActuator] =
                        2.0 * (dsBehind * (nextPos - currentPos) - dsAhead * (currentPos - previousPos))
                            / (dsBehind * dsAhead * (dsBehind + dsAhead));
                }

                for (int iActuator = 0; iActuator < actuatorCountRotational; iActuator++)
                {
                    Angle? previousPos = previousPoint.ActuatorPositionsRotational[iActuator];
                    Angle? currentPos = currentPoint.ActuatorPositionsRotational[iActuator];
                    Angle? nextPos = nextPoint.ActuatorPositionsRotational[iActuator];
                    currentPoint.ActuatorPositionDerivatives1Rotational[iActuator] =
                        (dsBehind * dsBehind * (nextPos - currentPos) + dsAhead * dsAhead * (currentPos - previousPos))
                            / (dsBehind * dsAhead * (dsBehind + dsAhead));
                    currentPoint.ActuatorPositionDerivatives2Rotational[iActuator] =
                        2.0 * (dsBehind * (nextPos - currentPos) - dsAhead * (currentPos - previousPos))
                            / (dsBehind * dsAhead * (dsBehind + dsAhead));
                }
            }
        }
    }

    /// <summary>
    /// Calculates <see cref="MovePoint.ActuatorLimitedDsDt"/> for every point: the fastest ds/dt at which no actuator
    /// passes its speed limit.
    /// </summary>
    /// <param name="points">The move's points, with their actuator derivatives.</param>
    /// <param name="speedLimitsLinear">Each linear actuator's speed limit.</param>
    /// <param name="speedLimitsRotational">Each rotational actuator's speed limit.</param>
    private static void CalculateVelocityLimits(IList<MovePoint> points, IReadOnlyList<Speed> speedLimitsLinear,
        IReadOnlyList<RotationalSpeed> speedLimitsRotational)
    {
        int actuatorCountLinear = points[0].ActuatorPositionsLinear.Count;
        int actuatorCountRotational = points[0].ActuatorPositionsRotational.Count;

        Debug.Assert(speedLimitsLinear.Count == actuatorCountLinear);
        Debug.Assert(speedLimitsRotational.Count == actuatorCountRotational);

        for (int iPoint = 0; iPoint < points.Count; iPoint++)
        {
            MovePoint currentPoint = points[iPoint];
            Frequency actuatorLimitedDsDt = Frequency.FromHertz(double.MaxValue);

            for (int iActuator = 0; iActuator < actuatorCountLinear; iActuator++)
            {
                Length? firstDerivative = currentPoint.ActuatorPositionDerivatives1Linear[iActuator];

                if (!firstDerivative.HasValue)
                    continue;

                // The built-in UnitsNet Abs() function is super slow for some reason...
                Length firstDerivativeMagnitude = Length.FromMillimeters(Abs(firstDerivative.Value.Millimeters));

                if (firstDerivativeMagnitude > Constants.VERY_SMALL_LENGTH)
                {
                    Frequency candidateDsDt = speedLimitsLinear[iActuator] / firstDerivativeMagnitude;
                    actuatorLimitedDsDt = UnitsNetHelpers.Helpers.Min(actuatorLimitedDsDt, candidateDsDt);
                }
            }

            for (int iActuator = 0; iActuator < actuatorCountRotational; iActuator++)
            {
                Angle? firstDerivative = currentPoint.ActuatorPositionDerivatives1Rotational[iActuator];

                if (!firstDerivative.HasValue)
                    continue;

                // The built-in UnitsNet Abs() function is super slow for some reason...
                Angle firstDerivativeMagnitude = Angle.FromRadians(Abs(firstDerivative.Value.Radians));

                if (firstDerivativeMagnitude > Constants.VERY_SMALL_ANGLE)
                {
                    Frequency candidateDsDt = speedLimitsRotational[iActuator] / firstDerivativeMagnitude;
                    actuatorLimitedDsDt = UnitsNetHelpers.Helpers.Min(actuatorLimitedDsDt, candidateDsDt);
                }
            }

            currentPoint.ActuatorLimitedDsDt = actuatorLimitedDsDt;
        }
    }

    /// <summary>
    /// Returns the fastest (or hardest slowing) path acceleration d²s/dt² at a point at which no actuator passes its
    /// acceleration limit.
    /// </summary>
    /// <param name="point">The point, with its actuator derivatives.</param>
    /// <param name="currentDsDt">The path velocity at the point.</param>
    /// <param name="accelerationLimitsLinear">Each linear actuator's acceleration limit.</param>
    /// <param name="accelerationLimitsRotational">Each rotational actuator's acceleration limit.</param>
    /// <param name="pathAccelerationLimit">The largest d²s/dt², in hertz squared, either way (infinite for none).</param>
    /// <param name="returnMinPathAcceleration">True for the hardest slowing, false for the fastest speeding up.</param>
    /// <returns>The path acceleration.</returns>
    private static Frequency2 CalculateMaxPathD2sDt2(
        MovePoint point,
        Frequency currentDsDt,
        IReadOnlyList<Acceleration> accelerationLimitsLinear,
        IReadOnlyList<RotationalAcceleration> accelerationLimitsRotational,
        double pathAccelerationLimit,
        bool returnMinPathAcceleration)
    {
        double pathLimit = Min(pathAccelerationLimit, double.MaxValue);
        Frequency2 minimumPathAcceleration = Frequency2.FromHertzSquared(-pathLimit);
        Frequency2 maximumPathAcceleration = Frequency2.FromHertzSquared(pathLimit);

        int actuatorCountLinear = point.ActuatorPositionsLinear.Count;
        int actuatorCountRotational = point.ActuatorPositionsRotational.Count;

        Debug.Assert(accelerationLimitsLinear.Count == actuatorCountLinear);
        Debug.Assert(accelerationLimitsRotational.Count == actuatorCountRotational);

        for (int iActuator = 0; iActuator < actuatorCountLinear; iActuator++)
        {
            Acceleration accelerationLimit = accelerationLimitsLinear[iActuator];
            Length? firstDerivativeNullable = point.ActuatorPositionDerivatives1Linear[iActuator];
            Length? secondDerivativeNullable = point.ActuatorPositionDerivatives2Linear[iActuator];

            if (firstDerivativeNullable is null || secondDerivativeNullable is null)
                continue;

            Length firstDerivative = firstDerivativeNullable.Value;
            Length secondDerivative = secondDerivativeNullable.Value;

            // Path acceleration has (almost) no effect on this actuator's acceleration here so
            // it does not constrain "a" at this sample.
            if (firstDerivative.Equals(Length.Zero, Length.FromMillimeters(1e-9)))
                continue;

            Acceleration curvatureContribution = secondDerivative * currentDsDt * currentDsDt;

            Acceleration lowerBoundOnActuatorAcceleration = -accelerationLimit - curvatureContribution;
            Acceleration upperBoundOnActuatorAcceleration = accelerationLimit - curvatureContribution;

            Frequency2 candidateBoundA = lowerBoundOnActuatorAcceleration / firstDerivative;
            Frequency2 candidateBoundB = upperBoundOnActuatorAcceleration / firstDerivative;

            Frequency2 actuatorMinimumPathAcceleration = UnitsNetHelpers.Helpers.Min(candidateBoundA, candidateBoundB);
            Frequency2 actuatorMaximumPathAcceleration = UnitsNetHelpers.Helpers.Max(candidateBoundA, candidateBoundB);

            minimumPathAcceleration = UnitsNetHelpers.Helpers.Max(minimumPathAcceleration, actuatorMinimumPathAcceleration);
            maximumPathAcceleration = UnitsNetHelpers.Helpers.Min(maximumPathAcceleration, actuatorMaximumPathAcceleration);
        }

        for (int iActuator = 0; iActuator < actuatorCountRotational; iActuator++)
        {
            RotationalAcceleration accelerationLimit = accelerationLimitsRotational[iActuator];
            Angle? firstDerivativeNullable = point.ActuatorPositionDerivatives1Rotational[iActuator];
            Angle? secondDerivativeNullable = point.ActuatorPositionDerivatives2Rotational[iActuator];

            if (firstDerivativeNullable is null || secondDerivativeNullable is null)
                continue;

            Angle firstDerivative = firstDerivativeNullable.Value;
            Angle secondDerivative = secondDerivativeNullable.Value;

            // Path acceleration has (almost) no effect on this actuator's acceleration here so
            // it does not constrain "a" at this sample.
            if (firstDerivative.Equals(Angle.Zero, Angle.FromRadians(1e-9)))
                continue;

            RotationalAcceleration curvatureContribution = secondDerivative * currentDsDt * currentDsDt;

            RotationalAcceleration lowerBoundOnActuatorAcceleration = -accelerationLimit - curvatureContribution;
            RotationalAcceleration upperBoundOnActuatorAcceleration = accelerationLimit - curvatureContribution;

            Frequency2 candidateBoundA = lowerBoundOnActuatorAcceleration / firstDerivative;
            Frequency2 candidateBoundB = upperBoundOnActuatorAcceleration / firstDerivative;

            Frequency2 actuatorMinimumPathAcceleration = UnitsNetHelpers.Helpers.Min(candidateBoundA, candidateBoundB);
            Frequency2 actuatorMaximumPathAcceleration = UnitsNetHelpers.Helpers.Max(candidateBoundA, candidateBoundB);

            minimumPathAcceleration = UnitsNetHelpers.Helpers.Max(minimumPathAcceleration, actuatorMinimumPathAcceleration);
            maximumPathAcceleration = UnitsNetHelpers.Helpers.Min(maximumPathAcceleration, actuatorMaximumPathAcceleration);
        }

        return returnMinPathAcceleration ? minimumPathAcceleration : maximumPathAcceleration;
    }

    private static void CalculateTimes(IList<MovePoint> points)
    {
        points[0].Time = Duration.Zero;

        for (int i = 0; i < points.Count - 1; i++)
        {
            MovePoint currentPoint = points[i];
            MovePoint nextPoint = points[i + 1];
            double ds = nextPoint.PathRatio - currentPoint.PathRatio;
            Frequency averageDsDtForThisInterval = (currentPoint.ActualDsDt + nextPoint.ActualDsDt) / 2.0;
            Duration timeForThisInterval = averageDsDtForThisInterval > Constants.VERY_SMALL_FREQUENCY
                ? ds / averageDsDtForThisInterval
                : Duration.Zero;
            nextPoint.Time = currentPoint.Time + timeForThisInterval;
        }
    }

    /// <summary>
    /// Simplifies a set of <see cref="MovePoint"/>s using the Douglas-Peucker algorithm
    /// and an allowable linear and rotational tolerance. Increasing the tolerance will 
    /// reduce the number of points more but will deviate from the true path more.
    /// </summary>
    /// <param name="move"></param>
    /// <param name="actuatorEpsilonLinear">Max deviation allowed for linear actuators.</param>
    /// <param name="actuatorEpsilonRotational">Max deviation allowed for rotational actuators.</param>
    public void Simplify(
        Length actuatorEpsilonLinear,
        Angle actuatorEpsilonRotational)
    {
        HashSet<int> pointIndiciesToKeep = new(Points.Count);

        // Perform simplification on entire list of points.
        SimplifyMoveSegment(pointIndiciesToKeep, this, 0, Points.Count - 1,
            actuatorEpsilonLinear, actuatorEpsilonRotational);

        // Sort the indicies and store them.
        List<int> pointIndiciesToKeepSorted = [.. pointIndiciesToKeep];
        pointIndiciesToKeepSorted.Sort();
        SimplifiedPointIndicies = pointIndiciesToKeepSorted;
    }

    /// <summary>
    /// Runs the Douglas-Peucker algorithm on a range of <see cref="MovePoint"/>s
    /// from <paramref name="startIndex"/> to <paramref name="endIndex"/> and 
    /// appends the index of the point with the largest actuator position deviation
    /// and calls itself recursively until the entire actuator trajectory can be represented
    /// with as few points as possible.
    /// It will append just the <paramref name="startIndex"/> to <paramref name="endIndex"/>
    /// if the straight line path is within the provided tolerance at every point between the 
    /// <paramref name="startIndex"/> and <paramref name="endIndex"/>.
    /// </summary>
    /// <param name="pointIndiciesToKeep">Set of <see cref="MovePoint"/> indicies to keep in order to closely approximate all actuator trajectories.</param>
    /// <param name="move">The move being simplified</param>
    /// <param name="startIndex">The index of the first <see cref="MovePoint"/> in the range of points to simplify.</param>
    /// <param name="endIndex">The index of the last <see cref="MovePoint"/> in the range of points to simplify.</param>
    /// <param name="actuatorEpsilonLinear">The max allowable deviation from the true linear actuator position at any point.</param>
    /// <param name="actuatorEpsilonRotational">The max allowable deviation from the true rotational actuator position at any point.</param>
    private static void SimplifyMoveSegment(
        HashSet<int> pointIndiciesToKeep,
        Move move,
        int startIndex,
        int endIndex,
        Length actuatorEpsilonLinear,
        Angle actuatorEpsilonRotational)
    {
        // Endpoints will always be included in simplification.
        pointIndiciesToKeep.Add(startIndex);
        pointIndiciesToKeep.Add(endIndex);

        int numberOfPoints = endIndex - startIndex + 1;

        // Not enough points to simplify further.
        if (numberOfPoints <= 2)
            return;

        MovePoint startPoint = move.Points[startIndex];
        MovePoint endPoint = move.Points[endIndex];
        Duration timeRange = endPoint.Time - startPoint.Time;
        IReadOnlyList<Length?> actuatorDistancesLinear = [.. endPoint.ActuatorPositionsLinear
            .Zip(startPoint.ActuatorPositionsLinear, (end, start) => end - start)];
        IReadOnlyList<Angle?> actuatorDistancesRotational = [.. endPoint.ActuatorPositionsRotational
            .Zip(startPoint.ActuatorPositionsRotational, (end, start) => end - start)];


        // This keeps track of how far off the current point is relative to the provided epsilons.
        double maxEpsilonRatio = 0.0;
        int indexWithMaxEpsilonRatio = 0;

        // Loop through each point and find the point where any actuator deviates the most.
        for (int i = startIndex; i <= endIndex; i++)
        {
            MovePoint currentPoint = move.Points[i];
            double timeRatio = (currentPoint.Time - startPoint.Time) / timeRange;
            for (int iActuator = 0; iActuator < move.KinematicSystem.ActuatorsLinear.Count; iActuator++)
            {
                Length? trueActuatorPosition = currentPoint.ActuatorPositionsLinear[iActuator];
                Length? approximateActuatorPosition = startPoint.ActuatorPositionsLinear[iActuator] +
                    timeRatio * actuatorDistancesLinear[iActuator];
                Length? epsilon = approximateActuatorPosition - trueActuatorPosition;

                if (!epsilon.HasValue)
                    continue;

                double epsilonRatio = epsilon.Value.FastAbs() / actuatorEpsilonLinear;
                if (epsilonRatio > maxEpsilonRatio)
                {
                    maxEpsilonRatio = epsilonRatio;
                    indexWithMaxEpsilonRatio = i;
                }
            }
        }

        // Repeat for rotational actuators.
        for (int i = startIndex; i <= endIndex; i++)
        {
            MovePoint currentPoint = move.Points[i];
            double timeRatio = (currentPoint.Time - startPoint.Time) / timeRange;
            for (int iActuator = 0; iActuator < move.KinematicSystem.ActuatorsRotational.Count; iActuator++)
            {
                Angle? trueActuatorPosition = currentPoint.ActuatorPositionsRotational[iActuator];
                Angle? approximateActuatorPosition = startPoint.ActuatorPositionsRotational[iActuator] +
                    timeRatio * actuatorDistancesRotational[iActuator];
                Angle? epsilon = approximateActuatorPosition - trueActuatorPosition;

                if (!epsilon.HasValue)
                    continue;

                double epsilonRatio = epsilon.Value.FastAbs() / actuatorEpsilonRotational;
                if (epsilonRatio > maxEpsilonRatio)
                {
                    maxEpsilonRatio = epsilonRatio;
                    indexWithMaxEpsilonRatio = i;
                }
            }
        }

        if (maxEpsilonRatio > 1.0)
        {
            // Straight line approximation is not enough so keep the point with the highest error then
            // split into two segments at that index and run again recursively.
            SimplifyMoveSegment(
                pointIndiciesToKeep,
                move,
                startIndex,
                indexWithMaxEpsilonRatio,
                actuatorEpsilonLinear,
                actuatorEpsilonRotational);
            SimplifyMoveSegment(
                pointIndiciesToKeep,
                move,
                indexWithMaxEpsilonRatio,
                endIndex,
                actuatorEpsilonLinear,
                actuatorEpsilonRotational);
        }
    }
}
