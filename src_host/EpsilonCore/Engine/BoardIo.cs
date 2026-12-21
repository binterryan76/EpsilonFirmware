using EpsilonCore.Boards;
using EpsilonCore.Communication;
using EpsilonCore.Helpers;
using EpsilonProtocol;
using GenericHelpers;
using System.Security.Cryptography;

namespace EpsilonCore.Engine;

/// <summary>
/// What a received frame contained, from <see cref="BoardIo.Receive"/>.
/// </summary>
/// <param name="SessionReset">The board started a new link session, which it only does after it restarts. Its link
/// numbering, command numbers and command buffer started over.</param>
/// <param name="Messages">The frame's messages in order, each decoded or the reason it couldn't be.</param>
internal readonly record struct BoardReceipt(bool SessionReset, IReadOnlyList<Result<DecodedMessage>> Messages);

/// <summary>
/// The host's side of one board (one <see cref="ICommunicator"/>) of a machine: its link, its command numbers, the space
/// in its command buffer, clock synchronization and scheduling, and the stage functions that move messages through
/// <see cref="CommunicationSchema"/> → <see cref="Framing"/> → <see cref="LinkWindow"/>:
/// <list type="bullet">
/// <item><see cref="SendQueued"/> packs queued commands into frames (<see cref="Packing"/>) and
/// <see cref="SendImmediate"/> hands immediate messages to the link,</item>
/// <item><see cref="Transmit"/> sends whatever the link has due, including the frame being packed,</item>
/// <item><see cref="Receive"/> runs a checked frame through the link and decodes its messages.</item>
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
    private readonly List<byte> openFrame = [];
    private ulong queuedSent;
    private ulong framesQueued;
    private ulong commandsHeld;
    private readonly Queue<(ulong Number, ulong HeldAfterFrame)> commandsNotYetHeld = [];
    private readonly List<(byte[] Frame, ulong HeldAfterFrame, double SentAt)> aheadCopies = [];
    private ulong atClockReference;
    private uint bytesSent;
    private uint bytesFreed;
    private BoardIdentity? identityWithoutPins;
    private int expectedPins;
    private readonly List<BoardPin> pinsReceived = [];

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
    /// What the board is, once its <see cref="Commands.CommandCode.IDENTIFY_RESPONSE"/> and whole pin list arrived.
    /// Null before that and after the board restarts. Queued commands wait for it, because it gives the size of the
    /// board's command buffer.
    /// </summary>
    public BoardIdentity? Identity { get; private set; }

    /// <summary>
    /// True once the board's identity showed it doesn't speak this host's protocol
    /// (<see cref="BoardIdentity.CheckCompatible"/>). Queued commands for it are refused.
    /// </summary>
    public bool ProtocolMismatch { get; set; }

    /// <summary>
    /// True while an <see cref="Commands.CommandCode.IDENTIFY"/> sent to the board hasn't been fully answered.
    /// </summary>
    public bool IdentifyRequested { get; set; }

    /// <summary>
    /// Callers of <see cref="EpsilonEngine.IdentifyBoardAsync"/> waiting for <see cref="Identity"/>.
    /// </summary>
    public List<TaskCompletionSource<Result<BoardIdentity>>> IdentifyWaiters { get; } = [];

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
    /// Each of its steppers' microstep count from its last <c>STEPPER_POSITIONS</c>, keyed by board stepper; null
    /// before the first, and again once used or when a stop is asked for, so only a report from after the stop counts.
    /// Read with the <see cref="BoardStatus"/> that follows it.
    /// </summary>
    public IReadOnlyDictionary<byte, long>? ReportedMicrosteps { get; set; }

    /// <summary>
    /// The board's last finished command number from its latest <see cref="BoardStatus"/>, or null if it hasn't
    /// finished one this session.
    /// </summary>
    public ulong? LastFinishedReported { get; set; }

    /// <summary>
    /// Commands with a message on this board that hasn't completed, keyed by the message's command number (see
    /// <see cref="Commands.CommandOutcome.CommandNumber"/>).
    /// </summary>
    public Dictionary<ulong, InFlightCommand> InFlightByNumber { get; } = [];

    /// <summary>
    /// The lowest command number <see cref="Commands.CommandCode.PROGRESS"/> hasn't reported finished yet.
    /// </summary>
    public ulong NextUnfinished { get; private set; }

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
    /// How many bytes of the board's command buffer are taken by queued commands (timing prefix and message) that were
    /// sent and that the board hasn't reported freed. Counted from the start of the link session on both sides, so it
    /// stays right when the host discards commands the board is still running.
    /// </summary>
    public uint BufferBytesOccupied => unchecked(bytesSent - bytesFreed);

    /// <summary>
    /// How many bytes of the board's command buffer are free.
    /// </summary>
    public uint BufferBytesFree =>
        Identity is { } identity && identity.CommandBufferBytes > BufferBytesOccupied ? identity.CommandBufferBytes - BufferBytesOccupied : 0;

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
    /// How many queued commands have been sent to the board this session: the number the next one gets.
    /// </summary>
    public ulong CommandsSent => queuedSent;

    /// <summary>
    /// How many queued commands the board surely holds: commands numbered below this have had every frame acked.
    /// It may hold more, if acks were lost.
    /// </summary>
    public ulong CommandsHeld
    {
        get
        {
            ulong framesAcked = framesQueued - (ulong)link.Unacked;
            while (commandsNotYetHeld.Count > 0 && commandsNotYetHeld.Peek().HeldAfterFrame <= framesAcked)
                commandsHeld = commandsNotYetHeld.Dequeue().Number + 1;
            return commandsHeld;
        }
    }

    /// <summary>
    /// Whether a queued command can be sent now: the link has a session, the board is identified, no immediate is
    /// waiting, the board's buffer has room for it, and the link has slots for the frames it needs beyond the ones kept
    /// for immediates.
    /// </summary>
    /// <param name="timing">The command's timing.</param>
    /// <param name="message">The command's message.</param>
    /// <returns>True if <see cref="SendQueued"/> may be called with it.</returns>
    public bool CanSendQueued(CommandTiming timing, ReadOnlySpan<byte> message)
    {
        if (!link.HasSession || Identity is null || waitingImmediates.Count > 0)
            return false;
        ulong reference = atClockReference;
        int length = timing.Prefix(message, ref reference).Length;
        return BufferBytesFree >= length &&
            link.FreeSlots - IMMEDIATE_RESERVED_SLOTS >= Packing.FramesNeeded(openFrame, length);
    }

    /// <summary>
    /// Packs a queued command into the frames going to the board and counts its bytes as taking the board's buffer.
    /// Frames that are full go to the link at once; the last one goes with the next <see cref="Transmit"/> or
    /// immediate. Check <see cref="CanSendQueued"/> first.
    /// </summary>
    /// <param name="timing">The command's timing.</param>
    /// <param name="message">The command's message.</param>
    /// <returns>The command number the board gives it.</returns>
    /// <exception cref="InvalidOperationException">The link can't take one of its frames.</exception>
    public ulong SendQueued(CommandTiming timing, ReadOnlySpan<byte> message)
    {
        byte[] command = timing.Prefix(message, ref atClockReference);
        List<byte[]> closedFrames = [];
        Packing.AddCommand(openFrame, command, closedFrames);
        foreach (byte[] frame in closedFrames)
            QueueOnLink(frame, immediate: false);
        bytesSent = unchecked(bytesSent + (uint)command.Length);

        // Its last part is in the open frame, if there is one: that frame goes on the link next.
        commandsNotYetHeld.Enqueue((queuedSent, framesQueued + (openFrame.Count > 0 ? 1ul : 0ul)));
        return queuedSent++;
    }

    /// <summary>
    /// Queues an immediate message on the link, or keeps it until the link can take it. It goes out with the next
    /// <see cref="Transmit"/>, after every queued command packed before it.
    /// </summary>
    /// <param name="message">The encoded message.</param>
    /// <returns>False if it can't be sent because the board is lost or too many immediates are already waiting.</returns>
    public bool SendImmediate(ReadOnlySpan<byte> message)
    {
        FlushOpenFrame();
        byte[] payload = Packing.PackMessage(message);
        if (waitingImmediates.Count == 0 && QueueImmediate(payload))
            return true;
        if (IsLost || waitingImmediates.Count >= MAX_WAITING_IMMEDIATES)
            return false;
        waitingImmediates.Enqueue(payload);
        return true;
    }

    /// <summary>
    /// Sends an immediate message that must reach the board ahead of every queued frame still on its way: it is queued
    /// on the link like <see cref="SendImmediate"/>, and until the board acks it an unsequenced copy goes out ahead of
    /// every frame <see cref="Transmit"/> sends (and on its own once per <see cref="ICommunicator.ResendTimeout"/>). The
    /// board acts on an unsequenced frame at once, so it may act on the message twice: it must be harmless to repeat.
    /// </summary>
    /// <param name="message">The encoded message.</param>
    public void SendImmediateAhead(ReadOnlySpan<byte> message)
    {
        FlushOpenFrame();
        byte[] payload = Packing.PackMessage(message);
        if (waitingImmediates.Count > 0 || !QueueImmediate(payload))
            waitingImmediates.Enqueue(payload);

        // Queued frames can't be added while immediates wait, so it gets the frame number after the waiting ones.
        ulong heldAfterFrame = framesQueued + (ulong)waitingImmediates.Count;
        aheadCopies.Add((LinkWindow.UnsequencedFrame(payload), heldAfterFrame, double.NegativeInfinity));
    }

    /// <summary>
    /// Sends whatever the link has due (new frames, resends, acks and session control frames), framed with
    /// <see cref="Framing.Encode"/>, in one <see cref="ICommunicator.Send"/>.
    /// </summary>
    /// <param name="now">Host time, in seconds.</param>
    /// <returns>False if the communicator failed to send. The link sends the frames again later.</returns>
    public bool Transmit(double now)
    {
        FlushOpenFrame();
        while (waitingImmediates.Count > 0 && QueueImmediate(waitingImmediates.Peek()))
            waitingImmediates.Dequeue();

        List<byte> linkBytes = [];
        link.Poll(now, content =>
        {
            Result<byte[]> encoded = Framing.Encode(content);
            if (encoded.IsSuccess)
                linkBytes.AddRange(encoded.Value);
            return true;
        });

        // Copies go ahead of every frame the link sends, and on their own once per resend timeout.
        List<byte> bytes = [];
        ulong framesAcked = framesQueued - (ulong)link.Unacked;
        aheadCopies.RemoveAll(copy => copy.HeldAfterFrame <= framesAcked);
        for (int i = 0; i < aheadCopies.Count; i++)
        {
            (byte[] frame, ulong heldAfterFrame, double sentAt) = aheadCopies[i];
            if (linkBytes.Count == 0 && now - sentAt < Communicator.ResendTimeout.Seconds)
                continue;
            Result<byte[]> encoded = Framing.Encode(frame);
            if (encoded.IsSuccess)
                bytes.AddRange(encoded.Value);
            aheadCopies[i] = (frame, heldAfterFrame, now);
        }
        bytes.AddRange(linkBytes);
        return bytes.Count == 0 || Communicator.Send([.. bytes]);
    }

    /// <summary>
    /// Returns when <see cref="Transmit"/> should next be called.
    /// </summary>
    /// <param name="now">Host time, in seconds.</param>
    /// <returns>The time in seconds (<paramref name="now"/> if something is due, infinity if nothing will be).</returns>
    public double NextTransmitDeadline(double now)
    {
        if ((openFrame.Count > 0 || waitingImmediates.Count > 0) && link.HasSession && link.FreeSlots > 0)
            return now;
        double deadline = link.NextDeadline(now);
        foreach ((_, _, double sentAt) in aheadCopies)
            deadline = Math.Min(deadline, sentAt + Communicator.ResendTimeout.Seconds);
        return deadline;
    }

    /// <summary>
    /// Runs a received frame through the link and decodes the messages it delivers. A session reset forgets every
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
            Result<IReadOnlyList<PackedPart>> parts = Packing.Unpack(delivery.Payload);
            if (parts.IsError)
            {
                messages.Add(parts.Exception);
                return true;
            }
            foreach (PackedPart part in parts.Value)
                messages.Add(DecodeFromBoard(part));
            return true;
        });

        if (result.SessionReset)
        {
            queuedSent = 0;
            framesQueued = 0;
            commandsHeld = 0;
            commandsNotYetHeld.Clear();
            aheadCopies.Clear();
            atClockReference = 0;
            bytesSent = 0;
            bytesFreed = 0;
            NextUnfinished = 0;
            openFrame.Clear();
            ForgetIdentity();
            ResetQueue(now);
        }
        return new BoardReceipt(result.SessionReset, messages);
    }

    /// <summary>
    /// Starts collecting the board's identity from its <see cref="Commands.CommandCode.IDENTIFY_RESPONSE"/>.
    /// </summary>
    /// <param name="withoutPins">The identity, with no pins yet.</param>
    /// <param name="pinCount">How many pins <see cref="Commands.CommandCode.PIN_LIST"/> will list.</param>
    /// <returns>True if the identity is complete (the board has no pins).</returns>
    public bool StartIdentity(BoardIdentity withoutPins, int pinCount)
    {
        identityWithoutPins = withoutPins;
        expectedPins = pinCount;
        pinsReceived.Clear();
        return CompleteIdentity();
    }

    /// <summary>
    /// Adds pins from a <see cref="Commands.CommandCode.PIN_LIST"/>.
    /// </summary>
    /// <param name="firstPin">The id of the first pin listed.</param>
    /// <param name="pins">The pins, in id order.</param>
    /// <returns>True if the identity just became complete, false if pins are still missing or the list doesn't follow
    /// on from the pins received (then it is ignored).</returns>
    public bool AddPins(int firstPin, IEnumerable<BoardPin> pins)
    {
        if (identityWithoutPins is null || firstPin != pinsReceived.Count)
            return false;
        pinsReceived.AddRange(pins);
        return CompleteIdentity();
    }

    /// <summary>
    /// Forgets the board's identity, because it restarted (and may have been reflashed).
    /// </summary>
    public void ForgetIdentity()
    {
        Identity = null;
        ProtocolMismatch = false;
        IdentifyRequested = false;
        identityWithoutPins = null;
        pinsReceived.Clear();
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
    /// Records a <see cref="Commands.CommandCode.PROGRESS"/>: the bytes the board has freed, and which commands have
    /// finished.
    /// </summary>
    /// <param name="anyFinished">Whether the board has finished any command this session.</param>
    /// <param name="lastFinished">The board's 16-bit number of the last command it finished.</param>
    /// <param name="totalBytesFreed">Command bytes that left the board's buffer this session, wrapping.</param>
    /// <returns>The command numbers newly reported finished, from <see cref="NextUnfinished"/> on, in order. Commands
    /// the host already discarded are among them.</returns>
    public IEnumerable<ulong> RecordProgress(bool anyFinished, ushort lastFinished, uint totalBytesFreed)
    {
        bytesFreed = totalBytesFreed;
        if (!anyFinished)
            return [];
        ulong last = ExtendCommandNumber(lastFinished);
        if (last < NextUnfinished || last >= queuedSent)
            return [];
        ulong first = NextUnfinished;
        NextUnfinished = last + 1;
        return Enumerable.Range(0, (int)(last + 1 - first)).Select(offset => first + (ulong)offset);
    }

    /// <summary>
    /// Forgets the commands the board had queued, used when the board discards its command buffer. The buffer space
    /// they took is freed when the board's next <see cref="Commands.CommandCode.PROGRESS"/> says so.
    /// </summary>
    /// <param name="now">Host time, in seconds.</param>
    public void ResetQueue(double now)
    {
        InFlightByNumber.Clear();
        UnresolvedConditionalCount = 0;
        SecondsQueuedAfterConditional = 0;
        ScheduledEndHostSeconds = now;
    }

    /// <summary>
    /// Makes <see cref="Identity"/> once every pin has arrived.
    /// </summary>
    /// <returns>True if the identity was completed by this call.</returns>
    private bool CompleteIdentity()
    {
        if (identityWithoutPins is null || pinsReceived.Count < expectedPins)
            return false;
        Identity = identityWithoutPins with { Pins = [.. pinsReceived.Take(expectedPins)] };
        identityWithoutPins = null;
        pinsReceived.Clear();
        return true;
    }

    /// <summary>
    /// Decodes one part of a frame from the board: a whole message, of a kind the board sends.
    /// </summary>
    /// <param name="part">The part.</param>
    /// <returns>The message, or why it isn't a valid message from a board.</returns>
    private static Result<DecodedMessage> DecodeFromBoard(PackedPart part)
    {
        if (!part.Last)
            return new InvalidDataException("A message from a board can't be split across entries.");
        Result<DecodedMessage> message = CommunicationSchema.Decode(part.Bytes);
        if (message.IsError)
            return message;
        if (message.Value.Definition.Kind != MessageKind.FromBoard)
            return new InvalidDataException($"{message.Value.Definition.Name} isn't a message from a board.");
        if (message.Value.Length != part.Bytes.Length)
            return new InvalidDataException($"{message.Value.Definition.Name} has {part.Bytes.Length - message.Value.Length} extra bytes.");
        return message;
    }

    /// <summary>
    /// Hands the frame being packed to the link, if it holds anything. <see cref="CanSendQueued"/> kept a slot for it.
    /// </summary>
    private void FlushOpenFrame()
    {
        if (openFrame.Count == 0 || !link.HasSession)
            return;
        QueueOnLink([.. openFrame], immediate: false);
        openFrame.Clear();
    }

    /// <summary>
    /// Queues an immediate frame payload on the link if it has room.
    /// </summary>
    /// <param name="payload">The payload.</param>
    /// <returns>True if the link took it.</returns>
    private bool QueueImmediate(byte[] payload)
    {
        if (!link.Queue(payload, immediate: true))
            return false;
        framesQueued++;
        return true;
    }

    /// <summary>
    /// Queues a frame payload on the link.
    /// </summary>
    /// <param name="payload">The payload.</param>
    /// <param name="immediate">True for an immediate frame.</param>
    /// <exception cref="InvalidOperationException">The link can't take it.</exception>
    private void QueueOnLink(byte[] payload, bool immediate)
    {
        if (link.Queue(payload, immediate))
            framesQueued++;
        else
            throw new InvalidOperationException($"The link to '{Communicator.Name}' couldn't take a frame.");
    }
}
