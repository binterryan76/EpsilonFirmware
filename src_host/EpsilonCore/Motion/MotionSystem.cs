using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Motion.Shaping;
using System.Collections.Immutable;
using EpsilonMotion;
using UnitsNet;

namespace EpsilonCore.Motion;

/// <summary>
/// The tolerances below which the motion system treats two positions or times as the same: moves shorter than these
/// are refused or simplified away, and positions closer than these count as already reached.
/// </summary>
/// <param name="PrecisionLinear">The smallest linear distance that counts as movement.</param>
/// <param name="PrecisionRotational">The smallest angle that counts as movement.</param>
/// <param name="PrecisionTemporal">The smallest duration that counts as a difference in time. Not used yet.</param>
public record MotionSystemPrecisions(
    Length PrecisionLinear,
    Angle PrecisionRotational,
    Duration PrecisionTemporal)
{
    /// <summary>
    /// The default precisions: 0.0001 mm, 0.0001° and 1 µs.
    /// </summary>
    public static MotionSystemPrecisions New => new(
        Length.FromMillimeters(0.0001),
        Angle.FromDegrees(0.0001),
        Duration.FromMicroseconds(1.0));
}

/// <summary>
/// The motion system's current speeds. Nothing reads them yet: moves take their speeds from their own requests and
/// the actuators' limits.
/// </summary>
public record MotionSystemSpeeds
{
    /// <summary>
    /// The current linear speed: 1 mm/s.
    /// </summary>
    public Speed SpeedLinearCurrent { get; }

    /// <summary>
    /// The current rotational speed: 1 °/s.
    /// </summary>
    public RotationalSpeed SpeedRotationalCurrent { get; }

    /// <summary>
    /// Creates the speeds with their defaults: 1 mm/s and 1 °/s.
    /// </summary>
    public MotionSystemSpeeds()
    {
        SpeedLinearCurrent = Speed.FromMillimetersPerSecond(1.0);
        SpeedRotationalCurrent = RotationalSpeed.FromDegreesPerSecond(1.0);
    }
}


/// <summary>
/// A <see cref="Machines.MachineStatePredicted"/> has only one <see cref="MotionSystem"/> which
/// holds a <see cref="Kinematics.CompositeKinematicSystem"/>, which is composed of multiple
/// <see cref="Kinematics.IKinematics"/>.
/// <see cref="MotionSystem"/> is not an <see cref="Machines.IEntity"/> because every 
/// machine has exactly 1 <see cref="MotionSystem"/> assigned in the constructor.
/// </summary>
public record MotionSystem
{
    /// <summary>
    /// Creates a motion system with no kinematics or input shapers and the default <see cref="SmoothTime"/>.
    /// </summary>
    /// <param name="precisions">The tolerances its moves are checked and simplified with.</param>
    public MotionSystem(MotionSystemPrecisions precisions)
    {
        Precisions = precisions;
    }

    /// <summary>
    /// The tolerances moves are checked and simplified with (see <see cref="MotionSystemPrecisions"/>).
    /// </summary>
    public MotionSystemPrecisions Precisions { get; }

    /// <summary>
    /// The motion system's current speeds. Not used yet.
    /// </summary>
    public MotionSystemSpeeds Speeds = new();

    /// <summary>
    /// The default <see cref="SmoothTime"/>: 20 ms.
    /// </summary>
    public static readonly Duration DefaultSmoothTime = Duration.FromMilliseconds(20);

    /// <summary>
    /// The window every stepper's motion is smoothed over before it is sent (see
    /// <see cref="EpsilonMotion.TrajectoryEncoder"/>): it removes the velocity jumps the solver allows at junctions, and makes
    /// the steppers lag the plan by about half of it. When the motion comes to rest, the last move takes this much
    /// longer. Positive.
    /// </summary>
    public Duration SmoothTime { get; init; } = DefaultSmoothTime;

    /// <summary>
    /// How the machine's axes map to its actuators: every kinematics added with an add-kinematics setup command,
    /// and the compensations (such as a bed mesh) applied before inverse kinematics.
    /// </summary>
    public CompositeKinematicSystem CompositeKinematicSystem { get; init; } = new();

    /// <summary>
    /// The input shaper of each shaped actuator, set with <see cref="Commands.SetupCommands.SetInputShaperCommand"/>.
    /// A shaped actuator is smoothed over <see cref="SmoothTime"/> as well, so its curves stay velocity continuous.
    /// </summary>
    public IImmutableDictionary<ActuatorKey, InputShaper> InputShapers { get; init; } =
        ImmutableDictionary<ActuatorKey, InputShaper>.Empty;
}
