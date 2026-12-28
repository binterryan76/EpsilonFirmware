using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonCore.Planning;
using EpsilonCore.Scripting;
using EpsilonGCodeInterpreter;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Scripting;

/// <summary>
/// Tests for script estimates in the run-time preview (<see cref="ScriptDefinition.Estimate"/>) and for G-code
/// scripts (<see cref="GCodeScript"/>) without an engine.
/// </summary>
public class ScriptEstimateTests
{
    /// <summary>
    /// A script registered with a constant estimate counts as that long, with no warning.
    /// </summary>
    [Fact]
    public void ConstantEstimatesCount()
    {
        MachineStatePredicted machine = Register(TestMachines.Scara(), new AddScriptCommand(CSharp("Purge"), Duration.FromSeconds(5)));

        RunTimePreview preview = Preview(machine, new RunScriptCommand("Purge"), new RunScriptCommand("Purge"));

        Assert.Equal(10, preview.Total.Seconds, 9);
        Assert.Empty(preview.Warnings);
    }

    /// <summary>
    /// An estimate gets the machine at the call and the call's arguments, with defaults filled in.
    /// </summary>
    [Fact]
    public void EstimatesGetTheStateAndArguments()
    {
        ScriptDefinition definition = new("Purge", "", [new ScriptParameter("Length", typeof(Length), "Filament to push out", Length.FromMillimeters(30))]);
        MachineStatePredicted machine = Register(TestMachines.Scara(), new AddScriptCommand(new TestScript(definition),
            Estimate: (state, args) => Duration.FromSeconds(args.Get<Length>("Length").Value.Millimeters / 10 + state.Entities.AxesLinear.Count)));

        RunTimePreview preview = Preview(machine,
            new RunScriptCommand("Purge"),
            new RunScriptCommand("Purge", ImmutableDictionary<string, object>.Empty.Add("Length", Length.FromMillimeters(50))));

        Assert.Equal((3 + 2) + (5 + 2), preview.Total.Seconds, 9);
    }

    /// <summary>
    /// A script without an estimate counts as zero, with one warning naming it however often it is called.
    /// </summary>
    [Fact]
    public void MissingEstimatesWarn()
    {
        MachineStatePredicted machine = Register(TestMachines.Scara(), new AddScriptCommand(CSharp("Purge")));

        RunTimePreview preview = Preview(machine, new RunScriptCommand("Purge"), new RunScriptCommand("Purge"));

        Assert.Equal(0, preview.Total.Seconds);
        Assert.Contains("'Purge'", Assert.Single(preview.Warnings));
    }

    /// <summary>
    /// The engine's planner doesn't count script calls (it estimates their commands when they run).
    /// </summary>
    [Fact]
    public void TheEnginesEstimatorSkipsScripts()
    {
        MachineStatePredicted machine = Register(TestMachines.Scara(), new AddScriptCommand(CSharp("Purge"), Duration.FromSeconds(5)));
        RunScriptCommand call = new("Purge");
        RunTimeEstimator estimator = new(_ => null) { EstimateScripts = false };

        estimator.Estimate(call.EnqueueCommandSpecific(machine));

        Assert.Equal(0, estimator.Total.Seconds);
    }

    /// <summary>
    /// A G-code script's default estimate previews its commands against the machine at the call.
    /// </summary>
    [Fact]
    public void GCodeScriptsEstimateTheirCommands()
    {
        MachineStatePredicted machine = Register(TestMachines.Scara(), new AddScriptCommand(GCode("Pause", "G4 P1500\nG4 S2\n")));

        RunTimePreview preview = Preview(machine, new RunScriptCommand("Pause"));

        Assert.Equal(3.5, preview.Total.Seconds, 6);
        Assert.Empty(preview.Warnings);
    }

    /// <summary>
    /// A G-code script that calls a script with no estimate passes the warning up to the preview, and one that calls
    /// itself stops at the depth limit with a warning instead of recursing forever.
    /// </summary>
    [Fact]
    public void NestedWarningsReachThePreview()
    {
        MachineStatePredicted machine = Register(TestMachines.Scara(),
            new AddScriptCommand(CSharp("Purge")),
            new AddScriptCommand(GCode("Prime", "M98 P\"Purge\"\nG4 P100\n")),
            new AddScriptCommand(GCode("Loop", "G4 P1\nM98 P\"Loop\"\n")));

        RunTimePreview primed = Preview(machine, new RunScriptCommand("Prime"));
        RunTimePreview looped = Preview(machine, new RunScriptCommand("Loop"));

        Assert.Equal(0.1, primed.Total.Seconds, 6);
        Assert.Contains("'Purge'", Assert.Single(primed.Warnings));
        Assert.Equal(0.001 * Constants.MAX_SCRIPT_CALL_DEPTH, looped.Total.Seconds, 6);
        Assert.Contains(looped.Warnings, warning => warning.Contains("deep"));
    }

    /// <summary>
    /// <see cref="SupportedScripts.HOME"/> is estimated by previewing its homing commands.
    /// </summary>
    [Fact]
    public void HomeIsEstimatedFromItsHomingCommands()
    {
        MachineStatePredicted machine = WithSupportedScripts(TestMachines.Build(TestMachines.ScaraWithEndstopsSetupCommands()));
        Duration homing = RunTimePreview.Estimate(machine, [new MoveIntoEndstopsCommand([0, 1])], _ => null).Value;

        RunTimePreview preview = Preview(machine, new RunScriptCommand(SupportedScripts.HOME));

        Assert.True(homing.Seconds > 0);
        Assert.Equal(homing.Seconds, preview.Total.Seconds, 9);
        Assert.Empty(preview.Warnings);
    }

