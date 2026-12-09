using EpsilonCore.Boards;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using UnitsNet;

namespace EpsilonCore.Communication;

/// <summary>
/// The transport to one microcontroller board: a byte stream in each direction (USB CDC, UART, or a simulated board in
/// tests). Framing, the link and messages are the same for every transport, so a communicator only moves bytes and
/// reports the numbers the link needs (<see cref="ResendTimeout"/> and <see cref="WindowFrames"/>).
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
    /// The size of the microcontroller's command buffer in bytes. Each queued command takes the length of its frame
    /// payload (timing prefix and message). Goes away when <c>IDENTIFY</c> reports it (stage 3 of protocol v2).
    /// </summary>
    public uint BoardCommandBufferSize { get; init; }

    /// <summary>
    /// How long the link waits for an ack before resending: a few round trips on this transport.
    /// </summary>
    public virtual Duration ResendTimeout => Duration.FromMilliseconds(50);

    /// <summary>
    /// The most frames the link keeps sent but unacked on this transport, 1 to <see cref="LinkWindow.MAX_WINDOW"/>.
    /// </summary>
    public virtual int WindowFrames => 32;

    /// <summary>
    /// Raised with bytes received from the board, in order. The <see cref="EpsilonEngine"/> subscribes when the
    /// communicator is added; handlers run on the communicator's receive thread, split the bytes into frames there and
    /// post each checked frame to the <see cref="IoManager"/>, so they must not block.
    /// </summary>
    public abstract event EventHandler<byte[]>? BytesReceived;

    /// <summary>
    /// Connects to the board.
    /// </summary>
    /// <returns>True if successful, false if unsuccessful.</returns>
    public abstract bool Connect();

    /// <summary>
    /// Disconnects from the board.
    /// </summary>
    public abstract void Disconnect();

    /// <summary>
    /// Sends bytes (one or more encoded frames) to the board.
    /// Must be safe to call from several threads at once, because the emergency stop fast path sends from the
    /// caller's thread while the <see cref="IoManager"/> sends everything else, and must not interleave the bytes of
    /// two calls.
    /// </summary>
    /// <param name="bytes">The bytes to send.</param>
    /// <returns>True if they were handed to the transport, false if the transport failed.</returns>
    public abstract bool Send(ReadOnlySpan<byte> bytes);
}
