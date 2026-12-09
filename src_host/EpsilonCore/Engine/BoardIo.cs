using EpsilonCore.Communication;
using EpsilonCore.Helpers;
using GenericHelpers;
using System.Security.Cryptography;

namespace EpsilonCore.Engine;

/// <summary>
/// What a received frame contained, from <see cref="BoardIo.Receive"/>.
/// </summary>
/// <param name="SessionReset">The board started a new link session, which it only does after it restarts. Its link
/// numbering, command numbers and command buffer started over.</param>
/// <param name="Messages">The frame's message, if it carried one, or why it couldn't be decoded. At most one until
/// packing (stage 3 of "Communication protocol v2").</param>
internal readonly record struct BoardReceipt(bool SessionReset, IReadOnlyList<Result<DecodedMessage>> Messages);

/// <summary>
/// The host's side of one board (one <see cref="ICommunicator"/>) of a machine: its link, its command numbers, the space
/// in its command buffer, clock synchronization and scheduling, and the stage functions that move messages through
/// <see cref="CommunicationSchema"/> → <see cref="Framing"/> → <see cref="LinkWindow"/>:
/// <list type="bullet">
/// <item><see cref="SendQueued"/> and <see cref="SendImmediate"/> hand messages to the link,</item>
/// <item><see cref="Transmit"/> sends whatever the link has due,</item>
/// <item><see cref="Receive"/> runs a checked frame through the link and decodes its message.</item>
/// </list>
/// Only the <see cref="IoManager"/>'s thread uses it.
/// </summary>
internal sealed class BoardIo
{
    /// <summary>
    /// Link slots queued commands leave free, so an immediate (pause, emergency stop) never waits behind them.
    /// </summary>
    private const int IMMEDIATE_RESERVED_SLOTS = 4;

    /// <summary>
    /// The most immediates kept while the link can't take them (no session yet, or a full window).
    /// </summary>
    private const int MAX_WAITING_IMMEDIATES = 64;

    private readonly LinkWindow link;
    private readonly Queue<byte[]> waitingImmediates = [];
    private ulong queuedSent;

    /// <summary>
    /// Creates the board's bookkeeping and starts a link session with a random id, so a board still holding a session
    /// from an earlier host run starts over.
    /// </summary>
    /// <param name="communicator">The communicator used to talk to the board.</param>
    /// <param name="now">Host time, in seconds.</param>
    public BoardIo(ICommunicator communicator, double now)
    {
        Communicator = communicator;
        link = new LinkWindow(communicator.WindowFrames, communicator.ResendTimeout.Seconds, Constants.LINK_ACK_DELAY_SECONDS);
        link.StartSession((uint)RandomNumberGenerator.GetInt32(1, int.MaxValue), now);
        ScheduledEndHostSeconds = now;
        LastHeardAt = now;
    }

    /// <summary>
    /// The communicator used to talk to the board.
    /// </summary>
    public ICommunicator Communicator { get; }

    /// <summary>
    /// Relationship between the host's clock and the board's clock.
    /// </summary>
    public ClockSync ClockSync { get; set; } = new();

    /// <summary>
    /// Host time anything was last received from the board.
    /// </summary>
    public double LastHeardAt { get; set; }

    /// <summary>
    /// True once the board has answered a clock sync request. Only then can silence or unanswered resends mean it is
    /// lost.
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
    /// The restart id the board reported, or null if it hasn't reported one (since it was added, reset or restarted).
    /// A different id means the board rebooted and lost its configuration.
    /// </summary>
    public uint? RestartId { get; set; }

    /// <summary>
    /// True if commands were unresolved when the board was lost. The board may have run some of them on its own, so
    /// positions can't be trusted when it returns.
    /// </summary>
    public bool PositionsUncertain { get; set; }

    /// <summary>
    /// Commands with a message on this board that hasn't completed, keyed by the message's command number (see
    /// <see cref="Commands.CommandOutcome.CommandNumber"/>).
    /// </summary>
    public Dictionary<ulong, InFlightCommand> InFlightByNumber { get; } = [];

    /// <summary>
    /// Host time when the board is expected to finish the last command sent to it.
    /// </summary>
    public double ScheduledEndHostSeconds { get; set; }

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
    /// How many bytes of the board's command buffer are occupied by queued frame payloads (timing prefix and message)
    /// that were sent and not yet freed.
    /// </summary>
    public uint BufferBytesOccupied { get; private set; }

    /// <summary>
    /// How many bytes of the board's command buffer are free.
    /// </summary>
    public uint BufferBytesFree =>
        Communicator.BoardCommandBufferSize > BufferBytesOccupied ? Communicator.BoardCommandBufferSize - BufferBytesOccupied : 0;

    /// <summary>
    /// How many times the link resent with nothing received from the board since. The board is lost once this reaches
    /// <see cref="Constants.LINK_MAX_RESENDS_WITHOUT_REPLY"/>.
    /// </summary>
    public int ResendsWithoutReply => link.ResendsWithoutReply;

    /// <summary>
    /// True once the link has a session with the board, so messages can be numbered.
    /// </summary>
    public bool HasSession => link.HasSession;

    /// <summary>
    /// How many numbered frames the link has queued and the board hasn't acked.
    /// </summary>
    public int Unacked => link.Unacked;

