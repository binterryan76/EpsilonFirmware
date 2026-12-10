using EpsilonCore.Commands;
using EpsilonCore.Communication;

namespace EpsilonCore.Engine;

/// <summary>
/// A command that has started being sent to its boards but hasn't been resolved yet.
/// A command resolves once every one of its messages has been sent and completed, and every command sent before it
/// has resolved, so <see cref="Machines.Machine.CurrentState"/> always advances in queue order even if boards finish out of order.
/// Commands with no messages that were queued behind in-flight commands are also tracked here (already complete)
/// so they resolve in order.
/// </summary>
/// <param name="queuedCommand">The command being tracked.</param>
internal class InFlightCommand(QueuedCommand queuedCommand)
{
    /// <summary>
    /// The command being tracked.
    /// </summary>
    public QueuedCommand QueuedCommand { get; } = queuedCommand;

    /// <summary>
    /// Messages that have been sent but not completed, as (communicator id, command number).
    /// </summary>
    public HashSet<(uint CommunicatorId, ulong CommandNumber)> PendingMessages { get; } = [];

    /// <summary>
    /// Results reported for this command's messages, keyed by communicator id.
    /// If a command sends several messages to one board, the worst result is kept.
    /// </summary>
    public Dictionary<uint, CommandOutcome> Outcomes { get; } = [];

    /// <summary>
    /// Number of this command's messages that have completed.
    /// </summary>
    public int CompletedMessageCount { get; set; }

    /// <summary>
    /// True once every message of the command has been sent.
    /// </summary>
    public bool AllMessagesSent { get; set; }

    /// <summary>
    /// Host time the command is scheduled to start on its boards, in seconds, or <see cref="double.NaN"/> if its boards
    /// start it after their previous command (the time isn't known).
    /// </summary>
    public double StartsAt { get; set; } = double.NaN;

    /// <summary>
    /// True once every message has been sent and completed.
    /// </summary>
    public bool IsComplete => AllMessagesSent && PendingMessages.Count == 0;

    /// <summary>
    /// Records the result of one message.
    /// </summary>
    /// <param name="outcome">The reported result.</param>
    public void Complete(CommandOutcome outcome)
    {
        if (!PendingMessages.Remove((outcome.CommunicatorId, outcome.CommandNumber)))
            return;

        CompletedMessageCount++;
        if (!Outcomes.TryGetValue(outcome.CommunicatorId, out CommandOutcome? existing) ||
            outcome.Status > existing.Status)
            Outcomes[outcome.CommunicatorId] = outcome;
    }
}
