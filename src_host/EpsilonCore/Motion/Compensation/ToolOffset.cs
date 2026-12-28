using EpsilonCore.Motion.Kinematics;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Motion.Compensation;

/// <summary>
/// The active tool's offset (<see cref="Tools.Tool.Offset"/>): physical position = logical position − offset, per
/// linear axis, so axis positions are where the tool's tip is. It is always the last of the
/// <see cref="CompositeKinematicSystem.Compensations"/>, after the <see cref="BedMesh"/>, so the mesh is evaluated
/// where the tip really is. It holds a copy of the tool's offset, which
/// <see cref="Commands.ToolCommands.SetActiveToolCommand"/> and <see cref="Commands.ToolCommands.SetToolOffsetCommand"/>
/// keep up to date; immutable.
/// </summary>
/// <param name="ToolId">The id of the tool whose offset it is.</param>
/// <param name="Linear">The offsets of linear axes, by axis id. An axis left out has none.</param>
public sealed record ToolOffset(uint ToolId, IImmutableDictionary<uint, Length> Linear) : ICompensation
{
    /// <inheritdoc />
    public string Name => $"Tool {ToolId} offset";

    /// <summary>
    /// The offset of a linear axis.
    /// </summary>
    /// <param name="axisId">The axis's id.</param>
    /// <returns>Its offset, or zero.</returns>
    public Length OffsetOf(uint axisId) => Linear.TryGetValue(axisId, out Length offset) ? offset : Length.Zero;

    /// <inheritdoc />
    public Result ToPhysical(CompositeKinematicSystem system, Span<Length?> linear, Span<Angle?> rotational) =>
        Shift(system, linear, -1);

    /// <inheritdoc />
    public Result ToLogical(CompositeKinematicSystem system, Span<Length?> linear, Span<Angle?> rotational) =>
        Shift(system, linear, 1);

    /// <summary>
    /// Adds or subtracts the offsets, in place.
    /// </summary>
    /// <param name="system">The kinematic system, for which axis each index is.</param>
    /// <param name="linear">The linear axis positions.</param>
    /// <param name="sign">1 to add, -1 to subtract.</param>
    /// <returns><see cref="Result.Success"/>.</returns>
    private Result Shift(CompositeKinematicSystem system, Span<Length?> linear, int sign)
    {
        for (int i = 0; i < linear.Length && i < system.AxisIdsLinear.Count; i++)
            if (linear[i] is Length position && Linear.TryGetValue(system.AxisIdsLinear[i], out Length offset))
                linear[i] = position + sign * offset;
        return Result.Success;
    }
}
