using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonMotion;
using GenericHelpers;
using UnitsNet;
using Encoder = EpsilonMotion.TrajectoryEncoder<EpsilonCore.Planning.ReleasedCommand, EpsilonCore.Machines.MachineStatePredicted>;

namespace EpsilonCore.Planning;

/// <summary>
/// What happened to a command passed to <see cref="MotionPlanner.Plan(ICommand)"/>.
/// </summary>
public enum PlanStepKind
{
    /// <summary>
    /// The command was planned. It is either in <see cref="PlanStep.ReadyToSend"/> or waiting in the planner for the
    /// moves before it to be solved.
    /// </summary>
    Planned,

    /// <summary>
    /// The command was <see cref="ErrorLevel.Unnecessary"/> and was skipped.
    /// </summary>
    Skipped,

    /// <summary>
    /// The command is invalid. Every command planned before it is in <see cref="PlanStep.ReadyToSend"/>, solved and
    /// ending at zero velocity, and <see cref="MotionPlanner.State"/> is the machine before the invalid command.
    /// </summary>
    Invalid,
}

/// <summary>
/// The result of planning one command with <see cref="MotionPlanner.Plan(ICommand)"/>.
/// </summary>
/// <param name="Kind">What happened to the command.</param>
/// <param name="QueuedCommand">The command as validated against the machine it starts from.</param>
/// <param name="ReadyToSend">Commands, in order, whose moves are solved so they can be sent. Often empty, and often
/// holds commands planned earlier.</param>
/// <param name="Error">Why the command is invalid, or null.</param>
public sealed record PlanStep(
    PlanStepKind Kind,
    QueuedCommand QueuedCommand,
    IReadOnlyList<QueuedCommand> ReadyToSend,
    string? Error = null);

/// <summary>
/// Plans commands one at a time from a starting <see cref="MachineStatePredicted"/>: binds each unbound command against
/// the machine the previous one produced (<see cref="Plan(IUnboundCommand)"/>), validates each command against it, and
/// solves moves in batches so the machine only slows to a stop where it must.
/// It has no queue, communicator, lock or thread of its own, so the live <see cref="Engine.Planner"/> and run-time
/// previews (<see cref="RunTimePreview"/>) use it alike, and it can be tested without hardware. Not thread safe.
///
/// Moves wait in the planner until enough of them are queued (then about half are solved and released), a command
/// requires zero velocity, or <see cref="Flush"/> is called. Moves are solved together, so the machine only slows at a
/// junction as much as its corner needs; only the last move of a batch ends at rest, and the next batch carries on from
/// the last released move. A command that takes time but isn't a move (a conditional command, a blink) also brings the
/// machine to rest first, since the board can't run it while the steppers move.
///
/// With <see cref="EncodeMoves"/> (as the engine plans), released commands go through the
/// <see cref="TrajectoryEncoder{TItem, TState}"/> (by way of <see cref="MotionStream"/>), which interleaves them with <see cref="TrajectorySlice"/>s: the slices carry the motion's <c>MOVE</c> messages and
/// its time, and move commands become points on that stream, with no messages and no duration of their own. Without it
/// (run-time previews), move commands carry their solved duration in <see cref="QueuedCommand.ExpectedDuration"/>,
/// plus the machine's <see cref="MotionSystem.SmoothTime"/> for the last move before rest, the time the smoothed
/// motion takes to settle.
/// </summary>
/// <param name="start">The machine before the first command.</param>
public sealed class MotionPlanner(MachineStatePredicted start)
{
    /// <summary>
    /// Once this many moves are waiting, half of them are solved and released.
    /// </summary>
    private const int LOOK_AHEAD_COUNT = 20;

    /// <summary>
    /// The most released move commands <see cref="ContinueAfter"/> can carry on from: the newest ones.
    /// </summary>
    private const int MAX_CONTINUATIONS = 4096;

    /// <summary>
    /// Used to solve step times. Keeps the last solved move to remember velocities for the next batch of moves.
    /// </summary>
    private readonly MoveQueue moveQueue = new();

    /// <summary>
    /// The move of each move command in <see cref="queued"/>, keyed by reference because <see cref="QueuedCommand"/> is
    /// a record.
    /// </summary>
    private readonly Dictionary<QueuedCommand, Move> movesByCommand = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Planned commands waiting for the moves before them (or their own) to be solved, in order.
    /// </summary>
    private Queue<QueuedCommand> queued = [];

    /// <summary>
    /// Turns released commands into the stream of slices and commands, keeping each stepper's recent motion across
    /// releases.
    /// </summary>
    private Encoder encoder = new(MotionStream.Config);

