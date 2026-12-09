using EpsilonCore.Communication;

namespace EpsilonCore.Tests.Communication;

/// <summary>
/// Tests for <see cref="LinkWindow"/>: two links (a host and a board side) joined by a simulated wire, with simulated
/// time.
/// </summary>
public class LinkWindowTests
{
    /// <summary>
    /// The resend timeout used by both sides, in seconds.
    /// </summary>
    private const double RESEND_TIMEOUT = 0.05;

    /// <summary>
    /// The simulation's time step, in seconds.
    /// </summary>
    private const double STEP = 0.001;

    /// <summary>
    /// Every numbered frame arrives once and in order, however many frames the wire loses.
    /// </summary>
    /// <param name="loss">The chance that the wire loses a frame, in each direction.</param>
    [Theory]
    [InlineData(0.0)]
    [InlineData(0.1)]
    [InlineData(0.3)]
    public void DeliversEveryFrameOnceInOrder(double loss)
    {
        const int COUNT = 300;
        LinkWindow host = new(16, RESEND_TIMEOUT, STEP);
        LinkWindow board = new(16, RESEND_TIMEOUT, STEP);
        board.StartSessionsOnDemand(1);
        host.StartSession(42, 0);
        Random random = new(5);
        List<int> delivered = [];
        int next = 0;

        for (double now = 0; now < 120 && delivered.Count < COUNT; now += STEP)
        {
            while (next < COUNT && host.HasSession && host.FreeSlots > 0)
                Assert.True(host.Queue(BitConverter.GetBytes(next++), immediate: false));
            Exchange(host, board, now, random, loss, delivery =>
            {
                delivered.Add(BitConverter.ToInt32(delivery.Payload));
                return true;
            });
        }

        Assert.Equal(Enumerable.Range(0, COUNT), delivered);
    }

    /// <summary>
    /// An immediate frame behind a lost frame is acted on at once, marked with how far ahead it was, and not again
    /// when the missing frames are resent.
    /// </summary>
    [Fact]
    public void ImmediatesOvertakeMissingFramesOnce()
    {
        (LinkWindow host, LinkWindow board) = Connected();
        for (byte i = 0; i < 5; i++)
            host.Queue([i], immediate: false);
        host.Queue([99], immediate: true);

        List<byte[]> frames = [];
        host.Poll(0.01, frame =>
        {
            frames.Add(frame);
            return true;
        });
        List<LinkDelivery> delivered = [];
        foreach (byte[] frame in frames.Skip(1))
            board.Receive(frame, 0.01, delivery =>
            {
                delivered.Add(delivery);
                return true;
            });

        LinkDelivery ahead = Assert.Single(delivered);
        Assert.Equal([99], ahead.Payload);
        Assert.True(ahead.Immediate);
        Assert.Equal(5, ahead.Ahead);

        // The board asks for a resend (NAK), and the host resends from the missing frame.
        for (double now = 0.011; now < 0.2; now += STEP)
            Exchange(host, board, now, null, 0, delivery =>
            {
                delivered.Add(delivery);
                return true;
            });

        Assert.Equal([99, 0, 1, 2, 3, 4], delivered.Select(delivery => delivery.Payload[0]));
        Assert.Equal(0, host.Unacked);
    }

    /// <summary>
    /// A frame the receiver refuses (its buffer is full) isn't acked, so it is resent until it is accepted.
    /// </summary>
    [Fact]
    public void RefusedFramesAreResent()
    {
        (LinkWindow host, LinkWindow board) = Connected();
        host.Queue([7], immediate: false);
        int offered = 0;
        bool accept = false;

        for (double now = 0.01; now < 0.5; now += STEP)
        {
            if (now > 0.2)
                accept = true;
            Exchange(host, board, now, null, 0, delivery =>
            {
                offered++;
                return accept;
            });
        }

        Assert.True(offered > 1);
        Assert.Equal(0, host.Unacked);
    }

