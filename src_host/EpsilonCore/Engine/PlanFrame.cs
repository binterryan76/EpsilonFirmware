using EpsilonCore.Commands;

namespace EpsilonCore.Engine;

/// <summary>
/// One frame of a machine's call stack in the <see cref="Planner"/> (<see cref="MachinePlan.Frames"/>): commands waiting
/// to be planned, from the program (the bottom frame) or from one running script call. Planning takes commands from the
/// top frame only, so a script's commands run at its call, before the commands after the call in the frame below.
/// Only the worker holding the machine reads or writes it.
/// </summary>
/// <param name="id">Unique within the machine; 0 for the bottom frame.</param>
/// <param name="name">The script's name, or null for the bottom frame.</param>
/// <param name="source">The script's frame of the command call stack, or null for the bottom frame.</param>
/// <param name="cancellation">Cancels the script, or null for the bottom frame.</param>
internal sealed class PlanFrame(long id, string? name, CommandSource? source, CancellationTokenSource? cancellation)
{
    /// <summary>
    /// Unique within the machine; 0 for the bottom frame. Scripts enqueue into their frame by it.
    /// </summary>
    public long Id { get; } = id;

    /// <summary>
    /// The script's name, or null for the bottom frame.
    /// </summary>
    public string? Name { get; } = name;

    /// <summary>
    /// The script's frame of the command call stack, for messages. Null for the bottom frame.
    /// </summary>
    public CommandSource? Source { get; } = source;

    /// <summary>
    /// Cancels the script when every script is cancelled (a fault, an emergency stop or a failed plan). Null for the
    /// bottom frame.
    /// </summary>
    public CancellationTokenSource? Cancellation { get; } = cancellation;

    /// <summary>
    /// Commands waiting to be bound and planned, in order.
    /// </summary>
    public Queue<IUnboundCommand> Pending { get; } = [];

    /// <summary>
    /// True once the script has returned. The frame is popped once it has also planned every command.
    /// </summary>
    public bool Returned { get; set; }

    /// <summary>
    /// Why the script failed, or null. Planning stops once the commands it enqueued before failing are planned.
    /// </summary>
    public string? Failure { get; set; }
}
