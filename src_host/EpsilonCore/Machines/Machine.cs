using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Faults;
using EpsilonCore.Machines.Triggers;
using EpsilonCore.Motion;
using EpsilonCore.Units;
using UnitsNet;

namespace EpsilonCore.Machines;

/// <summary>
/// A physical machine. This is the object scripts and the user interface hold on to: it has a stable identity
/// and brings together every kind of state the machine has.
/// <list type="bullet">
/// <item>Timeline state: <see cref="CurrentState"/> and <see cref="LatestQueuedState"/>, immutable
/// <see cref="MachineStatePredicted"/> snapshots of the configuration and commanded state. Commands produce new snapshots, and
/// unresolved predictions can be discarded by setting <see cref="LatestQueuedState"/> back to <see cref="CurrentState"/>.</item>
/// <item>Measured state: <see cref="Measured"/>, the latest values the boards reported. Never reverted.</item>
/// <item><see cref="Faults"/>: sticky fault latches, cleared only by a
/// <see cref="Commands.ImmediateCommands.ClearFaultsImmediateCommand"/>. Never reverted.</item>
/// <item><see cref="LiveAdjustments"/>: babysteps the boards apply on top of planned commands. Never reverted.</item>
/// </list>
/// See the "Machine refactor, Faults, and Triggers" architecture decision in the Obsidian documentation.
///
/// Only the <see cref="Engine.EpsilonEngine"/>'s threads change the states: its planner writes
/// <see cref="LatestQueuedState"/> and its I/O thread writes the rest. Every property can be read from any thread.
/// </summary>
public class Machine
{
    /// <summary>
    /// The I/O thread's share of the run-time estimate: the estimated seconds of every command it holds that hasn't
    /// resolved, and when the front one started (NaN if it hasn't) along with its estimated seconds.
    /// </summary>
    /// <param name="Seconds">Estimated seconds of every unresolved command the I/O thread holds.</param>
    /// <param name="FrontStartedAt">Host time the front command started, or NaN.</param>
    /// <param name="FrontSeconds">Estimated seconds of the front command.</param>
    private sealed record IoRunTime(double Seconds, double FrontStartedAt, double FrontSeconds);

    /// <summary>
    /// The planner's share of the run-time estimate: the previewed seconds of commands not yet planned.
    /// </summary>
    /// <param name="Seconds">Estimated seconds of the commands waiting to be planned.</param>
    /// <param name="IsComplete">False while some waiting commands haven't been previewed yet.</param>
    private sealed record PlannerRunTime(double Seconds, bool IsComplete);

    private MachineStatePredicted currentState;
    private MachineStatePredicted latestQueuedState;
    private IoRunTime ioRunTime = new(0, double.NaN, 0);
    private PlannerRunTime plannerRunTime = new(0, true);

    /// <summary>
    /// Raised for everything that happens to this machine, in the order it happened, on whichever engine thread
    /// detected it, always after the machine queue's lock is released. The second argument is
    /// <see cref="CurrentState"/> at the moment the event happened, so triggers are evaluated against the trigger
    /// definitions that were in effect then. Internal: users observe a machine through triggers, which are built on
    /// this stream.
    /// </summary>
    internal event Action<MachineEvent, MachineStatePredicted>? EventRaised;

    /// <summary>
    /// Creates a machine with no hardware. Add hardware with setup commands once it has been added to an
    /// <see cref="Engine.EpsilonEngine"/>.
    /// </summary>
    /// <param name="name">Name of the machine.</param>
    /// <param name="displayUnits">Units used when displaying physical quantities.</param>
    /// <param name="resultMessageLogger">Logger used to display messages.</param>
    /// <param name="precisions">Precisions used by the motion system.</param>
    public Machine(
        string name,
        DisplayUnits displayUnits,
        IResultMessageLogger resultMessageLogger,
        MotionSystemPrecisions precisions)
    {
        currentState = new MachineStatePredicted(name, displayUnits, resultMessageLogger, precisions);
        latestQueuedState = currentState;
    }

    /// <summary>
    /// Id of this machine in its <see cref="Engine.EpsilonEngine"/>, assigned when the machine is added.
    /// </summary>
    public uint Id { get; internal set; }

    /// <summary>
    /// Name of the machine.
    /// </summary>
    public string Name => CurrentState.Name;

    /// <summary>
    /// The state that resulted from the last command the boards confirmed.
    /// </summary>
    public MachineStatePredicted CurrentState
    {
        get => Volatile.Read(ref currentState);
        internal set => Volatile.Write(ref currentState, value);
    }

    /// <summary>
    /// The predicted state after the last queued command. The next command is planned from it.
    /// </summary>
    public MachineStatePredicted LatestQueuedState
    {
        get => Volatile.Read(ref latestQueuedState);
        internal set => Volatile.Write(ref latestQueuedState, value);
    }

