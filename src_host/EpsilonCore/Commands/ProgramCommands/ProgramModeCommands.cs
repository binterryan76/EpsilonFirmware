using EpsilonCore.Machines;
using UnitsNet;

namespace EpsilonCore.Commands.ProgramCommands;

/// <summary>
/// Chooses which units plain numbers are in for the commands bound after it (G-code's <c>G20</c> and <c>G21</c>).
/// Sends nothing.
/// </summary>
/// <param name="UnitSet">The unit set.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetUnitSetCommand(UnitSet UnitSet, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => $"Use {UnitSet} units";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine) =>
        QueuedCommand.Success(this, initialMachine, initialMachine with
        {
            ProgramModes = initialMachine.ProgramModes with { UnitSet = UnitSet },
        });
}

/// <summary>
/// Makes the axis positions of later moves absolute or relative, the extruders' filament axes included (G-code's
/// <c>G90</c> and <c>G91</c>); <see cref="SetExtrusionPositioningCommand"/> then changes only the extruders'. Sends
/// nothing.
/// </summary>
/// <param name="Absolute">True for absolute positions, false for distances from where the axes are.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetPositioningCommand(bool Absolute, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => Absolute ? "Use absolute positioning" : "Use relative positioning";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine) =>
        QueuedCommand.Success(this, initialMachine, initialMachine with
        {
            ProgramModes = initialMachine.ProgramModes with { AbsoluteAxes = Absolute, AbsoluteExtrusion = Absolute },
        });
}

/// <summary>
/// Makes the extruders' filament axis positions of later moves absolute or relative (G-code's <c>M82</c> and
/// <c>M83</c>), leaving the other axes alone. Sends nothing.
/// </summary>
/// <param name="Absolute">True for absolute positions, false for distances.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetExtrusionPositioningCommand(bool Absolute, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => Absolute ? "Use absolute extrusion" : "Use relative extrusion";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine) =>
        QueuedCommand.Success(this, initialMachine, initialMachine with
        {
            ProgramModes = initialMachine.ProgramModes with { AbsoluteExtrusion = Absolute },
        });
}

/// <summary>
/// Sets the feed rate: the toolhead speed of later moves that don't give their own (G-code's <c>F</c>, which
/// <c>G1 X10 F3000</c> sets before its move). Sends nothing.
/// </summary>
/// <param name="FeedRate">The feed rate. Must be positive.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetFeedrateCommand(Speed FeedRate, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => $"Set the feed rate to {FeedRate}";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (!double.IsFinite(FeedRate.MetersPerSecond) || FeedRate <= Speed.Zero)
            return QueuedCommand.Error(this, $"The feed rate must be positive but was {FeedRate}");
        return QueuedCommand.Success(this, initialMachine, initialMachine with
        {
            ProgramModes = initialMachine.ProgramModes with { FeedRate = FeedRate },
        });
    }
}

/// <summary>
/// Sets the toolhead's acceleration limits for later moves, one for moves that extrude and one for moves that don't
/// (G-code's <c>M204</c>). A move is solved with the limit that applies (scaled by the speed factor squared), and each
/// actuator still keeps to its own limits. Sends nothing.
/// </summary>
/// <param name="Print">The limit for moves that extrude, or null to keep the current one.</param>
/// <param name="Travel">The limit for moves that don't extrude, or null to keep the current one.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetMoveAccelerationCommand(Acceleration? Print, Acceleration? Travel, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => $"Set the move accelerations (print {Print?.ToString() ?? "unchanged"}, travel {Travel?.ToString() ?? "unchanged"})";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        foreach (Acceleration? acceleration in (Acceleration?[])[Print, Travel])
            if (acceleration is Acceleration value && (!double.IsFinite(value.MetersPerSecondSquared) || value <= Acceleration.Zero))
                return QueuedCommand.Error(this, $"A move acceleration must be positive but was {value}");
        if (Print is null && Travel is null)
            return QueuedCommand.Unnecessary(this, "No acceleration was given");

        ProgramModes modes = initialMachine.ProgramModes;
        return QueuedCommand.Success(this, initialMachine, initialMachine with
        {
            ProgramModes = modes with
            {
                PrintAcceleration = Print ?? modes.PrintAcceleration,
                TravelAcceleration = Travel ?? modes.TravelAcceleration,
            },
        });
    }
}
