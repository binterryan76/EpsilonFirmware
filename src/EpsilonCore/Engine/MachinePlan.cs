using EpsilonCore.Commands;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using GenericHelpers;
using System.Collections.Concurrent;

namespace EpsilonCore.Engine;

/// <summary>
/// The <see cref="Planner"/>'s state for one machine: commands waiting to be planned, commands planned but whose moves
/// aren't solved yet, and the moves being solved. Only the worker holding the machine reads or writes it; the scheduler
/// reads it only while no worker holds it (except <see cref="Mailbox"/>, which is safe from both, and the
/// scheduler-only <see cref="IsHeld"/> and <see cref="LastServed"/>).
/// Commands move from <see cref="Pending"/> to <see cref="Queued"/> and are then handed to the <see cref="IoManager"/>
/// in batches (<see cref="PlannedCommandsMessage"/>).
/// </summary>
/// <param name="io">The machine's I/O state. Only its published values are read.</param>
internal class MachinePlan(MachineIo io)
{
    /// <summary>
    /// The machine's I/O state. Only its published values (<see cref="MachineIo.AllowsPlanning"/>,
    /// <see cref="MachineIo.LastAcceptedBatchId"/>) are read.
    /// </summary>
    public MachineIo Io { get; } = io;

    /// <summary>
    /// The machine. The planner is the only writer of its <see cref="Machine.LatestQueuedState"/>.
    /// </summary>
    public Machine Machine => Io.Machine;

    /// <summary>
    /// Id of the machine.
    /// </summary>
    public uint Id => Io.Id;

    /// <summary>
    /// Messages for this machine, in order. The scheduler adds them and the worker holding the machine applies them
    /// before planning.
    /// </summary>
    public ConcurrentQueue<PlannerMessage> Mailbox { get; } = [];

    /// <summary>
    /// True while a worker holds the machine. Only the scheduler reads or writes it.
    /// </summary>
    public bool IsHeld { get; set; }

    /// <summary>
    /// When the machine was last given to a worker, as a count of dispatches. Used for round-robin. Scheduler only.
    /// </summary>
    public long LastServed { get; set; }

    /// <summary>
    /// Host time, in seconds, when the commands handed to the <see cref="IoManager"/> are expected to have run out:
    /// the sum of their <see cref="QueuedCommand.ExpectedDuration"/>s, counted from when each batch was handed off.
    /// Planning is urgent while this is less than <see cref="Helpers.Constants.PLANNING_HORIZON_SECONDS"/> ahead.
    /// </summary>
    public double PlannedUntil { get; set; }

    /// <summary>
    /// Commands waiting to be planned, in order.
    /// </summary>
    public Queue<ICommand> Pending { get; } = [];

    /// <summary>
    /// Commands that have been planned but haven't had their step times solved yet so cannot be sent.
    /// Commands wait here until either enough moves pile up to solve them, a command requires the machine to come to a
    /// stop, or there are no more commands to plan.
    /// </summary>
    public Queue<QueuedCommand> Queued { get; set; } = [];

    /// <summary>
    /// Used to solve step times. Keeps the last solved move to remember velocities for the next batch of moves.
    /// </summary>
    public MoveQueue MoveQueue { get; } = new();

    /// <summary>
    /// The move of each move command in <see cref="Queued"/>, so its solved duration can be set when it is handed off.
    /// Keyed by reference because <see cref="QueuedCommand"/> is a record.
    /// </summary>
    public Dictionary<QueuedCommand, Move> MovesByCommand { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// An <see cref="IConditionalCommand"/> with an unpredictable result that has been planned but not resolved.
    /// No commands after it are planned until it resolves, because the machine they would start from is unknown.
    /// </summary>
    public QueuedCommand? PendingBarrier { get; set; }

    /// <summary>
    /// The <see cref="MachineIo.Generation"/> from the last <see cref="ResetToMessage"/>. Sent with every batch.
    /// </summary>
    public ulong Generation { get; set; }

    /// <summary>
    /// True after the planner stopped planning because of an invalid command or an internal error.
    /// Cleared by a <see cref="ResumePlanningMessage"/> or a <see cref="ResetToMessage"/>.
    /// </summary>
    public bool Halted { get; set; }

    /// <summary>
    /// The id of the last batch handed to the <see cref="IoManager"/>.
    /// </summary>
    public long LastBatchId { get; set; }

    /// <summary>
    /// Batches handed to the <see cref="IoManager"/> that it may not have accepted yet, in order.
    /// After a pause, the commands of the batches it never accepted must run again.
    /// </summary>
    public List<(long BatchId, IReadOnlyList<QueuedCommand> Commands)> HandedOff { get; } = [];

    /// <summary>
    /// Callers of <see cref="EpsilonEngine.WhenAllCommandsComplete"/> waiting for the commands enqueued before them to be planned.
    /// </summary>
    public List<TaskCompletionSource<Result>> CompletionWaiters { get; } = [];

    /// <summary>
    /// True if every command enqueued so far has been planned and handed off.
    /// </summary>
    public bool IsIdle => Pending.Count <= 0 && Queued.Count <= 0;
}