    /// <summary>
    /// A board that restarts has no session. When numbered frames reach it, it starts a session, and the host sees a
    /// session reset (its unacked frames are dropped and numbering starts over).
    /// </summary>
    [Fact]
    public void RestartedPeerStartsANewSession()
    {
        (LinkWindow host, LinkWindow _) = Connected();
        LinkWindow restarted = new(16, RESEND_TIMEOUT, STEP);
        restarted.StartSessionsOnDemand(1000);
        host.Queue([1], immediate: false);

        bool reset = false;
        for (double now = 0.01; now < 0.5 && !reset; now += STEP)
        {
            host.Poll(now, frame =>
            {
                restarted.Receive(frame, now, _ => true);
                return true;
            });
            restarted.Poll(now, frame =>
            {
                reset |= host.Receive(frame, now, _ => true).SessionReset;
                return true;
            });
        }

        Assert.True(reset);
        Assert.Equal(0, host.Unacked);
        Assert.Equal(0, host.Expected);
    }

    /// <summary>
    /// With nothing coming back, every resend counts toward the limit that marks the peer lost; anything received
    /// resets the count.
    /// </summary>
    [Fact]
    public void ResendsWithoutReplyAreCounted()
    {
        (LinkWindow host, LinkWindow board) = Connected();
        host.Queue([1], immediate: false);

        for (double now = 0.01; now < 0.01 + (10.5 * RESEND_TIMEOUT); now += STEP)
            host.Poll(now, _ => true);
        Assert.Equal(10, host.ResendsWithoutReply);

        board.Queue([2], immediate: false);
        board.Poll(1, frame =>
        {
            host.Receive(frame, 1, _ => true);
            return true;
        });
        Assert.Equal(0, host.ResendsWithoutReply);
    }

    /// <summary>
    /// An unsequenced frame is delivered whether or not there is a session, and isn't acked or numbered.
    /// </summary>
    [Fact]
    public void UnsequencedFramesNeedNoSession()
    {
        LinkWindow board = new(16, RESEND_TIMEOUT, STEP);
        List<LinkDelivery> delivered = [];

        board.Receive(LinkWindow.UnsequencedFrame([128]), 0, delivery =>
        {
            delivered.Add(delivery);
            return true;
        });

        LinkDelivery stop = Assert.Single(delivered);
        Assert.True(stop.Unsequenced);
        Assert.Equal([128], stop.Payload);
        Assert.Equal(0, board.Expected);
    }

    /// <summary>
    /// Creates a host and a board link and runs the session handshake.
    /// </summary>
    /// <returns>The two links, with a session.</returns>
    private static (LinkWindow Host, LinkWindow Board) Connected()
    {
        LinkWindow host = new(16, RESEND_TIMEOUT, STEP);
        LinkWindow board = new(16, RESEND_TIMEOUT, STEP);
        board.StartSessionsOnDemand(1);
        host.StartSession(42, 0);
        Exchange(host, board, 0, null, 0, _ => true);
        Assert.True(host.HasSession && board.HasSession);
        return (host, board);
    }

    /// <summary>
    /// Runs both links once: each sends what it has due over the wire, and the other receives it at once.
    /// </summary>
    /// <param name="host">The host's link.</param>
    /// <param name="board">The board's link.</param>
    /// <param name="now">The simulated time, in seconds.</param>
    /// <param name="random">Decides which frames the wire loses, or null if it loses none.</param>
    /// <param name="loss">The chance that the wire loses a frame.</param>
    /// <param name="deliver">The board's handler for delivered payloads.</param>
    private static void Exchange(LinkWindow host, LinkWindow board, double now, Random? random, double loss,
        Func<LinkDelivery, bool> deliver)
    {
        List<byte[]> toBoard = [];
        List<byte[]> toHost = [];
        host.Poll(now, frame =>
        {
            if (random is null || random.NextDouble() >= loss)
                toBoard.Add(frame);
            return true;
        });
        foreach (byte[] frame in toBoard)
            board.Receive(frame, now, deliver);
        board.Poll(now, frame =>
        {
            if (random is null || random.NextDouble() >= loss)
                toHost.Add(frame);
            return true;
        });
        foreach (byte[] frame in toHost)
            host.Receive(frame, now, _ => true);
    }
}
