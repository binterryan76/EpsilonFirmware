using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.ProgramCommands;
using EpsilonCore.Commands.QueueableCommands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Commands.ThermalCommands;
using EpsilonCore.Extrusion;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Compensation;
using EpsilonCore.Planning;
using EpsilonCore.Scripting;
using EpsilonCore.Thermal;
using EpsilonGCodeInterpreter;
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
        Assert.Contains("can't be used in G-code", Assert.Single(Run("G1 T5 F60", withT).Commands, command => command.Kind == PlanStepKind.Invalid).Error);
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
        Assert.Contains("tool numbers", Invalid("M104 S200 T1"));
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
