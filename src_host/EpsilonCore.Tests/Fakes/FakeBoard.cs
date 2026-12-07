using EpsilonCore.Commands;
using EpsilonCore.Communication;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace EpsilonCore.Tests.Fakes;

/// <summary>
/// A simulated board behind an <see cref="ICommunicator"/>, following the Communication Protocol note closely enough
/// to drive the engine without hardware. Replies come from its own thread, like a serial port's receive thread.
///
/// Queued commands are completed (<c>COMMAND_COMPLETE</c> and <c>BUFFER_BYTES_FREED</c>) as soon as they arrive,
/// unless <see cref="AutoComplete"/> is off; then they wait in its buffer until <see cref="CompleteNext"/>.
/// </summary>
public sealed class FakeBoard : ICommunicator, IDisposable
{
    /// <summary>
    /// The board's clock frequency, matching <see cref="TestMachines.Board"/>.
    /// </summary>
    private const double CLOCK_HZ = 180e6;

    private readonly BlockingCollection<DataPacket> replies = [];
    private readonly ConcurrentQueue<DataPacket> received = new();
    private readonly Queue<DataPacket> buffer = [];
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly object stateLock = new();
    private Thread? replyThread;
    private BoardRunState state = BoardRunState.Running;
    private byte? lastFinishedSequenceNumber;

    /// <summary>
    /// Creates a board with a 4096 byte command buffer. Set <see cref="ICommunicator.MachineId"/> and
    /// <see cref="ICommunicator.Name"/> in the initializer.
    /// </summary>
    public FakeBoard()
    {
        BoardCommandBufferSize = 4096;
    }

    /// <summary>
    /// Raised on the reply thread with each message the board sends.
    /// </summary>
    public override event EventHandler<IEnumerable<DataPacket>>? DataPacketsReceivedHandler;

    /// <summary>
    /// Whether queued commands complete as soon as they arrive. Defaults to true.
    /// </summary>
    public bool AutoComplete { get; set; } = true;

    /// <summary>
    /// Whether <see cref="Send"/> fails (as if the port were unplugged). Defaults to false.
    /// </summary>
    public bool FailSends { get; set; }

    /// <summary>
    /// Restart id reported in every <c>CLOCK_SYNC_RESPONSE</c>.
    /// </summary>
    public uint RestartId { get; set; } = 1;

    /// <summary>
    /// The board's run state.
    /// </summary>
    public BoardRunState State
    {
        get { lock (stateLock) return state; }
    }

    /// <summary>
    /// Every packet the host sent successfully, in order.
    /// </summary>
    public IReadOnlyList<DataPacket> Received => [.. received];

    /// <summary>
    /// The queued packets the host sent (command codes 1 to 127), in order.
    /// </summary>
    public IReadOnlyList<DataPacket> ReceivedQueued =>
        [.. received.Where(packet => ((CommandCode)packet.CommandCode).IsQueued())];

    /// <summary>
    /// Number of queued commands waiting in the board's buffer.
    /// </summary>
    public int BufferedCount
    {
        get { lock (stateLock) return buffer.Count; }
    }

    /// <summary>
    /// Starts the reply thread.
    /// </summary>
    /// <returns>Always true.</returns>
    public override bool Connect()
    {
        if (replyThread is not null)
            return true;
        replyThread = new Thread(RunReplies) { IsBackground = true, Name = $"{Name} replies" };
        replyThread.Start();
        return true;
    }

    /// <summary>
    /// Stops the reply thread. Replies not yet delivered are dropped.
    /// </summary>
    public override void Disconnect()
    {
        if (!replies.IsAddingCompleted)
            replies.CompleteAdding();
    }

    /// <summary>
    /// Disconnects the board.
    /// </summary>
    public void Dispose()
    {
        Disconnect();
        replyThread?.Join(TimeSpan.FromSeconds(1));
        replies.Dispose();
    }

    /// <summary>
    /// Not used: replies are pushed through <see cref="DataPacketsReceivedHandler"/>.
    /// </summary>
    /// <returns>Nothing.</returns>
    public override IEnumerable<DataPacket> Read() => [];

    /// <summary>
    /// Receives a packet from the host and acts on it as a board would.
    /// </summary>
    /// <param name="packet">The packet.</param>
    /// <returns>False if <see cref="FailSends"/> is set.</returns>
    public override bool Send(DataPacket packet)
    {
        if (FailSends)
            return false;
        received.Enqueue(packet);

        CommandCode code = (CommandCode)packet.CommandCode;
        lock (stateLock)
        {
            if (code.IsQueued())
                ReceiveQueued(packet);
            else
                ReceiveImmediate(code);
        }
        return true;
    }

