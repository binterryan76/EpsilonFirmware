using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Helpers;
using EpsilonCore.Planning;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Commands;

/// <summary>
/// Tests for <see cref="CommandSource"/> and the messages that name a command's source.
/// </summary>
public class CommandSourceTests
{
    /// <summary>
    /// A frame called from another describes the whole call stack, innermost first.
    /// </summary>
    [Fact]
    public void CallStacksAreDescribedInnermostFirst()
    {
        CommandSource print = CommandSource.File("print.gcode", 3);
        CommandSource purge = print.Call(CommandSourceKind.File, "purge.gcode", 12);

        Assert.Equal("line 12 of `purge.gcode`, called from line 3 of `print.gcode`", purge.ToString());
        Assert.Equal("the user interface", CommandSource.UserInterface.ToString());
        Assert.Equal("`home.cs`, called from the terminal",
            CommandSource.Terminal.Call(CommandSourceKind.Script, "home.cs").ToString());
    }

    /// <summary>
    /// The call stack gives the depth and finds a file already on it, as the script depth limit and the macro loop
    /// check need; moving to another line keeps the callers.
    /// </summary>
    [Fact]
    public void CallStacksGiveTheirDepthAndFindLoops()
    {
        CommandSource print = CommandSource.File("print.gcode", 3);
        CommandSource purge = print.Call(CommandSourceKind.File, "purge.gcode", 1).AtLine(5);

        Assert.Equal(1, print.Depth);
        Assert.Equal(2, purge.Depth);
        Assert.Equal(5u, purge.LineNumber);
        Assert.Same(print, purge.Caller);
        Assert.True(purge.Contains(CommandSourceKind.File, "PRINT.gcode"));
        Assert.False(purge.Contains(CommandSourceKind.Script, "print.gcode"));
        Assert.False(print.Contains(CommandSourceKind.File, "purge.gcode"));
    }

    /// <summary>
    /// <see cref="CommandSource.Here"/> takes the calling line from the compiler.
    /// </summary>
    [Fact]
    public void HereIsTheCallingLine()
    {
        CommandSource here = CommandSource.Here("test.cs");
        CommandSource next = CommandSource.Here("test.cs");

        Assert.Equal(CommandSourceKind.Script, here.Kind);
        Assert.Equal("test.cs", here.Name);
        Assert.True(here.LineNumber > 0);
        Assert.Equal(here.LineNumber + 1, next.LineNumber);
    }

    /// <summary>
    /// A logged command's message and a preview's error name its source.
    /// </summary>
    [Fact]
    public void MessagesNameTheSource()
    {
        CommandSource source = CommandSource.File("print.gcode", 7);
        MoveCommand outOfRange = MoveCommand.New(
            ImmutableDictionary<uint, Length>.Empty.Add(0, Length.FromMillimeters(90)).Add(1, Length.FromMillimeters(20)),
            Speed.FromMillimetersPerSecond(50), source: source).Value!;

        Assert.Contains($", line 7 of `print.gcode` - Refused: {outOfRange.Description}.",
            Helper.GetFormattedDisplayMessage(outOfRange, ErrorLevel.Error, "Refused"));
        Result<Duration> estimate = RunTimePreview.Estimate(TestMachines.Scara(), [outOfRange], _ => null);
        Assert.True(estimate.IsError);
        Assert.Contains("(line 7 of `print.gcode`)", estimate.Exception.Message);
    }
}
