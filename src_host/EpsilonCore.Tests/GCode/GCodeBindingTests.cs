using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.ProgramCommands;
using EpsilonCore.Commands.QueueableCommands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Commands.ThermalCommands;
using EpsilonCore.Commands.ToolCommands;
using EpsilonCore.Extrusion;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Compensation;
using EpsilonCore.Planning;
using EpsilonCore.Scripting;
using EpsilonCore.Thermal;
using EpsilonCore.Tools;
using EpsilonGCodeInterpreter;
using System.Collections.Immutable;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Tests.GCode;

/// <summary>
/// Binding translated G-code against machine states: units and unit sets, positioning modes, program offsets, heaters,
/// fans, scripts and the errors that only the machine can tell.
/// </summary>
public class GCodeBindingTests
{
    /// <summary>
    /// The id of the filament axis of <see cref="Printer"/>.
    /// </summary>
    private const uint E_AXIS = 3;

    /// <summary>
    /// The id of the second filament axis of <see cref="ToolPrinter"/>.
    /// </summary>
    private const uint E1_AXIS = 4;

    /// <summary>
    /// The key of fan 0.
    /// </summary>
    private static readonly IoDeviceKey Fan = new(IoDeviceType.Fan, 0);

    /// <summary>
    /// A homed SCARA printer: X, Y (the arm), Z, an extruder E, a hotend and a bed with their temperature controllers,
    /// and fan 0 on a digital output.
    /// </summary>
    private static readonly MachineStatePredicted Printer = BuildPrinter();

    /// <summary>
    /// What became of each command a program bound to, in order.
    /// </summary>
    /// <param name="Kind">Whether it was planned, skipped or invalid.</param>
    /// <param name="Command">The bound command (for an invalid one that didn't bind, a placeholder).</param>
    /// <param name="Error">Why it is invalid, or null.</param>
    private sealed record Bound(PlanStepKind Kind, ICommand Command, string? Error);

    /// <summary>
    /// Translates G-code and plans it on a machine, as the engine's planner does.
    /// </summary>
    /// <param name="gcode">The program.</param>
    /// <param name="state">The machine, or null for <see cref="Printer"/>.</param>
    /// <returns>Each bound command and the planner's state afterwards.</returns>
    private static (IReadOnlyList<Bound> Commands, MachineStatePredicted State) Run(string gcode, MachineStatePredicted? state = null)
    {
        Result<IReadOnlyList<IUnboundCommand>> translated = GCodeInterpreter.Translate(gcode, CommandSource.File("test.gcode"));
        Assert.True(translated.IsSuccess, translated.IsError ? translated.Exception.Message : "");
        MotionPlanner planner = new(state ?? Printer);
        List<Bound> bound = [];
        foreach (IUnboundCommand command in translated.Value!)
            foreach (PlanStep step in planner.Plan(command))
                bound.Add(new Bound(step.Kind, step.QueuedCommand.Command, step.Error));
        planner.Flush();
        return (bound, planner.State);
    }

    /// <summary>
    /// The planned commands of a program, which must all plan.
    /// </summary>
    /// <param name="gcode">The program.</param>
    /// <returns>The planned commands.</returns>
    private static IReadOnlyList<ICommand> Planned(string gcode)
    {
        (IReadOnlyList<Bound> commands, _) = Run(gcode);
        Assert.All(commands, command => Assert.True(command.Kind != PlanStepKind.Invalid, command.Error));
        return [.. commands.Where(command => command.Kind == PlanStepKind.Planned).Select(command => command.Command)];
    }

    /// <summary>
    /// The error of the one invalid command of a program.
    /// </summary>
    /// <param name="gcode">The program.</param>
    /// <returns>The error.</returns>
    private static string Invalid(string gcode) =>
        Assert.Single(Run(gcode).Commands, command => command.Kind == PlanStepKind.Invalid).Error!;

    /// <summary>
    /// A linear axis's position.
    /// </summary>
    /// <param name="state">The machine.</param>
    /// <param name="axisId">The axis.</param>
    /// <returns>Its position in millimetres.</returns>
    private static double Mm(MachineStatePredicted state, uint axisId) => state.Entities.AxesLinear[axisId].Pos!.Value.Millimeters;

