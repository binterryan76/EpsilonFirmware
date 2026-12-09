using System.Buffers.Binary;

namespace EpsilonCore.Communication;

/// <summary>
/// Bits of a frame's flags byte (the third byte of every frame's content). See <see cref="LinkWindow"/>.
/// </summary>
[Flags]
public enum LinkFlags : byte
{
    /// <summary>
    /// No flags: a numbered frame delivered in order, or an ack-only frame.
    /// </summary>
    None = 0,

    /// <summary>
    /// A numbered frame the receiver acts on as soon as it arrives, even ahead of a missing frame.
    /// </summary>
    Immediate = 0x01,

    /// <summary>
    /// The receiver saw a gap or a corrupted frame: resend every unacked frame from the ack onward.
    /// </summary>
    Nak = 0x02,

    /// <summary>
    /// Control frame: "I reset my link to a new session (payload: its id); reset yours". Not numbered.
    /// </summary>
    Resync = 0x04,

    /// <summary>
    /// Control frame: "I reset my link to the session in the payload". Answers <see cref="Resync"/>. Not numbered.
    /// </summary>
    ResyncAck = 0x08,

    /// <summary>
    /// A message outside the numbering, acted on whenever it arrives and possibly more than once. Only for idempotent
    /// messages (the emergency stop fast path). Its ack field is ignored.
    /// </summary>
    Unsequenced = 0x10,
}

/// <summary>
/// A payload a <see cref="LinkWindow"/> hands to its owner.
/// </summary>
/// <param name="Payload">The frame's payload.</param>
/// <param name="Sequence">The frame's sequence number (0 for an unsequenced frame).</param>
/// <param name="Immediate">True for an <see cref="LinkFlags.Immediate"/> frame.</param>
/// <param name="Unsequenced">True for an <see cref="LinkFlags.Unsequenced"/> frame.</param>
/// <param name="Ahead">For an immediate frame delivered ahead of missing frames, how many numbered frames before it
/// are still missing; 0 when delivered in order.</param>
public readonly record struct LinkDelivery(byte[] Payload, byte Sequence, bool Immediate, bool Unsequenced, byte Ahead);

/// <summary>
/// What a call to <see cref="LinkWindow.Receive"/> did.
/// </summary>
/// <param name="Valid">False if the content was too short to be a frame.</param>
/// <param name="SessionReset">The peer started a new session: every unacked frame was discarded and numbering
/// restarted.</param>
public readonly record struct LinkReceiveResult(bool Valid, bool SessionReset);

/// <summary>
/// One side of the link layer: reliable, in-order delivery of frames over a lossy byte stream. The board runs the same
/// rules (<c>src_mcu/core/include/epsilon/link.hpp</c>); see "Link" in <c>Communication Protocol.md</c>.
/// <para>
/// A frame's content (before <see cref="Framing"/> adds the CRC and COBS) is a 3-byte header and a payload:
/// <c>[sequence number][ack: the next sequence number this side expects][flags][payload ...]</c>. Frames with a
/// payload are numbered and kept until acked (go-back-N with cumulative acks); frames without a payload only carry an
/// ack (and maybe a NAK) and are never numbered. A session is started with <see cref="LinkFlags.Resync"/> and
/// <see cref="LinkFlags.ResyncAck"/> control frames carrying a 32-bit session id.
/// </para>
/// Not thread safe: the engine's I/O thread owns each board's link. Its sequence, ack and resend fields are private
/// because they must always agree.
/// </summary>
public sealed class LinkWindow
{
    /// <summary>
    /// Header bytes at the start of every frame's content.
    /// </summary>
    public const int HEADER_LENGTH = 3;

    /// <summary>
    /// The longest payload a frame carries.
    /// </summary>
    public const int MAX_PAYLOAD = Framing.MAX_CONTENT_LENGTH - HEADER_LENGTH;

    /// <summary>
    /// The most frames either side may have sent but not had acked: half the sequence space, so a sequence number is
    /// never ambiguous between old and new.
    /// </summary>
    public const int MAX_WINDOW = 128;

    /// <summary>
    /// Bytes of a <see cref="LinkFlags.Resync"/> or <see cref="LinkFlags.ResyncAck"/> payload: the session id.
    /// </summary>
    public const int SESSION_ID_LENGTH = 4;

