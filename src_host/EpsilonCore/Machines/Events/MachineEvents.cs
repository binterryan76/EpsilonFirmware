using EpsilonCore.Commands;
using EpsilonCore.Communication;
using EpsilonCore.Engine;
using EpsilonCore.Machines.Faults;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Machines.Events;

/// <summary>
/// Something that happened to a <see cref="Machine"/>. The engine raises these on the machine's internal
/// <see cref="Machine.EventRaised"/> stream, always after releasing the machine queue's lock and in the order they
/// happened. Triggers are built on this stream; see the "Machine refactor, Faults, and Triggers" architecture decision.
/// </summary>
public abstract record MachineEvent
{
    /// <summary>
    /// Null if every event of this type must reach triggers. Otherwise the trigger thread may coalesce pending events
    /// with equal keys (for the same machine and event type), keeping only the latest, when it falls behind.
    /// Used for measurements, where a backlog of stale values is useless.
    /// </summary>
    internal virtual object? CoalesceKey => null;
}

/// <summary>
/// A timer trigger's period elapsed (see <see cref="Triggers.Trigger.OnTimer"/>). Only delivered to that trigger.
/// </summary>
/// <param name="TriggerId">Id of the timer trigger that ticked.</param>
public record TimerTickEvent(uint TriggerId) : MachineEvent;

/// <summary>
/// A command was planned and its <see cref="QueuedCommand.ResultantMachine"/> became the machine's
/// <see cref="Machine.LatestQueuedState"/>.
/// </summary>
/// <param name="Command">The planned command.</param>
public record CommandQueuedEvent(QueuedCommand Command) : MachineEvent;

/// <summary>
/// Every data packet of a command was sent to its boards.
/// </summary>
/// <param name="Command">The sent command.</param>
public record CommandSentEvent(QueuedCommand Command) : MachineEvent;

/// <summary>
/// A command finished on every board and its <see cref="QueuedCommand.ResultantMachine"/> became the machine's
/// <see cref="Machine.CurrentState"/>. For <see cref="IConditionalCommand"/>s the resultant machine is the one
/// returned by <see cref="IConditionalCommand.Resolve"/>.
/// </summary>
/// <param name="Command">The resolved command.</param>
public record CommandResolvedEvent(QueuedCommand Command) : MachineEvent;

/// <summary>
/// A sent command failed: a board reported a failure, the command couldn't be resolved, or no response arrived in time.
/// A <see cref="FaultDetectedEvent"/> is raised just before it.
/// </summary>
/// <param name="Command">The failed command.</param>
/// <param name="Message">Why the command failed.</param>
public record CommandFailedEvent(QueuedCommand Command, string Message) : MachineEvent;

/// <summary>
/// A fault was detected and latched in <see cref="Machine.Faults"/>.
/// </summary>
/// <param name="Fault">The detected fault.</param>
/// <param name="AlreadyLatched">True if a fault of the same type was already latched, in which case the latch keeps
/// the first detection and <paramref name="Fault"/> is only reported.</param>
public record FaultDetectedEvent(LatchedFault Fault, bool AlreadyLatched) : MachineEvent;

/// <summary>
/// The machine queue's status changed, for example to paused or stopped.
/// </summary>
/// <param name="Status">The new status.</param>
public record StatusChangedEvent(MachineQueueStatus Status) : MachineEvent;

/// <summary>
/// A board sent a <see cref="CommandCode.STATUS_REPORT"/>. The latest status is also kept in
/// <see cref="MachineStateMeasured.BoardStatuses"/>.
/// </summary>
/// <param name="Status">The reported status.</param>
public record BoardStatusEvent(BoardStatus Status) : MachineEvent
{
    /// <summary>
    /// Only the latest pending status of each board is kept when the trigger thread falls behind.
    /// </summary>
    internal override object? CoalesceKey => Status.CommunicatorId;
}

