using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Communication;
using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonProtocol;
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
    /// Stopped by an error. Send a <see cref="Commands.ImmediateCommands.ClearFaultsImmediateCommand"/> to restart.
    /// </summary>
    Stopped,

    /// <summary>
    /// A pause was sent and the host is waiting for every board to report it has paused.
    /// </summary>
    Pausing,

    /// <summary>
    /// Paused. Send a <see cref="Commands.ImmediateCommands.ResumeImmediateCommand"/> to continue.
    /// </summary>
    Paused,

    /// <summary>
    /// Emergency stopped. Send a <see cref="Commands.ImmediateCommands.ClearFaultsImmediateCommand"/> to restart.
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
    private long unresolvedMessageBytes;
    private double unresolvedSeconds;
    private int slowedCount;
    private double slowedSeconds;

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
    /// The machine's communicators, keyed by communicator id. Added by <see cref="EpsilonEngine.ConnectBoardAsync"/> and
    /// read from any thread (an emergency stop is sent from the caller's thread).
    /// </summary>
    public ConcurrentDictionary<uint, ICommunicator> Communicators { get; } = [];

    /// <summary>
    /// The definition each of <see cref="Communicators"/> was made from, by the same id, so connecting the same
    /// definition again (an initialization routine run for a rebuild) keeps its communicator. Written with
    /// <see cref="Communicators"/> under its lock.
    /// </summary>
    public ConcurrentDictionary<uint, CommunicatorDefinition> CommunicatorDefinitions { get; } = [];

    /// <summary>
    /// The receive handler subscribed to each of <see cref="Communicators"/>, so a detached board's can be
    /// unsubscribed (a communicator made again for the same board must not deliver its frames twice).
    /// </summary>
    public ConcurrentDictionary<uint, EventHandler<byte[]>> ReceiveHandlers { get; } = [];

    /// <summary>
    /// The boards made inactive with <see cref="Commands.SetupCommands.SetEntitiesActiveCommand"/>, by communicator id:
    /// taken out of <see cref="Boards"/> (so nothing polls, syncs, sends to or waits for them) with their communicators
    /// closed, keeping their ids. Only the I/O thread uses it.
    /// </summary>
    public Dictionary<uint, BoardIo> DetachedBoards { get; } = [];

    /// <summary>
    /// The identities of <see cref="DetachedBoards"/>, published for other threads:
    /// <see cref="EpsilonEngine.Connect"/> leaves a detached board alone and <see cref="EpsilonEngine.IdentifyBoardAsync"/>
    /// answers with its last identity, so an initialization routine run for a rebuild adds it again unplugged.
    /// </summary>
    public ConcurrentDictionary<uint, Boards.BoardIdentity> DetachedIdentities { get; } = [];

    /// <summary>
    /// The board being reattached by a <see cref="Commands.SetupCommands.SetEntitiesActiveCommand"/>, or null. Only the
    /// I/O thread uses it.
    /// </summary>
    public Reattachment? Reattaching { get; set; }

    /// <summary>
    /// Each board's link and bookkeeping, keyed by communicator id.
    /// </summary>
    public Dictionary<uint, BoardIo> Boards { get; } = [];

    /// <summary>
    /// Planned commands waiting to be sent, in order.
    /// The front command stays here until all of its messages have been sent.
    /// </summary>
    public Queue<QueuedCommand> ReadyToSend { get; } = [];

    /// <summary>
    /// The messages of the front command of <see cref="ReadyToSend"/> that still need to be sent, with the
    /// communicator each goes to and its timing. Filled when that command starts being sent.
    /// </summary>
    public Queue<(uint CommunicatorId, CommandTiming Timing, byte[] Message)> MessagesReadyToSend { get; } = [];

    /// <summary>
    /// The front command of <see cref="ReadyToSend"/> once its first message is about to be sent, or null.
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
    /// Communicator ids that haven't reported <see cref="BoardRunState.Paused"/> with their steppers at rest since the
    /// last pause was sent.
    /// </summary>
    public HashSet<uint> BoardsYetToPause { get; } = [];

    /// <summary>
    /// After a fault: communicator ids whose steppers haven't reported at rest yet. Once none are left, the axes are
    /// moved to where the steppers stopped. Faults can't be cleared until then.
    /// </summary>
    public HashSet<uint> BoardsYetToStop { get; } = [];

    /// <summary>
    /// Commands spanning several boards that were discarded while a board was lost, checked once every board is back
    /// and at rest (see <see cref="InterruptedCommand.IsSplit"/>).
    /// </summary>
    public List<InterruptedCommand> InterruptedCommands { get; } = [];

    /// <summary>
    /// <see cref="Commands.ImmediateCommands.ClearFaultsImmediateCommand"/>s sent while <see cref="BoardsYetToStop"/> wasn't
    /// empty: they run once every board has stopped, and fail if the machine stops again first.
    /// </summary>
    public List<SendImmediateMessage> DeferredClears { get; } = [];

    /// <summary>
    /// Each board stepper's position in substeps at <see cref="Machine.CurrentState"/>, keyed by communicator id and
    /// board stepper (see <see cref="Motion.StepperPositions"/>): updated as commands resolve, and from the boards'
    /// reports after a stop.
    /// </summary>
    public Dictionary<(uint CommunicatorId, byte Stepper), long> StepperSubsteps { get; } = [];

    /// <summary>
    /// For each board stepper whose position in the host's frame is known, that position at a count of 0 in
    /// <see cref="StepperSubsteps"/>: where a stepper is, in substeps of the host's frame, is its origin plus its count.
    /// Set as move commands resolve (from <see cref="Commands.QueuedCommand.StepperSubstepsAtEnd"/>, since smoothing
    /// makes steppers lag the planned position while they move) and after homing (at rest, from the axes). Keyed like
    /// <see cref="StepperSubsteps"/>.
    /// </summary>
    public Dictionary<(uint CommunicatorId, byte Stepper), double> StepperOrigins { get; } = [];

    /// <summary>
    /// The last move command that resolved since the boards last discarded their queues, or null. A speed factor
    /// replan carries the motion on from it when no unresolved move command is kept.
    /// </summary>
    public QueuedCommand? LastResolvedMove { get; private set; }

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
    /// The <see cref="Generation"/> after the last time commands were discarded because the boards stopped or a command
    /// failed. Later generations only come from replanning after a speed factor change, which keeps every waiter.
    /// </summary>
    public ulong LastDiscardGeneration { get; private set; }

    /// <summary>
    /// Rebuilds the machine after a communication fault (see <see cref="EpsilonEngine.AddMachineQueue"/>), or null if
    /// none was given. Run off the I/O thread.
    /// </summary>
    public Func<Task<Result>>? Initialize { get; init; }

    /// <summary>
    /// True once the machine must be rebuilt before it can run again: a board rebooted, a board's communication timeout
    /// fired, or the host's hold expired. Cleared when re-initialization starts.
    /// </summary>
    public bool NeedsReinitialization { get; set; }

    /// <summary>
    /// True once the host's <see cref="Constants.COMMUNICATION_HOLD_SECONDS"/> hold expired and the healthy boards were
    /// stopped.
    /// </summary>
    public bool HoldExpired { get; set; }

    /// <summary>
    /// True while <see cref="Initialize"/> runs.
    /// </summary>
    public bool Reinitializing { get; set; }

    /// <summary>
    /// Callers of <see cref="EpsilonEngine.ReinitializeAsync"/> waiting for the running re-initialization to finish.
    /// </summary>
    public List<TaskCompletionSource<Result>> ReinitializationWaiters { get; } = [];

    /// <summary>
    /// Host time the latest command sent with a known start time starts, in seconds. Commands never start before an
    /// earlier one, so cancelling from a command (<see cref="Commands.CommandCode.CANCEL_FROM"/>) never cancels one that
    /// has already started.
    /// </summary>
    public double LastScheduledStart { get; set; } = double.NegativeInfinity;

    /// <summary>
    /// Host time the first currently lost board was lost, or NaN if every board is connected.
    /// </summary>
    public double LostSince => Boards.Values.Where(boardIo => boardIo.IsLost)
        .Select(boardIo => boardIo.LostSince).DefaultIfEmpty(double.NaN).Min();

    /// <summary>
    /// The rate k the boards' virtual clocks were last told to run at. Only used on the I/O thread.
    /// </summary>
    public double TimeScale { get; private set; } = 1.0;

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
    /// Total size of the messages of every unresolved command in <see cref="ReadyToSend"/> and <see cref="InFlight"/>,
    /// published so the <see cref="Planner"/> can keep within <see cref="Helpers.Constants.PLAN_MEMORY_BUDGET_BYTES"/>.
    /// </summary>
    public long UnresolvedMessageBytes => Interlocked.Read(ref unresolvedMessageBytes);

    /// <summary>
    /// True if no command is waiting to be sent or in flight.
    /// </summary>
    public bool IsIdle => ReadyToSend.Count <= 0 && MessagesReadyToSend.Count <= 0 && InFlight.Count <= 0;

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
    /// Counts a command accepted into <see cref="ReadyToSend"/> toward the unresolved totals.
    /// </summary>
    /// <param name="queuedCommand">The command.</param>
    public void AddUnresolved(QueuedCommand queuedCommand)
    {
        unresolvedSeconds += GetSeconds(queuedCommand);
        Interlocked.Add(ref unresolvedMessageBytes, GetMessageBytes(queuedCommand));
    }

    /// <summary>
    /// Removes a resolved command from the unresolved totals. A resolved <see cref="RestoreTimeScaleCommand"/> means the
    /// boards' virtual clocks are back at full speed.
    /// </summary>
    /// <param name="queuedCommand">The command, as it was accepted.</param>
    public void CountResolved(QueuedCommand queuedCommand)
    {
        if (queuedCommand.Command is MoveCommand)
            LastResolvedMove = queuedCommand;
        double seconds = GetSeconds(queuedCommand);
        unresolvedSeconds = Math.Max(0, unresolvedSeconds - seconds);
        Interlocked.Add(ref unresolvedMessageBytes, -GetMessageBytes(queuedCommand));

        // Commands resolve in order, so the slowed ones resolve first.
        if (slowedCount > 0)
        {
            slowedCount--;
            slowedSeconds = slowedCount > 0 ? Math.Max(0, slowedSeconds - seconds) : 0;
        }

        if (queuedCommand.Command is RestoreTimeScaleCommand)
            SetTimeScale(1.0);
    }

    /// <summary>
    /// Records a new rate k for the boards' virtual clocks. Below 1, every command unresolved now runs slowed by it
    /// (for <see cref="Machine.RemainingRunTime"/>); commands accepted later were planned at the new speed factor.
    /// At 1, nothing is slowed.
    /// </summary>
    /// <param name="timeScale">The rate k.</param>
    public void SetTimeScale(double timeScale)
    {
        TimeScale = timeScale;
        Machine.LiveAdjustments.SetTimeScale(timeScale);
        if (timeScale >= 1.0)
        {
            slowedCount = 0;
            slowedSeconds = 0;
            return;
        }

        List<QueuedCommand> unresolved = GetUnresolvedCommands();
        slowedCount = unresolved.Count;
        slowedSeconds = unresolved.Sum(GetSeconds);
    }

    /// <summary>
    /// Recounts the unresolved totals from <see cref="ReadyToSend"/> and <see cref="InFlight"/>, after commands were
    /// discarded.
    /// </summary>
    public void RecountUnresolved()
    {
        List<QueuedCommand> unresolved = GetUnresolvedCommands();
        unresolvedSeconds = unresolved.Sum(GetSeconds);
        slowedCount = Math.Min(slowedCount, unresolved.Count);
        slowedSeconds = unresolved.Take(slowedCount).Sum(GetSeconds);
        Interlocked.Exchange(ref unresolvedMessageBytes, unresolved.Sum(GetMessageBytes));
    }

    /// <summary>
    /// Returns every unresolved command in order: <see cref="InFlight"/>, then the rest of <see cref="ReadyToSend"/>.
    /// </summary>
    /// <returns>The commands.</returns>
    public List<QueuedCommand> GetUnresolvedCommands() =>
    [
        .. InFlight.Select(inFlight => inFlight.QueuedCommand),
        .. ReadyToSend.Where(queuedCommand => !ReferenceEquals(queuedCommand, CommandBeingSent?.QueuedCommand)),
    ];

    /// <summary>
    /// Publishes the I/O thread's share of <see cref="Machine.RemainingRunTime"/>: the unresolved commands' estimated
    /// run time (slowed commands divided by <see cref="TimeScale"/>), and when the front in-flight command started (once
    /// it is fully sent).
    /// </summary>
    public void PublishRunTime()
    {
        double scale = Math.Max(TimeScale, Constants.MIN_TIME_SCALE);
        double seconds = unresolvedSeconds - slowedSeconds + slowedSeconds / scale;
        double frontStartedAt = double.NaN;
        double frontSeconds = 0;
        if (InFlight.Count > 0 && ReferenceEquals(WatchdogFront.Command, InFlight[0]) && InFlight[0].AllMessagesSent)
        {
            frontStartedAt = WatchdogFront.Since;
            frontSeconds = GetSeconds(InFlight[0].QueuedCommand) / (slowedCount > 0 ? scale : 1.0);
        }
        Machine.PublishIoRunTime(seconds, frontStartedAt, frontSeconds);
    }

    /// <summary>
    /// Returns a command's estimated run time.
    /// </summary>
    /// <param name="queuedCommand">The command.</param>
    /// <returns>Seconds, never negative.</returns>
    private static double GetSeconds(QueuedCommand queuedCommand) => Math.Max(0, queuedCommand.RunTimeEstimate.Seconds);

    /// <summary>
    /// Returns the total size of a command's messages.
    /// </summary>
    /// <param name="queuedCommand">The command.</param>
    /// <returns>Size in bytes.</returns>
    private static long GetMessageBytes(QueuedCommand queuedCommand) =>
        queuedCommand.Messages.Sum(message => (long)message.Bytes.Length);

    /// <summary>
    /// Discards the commands that haven't started being sent and increments <see cref="Generation"/>, so batches the
    /// <see cref="Planner"/> already posted are dropped too. Commands in <see cref="InFlight"/> are kept and still resolve.
    /// The caller removes a partly started <see cref="CommandBeingSent"/> from <see cref="InFlight"/> first, and tells the
    /// <see cref="Planner"/> with a <see cref="ResetToMessage"/>.
    /// </summary>
    public void DiscardUnsentCommands()
    {
        Generation++;
        LastDiscardGeneration = Generation;
        ReadyToSend.Clear();
        MessagesReadyToSend.Clear();
        CommandBeingSent = null;
        RecountUnresolved();
    }

    /// <summary>
    /// Discards every command that hasn't resolved, forgets what the boards had queued and increments <see cref="Generation"/>.
    /// Used when the boards discard their command buffers (pause, emergency stop, fault).
    /// The caller tells the <see cref="Planner"/> with a <see cref="ResetToMessage"/>.
    /// </summary>
    /// <param name="now">Host time.</param>
    public void DiscardUnresolvedCommands(double now)
    {
        // A board whose reattachment didn't resolve is still inactive, so it is detached again.
        Reattaching = null;
        foreach (uint communicatorId in Machine.CurrentState.InactiveCommunicators)
            Detach(communicatorId);
        Generation++;
        LastDiscardGeneration = Generation;
        ReadyToSend.Clear();
        MessagesReadyToSend.Clear();
        InFlight.Clear();
        CommandBeingSent = null;
        BoardsYetToPause.Clear();
        BoardsYetToStop.Clear();
        foreach (SendImmediateMessage deferred in DeferredClears)
            deferred.Completion.TrySetResult(new InvalidOperationException(
                "The machine stopped again before faults could be cleared."));
        DeferredClears.Clear();
        WatchdogFront = (null, 0);
        LastScheduledStart = double.NegativeInfinity;
        LastResolvedMove = null;
        foreach (BoardIo boardIo in Boards.Values)
            boardIo.ResetQueue(now);
        RecountUnresolved();

        // The boards return their virtual clocks to full speed whenever they discard their queues.
        SetTimeScale(1.0);
    }

    /// <summary>
    /// Detaches a board: takes it out of <see cref="Boards"/> into <see cref="DetachedBoards"/> (keeping its id and
    /// identity), unsubscribes from its communicator and closes it.
    /// </summary>
    /// <param name="communicatorId">The board's communicator id.</param>
    /// <returns>The board, or null if it wasn't in <see cref="Boards"/>.</returns>
    public BoardIo? Detach(uint communicatorId)
    {
        if (!Boards.Remove(communicatorId, out BoardIo? boardIo))
            return null;
        DetachedBoards[communicatorId] = boardIo;
        if (boardIo.Identity is Boards.BoardIdentity identity)
            DetachedIdentities[communicatorId] = identity;
        BoardsYetToPause.Remove(communicatorId);
        BoardsYetToStop.Remove(communicatorId);

        ICommunicator? communicator;
        lock (Communicators)
            Communicators.TryRemove(communicatorId, out communicator);
        if (communicator is null)
            return boardIo;
        if (ReceiveHandlers.TryRemove(communicatorId, out EventHandler<byte[]>? handler))
            communicator.BytesReceived -= handler;
        try
        {
            communicator.Disconnect();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Machine.CurrentState.ResultMessageLogger.Log($"Warning: '{communicator.Name}' didn't close cleanly: {ex.Message}");
        }
        return boardIo;
    }

    /// <summary>
    /// Keeps the given unsent commands of <see cref="ReadyToSend"/> (and the command being sent), discards the rest without counting it as a discard (see <see cref="LastDiscardGeneration"/>) and increments
    /// <see cref="Generation"/>, so batches the <see cref="Planner"/> already posted are dropped. Used to replan after a
    /// speed factor change. The caller tells the <see cref="Planner"/> with a <see cref="ResetToMessage"/>.
    /// </summary>
    /// <param name="kept">The unsent commands to keep, in order, excluding <see cref="CommandBeingSent"/>.</param>
    public void KeepUnsentCommands(IReadOnlyList<QueuedCommand> kept)
    {
        Generation++;
        QueuedCommand? beingSent = CommandBeingSent?.QueuedCommand;
        ReadyToSend.Clear();
        if (beingSent is not null)
            ReadyToSend.Enqueue(beingSent);
        foreach (QueuedCommand queuedCommand in kept)
            ReadyToSend.Enqueue(queuedCommand);
        RecountUnresolved();
    }
}

