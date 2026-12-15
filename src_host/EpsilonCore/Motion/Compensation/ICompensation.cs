using EpsilonCore.Motion.Kinematics;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Motion.Compensation;

/// <summary>
/// A correction between logical axis positions (where G-code and commands say the toolhead is) and physical ones
/// (where the machine must really put it), such as a <see cref="BedMesh"/>. The
/// <see cref="CompositeKinematicSystem.Compensations"/> run in order before inverse kinematics and, inverted, in
/// reverse order after forward kinematics, so moves, homing and the positions read back after a stop all go through
/// them. Pure and immutable.
/// </summary>
public interface ICompensation
{
    /// <summary>
    /// A short name for messages.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Turns logical axis positions into physical ones, in place. An axis this compensation changes becomes null if a
    /// position it needs is null.
    /// </summary>
    /// <param name="system">The kinematic system, for which axis each index is (<see cref="CompositeKinematicSystem.AxisIdsLinear"/>
    /// and <see cref="CompositeKinematicSystem.AxisIdsRotational"/>).</param>
    /// <param name="linear">The linear axis positions, in the system's order.</param>
    /// <param name="rotational">The rotational axis positions, in the system's order.</param>
    /// <returns><see cref="Result.Success"/>, or an error if the system doesn't have an axis this compensation uses.</returns>
    public Result ToPhysical(CompositeKinematicSystem system, Span<Length?> linear, Span<Angle?> rotational);

    /// <summary>
    /// The inverse of <see cref="ToPhysical"/>: turns physical axis positions into logical ones, in place.
    /// </summary>
    /// <param name="system">The kinematic system, for which axis each index is.</param>
    /// <param name="linear">The linear axis positions, in the system's order.</param>
    /// <param name="rotational">The rotational axis positions, in the system's order.</param>
    /// <returns><see cref="Result.Success"/>, or an error if the system doesn't have an axis this compensation uses.</returns>
    public Result ToLogical(CompositeKinematicSystem system, Span<Length?> linear, Span<Angle?> rotational);
}
