using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Commands.ToolCommands;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Compensation;
using EpsilonCore.Planning;
using EpsilonCore.Scripting;
using EpsilonCore.Tests.Scripting;
using EpsilonCore.Tools;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Tools;

/// <summary>
/// Tests for <see cref="Tool"/>s: <see cref="AddToolCommand"/>, <see cref="SetActiveToolCommand"/>,
/// <see cref="SetToolOffsetCommand"/>, the <see cref="ToolOffset"/> compensation and the supported
/// <see cref="SupportedScripts.TOOL_CHANGE"/> script.
/// </summary>
public class ToolTests
{
    /// <summary>
    /// Id of the X axis of <see cref="TestMachines.Scara"/>.
    /// </summary>
    private const uint X = 0;

    /// <summary>
    /// An offset of 5 mm along X.
    /// </summary>
    private static readonly IImmutableDictionary<uint, Length> FiveAlongX =
        ImmutableDictionary<uint, Length>.Empty.Add(X, Length.FromMillimeters(5));

    /// <summary>
    /// A tool's entities must have been added, its number must be free and its offset must be of real linear axes.
    /// </summary>
    [Fact]
    public void AddingAToolChecksIt()
    {
        MachineStatePredicted machine = TestMachines.Scara();

        Assert.Equal(ErrorLevel.Error, Plan(machine, new AddToolCommand(new Tool(0, "Left")
        {
            Entities = ImmutableHashSet<EntityKey>.Empty.Add(new HeaterKey(4)),
        })).ErrorLevel);
        Assert.Equal(ErrorLevel.Error, Plan(machine, new AddToolCommand(new Tool(0, "Left")
        {
            Offset = ImmutableDictionary<uint, Length>.Empty.Add(9, Length.FromMillimeters(1)),
        })).ErrorLevel);

        MachineStatePredicted withTool = Apply(machine, new AddToolCommand(new Tool(2, "Left")
        {
            Entities = ImmutableHashSet<EntityKey>.Empty.Add(new BoardKey(0)),
        }));
        Assert.Equal("Left", withTool.Entities.Tools[2].Name);
        Assert.Equal(ErrorLevel.Error, Plan(withTool, new AddToolCommand(new Tool(2, "Right"))).ErrorLevel);
        Assert.Same(withTool.Entities.Tools[2], withTool.Entities.Find(new ToolKey(2)).Value);
    }

    /// <summary>
    /// Making a tool with an offset active moves nothing: the steppers stay where they are, and the axes' logical
    /// positions change by the offset (physical = logical − offset). Making no tool active takes the offset out again.
    /// </summary>
    [Fact]
    public void ChangingToolsMovesNothing()
    {
        MachineStatePredicted machine = Apply(TestMachines.ScaraWithDrivers(), new AddToolCommand(new Tool(1, "Right") { Offset = FiveAlongX }));
        (long, long) steppers = TestMachines.ScaraStepperSubsteps(machine);

        MachineStatePredicted active = Apply(machine, new SetActiveToolCommand(new ToolKey(1)));

        Assert.Equal(new ToolKey(1), active.ActiveToolId);
        Assert.Same(active.Entities.Tools[1], active.ActiveTool);
        Assert.Equal(45, active.Entities.AxesLinear[X].Pos!.Value.Millimeters, 9);
        Assert.Equal(10, active.Entities.AxesLinear[1].Pos!.Value.Millimeters, 9);
        Assert.Equal(steppers, TestMachines.ScaraStepperSubsteps(active));
        Assert.IsType<ToolOffset>(active.MotionSystem.CompositeKinematicSystem.Compensations[^1]);
        Assert.Equal(ErrorLevel.Unnecessary, Plan(active, new SetActiveToolCommand(new ToolKey(1))).ErrorLevel);

        MachineStatePredicted none = Apply(active, new SetActiveToolCommand(null));
        Assert.Null(none.ActiveToolId);
        Assert.Null(none.MotionSystem.CompositeKinematicSystem.ToolOffset);
        Assert.Equal(40, none.Entities.AxesLinear[X].Pos!.Value.Millimeters, 9);
        Assert.Equal(ErrorLevel.Error, Plan(none, new SetActiveToolCommand(new ToolKey(7))).ErrorLevel);
    }

