using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Display;
using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Faults;
using EpsilonCore.Planning;
using EpsilonCore.Scripting;
using GenericHelpers;
using System.Collections.Immutable;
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
/// earliest run-dry time (<see cref="GetRunsDryAt"/>) first.</item>
/// <item>Spare: every other machine with something to plan, round-robin.</item>
/// </list>
/// Workers plan in chunks of <see cref="Constants.PLANNING_CHUNK_MILLISECONDS"/> and then hand the machine back, so a
/// newly urgent machine waits at most one chunk for a free worker.
/// Other threads talk to the planner only through its inbox (<see cref="Post"/>).
///
/// Pending commands are a call stack of frames (<see cref="MachinePlan.Frames"/>): the program at the bottom and one
/// frame per running script call. Planning takes commands from the top frame. A <see cref="RunScriptCommand"/> is a
/// barrier: once it resolves (everything before it has run), a frame is pushed and the script starts on a thread of its
/// own, enqueuing into its frame; when it has returned and its frame is planned, the frame is popped.
/// </summary>
/// <param name="ioManager">Receives the planned commands.</param>
/// <param name="workerCount">Number of worker threads, at least 1.</param>
/// <param name="scriptRunner">Returns the engine's script runner, or null if it has none.</param>
internal class Planner(IoManager ioManager, int workerCount, Func<IScriptRunner?> scriptRunner)
{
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
    /// no worker is free, otherwise until the earliest time a machine becomes urgent (its queued moves must be flushed,
    /// or it must be planned past the memory budget).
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
            if (!plan.IsHeld && CanPlan(plan) && (plan.Pending.Count > 0 || plan.Motion.Queued.Count > 0))
                deadline = Math.Min(deadline, GetRunsDryAt(plan, now) - Constants.PLANNING_HORIZON_SECONDS);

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
            ScriptReturnedMessage m => m.MachineId,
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
    /// earliest run-dry time, then spare-time planning round-robin, then run-time previews round-robin.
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
            .MinBy(plan => GetRunsDryAt(plan, now));
        if (urgent is not null)
            return urgent;

        MachinePlan? spare = withWork.MinBy(plan => plan.LastServed);
        if (spare is not null)
            return spare;

        return free.Where(plan => HasPreviewWork(plan, now)).MinBy(plan => plan.LastServed);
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
    /// True if the machine may be planned and has something to plan now: commands waiting to be planned (in spare time
    /// only while its unresolved data packets are under <see cref="Constants.PLAN_MEMORY_BUDGET_BYTES"/>), or queued
    /// moves that must be solved because the machine would otherwise have less than
    /// <see cref="Constants.PLANNING_HORIZON_SECONDS"/> planned. Queued moves wait for more moves while there is
    /// enough planned, so the machine doesn't slow to a stop between batches of commands.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="now">Host time.</param>
    /// <returns>True if a worker should plan the machine.</returns>
    private static bool HasPlanningWork(MachinePlan plan, double now)
    {
        if (!CanPlan(plan))
            return false;

        bool urgent = IsUrgent(plan, now);
        bool withinBudget = plan.Io.UnresolvedMessageBytes < Constants.PLAN_MEMORY_BUDGET_BYTES;
        return (plan.Pending.Count > 0 && (urgent || withinBudget)) || (plan.Motion.Queued.Count > 0 && urgent);
    }

    /// <summary>
    /// True if the machine's pending commands can't be planned for real now (for example behind a barrier, while
    /// paused or beyond the memory budget) and their run-time preview isn't finished, or if nothing is pending but the
    /// commands waiting for more moves have no up-to-date estimate.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="now">Host time.</param>
    /// <returns>True if a worker should preview the machine.</returns>
    private static bool HasPreviewWork(MachinePlan plan, double now)
    {
        if (HasPlanningWork(plan, now))
            return false;
        return plan.Pending.Count > 0 ? plan.Preview?.IsComplete != true : QueuedEstimateIsStale(plan);
    }

