using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Machines;
using EpsilonCore.Scripting;
using EpsilonScripting;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Tests.Scripting;

/// <summary>
/// Tests for the <see cref="ScriptRunner"/> and the supported scripts (<see cref="SupportedScripts"/>): which endstops
/// homing uses and how a mesh is probed.
/// </summary>
public class SupportedScriptTests
{
    /// <summary>
    /// Every supported script compiles, and the runner offers each of them for registering.
    /// </summary>
    [Fact]
    public void SupportedScriptsCompile()
    {
        foreach (ScriptDefinition definition in SupportedScripts.All)
        {
            Assert.Null(definition.Validate());
            Result<CompiledScript> compiled = ScriptHarness.Runner.Compile(definition);
            Assert.True(compiled.IsSuccess, compiled.IsError ? compiled.Exception.Message : null);
        }
        Assert.Equal(SupportedScripts.All.Select(script => script.Name),
            ScriptHarness.Runner.SupportedScripts.Select(script => script.Definition.Name));
    }

    /// <summary>
    /// A compile error is reported with its line, before anything is queued.
    /// </summary>
    [Fact]
    public void CompileErrorsNameTheirLine()
    {
        Result<EpsilonCore.Commands.ScriptCommands.AddScriptCommand> add =
            ScriptHarness.Runner.CreateAddScriptCommand("Broken", "int a = 1;\nint b = c;", path: "broken.cs");
        Assert.True(add.IsError);
        Assert.Contains("line 2 of `broken.cs`", add.Exception.Message);
    }

    /// <summary>
    /// A script fails by returning an error <see cref="Result"/> or throwing, and otherwise succeeds whatever it
    /// returns.
    /// </summary>
    [Fact]
    public void ScriptsFailByReturningAnErrorOrThrowing()
    {
        MachineStatePredicted machine = TestMachines.Empty();
        static ScriptDefinition Script(string code) => new("Test", code, []);

        Assert.True(ScriptHarness.Run(Script("return 5;"), machine).IsSuccess);
        Assert.True(ScriptHarness.Run(Script("return Result.Success;"), machine).IsSuccess);
        Result<IReadOnlyList<ICommand>> returned = ScriptHarness.Run(Script("return (Result)new ArgumentException(\"no\");"), machine);
        Assert.Equal("no", returned.Exception!.Message);
        Assert.Equal("thrown", ScriptHarness.Run(Script("throw new InvalidOperationException(\"thrown\");"), machine).Exception!.Message);
    }

    /// <summary>
    /// <c>ScriptGlobals.RegisterScript</c> compiles a script and enqueues its <see cref="EpsilonCore.Commands.ScriptCommands.AddScriptCommand"/>
    /// into the call's frame, tagged with the calling line; a compile error is returned and enqueues nothing.
    /// </summary>
    [Fact]
    public void ScriptsRegisterScripts()
    {
        MachineStatePredicted machine = TestMachines.Empty();
        ScriptDefinition registering = new("Registering", """
            return RegisterScript("Purge", "return Result.Success;",
                parameters: [new ScriptParameter("Length", typeof(Length), "Filament to push out", Length.FromMillimeters(30))]);
            """, []);

        Result<IReadOnlyList<ICommand>> enqueued = ScriptHarness.Run(registering, machine);

        Assert.True(enqueued.IsSuccess, enqueued.IsError ? enqueued.Exception.Message : null);
        EpsilonCore.Commands.ScriptCommands.AddScriptCommand add =
            Assert.IsType<EpsilonCore.Commands.ScriptCommands.AddScriptCommand>(Assert.Single(enqueued.Value!));
        Assert.Equal("Purge", add.Script.Definition.Name);
        Assert.Equal("Length", Assert.Single(add.Script.Definition.Parameters).Name);
        Assert.Equal(1u, add.Source!.LineNumber);

        ScriptDefinition broken = new("Registering", "return RegisterScript(\"Broken\", \"int b = c;\");", []);
        Result<IReadOnlyList<ICommand>> failed = ScriptHarness.Run(broken, machine);
        Assert.True(failed.IsError);
        Assert.Contains("Broken", failed.Exception!.Message);
    }

    /// <summary>
    /// <c>ScriptGlobals.RegisterGCodeScript</c> translates a G-code file once and enqueues the
    /// <see cref="EpsilonCore.Commands.ScriptCommands.AddScriptCommand"/> of a <see cref="GCodeScript"/> holding its
    /// commands; a file that doesn't translate is returned as an error and enqueues nothing. <c>RegisterScript</c>
    /// takes a constant estimate.
    /// </summary>
    [Fact]
    public void ScriptsRegisterGCodeScriptsAndEstimates()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"epsilon-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            string hook = Path.Combine(folder, "tfree0.gcode");
            string broken = Path.Combine(folder, "broken.gcode");
            File.WriteAllText(hook, "G4 P100\nG4 P200\n");
            File.WriteAllText(broken, "G4 P100\nG1 X\"oops\n");
            MachineStatePredicted machine = TestMachines.Empty();
            string Quote(string path) => path.Replace("\\", "\\\\");

            Result<IReadOnlyList<ICommand>> enqueued = ScriptHarness.Run(new ScriptDefinition("Registering", $$"""
                Result gcode = RegisterGCodeScript("ToolFree0", "{{Quote(hook)}}");
                if (gcode.IsError)
                    return gcode;
                return RegisterScript("Purge", "return Result.Success;", estimate: Duration.FromSeconds(4));
                """, []), machine);