    /// <summary>
    /// G1 sets the feed rate then moves; plain numbers are millimetres, or inches after G20; explicit units win.
    /// </summary>
    [Fact]
    public void MovesUseTheUnitSet()
    {
        (IReadOnlyList<Bound> commands, MachineStatePredicted state) = Run("G1 X20 Y5 F600\nG20\nG1 Z0.5\nG1 X1cm");

        Assert.IsType<SetFeedrateCommand>(commands[0].Command);
        Assert.Equal(10, ((SetFeedrateCommand)commands[0].Command).FeedRate.MillimetersPerSecond, 9);
        Assert.Equal(12.7, Mm(state, TestMachines.Z_AXIS), 9);
        Assert.Equal(10, Mm(state, 0), 9);
        Assert.Equal(5, Mm(state, 1), 9);
        Assert.Equal(UnitSet.Imperial, state.ProgramModes.UnitSet);
    }

    /// <summary>
    /// G91 makes axis words distances (extrusion too), M82 makes extrusion absolute again, and G90 makes both
    /// absolute.
    /// </summary>
    [Fact]
    public void PositioningModes()
    {
        (_, MachineStatePredicted state) = Run("G91\nG1 X-2 E1 F600\nG1 X-2 E1\nM82\nG1 E5\nG90\nG1 Z3");

        Assert.Equal(36, Mm(state, 0), 9);
        Assert.Equal(5, Mm(state, E_AXIS), 9);
        Assert.Equal(3, Mm(state, TestMachines.Z_AXIS), 9);
        Assert.True(state.ProgramModes.AbsoluteAxes);
        Assert.True(state.ProgramModes.AbsoluteExtrusion);
    }

    /// <summary>
    /// A G1 without a feed rate is an error, and a move to where the axes are is left out.
    /// </summary>
    [Fact]
    public void FeedRatesAndEmptyMoves()
    {
        Assert.Contains("no feed rate", Invalid("G1 X20"));
        IReadOnlyList<ICommand> planned = Planned("G1 X40 Y10 F600");
        Assert.IsType<SetFeedrateCommand>(Assert.Single(planned));
    }

    /// <summary>
    /// G92 makes axes read as the given positions without moving: later absolute moves count from there, travel limits
    /// still apply where the axes really are, and G92 E0 resets the extruder. G28 removes the offsets of what it homes.
    /// </summary>
    [Fact]
    public void ProgramOffsets()
    {
        (_, MachineStatePredicted state) = Run("G1 E10 F600\nG92 X0 E0\nG1 X5 E2");

        Assert.Equal(5, Mm(state, 0), 9);
        Assert.Equal(2, Mm(state, E_AXIS), 9);
        ProgramOffsets offsets = state.MotionSystem.CompositeKinematicSystem.ProgramOffsets;
        Assert.Equal(40, offsets.OffsetOf(0).Millimeters, 9);
        Assert.Equal(10, offsets.OffsetOf(E_AXIS).Millimeters, 9);

        // X is really at 45 mm, so 20 more (65 mm) passes its 60 mm limit.
        Assert.Contains("out of bounds", Invalid("G92 X0\nG1 X25 F600"));

        IReadOnlyList<ICommand> homing = Planned("G92 X0\nG28 X");
        Assert.IsType<ResetProgramOffsetsCommand>(homing[1]);
        RunScriptCommand home = Assert.IsType<RunScriptCommand>(homing[2]);
        Assert.Equal("X", home.Arguments!["Axes"]);
    }

    /// <summary>
    /// G28 with a letter group homes one axis per letter.
    /// </summary>
    [Fact]
    public void LetterGroupsSplitIntoAxes() =>
        Assert.Equal("X Y", Assert.IsType<RunScriptCommand>(Planned("G28 XY")[1]).Arguments!["Axes"]);

    /// <summary>
    /// Axis words that name no axis, and axes G-code can't reach, are errors when bound.
    /// </summary>
    [Fact]
    public void AxisErrors()
    {
        Assert.Contains("no parameter or axis 'SPED'", Invalid("G1 SPED=10"));
        MachineStatePredicted withT = TestMachines.Build([.. TestMachines.ScaraSetupCommands(Length.Zero, Length.FromMillimeters(40)),
            new AddLinearAxisCommand(new AxisLinear("T", KinematicSystemId: 0, PosMin: Length.Zero, PosMax: Length.FromMillimeters(10)))]);
        Assert.Contains("can't be used in G-code", Assert.Single(Run("G28 XT", withT).Commands, command => command.Kind == PlanStepKind.Invalid).Error);
    }