    /// <summary>
    /// True if the machine has less than <see cref="Constants.PLANNING_HORIZON_SECONDS"/> of commands planned.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="now">Host time.</param>
    /// <returns>True if planning the machine is urgent.</returns>
    private static bool IsUrgent(MachinePlan plan, double now) =>
        GetRunsDryAt(plan, now) - now < Constants.PLANNING_HORIZON_SECONDS;

    /// <summary>
    /// Returns when the machine runs out of planned commands: the sooner of <see cref="MachinePlan.PlannedUntil"/> and
    /// when the commands the <see cref="IoManager"/> holds run out (<see cref="Machine.IoRemainingSeconds"/>) followed
    /// by the batches it hasn't accepted yet. <see cref="MachinePlan.PlannedUntil"/> alone counts each conditional
    /// command at its estimate, so after one that finished sooner (a hotend already hot when a print waits for it) it
    /// is too late, and the moves held for more moves would be solved only after the boards ran dry.
    /// </summary>
    /// <param name="plan">The machine's plan, held by the caller or by no worker.</param>
    /// <param name="now">Host time.</param>
    /// <returns>Host time in seconds.</returns>
    private static double GetRunsDryAt(MachinePlan plan, double now)
    {
        long lastAccepted = plan.Io.LastAcceptedBatchId;
        double unaccepted = 0;
        foreach ((long batchId, IReadOnlyList<QueuedCommand> commands) in plan.HandedOff)
            if (batchId > lastAccepted)
                foreach (QueuedCommand queuedCommand in commands)
                    unaccepted += Math.Max(0, queuedCommand.RunTimeEstimate.Seconds);

        return Math.Min(plan.PlannedUntil, now + plan.Machine.IoRemainingSeconds + unaccepted);
    }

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
        PopReturnedFrames(plan);

        // Moves are solved at the speed factor of the moment; a change replans the rest through a ResetToMessage.
        plan.Motion.SpeedFactor = plan.Machine.LiveAdjustments.SpeedFactor;

        long start = Stopwatch.GetTimestamp();
        double now = HostClock.NowSeconds;
        bool startedUrgent = IsUrgent(plan, now);
        while (HasPlanningWork(plan, now))
        {
            PlanNextCommand(plan);
            PopReturnedFrames(plan);

            if (!plan.Mailbox.IsEmpty ||
                Stopwatch.GetElapsedTime(start).TotalMilliseconds >= Constants.PLANNING_CHUNK_MILLISECONDS)
                break;

            now = HostClock.NowSeconds;
            if (startedUrgent && !IsUrgent(plan, now))
                break;
        }

        // Preview the rest in whatever is left of the chunk, if it can't be planned for real now.
        TimeSpan left = TimeSpan.FromMilliseconds(Constants.PLANNING_CHUNK_MILLISECONDS) - Stopwatch.GetElapsedTime(start);
        bool canPreview = plan.Mailbox.IsEmpty && !HasPlanningWork(plan, HostClock.NowSeconds);
        AdvancePreview(plan, canPreview, left);

