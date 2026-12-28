using System.Diagnostics.CodeAnalysis;
using UnitsNet;

namespace EpsilonCore.Motion.Axis;

public record AxisLinear(
    string Name,
    int KinematicSystemId,
    Length PosMin,
    Length PosMax,
    Length? PosAtMinEndstop = null,
    Length? PosAtMaxEndstop = null,
    Length? Pos = null)
    : IAxis
{
    /// <inheritdoc cref="Machines.IEntity.Id"/>
    public uint Id { get; internal init; } = 0;
    public bool IsLinearAxis => true;

    [MemberNotNullWhen(true, nameof(Pos))]
    public bool IsHomed => Pos is not null;

    /// <summary>
    /// Returns true if a position is unreachable by this axis.
    /// </summary>
    /// <param name="pos"></param>
    /// <returns></returns>
    public bool PosOutOfRange(Length pos)
        => pos < PosMin || pos > PosMax;

    /// <summary>
    /// Returns the command that would add this axis again as it is configured, unhomed (where it is now isn't part of its setup). For exporting a machine as a
    /// setup script; its id is assigned again when the command is planned.
    /// </summary>
    /// <returns>The command.</returns>
    public Commands.SetupCommands.AddLinearAxisCommand ToSetupCommand() => new(this with { Pos = null });
}