    /// <summary>
    /// The heater commands find the one controller of their kind; waits come after setting; 0 turns a heater off.
    /// </summary>
    [Fact]
    public void Heaters()
    {
        IReadOnlyList<ICommand> planned = Planned("M109 S205\nM140 S60\nM116\nM104 S0");

        Assert.Equal(205, Assert.IsType<SetTargetTempCommand>(planned[0]).TargetTemp.DegreesCelsius, 9);
        Assert.Equal(0u, Assert.IsType<WaitForTempCommand>(planned[1]).TempControllerIndex);
        Assert.Equal(1u, Assert.IsType<SetTargetTempCommand>(planned[2]).TempControllerIndex);
        Assert.Equal([0u, 1u], planned.Skip(3).Take(2).Select(command => Assert.IsType<WaitForTempCommand>(command).TempControllerIndex));
        Assert.Equal(0u, Assert.IsType<TurnHeaterOffCommand>(planned[5]).TempControllerIndex);
        Assert.Contains("no temperature controller for a chamber heater", Invalid("M141 S40"));
        Assert.Contains("no tool 1", Invalid("M104 S200 T1"));
    }

    /// <summary>
    /// M106 sets fan P (0 to 255, a digital fan on for anything above 0); M107 turns it off.
    /// </summary>
    [Fact]
    public void Fans()
    {
        IReadOnlyList<ICommand> planned = Planned("M106 S128\nM107");

        Assert.Equal(new SetPinOutputQueueableCommand(Fan, 1, planned[0].Source), planned[0]);
        Assert.Equal(0, Assert.IsType<SetPinOutputQueueableCommand>(planned[1]).Value);
        Assert.Contains("doesn't exist", Invalid("M106 P3"));
    }

    /// <summary>
    /// M106 and M107 skip a temperature controlled fan with a warning, since only its board sets it, so a slicer's fan
    /// commands don't stop a print on a machine whose fan 0 is the hotend's.
    /// </summary>
    [Fact]
    public void TemperatureControlledFansAreSkipped()
    {
        DigitalOutput hotendFan = new(Fan, "Hotend Fan", Printer.Entities.IoDevices[Fan].Pin)
        {
            TemperatureControl = new TemperatureControl(0, Temperature.FromDegreesCelsius(50)),
        };
        MachineStatePredicted state = Printer with
        {
            Entities = Printer.Entities with { IoDevices = Printer.Entities.IoDevices.SetItem(Fan, hotendFan) },
        };

        (IReadOnlyList<Bound> commands, _) = Run("M106 S255\nM107", state);

        Assert.Equal(2, commands.Count);
        Assert.All(commands, command =>
        {
            Assert.Equal(PlanStepKind.Skipped, command.Kind);
            Assert.IsType<SkippedCommand>(command.Command);
        });
    }

    /// <summary>
    /// The queueable commands, the dwell, accelerations and speed factor, and the commands skipped with a warning.
    /// </summary>
    [Fact]
    public void OtherCommands()
    {
        (IReadOnlyList<Bound> commands, MachineStatePredicted state) =
            Run("G4 P250\nG4 S1.5\nM204 P1000 T3000\nM220 S50\nM400\nM18 Z\nM25\nM24\nM117 Hello\nM112");

        Assert.Equal(0.25, Assert.IsType<DwellCommand>(commands[0].Command).Duration.Seconds, 9);
        Assert.Equal(1.5, Assert.IsType<DwellCommand>(commands[1].Command).Duration.Seconds, 9);
        Assert.Equal(1, state.ProgramModes.PrintAcceleration!.Value.MetersPerSecondSquared, 9);
        Assert.Equal(3, state.ProgramModes.TravelAcceleration!.Value.MetersPerSecondSquared, 9);
        Assert.Equal(0.5, state.ProgramModes.SpeedFactor, 9);
        Assert.IsType<WaitForMovesCommand>(commands[4].Command);
        Assert.IsType<SetMotorsEnabledCommand>(commands[5].Command);
        Assert.Null(state.Entities.AxesLinear[TestMachines.Z_AXIS].Pos);
        Assert.Equal(40, Mm(state, 0), 9);
        Assert.IsType<PauseQueueableCommand>(commands[6].Command);
        Assert.Equal((PlanStepKind.Skipped, SkipReason.Unnecessary), (commands[7].Kind, Assert.IsType<SkippedCommand>(commands[7].Command).Reason));
        Assert.Equal((PlanStepKind.Skipped, SkipReason.Unsupported), (commands[8].Kind, Assert.IsType<SkippedCommand>(commands[8].Command).Reason));
        Assert.IsType<EmergencyStopQueueableCommand>(commands[9].Command);
    }

