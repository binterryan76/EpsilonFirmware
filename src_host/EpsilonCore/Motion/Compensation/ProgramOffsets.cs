using EpsilonCore.Motion.Kinematics;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Motion.Compensation;

/// <summary>
/// The program's coordinate offsets (G-code's <c>G92</c>): physical position = logical position + offset, per axis.
/// It is always the first of the <see cref="CompositeKinematicSystem.Compensations"/>, so the others (such as the
/// <see cref="BedMesh"/>) work in the machine's own coordinates. Set with
/// <see cref="Commands.MotionCommands.SetAxisPositionsCommand"/> and cleared with
/// <see cref="Commands.MotionCommands.ResetProgramOffsetsCommand"/>; immutable.
/// </summary>
/// <param name="Linear">The offsets of linear axes, by axis id. An axis left out has none.</param>
/// <param name="Rotational">The offsets of rotational axes, by axis id.</param>
public sealed record ProgramOffsets(IImmutableDictionary<uint, Length> Linear, IImmutableDictionary<uint, Angle> Rotational)
    : ICompensation
{
    /// <summary>
    /// No offsets.
    /// </summary>
    public static ProgramOffsets None { get; } = new(ImmutableDictionary<uint, Length>.Empty, ImmutableDictionary<uint, Angle>.Empty);

    /// <inheritdoc />
    public string Name => "Program offsets";

    /// <summary>
    /// True if no axis has an offset.
    /// </summary>
    public bool IsEmpty => Linear.Count <= 0 && Rotational.Count <= 0;

    /// <summary>
    /// The offset of a linear axis.
    /// </summary>
    /// <param name="axisId">The axis's id.</param>
    /// <returns>Its offset, or zero.</returns>
    public Length OffsetOf(uint axisId) => Linear.TryGetValue(axisId, out Length offset) ? offset : Length.Zero;

    /// <summary>
    /// The offset of a rotational axis.
    /// </summary>
    /// <param name="axisId">The axis's id.</param>
    /// <returns>Its offset, or zero.</returns>
    public Angle RotationalOffsetOf(uint axisId) => Rotational.TryGetValue(axisId, out Angle offset) ? offset : Angle.Zero;

    /// <inheritdoc />
    public Result ToPhysical(CompositeKinematicSystem system, Span<Length?> linear, Span<Angle?> rotational) =>
        Shift(system, linear, rotational, 1);

    /// <inheritdoc />
    public Result ToLogical(CompositeKinematicSystem system, Span<Length?> linear, Span<Angle?> rotational) =>
        Shift(system, linear, rotational, -1);

    /// <summary>
    /// Adds or subtracts the offsets, in place.
    /// </summary>
    /// <param name="system">The kinematic system, for which axis each index is.</param>
    /// <param name="linear">The linear axis positions.</param>
    /// <param name="rotational">The rotational axis positions.</param>
    /// <param name="sign">1 to add, -1 to subtract.</param>
    /// <returns><see cref="Result.Success"/>.</returns>
    private Result Shift(CompositeKinematicSystem system, Span<Length?> linear, Span<Angle?> rotational, int sign)
    {
        for (int i = 0; i < linear.Length && i < system.AxisIdsLinear.Count; i++)
            if (linear[i] is Length position && Linear.TryGetValue(system.AxisIdsLinear[i], out Length offset))
                linear[i] = position + sign * offset;
        for (int i = 0; i < rotational.Length && i < system.AxisIdsRotational.Count; i++)
            if (rotational[i] is Angle position && Rotational.TryGetValue(system.AxisIdsRotational[i], out Angle offset))
                rotational[i] = position + sign * offset;
        return Result.Success;
    }
}
