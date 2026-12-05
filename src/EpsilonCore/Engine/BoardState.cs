using EpsilonCore.Communication;

namespace EpsilonCore.Engine;

/// <summary>
/// The host's bookkeeping for one board (one <see cref="ICommunicator"/>) of a machine: sequence numbers, space in the
/// board's command buffer, clock synchronization and scheduling.
/// Only the <see cref="IoManager"/>'s thread uses it.
/// </summary>
/// <param name="communicator">The communicator used to talk to the board.</param>
internal class BoardState(ICommunicator communicator)
{
    /// <summary>
    /// The last sequence number given to a data packet sent to this board.
    /// Starts at <see cref="byte.MaxValue"/> so the first one is 0.
    /// </summary>
    private byte lastUsedSequenceNumber = byte.MaxValue;

    /// <summary>
    /// The communicator used to talk to the board.
    /// </summary>
    public ICommunicator Communicator { get; } = communicator;

    /// <summary>
    /// Relationship between the host's clock and the board's clock.
    /// </summary>
    public ClockSync ClockSync { get; set; } = new();

    /// <summary>
    /// Host time anything was last received from the board, or NaN before monitoring starts.
    /// </summary>
    public double LastHeardAt { get; set; } = double.NaN;

    /// <summary>
    /// True once the board has answered a clock sync request. Only then can silence mean it is lost.
    /// </summary>
    public bool HeartbeatArmed { get; set; }

    /// <summary>
    /// Host time the board was found lost, or NaN while it is connected.
    /// </summary>
    public double LostSince { get; set; } = double.NaN;

    /// <summary>
    /// True while the board is lost.
    /// </summary>
    public bool IsLost => !double.IsNaN(LostSince);

    /// <summary>
    /// Host time a lost board was last polled.
    /// </summary>
    public double LastPolledAt { get; set; } = double.NegativeInfinity;

    /// <summary>
    /// The restart id the board reported, or null if it hasn't reported one (since it was added or reset). A different
    /// id means the board rebooted and lost its configuration.
    /// </summary>
    public uint? RestartId { get; set; }

    /// <summary>
    /// True if commands were unresolved when the board was lost. The board may have run some of them on its own, so
    /// positions can't be trusted when it returns.
    /// </summary>
    public bool PositionsUncertain { get; set; }

    /// <summary>
    /// Commands with data packets on this board that haven't completed, keyed by sequence number.
    /// Sequence numbers are one byte, so at most 256 packets can be in flight per board.
    /// </summary>
    public Dictionary<byte, InFlightCommand> InFlightBySequenceNumber { get; } = [];

    /// <summary>
    /// Host time when the board is expected to finish the last command sent to it.
    /// </summary>
    public double ScheduledEndHostSeconds { get; set; } = double.NegativeInfinity;

    /// <summary>
    /// Number of <see cref="Commands.IConditionalCommand"/>s sent to this board that haven't resolved.
    /// While this is above zero the board's end time is unknown, so commands are sent with
    /// <see cref="CommandTimingMode.AfterPrevious"/>.
    /// </summary>
    public int UnresolvedConditionalCount { get; set; }

    /// <summary>
    /// Total expected duration of commands sent after an unresolved <see cref="Commands.IConditionalCommand"/>.
    /// Added to the conditional command's completion time to estimate when the board will be free.
    /// </summary>
    public double SecondsQueuedAfterConditional { get; set; }

    /// <summary>
    /// How many bytes of the board's command buffer are occupied by packets that were sent and not yet freed.
    /// </summary>
    public uint BufferBytesOccupied { get; private set; }

    /// <summary>
    /// How many bytes of the board's command buffer are free.
    /// </summary>
    public uint BufferBytesFree =>
        Communicator.BoardCommandBufferSize > BufferBytesOccupied ? Communicator.BoardCommandBufferSize - BufferBytesOccupied : 0;

    /// <summary>
    /// Returns the sequence number <see cref="TakeNextSequenceNumber"/> will return next, without using it.
    /// </summary>
    /// <returns>The next sequence number.</returns>
    public byte PeekNextSequenceNumber() =>
        lastUsedSequenceNumber == byte.MaxValue ? (byte)0 : (byte)(lastUsedSequenceNumber + 1);

    /// <summary>
    /// Returns the next sequence number and marks it used. Wraps from 255 to 0.
    /// </summary>
    /// <returns>The sequence number to send the next data packet with.</returns>
    public byte TakeNextSequenceNumber()
    {
        lastUsedSequenceNumber = PeekNextSequenceNumber();
        return lastUsedSequenceNumber;
    }

    /// <summary>
    /// Marks bytes of the board's command buffer as occupied by a data packet that is being sent.
    /// </summary>
    /// <param name="bytes">Size of the data packet.</param>
    public void OccupyBufferBytes(uint bytes) => BufferBytesOccupied += bytes;

    /// <summary>
    /// Marks bytes of the board's command buffer as free, for example after a <see cref="Commands.CommandCode.BUFFER_BYTES_FREED"/> message.
    /// </summary>
    /// <param name="bytesFreed">Number of bytes the board freed.</param>
    public void FreeBufferBytes(uint bytesFreed) =>
        BufferBytesOccupied = bytesFreed >= BufferBytesOccupied ? 0 : BufferBytesOccupied - bytesFreed;

    /// <summary>
    /// Forgets everything the board had queued, used when the board discards its command buffer.
    /// </summary>
    /// <param name="now">Host time, in seconds.</param>
    public void ResetQueue(double now)
    {
        InFlightBySequenceNumber.Clear();
        BufferBytesOccupied = 0;
        UnresolvedConditionalCount = 0;
        SecondsQueuedAfterConditional = 0;
        ScheduledEndHostSeconds = now;
    }
}
