using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using GenericHelpers;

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
/// requires zero velocity, or <see cref="Flush"/> is called. Solved move commands carry their solved duration in
/// <see cref="QueuedCommand.ExpectedDuration"/>.
/// </summary>
/// <param name="start">The machine before the first command.</param>
public sealed class MotionPlanner(MachineStatePredicted start)
{
    /// <summary>
    /// Once this many moves are waiting, half of them are solved and released.
    /// </summary>
    private const int LOOK_AHEAD_COUNT = 20;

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
    /// Whether solved move commands get their <c>MOVE</c> messages (<see cref="MoveEncoder"/>). True by default;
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

        if (command.RequiresZeroVelocity)
        {
            // Solving always ends at zero velocity, which this command needs anyway.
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
        State = state;
    }

    /// <summary>
    /// Solves the waiting moves and moves every waiting command to <paramref name="readyToSend"/>.
    /// </summary>
    /// <param name="readyToSend">Receives the released commands.</param>
    private void SolveAll(List<QueuedCommand> readyToSend)
    {
        if (queued.Count <= 0)
            return;

        moveQueue.SolveAllMoves(State.MotionSystem.Precisions, SpeedFactor);
        readyToSend.AddRange(queued.Select(WithSolvedDuration));

        // Keep the last move to remember velocities for the next batch of moves.
        Move? lastMove = moveQueue.Last;
        moveQueue.Clear();
        if (lastMove is not null)
            moveQueue.Add(lastMove);
        queued.Clear();
    }

    /// <summary>
    /// Solves the waiting moves and releases commands until about half of the move commands have been released, then
    /// continues until the next <see cref="MoveCommand"/>. The last released move stays at the front of the move queue
    /// so the next batch starts at its exit velocity.
    /// </summary>
    /// <param name="readyToSend">Receives the released commands.</param>
    private void SolveHalf(List<QueuedCommand> readyToSend)
    {
        moveQueue.SolveAllMoves(State.MotionSystem.Precisions, SpeedFactor);

        int movesToSend = (moveQueue.Count / 2) - 1;
        int movesReleased = 0;
        int commandsReleased = 0;
        bool releasedEnoughMoves = false;
        foreach (QueuedCommand queuedCommand in queued)
        {
            bool isMoveCommand = queuedCommand.Command is MoveCommand;
            if (releasedEnoughMoves && isMoveCommand)
                break;

            readyToSend.Add(WithSolvedDuration(queuedCommand));
            commandsReleased++;

            if (isMoveCommand)
            {
                movesReleased++;
                moveQueue.Dequeue();
            }

            if (movesReleased >= movesToSend)
                releasedEnoughMoves = true;
        }

        queued = new Queue<QueuedCommand>(queued.Skip(commandsReleased));
    }

    /// <summary>
    /// Returns a solved move command with its <see cref="QueuedCommand.ExpectedDuration"/> set to its move's solved
    /// duration and, if <see cref="EncodeMoves"/>, its <c>MOVE</c> messages. Other commands are returned unchanged.
    /// </summary>
    /// <param name="queuedCommand">A command being released after its moves were solved.</param>
    /// <returns>The command with its expected duration and messages.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the move's messages can't be built, which validation when
    /// the stepper was added rules out.</exception>
    private QueuedCommand WithSolvedDuration(QueuedCommand queuedCommand)
    {
        if (!movesByCommand.Remove(queuedCommand, out Move? move) || move.Points.Count <= 0)
            return queuedCommand;
        QueuedCommand solved = queuedCommand with { ExpectedDuration = move.Points[^1].Time, PlannedSpeedFactor = SpeedFactor };
        if (!EncodeMoves || queuedCommand.InitialMachine is null)
            return solved;

        Result<IReadOnlyList<Communication.BoardMessage>> messages = MoveEncoder.Encode(move, queuedCommand.InitialMachine);
        if (messages.IsError)
            throw new InvalidOperationException($"Couldn't build the curves of '{queuedCommand.Command.Description}': {messages.Exception!.Message}", messages.Exception);
        return solved with { Messages = [.. messages.Value!] };
    }
}