    private readonly byte[]?[] slots;
    private readonly LinkFlags[] slotFlags;
    private readonly bool[] appliedAhead = new bool[256];
    private readonly double resendTimeoutSeconds;
    private readonly double ackDelaySeconds;
    private byte sendBase;
    private byte nextSequence;
    private byte unsentFrom;
    private byte sentUntil;
    private byte expected;
    private double lastProgressAt;
    private double ackRequestedAt;
    private double resyncDueAt;
    private uint sessionId;
    private uint pendingId;
    private uint resyncAckId;
    private uint nextSessionId = 1;
    private bool hasSession;
    private bool pendingSession;
    private bool resyncSent;
    private bool startSessionOnDemand;
    private bool resyncAckDue;
    private bool ackDue;
    private bool nakDue;
    private bool nakSent;

    /// <summary>
    /// Creates a link without a session. It sends nothing numbered until <see cref="StartSession"/> (or the peer)
    /// starts one.
    /// </summary>
    /// <param name="windowFrames">The most numbered frames kept unacked, 1 to <see cref="MAX_WINDOW"/>.</param>
    /// <param name="resendTimeoutSeconds">Resend every unacked frame if nothing is acked for this long.</param>
    /// <param name="ackDelaySeconds">Send an ack-only frame this long after receiving, if nothing else went.</param>
    /// <exception cref="ArgumentOutOfRangeException">The window or a time is out of range.</exception>
    public LinkWindow(int windowFrames, double resendTimeoutSeconds, double ackDelaySeconds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(windowFrames, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(windowFrames, MAX_WINDOW);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(resendTimeoutSeconds);
        ArgumentOutOfRangeException.ThrowIfNegative(ackDelaySeconds);
        WindowFrames = windowFrames;
        this.resendTimeoutSeconds = resendTimeoutSeconds;
        this.ackDelaySeconds = ackDelaySeconds;
        slots = new byte[windowFrames][];
        slotFlags = new LinkFlags[windowFrames];
    }

    /// <summary>
    /// The most numbered frames kept unacked.
    /// </summary>
    public int WindowFrames { get; }

    /// <summary>
    /// True once a session exists, so numbered frames can be sent and received.
    /// </summary>
    public bool HasSession => hasSession && !pendingSession;

    /// <summary>
    /// How many numbered frames have been queued and not acked.
    /// </summary>
    public int Unacked => (byte)(nextSequence - sendBase);

    /// <summary>
    /// How many more numbered frames can be queued now.
    /// </summary>
    public int FreeSlots => WindowFrames - Unacked;

    /// <summary>
    /// How many timeout resends (of frames or of <see cref="LinkFlags.Resync"/>) happened since anything was last
    /// received from the peer. The engine declares the board lost when it reaches
    /// <see cref="Helpers.Constants.LINK_MAX_RESENDS_WITHOUT_REPLY"/>.
    /// </summary>
    public int ResendsWithoutReply { get; private set; }

    /// <summary>
    /// The next sequence number this side expects from the peer.
    /// </summary>
    public byte Expected => expected;

    /// <summary>
    /// Builds the content of an <see cref="LinkFlags.Unsequenced"/> frame. Touches no link state, so it is safe from
    /// any thread.
    /// </summary>
    /// <param name="payload">The message (1 to <see cref="MAX_PAYLOAD"/> bytes).</param>
    /// <returns>The frame's content, for <see cref="Framing.Encode"/>.</returns>
    /// <exception cref="ArgumentException">The payload is empty or too long.</exception>
    public static byte[] UnsequencedFrame(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty || payload.Length > MAX_PAYLOAD)
            throw new ArgumentException($"An unsequenced payload must be 1 to {MAX_PAYLOAD} bytes.", nameof(payload));
        return [0, 0, (byte)LinkFlags.Unsequenced, .. payload];
    }

    /// <summary>
    /// Starts a new session as the initiator: forgets every unacked frame and sends <see cref="LinkFlags.Resync"/>
    /// until the peer answers.
    /// </summary>
    /// <param name="newSessionId">The new session's id; must differ from the peer's current one.</param>
    /// <param name="now">The current time in seconds.</param>
    public void StartSession(uint newSessionId, double now)
    {
        ResetSequences();
        hasSession = false;
        pendingSession = true;
        pendingId = newSessionId;
        resyncDueAt = now;
        resyncSent = false;
    }

    /// <summary>
    /// Lets this side start a session when the peer sends it numbered frames while it has none (the board does this
    /// after it restarts).
    /// </summary>
    /// <param name="firstId">The first session id to use; later ones count up.</param>
    public void StartSessionsOnDemand(uint firstId)
    {
        startSessionOnDemand = true;
        nextSessionId = firstId;
    }

