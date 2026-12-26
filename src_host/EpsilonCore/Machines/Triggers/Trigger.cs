using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Faults;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Machines.Triggers;

/// <summary>
/// How often a <see cref="Trigger"/> fires while its condition is true.
/// </summary>
public enum TriggerMode
{
    /// <summary>
    /// Fires every time a matching event arrives and the condition is true.
    /// </summary>
    Every,

    /// <summary>
    /// Fires the first time the condition is true, then never again until it is re-armed with a
    /// <see cref="Commands.TriggerCommands.SetTriggerEnabledCommand"/>.
    /// </summary>
    Once,

    /// <summary>
    /// Fires when the condition becomes true after having been false (or never evaluated).
    /// </summary>
    OnRisingEdge,
}

/// <summary>
/// Runs an effect when something happens to a <see cref="Machine"/>: a matching <see cref="MachineEvent"/> arrives
/// (see <see cref="On{TEvent}"/>) or a timer ticks (see <see cref="OnTimer"/>), and the condition is true.
/// Triggers are added, enabled, disabled and removed with queued commands
/// (<see cref="Commands.TriggerCommands.AddTriggerCommand"/> and friends) and take effect when those commands resolve.
/// Their definitions are part of the immutable <see cref="MachineStatePredicted.Triggers"/>.
///
/// Conditions and effects run in order on the engine's dedicated trigger thread, never while the engine holds a lock,
/// so effects may be slow and may enqueue commands or send immediate commands. Exceptions they throw are logged.
/// A <see cref="Commands.ImmediateCommands.ClearFaultsImmediateCommand"/> sent from an effect is always automatic, so the
/// machine's <see cref="FaultPolicy"/> applies.
///
/// Customize a trigger with <c>with</c>, e.g. <c>Trigger.On&lt;FaultDetectedEvent&gt;(...) with { Mode = TriggerMode.Once }</c>.
/// </summary>
public record Trigger
{
    private static uint lastId;

    /// <summary>
    /// Creates a trigger with a new unique id.
    /// </summary>
    /// <param name="name">Name of the trigger, used in log messages.</param>
    /// <param name="eventType">Type of <see cref="MachineEvent"/> the trigger listens to.</param>
    /// <param name="condition">Returns true if the effect should run for the event.</param>
    /// <param name="effect">What the trigger does.</param>
    private Trigger(
        string name,
        Type eventType,
        Func<MachineEvent, Machine, bool> condition,
        Action<MachineEvent, Machine> effect)
    {
        Id = Interlocked.Increment(ref lastId);
        Name = name;
        EventType = eventType;
        Condition = condition;
        Effect = effect;
    }

    /// <summary>
    /// Unique id of the trigger, assigned when it is created. Ids only increase, so a removed trigger's id is never reused.
    /// Copies made with <c>with</c> keep the id, so they replace rather than add to the original.
    /// </summary>
    public uint Id { get; }

    /// <summary>
    /// Name of the trigger, used in log messages.
    /// </summary>
    public string Name { get; init; }

    /// <summary>
    /// Type of <see cref="MachineEvent"/> the trigger listens to. Events of derived types match too.
    /// </summary>
    public Type EventType { get; }

    /// <summary>
    /// Returns true if the effect should run for the event. Receives the event and the machine.
    /// </summary>
    public Func<MachineEvent, Machine, bool> Condition { get; }

    /// <summary>
    /// What the trigger does. Receives the event and the machine.
    /// </summary>
    public Action<MachineEvent, Machine> Effect { get; }

    /// <summary>
    /// How often the trigger fires while its condition is true.
    /// </summary>
    public TriggerMode Mode { get; init; } = TriggerMode.Every;

    /// <summary>
    /// Once the trigger fires, it doesn't fire again until this much time has passed. Null for no cooldown.
    /// </summary>
    public Duration? Cooldown { get; init; }

    /// <summary>
    /// How often a timer trigger ticks. Null for triggers that listen to machine events.
    /// </summary>
    public Duration? Period { get; private init; }

    /// <summary>
    /// Whether the trigger runs. Changed with <see cref="Commands.TriggerCommands.SetTriggerEnabledCommand"/>.
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Fault types that turn the trigger off when they are detected, before the trigger sees the
    /// <see cref="FaultDetectedEvent"/>. Use it for triggers that belong to a program, because a fault discards the
    /// rest of the program, including the command that would have turned the trigger off. Empty (the default) keeps
    /// the trigger on through faults, which suits user interface and recovery triggers.
    /// Re-arm a trigger turned off by a fault with <see cref="Commands.TriggerCommands.SetTriggerEnabledCommand"/>.
    /// </summary>
    public IImmutableSet<FaultType> DisableOnFault { get; init; } = ImmutableHashSet<FaultType>.Empty;

    /// <summary>
    /// Increased every time <see cref="Commands.TriggerCommands.SetTriggerEnabledCommand"/> changes the trigger.
    /// The trigger thread resets its bookkeeping (fired once, turned off by a fault) when it sees a higher revision.
    /// </summary>
    public uint Revision { get; internal init; }

    /// <summary>
    /// True if this is a timer trigger created with <see cref="OnTimer"/>.
    /// </summary>
    public bool IsTimer => Period is not null;

    /// <summary>
    /// Creates a trigger that listens to events of type <typeparamref name="TEvent"/> (or derived types).
    /// </summary>
    /// <typeparam name="TEvent">Type of event to listen to.</typeparam>
    /// <param name="name">Name of the trigger, used in log messages.</param>
    /// <param name="condition">Returns true if the effect should run for the event. Null to always run.</param>
    /// <param name="effect">What the trigger does.</param>
    /// <returns>The trigger. Add it to a machine with <see cref="Commands.TriggerCommands.AddTriggerCommand"/>.</returns>
    public static Trigger On<TEvent>(
        string name,
        Func<TEvent, Machine, bool>? condition,
        Action<TEvent, Machine> effect)
        where TEvent : MachineEvent =>
        new(name,
            typeof(TEvent),
            condition is null ? (_, _) => true : (machineEvent, machine) => condition((TEvent)machineEvent, machine),
            (machineEvent, machine) => effect((TEvent)machineEvent, machine));

    /// <summary>
    /// Creates a timer trigger that ticks every <paramref name="period"/> while it is enabled, like a daemon.
    /// A tick is skipped if the trigger thread is still busy when it is due.
    /// </summary>
    /// <param name="name">Name of the trigger, used in log messages.</param>
    /// <param name="period">Time between ticks. Must be positive.</param>
    /// <param name="condition">Returns true if the effect should run for the tick. Null to always run.</param>
    /// <param name="effect">What the trigger does.</param>
    /// <returns>The trigger. Add it to a machine with <see cref="Commands.TriggerCommands.AddTriggerCommand"/>.</returns>
    public static Trigger OnTimer(
        string name,
        Duration period,
        Func<TimerTickEvent, Machine, bool>? condition,
        Action<TimerTickEvent, Machine> effect) =>
        On(name, condition, effect) with { Period = period };
}
