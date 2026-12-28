using EpsilonCore.IoDevices;
using EpsilonCore.Machines;

namespace EpsilonCore.Boards;

/// <summary>
/// A homing switch: what homing needs to know about a <see cref="DigitalInput"/> (its pin, active level and debounce
/// are the input's). <see cref="Motion.EndstopSet"/> and <see cref="Motion.Kinematics.CompositeKinematicSystem.EndstopTargets"/>
/// say which actuator and axis it homes. Added with <see cref="Commands.SetupCommands.AddEndstopCommand"/>.
/// </summary>
public record Endstop : IEntity
{
    /// <summary>
    /// Creates an endstop.
    /// </summary>
    /// <param name="name"><inheritdoc cref="Name" path="/summary"/></param>
    /// <param name="input"><inheritdoc cref="Input" path="/summary"/></param>
    /// <param name="isMinEndstop"><inheritdoc cref="IsMinEndstop" path="/summary"/></param>
    public Endstop(string name, IoDeviceKey input, bool isMinEndstop)
    {
        Name = name;
        Input = input;
        IsMinEndstop = isMinEndstop;
    }

    /// <summary>
    /// The key of the <see cref="DigitalInput"/> the endstop reads, of type <see cref="IoDeviceType.Endstop"/> or
    /// <see cref="IoDeviceType.ZProbe"/> (a probe can also home Z).
    /// </summary>
    public IoDeviceKey Input { get; init; }

    /// <summary>
    /// True once homing has stopped at the endstop.
    /// </summary>
    public bool Activated { get; init; }

    /// <inheritdoc/>
    public uint Id { get; init; }

    /// <summary>
    /// Name used in messages about the endstop.
    /// </summary>
    public string Name { get; init; }

    /// <summary>
    /// True if the endstop is at the minimum end of its actuator's travel, false for the maximum end.
    /// </summary>
    public bool IsMinEndstop { get; init; }

    /// <summary>
    /// "min" or "max", for messages.
    /// </summary>
    public string MinOrMaxStr => IsMinEndstop ? "min" : "max";

    /// <summary>
    /// Returns the command that would add this endstop again as it is configured, not yet activated. For exporting a machine as a
    /// setup script; its id is assigned again when the command is planned.
    /// </summary>
    /// <returns>The command.</returns>
    public Commands.SetupCommands.AddEndstopCommand ToSetupCommand() => new(this with { Activated = false });
}