            Assert.True(enqueued.IsSuccess, enqueued.IsError ? enqueued.Exception.Message : null);
            Assert.Equal(2, enqueued.Value!.Count);
            ScriptDefinition free = Assert.IsType<EpsilonCore.Commands.ScriptCommands.AddScriptCommand>(enqueued.Value[0]).Script.Definition;
            Assert.True(free.IsGCode);
            Assert.Equal("ToolFree0", free.Name);
            Assert.Equal(2, free.GCodeCommands!.Value.Length);
            Assert.Equal(0.3, free.Estimate!(machine, ScriptArguments.None).Seconds, 6);
            EpsilonCore.Commands.ScriptCommands.AddScriptCommand purge =
                Assert.IsType<EpsilonCore.Commands.ScriptCommands.AddScriptCommand>(enqueued.Value[1]);
            Assert.Equal(4, purge.Estimate!(machine, ScriptArguments.None).Seconds);

            Result<IReadOnlyList<ICommand>> failed = ScriptHarness.Run(new ScriptDefinition("Registering",
                $"return RegisterGCodeScript(\"Broken\", \"{Quote(broken)}\");", []), machine);
            Assert.True(failed.IsError);
            Assert.Contains("line 2", failed.Exception!.Message);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// A SCARA arm's endstops home its actuators, so homing either of its axes homes both joints.
    /// </summary>
    [Fact]
    public void HomingOneScaraAxisHomesBothJoints()
    {
        MachineStatePredicted machine = TestMachines.Build(TestMachines.ScaraWithEndstopsSetupCommands());

        foreach (uint axis in (uint[])[0, 1])
        {
            Result<IReadOnlyList<ICommand>> commands = Home(machine, machine.Entities.AxesLinear[axis].Name);
            Assert.True(commands.IsSuccess, commands.IsError ? commands.Exception.Message : null);
            MoveIntoEndstopsCommand homing = Assert.IsType<MoveIntoEndstopsCommand>(Assert.Single(commands.Value!));
            Assert.Equal<uint>([0, 1], homing.EndstopIdsToHomeTo);
            Assert.Equal("`Home.cs`", homing.Source?.ToString());
        }
    }

    /// <summary>
    /// Homing everything homes each kinematics that has endstops, and an axis without an endstop, or that doesn't
    /// exist, can't be homed.
    /// </summary>
    [Fact]
    public void HomeAllHomesAxesWithEndstopsAndRefusesAxesWithout()
    {
        // The SCARA arm here has no endstops; Z has endstop 0.
        MachineStatePredicted machine = TestMachines.Build(TestMachines.ScaraWithZSetupCommands());

        Result<IReadOnlyList<ICommand>> all = Home(machine, null);
        Assert.True(all.IsSuccess, all.IsError ? all.Exception.Message : null);
        MoveIntoEndstopsCommand homing = Assert.IsType<MoveIntoEndstopsCommand>(Assert.Single(all.Value!));
        Assert.Equal<uint>([0], homing.EndstopIdsToHomeTo);

        Assert.True(Home(machine, "z").IsSuccess);
        Assert.True(Home(machine, machine.Entities.AxesLinear[0].Name).IsError);
        Assert.True(Home(machine, "Q").IsError);
    }

    /// <summary>
    /// The probing script goes up, then moves the probe over each point (snaking), probes and goes up again, and ends
    /// by building the mesh.
    /// </summary>
    [Fact]
    public void ProbeMeshProbesEveryPoint()
    {
        MachineStatePredicted machine = TestMachines.Build(TestMachines.ScaraWithZSetupCommands());

        Result<IReadOnlyList<ICommand>> result = ScriptHarness.RunSupported(SupportedScripts.PROBE_MESH, machine, new Dictionary<string, object>
        {
            ["MinX"] = Length.FromMillimeters(30),
            ["MaxX"] = Length.FromMillimeters(40),
            ["MinY"] = Length.Zero,
            ["MaxY"] = Length.FromMillimeters(10),
            ["CountX"] = 2,
            ["CountY"] = 2,
            ["Clearance"] = Length.FromMillimeters(2),
            ["LiftSpeed"] = Speed.FromMillimetersPerSecond(5),
        });
        Assert.True(result.IsSuccess, result.IsError ? result.Exception.Message : null);
        IReadOnlyList<ICommand> commands = result.Value!;

        Assert.Equal(1 + (4 * 3) + 1, commands.Count);
        Assert.Equal(4, commands.Count(command => command is ProbeCommand));
        BuildBedMeshCommand build = Assert.IsType<BuildBedMeshCommand>(commands[^1]);
        Assert.Equal((2, 2, 30.0, 10.0), (build.CountX, build.CountY, build.MinX.Millimeters, build.MaxY.Millimeters));
        MoveCommand[] overPoints = [.. commands.Where((command, i) => i + 1 < commands.Count && commands[i + 1] is ProbeCommand).Cast<MoveCommand>()];
        Assert.Equal([25.0, 35.0, 35.0, 25.0], overPoints.Select(move => move.PositionsLinear[0].Millimeters));
        Assert.Equal([0.0, 0.0, 10.0, 10.0], overPoints.Select(move => move.PositionsLinear[1].Millimeters));
    }

    /// <summary>
    /// Runs the homing script.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="axes">The axes argument, or null to leave it out (every axis).</param>
    /// <returns>The commands it enqueued, or why it failed.</returns>
    private static Result<IReadOnlyList<ICommand>> Home(MachineStatePredicted machine, string? axes) =>
        ScriptHarness.RunSupported(SupportedScripts.HOME, machine,
            axes is null ? null : new Dictionary<string, object> { ["Axes"] = axes });
}