    /// <summary>
    /// M98 calls a registered script with its arguments converted to the parameters' types; unknown scripts and
    /// arguments are errors.
    /// </summary>
    [Fact]
    public void ScriptCalls()
    {
        MachineStatePredicted state = Printer with
        {
            Scripts = Printer.Scripts.Add("Purge", new EpsilonCore.Scripting.ScriptDefinition("Purge", "", [
                new EpsilonCore.Scripting.ScriptParameter("Length", typeof(Length), "How much"),
                new EpsilonCore.Scripting.ScriptParameter("Fast", typeof(bool), "Hurry"),
                new EpsilonCore.Scripting.ScriptParameter("Note", typeof(string), "Why")]))
        };

        (IReadOnlyList<Bound> commands, _) = Run("M98 P\"purge\" LENGTH=2in FAST NOTE=\"x\"", state);

        RunScriptCommand call = Assert.IsType<RunScriptCommand>(Assert.Single(commands).Command);
        Assert.Equal("Purge", call.Name);
        Assert.Equal(Length.FromInches(2), call.Arguments!["Length"]);
        Assert.Equal(true, call.Arguments["Fast"]);
        Assert.Equal("x", call.Arguments["Note"]);
        Assert.Contains("no script 'Nope'", Assert.Single(Run("M98 P\"Nope\"", state).Commands).Error);
        Assert.Contains("no parameter 'Speed'", Assert.Single(Run("M98 P\"Purge\" Speed=3", state).Commands).Error);
    }

    /// <summary>
    /// M290 babysteps an axis that drives its own actuator, and refuses the arm's axes.
    /// </summary>
    [Fact]
    public void Babysteps()
    {
        BabystepQueueableCommand babystep = Assert.IsType<BabystepQueueableCommand>(Assert.Single(Planned("M290 Z0.02")));
        Assert.Equal(0.02, babystep.Babystep.OffsetLinear.Millimeters, 9);
        Assert.Contains("can't be babystepped", Invalid("M290 X0.1"));
    }

    /// <summary>
    /// <c>T</c> calls the tool change script with the tool's number (<c>T-1</c> and <c>NAME=</c> included); unknown
    /// tools are errors, and on a machine without tools <c>T0</c> is skipped. M6 and M563 are skipped.
    /// </summary>
    [Fact]
    public void ToolChanges()
    {
        MachineStatePredicted tools = ToolPrinter(active: null);

        Assert.Equal([1.0, -1.0, 1.0, 0.0], Run("T1\nT-1\nTOOL_CHANGE NAME=\"right\"\nTOOL_CHANGE TOOL=0", tools).Commands
            .Select(command => Assert.IsType<RunScriptCommand>(command.Command))
            .Select(call => Assert.IsType<double>(call.Arguments!["Tool"])));
        Assert.Contains("no tool 5", Assert.Single(Run("T5", tools).Commands).Error);
        Assert.Contains("no tool named 'Middle'", Assert.Single(Run("TOOL_CHANGE NAME=\"Middle\"", tools).Commands).Error);
        Assert.Contains("not both", Assert.Single(Run("TOOL_CHANGE TOOL=1 NAME=\"Right\"", tools).Commands).Error);
        Assert.Equal(SupportedScripts.TOOL_CHANGE, Assert.IsType<RunScriptCommand>(Assert.Single(Run("M6 T1", tools).Commands,
            command => command.Kind == PlanStepKind.Planned).Command).Name);
        Assert.All(Run("T0\nM6\nM563 P0 D0 H1").Commands, command => Assert.Equal(PlanStepKind.Skipped, command.Kind));
    }

