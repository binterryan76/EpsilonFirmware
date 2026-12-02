using EpsilonCore.Commands;
using EpsilonCore.Communication;
using EpsilonCore.Engine;
using EpsilonCore.Machines.Faults;

namespace EpsilonCore.Machines.Events;

/// <summary>
/// Something that happened to a <see cref="Machine"/>. The engine raises these on the machine's internal
/// <see cref="Machine.EventRaised"/> stream, always after releasing the machine queue's lock and in the order they
/// happened. Triggers are built on this stream; see the "Machine refactor, Faults, and Triggers" architecture decision.
/// </summary>
public abstract record MachineEvent;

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
/// <see cref="MeasuredValues.BoardStatuses"/>.
/// </summary>
/// <param name="Status">The reported status.</param>
public record BoardStatusEvent(BoardStatus Status) : MachineEvent;