    /// <summary>
    /// Finishes the command at the front of the buffer.
    /// </summary>
    /// <returns>False if the buffer was empty.</returns>
    public bool CompleteNext()
    {
        lock (stateLock)
        {
            if (!buffer.TryDequeue(out DataPacket? packet))
                return false;
            Finish(packet);
            return true;
        }
    }

    /// <summary>
    /// Stops on the board's own accord (a fault or a hardware stop button) and tells the host.
    /// </summary>
    /// <param name="newState">The state to enter, normally <see cref="BoardRunState.Faulted"/> or
    /// <see cref="BoardRunState.EmergencyStopped"/>.</param>
    public void ReportStop(BoardRunState newState)
    {
        lock (stateLock)
        {
            state = newState;
            buffer.Clear();
            SendStatusReport();
        }
    }

    /// <summary>
    /// Handles a queued command: ignored unless running, otherwise buffered or finished at once.
    /// </summary>
    /// <param name="packet">The queued packet.</param>
    private void ReceiveQueued(DataPacket packet)
    {
        if (state != BoardRunState.Running)
            return;
        if (AutoComplete)
            Finish(packet);
        else
            buffer.Enqueue(packet);
    }

    /// <summary>
    /// Handles an immediate command.
    /// </summary>
    /// <param name="code">The command code.</param>
    private void ReceiveImmediate(CommandCode code)
    {
        switch (code)
        {
            case CommandCode.CLOCK_SYNC_REQUEST:
                Reply(CommandCode.CLOCK_SYNC_RESPONSE, 0,
                    [.. BitConverter.GetBytes(Ticks()), .. BitConverter.GetBytes(RestartId), 0]);
                break;
            case CommandCode.PAUSE:
                // Nothing is running mid-command here, so everything buffered is discarded.
                buffer.Clear();
                state = BoardRunState.Paused;
                SendStatusReport();
                break;
            case CommandCode.EMERGENCY_STOP:
                buffer.Clear();
                state = BoardRunState.EmergencyStopped;
                SendStatusReport();
                break;
            case CommandCode.RESUME:
                if (state == BoardRunState.Paused)
                    state = BoardRunState.Running;
                break;
            case CommandCode.CLEAR_FAULTS:
            case CommandCode.RESET:
                buffer.Clear();
                state = BoardRunState.Running;
                break;
            case CommandCode.STATUS_QUERY:
                SendStatusReport();
                break;
        }
    }

    /// <summary>
    /// Reports a queued command as finished and its buffer bytes as freed.
    /// </summary>
    /// <param name="packet">The finished packet.</param>
    private void Finish(DataPacket packet)
    {
        lastFinishedSequenceNumber = packet.SequenceNumber;
        Reply(CommandCode.COMMAND_COMPLETE, packet.SequenceNumber, BitConverter.GetBytes(Ticks()));
        Reply(CommandCode.BUFFER_BYTES_FREED, 0, BitConverter.GetBytes((uint)packet.TotalLength));
    }

    /// <summary>
    /// Sends a <c>STATUS_REPORT</c> with the current state.
    /// </summary>
    private void SendStatusReport() => Reply(CommandCode.STATUS_REPORT, 0,
        [(byte)state, lastFinishedSequenceNumber is null ? (byte)0 : (byte)1, lastFinishedSequenceNumber ?? 0]);

    /// <summary>
    /// Queues a message to the host.
    /// </summary>
    /// <param name="code">The message's command code.</param>
    /// <param name="sequenceNumber">The sequence number.</param>
    /// <param name="payload">The payload.</param>
    private void Reply(CommandCode code, byte sequenceNumber, byte[] payload)
    {
        DataPacket packet = DataPacket.New(Id, sequenceNumber, code, payload).Value;
        try
        {
            replies.Add(packet);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            // Disconnected: the reply is lost, as it would be on a real link.
        }
    }

    /// <summary>
    /// Delivers replies to the host until disconnected.
    /// </summary>
    private void RunReplies()
    {
        foreach (DataPacket packet in replies.GetConsumingEnumerable())
            DataPacketsReceivedHandler?.Invoke(this, [packet]);
    }

    /// <summary>
    /// The board's clock.
    /// </summary>
    /// <returns>Ticks since the board started.</returns>
    private ulong Ticks() => (ulong)(clock.Elapsed.TotalSeconds * CLOCK_HZ);
}