/// <summary>
/// A board being reattached: the <see cref="Commands.SetupCommands.SetEntitiesActiveCommand"/> waits at the front of
/// <see cref="MachineIo.ReadyToSend"/> while its communicator is made from its definition (retried until the deadline),
/// then while the board identifies itself; it is sent once the board is known to be the same one.
/// </summary>
/// <param name="command">The command that reactivates the board.</param>
/// <param name="communicatorId">The board's communicator id.</param>
/// <param name="deadline">Host time by which the board must have identified itself, in seconds.</param>
internal sealed class Reattachment(QueuedCommand command, uint communicatorId, double deadline)
{
    /// <summary>
    /// The command that reactivates the board.
    /// </summary>
    public QueuedCommand Command { get; } = command;

    /// <summary>
    /// The board's communicator id.
    /// </summary>
    public uint CommunicatorId { get; } = communicatorId;

    /// <summary>
    /// Host time by which the board must have identified itself, in seconds.
    /// </summary>
    public double Deadline { get; } = deadline;

    /// <summary>
    /// Host time of the next attempt to make the communicator, in seconds.
    /// </summary>
    public double NextAttemptAt { get; set; } = double.NegativeInfinity;

    /// <summary>
    /// True while an attempt runs on a pool thread.
    /// </summary>
    public bool Attempting { get; set; }

    /// <summary>
    /// Why the last attempt failed, or null.
    /// </summary>
    public string? LastError { get; set; }

    /// <summary>
    /// True once the communicator is open and the board is back in <see cref="MachineIo.Boards"/>, waiting for its
    /// identity.
    /// </summary>
    public bool Attached { get; set; }
}