    /// <summary>
    /// <c>G10 P</c> and <c>M218</c> set a tool's offset along the given axes (M218 the active tool's without T); G10's
    /// other uses are skipped.
    /// </summary>
    [Fact]
    public void ToolOffsets()
    {
        (IReadOnlyList<Bound> commands, MachineStatePredicted state) = Run("G10 P1 X5 Y-2\nM218 X3", ToolPrinter(active: 0));

        Assert.All(commands, command => Assert.Equal(PlanStepKind.Planned, command.Kind));
        Assert.Equal(5, state.Entities.Tools[1].Offset[0].Millimeters, 9);
        Assert.Equal(-2, state.Entities.Tools[1].Offset[1].Millimeters, 9);
        Assert.Equal(3, state.Entities.Tools[0].Offset[0].Millimeters, 9);
        Assert.Equal(1u, Assert.IsType<SetToolOffsetCommand>(Assert.Single(Run("M218 T1 Z0.5", ToolPrinter(active: 0)).Commands).Command).ToolId);
        Assert.Contains("no tool is active", Assert.Single(Run("M218 X3", ToolPrinter(active: null)).Commands).Error);
        Assert.Contains("filament axis", Assert.Single(Run("G10 P1 E2", ToolPrinter(active: null)).Commands).Error);
        Assert.All(Run("G10\nG10 P1 S200 R150\nG10 L2 P1 X0", ToolPrinter(active: null)).Commands,
            command => Assert.Equal(PlanStepKind.Skipped, command.Kind));
    }

    /// <summary>
    /// Hotend commands and E words follow the tool: <c>T</c> or the active tool's one hotend controller and extruder,
    /// whether or not that tool is active; a tool with none, or no tool, falls back to the machine's (an error here,
    /// with two hotends); a tool with several is an error.
    /// </summary>
    [Fact]
    public void DefaultsFollowTheTool()
    {
        Assert.Equal(2u, Assert.IsType<SetTargetTempCommand>(Assert.Single(Run("M104 S200", ToolPrinter(active: 1)).Commands).Command).TempControllerIndex);
        Assert.Equal(0u, Assert.IsType<SetTargetTempCommand>(Assert.Single(Run("M104 T0 S200", ToolPrinter(active: 1)).Commands).Command).TempControllerIndex);
        Assert.Contains("2 hotend heaters", Assert.Single(Run("M104 S200", ToolPrinter(active: null)).Commands).Error);
        Assert.Contains("2 hotend heaters", Assert.Single(Run("M104 S200", ToolPrinter(active: 2)).Commands).Error);
        Assert.Contains("tool 3 'Both' has 2 hotend temperature controllers", Assert.Single(Run("M104 T3 S200", ToolPrinter(active: null)).Commands).Error);

        (_, MachineStatePredicted right) = Run("G1 E5 F600", ToolPrinter(active: 1));
        Assert.Equal(5, Mm(right, E1_AXIS), 9);
        Assert.Equal(0, Mm(right, E_AXIS), 9);
        (_, MachineStatePredicted left) = Run("G1 E5 F600", ToolPrinter(active: 0));
        Assert.Equal(5, Mm(left, E_AXIS), 9);
        Assert.Contains("2 extruders", Assert.Single(Run("G1 E5 F600", ToolPrinter(active: 3)).Commands, command => command.Kind == PlanStepKind.Invalid).Error);
    }

    /// <summary>
    /// <see cref="Printer"/> with a second extruder (E1, heated by hotend 2 with temperature controller 2) and tools:
    /// 0 "Left" (hotend 0 and extruder 0), 1 "Right" (heater 2, which brings its controller and extruder), 2 "Empty"
    /// and 3 "Both" (both hotends and extruders), with the tool change script registered.
    /// </summary>
    /// <param name="active">The active tool, or null for none.</param>
    /// <returns>The machine.</returns>
    private static MachineStatePredicted ToolPrinter(uint? active)
    {
        Pin hotendPin = TestMachines.OutputPin(8);
        Pin thermistor = new("GPIO28", "Right Thermistor", boardId: 0, isOutput: false, isDigital: false);
        ImmutableHashSet<EntityKey> left = [new HeaterKey(0), new ExtruderKey(0)];
        ImmutableHashSet<EntityKey> both = [new HeaterKey(0), new ExtruderKey(0), new HeaterKey(2)];
        List<ICommand> commands =
        [
            new AddLinearAxisCommand(new AxisLinear("E1", KinematicSystemId: 0,
                PosMin: Length.FromMillimeters(-1000), PosMax: Length.FromMillimeters(1000))),
            new AddActuatorLinearCommand(new StepperMotorLinear(2, "Right Extruder Motor", 0, 200, 16,
                Speed.FromMillimetersPerSecond(100), Speed.FromMillimetersPerSecond(50), Speed.FromMillimetersPerSecond(10),
                Acceleration.FromMillimetersPerSecondSquared(5000), Length.FromMillimeters(8))),
            new AddPinCommand(hotendPin),
            new AddPinCommand(thermistor),
            new AddHeaterCommand(new Heater("Right Hotend", hotendPin, Activated: false, HeaterKind.Hotend)),
            new AddExtruderCommand(new Extruder("E1", E1_AXIS, 2, HeaterId: 2)),
            new AddThermometerCommand(new Thermometer("Right Thermistor", thermistor, Thermistor.Semitec104Gt2, ElectricResistance.FromOhms(4700))),
            new AddTempControllerCommand(new TempController("Right", heaterId: 2, thermometerId: 2, Temperature.FromDegreesCelsius(280), PidGains.TypicalHotend)),
            new AddToolCommand(new Tool(0, "Left") { Entities = left }),
            new AddToolCommand(new Tool(1, "Right") { Entities = [new HeaterKey(2)] }),
            new AddToolCommand(new Tool(2, "Empty")),
            new AddToolCommand(new Tool(3, "Both") { Entities = both }),
        ];
        if (active is uint id)
            commands.Add(new SetActiveToolCommand(new ToolKey(id)));

        MotionPlanner planner = new(Printer);
        foreach (ICommand command in commands)
        {
            PlanStep step = planner.Plan(command);
            Assert.True(step.Kind == PlanStepKind.Planned, step.Error);
        }
        planner.Flush();
        ScriptDefinition toolChange = SupportedScripts.All.Single(script => script.Name == SupportedScripts.TOOL_CHANGE);
        return planner.State with { Scripts = planner.State.Scripts.Add(toolChange.Name, toolChange) };
    }

