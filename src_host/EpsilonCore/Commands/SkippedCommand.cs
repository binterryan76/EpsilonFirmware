using EpsilonCore.Machines;

namespace EpsilonCore.Commands;

/// <summary>
/// Why a <see cref="SkippedCommand"/> is skipped.
/// </summary>
public enum SkipReason
{
    /// <summary>
    /// The command can never do anything where it is, such as a resume or a clear of faults in a program (a paused or
    /// faulted machine never runs queued commands, so it is always running with no faults when it gets there).
    /// </summary>
    Unnecessary,

    /// <summary>
    /// The command is recognized but its feature doesn't exist yet.
    /// </summary>
    Unsupported,
}

/// <summary>
/// A command that is logged as a warning, naming its source, and skipped (<see cref="ErrorLevel.Unnecessary"/>), such
/// as G-code's <c>M24</c> (resume) in a file, or a command a slicer writes for a feature that doesn't exist yet. Sends
/// nothing and changes nothing.
/// </summary>
/// <param name="Description">What the command is, such as "M24 (resume)".</param>
/// <param name="Reason">Why it is skipped.</param>
/// <param name="Detail">More about why, or null.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SkippedCommand(string Description, SkipReason Reason, string? Detail = null, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        string kind = Reason == SkipReason.Unnecessary ? "Unnecessary command" : "Unsupported command";
        return QueuedCommand.Unnecessary(this, Detail is null ? $"{kind}, skipped" : $"{kind}, skipped: {Detail}");
    }
}