    /// <summary>
    /// Where planning stood right after each recently released move command at a stream boundary (its move and a copy
    /// of the encoder), keyed by reference, so <see cref="ContinueAfter"/> can carry on from it. Only kept when
    /// <see cref="EncodeMoves"/>.
    /// </summary>
    private readonly Dictionary<QueuedCommand, (Move Move, Encoder Encoder)> continuations =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The keys of <see cref="continuations"/>, oldest first.
    /// </summary>
    private readonly Queue<QueuedCommand> continuationOrder = [];

    /// <summary>
    /// The machine after the last planned command. The next command is planned from it.
    /// </summary>
    public MachineStatePredicted State { get; private set; } = start;

    /// <summary>
    /// Planned commands not yet released, in order: those the encoder holds back until more of the motion is known,
    /// then those waiting for their moves to be solved.
    /// </summary>
    public IReadOnlyCollection<QueuedCommand> Queued => EncodeMoves ? [.. encoder.Held.Select(held => held.Command), .. queued] : queued;

    /// <summary>
    /// Multiplies every move's requested speed when it is solved (the machine's live speed factor). Moves that are
    /// already waiting are solved at the value it has when they are solved. Must be positive.
    /// </summary>
    public double SpeedFactor { get; set; } = 1.0;

    /// <summary>
    /// Whether released commands go through the <see cref="TrajectoryEncoder{TItem, TState}"/>, so the motion is sent as
    /// <see cref="TrajectorySlice"/>s. True by default; run-time previews turn it off because they only need durations.
    /// </summary>
    public bool EncodeMoves { get; init; } = true;

    /// <summary>
    /// True for a command nothing after it may be planned past until it resolves, because the machine it leaves isn't
    /// known until then: an <see cref="IConditionalCommand"/> whose result can't be predicted, a
    /// <see cref="Commands.ScriptCommands.RunScriptCommand"/> (which starts its script once it resolves) or a
    /// <see cref="Commands.QueueableCommands.PauseQueueableCommand"/> (which pauses the machine once it resolves).
    /// </summary>
    /// <param name="command">The command.</param>
    /// <returns>True if it is a barrier.</returns>
    public static bool IsBarrier(ICommand command) =>
        command is IConditionalCommand { IsResultPredictable: false }
            or Commands.ScriptCommands.RunScriptCommand
            or Commands.QueueableCommands.PauseQueueableCommand;

    /// <summary>
    /// Binds an unbound command against <see cref="State"/> (the machine every command planned so far leaves), then
    /// plans the commands it binds to, in order, stopping at the first invalid one. A command that can't be bound, or
    /// that binds to a barrier (<see cref="IsBarrier"/>) followed by more commands, is invalid: the commands planned
    /// before it are released, ending at zero velocity.
    /// </summary>
    /// <param name="command">The unbound command.</param>
    /// <returns>What happened to each command it bound to, in order; the last one is the invalid one if any is. Empty if
    /// it bound to no commands.</returns>
    public IReadOnlyList<PlanStep> Plan(IUnboundCommand command)
    {
        Result<IReadOnlyList<ICommand>> bound = command.Bind(State);
        string? error = bound.IsError ? bound.Exception.Message : null;
        if (bound.IsSuccess && bound.Value!.SkipLast(1).FirstOrDefault(IsBarrier) is ICommand barrier)
            error = $"'{barrier.Description}' must be the last command '{command.Description}' binds to, because nothing after it can be planned until it resolves.";

        if (error is not null)
        {
            List<QueuedCommand> readyToSend = [];
            SolveAll(readyToSend);
            QueuedCommand failure = QueuedCommand.Error(new UnboundCommandFailure(command), error);
            return [new PlanStep(PlanStepKind.Invalid, failure, readyToSend, error)];
        }

        List<PlanStep> steps = [];
        foreach (ICommand boundCommand in bound.Value!)
        {
            PlanStep step = Plan(boundCommand);
            steps.Add(step);
            if (step.Kind == PlanStepKind.Invalid)
                break;
        }
        return steps;
    }

