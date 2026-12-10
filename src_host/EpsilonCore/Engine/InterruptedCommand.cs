namespace EpsilonCore.Engine;

/// <summary>
/// A command spanning several boards that the host discarded while one of them was lost. The lost board may have run
/// its part on its own, so once every board is back and has reported its last finished command, the host checks
/// whether the boards finished different amounts of it (<see cref="IsSplit"/>): if so, the steppers' positions are
/// still known, but the path between them wasn't followed.
/// </summary>
/// <param name="Description">The command's description, for the log.</param>
/// <param name="LastPendingByBoard">For each board the command sends to, keyed by communicator id: the number of its
/// last message on that board that hadn't completed when it was discarded, or null if they all had.</param>
internal sealed record InterruptedCommand(string Description, IReadOnlyDictionary<uint, ulong?> LastPendingByBoard)
{
    /// <summary>
    /// Records a command when it is discarded, from the messages it still had pending.
    /// </summary>
    /// <param name="command">The discarded command.</param>
    /// <returns>The record, or null if the command sends to fewer than two boards (one board can't disagree with
    /// itself; where it stopped is covered by its reported positions).</returns>
    public static InterruptedCommand? From(InFlightCommand command)
    {
        HashSet<uint> boards = [.. command.QueuedCommand.Messages.Select(message => message.CommunicatorId)];
        if (boards.Count < 2)
            return null;

        Dictionary<uint, ulong?> lastPending = boards.ToDictionary(board => board, _ => (ulong?)null);
        foreach ((uint board, ulong number) in command.PendingMessages)
            if (lastPending.TryGetValue(board, out ulong? last) && (last is null || number > last))
                lastPending[board] = number;
        return new InterruptedCommand(command.QueuedCommand.Command.Description, lastPending);
    }

    /// <summary>
    /// Checks whether some of the command's boards finished their part and others didn't.
    /// </summary>
    /// <param name="lastFinished">Each board's last finished command number, by communicator id, or null if it has
    /// finished none this session.</param>
    /// <returns>True if the boards disagree.</returns>
    public bool IsSplit(Func<uint, ulong?> lastFinished)
    {
        bool anyFinished = false;
        bool anyUnfinished = false;
        foreach ((uint board, ulong? pending) in LastPendingByBoard)
        {
            bool finished = pending is not ulong number || lastFinished(board) is ulong last && last >= number;
            anyFinished |= finished;
            anyUnfinished |= !finished;
        }
        return anyFinished && anyUnfinished;
    }
}
