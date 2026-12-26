using UnitsNet;

namespace EpsilonCore.Machines;

/// <summary>
/// Which units a plain number (one without a unit) is in, for commands that are bound to the machine when queued
/// (<see cref="Commands.IUnboundCommand"/>), such as G-code's. Each parameter has its own default unit in each set.
/// </summary>
public enum UnitSet
{
    /// <summary>
    /// Millimetres (G-code's <c>G21</c>, the default).
    /// </summary>
    Metric,

    /// <summary>
    /// Inches (G-code's <c>G20</c>).
    /// </summary>
    Imperial,
}

/// <summary>
/// A program's modal state: settings that change how later commands are read, such as G-code's absolute or relative
/// positioning and its last feed rate. Kept in <see cref="MachineStatePredicted.ProgramModes"/>, so it is predicted
/// and discarded like the rest of the state, and the commands that depend on it read it when they are bound or
/// queued. Each value has a command that sets it (<see cref="Commands.ProgramCommands"/>). Immutable.
/// </summary>
public sealed record ProgramModes
{
    /// <summary>
    /// The modes a machine starts with: metric, absolute positioning for axes and extruders, no feed rate, no move
    /// accelerations and a speed factor of 1.
    /// </summary>
    public static ProgramModes Default { get; } = new();

    /// <summary>
    /// Which units a plain number is in. Set with <see cref="Commands.ProgramCommands.SetUnitSetCommand"/>.
    /// </summary>
    public UnitSet UnitSet { get; init; } = UnitSet.Metric;

    /// <summary>
    /// True if axis positions in moves are absolute, false if they are distances from where the axes are. Extruders'
    /// filament axes use <see cref="AbsoluteExtrusion"/> instead. Set with
    /// <see cref="Commands.ProgramCommands.SetPositioningCommand"/>.
    /// </summary>
    public bool AbsoluteAxes { get; init; } = true;

    /// <summary>
    /// True if extruders' filament axis positions in moves are absolute, false if they are distances. Set with
    /// <see cref="Commands.ProgramCommands.SetPositioningCommand"/> (which sets both) or
    /// <see cref="Commands.ProgramCommands.SetExtrusionPositioningCommand"/>.
    /// </summary>
    public bool AbsoluteExtrusion { get; init; } = true;

    /// <summary>
    /// The toolhead speed of moves that don't give one, or null until one is set. Set with
    /// <see cref="Commands.ProgramCommands.SetFeedrateCommand"/>.
    /// </summary>
    public Speed? FeedRate { get; init; }

    /// <summary>
    /// The toolhead's acceleration limit for moves that extrude, or null for only the actuators' limits. Set with
    /// <see cref="Commands.ProgramCommands.SetMoveAccelerationCommand"/>.
    /// </summary>
    public Acceleration? PrintAcceleration { get; init; }

    /// <summary>
    /// The toolhead's acceleration limit for moves that don't extrude, or null for only the actuators' limits. Set with
    /// <see cref="Commands.ProgramCommands.SetMoveAccelerationCommand"/>.
    /// </summary>
    public Acceleration? TravelAcceleration { get; init; }

    /// <summary>
    /// The program's speed factor: moves planned after it are solved at it times the machine's live speed factor
    /// (<see cref="Motion.LiveAdjustments.SpeedFactor"/>). Set with
    /// <see cref="Commands.QueueableCommands.SetSpeedFactorQueueableCommand"/>.
    /// </summary>
    public double SpeedFactor { get; init; } = 1.0;
}
