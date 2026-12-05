using EpsilonCore.Commands;
using EpsilonCore.Communication;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using GenericHelpers;
using System.Collections.Concurrent;

namespace EpsilonCore.Engine;

/// <summary>
/// State of a machine's command queue.
/// </summary>
public enum MachineQueueStatus
{
    /// <summary>
    /// Commands are being planned and sent.
    /// </summary>
    Running,

    /// <summary>
    /// Stopped by an error. Send a <see cref="Commands.ImmediateCommands.ClearFaultsCommand"/> to restart.
    /// </summary>
    Stopped,

    /// <summary>
    /// A pause was sent and the host is waiting for every board to report it has paused.
    /// </summary>
    Pausing,

    /// <summary>
    /// Paused. Send a <see cref="Commands.ImmediateCommands.ResumeCommand"/> to continue.
    /// </summary>
    Paused,

    /// <summary>
    /// Emergency stopped. Send a <see cref="Commands.ImmediateCommands.ClearFaultsCommand"/> to restart.
    /// </summary>
    EmergencyStopped,
}

/// <summary>
/// The <see cref="IoManager"/>'s state for one machine: commands planned and waiting to be sent, commands in flight,
/// per-board bookkeeping and the machine's status.
/// Only the I/O thread writes it. Other threads only read the values it publishes (<see cref="Status"/>,
/// <see cref="AllowsPlanning"/>, <see cref="LastAcceptedBatchId"/> and <see cref="Communicators"/>).
/// Commands move from <see cref="ReadyToSend"/> to <see cref="InFlight"/> until every board involved reports the
/// command complete, then they resolve and <see cref="Machine.CurrentState"/> advances.
/// </summary>
/// <param name="machine">The machine.</param>
internal class MachineIo(Machine machine)
{
    private int publishedStatus = (int)MachineQueueStatus.Running;
    private int allowsPlanning = 1;
    private long lastAcceptedBatchId;

    /// <summary>
    /// Id of the machine in the <see cref="EpsilonEngine"/>.
    /// </summary>
    public uint Id { get; init; }

    /// <summary>
    /// The machine. The I/O thread is the only writer of its <see cref="Machine.CurrentState"/>, <see cref="Machine.Measured"/>,
    /// <see cref="Machine.Faults"/> and <see cref="Machine.LiveAdjustments"/>.
    /// </summary>
    public Machine Machine { get; } = machine;

    /// <summary>
    /// The machine's communicators, keyed by communicator id. Added by <see cref="EpsilonEngine.AddCommunicator"/> and
    /// read from any thread (an emergency stop is sent from the caller's thread).
    /// </summary>
    public ConcurrentDictionary<uint, ICommunicator> Communicators { get; } = [];

    /// <summary>
    /// Host bookkeeping for each board, keyed by communicator id.
    /// </summary>
    public Dictionary<uint, BoardState> BoardStates { get; } = [];

    /// <summary>
    /// Planned commands waiting to be sent, in order.
    /// The front command stays here until all of its data packets have been sent.
    /// </summary>
    public Queue<QueuedCommand> ReadyToSend { get; } = [];

    /// <summary>
    /// The <see cref="DataPacket"/>s (with their timing headers) of the front command of <see cref="ReadyToSend"/>
    /// that still need to be sent. Filled when that command starts being sent.
    /// </summary>
    public Queue<DataPacket> DataPacketsReadyToSend { get; } = [];

    /// <summary>
    /// The front command of <see cref="ReadyToSend"/> once its first data packet is about to be sent, or null.
    /// </summary>
    public InFlightCommand? CommandBeingSent { get; set; }

    /// <summary>
    /// Commands that have started being sent and haven't resolved, in the order they were sent.
    /// </summary>
    public List<InFlightCommand> InFlight { get; } = [];

    /// <summary>
    /// Whether commands are being planned.
    /// </summary>
    public MachineQueueStatus EnqueueStatus { get; set; } = MachineQueueStatus.Running;

    /// <summary>
    /// Whether commands are being sent to the boards.
    /// </summary>
    public MachineQueueStatus SendStatus { get; set; } = MachineQueueStatus.Running;

    /// <summary>
    /// Communicator ids that haven't reported <see cref="BoardRunState.Paused"/> since the last pause was sent.
    /// </summary>
    public HashSet<uint> BoardsYetToPause { get; } = [];

    /// <summary>
    /// Host time the last pause was sent.
    /// </summary>
    public double PauseRequestedAt { get; set; }

