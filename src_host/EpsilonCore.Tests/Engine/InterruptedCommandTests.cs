using EpsilonCore.Engine;

namespace EpsilonCore.Tests.Engine;

/// <summary>
/// Tests <see cref="InterruptedCommand.IsSplit"/>: whether the boards of a command spanning several of them finished
/// different amounts of it.
/// </summary>
public class InterruptedCommandTests
{
    /// <summary>
    /// A command split across boards 0 (message 7 pending) and 1 (message 3 pending).
    /// </summary>
    private static readonly InterruptedCommand Command = new("Move", new Dictionary<uint, ulong?> { [0] = 7, [1] = 3 });

    /// <summary>
    /// If every board finished its part, or none did, the boards agree.
    /// </summary>
    [Fact]
    public void BoardsThatAgreeAreNotSplit()
    {
        Assert.False(Command.IsSplit(board => board == 0 ? 7ul : 5ul));
        Assert.False(Command.IsSplit(board => board == 0 ? 6ul : 2ul));
        Assert.False(Command.IsSplit(_ => null));
    }

    /// <summary>
    /// If one board finished its part and another didn't, the command is split.
    /// </summary>
    [Fact]
    public void BoardsThatDisagreeAreSplit()
    {
        Assert.True(Command.IsSplit(board => board == 0 ? 7ul : 2ul));
        Assert.True(Command.IsSplit(board => board == 0 ? null : 3ul));
    }

    /// <summary>
    /// A board whose messages had all completed when the command was discarded counts as finished.
    /// </summary>
    [Fact]
    public void BoardsWithNothingPendingFinished()
    {
        InterruptedCommand command = new("Move", new Dictionary<uint, ulong?> { [0] = null, [1] = 3 });
        Assert.True(command.IsSplit(_ => 2ul));
        Assert.False(command.IsSplit(_ => 3ul));
    }
}
