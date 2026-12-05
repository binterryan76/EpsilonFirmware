using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Faults;
using EpsilonCore.Motion;
using GenericHelpers;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace EpsilonCore.Engine;

/// <summary>
/// Plans every machine's commands on one dedicated thread: validates each command against
/// <see cref="Machine.LatestQueuedState"/>, solves moves and hands the planned commands to the <see cref="IoManager"/>
/// in batches. It owns every <see cref="MachinePlan"/>, so nothing it does needs a lock and solving moves never blocks
/// communication with the boards.
/// Other threads talk to it only through its inbox (<see cref="Post"/>).
/// </summary>
/// <param name="ioManager">Receives the planned commands.</param>
internal class Planner(IoManager ioManager)
{
    /// <summary>
    /// Once this many moves are waiting, half of them are solved and sent.
    /// </summary>
    private const int LOOK_AHEAD_COUNT = 20;

    private readonly BlockingCollection<PlannerMessage> inbox = [];
    private readonly Dictionary<uint, MachinePlan> plans = [];
    private Thread? thread;
    private bool stopping;

    /// <summary>
    /// Starts the planner's thread.
    /// </summary>
    public void Start()
    {
        thread = new Thread(Run)
        {
            // Don't keep the process alive when the application closes.
            IsBackground = true,
            Name = $"{nameof(EpsilonEngine)} planner",
        };
        thread.Start();
    }

    /// <summary>
    /// Stops the planner's thread after it handles the messages already posted, and waits up to
    /// <paramref name="timeoutMilliseconds"/> for it to finish.
    /// </summary>
    /// <param name="timeoutMilliseconds">How long to wait for the thread.</param>
    public void Stop(int timeoutMilliseconds)
    {
        Post(new StopPlannerMessage());
        thread?.Join(timeoutMilliseconds);
        inbox.CompleteAdding();
    }

    /// <summary>
    /// Adds a message to the planner's inbox. Safe to call from any thread. Ignored once the planner has stopped.
    /// </summary>
    /// <param name="message">The message.</param>
    public void Post(PlannerMessage message)
    {
        try
        {
            inbox.Add(message);
        }
        catch (InvalidOperationException)
        {
            // The planner has stopped.
        }
    }

    /// <summary>
    /// The planner's thread: handles messages, then plans one step of every machine that has something to plan.
    /// Blocks on the inbox while no machine can plan.
    /// </summary>
    private void Run()
    {
        while (!stopping)
        {
            bool canPlan = plans.Values.Any(plan => plan.CanPlan);
            if (!canPlan)
                HandleMessageSafely(inbox.Take());
            while (!stopping && inbox.TryTake(out PlannerMessage? message))
                HandleMessageSafely(message);

            if (stopping)
                break;

            foreach (MachinePlan plan in plans.Values)
            {
                try
                {
                    if (plan.CanPlan)
                        PlanNextCommand(plan);
                }
                catch (Exception ex)
                {
                    StopPlanning(plan, FaultType.InternalError, $"Internal error while planning: {ex.Message}");
                }

                PassOnCompletionWaiters(plan);
            }
        }
    }

    /// <summary>
    /// Handles one message from the inbox. If handling it throws, planning stops for the message's machine with
    /// <see cref="FaultType.InternalError"/> and the planner keeps serving the other machines.
    /// </summary>
    /// <param name="message">The message.</param>
    private void HandleMessageSafely(PlannerMessage message)
    {
        try
        {
            HandleMessage(message);
        }
        catch (Exception ex)
        {
            MachinePlan? plan = message switch
            {
                AddMachinePlanMessage m => plans.GetValueOrDefault(m.Io.Id),
                CommandsEnqueuedMessage m => plans.GetValueOrDefault(m.MachineId),
                ResetToMessage m => plans.GetValueOrDefault(m.MachineId),
                BarrierResolvedMessage m => plans.GetValueOrDefault(m.MachineId),
                ResumePlanningMessage m => plans.GetValueOrDefault(m.MachineId),
                WaitForCompletionMessage m => plans.GetValueOrDefault(m.MachineId),
                _ => null,
            };
            if (plan is not null)
                StopPlanning(plan, FaultType.InternalError, $"Internal error while planning: {ex.Message}");
            else
                Debug.WriteLine($"Internal error in the planner: {ex}");
        }
    }