    /// <summary>
    /// The front <see cref="InFlight"/> command the watchdog is timing and when it became the front.
    /// </summary>
    public (InFlightCommand? Command, double Since) WatchdogFront { get; set; }

    /// <summary>
    /// Incremented every time the unresolved commands are discarded (pause, fault, emergency stop).
    /// Planned commands, failures and barrier results from an older generation are ignored.
    /// </summary>
    public ulong Generation { get; private set; }

    /// <summary>
    /// Callers of <see cref="EpsilonEngine.WhenAllCommandsComplete"/> whose commands have all been planned, waiting for
    /// them to resolve.
    /// </summary>
    public List<TaskCompletionSource<Result>> CompletionWaiters { get; } = [];

    /// <summary>
    /// The single status shown for the machine, published for other threads.
    /// </summary>
    public MachineQueueStatus Status => (MachineQueueStatus)Volatile.Read(ref publishedStatus);

    /// <summary>
    /// True while both planning and sending are running, published for the <see cref="Planner"/>.
    /// </summary>
    public bool AllowsPlanning => Volatile.Read(ref allowsPlanning) != 0;

    /// <summary>
    /// The <see cref="PlannedCommandsMessage.BatchId"/> of the last batch accepted into <see cref="ReadyToSend"/>,
    /// published so the <see cref="Planner"/> can forget batches that arrived.
    /// </summary>
    public long LastAcceptedBatchId
    {
        get => Interlocked.Read(ref lastAcceptedBatchId);
        set => Interlocked.Exchange(ref lastAcceptedBatchId, value);
    }

    /// <summary>
    /// True if no command is waiting to be sent or in flight.
    /// </summary>
    public bool IsIdle => ReadyToSend.Count <= 0 && DataPacketsReadyToSend.Count <= 0 && InFlight.Count <= 0;

    /// <summary>
    /// Publishes <see cref="Status"/> and <see cref="AllowsPlanning"/> from <see cref="EnqueueStatus"/> and <see cref="SendStatus"/>.
    /// </summary>
    public void PublishStatus()
    {
        Volatile.Write(ref publishedStatus, (int)GetStatus());
        Volatile.Write(ref allowsPlanning,
            EnqueueStatus == MachineQueueStatus.Running && SendStatus == MachineQueueStatus.Running ? 1 : 0);
    }

    /// <summary>
    /// The single status shown for the machine: the send status unless sending is running.
    /// </summary>
    /// <returns>The send status unless sending is running, otherwise the enqueue status.</returns>
    public MachineQueueStatus GetStatus() =>
        SendStatus != MachineQueueStatus.Running ? SendStatus : EnqueueStatus;

    /// <summary>
    /// Raises a <see cref="MachineEvent"/> on <see cref="Machine"/> along with the machine's <see cref="Machine.CurrentState"/> now.
    /// </summary>
    /// <param name="machineEvent">The event to raise.</param>
    public void PublishEvent(MachineEvent machineEvent) => Machine.RaiseEvent(machineEvent, Machine.CurrentState);

    /// <summary>
    /// Discards the commands that haven't started being sent and increments <see cref="Generation"/>, so batches the
    /// <see cref="Planner"/> already posted are dropped too. Commands in <see cref="InFlight"/> are kept and still resolve.
    /// The caller removes a partly started <see cref="CommandBeingSent"/> from <see cref="InFlight"/> first, and tells the
    /// <see cref="Planner"/> with a <see cref="ResetToMessage"/>.
    /// </summary>
    public void DiscardUnsentCommands()
    {
        Generation++;
        ReadyToSend.Clear();
        DataPacketsReadyToSend.Clear();
        CommandBeingSent = null;
    }

    /// <summary>
    /// Discards every command that hasn't resolved, forgets what the boards had queued and increments <see cref="Generation"/>.
    /// Used when the boards discard their command buffers (pause, emergency stop, fault).
    /// The caller tells the <see cref="Planner"/> with a <see cref="ResetToMessage"/>.
    /// </summary>
    /// <param name="now">Host time.</param>
    public void DiscardUnresolvedCommands(double now)
    {
        Generation++;
        ReadyToSend.Clear();
        DataPacketsReadyToSend.Clear();
        InFlight.Clear();
        CommandBeingSent = null;
        BoardsYetToPause.Clear();
        WatchdogFront = (null, 0);
        foreach (BoardState boardState in BoardStates.Values)
            boardState.ResetQueue(now);
    }
}
