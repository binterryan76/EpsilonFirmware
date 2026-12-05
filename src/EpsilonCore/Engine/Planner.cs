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
/// Plans every machine's commands: validates each command against <see cref="Machine.LatestQueuedState"/>, solves
/// moves and hands the planned commands to the <see cref="IoManager"/> in batches.
/// A scheduler thread owns the inbox and decides which machine to plan next; a pool of worker threads does the
/// planning. A worker holds one machine at a time (planning is sequential per machine) and no two workers hold the
/// same machine, so a <see cref="MachinePlan"/> never needs a lock and solving moves never blocks communication.
///
/// Priorities, in order:
/// <list type="number">
/// <item>Machines with messages waiting in their <see cref="MachinePlan.Mailbox"/> (resets, new commands, waiters).</item>
/// <item>Urgent: machines with less than <see cref="Constants.PLANNING_HORIZON_SECONDS"/> of commands planned,
/// earliest run-dry time (<see cref="MachinePlan.PlannedUntil"/>) first.</item>
/// <item>Spare: every other machine with something to plan, round-robin.</item>
/// </list>
/// Workers plan in chunks of <see cref="Constants.PLANNING_CHUNK_MILLISECONDS"/> and then hand the machine back, so a
/// newly urgent machine waits at most one chunk for a free worker.
/// Other threads talk to the planner only through its inbox (<see cref="Post"/>).
/// </summary>
/// <param name="ioManager">Receives the planned commands.</param>
/// <param name="workerCount">Number of worker threads, at least 1.</param>
internal class Planner(IoManager ioManager, int workerCount)
{
    /// <summary>
    /// Once this many moves are waiting, half of them are solved and sent.
    /// </summary>
    private const int LOOK_AHEAD_COUNT = 20;

    /// <summary>
    /// The longest the scheduler waits without a message or a deadline.
    /// </summary>
    private const int MAX_SCHEDULER_WAIT_MILLISECONDS = 1000;

    private readonly BlockingCollection<PlannerMessage> inbox = [];
    private readonly BlockingCollection<MachinePlan> work = [];
    private readonly Dictionary<uint, MachinePlan> plans = [];
    private readonly List<Thread> workers = [];
    private Thread? scheduler;
    private bool stopping;
    private int freeWorkers;
    private long serveCount;

    /// <summary>
    /// Starts the scheduler thread and the worker threads.
    /// </summary>
    public void Start()
    {
        int count = Math.Max(1, workerCount);
        freeWorkers = count;

        scheduler = new Thread(RunScheduler)
        {
            // Don't keep the process alive when the application closes.
            IsBackground = true,
            Name = $"{nameof(EpsilonEngine)} planner scheduler",
            Priority = ThreadPriority.AboveNormal,
        };

        for (int i = 0; i < count; i++)
            workers.Add(new Thread(RunWorker)
            {
                IsBackground = true,
                Name = $"{nameof(EpsilonEngine)} planner worker {i + 1}",
            });

        scheduler.Start();
        foreach (Thread worker in workers)
            worker.Start();
    }