    /// <summary>
    /// <see cref="SupportedScripts.PROBE_MESH"/> is estimated by previewing its moves and probes, so it takes longer
    /// than its probes alone.
    /// </summary>
    [Fact]
    public void ProbeMeshIsEstimatedFromItsCommands()
    {
        MachineStatePredicted machine = WithSupportedScripts(TestMachines.Build(TestMachines.ScaraWithZSetupCommands()));
        Duration probe = RunTimePreview.Estimate(machine, [new ProbeCommand(0)], _ => null).Value;

        RunTimePreview preview = Preview(machine, new RunScriptCommand(SupportedScripts.PROBE_MESH, ImmutableDictionary<string, object>.Empty
            .Add("MinX", Length.FromMillimeters(30)).Add("MaxX", Length.FromMillimeters(40))
            .Add("MinY", Length.Zero).Add("MaxY", Length.FromMillimeters(10))
            .Add("CountX", 2.0).Add("CountY", 2.0)));

        Assert.Empty(preview.Warnings);
        Assert.True(preview.Total > probe * 4, $"{preview.Total} isn't more than four probes of {probe}");
    }

    /// <summary>
    /// A G-code script's commands are bound with their call stack under the call: "line 2 of `hook.gcode`, called
    /// from line 3 of `print.gcode`".
    /// </summary>
    [Fact]
    public void GCodeScriptCommandsAreCalledFromTheCall()
    {
        GCodeScript script = GCode("Hook", "G4 P1\nG4 P2\n", "hook.gcode");
        IUnboundCommand second = script.Definition.GCodeCommands!.Value[1].WithCaller(CommandSource.File("print.gcode", 3));

        ICommand bound = Assert.Single(second.Bind(TestMachines.Scara()).Value!);

        Assert.Equal("line 2 of `hook.gcode`, called from line 3 of `print.gcode`", second.Source!.ToString());
        Assert.Equal(second.Source, bound.Source);
    }

    /// <summary>
    /// A G-code script can't declare parameters.
    /// </summary>
    [Fact]
    public void GCodeScriptsHaveNoParameters()
    {
        ScriptDefinition definition = GCode("Hook", "G4 P1\n").Definition with
        {
            Parameters = [new ScriptParameter("Tool", typeof(double), "The tool", 0.0)],
        };

        Assert.Contains("parameters", definition.Validate());
    }

    /// <summary>
    /// Registers scripts on a machine by planning their commands directly.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="commands">The <see cref="AddScriptCommand"/>s.</param>
    /// <returns>The machine with the scripts.</returns>
    private static MachineStatePredicted Register(MachineStatePredicted machine, params AddScriptCommand[] commands)
    {
        foreach (AddScriptCommand command in commands)
        {
            QueuedCommand queued = command.EnqueueCommandSpecific(machine);
            Assert.True(queued.ErrorLevel == ErrorLevel.Success, queued.DisplayMessage);
            machine = queued.ResultantMachine!;
        }
        return machine;
    }

    /// <summary>
    /// Registers the supported scripts with their estimates.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>The machine with them.</returns>
    private static MachineStatePredicted WithSupportedScripts(MachineStatePredicted machine) =>
        Register(machine, [.. SupportedScripts.All.Select(definition => new AddScriptCommand(new TestScript(definition)))]);

    /// <summary>
    /// Previews commands to the end.
    /// </summary>
    /// <param name="machine">The machine before them.</param>
    /// <param name="commands">The commands.</param>
    /// <returns>The finished preview, which must have no error.</returns>
    private static RunTimePreview Preview(MachineStatePredicted machine, params ICommand[] commands)
    {
        RunTimePreview preview = new(machine, commands, _ => null);
        preview.Advance(TimeSpan.MaxValue);
        Assert.Null(preview.Error);
        return preview;
    }

    /// <summary>
    /// A C# script with no code and no parameters, as a registration needs one.
    /// </summary>
    /// <param name="name">Its name.</param>
    /// <returns>The script.</returns>
    private static TestScript CSharp(string name) => new(new ScriptDefinition(name, "return Result.Success;", []));

    /// <summary>
    /// Translates G-code into a script.
    /// </summary>
    /// <param name="name">Its name.</param>
    /// <param name="gcode">Its G-code.</param>
    /// <param name="path">Its file, or null to use its name.</param>
    /// <returns>The script.</returns>
    private static GCodeScript GCode(string name, string gcode, string? path = null)
    {
        Result<IReadOnlyList<IUnboundCommand>> commands = GCodeInterpreter.Translate(gcode, CommandSource.File(path ?? $"{name}.gcode"));
        Assert.True(commands.IsSuccess, commands.IsError ? commands.Exception.Message : null);
        return GCodeScript.Create(name, gcode, commands.Value!, path);
    }

    /// <summary>
    /// A compiled script for tests that only register scripts and never run them.
    /// </summary>
    /// <param name="Definition">The script.</param>
    private sealed record TestScript(ScriptDefinition Definition) : ICompiledScript;
}