    /// <summary>
    /// Changing the active tool's offset changes the logical positions at once; changing an idle tool's offset
    /// changes nothing else. Axes not given keep their offsets.
    /// </summary>
    [Fact]
    public void SettingAnOffsetUpdatesTheActiveTool()
    {
        MachineStatePredicted machine = Apply(TestMachines.Scara(),
            new AddToolCommand(new Tool(0, "Left") { Offset = FiveAlongX }),
            new AddToolCommand(new Tool(1, "Right")),
            new SetActiveToolCommand(new ToolKey(0)));

        MachineStatePredicted idle = Apply(machine, new SetToolOffsetCommand(1, FiveAlongX));
        Assert.Equal(45, idle.Entities.AxesLinear[X].Pos!.Value.Millimeters, 9);
        Assert.Equal(5, idle.Entities.Tools[1].Offset[X].Millimeters, 9);

        MachineStatePredicted moved = Apply(machine, new SetToolOffsetCommand(0, ImmutableDictionary<uint, Length>.Empty.Add(1, Length.FromMillimeters(-2))));
        Assert.Equal(45, moved.Entities.AxesLinear[X].Pos!.Value.Millimeters, 9);
        Assert.Equal(8, moved.Entities.AxesLinear[1].Pos!.Value.Millimeters, 9);
        Assert.Equal(2, moved.MotionSystem.CompositeKinematicSystem.ToolOffset!.Linear.Count);
        Assert.Equal(ErrorLevel.Unnecessary, Plan(machine, new SetToolOffsetCommand(0, FiveAlongX)).ErrorLevel);
    }

    /// <summary>
    /// Travel limits are checked where the carriage is, without the tool's offset: with a tool 30 mm along X, X can go
    /// to 75 mm (the carriage at 45 mm) though the axis stops at 60 mm.
    /// </summary>
    [Fact]
    public void TravelLimitsLeaveOutTheToolOffset()
    {
        MachineStatePredicted machine = Apply(TestMachines.Scara(),
            new AddToolCommand(new Tool(0, "Far") { Offset = ImmutableDictionary<uint, Length>.Empty.Add(X, Length.FromMillimeters(30)) }));
        MoveCommand move = MoveCommand.New(ImmutableDictionary<uint, Length>.Empty.Add(X, Length.FromMillimeters(75)),
            Speed.FromMillimetersPerSecond(20)).Value!;

        Assert.True(RunTimePreview.Estimate(machine, [move], _ => null).IsError);
        MachineStatePredicted active = Apply(machine, new SetActiveToolCommand(new ToolKey(0)));
        Result<Duration> moved = RunTimePreview.Estimate(active, [move], _ => null);
        Assert.True(moved.IsSuccess, moved.IsError ? moved.Exception.Message : null);
    }

    /// <summary>
    /// A tool change calls the old tool's free hook, the new tool's pre hook, makes it active and calls its post hook:
    /// per-tool hooks first, then generic ones with the tool as their argument, and missing ones not at all.
    /// </summary>
    [Fact]
    public void ToolChangeCallsItsHooksInOrder()
    {
        MachineStatePredicted machine = WithHooks(active: 0);

        IReadOnlyList<ICommand> commands = ToolChange(machine, 1);

        Assert.Collection(commands,
            command => Assert.Equal("ToolFree0", Assert.IsType<RunScriptCommand>(command).Name),
            command =>
            {
                RunScriptCommand pre = Assert.IsType<RunScriptCommand>(command);
                Assert.Equal(SupportedScripts.TOOL_PRE, pre.Name);
                Assert.Equal(1.0, pre.Arguments!["Tool"]);
            },
            command => Assert.Equal(new ToolKey(1), Assert.IsType<SetActiveToolCommand>(command).Tool),
            command => Assert.Equal("ToolPost1", Assert.IsType<RunScriptCommand>(command).Name));
    }

    /// <summary>
    /// Changing to the tool that is active does nothing, hooks included; changing to no tool (−1) only frees the old
    /// one; an unknown tool is an error.
    /// </summary>
    [Fact]
    public void ToolChangeSkipsTheSameToolAndPutsToolsAway()
    {
        MachineStatePredicted machine = WithHooks(active: 0);

        Assert.Empty(ToolChange(machine, 0));
        Assert.Collection(ToolChange(machine, -1),
            command => Assert.Equal("ToolFree0", Assert.IsType<RunScriptCommand>(command).Name),
            command => Assert.Null(Assert.IsType<SetActiveToolCommand>(command).Tool));
        Assert.True(SupportedScriptCommands.ToolChange(machine, Arguments(5), null).IsError);
        Assert.True(SupportedScriptCommands.ToolChange(machine, Arguments(0.5), null).IsError);
    }

    /// <summary>
    /// The embedded <see cref="SupportedScripts.TOOL_CHANGE"/> script compiles and enqueues the same commands.
    /// </summary>
    [Fact]
    public void ToolChangeScriptRuns()
    {
        MachineStatePredicted machine = WithHooks(active: null);

        Result<IReadOnlyList<ICommand>> enqueued = ScriptHarness.RunSupported(SupportedScripts.TOOL_CHANGE, machine,
            new Dictionary<string, object> { ["Tool"] = 1.0 });

        Assert.True(enqueued.IsSuccess, enqueued.IsError ? enqueued.Exception.Message : null);
        Assert.Equal(ToolChange(machine, 1).Select(command => command.Description), enqueued.Value!.Select(command => command.Description));
    }

