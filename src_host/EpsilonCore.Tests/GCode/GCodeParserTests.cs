using EpsilonCore.Commands;
using EpsilonGCodeInterpreter;
using EpsilonGCodeInterpreter.Parsing;
using EpsilonGCodeInterpreter.Schema;
using GenericHelpers;

namespace EpsilonCore.Tests.GCode;

/// <summary>
/// The G-code syntax of <c>G-code Syntax.md</c>: comments, line numbers, strings, glued and named words, units and the
/// order in which a letter group is resolved.
/// </summary>
public class GCodeParserTests
{
    /// <summary>
    /// Parses a line that must be valid.
    /// </summary>
    /// <param name="line">The line.</param>
    /// <returns>It, parsed.</returns>
    private static ParsedLine Parse(string line)
    {
        Result<ParsedLine> parsed = LineParser.Parse(line, GCodeSchema.Default);
        Assert.True(parsed.IsSuccess, parsed.IsError ? parsed.Exception.Message : "");
        return parsed.Value!;
    }

    /// <summary>
    /// Parses a line that must be invalid.
    /// </summary>
    /// <param name="line">The line.</param>
    /// <returns>The error message.</returns>
    private static string Fails(string line)
    {
        Result<ParsedLine> parsed = LineParser.Parse(line, GCodeSchema.Default);
        Assert.True(parsed.IsError, $"'{line}' parsed");
        return parsed.Exception.Message;
    }

    /// <summary>
    /// Empty lines, comments and line numbers alone have no commands; a comment ends a line.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("; a comment")]
    [InlineData("N10")]
    [InlineData("N10 ; numbered")]
    public void LinesWithoutCommands(string line) => Assert.Empty(Parse(line).Commands);

    /// <summary>
    /// Classic words may be glued; numbers lose leading zeros in command names; names ignore case.
    /// </summary>
    [Fact]
    public void ClassicWordsMayBeGlued()
    {
        ParsedCommand move = Assert.Single(Parse("g01X10Y-2.5F3000").Commands);

        Assert.Equal("G1", move.Definition.Name);
        Assert.Equal(["X", "Y"], move.AxisWords.Select(word => word.Name));
        Assert.Equal([10, -2.5], move.AxisWords.Select(word => word.Number));
        Assert.Equal(3000, move.Parameter("F")!.Number);
    }

    /// <summary>
    /// A command with a fraction keeps it: M862.1 is its own command.
    /// </summary>
    [Fact]
    public void CommandFractionsAreKept() => Assert.Equal("M862.1", Assert.Single(Parse("M862.1 P0.4").Commands).Definition.Name);

    /// <summary>
    /// Named words take values after '=', with whitespace allowed around it, and must be separated by whitespace.
    /// </summary>
    [Fact]
    public void NamedWords()
    {
        ParsedCommand move = Assert.Single(Parse("MOVE X=10 SPEED = 50").Commands);

        Assert.Equal("G1", move.Definition.Name);
        Assert.Equal(50, move.Parameter("SPEED")!.Number);
        Assert.Contains("separated by whitespace", Fails("G4 TIME=5P1"));
    }

    /// <summary>
    /// Units may be glued to their number or come after whitespace; units are case-sensitive and must fit the
    /// parameter.
    /// </summary>
    [Fact]
    public void Units()
    {
        ParsedCommand move = Assert.Single(Parse("G1 X10mm Y2 in F30 mm/s").Commands);

        Assert.Equal(["mm", "in"], move.AxisWords.Select(word => word.Unit));
        Assert.Equal([false, true], move.AxisWords.Select(word => word.UnitSeparate));
        Assert.Equal("mm/s", move.Parameter("F")!.Unit);
        Assert.Contains("Unknown unit 'Mm'", Fails("G1 X10Mm"));
        Assert.Contains("isn't a unit of Speed", Fails("G1 F30s"));
    }

    /// <summary>
    /// Several commands may share a line; each keeps its own words.
    /// </summary>
    [Fact]
    public void SeveralCommandsOnALine()
    {
        ParsedLine line = Parse("N7 G91 G1 X1 M400 ; go");

        Assert.Equal(7u, line.LineNumber);
        Assert.Equal(["G91", "G1", "M400"], line.Commands.Select(command => command.Definition.Name));
        Assert.Equal("G1 X1", line.Commands[1].Text);
    }

    /// <summary>
    /// <c>T</c>'s number, sign included, is its TOOL parameter; a T word that is a parameter of the command before it
    /// (<c>M104 T1</c>) stays one, and otherwise starts a tool change.
    /// </summary>
    [Fact]
    public void ToolNumbersAreParameters()
    {
        ParsedLine line = Parse("T-1 T02 M104 T1 S200 M6");

        Assert.Equal(["T", "T", "M104", "M6"], line.Commands.Select(command => command.Definition.Name));
        Assert.Equal(-1, line.Commands[0].Parameter("TOOL")!.Number);
        Assert.Equal(2, line.Commands[1].Parameter("TOOL")!.Number);
        Assert.Equal(1, line.Commands[2].Parameter("T")!.Number);
        Assert.Equal(1, Parse("TOOL_CHANGE TOOL=1").Commands[0].Parameter("TOOL")!.Number);
        Assert.Contains("T has no parameter 'mm'", Fails("T1mm"));
    }