/// <summary>
/// The machine's active tool (<see cref="MachineStatePredicted.ActiveToolId"/>) changed, when the
/// <see cref="Commands.ToolCommands.SetActiveToolCommand"/> that changed it resolved (raised right after its
/// <see cref="CommandResolvedEvent"/>). Every change reaches triggers.
/// </summary>
/// <param name="OldTool">The tool that was active, or null for none.</param>
/// <param name="NewTool">The tool that is active now, or null for none.</param>
public record ActiveToolChangedEvent(ToolKey? OldTool, ToolKey? NewTool) : MachineEvent;

/// <summary>
/// Entities were made inactive or active again (<see cref="MachineStatePredicted.InactiveEntities"/>), when the
/// <see cref="Commands.SetupCommands.SetEntitiesActiveCommand"/> that changed them resolved (raised right after its
/// <see cref="CommandResolvedEvent"/>): after a deactivated board's communicator was closed, and after a reactivated
/// board was reattached and set up again.
/// </summary>
/// <param name="Deactivated">The keys added to <see cref="MachineStatePredicted.InactiveEntities"/>.</param>
/// <param name="Reactivated">The keys taken out of it.</param>
public record EntitiesActivityChangedEvent(IImmutableSet<EntityKey> Deactivated, IImmutableSet<EntityKey> Reactivated) : MachineEvent;

/// <summary>
/// A watched <see cref="IoDevices.DigitalInput"/> reported its level (see
/// <see cref="Commands.ImmediateCommands.WatchPinImmediateCommand"/>): once when watching starts, then on each change it watches
/// for. Endstops, filament sensors and buttons all use it. The latest state is also kept in
/// <see cref="MachineStateMeasured.DigitalInputs"/>. Every change reaches triggers.
/// </summary>
/// <param name="Input">Key of the input.</param>
/// <param name="Active">True if the input is active: its pin reads high, or low for an
/// <see cref="IoDevices.DigitalInput.Inverted"/> input.</param>
/// <param name="High">True if the pin reads high, for checking wiring.</param>
/// <param name="SettledAtHostSeconds">Host time at which the level settled, from the board's clock once it is
/// synchronized, otherwise when the report arrived.</param>
public record DigitalInputChangedEvent(IoDevices.IoDeviceKey Input, bool Active, bool High, double SettledAtHostSeconds) : MachineEvent;

/// <summary>
/// An output <see cref="IoDevices.IoDevice"/> (a fan, an LED and so on) was set: a
/// <see cref="Commands.ImmediateCommands.SetPinOutputImmediateCommand"/> was sent, or a queued command that sets it
/// (such as <see cref="Commands.QueueableCommands.SetPinOutputQueueableCommand"/>, or deactivating it with
/// <see cref="Commands.SetupCommands.SetEntitiesActiveCommand"/>) resolved. The latest value is also kept in
/// <see cref="MachineStateMeasured.OutputValues"/>.
/// </summary>
/// <param name="Output">Key of the output.</param>
/// <param name="Value">How far on it is, from 0 to 1 (1 is on, also for an inverted
/// <see cref="IoDevices.DigitalOutput"/>).</param>
public record OutputSetEvent(IoDevices.IoDeviceKey Output, double Value) : MachineEvent;

/// <summary>
/// A board reported its thermometers' temperatures and its heaters' powers (about every 250 ms). The latest values
/// are also kept in <see cref="MachineStateMeasured.Temperatures"/> and <see cref="MachineStateMeasured.HeaterPowers"/>.
/// Reports from the same board that a trigger hasn't handled yet are coalesced, so a trigger sees the latest one.
/// </summary>
/// <param name="CommunicatorId">Id of the board's communicator.</param>
/// <param name="Temperatures">The temperature of each of the board's thermometers that has a reading, keyed by
/// thermometer id.</param>
/// <param name="HeaterPowers">The power, from 0 to 1, given to each of the board's temperature controllers' heaters,
/// keyed by temperature controller id.</param>
public record TemperaturesMeasuredEvent(
    uint CommunicatorId,
    IImmutableDictionary<uint, Temperature> Temperatures,
    IImmutableDictionary<uint, double> HeaterPowers) : MachineEvent
{
    /// <inheritdoc />
    internal override object? CoalesceKey => (typeof(TemperaturesMeasuredEvent), CommunicatorId);
}