        PassOnCompletionWaiters(plan);
    }

    /// <summary>
    /// Applies a message to the machine's plan, on the worker holding it.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="message">The message.</param>
    private void HandleMachineMessage(MachinePlan plan, PlannerMessage message)
    {
        switch (message)
        {
            case CommandsEnqueuedMessage enqueued:
                // A cancelled script's frame is gone, and so are its later commands.
                if (plan.FindFrame(enqueued.FrameId) is not PlanFrame frame)
                    break;
                foreach (IUnboundCommand command in enqueued.Commands)
                    frame.Pending.Enqueue(command);
                // The preview only runs while the program's frame is the only one.
                if (plan.Frames.Count == 1)
                    plan.Preview?.Append(enqueued.Commands);
                break;

            case ScriptReturnedMessage returned:
                if (plan.FindFrame(returned.FrameId) is not PlanFrame returnedFrame)
                    break;
                // What a failed script enqueued before failing still runs: planning stops when its frame is popped.
                if (returned.Result.IsError)
                    returnedFrame.Failure = $"Script '{returnedFrame.Name}' ({returnedFrame.Source}) failed: {returned.Result.Exception.Message}";
                returnedFrame.Returned = true;
                break;

            case ResetToMessage reset:
                ResetTo(plan, reset);
                break;

            case BarrierResolvedMessage resolved:
                if (resolved.Generation == plan.Generation && ReferenceEquals(plan.PendingBarrier, resolved.Barrier))
                {
                    plan.PendingBarrier = null;
                    plan.Motion.Reset(resolved.State);
                    plan.Machine.LatestQueuedState = resolved.State;

                    // Nothing after the barrier is planned, so the machine runs dry now: it becomes urgent.
                    plan.PlannedUntil = HostClock.NowSeconds;

                    // Everything before a script call has run: start the script in a frame of its own.
                    if (resolved.Barrier.Command is RunScriptCommand call)
                        StartScript(plan, call, resolved.State);
                }
                break;

            case ResumePlanningMessage:
                plan.Halted = false;
                break;

            case WaitForCompletionMessage wait:
                plan.CompletionWaiters.Add((wait.Completion, wait.FrameId));
                break;
        }
    }

    /// <summary>
    /// Discards everything planned after the <see cref="IoManager"/> discarded the unresolved commands.
    /// After a pause, the discarded commands are planned again, in their original order, once the machine resumes.
    /// After a speed factor change, the unfrozen commands are planned again at once, at the new speed factor.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="reset">The reset message.</param>
    private static void ResetTo(MachinePlan plan, ResetToMessage reset)
    {
        // Commands already bound run again as they were bound: they were bound from the machine before them, which
        // planning them again recreates.
        List<IUnboundCommand> commandsToRunAgain = [];
        if (reset.CommandsToRunAgain is not null)
        {
            commandsToRunAgain.AddRange(reset.CommandsToRunAgain.AsUnbound());

            // Batches the I/O thread never accepted were discarded with everything else.
            foreach ((long batchId, IReadOnlyList<QueuedCommand> commands) in plan.HandedOff)
                if (batchId > reset.LastAcceptedBatchId)
                    commandsToRunAgain.AddRange(commands.Select(queuedCommand => queuedCommand.Command.AsUnbound()));

            // They were planned from the top frame (or a frame above it since popped), so they come before what is
            // left of it; the frames below keep their commands.
            commandsToRunAgain.AddRange(plan.Motion.Queued.Select(queuedCommand => queuedCommand.Command.AsUnbound()));
            commandsToRunAgain.AddRange(plan.Pending);
        }
        else
        {
            // Everything is discarded: a fault or an emergency stop cancels every script.
            CancelScripts(plan);
        }

        // Slices are made again from the commands. The boards return their virtual clocks to full speed whenever they
        // discard their queues, so an old restore is never needed again. A replan that slowed the frozen moves needs a
        // new one before the replanned moves.
        commandsToRunAgain.RemoveAll(command => command is BoundCommand { Command: RestoreTimeScaleCommand or TrajectorySlice });
        if (reset.RestoreTimeScale)
            commandsToRunAgain.Insert(0, new RestoreTimeScaleCommand().AsUnbound());

        plan.Pending.Clear();
        if (reset.IsReplan)
            plan.Motion.ContinueAfter(reset.ContinueAfter, reset.State);
        else
            plan.Motion.Reset(reset.State);
        // Script calls aren't estimated here: their commands are planned, and estimated, when they run.
        plan.Estimator = new RunTimeEstimator(plan.Machine.Measured.GetTemp) { EstimateScripts = false };
        DiscardPreview(plan);
        plan.QueuedEstimate = (0, null, 0);
        plan.HandedOff.Clear();
        plan.PlannedUntil = HostClock.NowSeconds;
        plan.PendingBarrier = reset.Barrier;
        if (!reset.IsReplan)
            plan.Halted = false;
        plan.Generation = reset.Generation;
        plan.Machine.LatestQueuedState = reset.State;

        foreach (IUnboundCommand command in commandsToRunAgain)
            plan.Pending.Enqueue(command);

        if (!reset.IsReplan)
            FailCompletionWaiters(plan, "the machine was paused or stopped before every command ran");
    }

    /// <summary>
    /// Binds and plans the next pending command with the machine's <see cref="MotionPlanner"/> and hands off whatever it
    /// released. With no command pending, every queued command is solved and handed off (the caller only does this once
    /// the machine is running low).
    /// </summary>
    /// <param name="plan">The machine's plan, which must have planning work (<see cref="HasPlanningWork"/>).</param>
    private void PlanNextCommand(MachinePlan plan)
    {
        if (plan.Pending.Count <= 0)
        {
            HandOff(plan, plan.Motion.Flush());
            return;
        }

        IUnboundCommand command = plan.Pending.Dequeue();
        TakeFromPreview(plan);

        IResultMessageLogger logger = plan.Motion.State.ResultMessageLogger;
        foreach (PlanStep step in plan.Motion.Plan(command))
        {
            QueuedCommand queuedCommand = step.QueuedCommand;

            // Warnings are logged and the command still runs. Unnecessary commands are logged and skipped.
            if (queuedCommand.ErrorLevel != ErrorLevel.Success)
                logger.Log(Helper.GetFormattedDisplayMessage(queuedCommand));

            if (step.Kind == PlanStepKind.Skipped)
                continue;

            if (step.Kind == PlanStepKind.Invalid)
            {
                // A move that couldn't be built has a valid command but an error of its own.
                if (queuedCommand.ErrorLevel is ErrorLevel.Success or ErrorLevel.Warning)
                    logger.Log(step.Error ?? "");

                // The commands before the invalid one still run, ending at zero velocity. Then don't plan any more
                // commands for this machine until the error is addressed.
                plan.Machine.LatestQueuedState = plan.Motion.State;
                HandOff(plan, step.ReadyToSend);
                StopPlanning(plan, FaultType.CommandInvalid, step.Error ?? queuedCommand.DisplayMessage);
                return;
            }

            plan.Machine.LatestQueuedState = plan.Motion.State;
            plan.Machine.RaiseEvent(new CommandQueuedEvent(queuedCommand), plan.Machine.CurrentState);

            // Commands after a conditional command with an unpredictable result, or a script call, can't be planned
            // until it resolves. Binding puts a barrier last, so nothing after it was planned.
            if (IsBarrier(queuedCommand.Command))
                plan.PendingBarrier = queuedCommand;

            HandOff(plan, step.ReadyToSend);
        }
    }

    /// <summary>
    /// Records that a pending command was taken for real planning, so its previewed estimate stops counting.
    /// If the preview hasn't reached that command yet it is no use, and is discarded.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    private static void TakeFromPreview(MachinePlan plan)
    {
        if (plan.Preview is null)
            return;

        if (plan.PreviewTaken >= plan.Preview.PreviewedCount)
        {
            DiscardPreview(plan);
            return;
        }

        plan.PreviewRemainingSeconds -= plan.Preview.GetSeconds(plan.PreviewTaken);
        plan.PreviewTaken++;
    }

    /// <summary>
    /// Forgets the machine's run-time preview.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    private static void DiscardPreview(MachinePlan plan)
    {
        plan.Preview = null;
        plan.PreviewTaken = 0;
        plan.PreviewRemainingSeconds = 0;
    }

    /// <summary>
    /// Previews the run time of the pending commands for up to <paramref name="budget"/>, starting a preview if there
    /// is none, then publishes the machine's planned run time.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="canPreview">False while the pending commands are being planned for real; then only the current
    /// estimate is published.</param>
    /// <param name="budget">How long to work.</param>
    private static void AdvancePreview(MachinePlan plan, bool canPreview, TimeSpan budget)
    {
        // A script's commands aren't known until it enqueues them, so nothing is previewed while one runs.
        if (plan.Frames.Count > 1)
        {
            DiscardPreview(plan);
            plan.Machine.PublishPlannerRunTime(0, isComplete: false);
            return;
        }

        if (plan.Pending.Count <= 0)
        {
            DiscardPreview(plan);
            bool isComplete = UpdateQueuedEstimate(plan, canPreview);
            plan.Machine.PublishPlannerRunTime(plan.QueuedEstimate.Seconds, isComplete);
            return;
        }

        if (plan.Preview is null && !canPreview)
        {
            plan.Machine.PublishPlannerRunTime(0, isComplete: false);
            return;
        }

        if (plan.Preview is null)
        {
            RunTimePreview preview = new(
                plan.Motion.State, plan.Pending, plan.Machine.Measured.GetTemp, plan.Machine.LiveAdjustments.SpeedFactor);
            plan.Preview = preview;
            plan.PreviewTaken = 0;
            plan.PreviewRemainingSeconds = 0;
            preview.CommandEstimated += (position, seconds) =>
            {
                if (ReferenceEquals(plan.Preview, preview) && position >= plan.PreviewTaken)
                    plan.PreviewRemainingSeconds += seconds;
            };
        }

        if (canPreview && budget > TimeSpan.Zero)
            plan.Preview!.Advance(budget);

        plan.Machine.PublishPlannerRunTime(Math.Max(0, plan.PreviewRemainingSeconds), plan.Preview!.IsComplete);
    }

    /// <summary>
    /// Estimates the commands waiting in the machine's <see cref="MotionPlanner"/> for more moves (they are only
    /// solved once the machine runs low, so their durations aren't known yet). Recomputed only when they change.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="canPreview">False if there is no time to compute the estimate now.</param>
    /// <returns>True if the estimate is up to date.</returns>
    private static bool UpdateQueuedEstimate(MachinePlan plan, bool canPreview)
    {
        IReadOnlyCollection<QueuedCommand> queued = plan.Motion.Queued;
        QueuedCommand? front = queued.FirstOrDefault();
        if (queued.Count <= 0)
        {
            plan.QueuedEstimate = (0, null, 0);
            return true;
        }

        if (ReferenceEquals(plan.QueuedEstimate.Front, front) && plan.QueuedEstimate.Count == queued.Count)
            return true;
        if (!canPreview || front!.InitialMachine is null)
            return false;

        Result<UnitsNet.Duration> estimate = RunTimePreview.Estimate(
            front.InitialMachine,
            queued.Select(queuedCommand => queuedCommand.Command),
            plan.Machine.Measured.GetTemp,
            plan.Motion.SpeedFactor);
        plan.QueuedEstimate = (estimate.IsSuccess ? estimate.Value.Seconds : 0, front, queued.Count);
        return true;
    }

    /// <summary>
    /// True if the commands waiting in the machine's <see cref="MotionPlanner"/> have no up-to-date estimate.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <returns>True if <see cref="UpdateQueuedEstimate"/> would compute a new estimate.</returns>
    private static bool QueuedEstimateIsStale(MachinePlan plan)
    {
        IReadOnlyCollection<QueuedCommand> queued = plan.Motion.Queued;
        return queued.Count != plan.QueuedEstimate.Count || !ReferenceEquals(queued.FirstOrDefault(), plan.QueuedEstimate.Front);
    }

    /// <summary>
    /// Hands planned commands to the <see cref="IoManager"/> as one batch, forgets batches it has accepted, estimates
    /// each command's run time and moves <see cref="MachinePlan.PlannedUntil"/> forward by it.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="released">The commands, in order. Nothing is sent if empty.</param>
    private void HandOff(MachinePlan plan, IReadOnlyList<QueuedCommand> released)
    {
        if (released.Count <= 0)
            return;

        List<QueuedCommand> readyToSend = [.. released.Select(plan.Estimator.Estimate)];

        // The encoder (which places commands in the stream of slices) and estimating copy commands, and the I/O thread
        // reports a resolved barrier by the copy it holds: find it by its command.
        for (int i = 0; i < released.Count; i++)
            if (plan.PendingBarrier is not null && ReferenceEquals(released[i].Command, plan.PendingBarrier.Command))
                plan.PendingBarrier = readyToSend[i];

        long lastAccepted = plan.Io.LastAcceptedBatchId;
        plan.HandedOff.RemoveAll(batch => batch.BatchId <= lastAccepted);

        double now = HostClock.NowSeconds;
        foreach (QueuedCommand queuedCommand in readyToSend)
            plan.PlannedUntil = Math.Max(plan.PlannedUntil, now) + Math.Max(0, queuedCommand.RunTimeEstimate.Seconds);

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
        CancelScripts(plan);
        plan.Pending.Clear();
        DiscardPreview(plan);
        plan.Machine.PublishPlannerRunTime(0, isComplete: true);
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
        if (plan.CompletionWaiters.Count <= 0)
            return;

        plan.CompletionWaiters.RemoveAll(waiter =>
        {
            if (waiter.FrameId != 0 && plan.FindFrame(waiter.FrameId) is null)
            {
                waiter.Completion.TrySetResult(new InvalidOperationException("Not every command completed: the script was cancelled."));
                return true;
            }
            if (!plan.IsFrameIdle(waiter.FrameId))
                return false;
            ioManager.Post(new PlannerIdleMessage(plan.Id, plan.Generation, waiter.Completion, waiter.FrameId));
            return true;
        });
    }

    /// <summary>
    /// Completes every waiting <see cref="EpsilonEngine.WhenAllCommandsComplete"/> call of the machine with an error.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="reason">Why the commands won't all complete.</param>
    private static void FailCompletionWaiters(MachinePlan plan, string reason)
    {
        foreach ((TaskCompletionSource<Result> completion, _) in plan.CompletionWaiters)
            completion.TrySetResult(new InvalidOperationException($"Not every command completed: {reason}."));
        plan.CompletionWaiters.Clear();
    }

    /// <summary>
    /// True for a command nothing after it may be planned past until it resolves (see
    /// <see cref="MotionPlanner.IsBarrier"/>).
    /// </summary>
    /// <param name="command">The command.</param>
    /// <returns>True if it is a barrier.</returns>
    public static bool IsBarrier(ICommand command) => MotionPlanner.IsBarrier(command);

    /// <summary>
    /// Starts a called script once everything before its call has run: pushes a frame for it and runs it on a thread
    /// of its own through the engine's <see cref="IScriptRunner"/>, or, for a G-code script, puts its commands into the
    /// frame (called from the call) and returns it at once. Stops planning with
    /// <see cref="FaultType.ScriptFailed"/> if the script isn't registered, its arguments don't fit, the call is
    /// deeper than <see cref="Constants.MAX_SCRIPT_CALL_DEPTH"/> or a C# script has no runner.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    /// <param name="call">The call.</param>
    /// <param name="state">The machine after everything before the call.</param>
    private void StartScript(MachinePlan plan, RunScriptCommand call, MachineStatePredicted state)
    {
        string where = call.Source is null ? "" : $" ({call.Source})";
        Result<(ScriptDefinition Definition, ScriptArguments Arguments)> bound = call.Bind(state);
        if (bound.IsError)
        {
            StopPlanning(plan, FaultType.ScriptFailed, $"Couldn't call script '{call.Name}'{where}: {bound.Exception.Message}");
            return;
        }
        if (plan.Frames.Count - 1 >= Constants.MAX_SCRIPT_CALL_DEPTH)
        {
            StopPlanning(plan, FaultType.ScriptFailed,
                $"Couldn't call script '{call.Name}'{where}: scripts may only be called {Constants.MAX_SCRIPT_CALL_DEPTH} deep");
            return;
        }
        (ScriptDefinition definition, ScriptArguments arguments) = bound.Value;
        IScriptRunner? runner = scriptRunner();
        if (!definition.IsGCode && runner is null)
        {
            StopPlanning(plan, FaultType.ScriptFailed, $"Couldn't call script '{call.Name}'{where}: the engine has no script runner");
            return;
        }

        CommandSource source = new(CommandSourceKind.Script, definition.Path ?? definition.Name, null, call.Source);
        CancellationTokenSource cancellation = new();
        PlanFrame frame = new(plan.NextFrameId++, definition.Name, source, cancellation);
        plan.Frames.Add(frame);
        DiscardPreview(plan);

        uint machineId = plan.Id;
        if (definition.GCodeCommands is ImmutableArray<IUnboundCommand> gcode)
        {
            // A G-code script was translated when it was registered: its commands go into the frame, called from the
            // call, and it returns at once. The messages arrive in order, as a C# script's would.
            CommandSource caller = call.Source ?? source;
            Post(new CommandsEnqueuedMessage(machineId, [.. gcode.Select(command => command.WithCaller(caller))], frame.Id));
            Post(new ScriptReturnedMessage(machineId, frame.Id, Result.Success));
            return;
        }

        CancellationToken token = cancellation.Token;
        ScriptCall scriptCall = new(machineId, state, definition, arguments, source,
            commands =>
            {
                Post(new CommandsEnqueuedMessage(machineId, commands, frame.Id));
                return Result.Success;
            },
            () =>
            {
                TaskCompletionSource<Result> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Post(new WaitForCompletionMessage(machineId, completion, frame.Id));
                return completion.Task;
            },
            token);

        // Scripts may block (waiting for their commands, sending immediate commands), so each runs on its own thread.
        Thread thread = new(() =>
        {
            Result result;
            try
            {
                result = runner!.Run(scriptCall);
            }
            catch (Exception ex)
            {
                result = ex;
            }
            if (!token.IsCancellationRequested)
                Post(new ScriptReturnedMessage(machineId, frame.Id, result));
        })
        {
            IsBackground = true,
            Name = $"Script '{definition.Name}'",
        };
        thread.Start();
    }

    /// <summary>
    /// Pops script frames from the top of the call stack whose script has returned and whose commands are all planned,
    /// so the frame below carries on. A frame whose last command is a script call that hasn't started stays, so the
    /// call is counted toward the depth limit. A failed script's frame stops planning with
    /// <see cref="FaultType.ScriptFailed"/> when it is popped.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    private void PopReturnedFrames(MachinePlan plan)
    {
        while (plan.Frames.Count > 1 && !plan.CallPending && plan.Frames[^1] is { Returned: true, Pending.Count: <= 0 } frame)
        {
            plan.Frames.RemoveAt(plan.Frames.Count - 1);
            if (frame.Failure is string failure)
            {
                StopPlanning(plan, FaultType.ScriptFailed, failure);
                return;
            }
        }
    }

    /// <summary>
    /// Cancels every running script and discards their frames and commands, leaving only the program's frame.
    /// </summary>
    /// <param name="plan">The machine's plan.</param>
    private static void CancelScripts(MachinePlan plan)
    {
        while (plan.Frames.Count > 1)
        {
            PlanFrame frame = plan.Frames[^1];
            plan.Frames.RemoveAt(plan.Frames.Count - 1);
            // Not disposed: the script may still hand its token to whatever it waits on.
            frame.Cancellation?.Cancel();
        }
    }
}
