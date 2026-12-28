using EpsilonCore.Machines;
using GenericHelpers;

namespace EpsilonCore.Commands;

/// <summary>
/// A command whose names and numbers are bound to the machine's axes, entities and units when it is queued: just
/// before it is planned, <see cref="Planning.MotionPlanner.Plan(IUnboundCommand)"/> calls <see cref="Bind"/> with the
/// machine every command before it leaves, and plans the commands it returns, in order. So a command can name an axis
/// an earlier command adds, or give a plain number in the unit set an earlier command chooses.
///
/// It knows nothing about G-code. It is implemented by EpsilonGCodeInterpreter (whose commands are all unbound), and
/// inside EpsilonCore only by the wrapper that binds an <see cref="ICommand"/> to itself, so every command that comes
/// in goes down the same path: bind, then plan. An <see cref="ICommand"/> isn't an unbound command, and no command
/// contains one: they hold different data (ids and UnitsNet quantities against names and plain numbers).
/// </summary>
public interface IUnboundCommand
{
    /// <summary>
    /// Summary of what the command does, for messages. Exclude trailing periods from this string.
    /// </summary>
    public string Description { get; }

    /// <summary>
    /// Where the command came from and the call stack that led to it, or null if unknown. The commands it binds to
    /// should carry it too.
    /// </summary>
    public CommandSource? Source { get; }

    /// <summary>
    /// Binds the command to the machine it is queued on.
    /// </summary>
    /// <param name="state">The machine after every command planned before this one.</param>
    /// <returns>The commands to plan, in order (one for a direct command, several for one that expands, such as a set
    /// temperature and a wait, or none for a command with nothing to do), or an error naming what doesn't fit the
    /// machine, which makes it an invalid command (<see cref="Machines.Faults.FaultType.CommandInvalid"/>). A barrier
    /// (<see cref="Planning.MotionPlanner.IsBarrier"/>) may only be the last of the commands.</returns>
    public Result<IReadOnlyList<ICommand>> Bind(MachineStatePredicted state);

    /// <summary>
    /// Returns the command as called from a frame, for commands translated once and run at a call (a registered G-code
    /// script): its <see cref="Source"/>, and the sources of the commands it binds to, become
    /// <see cref="CommandSource.CalledFrom"/> <paramref name="caller"/>.
    /// </summary>
    /// <param name="caller">The frame of the call.</param>
    /// <returns>The command with its call stack ending in <paramref name="caller"/>'s; a command without a
    /// <see cref="Source"/> is returned as it is.</returns>
    public IUnboundCommand WithCaller(CommandSource caller);
}

/// <summary>
/// Wraps an <see cref="ICommand"/> as an <see cref="IUnboundCommand"/> that binds to itself, so commands enqueued
/// directly take the same path as unbound ones.
/// </summary>
/// <param name="Command">The command.</param>
internal sealed record BoundCommand(ICommand Command) : IUnboundCommand
{
    /// <inheritdoc />
    public string Description => Command.Description;

    /// <inheritdoc />
    public CommandSource? Source => Command.Source;

    /// <inheritdoc />
    public Result<IReadOnlyList<ICommand>> Bind(MachineStatePredicted state) => new([Command]);

    /// <inheritdoc />
    /// <remarks>An <see cref="ICommand"/>'s source can't be changed without knowing its type, so the command is
    /// returned as it is: commands built by C# scripts are built at the call and carry its source already.</remarks>
    public IUnboundCommand WithCaller(CommandSource caller) => this;
}

/// <summary>
/// Stands for an <see cref="IUnboundCommand"/> that couldn't be bound, so the failure can be reported like any invalid
/// command (a <see cref="QueuedCommand"/> needs an <see cref="ICommand"/>). It is never planned.
/// </summary>
/// <param name="Unbound">The command that couldn't be bound.</param>
internal sealed record UnboundCommandFailure(IUnboundCommand Unbound) : ICommand
{
    /// <inheritdoc />
    public string Description => Unbound.Description;

    /// <inheritdoc />
    public CommandSource? Source => Unbound.Source;

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine) =>
        QueuedCommand.Error(this, "The command couldn't be bound to the machine");
}

/// <summary>
/// Helpers for <see cref="IUnboundCommand"/>s.
/// </summary>
internal static class UnboundCommands
{
    /// <summary>
    /// Wraps a command so it binds to itself.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <returns>The wrapped command.</returns>
    public static IUnboundCommand AsUnbound(this ICommand command) => new BoundCommand(command);

    /// <summary>
    /// Wraps commands so each binds to itself.
    /// </summary>
    /// <param name="commands">The commands, in order.</param>
    /// <returns>The wrapped commands, in order.</returns>
    public static IEnumerable<IUnboundCommand> AsUnbound(this IEnumerable<ICommand> commands) =>
        commands.Select(AsUnbound);
}