    /// <summary>
    /// Plans a command after every command planned so far.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <returns>What happened to the command, and any commands now ready to send.</returns>
    public PlanStep Plan(ICommand command)
    {
        List<QueuedCommand> readyToSend = [];
        MachineStatePredicted initialMachine = State;
        QueuedCommand queuedCommand = command.EnqueueCommandSpecific(initialMachine);
        if (queuedCommand.ErrorLevel is ErrorLevel.Success or ErrorLevel.Warning &&
            InactiveEntityCheck.Refusal(command, queuedCommand, initialMachine) is string refusal)
            queuedCommand = QueuedCommand.Error(command, refusal);

        if (queuedCommand.ErrorLevel == ErrorLevel.Unnecessary)
            return new PlanStep(PlanStepKind.Skipped, queuedCommand, readyToSend);

        if (queuedCommand.ErrorLevel is not (ErrorLevel.Success or ErrorLevel.Warning) || queuedCommand.ResultantMachine is null)
        {
            // The commands before the invalid one are still released, ending at zero velocity.
            SolveAll(readyToSend);
            return new PlanStep(PlanStepKind.Invalid, queuedCommand, readyToSend, queuedCommand.DisplayMessage);
        }

        State = queuedCommand.ResultantMachine;

        // A non-move command with nothing before it is ready at once (still taking its place in the stream).
        if (queued.Count <= 0 && command is not MoveCommand)
        {
            Release([queuedCommand], endsAtRest: false, readyToSend);
            return new PlanStep(PlanStepKind.Planned, queuedCommand, readyToSend);
        }

        // Otherwise it waits until the moves before it are solved.
        queued.Enqueue(queuedCommand);

        if (command is MoveCommand moveCommand)
        {
            Result<Move> move = moveCommand.GetMove(initialMachine);
            if (move.IsError)
            {
                // The failed command isn't released, so the machine it predicted is dropped too.
                queued = new Queue<QueuedCommand>(queued.Take(queued.Count - 1));
                State = initialMachine;
                SolveAll(readyToSend);
                return new PlanStep(PlanStepKind.Invalid, queuedCommand, readyToSend, move.Exception!.Message);
            }

            moveQueue.Add(move.Value!);
            movesByCommand[queuedCommand] = move.Value!;
        }

        // The board can't run a command that takes time while the steppers move.
        bool needsRest = command.RequiresZeroVelocity || (command is not MoveCommand &&
            (command is IConditionalCommand || queuedCommand.ExpectedDuration > Duration.Zero));
        if (needsRest)
        {
            // Solving all of them ends at zero velocity, which this command needs.
            SolveAll(readyToSend);
        }
        else if (moveQueue.Count > LOOK_AHEAD_COUNT)
        {
            // Only about half are released: if more moves come, the machine may not need to slow down, and solving
            // always ends at zero velocity. Roughly the first half accelerates and the second half decelerates.
            SolveHalf(readyToSend);
        }

        return new PlanStep(PlanStepKind.Planned, queuedCommand, readyToSend);
    }

    /// <summary>
    /// Solves every waiting move (ending at zero velocity) and releases every waiting command.
    /// </summary>
    /// <returns>The released commands, in order. Empty if nothing was waiting.</returns>
    public IReadOnlyList<QueuedCommand> Flush()
    {
        List<QueuedCommand> readyToSend = [];
        SolveAll(readyToSend);
        return readyToSend;
    }

    /// <summary>
    /// Forgets every waiting command and move, and plans the next command from <paramref name="state"/>.
    /// Used when the machine's real state replaces the prediction (a reset or a resolved barrier).
    /// </summary>
    /// <param name="state">The machine to plan from.</param>
    public void Reset(MachineStatePredicted state)
    {
        queued.Clear();
        moveQueue.Clear();
        movesByCommand.Clear();
        encoder.Reset();
        ForgetContinuations();
        State = state;
    }

    /// <summary>
    /// Forgets every waiting command and move, and plans the next command from <paramref name="state"/>, carrying on
    /// the motion from a move command released earlier: the next move starts at its end velocity and its steppers'
    /// curves join up with its own. Used to plan again after a speed factor change, behind the commands that are kept.
    /// If it can't carry on from that command (it wasn't released recently, or moves aren't encoded), it starts at rest
    /// as <see cref="Reset"/> does.
    /// </summary>
    /// <param name="moveCommand">The last kept move command, as this planner released it, or null for none.</param>
    /// <param name="state">The machine after the last kept command.</param>
    public void ContinueAfter(QueuedCommand? moveCommand, MachineStatePredicted state)
    {
        if (moveCommand is null || !continuations.TryGetValue(moveCommand, out (Move Move, Encoder Encoder) continuation))
        {
            Reset(state);
            return;
        }

        queued.Clear();
        movesByCommand.Clear();
        moveQueue.ContinueFrom(continuation.Move);
        encoder = continuation.Encoder;
        ForgetContinuations();
        State = state;
    }

    /// <summary>
    /// Solves the waiting moves, ending at rest, and moves every waiting command to <paramref name="readyToSend"/>.
    /// </summary>
    /// <param name="readyToSend">Receives the released commands.</param>
    private void SolveAll(List<QueuedCommand> readyToSend)
    {
        if (queued.Count <= 0)
            return;

        moveQueue.SolveAllMoves(State.MotionSystem.Precisions, SpeedFactor);
        moveQueue.ReleaseAll();
        Release([.. queued], endsAtRest: true, readyToSend);
        queued.Clear();
    }

