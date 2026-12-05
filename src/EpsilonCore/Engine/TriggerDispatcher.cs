using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Triggers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace EpsilonCore.Engine;

/// <summary>
/// Runs <see cref="Trigger"/>s on a dedicated background thread. Machines' events are queued here by the threads that
/// raise them and processed in order, so conditions and effects never run on a receive thread, on the main loop or
/// while a machine queue's lock is held. Timer triggers tick on the same thread.
///
/// Backpressure: events are never dropped, except that pending events with a
/// <see cref="MachineEvent.CoalesceKey"/> are coalesced (only the latest is kept), and a timer tick that is late is
/// run once rather than once for every missed period.
/// </summary>
internal class TriggerDispatcher
{
    /// <summary>
    /// The longest the trigger thread sleeps when no timer is due, so new timer triggers start promptly.
    /// </summary>
    private const int MAX_WAIT_MILLISECONDS = 100;

    [ThreadStatic]
    private static bool isTriggerThread;

    private readonly Lock syncRoot = new();
    private readonly Queue<Job> jobs = [];
    private readonly Dictionary<(Machine Machine, Type EventType, object Key), Job> latestCoalescedJobs = [];
    private readonly List<Machine> machines = [];
    private readonly AutoResetEvent wake = new(false);
    private Thread? thread;

    /// <summary>
    /// An event waiting to be given to a machine's triggers.
    /// </summary>
    /// <param name="Machine">The machine the event happened to.</param>
    /// <param name="Event">The event.</param>
    /// <param name="State">The machine's confirmed state when the event happened. Its triggers are the ones evaluated.</param>
    private record Job(Machine Machine, MachineEvent Event, MachineStatePredicted State);

    /// <summary>
    /// True if the calling thread is the trigger thread, i.e. the caller is a trigger's condition or effect.
    /// </summary>
    public static bool IsTriggerThread => isTriggerThread;

    /// <summary>
    /// Starts running the machine's triggers. Starts the trigger thread on the first call.
    /// </summary>
    /// <param name="machine">The machine.</param>
    public void AddMachine(Machine machine)
    {
        machine.EventRaised += (machineEvent, state) => Post(machine, machineEvent, state);

        lock (syncRoot)
        {
            machines.Add(machine);
            if (thread is not null)
                return;

            thread = new Thread(Run)
            {
                // Don't keep the process alive when the application closes.
                IsBackground = true,
                Name = "Trigger thread",
            };
            thread.Start();
        }
    }

    /// <summary>
    /// Queues an event for the machine's triggers. Called on whichever thread raised the event.
    /// </summary>
    /// <param name="machine">The machine the event happened to.</param>
    /// <param name="machineEvent">The event.</param>
    /// <param name="state">The machine's confirmed state when the event happened.</param>
    private void Post(Machine machine, MachineEvent machineEvent, MachineStatePredicted state)
    {
        // No trigger can react to the event.
        if (state.Triggers.Count <= 0)
            return;

        Job job = new(machine, machineEvent, state);
        lock (syncRoot)
        {
            if (machineEvent.CoalesceKey is object key)
            {
                // The queue holds the first job for a key. When it is processed, the latest job for the key runs instead.
                (Machine, Type, object) coalesceKey = (machine, machineEvent.GetType(), key);
                bool alreadyQueued = latestCoalescedJobs.ContainsKey(coalesceKey);
                latestCoalescedJobs[coalesceKey] = job;
                if (alreadyQueued)
                    return;
            }

            jobs.Enqueue(job);
        }

        wake.Set();
    }

    /// <summary>
    /// What the trigger thread runs: processes queued events and runs due timer triggers, forever.
    /// </summary>
    private void Run()
    {
        isTriggerThread = true;
        while (true)
        {
            while (TryTakeJob(out Job? job))
                ProcessEvent(job);

            double secondsUntilNextTick = RunDueTimers();
            int waitMilliseconds = (int)Math.Clamp(secondsUntilNextTick * 1000, 0, MAX_WAIT_MILLISECONDS);
            wake.WaitOne(waitMilliseconds);
        }
    }

    /// <summary>
    /// Takes the next queued job, replacing a coalesced job with the latest one for its key.
    /// </summary>
    /// <param name="job">The job, or null if there is none.</param>
    /// <returns>True if a job was taken.</returns>
    private bool TryTakeJob([NotNullWhen(true)] out Job? job)
    {
        lock (syncRoot)
        {
            if (!jobs.TryDequeue(out job))
                return false;

            if (job.Event.CoalesceKey is object key)
            {
                (Machine, Type, object) coalesceKey = (job.Machine, job.Event.GetType(), key);
                bool found = latestCoalescedJobs.Remove(coalesceKey, out Job? latest);
                Debug.Assert(found && latest is not null, "Every queued coalesced job has a latest job.");
                job = latest!;
            }

            return true;
        }
    }