    /// <summary>
    /// Builds <see cref="Printer"/>.
    /// </summary>
    /// <returns>The machine.</returns>
    private static MachineStatePredicted BuildPrinter()
    {
        Pin hotendPin = TestMachines.OutputPin(5);
        Pin bedPin = TestMachines.OutputPin(6);
        Pin fanPin = TestMachines.OutputPin(7);
        Pin hotendThermistor = new("GPIO26", "Hotend Thermistor", boardId: 0, isOutput: false, isDigital: false);
        Pin bedThermistor = new("GPIO27", "Bed Thermistor", boardId: 0, isOutput: false, isDigital: false);
        MachineStatePredicted printer = TestMachines.Build(
        [
            .. TestMachines.ScaraWithZSetupCommands(),
            new AddLinearAxisCommand(new AxisLinear("E", KinematicSystemId: 0,
                PosMin: Length.FromMillimeters(-1000), PosMax: Length.FromMillimeters(1000))),
            new AddActuatorLinearCommand(new StepperMotorLinear(0, "Extruder Motor", 0, 200, 16,
                Speed.FromMillimetersPerSecond(100), Speed.FromMillimetersPerSecond(50), Speed.FromMillimetersPerSecond(10),
                Acceleration.FromMillimetersPerSecondSquared(5000), Length.FromMillimeters(8))),
            new AddExtruderCommand(new Extruder("E", E_AXIS, 1)),
            new AddPinCommand(hotendPin),
            new AddPinCommand(bedPin),
            new AddPinCommand(fanPin),
            new AddPinCommand(hotendThermistor),
            new AddPinCommand(bedThermistor),
            new AddHeaterCommand(new Heater("Hotend", hotendPin, Activated: false, HeaterKind.Hotend)),
            new AddHeaterCommand(new Heater("Bed", bedPin, Activated: false, HeaterKind.Bed)),
            new AddThermometerCommand(new Thermometer("Hotend Thermistor", hotendThermistor, Thermistor.Semitec104Gt2, ElectricResistance.FromOhms(4700))),
            new AddThermometerCommand(new Thermometer("Bed Thermistor", bedThermistor, Thermistor.Generic3950, ElectricResistance.FromOhms(4700))),
            new AddTempControllerCommand(new TempController("Hotend", heaterId: 0, thermometerId: 0, Temperature.FromDegreesCelsius(280), PidGains.TypicalHotend)),
            new AddTempControllerCommand(new TempController("Bed", heaterId: 1, thermometerId: 1, Temperature.FromDegreesCelsius(110), PidGains.TypicalHotend)
            {
                Verification = HeaterVerification.Bed,
            }),
            new AddIoDeviceCommand(new DigitalOutput(Fan, "Part Fan", fanPin)),
        ]);
        ScriptDefinition home = SupportedScripts.All.Single(script => script.Name == SupportedScripts.HOME);
        return printer with { Scripts = printer.Scripts.Add(home.Name, home) };
    }
}