    /// <summary>
    /// Handles one message from the inbox.
    /// </summary>
    /// <param name="message">The message.</param>
    private void HandleMessage(PlannerMessage message)
    {
        if (message is StopPlannerMessage)
        {
            stopping = true;
            return;
        }

        if (message is AddMachinePlanMessage addMachine)
        {
            plans[addMachine.Io.Id] = new MachinePlan(addMachine.Io);
            return;
        }

        uint machineId = message switch
        {
            CommandsEnqueuedMessage m => m.MachineId,
            ResetToMessage m => m.MachineId,
            BarrierResolvedMessage m => m.MachineId,
            ResumePlanningMessage m => m.MachineId,
            WaitForCompletionMessage m => m.MachineId,
            _ => throw new UnreachableException($"Unknown planner message {message.GetType().Name}."),
        };

        if (!plans.TryGetValue(machineId, out MachinePlan? plan))
        {
            if (message is WaitForCompletionMessage wait)
                wait.Completion.TrySetResult(new ArgumentException($"Machine {machineId} doesn't exist."));
            return;
        }

        switch (message)
        {
            case CommandsEnqueuedMessage enqueued:
                foreach (ICommand command in enqueued.Commands)
                    plan.Pending.Enqueue(command);
                break;

            case ResetToMessage reset:
                ResetTo(plan, reset);
                break;

            case BarrierResolvedMessage resolved:
                if (resolved.Generation == plan.Generation && ReferenceEquals(plan.PendingBarrier, resolved.Barrier))
                {
                    plan.PendingBarrier = null;
                    plan.Machine.LatestQueuedState = resolved.State;
                }
                break;

            case ResumePlanningMessage:
                plan.Halted = false;
                break;

            case WaitForCompletionMessage wait:
                plan.CompletionWaiters.Add(wait.Completion);
                break;
        }
    }

    /// <summary>
    /// Discards everything planned after the <see cref="IoManager"/> discarded the unresolved commands.
    /// After a pause, the discarded commands are planned again, in their original order, once the machine resumes.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="reset">The reset message.</param>
    private static void ResetTo(MachinePlan plan, ResetToMessage reset)
    {
        List<ICommand> commandsToRunAgain = [];
        if (reset.CommandsToRunAgain is not null)
        {
            commandsToRunAgain.AddRange(reset.CommandsToRunAgain);

            // Batches the I/O thread never accepted were discarded with everything else.
            foreach ((long batchId, IReadOnlyList<QueuedCommand> commands) in plan.HandedOff)
                if (batchId > reset.LastAcceptedBatchId)
                    commandsToRunAgain.AddRange(commands.Select(queuedCommand => queuedCommand.Command));

            commandsToRunAgain.AddRange(plan.Queued.Select(queuedCommand => queuedCommand.Command));
            commandsToRunAgain.AddRange(plan.Pending);
        }

        plan.Pending.Clear();
        plan.Queued.Clear();
        plan.MoveQueue.Clear();
        plan.HandedOff.Clear();
        plan.PendingBarrier = null;
        plan.Halted = false;
        plan.Generation = reset.Generation;
        plan.Machine.LatestQueuedState = reset.State;

        foreach (ICommand command in commandsToRunAgain)
            plan.Pending.Enqueue(command);

        FailCompletionWaiters(plan, "the machine was paused or stopped before every command ran");
    }

