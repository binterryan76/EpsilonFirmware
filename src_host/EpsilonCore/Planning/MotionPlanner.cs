using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Planning;

/// <summary>
/// What happened to a command passed to <see cref="MotionPlanner.Plan"/>.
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
/// The result of planning one command with <see cref="MotionPlanner.Plan"/>.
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
/// Plans commands one at a time from a starting <see cref="MachineStatePredicted"/>: validates each against the machine
/// the previous one produced, and solves moves in batches so the machine only slows to a stop where it must.
/// It has no queue, communicator, lock or thread of its own, so the live <see cref="Engine.Planner"/> and run-time
/// previews (<see cref="RunTimePreview"/>) use it alike, and it can be tested without hardware. Not thread safe.
///
/// Moves wait in the planner until enough of them are queued (then about half are solved and released), a command
/// requires zero velocity, or <see cref="Flush"/> is called. Moves are solved together, so the machine only slows at a
/// junction as much as its corner needs; only the last move of a batch ends at rest, and the next batch carries on from
/// the last released move. A command that takes time but isn't a move (a conditional command, a blink) also brings the
/// machine to rest first, since the board can't run it while the steppers move. Solved move commands carry their
/// solved duration in <see cref="QueuedCommand.ExpectedDuration"/>, plus the machine's
/// <see cref="MotionSystem.SmoothTime"/> for the last move before rest, and their <c>MOVE</c> messages from the
/// <see cref="TrajectoryEncoder"/>.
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
    /// Turns released moves into the boards' curves, keeping each stepper's recent motion across releases.
    /// </summary>
    private TrajectoryEncoder encoder = new();

    /// <summary>
    /// Where planning stood right after each recently released move command (its move and a copy of the encoder),
    /// keyed by reference, so <see cref="ContinueAfter"/> can carry on from it. Only kept when
    /// <see cref="EncodeMoves"/>.
    /// </summary>
    private readonly Dictionary<QueuedCommand, (Move Move, TrajectoryEncoder Encoder)> continuations =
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
    /// Planned commands waiting for their moves to be solved, in order.
    /// </summary>
    public IReadOnlyCollection<QueuedCommand> Queued => queued;

    /// <summary>
    /// Multiplies every move's requested speed when it is solved (the machine's live speed factor). Moves that are
    /// already waiting are solved at the value it has when they are solved. Must be positive.
    /// </summary>
    public double SpeedFactor { get; set; } = 1.0;

    /// <summary>
    /// Whether solved move commands get their <c>MOVE</c> messages (<see cref="TrajectoryEncoder"/>). True by default;
    /// run-time previews turn it off because they only need durations.
    /// </summary>
    public bool EncodeMoves { get; init; } = true;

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

        if (queuedCommand.ErrorLevel == ErrorLevel.Unnecessary)
            return new PlanStep(PlanStepKind.Skipped, queuedCommand, readyToSend);

        if (queuedCommand.ErrorLevel is not (ErrorLevel.Success or ErrorLevel.Warning) || queuedCommand.ResultantMachine is null)
        {
            // The commands before the invalid one are still released, ending at zero velocity.
            SolveAll(readyToSend);
            return new PlanStep(PlanStepKind.Invalid, queuedCommand, readyToSend, queuedCommand.DisplayMessage);
        }

        State = queuedCommand.ResultantMachine;

        // A non-move command with nothing before it is ready at once.
        if (queued.Count <= 0 && command is not MoveCommand)
        {
            readyToSend.Add(queuedCommand);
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
        if (moveCommand is null || !continuations.TryGetValue(moveCommand, out (Move Move, TrajectoryEncoder Encoder) continuation))
        {
            Reset(state);
            return;
        }

        queued.Clear();
        movesByCommand.Clear();
        moveQueue.ContinueFrom(continuation.Move);
        encoder = continuation.Encoder.Copy();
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
    /// Releases solved commands in order: each move command gets its solved duration (plus the smoothing tail for the
    /// last move if the motion ends at rest) and, if <see cref="EncodeMoves"/>, its <c>MOVE</c> messages. Other
    /// commands are released unchanged.
    /// </summary>
    /// <param name="commands">The commands, in order, their moves solved.</param>
    /// <param name="endsAtRest">True if the last move ends at rest.</param>
    /// <param name="readyToSend">Receives the released commands.</param>
    /// <exception cref="InvalidOperationException">Thrown if a move's messages can't be built, which validation when
    /// the stepper was added rules out.</exception>
    private void Release(List<QueuedCommand> commands, bool endsAtRest, List<QueuedCommand> readyToSend)
    {
        int lastMove = commands.FindLastIndex(command => movesByCommand.ContainsKey(command));
        for (int i = 0; i < commands.Count; i++)
        {
            QueuedCommand queuedCommand = commands[i];
            if (!movesByCommand.Remove(queuedCommand, out Move? move) || move.Points.Count <= 0)
            {
                readyToSend.Add(queuedCommand);
                continue;
            }

            bool tail = endsAtRest && i == lastMove;
            MachineStatePredicted machine = queuedCommand.InitialMachine ?? State;
            Duration smoothTime = machine.MotionSystem.SmoothTime;
            QueuedCommand solved = queuedCommand with
            {
                ExpectedDuration = move.Points[^1].Time + (tail ? smoothTime : Duration.Zero),
                PlannedSpeedFactor = SpeedFactor,
            };
            if (!EncodeMoves || queuedCommand.InitialMachine is null)
            {
                readyToSend.Add(solved);
                continue;
            }

            Result<IReadOnlyList<QueuedCommand>> encoded = encoder.Encode([new ReleasedCommand(solved, move)], tail, smoothTime.Seconds);
            if (encoded.IsError)
                throw new InvalidOperationException($"Couldn't build the curves of '{queuedCommand.Command.Description}': {encoded.Exception!.Message}", encoded.Exception);
            QueuedCommand withMessages = encoded.Value![0];
            readyToSend.Add(withMessages);
            Remember(withMessages, move);
        }
    }

    /// <summary>
    /// Remembers where planning stands right after a released move command, for <see cref="ContinueAfter"/>.
    /// </summary>
    /// <param name="moveCommand">The command, as released.</param>
    /// <param name="move">Its solved move.</param>
    private void Remember(QueuedCommand moveCommand, Move move)
    {
        continuations[moveCommand] = (move, encoder.Copy());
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