    /// <summary>
    /// Stops the planner after the scheduler handles the messages already posted, and waits up to
    /// <paramref name="timeoutMilliseconds"/> for each thread to finish.
    /// </summary>
    /// <param name="timeoutMilliseconds">How long to wait for each thread.</param>
    public void Stop(int timeoutMilliseconds)
    {
        Post(new StopPlannerMessage());
        scheduler?.Join(timeoutMilliseconds);
        foreach (Thread worker in workers)
            worker.Join(timeoutMilliseconds);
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
    /// The scheduler thread: waits for a message or the next flush deadline, handles messages, then gives free
    /// workers the highest priority machines. When it stops, the workers stop after their current machine.
    /// </summary>
    private void RunScheduler()
    {
        while (!stopping)
        {
            try
            {
                if (inbox.TryTake(out PlannerMessage? message, GetSchedulerWaitMilliseconds()))
                {
                    HandleSchedulerMessage(message);
                    while (!stopping && inbox.TryTake(out message))
                        HandleSchedulerMessage(message);
                }

                if (!stopping)
                    Dispatch(HostClock.NowSeconds);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Internal error in the planner scheduler: {ex}");
            }
        }

        work.CompleteAdding();
    }

    /// <summary>
    /// Returns how long the scheduler can wait: forever (capped at <see cref="MAX_SCHEDULER_WAIT_MILLISECONDS"/>) if
    /// no worker is free, otherwise until the earliest time a machine's queued moves must be flushed.
    /// Everything else (new commands, finished workers) arrives as a message.
    /// </summary>
    /// <returns>Milliseconds to wait, at least zero.</returns>
    private int GetSchedulerWaitMilliseconds()
    {
        if (freeWorkers <= 0)
            return MAX_SCHEDULER_WAIT_MILLISECONDS;

        double now = HostClock.NowSeconds;
        double deadline = now + (MAX_SCHEDULER_WAIT_MILLISECONDS / 1000.0);
        foreach (MachinePlan plan in plans.Values)
            if (!plan.IsHeld && CanPlan(plan) && plan.Pending.Count <= 0 && plan.Queued.Count > 0)
                deadline = Math.Min(deadline, plan.PlannedUntil - Constants.PLANNING_HORIZON_SECONDS);

        return (int)Math.Clamp(Math.Ceiling((deadline - now) * 1000.0), 0, MAX_SCHEDULER_WAIT_MILLISECONDS);
    }

    /// <summary>
    /// Handles one message on the scheduler thread. Messages for a machine go to its
    /// <see cref="MachinePlan.Mailbox"/> and are applied by the worker that next holds it.
    /// </summary>
    /// <param name="message">The message.</param>
    private void HandleSchedulerMessage(PlannerMessage message)
    {
        switch (message)
        {
            case StopPlannerMessage:
                stopping = true;
                return;

            case AddMachinePlanMessage addMachine:
                plans[addMachine.Io.Id] = new MachinePlan(addMachine.Io);
                return;

            case WorkerDoneMessage done:
                done.Plan.IsHeld = false;
                freeWorkers++;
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

        if (plans.TryGetValue(machineId, out MachinePlan? plan))
            plan.Mailbox.Enqueue(message);
        else if (message is WaitForCompletionMessage wait)
            wait.Completion.TrySetResult(new ArgumentException($"Machine {machineId} doesn't exist."));
    }

    /// <summary>
    /// Gives each free worker the highest priority machine that no worker holds.
    /// </summary>
    /// <param name="now">Host time.</param>
    private void Dispatch(double now)
    {
        while (freeWorkers > 0)
        {
            MachinePlan? next = PickNext(now);
            if (next is null)
                return;

            next.IsHeld = true;
            next.LastServed = ++serveCount;
            freeWorkers--;
            work.Add(next);
        }
    }

    /// <summary>
    /// Picks the highest priority machine that no worker holds: machines with messages first, then urgent machines by
    /// earliest run-dry time, then spare-time planning round-robin.
    /// Reading a machine no worker holds is safe because its last worker handed it back through the inbox.
    /// </summary>
    /// <param name="now">Host time.</param>
    /// <returns>The machine to plan, or null if none has anything to do.</returns>
    private MachinePlan? PickNext(double now)
    {
        List<MachinePlan> free = [.. plans.Values.Where(plan => !plan.IsHeld)];

        MachinePlan? withMessages = free
            .Where(plan => !plan.Mailbox.IsEmpty)
            .MinBy(plan => plan.LastServed);
        if (withMessages is not null)
            return withMessages;

        List<MachinePlan> withWork = [.. free.Where(plan => HasPlanningWork(plan, now))];

        MachinePlan? urgent = withWork
            .Where(plan => IsUrgent(plan, now))
            .MinBy(plan => plan.PlannedUntil);
        if (urgent is not null)
            return urgent;

        return withWork.MinBy(plan => plan.LastServed);
    }

    /// <summary>
    /// True if nothing prevents planning the machine: it isn't halted, the <see cref="IoManager"/> allows planning and
    /// no barrier is waiting to resolve.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <returns>True if the machine may be planned.</returns>
    private static bool CanPlan(MachinePlan plan) =>
        !plan.Halted && plan.Io.AllowsPlanning && plan.PendingBarrier is null;

    /// <summary>
    /// True if the machine may be planned and has something to plan now: commands waiting to be planned, or queued
    /// moves that must be solved because the machine would otherwise have less than
    /// <see cref="Constants.PLANNING_HORIZON_SECONDS"/> planned. Queued moves wait for more moves while there is
    /// enough planned, so the machine doesn't slow to a stop between batches of commands.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="now">Host time.</param>
    /// <returns>True if a worker should plan the machine.</returns>
    private static bool HasPlanningWork(MachinePlan plan, double now) =>
        CanPlan(plan) && (plan.Pending.Count > 0 || (plan.Queued.Count > 0 && IsUrgent(plan, now)));

    /// <summary>
    /// True if the machine has less than <see cref="Constants.PLANNING_HORIZON_SECONDS"/> of commands planned.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="now">Host time.</param>
    /// <returns>True if planning the machine is urgent.</returns>
    private static bool IsUrgent(MachinePlan plan, double now) =>
        plan.PlannedUntil - now < Constants.PLANNING_HORIZON_SECONDS;

    /// <summary>
    /// A worker thread: plans each machine the scheduler gives it, then hands it back.
    /// An exception while planning a machine stops planning that machine with <see cref="FaultType.InternalError"/>.
    /// </summary>
    private void RunWorker()
    {
        foreach (MachinePlan plan in work.GetConsumingEnumerable())
        {
            try
            {
                Serve(plan);
            }
            catch (Exception ex)
            {
                StopPlanning(plan, FaultType.InternalError, $"Internal error while planning: {ex.Message}");
            }
            finally
            {
                Post(new WorkerDoneMessage(plan));
            }
        }
    }

    /// <summary>
    /// Applies the machine's waiting messages, then plans it for up to <see cref="Constants.PLANNING_CHUNK_MILLISECONDS"/>.
    /// Stops early if new messages arrive or if the machine stops being urgent, so the scheduler can prioritize again.
    /// </summary>
    /// <param name="plan">The machine's plan, held by this worker.</param>
    private void Serve(MachinePlan plan)
    {
        while (plan.Mailbox.TryDequeue(out PlannerMessage? message))
            HandleMachineMessage(plan, message);

        long start = Stopwatch.GetTimestamp();
        double now = HostClock.NowSeconds;
        bool startedUrgent = IsUrgent(plan, now);
        while (HasPlanningWork(plan, now))
        {
            PlanNextCommand(plan);

            if (!plan.Mailbox.IsEmpty ||
                Stopwatch.GetElapsedTime(start).TotalMilliseconds >= Constants.PLANNING_CHUNK_MILLISECONDS)
                break;

            now = HostClock.NowSeconds;
            if (startedUrgent && !IsUrgent(plan, now))
                break;
        }

        PassOnCompletionWaiters(plan);
    }

    /// <summary>
    /// Applies a message to the machine's plan, on the worker holding it.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="message">The message.</param>
    private static void HandleMachineMessage(MachinePlan plan, PlannerMessage message)
    {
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

                    // Nothing after the barrier is planned, so the machine runs dry now: it becomes urgent.
                    plan.PlannedUntil = HostClock.NowSeconds;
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
        plan.MovesByCommand.Clear();
        plan.HandedOff.Clear();
        plan.PlannedUntil = HostClock.NowSeconds;
        plan.PendingBarrier = null;
        plan.Halted = false;
        plan.Generation = reset.Generation;
        plan.Machine.LatestQueuedState = reset.State;

        foreach (ICommand command in commandsToRunAgain)
            plan.Pending.Enqueue(command);

        FailCompletionWaiters(plan, "the machine was paused or stopped before every command ran");
    }

    /// <summary>
    /// Plans the next pending command. When either enough moves are queued or a command requires zero velocity, the
    /// moves are solved and the commands handed to the <see cref="IoManager"/>. With no command pending, every queued
    /// command is solved and handed off (the caller only does this once the machine is running low).
    /// </summary>
    /// <param name="plan">The machine's plan, which must have planning work (<see cref="HasPlanningWork"/>).</param>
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
            plan.MovesByCommand[queuedCommand] = move.Value;
        }

        if (command.RequiresZeroVelocity)
        {
            // All moves can be solved and sent if the command requires zero velocity because solving moves will end
            // with zero velocity.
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

        readyToSend.AddRange(plan.Queued.Select(queuedCommand => WithSolvedDuration(plan, queuedCommand)));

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

            readyToSend.Add(WithSolvedDuration(plan, queuedCommand));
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
    /// Returns a solved move command with its <see cref="QueuedCommand.ExpectedDuration"/> set to its move's solved
    /// duration, which is only known after solving. Other commands are returned unchanged.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="queuedCommand">A command leaving <see cref="MachinePlan.Queued"/> after its moves were solved.</param>
    /// <returns>The command with its expected duration.</returns>
    private static QueuedCommand WithSolvedDuration(MachinePlan plan, QueuedCommand queuedCommand)
    {
        if (!plan.MovesByCommand.Remove(queuedCommand, out Move? move) || move.Points.Count <= 0)
            return queuedCommand;
        return queuedCommand with { ExpectedDuration = move.Points[^1].Time };
    }

    /// <summary>
    /// Hands planned commands to the <see cref="IoManager"/> as one batch, forgets batches it has accepted, and moves
    /// <see cref="MachinePlan.PlannedUntil"/> forward by the commands' expected durations.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="readyToSend">The commands, in order. Nothing is sent if empty.</param>
    private void HandOff(MachinePlan plan, List<QueuedCommand> readyToSend)
    {
        if (readyToSend.Count <= 0)
            return;

        long lastAccepted = plan.Io.LastAcceptedBatchId;
        plan.HandedOff.RemoveAll(batch => batch.BatchId <= lastAccepted);

        double now = HostClock.NowSeconds;
        foreach (QueuedCommand queuedCommand in readyToSend)
            plan.PlannedUntil = Math.Max(plan.PlannedUntil, now) + Math.Max(0, queuedCommand.ExpectedDuration.Seconds);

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
