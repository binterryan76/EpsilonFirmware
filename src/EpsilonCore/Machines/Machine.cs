using EpsilonCore.Display;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Faults;
using EpsilonCore.Machines.Triggers;
using EpsilonCore.Motion;
using EpsilonCore.Units;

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
/// <see cref="Commands.ImmediateCommands.ClearFaultsCommand"/>. Never reverted.</item>
/// <item><see cref="LiveAdjustments"/>: babysteps the boards apply on top of planned commands. Never reverted.</item>
/// </list>
/// See the "Machine refactor, Faults, and Triggers" architecture decision in the Obsidian documentation.
///
/// Only the <see cref="Engine.EpsilonEngine"/> changes the states, while holding its machine queue's lock.
/// Every property can be read from any thread.
/// </summary>
public class Machine
{
    private MachineStatePredicted currentState;
    private MachineStatePredicted latestQueuedState;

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
    /// Raises <see cref="EventRaised"/>. Called on the engine's planner thread (<see cref="CommandQueuedEvent"/>) and
    /// I/O thread (every other event). Handlers must not block; the trigger dispatcher only queues the event.
    /// </summary>
    /// <param name="machineEvent">The event to raise.</param>
    /// <param name="stateWhenRaised"><see cref="CurrentState"/> at the moment the event happened.</param>
    internal void RaiseEvent(MachineEvent machineEvent, MachineStatePredicted stateWhenRaised) =>
        EventRaised?.Invoke(machineEvent, stateWhenRaised);
}