    /// <summary>
    /// A tool change is estimated as the sum of its hooks' estimates.
    /// </summary>
    [Fact]
    public void ToolChangeIsEstimatedFromItsHooks()
    {
        MachineStatePredicted machine = WithHooks(active: 0);

        RunTimePreview preview = new(machine, [new RunScriptCommand(SupportedScripts.TOOL_CHANGE,
            ImmutableDictionary<string, object>.Empty.Add("Tool", 1.0))], _ => null);
        preview.Advance(TimeSpan.MaxValue);

        Assert.Null(preview.Error);
        Assert.Equal(2 + 3 + 4, preview.Total.Seconds, 9);
        Assert.Empty(preview.Warnings);
    }

    /// <summary>
    /// A SCARA machine with tools 0 and 1 and tool change hooks: <c>ToolFree0</c> (2 s), a generic
    /// <see cref="SupportedScripts.TOOL_PRE"/> with a <c>Tool</c> parameter (3 s) and <c>ToolPost1</c> (4 s), plus the
    /// supported scripts.
    /// </summary>
    /// <param name="active">The active tool, or null for none.</param>
    /// <returns>The machine.</returns>
    private static MachineStatePredicted WithHooks(uint? active)
    {
        MachineStatePredicted machine = Apply(TestMachines.Scara(),
            new AddToolCommand(new Tool(0, "Left")),
            new AddToolCommand(new Tool(1, "Right") { Offset = FiveAlongX }),
            new AddScriptCommand(Script("ToolFree0"), Duration.FromSeconds(2)),
            new AddScriptCommand(Script(SupportedScripts.TOOL_PRE, new ScriptParameter("Tool", typeof(double), "The tool", Required: true)), Duration.FromSeconds(3)),
            new AddScriptCommand(Script("ToolPost1"), Duration.FromSeconds(4)));
        foreach (ScriptDefinition supported in SupportedScripts.All)
            machine = Apply(machine, new AddScriptCommand(new TestScript(supported)));
        return active is uint id ? Apply(machine, new SetActiveToolCommand(new ToolKey(id))) : machine;
    }

    /// <summary>
    /// The commands of a tool change.
    /// </summary>
    /// <param name="machine">The machine at the call.</param>
    /// <param name="tool">The tool to change to.</param>
    /// <returns>The commands.</returns>
    private static IReadOnlyList<ICommand> ToolChange(MachineStatePredicted machine, double tool)
    {
        Result<IReadOnlyList<ICommand>> commands = SupportedScriptCommands.ToolChange(machine, Arguments(tool), null);
        Assert.True(commands.IsSuccess, commands.IsError ? commands.Exception.Message : null);
        return commands.Value!;
    }

    /// <summary>
    /// The bound arguments of a tool change.
    /// </summary>
    /// <param name="tool">The tool number.</param>
    /// <returns>The arguments.</returns>
    private static ScriptArguments Arguments(double tool) => ScriptArguments.Bind(
        SupportedScripts.All.Single(script => script.Name == SupportedScripts.TOOL_CHANGE),
        new Dictionary<string, object> { ["Tool"] = tool }).Value!;

    /// <summary>
    /// A registration-only script.
    /// </summary>
    /// <param name="name">Its name.</param>
    /// <param name="parameters">Its parameters.</param>
    /// <returns>The script.</returns>
    private static TestScript Script(string name, params ScriptParameter[] parameters) =>
        new(new ScriptDefinition(name, "return Result.Success;", [.. parameters]));

    /// <summary>
    /// Plans a command directly against a machine.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="command">The command.</param>
    /// <returns>The planned command.</returns>
    private static QueuedCommand Plan(MachineStatePredicted machine, ICommand command) => command.EnqueueCommandSpecific(machine);

    /// <summary>
    /// Plans commands that must succeed.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="commands">The commands.</param>
    /// <returns>The machine after them.</returns>
    private static MachineStatePredicted Apply(MachineStatePredicted machine, params ICommand[] commands)
    {
        foreach (ICommand command in commands)
        {
            QueuedCommand queued = Plan(machine, command);
            Assert.True(queued.ErrorLevel is ErrorLevel.Success or ErrorLevel.Warning, queued.DisplayMessage);
            machine = queued.ResultantMachine!;
        }
        return machine;
    }

    /// <summary>
    /// A compiled script for tests that only register scripts.
    /// </summary>
    /// <param name="Definition">The script.</param>
    private sealed record TestScript(ScriptDefinition Definition) : ICompiledScript;
}
