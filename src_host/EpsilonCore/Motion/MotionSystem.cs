using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Motion.Shaping;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Motion;

public record MotionSystemPrecisions(
    Length PrecisionLinear,
    Angle PrecisionRotational,
    Duration PrecisionTemporal)
{
    public static MotionSystemPrecisions New => new(
        Length.FromMillimeters(0.0001),
        Angle.FromDegrees(0.0001),
        Duration.FromMicroseconds(1.0));
}

public record MotionSystemSpeeds
{
    public Speed SpeedLinearCurrent { get; }
    public RotationalSpeed SpeedRotationalCurrent { get; }

    public MotionSystemSpeeds()
    {
        SpeedLinearCurrent = Speed.FromMillimetersPerSecond(1.0);
        SpeedRotationalCurrent = RotationalSpeed.FromDegreesPerSecond(1.0);
    }
}


/// <summary>
/// A <see cref="Machines.MachineStatePredicted"/> has only one <see cref="MotionSystem"/> which
/// is composed of multiple <see cref="KinematicSystem.IKinematicSystem"/>s.
/// <see cref="MotionSystem"/> is not an <see cref="Machines.IEntity"/> because every 
/// machine has exactly 1 <see cref="MotionSystem"/> assigned in the constructor.
/// </summary>
public record MotionSystem
{
    public MotionSystem(MotionSystemPrecisions precisions)
    {
        Precisions = precisions;
    }
    public MotionSystemPrecisions Precisions { get; }
    public MotionSystemSpeeds Speeds = new();

    /// <summary>
    /// The default <see cref="SmoothTime"/>: 20 ms.
    /// </summary>
    public static readonly Duration DefaultSmoothTime = Duration.FromMilliseconds(20);

    /// <summary>
    /// The window every stepper's motion is smoothed over before it is sent (see
    /// <see cref="Planning.TrajectoryEncoder"/>): it removes the velocity jumps the solver allows at junctions, and makes
    /// the steppers lag the plan by about half of it. When the motion comes to rest, the last move takes this much
    /// longer. Positive.
    /// </summary>
    public Duration SmoothTime { get; init; } = DefaultSmoothTime;
    public CompositeKinematicSystem CompositeKinematicSystem { get; init; } = new();

    /// <summary>
    /// The input shaper of each shaped actuator, set with <see cref="Commands.SetupCommands.SetInputShaperCommand"/>.
    /// A shaped actuator is smoothed over <see cref="SmoothTime"/> as well, so its curves stay velocity continuous.
    /// </summary>
    public IImmutableDictionary<ActuatorKey, InputShaper> InputShapers { get; init; } =
        ImmutableDictionary<ActuatorKey, InputShaper>.Empty;
}