    /// <summary>
    /// Solves the waiting moves and releases commands until about half of the move commands have been released, then
    /// continues until the next <see cref="MoveCommand"/>. The last released move ends moving, at the speed the whole
    /// batch allows; the next batch starts from it (<see cref="MoveQueue.Released"/>).
    /// </summary>
    /// <param name="readyToSend">Receives the released commands.</param>
    private void SolveHalf(List<QueuedCommand> readyToSend)
    {
        moveQueue.SolveAllMoves(State.MotionSystem.Precisions, SpeedFactor);

        int movesToSend = moveQueue.Count / 2;
        int movesReleased = 0;
        List<QueuedCommand> released = [];
        bool releasedEnoughMoves = false;
        foreach (QueuedCommand queuedCommand in queued)
        {
            bool isMoveCommand = queuedCommand.Command is MoveCommand;
            if (releasedEnoughMoves && isMoveCommand)
                break;

            released.Add(queuedCommand);
            if (isMoveCommand)
            {
                movesReleased++;
                moveQueue.Release();
            }

            if (movesReleased >= movesToSend)
                releasedEnoughMoves = true;
        }

        queued = new Queue<QueuedCommand>(queued.Skip(released.Count));
        Release(released, endsAtRest: false, readyToSend);
    }

    /// <summary>
    /// Releases solved commands in order. With <see cref="EncodeMoves"/>, the encoder places them in the stream of
    /// slices; otherwise each move command gets its solved duration (plus the smoothing tail for the last move if the
    /// motion ends at rest) and other commands are released unchanged.
    /// </summary>
    /// <param name="commands">The commands, in order, their moves solved.</param>
    /// <param name="endsAtRest">True if the last move ends at rest.</param>
    /// <param name="readyToSend">Receives the released commands, and slices.</param>
    /// <exception cref="InvalidOperationException">Thrown if a slice can't be built, which validation when the stepper
    /// was added rules out.</exception>
    private void Release(List<QueuedCommand> commands, bool endsAtRest, List<QueuedCommand> readyToSend)
    {
        int lastMove = commands.FindLastIndex(command => movesByCommand.ContainsKey(command));
        List<ReleasedCommand> released = [];
        for (int i = 0; i < commands.Count; i++)
        {
            QueuedCommand queuedCommand = commands[i];
            if (!movesByCommand.Remove(queuedCommand, out Move? move) || move.Points.Count <= 0)
            {
                released.Add(new ReleasedCommand(queuedCommand, null));
                continue;
            }

            bool tail = endsAtRest && i == lastMove && !EncodeMoves;
            MachineStatePredicted machine = queuedCommand.InitialMachine ?? State;
            QueuedCommand solved = queuedCommand with
            {
                ExpectedDuration = move.Points[^1].Time + (tail ? MotionStream.RestTime(machine) : Duration.Zero),
                PlannedSpeedFactor = SpeedFactor,
            };
            released.Add(new ReleasedCommand(solved, move));
        }

        if (!EncodeMoves)
        {
            readyToSend.AddRange(released.Select(entry => entry.Command));
            return;
        }

        Result<IReadOnlyList<StreamEntry<ReleasedCommand, MachineStatePredicted>>> encoded =
            encoder.Encode([.. released.Select(MotionStream.ToItem)], endsAtRest);
        if (encoded.IsError)
            throw new InvalidOperationException($"Couldn't build the motion's slices: {encoded.Exception!.Message}", encoded.Exception);
        foreach (StreamEntry<ReleasedCommand, MachineStatePredicted> entry in encoded.Value!)
        {
            QueuedCommand command = MotionStream.ToCommand(entry);
            if (entry is SliceEntry<ReleasedCommand, MachineStatePredicted>)
                command = command with { PlannedSpeedFactor = SpeedFactor };
            readyToSend.Add(command);
            if (entry is PlacedEntry<ReleasedCommand, MachineStatePredicted> { Item.Move: Move move, Continuation: Encoder continuation })
                Remember(command, move, continuation);
        }
    }

    /// <summary>
    /// Remembers where planning stands right after a released move command, for <see cref="ContinueAfter"/>.
    /// </summary>
    /// <param name="moveCommand">The command, as released.</param>
    /// <param name="move">Its solved move.</param>
    /// <param name="continuation">The encoder as it stood right after it.</param>
    private void Remember(QueuedCommand moveCommand, Move move, Encoder continuation)
    {
        continuations[moveCommand] = (move, continuation);
        continuationOrder.Enqueue(moveCommand);
        while (continuationOrder.Count > MAX_CONTINUATIONS)
            continuations.Remove(continuationOrder.Dequeue());
    }

    /// <summary>
    /// Forgets every remembered continuation.
    /// </summary>
    private void ForgetContinuations()
    {
        continuations.Clear();
        continuationOrder.Clear();
    }
}