    /// <summary>
    /// Estimated time until every command queued so far has run, as a single number.
    /// Planned moves use their solved durations; homing counts
    /// <see cref="Helpers.Constants.HOMING_ESTIMATE_SECONDS_PER_AXIS"/> per axis; waiting for a temperature uses the
    /// heaters' <see cref="Thermal.Heater.HeatingRate"/>s; instant commands count as 0 s. Commands that can't be planned
    /// yet (behind homing, while paused, or beyond the memory budget) are previewed in spare time.
    /// Recomputed continuously; the running command's elapsed time is subtracted.
    /// </summary>
    public Duration RemainingRunTime =>
        Duration.FromSeconds(IoRemainingSeconds + Volatile.Read(ref plannerRunTime).Seconds);

    /// <summary>
    /// The I/O thread's share of <see cref="RemainingRunTime"/>: estimated seconds until every command the I/O thread
    /// holds has run, with the running command's elapsed time subtracted. It follows what the boards actually do: a
    /// conditional command that resolves sooner or later than estimated leaves it at once or keeps it from shrinking.
    /// </summary>
    internal double IoRemainingSeconds
    {
        get
        {
            IoRunTime io = Volatile.Read(ref ioRunTime);
            double seconds = io.Seconds;
            if (!double.IsNaN(io.FrontStartedAt))
                seconds -= Math.Clamp(HostClock.NowSeconds - io.FrontStartedAt, 0, io.FrontSeconds);
            return Math.Max(0, seconds);
        }
    }

    /// <summary>
    /// False while some queued commands haven't been estimated yet, so <see cref="RemainingRunTime"/> is still growing.
    /// </summary>
    public bool IsRunTimeEstimateComplete => Volatile.Read(ref plannerRunTime).IsComplete;

    /// <summary>
    /// The latest values measured by the boards.
    /// </summary>
    public MachineStateMeasured Measured { get; } = new();

    /// <summary>
    /// Faults that have been detected and not cleared. The machine's queue stays stopped while any is latched.
    /// </summary>
    public FaultLatches Faults { get; } = new();

    /// <summary>
    /// Adjustments such as babysteps that the boards apply on top of planned commands.
    /// </summary>
    public LiveAdjustments LiveAdjustments { get; } = new();

    /// <summary>
    /// The trigger thread's bookkeeping for this machine's triggers (cooldowns, edge detection, timers).
    /// Only accessed from the trigger thread. Never reverted.
    /// </summary>
    internal TriggerRuntime TriggerRuntime { get; } = new();

    /// <summary>
    /// Publishes the I/O thread's share of <see cref="RemainingRunTime"/>. Called by the engine's I/O thread.
    /// </summary>
    /// <param name="seconds">Estimated seconds of every unresolved command the I/O thread holds.</param>
    /// <param name="frontStartedAt">Host time the front command started, or NaN if it hasn't.</param>
    /// <param name="frontSeconds">Estimated seconds of the front command.</param>
    internal void PublishIoRunTime(double seconds, double frontStartedAt, double frontSeconds)
    {
        IoRunTime current = Volatile.Read(ref ioRunTime);
        if (current.Seconds != seconds || !current.FrontStartedAt.Equals(frontStartedAt) || current.FrontSeconds != frontSeconds)
            Volatile.Write(ref ioRunTime, new IoRunTime(seconds, frontStartedAt, frontSeconds));
    }

    /// <summary>
    /// Publishes the planner's share of <see cref="RemainingRunTime"/>. Called by the planner worker holding the machine.
    /// </summary>
    /// <param name="seconds">Estimated seconds of the commands waiting to be planned.</param>
    /// <param name="isComplete">False while some waiting commands haven't been previewed yet.</param>
    internal void PublishPlannerRunTime(double seconds, bool isComplete)
    {
        PlannerRunTime current = Volatile.Read(ref plannerRunTime);
        if (current.Seconds != seconds || current.IsComplete != isComplete)
            Volatile.Write(ref plannerRunTime, new PlannerRunTime(seconds, isComplete));
    }

    /// <summary>
    /// Raises <see cref="EventRaised"/>. Called on the engine's planner thread (<see cref="CommandQueuedEvent"/>) and
    /// I/O thread (every other event). Handlers must not block; the trigger dispatcher only queues the event.
    /// </summary>
    /// <param name="machineEvent">The event to raise.</param>
    /// <param name="stateWhenRaised"><see cref="CurrentState"/> at the moment the event happened.</param>
    internal void RaiseEvent(MachineEvent machineEvent, MachineStatePredicted stateWhenRaised) =>
        EventRaised?.Invoke(machineEvent, stateWhenRaised);
}