    /// <summary>
    /// Whether a queued frame with this payload can be sent now: the link has a session, no immediate is waiting, a
    /// slot is free beyond the ones kept for immediates, and the board's buffer has room for it.
    /// </summary>
    /// <param name="payloadLength">The frame payload's length (timing prefix and message).</param>
    /// <returns>True if <see cref="SendQueued"/> may be called with it.</returns>
    public bool CanSendQueued(int payloadLength) =>
        link.HasSession && waitingImmediates.Count == 0 && link.FreeSlots > IMMEDIATE_RESERVED_SLOTS &&
        BufferBytesFree >= payloadLength;

    /// <summary>
    /// Queues a queued command's frame on the link and counts its bytes as occupying the board's buffer. Check
    /// <see cref="CanSendQueued"/> first.
    /// </summary>
    /// <param name="payload">The frame payload: <see cref="CommandTiming.Prefix"/> and the message.</param>
    /// <returns>The command number the board gives it.</returns>
    /// <exception cref="InvalidOperationException">The link can't take it.</exception>
    public ulong SendQueued(byte[] payload)
    {
        if (!link.Queue(payload, immediate: false))
            throw new InvalidOperationException($"The link to '{Communicator.Name}' couldn't take a queued frame.");
        BufferBytesOccupied += (uint)payload.Length;
        return queuedSent++;
    }

    /// <summary>
    /// Queues an immediate message on the link, or keeps it until the link can take it. It goes out with the next
    /// <see cref="Transmit"/>.
    /// </summary>
    /// <param name="message">The encoded message.</param>
    /// <returns>False if it can't be sent because the board is lost or too many immediates are already waiting.</returns>
    public bool SendImmediate(ReadOnlySpan<byte> message)
    {
        if (waitingImmediates.Count == 0 && link.Queue(message, immediate: true))
            return true;
        if (IsLost || waitingImmediates.Count >= MAX_WAITING_IMMEDIATES)
            return false;
        waitingImmediates.Enqueue(message.ToArray());
        return true;
    }

    /// <summary>
    /// Sends whatever the link has due (new frames, resends, acks and session control frames), framed with
    /// <see cref="Framing.Encode"/>, in one <see cref="ICommunicator.Send"/>.
    /// </summary>
    /// <param name="now">Host time, in seconds.</param>
    /// <returns>False if the communicator failed to send. The link sends the frames again later.</returns>
    public bool Transmit(double now)
    {
        while (waitingImmediates.Count > 0 && link.Queue(waitingImmediates.Peek(), immediate: true))
            waitingImmediates.Dequeue();

        List<byte> bytes = [];
        link.Poll(now, content =>
        {
            Result<byte[]> encoded = Framing.Encode(content);
            if (encoded.IsSuccess)
                bytes.AddRange(encoded.Value);
            return true;
        });
        return bytes.Count == 0 || Communicator.Send([.. bytes]);
    }

    /// <summary>
    /// Returns when <see cref="Transmit"/> should next be called.
    /// </summary>
    /// <param name="now">Host time, in seconds.</param>
    /// <returns>The time in seconds (<paramref name="now"/> if something is due, infinity if nothing will be).</returns>
    public double NextTransmitDeadline(double now) =>
        waitingImmediates.Count > 0 && link.HasSession && link.FreeSlots > 0 ? now : link.NextDeadline(now);

    /// <summary>
    /// Runs a received frame through the link and decodes the message it delivers. A session reset forgets every
    /// command number and the board's buffer, because the board started over.
    /// </summary>
    /// <param name="content">The frame's content after <see cref="Framing.Decode"/>, or null for a frame that failed its
    /// checks (the board is then asked to resend).</param>
    /// <param name="now">Host time, in seconds.</param>
    /// <returns>What the frame contained.</returns>
    public BoardReceipt Receive(byte[]? content, double now)
    {
        if (content is null)
        {
            link.CorruptedFrameReceived();
            return new BoardReceipt(false, []);
        }

        List<Result<DecodedMessage>> messages = [];
        LinkReceiveResult result = link.Receive(content, now, delivery =>
        {
            Result<DecodedMessage> message = CommunicationSchema.Decode(delivery.Payload);
            if (message.IsSuccess && message.Value.Definition.Kind != MessageKind.FromBoard)
                message = new InvalidDataException($"{message.Value.Definition.Name} isn't a message from a board.");
            else if (message.IsSuccess && message.Value.Length != delivery.Payload.Length)
                message = new InvalidDataException($"{message.Value.Definition.Name} has {delivery.Payload.Length - message.Value.Length} extra bytes.");
            messages.Add(message);
            return true;
        });

        if (result.SessionReset)
        {
            queuedSent = 0;
            ResetQueue(now);
        }
        return new BoardReceipt(result.SessionReset, messages);
    }

    /// <summary>
    /// Extends a 16-bit command number from the board to the full number: the latest command sent with those low bits.
    /// </summary>
    /// <param name="number">The board's 16-bit number.</param>
    /// <returns>The full command number.</returns>
    public ulong ExtendCommandNumber(ushort number)
    {
        if (queuedSent == 0)
            return number;
        ulong last = queuedSent - 1;
        return last - (ushort)((ushort)last - number);
    }

    /// <summary>
    /// Marks bytes of the board's command buffer as free, after a <see cref="Commands.CommandCode.BUFFER_BYTES_FREED"/>.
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
        InFlightByNumber.Clear();
        BufferBytesOccupied = 0;
        UnresolvedConditionalCount = 0;
        SecondsQueuedAfterConditional = 0;
        ScheduledEndHostSeconds = now;
    }
}