    /// <summary>
    /// Plans the next pending command. When either enough moves are queued, a command requires zero velocity, or there
    /// are no more commands to plan, the moves are solved and the commands handed to the <see cref="IoManager"/>.
    /// </summary>
    /// <param name="plan">The machine's plan. <see cref="MachinePlan.CanPlan"/> must be true.</param>
    private void PlanNextCommand(MachinePlan plan)
    {
        List<QueuedCommand> readyToSend = [];

        if (plan.Pending.Count <= 0)
        {
            SolveAndMarkAllAsReadyToSend(plan, readyToSend);
            HandOff(plan, readyToSend);
            return;
        }

        ICommand command = plan.Pending.Dequeue();
        MachineStatePredicted initialMachine = plan.Machine.LatestQueuedState;
        QueuedCommand queuedCommand = command.EnqueueCommandSpecific(initialMachine);

        // Warnings are logged and the command still runs. Unnecessary commands are logged and skipped.
        if (queuedCommand.ErrorLevel != ErrorLevel.Success)
            initialMachine.ResultMessageLogger.Log(Helper.GetFormattedDisplayMessage(queuedCommand));

        if (queuedCommand.ErrorLevel == ErrorLevel.Unnecessary)
            return;

        if (queuedCommand.ErrorLevel is not (ErrorLevel.Success or ErrorLevel.Warning))
        {
            // The commands before the invalid one still run: solve and send them, ending at zero velocity.
            // Then don't plan any more commands for this machine until the error is addressed.
            SolveAndMarkAllAsReadyToSend(plan, readyToSend);
            HandOff(plan, readyToSend);
            StopPlanning(plan, FaultType.CommandInvalid, queuedCommand.DisplayMessage);
            return;
        }

        Debug.Assert(queuedCommand.ResultantMachine is not null,
            "All success results require a non-null ResultantMachine property.");

        plan.Machine.LatestQueuedState = queuedCommand.ResultantMachine;
        plan.Machine.RaiseEvent(new CommandQueuedEvent(queuedCommand), plan.Machine.CurrentState);

        // Commands after a conditional command with an unpredictable result can't be planned until it resolves.
        if (command is IConditionalCommand { IsResultPredictable: false })
            plan.PendingBarrier = queuedCommand;

        // If a non-move command comes in and there is nothing before it then it is ready to send.
        if (plan.Queued.Count <= 0 && command is not MoveCommand)
        {
            readyToSend.Add(queuedCommand);
            HandOff(plan, readyToSend);
            return;
        }

        // Otherwise, it waits until the moves before it are solved.
        plan.Queued.Enqueue(queuedCommand);

        if (command is MoveCommand moveCommand)
        {
            Result<Move> move = moveCommand.GetMove(initialMachine);
            if (move.IsError)
            {
                initialMachine.ResultMessageLogger.Log(move.Exception.Message);

                // Go ahead and solve and send all the moves ahead of this command that did work, then stop planning.
                // The failed command isn't sent, so the machine it predicted is dropped too.
                plan.Queued = new Queue<QueuedCommand>(plan.Queued.Take(plan.Queued.Count - 1));
                plan.Machine.LatestQueuedState = initialMachine;
                if (ReferenceEquals(plan.PendingBarrier, queuedCommand))
                    plan.PendingBarrier = null;
                SolveAndMarkAllAsReadyToSend(plan, readyToSend);
                HandOff(plan, readyToSend);
                StopPlanning(plan, FaultType.CommandInvalid, move.Exception.Message);
                return;
            }
            plan.MoveQueue.Add(move.Value);
        }

        if (command.RequiresZeroVelocity || plan.Pending.Count <= 0)
        {
            // All moves can be solved and sent if the command requires zero velocity because solving moves will end
            // with zero velocity. Also if there are no more commands to plan then the moves can be solved and sent.
            SolveAndMarkAllAsReadyToSend(plan, readyToSend);
        }
        else if (plan.MoveQueue.Count > LOOK_AHEAD_COUNT)
        {
            // Enough moves have been queued to solve them. Only about half of them are sent because if more moves are
            // coming, the machine may not need to slow down, and solving moves always ends with zero velocity.
            // Roughly the first half will be accelerating and the second half decelerating.
            SolveAndMarkHalfAsReadyToSend(plan, readyToSend);
        }

        HandOff(plan, readyToSend);
    }

    /// <summary>
    /// Solves the <see cref="MachinePlan.MoveQueue"/> and moves all commands from <see cref="MachinePlan.Queued"/>
    /// to <paramref name="readyToSend"/>.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="readyToSend">Receives the commands that are ready to send.</param>
    private static void SolveAndMarkAllAsReadyToSend(MachinePlan plan, List<QueuedCommand> readyToSend)
    {
        MoveQueue moveQueue = plan.MoveQueue;
        moveQueue.SolveAllMoves(plan.Machine.LatestQueuedState.MotionSystem.Precisions);

        readyToSend.AddRange(plan.Queued);

        // Clear the move queue but keep the last move to remember velocities for the next batch of moves.
        Move? lastMove = moveQueue.Last;
        moveQueue.Clear();
        if (lastMove is not null)
            moveQueue.Add(lastMove);
        plan.Queued.Clear();
    }

