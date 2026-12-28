using EpsilonCore.Machines;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Boards;

/// <summary>
/// A microcontroller board of a machine. What the board is (its clock, buffer and pins) comes from the board itself:
/// get its <see cref="BoardIdentity"/> with <see cref="Engine.EpsilonEngine.IdentifyBoardAsync"/>.
/// </summary>
public record Board : IEntity
{
    /// <summary>
    /// Creates a board.
    /// </summary>
    /// <param name="name"><inheritdoc cref="Name" path="/summary"/></param>
    /// <param name="communicatorId"><inheritdoc cref="CommunicatorId" path="/summary"/></param>
    /// <param name="identity"><inheritdoc cref="Identity" path="/summary"/></param>
    public Board(string name, uint communicatorId, BoardIdentity identity)
    {
        Name = name;
        CommunicatorId = communicatorId;
        Identity = identity;
        HeaterIds = ImmutableList<uint>.Empty;
        ThermometerIds = ImmutableList<uint>.Empty;
        SwitchIds = ImmutableList<uint>.Empty;
        ActuatorLinearIds = ImmutableList<uint>.Empty;
        ActuatorRotationalIds = ImmutableList<uint>.Empty;
    }

    /// <inheritdoc/>
    public uint Id { get; init; } = 0;

    /// <summary>
    /// The board's name in this machine, such as "Main Board".
    /// </summary>
    public string Name { get; init; }

    /// <summary>
    /// Id of the communicator that talks to the board: the id of its <see cref="Communication.CommunicatorDefinition"/>
    /// in <see cref="Machines.Entities.Communicators"/> (its <see cref="Machines.CommunicatorKey"/>), which is also the
    /// live communicator's id, so the board's messages are addressed by it.
    /// </summary>
    public uint CommunicatorId { get; init; }

    /// <summary>
    /// What the board reported it is.
    /// </summary>
    public BoardIdentity Identity { get; init; }

    /// <summary>
    /// The rate of the board's clock.
    /// </summary>
    public Frequency ClockFrequency => Identity.ClockFrequency;

    /// <summary>
    /// Ids of the heaters on this board.
    /// </summary>
    public IImmutableList<uint> HeaterIds { get; init; }

    /// <summary>
    /// Ids of the thermometers on this board.
    /// </summary>
    public IImmutableList<uint> ThermometerIds { get; init; }

    /// <summary>
    /// Ids of the switches on this board.
    /// </summary>
    public IImmutableList<uint> SwitchIds { get; init; }

    /// <summary>
    /// Ids of the linear actuators driven by this board.
    /// </summary>
    public IImmutableList<uint> ActuatorLinearIds { get; init; }

    /// <summary>
    /// Ids of the rotational actuators driven by this board.
    /// </summary>
    public IImmutableList<uint> ActuatorRotationalIds { get; init; }

    /// <summary>
    /// Returns the command that would add this board again as it is configured. For exporting a machine as a
    /// setup script; its id is assigned again when the command is planned.
    /// </summary>
    /// <returns>The command.</returns>
    public Commands.SetupCommands.AddBoardCommand ToSetupCommand() => new(this);
}
