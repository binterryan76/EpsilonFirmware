using EpsilonCore.Commands;
using EpsilonCore.Machines;
using GenericHelpers;

namespace EpsilonCore.Scripting;

/// <summary>
/// One running call of a registered script: what the script is given to work with. Its commands go into the call's own
/// frame of the call stack through <see cref="Enqueue(IEnumerable{IUnboundCommand})"/>, so they run at the call, before the
/// lines after it, and not after the rest of the program as <see cref="Engine.EpsilonEngine.EnqueueCommands(uint, IEnumerable{IUnboundCommand})"/> would put
/// them. A fault or emergency stop cancels every call (<see cref="Cancellation"/>); a cancelled call's later enqueues
/// are refused.
/// </summary>
/// <param name="machineId">Id of the machine.</param>
/// <param name="state">The machine when the script started: everything before the call had run.</param>
/// <param name="definition">The script.</param>
/// <param name="arguments">Its arguments, checked and with defaults filled in.</param>
/// <param name="source">The script's frame of the call stack: the script, called from the call's source.</param>
/// <param name="enqueue">Puts commands into the call's frame.</param>
/// <param name="whenCommandsComplete">Returns a task that completes once the commands enqueued into the frame so far
/// have resolved.</param>
/// <param name="cancellation">Cancelled by a fault, an emergency stop or a failed plan.</param>
public sealed class ScriptCall(
    uint machineId,
    MachineStatePredicted state,
    ScriptDefinition definition,
    ScriptArguments arguments,
    CommandSource source,
    Func<IReadOnlyList<IUnboundCommand>, Result> enqueue,
    Func<Task<Result>> whenCommandsComplete,
    CancellationToken cancellation)
{
    /// <summary>
    /// Id of the machine.
    /// </summary>
    public uint MachineId { get; } = machineId;

    /// <summary>
    /// The machine when the script started: everything queued before the call had run, so measured values, positions
    /// and probe measurements are real.
    /// </summary>
    public MachineStatePredicted State { get; } = state;

    /// <summary>
    /// The script.
    /// </summary>
    public ScriptDefinition Definition { get; } = definition;

    /// <summary>
    /// The call's arguments, checked and with defaults filled in.
    /// </summary>
    public ScriptArguments Arguments { get; } = arguments;

    /// <summary>
    /// The script's frame of the call stack. Tag the script's commands with it (or <see cref="CommandSource.AtLine"/>)
    /// so messages about them name the call.
    /// </summary>
    public CommandSource Source { get; } = source;

    /// <summary>
    /// Cancelled when a fault, an emergency stop or a failed plan cancels every script. Pass it to anything the script
    /// waits on.
    /// </summary>
    public CancellationToken Cancellation { get; } = cancellation;

    /// <summary>
    /// Puts unbound commands (such as G-code) into the call's frame, after the ones the script enqueued before. Each is
    /// bound to the machine just before it is planned.
    /// </summary>
    /// <param name="commands">The commands, in order.</param>
    /// <returns>Success, or an error if the call was cancelled.</returns>
    public Result Enqueue(IEnumerable<IUnboundCommand> commands)
    {
        if (Cancellation.IsCancellationRequested)
            return new OperationCanceledException($"Script '{Definition.Name}' was cancelled, so its commands weren't queued.");
        return enqueue([.. commands]);
    }

    /// <summary>
    /// Puts commands into the call's frame, after the ones the script enqueued before.
    /// </summary>
    /// <param name="commands">The commands, in order.</param>
    /// <returns>Success, or an error if the call was cancelled.</returns>
    public Result Enqueue(IEnumerable<ICommand> commands) => Enqueue(commands.AsUnbound());

    /// <summary>
    /// Puts a command into the call's frame.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <returns>Success, or an error if the call was cancelled.</returns>
    public Result Enqueue(ICommand command) => Enqueue([command.AsUnbound()]);

    /// <summary>
    /// Puts an unbound command into the call's frame.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <returns>Success, or an error if the call was cancelled.</returns>
    public Result Enqueue(IUnboundCommand command) => Enqueue([command]);

    /// <summary>
    /// Returns a task that completes once every command the script has enqueued so far has run, for example to read a
    /// probe measurement from <see cref="Engine.EpsilonEngine.GetMachine(uint)"/>'s current state.
    /// </summary>
    /// <returns>Success once they resolved, otherwise why they didn't (the machine paused, faulted or was stopped).</returns>
    public Task<Result> WhenCommandsComplete() =>
        Cancellation.IsCancellationRequested
            ? Task.FromResult<Result>(new OperationCanceledException($"Script '{Definition.Name}' was cancelled."))
            : whenCommandsComplete();
}