    /// <summary>
    /// Solves the <see cref="MachinePlan.MoveQueue"/> and moves commands from <see cref="MachinePlan.Queued"/>
    /// to <paramref name="readyToSend"/> until half the move commands have been moved, then continues until another
    /// <see cref="MoveCommand"/> is encountered.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="readyToSend">Receives the commands that are ready to send.</param>
    private static void SolveAndMarkHalfAsReadyToSend(MachinePlan plan, List<QueuedCommand> readyToSend)
    {
        MoveQueue moveQueue = plan.MoveQueue;
        moveQueue.SolveAllMoves(plan.Machine.LatestQueuedState.MotionSystem.Precisions);

        int movesToSend = (moveQueue.Count / 2) - 1;
        int movesMarkedReadyToSend = 0;
        int commandsMarkedAsReadyToSend = 0;
        bool markedEnoughMoves = false;
        foreach (QueuedCommand queuedCommand in plan.Queued)
        {
            bool isMoveCommand = queuedCommand.Command is MoveCommand;
            if (markedEnoughMoves && isMoveCommand)
                break;

            readyToSend.Add(queuedCommand);
            commandsMarkedAsReadyToSend++;

            if (isMoveCommand)
            {
                movesMarkedReadyToSend++;
                moveQueue.Dequeue();
            }

            if (movesMarkedReadyToSend >= movesToSend)
                markedEnoughMoves = true;
        }

        plan.Queued = new Queue<QueuedCommand>(plan.Queued.Skip(commandsMarkedAsReadyToSend));
    }

    /// <summary>
    /// Hands planned commands to the <see cref="IoManager"/> as one batch, and forgets batches it has accepted.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="readyToSend">The commands, in order. Nothing is sent if empty.</param>
    private void HandOff(MachinePlan plan, List<QueuedCommand> readyToSend)
    {
        if (readyToSend.Count <= 0)
            return;

        long lastAccepted = plan.Io.LastAcceptedBatchId;
        plan.HandedOff.RemoveAll(batch => batch.BatchId <= lastAccepted);

        plan.LastBatchId++;
        plan.HandedOff.Add((plan.LastBatchId, readyToSend));
        ioManager.Post(new PlannedCommandsMessage(plan.Id, plan.LastBatchId, plan.Generation, readyToSend));
    }

    /// <summary>
    /// Stops planning the machine and tells the <see cref="IoManager"/>, which latches the fault.
    /// Commands waiting to be planned are discarded.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="faultType">The fault to latch.</param>
    /// <param name="message">What went wrong.</param>
    private void StopPlanning(MachinePlan plan, FaultType faultType, string message)
    {
        plan.Halted = true;
        plan.Pending.Clear();
        FailCompletionWaiters(plan, message);
        ioManager.Post(new PlanFailedMessage(plan.Id, plan.Generation, faultType, message));
    }

    /// <summary>
    /// Once every command enqueued before a <see cref="WaitForCompletionMessage"/> has been planned and handed off,
    /// passes the waiters to the <see cref="IoManager"/>, which completes them once the commands resolve.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    private void PassOnCompletionWaiters(MachinePlan plan)
    {
        if (plan.CompletionWaiters.Count <= 0 || !plan.IsIdle)
            return;

        foreach (TaskCompletionSource<Result> completion in plan.CompletionWaiters)
            ioManager.Post(new PlannerIdleMessage(plan.Id, plan.Generation, completion));
        plan.CompletionWaiters.Clear();
    }

    /// <summary>
    /// Completes every waiting <see cref="EpsilonEngine.WhenAllCommandsComplete"/> call of the machine with an error.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="reason">Why the commands won't all complete.</param>
    private static void FailCompletionWaiters(MachinePlan plan, string reason)
    {
        foreach (TaskCompletionSource<Result> completion in plan.CompletionWaiters)
            completion.TrySetResult(new InvalidOperationException($"Not every command completed: {reason}."));
        plan.CompletionWaiters.Clear();
    }
}
