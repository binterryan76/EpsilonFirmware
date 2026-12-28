using System.Diagnostics.CodeAnalysis;
using UnitsNet;

namespace EpsilonCore.Motion.Axis;

public record AxisRotational(
    string Name,
    int KinematicSystemId,
    Angle PosMin,
    Angle PosMax,
    Angle? PosAtMinEndstop = null,
    Angle? PosAtMaxEndstop = null,
    Angle? Pos = null)
    : IAxis
{
    /// <inheritdoc cref="Machines.IEntity.Id"/>
    public uint Id { get; internal init; } = 0;

    /// <summary>
    /// True if the axis keeps its position while its motors are unpowered (<c>M84</c>, the board-side hold expiring),
    /// false if it is unhomed, or null for the default, which is false. For axes that can't be moved by hand, such as a
    /// worm-geared rotary table. An emergency stop or lost steps unhome the axis whatever this says.
    /// </summary>
    public bool? KeepsPositionWhenUnpowered { get; init; }

    [MemberNotNullWhen(true, nameof(Pos))]
    public bool IsHomed => Pos is not null;

    public bool IsLinearAxis => false;

    /// <summary>
    /// Returns true if a position is unreachable by this axis.
    /// </summary>
    /// <param name="pos"></param>
    /// <returns></returns>
    public bool PosOutOfRange(Angle pos)
        => pos < PosMin || pos > PosMax;

    /// <summary>
    /// Returns the command that would add this axis again as it is configured, unhomed (where it is now isn't part of its setup). For exporting a machine as a
    /// setup script; its id is assigned again when the command is planned.
    /// </summary>
    /// <returns>The command.</returns>
    public Commands.SetupCommands.AddRotationalAxisCommand ToSetupCommand() => new(this with { Pos = null });
}
