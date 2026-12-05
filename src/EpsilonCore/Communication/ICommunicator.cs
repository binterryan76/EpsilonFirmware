using EpsilonCore.Boards;
using EpsilonCore.Engine;
using EpsilonCore.Machines;

namespace EpsilonCore.Communication;

/// <summary>
/// Used to communicate with a microcontroller board.
/// </summary>
public abstract class ICommunicator : IEntity
{
    /// <inheritdoc/>
    public uint Id { get; internal set; } = 0;

    /// <summary>
    /// The ID of the microcontroller <see cref="Board"/> that this <see cref="ICommunicator"/> is for.
    /// </summary>
    public uint BoardId { get => Id; }

    /// <summary>
    /// The ID of the <see cref="MachineStatePredicted"/> that this <see cref="ICommunicator"/> is for.
    /// </summary>
    public required uint MachineId { get; init; }

    /// <inheritdoc/>
    public required string Name { get; init; }

    /// <summary>
    /// Connects to a a microcontroller board.
    /// </summary>
    /// <returns>True if successful, false if unsuccessful.</returns>
    public abstract bool Connect();

    /// <summary>
    /// Disconnects from a a microcontroller board.
    /// </summary>
    public abstract void Disconnect();

    /// <summary>
    /// Sends a data packet to a microcontroller board.
    /// Must be safe to call from several threads at once because an emergency stop is sent from the caller's thread
    /// while the <see cref="IoManager"/> sends everything else.
    /// Must not check the board's free buffer space: the <see cref="IoManager"/> tracks that in <see cref="BoardState"/>
    /// for queued commands, and immediate commands never use the command buffer.
    /// </summary>
    /// <param name="packet"></param>
    /// <returns>True if successful, false if unsuccessful.</returns>
    public abstract bool Send(DataPacket packet);

    /// <summary>
    /// Reads zero or more <see cref="DataPacket"/>s from a microcontroller board.
    /// </summary>
    /// <returns></returns>
    public abstract IEnumerable<DataPacket> Read();

    /// <summary>
    /// Raised when one or more <see cref="DataPacket"/>s are received from a microcontroller board.
    /// The <see cref="EpsilonEngine"/> subscribes when the communicator is added and posts each packet to the
    /// <see cref="IoManager"/>'s inbox, so handlers run on the communicator's receive thread and must not block.
    /// </summary>
    public abstract event EventHandler<IEnumerable<DataPacket>>? DataPacketsReceivedHandler;

    /// <summary>
    /// The size of the microcontroller's command buffer in bytes. 
    /// </summary>
    public uint BoardCommandBufferSize { get; init; }
}