    /// <summary>
    /// Gives an event to every enabled trigger of the machine that listens to it. Faults in a trigger's
    /// <see cref="Trigger.DisableOnFault"/> turn it off first.
    /// </summary>
    /// <param name="job">The event and the state it happened in.</param>
    private static void ProcessEvent(Job job)
    {
        TriggerRuntime runtime = job.Machine.TriggerRuntime;

        IEnumerable<Trigger> triggers = job.State.Triggers.Values.OrderBy(trigger => trigger.Id);

        if (job.Event is FaultDetectedEvent faultDetected)
            foreach (Trigger trigger in triggers.Where(trigger => trigger.DisableOnFault.Contains(faultDetected.Fault.Type)))
                runtime.Get(trigger).DisabledByFault = true;

        foreach (Trigger trigger in triggers)
            if (!trigger.IsTimer && trigger.EventType.IsInstanceOfType(job.Event))
                Evaluate(job.Machine, trigger, runtime.Get(trigger), job.Event);
    }

    /// <summary>
    /// Ticks every enabled timer trigger that is due.
    /// </summary>
    /// <returns>Seconds until the next timer tick is due, or infinity if no timer is running.</returns>
    private double RunDueTimers()
    {
        List<Machine> machinesNow;
        lock (syncRoot)
            machinesNow = [.. machines];

        double secondsUntilNextTick = double.PositiveInfinity;
        foreach (Machine machine in machinesNow)
        {
            // Forget removed triggers. Ids are never reused, so their bookkeeping is never needed again.
            machine.TriggerRuntime.RemoveMissing(machine.CurrentState.Triggers);

            foreach (Trigger trigger in machine.CurrentState.Triggers.Values.Where(trigger => trigger.IsTimer).OrderBy(trigger => trigger.Id))
            {
                TriggerRuntimeEntry entry = machine.TriggerRuntime.Get(trigger);
                double period = trigger.Period!.Value.Seconds;
                double now = HostClock.NowSeconds;

                if (!IsActive(trigger, entry) || period <= 0)
                {
                    entry.NextTickAt = null;
                    continue;
                }

                if (entry.NextTickAt is not double nextTickAt)
                    entry.NextTickAt = nextTickAt = now + period;

                if (now >= nextTickAt)
                {
                    Evaluate(machine, trigger, entry, new TimerTickEvent(trigger.Id));

                    // Skip ticks missed while this or other triggers were running.
                    nextTickAt += period;
                    now = HostClock.NowSeconds;
                    if (nextTickAt <= now)
                        nextTickAt = now + period;
                    entry.NextTickAt = nextTickAt;
                }

                secondsUntilNextTick = Math.Min(secondsUntilNextTick, nextTickAt - now);
            }
        }

        return secondsUntilNextTick;
    }

    /// <summary>
    /// Returns true if the trigger may run: it is enabled, wasn't turned off by a fault and, in
    /// <see cref="TriggerMode.Once"/> mode, hasn't fired.
    /// </summary>
    /// <param name="trigger">The trigger.</param>
    /// <param name="entry">The trigger's bookkeeping.</param>
    /// <returns>True if the trigger may run.</returns>
    private static bool IsActive(Trigger trigger, TriggerRuntimeEntry entry) =>
        trigger.Enabled && !entry.DisabledByFault && !(trigger.Mode == TriggerMode.Once && entry.HasFired);

    /// <summary>
    /// Evaluates a trigger's condition for an event and runs its effect if the condition, the
    /// <see cref="Trigger.Mode"/> and the <see cref="Trigger.Cooldown"/> allow it. Exceptions are logged.
    /// </summary>
    /// <param name="machine">The machine the event happened to.</param>
    /// <param name="trigger">The trigger.</param>
    /// <param name="entry">The trigger's bookkeeping.</param>
    /// <param name="machineEvent">The event.</param>
    private static void Evaluate(Machine machine, Trigger trigger, TriggerRuntimeEntry entry, MachineEvent machineEvent)
    {
        if (!IsActive(trigger, entry))
            return;

        bool conditionResult;
        try
        {
            conditionResult = trigger.Condition(machineEvent, machine);
        }
        catch (Exception exception)
        {
            Log(machine, $"Error: the condition of trigger '{trigger.Name}' threw an exception: {exception.Message}");
            conditionResult = false;
        }

        bool isRisingEdge = conditionResult && !entry.LastConditionResult;
        entry.LastConditionResult = conditionResult;

        bool fires = trigger.Mode == TriggerMode.OnRisingEdge ? isRisingEdge : conditionResult;
        if (!fires)
            return;

        double now = HostClock.NowSeconds;
        if (trigger.Cooldown is { } cooldown && now - entry.LastFiredAt < cooldown.Seconds)
            return;

        entry.LastFiredAt = now;
        entry.HasFired = true;

        try
        {
            trigger.Effect(machineEvent, machine);
        }
        catch (Exception exception)
        {
            Log(machine, $"Error: the effect of trigger '{trigger.Name}' threw an exception: {exception.Message}");
        }
    }

    /// <summary>
    /// Logs a message with the machine's logger.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="message">The message.</param>
    private static void Log(Machine machine, string message) =>
        machine.CurrentState.ResultMessageLogger.Log(message);
}
