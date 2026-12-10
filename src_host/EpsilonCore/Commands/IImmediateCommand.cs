using EpsilonCore.Communication;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using GenericHelpers;
using System.Collections.Immutable;

namespace EpsilonCore.Commands;

/// <summary>
/// What the engine does on the host after sending an <see cref="IImmediateCommand"/>.
/// </summary>
public enum ImmediateHostAction
{
    /// <summary>
    /// Nothing besides sending the messages.
    /// </summary>
    None,

    /// <summary>
    /// Clears every queued and in-flight command, marks all axes as unhomed and stops the machine queue
    /// until <see cref="ClearFaults"/> is sent.
    /// </summary>
    EmergencyStop,

    /// <summary>
    /// Stops sending commands. Once every board reports it is paused, the commands the boards didn't run are put back
    /// in front of the commands waiting to be queued so <see cref="Resume"/> can run them again.
    /// </summary>
    Pause,

    /// <summary>
    /// Restarts a paused machine queue.
    /// </summary>
    Resume,

    /// <summary>
    /// Restarts a machine queue that was stopped by an error or an emergency stop.
    /// </summary>
    ClearFaults,

    /// <summary>
    /// Changes the speed factor: frozen moves are slowed by the boards' virtual clock and the rest are replanned.
    /// </summary>
    SetSpeedFactor,
}

/// <summary>
/// Information an <see cref="IImmediateCommand"/> needs to build its messages.
/// </summary>
/// <param name="CurrentMachine">The machine after the last resolved command.</param>
/// <param name="CommunicatorIds">Ids of every communicator connected to the machine.</param>
/// <param name="LiveAdjustments">The machine's live adjustments as the command is created, or null if it has none
/// (a babystep sends the change in its rounded total offset).</param>
public record ImmediateCommandContext(MachineStatePredicted CurrentMachine, IImmutableList<uint> CommunicatorIds,
    LiveAdjustments? LiveAdjustments = null);

/// <summary>
/// A command the board acts on as soon as it receives it, such as an emergency stop.
/// Immediate commands skip every queue on the host and on the board: they are sent straight away from the caller's
/// thread with <see cref="Engine.EpsilonEngine.SendImmediate"/>, don't wait for buffer space, don't get a sequence
/// number and are never answered with a completion message.
/// Their messages must be IMMEDIATE messages in <c>protocol.def</c>.
/// </summary>
public interface IImmediateCommand
{
    /// <summary>
    /// Summary of what the command does.
    /// Exclude trailing periods from this string.
    /// </summary>
    public string Description { get; }

    /// <summary>
    /// What the engine does on the host after sending the messages.
    /// </summary>
    public ImmediateHostAction HostAction { get; }

    /// <summary>
    /// Returns the messages (defined in <c>protocol.def</c>) to send, or an error if the command can't be sent to this
    /// machine.
    /// </summary>
    /// <param name="context">The current machine and its communicators.</param>
    /// <returns>The messages to send, or an error if the command can't be sent.</returns>
    public Result<IImmutableList<BoardMessage>> CreateMessages(ImmediateCommandContext context);
}

/// <summary>
/// An <see cref="IImmediateCommand"/> that changes a <see cref="LiveAdjustments"/> value, such as a babystep.
/// Live adjustments are applied by the board on top of commands that were already planned, so the host records them
/// separately instead of re-planning queued commands.
/// </summary>
public interface ILiveAdjustmentCommand : IImmediateCommand
{
    /// <summary>
    /// Records this command's change once its messages have been sent.
    /// </summary>
    /// <param name="liveAdjustments">The machine's live adjustments.</param>
    public void ApplyTo(LiveAdjustments liveAdjustments);
}

/// <summary>
/// Helpers for building <see cref="IImmediateCommand"/> messages.
/// </summary>
public static class ImmediateCommandHelpers
{
    /// <summary>
    /// Returns one message without fields for every communicator in the context.
    /// </summary>
    /// <param name="context">The current machine and its communicators.</param>
    /// <param name="messageName">The immediate message's name in <c>protocol.def</c>, such as <c>PAUSE</c>.</param>
    /// <returns>One message per communicator, or an error if the message isn't an immediate one without fields.</returns>
    public static Result<IImmutableList<BoardMessage>> ToAllCommunicators(ImmediateCommandContext context, string messageName)
    {
        Result<MessageDefinition> definition = CommunicationSchema.FindMessage(messageName);
        if (definition.IsError)
            return definition.Exception!;
        if (definition.Value!.Kind != MessageKind.Immediate)
            return new ArgumentException($"{messageName} is not an immediate message.");

        return BoardMessage.EncodeForEach(context.CommunicatorIds, messageName);
    }
}
