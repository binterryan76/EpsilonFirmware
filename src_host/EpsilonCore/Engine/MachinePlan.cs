using EpsilonCore.Commands;
using EpsilonCore.Machines;
using EpsilonCore.Planning;
using GenericHelpers;
using System.Collections.Concurrent;

namespace EpsilonCore.Engine;

/// <summary>
/// The <see cref="Planner"/>'s state for one machine: commands waiting to be planned, commands planned but whose moves
/// aren't solved yet (in <see cref="Motion"/>), and the spare-time run-time preview. Only the worker holding the machine reads or writes it; the scheduler
/// reads it only while no worker holds it (except <see cref="Mailbox"/>, which is safe from both, and the
/// scheduler-only <see cref="IsHeld"/> and <see cref="LastServed"/>).
/// Commands move from <see cref="Pending"/> into <see cref="Motion"/> and are then handed to the <see cref="IoManager"/>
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
    /// the sum of their run-time estimates, counted from when each batch was handed off. A conditional command counts at
    /// its estimate, so this can be too late; planning is urgent while the sooner of this and when the
    /// <see cref="IoManager"/>'s commands actually run out is less than
    /// <see cref="Helpers.Constants.PLANNING_HORIZON_SECONDS"/> ahead.
    /// </summary>
    public double PlannedUntil { get; set; }

    /// <summary>
    /// The machine's call stack of pending commands, bottom first: the program's frame (id 0, always there), then one
    /// frame per running script call (see <see cref="Commands.ScriptCommands.RunScriptCommand"/>).
    /// </summary>
    public List<PlanFrame> Frames { get; } = [new PlanFrame(0, null, null, null)];

    /// <summary>
    /// The id the next script frame gets.
    /// </summary>
    public long NextFrameId { get; set; } = 1;

    /// <summary>
    /// Commands waiting to be planned in the top frame of <see cref="Frames"/>, in order: the only ones planning takes
    /// commands from.
    /// </summary>
    public Queue<IUnboundCommand> Pending => Frames[^1].Pending;

    /// <summary>
    /// Plans commands from <see cref="Machine.LatestQueuedState"/>. Its <see cref="MotionPlanner.Queued"/> commands
    /// are planned but wait for their moves to be solved.
    /// </summary>
    public MotionPlanner Motion { get; set; } = new(io.Machine.LatestQueuedState);

    /// <summary>
    /// Estimates the run time of each command as it is handed off, so conditional commands carry
    /// <see cref="QueuedCommand.EstimatedDuration"/>. Replaced on every reset.
    /// </summary>
    public RunTimeEstimator Estimator { get; set; } = new(io.Machine.Measured.GetTemp);

    /// <summary>
    /// Estimates the run time of <see cref="Pending"/> in spare time, or null. Started from <see cref="Motion"/>'s
    /// state with the pending commands at that moment; commands enqueued later are appended.
    /// </summary>
    public RunTimePreview? Preview { get; set; }

    /// <summary>
    /// How many commands have been taken from <see cref="Pending"/> for real planning since <see cref="Preview"/>
    /// started. Their estimates no longer count toward <see cref="PreviewRemainingSeconds"/>.
    /// </summary>
    public int PreviewTaken { get; set; }

    /// <summary>
    /// Estimated run time of the commands in <see cref="Pending"/> that <see cref="Preview"/> has reached.
    /// </summary>
    public double PreviewRemainingSeconds { get; set; }

    /// <summary>
    /// Estimated run time of <see cref="Motion"/>'s waiting commands, and which waiting commands it was computed for
    /// (the front command and the count), so it is only recomputed when they change.
    /// </summary>
    public (double Seconds, QueuedCommand? Front, int Count) QueuedEstimate { get; set; }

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
    public List<(TaskCompletionSource<Result> Completion, long FrameId)> CompletionWaiters { get; } = [];

    /// <summary>
    /// True if every command enqueued so far has been planned and handed off.
    /// </summary>
    public bool IsIdle => Frames.Count == 1 && !CallPending && Pending.Count <= 0 && Motion.Queued.Count <= 0;

    /// <summary>
    /// True while the <see cref="PendingBarrier"/> is a script call: the top frame's script is about to start, so the
    /// frame isn't finished.
    /// </summary>
    public bool CallPending => PendingBarrier?.Command is Commands.ScriptCommands.RunScriptCommand;

    /// <summary>
    /// Finds a frame of <see cref="Frames"/> by its id.
    /// </summary>
    /// <param name="frameId">The frame's id.</param>
    /// <returns>The frame, or null if it was popped or discarded.</returns>
    public PlanFrame? FindFrame(long frameId) => Frames.Find(frame => frame.Id == frameId);

    /// <summary>
    /// True if every command enqueued into a frame so far has been planned and handed off: it is the top frame (any
    /// script it called has returned) and nothing of it waits to be planned.
    /// </summary>
    /// <param name="frameId">The frame's id.</param>
    /// <returns>True if the frame is idle.</returns>
    public bool IsFrameIdle(long frameId) => frameId == 0
        ? IsIdle
        : Frames[^1].Id == frameId && !CallPending && Pending.Count <= 0 && Motion.Queued.Count <= 0;
}