    /// <summary>
    /// Queues a numbered frame. It is sent by the next <see cref="Poll"/> and kept until acked.
    /// </summary>
    /// <param name="payload">The payload (1 to <see cref="MAX_PAYLOAD"/> bytes).</param>
    /// <param name="immediate">True to mark the frame <see cref="LinkFlags.Immediate"/>.</param>
    /// <returns>False if the payload is empty or too long, there is no session, or the window is full.</returns>
    public bool Queue(ReadOnlySpan<byte> payload, bool immediate)
    {
        if (payload.IsEmpty || payload.Length > MAX_PAYLOAD || !HasSession || FreeSlots <= 0)
            return false;
        slots[nextSequence % WindowFrames] = payload.ToArray();
        slotFlags[nextSequence % WindowFrames] = immediate ? LinkFlags.Immediate : LinkFlags.None;
        nextSequence++;
        return true;
    }

    /// <summary>
    /// Handles a received frame's content (after <see cref="Framing.Decode"/>).
    /// </summary>
    /// <param name="content">The frame's content.</param>
    /// <param name="now">The current time in seconds.</param>
    /// <param name="deliver">Called with each payload to act on. For an in-order numbered frame it returns false to
    /// refuse the frame for now; it is then not acked and the peer sends it again. Its result is ignored for other
    /// deliveries.</param>
    /// <returns>What happened.</returns>
    public LinkReceiveResult Receive(ReadOnlySpan<byte> content, double now, Func<LinkDelivery, bool> deliver)
    {
        if (content.Length < HEADER_LENGTH)
            return new LinkReceiveResult(false, false);
        ResendsWithoutReply = 0;

        byte sequence = content[0];
        byte ack = content[1];
        LinkFlags flags = (LinkFlags)content[2];
        ReadOnlySpan<byte> payload = content[HEADER_LENGTH..];

        if ((flags & (LinkFlags.Resync | LinkFlags.ResyncAck)) != 0)
        {
            if (payload.Length < SESSION_ID_LENGTH)
                return new LinkReceiveResult(true, false);
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(payload);
            bool reset = false;
            if ((flags & LinkFlags.Resync) != 0)
            {
                // A repeated RESYNC for the current session (its ack was lost) is only answered again.
                if (!hasSession || pendingSession || id != sessionId)
                {
                    ResetSequences();
                    hasSession = true;
                    pendingSession = false;
                    sessionId = id;
                    reset = true;
                }
                resyncAckDue = true;
                resyncAckId = id;
            }
            else if (pendingSession && id == pendingId)
            {
                pendingSession = false;
                hasSession = true;
                sessionId = id;
            }
            return new LinkReceiveResult(true, reset);
        }

        if ((flags & LinkFlags.Unsequenced) != 0)
        {
            if (!payload.IsEmpty)
                deliver(new LinkDelivery(payload.ToArray(), 0, true, true, 0));
            return new LinkReceiveResult(true, false);
        }

        if (!HasSession)
        {
            // A peer that still has a session from before this side started: ask it to start over.
            if (!pendingSession && startSessionOnDemand)
                StartSession(nextSessionId++, now);
            return new LinkReceiveResult(true, false);
        }

        HandleAck(ack, (flags & LinkFlags.Nak) != 0, now);
        if (payload.IsEmpty)
            return new LinkReceiveResult(true, false);

        byte distance = (byte)(sequence - expected);
        if (distance == 0)
        {
            if (!deliver(new LinkDelivery(payload.ToArray(), sequence, (flags & LinkFlags.Immediate) != 0, false, 0)))
            {
                // Refused for now: not acked, so the peer resends it.
                RequestAck(now);
                return new LinkReceiveResult(true, false);
            }
            AdvanceExpected();
            RequestAck(now);
        }
        else if (distance < MAX_WINDOW)
        {
            // Ahead of a missing frame. Only immediate frames are acted on; the gap is reported once.
            if ((flags & LinkFlags.Immediate) != 0 && !appliedAhead[sequence])
            {
                appliedAhead[sequence] = true;
                deliver(new LinkDelivery(payload.ToArray(), sequence, true, false, distance));
            }
            if (!nakSent)
            {
                nakDue = true;
                nakSent = true;
            }
            RequestAck(now);
        }
        else
        {
            // Already received (the peer missed the ack): ack again.
            RequestAck(now);
        }
        return new LinkReceiveResult(true, false);
    }

    /// <summary>
    /// Notes a frame that failed its CRC or COBS check, so the peer is asked to resend.
    /// </summary>
    public void CorruptedFrameReceived()
    {
        if (HasSession && !nakSent)
        {
            nakDue = true;
            nakSent = true;
        }
    }

