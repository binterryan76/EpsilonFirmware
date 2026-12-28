using UnitsNet;

namespace EpsilonCore.Actuator;

public interface IActuatorLinear : IActuator
{
    /// <summary>
    /// The absolute speed limit: the fastest the hardware can go, never exceeded, even with a speed factor above 1.
    /// </summary>
    public Speed MaxSpeed { get; }

    /// <summary>
    /// The quality speed limit (at most <see cref="MaxSpeed"/>): the fastest moves go for print quality at a speed
    /// factor of 1. A speed factor S scales it, up to <see cref="MaxSpeed"/>.
    /// </summary>
    public Speed QualitySpeed { get; }

    /// <summary>
    /// Max speed this actuator can have during a homing move.
    /// </summary>
    public Speed HomingSpeed { get; }

    /// <summary>
    /// The absolute acceleration limit: the hardest the hardware can accelerate, never exceeded. Stop tails and homing
    /// use it.
    /// </summary>
    public Acceleration MaxAcceleration { get; }

    /// <summary>
    /// The quality acceleration limit (at most <see cref="MaxAcceleration"/>): the hardest moves accelerate for print
    /// quality at a speed factor of 1. A speed factor S scales it by S², up to <see cref="MaxAcceleration"/>.
    /// </summary>
    public Acceleration QualityAcceleration { get; }

    /// <summary>
    /// The absolute square corner speed limit: the fastest this actuator may enter or leave a 90 degree junction
    /// between two moves in actuator space, never exceeded, even with a speed factor above 1. Only used where two
    /// consecutive moves meet, not when planning a single move.
    /// </summary>
    public Speed MaxSquareCornerSpeed { get; }

    /// <summary>
    /// The quality square corner speed limit (at most <see cref="MaxSquareCornerSpeed"/>): the corner speed used for
    /// print quality at a speed factor of 1. A speed factor S scales it, up to <see cref="MaxSquareCornerSpeed"/>.
    /// </summary>
    public Speed QualitySquareCornerSpeed { get; }

    /// <summary>
    /// Because <see cref="IActuatorLinear"/> is just an interface, it might be implemented on 
    /// classes or records so the C# with statment isn't guaranteed to work.
    /// This just ensures that anything that implements <see cref="IActuatorLinear"/>
    /// behaves like a record and has a function that behaves like a with statment.
    /// TODO: replace this with an abstract base record that other records inherit from.
    /// </summary>
    /// <param name="id"></param>
    /// <param name="name"></param>
    /// <param name="boardId"></param>
    /// <param name="maxSpeed"></param>
    /// <param name="homingSpeed"></param>
    /// <param name="maxAcceleration"></param>
    /// <returns></returns>
    public IActuatorLinear With(
        uint? id = null,
        string? name = null,
        int? boardId = null,
        Speed? maxSpeed = null,
        Speed? homingSpeed = null,
        Acceleration? maxAcceleration = null);

    /// <summary>
    /// Returns the command that would add this actuator again as it is configured, with its driver. For exporting a machine as a
    /// setup script; its id is assigned again when the command is planned.
    /// </summary>
    /// <returns>The command.</returns>
    public Commands.SetupCommands.AddActuatorLinearCommand ToSetupCommand() => new(this);
}