    /// <summary>
    /// LINE wins over N; line numbers only start a line.
    /// </summary>
    [Fact]
    public void LineNumbers()
    {
        Assert.Equal(50u, Parse("N10 LINE=50 G4").LineNumber);
        Assert.Equal(12u, Parse("N12G4").LineNumber);
        Assert.Contains("must start the line", Fails("G4 N10"));
    }

    /// <summary>
    /// Strings take the four escapes and no others.
    /// </summary>
    [Fact]
    public void Strings()
    {
        ParsedCommand call = Assert.Single(Parse("M98 P\"a \\\"b\\\" \\\\ c;d\" ; comment").Commands);

        Assert.Equal("a \"b\" \\ c;d", call.Parameter("P")!.Text);
        Assert.Contains("Unknown escape", Fails("M98 P\"\\q\""));
        Assert.Contains("no closing quote", Fails("M98 P\"open"));
    }

    /// <summary>
    /// A command may take the rest of its line as one string, up to a comment.
    /// </summary>
    [Fact]
    public void RestOfLine() => Assert.Equal("Printing X10 now", Assert.Single(Parse("M117 Printing X10 now ; done").Commands).RestOfLine);

    /// <summary>
    /// A line must start with a command; unknown commands and words are errors.
    /// </summary>
    [Fact]
    public void Errors()
    {
        Assert.Contains("must start with a command", Fails("X10"));
        Assert.Contains("Unknown command G2", Fails("G2 X10"));
        Assert.Contains("Unknown command M9999", Fails("G1 X1 M9999"));
        Assert.Contains("has no parameter 'Q'", Fails("G4 Q1"));
        Assert.Contains("needs a value", Fails("G1 X"));
        Assert.Contains("given twice", Fails("G4 P1 P2"));
        Assert.Contains("without digits", Fails("G1 X-"));
        Assert.Contains("Unexpected '('", Fails("G1 (comment)"));
    }

    /// <summary>
    /// Valueless letter groups of a command that takes optional axis values stay one axis word, split when bound.
    /// </summary>
    [Fact]
    public void LetterGroupsAreAxisWords() =>
        Assert.Equal("XY", Assert.Single(Assert.Single(Parse("G28 XY").Commands).AxisWords).Name);

    /// <summary>
    /// A command whose parameters are ignored swallows the rest of its line.
    /// </summary>
    [Fact]
    public void IgnoredParameters() => Assert.Single(Parse("M73 P50 R10 \"x;y\" ; progress").Commands);

    /// <summary>
    /// Translating names the line of the first error and fails the whole program; line number words name lines.
    /// </summary>
    [Fact]
    public void TranslatingNamesTheLine()
    {
        Result<IReadOnlyList<IUnboundCommand>> result = GCodeInterpreter.Translate("G21\nG1 X1 ZZ\n", CommandSource.File("print.gcode"));

        Assert.True(result.IsError);
        Assert.Contains("line 2 of `print.gcode`", result.Exception.Message);

        Result<IReadOnlyList<IUnboundCommand>> numbered = GCodeInterpreter.Translate("N40 G21 G90", CommandSource.File("print.gcode"));
        Assert.True(numbered.IsSuccess);
        Assert.All(numbered.Value!, command => Assert.Equal(40u, command.Source!.LineNumber));
    }

    /// <summary>
    /// A macro is expanded in place, its lines calling from the calling line; a macro that calls itself is an error.
    /// </summary>
    [Fact]
    public void MacrosExpandInPlace()
    {
        Dictionary<string, string> files = new()
        {
            ["main.gcode"] = "G21\nM98 P\"purge.gcode\"\nG90",
            ["purge.gcode"] = "G91\nG4 P10",
            ["loop.gcode"] = "M98 P\"loop.gcode\"",
        };
        GCodeOptions options = new(path => files.TryGetValue(path, out string? text) ? text : new FileNotFoundException(path));

        Result<IReadOnlyList<IUnboundCommand>> result = GCodeInterpreter.TranslateFile("main.gcode", null, options);

        Assert.True(result.IsSuccess, result.IsError ? result.Exception.Message : "");
        Assert.Equal(["G21", "G91", "G4 P10", "G90"], result.Value!.Select(command => command.Description));
        Assert.Equal("line 2 of `purge.gcode`, called from line 2 of `main.gcode`", result.Value![2].Source!.ToString());
        Result<IReadOnlyList<IUnboundCommand>> loop = GCodeInterpreter.TranslateFile("loop.gcode", null, options);
        Assert.True(loop.IsError);
        Assert.Contains("calls itself", loop.Exception.Message);
    }
}