    /// <summary>
    /// Sends whatever is due: control frames, new and resent numbered frames, and ack-only frames.
    /// </summary>
    /// <param name="now">The current time in seconds.</param>
    /// <param name="transmit">Called with each frame's content; returns false if it couldn't be sent now, which stops
    /// this poll (the frame is sent again later).</param>
    public void Poll(double now, Func<byte[], bool> transmit)
    {
        if (resyncAckDue)
        {
            if (!transmit(ControlFrame(LinkFlags.ResyncAck, resyncAckId)))
                return;
            resyncAckDue = false;
        }

        if (pendingSession)
        {
            if (now >= resyncDueAt)
            {
                if (!transmit(ControlFrame(LinkFlags.Resync, pendingId)))
                    return;
                if (resyncSent)
                    ResendsWithoutReply++;
                resyncSent = true;
                resyncDueAt = now + resendTimeoutSeconds;
            }
            return;
        }
        if (!hasSession)
            return;

        // Resend everything unacked if nothing has been acked for a while.
        if (Transmitted > 0 && now - lastProgressAt >= resendTimeoutSeconds)
        {
            unsentFrom = sendBase;
            lastProgressAt = now;
            ResendsWithoutReply++;
        }

        while (unsentFrom != nextSequence)
        {
            byte[] slot = slots[unsentFrom % WindowFrames]!;
            byte[] frame = [unsentFrom, expected, (byte)(slotFlags[unsentFrom % WindowFrames] | TakeNak()), .. slot];
            if (!transmit(frame))
                return;
            if (unsentFrom == sendBase)
                lastProgressAt = now;
            unsentFrom++;
            if ((byte)(unsentFrom - sendBase) > Transmitted)
                sentUntil = unsentFrom;
            ackDue = false;
        }

        if (nakDue || (ackDue && now - ackRequestedAt >= ackDelaySeconds))
        {
            if (!transmit([0, expected, (byte)TakeNak()]))
                return;
            ackDue = false;
        }
    }

    /// <summary>
    /// Returns when <see cref="Poll"/> should next be called.
    /// </summary>
    /// <param name="now">The current time in seconds.</param>
    /// <returns>The time in seconds (<paramref name="now"/> if something is due, infinity if nothing will be).</returns>
    public double NextDeadline(double now)
    {
        if (resyncAckDue || nakDue || (HasSession && unsentFrom != nextSequence))
            return now;
        double deadline = double.PositiveInfinity;
        if (pendingSession)
            deadline = resyncDueAt;
        if (HasSession && Transmitted > 0)
            deadline = Math.Min(deadline, lastProgressAt + resendTimeoutSeconds);
        if (ackDue)
            deadline = Math.Min(deadline, ackRequestedAt + ackDelaySeconds);
        return deadline;
    }

    /// <summary>
    /// Frames sent at least once but not acked.
    /// </summary>
    private int Transmitted => (byte)(sentUntil - sendBase);

    private void ResetSequences()
    {
        sendBase = 0;
        nextSequence = 0;
        unsentFrom = 0;
        sentUntil = 0;
        expected = 0;
        Array.Clear(appliedAhead);
        Array.Clear(slots);
        nakDue = false;
        nakSent = false;
        ackDue = false;
        ResendsWithoutReply = 0;
    }

    private void HandleAck(byte ack, bool nak, double now)
    {
        int acked = (byte)(ack - sendBase);
        if (acked > Transmitted)
            return;
        if (acked > 0)
        {
            // A resend may have rewound unsentFrom behind the new base.
            if ((byte)(unsentFrom - sendBase) < acked)
                unsentFrom = ack;
            for (byte sequence = sendBase; sequence != ack; sequence++)
                slots[sequence % WindowFrames] = null;
            sendBase = ack;
            lastProgressAt = now;
        }
        if (nak)
            unsentFrom = sendBase;
    }

    private void AdvanceExpected()
    {
        expected++;
        nakSent = false;
        // Immediate frames already acted on ahead of the gap count as received.
        while (appliedAhead[expected])
        {
            appliedAhead[expected] = false;
            expected++;
        }
    }

    private void RequestAck(double now)
    {
        if (ackDue)
            return;
        ackDue = true;
        ackRequestedAt = now;
    }

    private LinkFlags TakeNak()
    {
        LinkFlags nak = nakDue ? LinkFlags.Nak : LinkFlags.None;
        nakDue = false;
        return nak;
    }

    private static byte[] ControlFrame(LinkFlags flags, uint id)
    {
        byte[] frame = new byte[HEADER_LENGTH + SESSION_ID_LENGTH];
        frame[2] = (byte)flags;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(HEADER_LENGTH), id);
        return frame;
    }
}
