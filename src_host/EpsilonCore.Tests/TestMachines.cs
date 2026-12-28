using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Communication;
using EpsilonCore.Display;
using EpsilonCore.Helpers;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Planning;
using EpsilonCore.Probing;
using EpsilonCore.Units;
using System.Collections.Concurrent;
using EpsilonMotion;
using EpsilonProtocol;
using UnitsNet;

namespace EpsilonCore.Tests;

/// <summary>
/// A logger that keeps every message, so tests can check what was logged. Thread safe.
/// </summary>
public sealed class CollectingLogger : IResultMessageLogger
{
    private readonly ConcurrentQueue<string> messages = new();

    /// <summary>
    /// Every message logged so far, in order.
    /// </summary>
    public IReadOnlyList<string> Messages => [.. messages];

    /// <summary>
    /// Keeps a message.
    /// </summary>
    /// <param name="message">The message.</param>
    public void Log(string message) => messages.Enqueue(message);
}

/// <summary>
/// Builds machines for tests from setup commands, the same way a startup script does.
/// </summary>
public static class TestMachines
{
    /// <summary>
    /// Length of each SCARA arm. The workspace is a ring around the origin up to twice this.
    /// </summary>
    public static readonly Length ArmLength = Length.FromMillimeters(30);

    /// <summary>
    /// Id the first communicator added to a machine gets, which boards built here refer to.
    /// </summary>
    public const uint COMMUNICATOR_ID = 0;

    /// <summary>
    /// The board's pin id (and GPIO number) of the proximal joint's endstop in <see cref="ScaraWithEndstopsSetupCommands"/>.
    /// </summary>
    public const byte ENDSTOP_PIN_PROXIMAL = 1;

    /// <summary>
    /// The board's pin id (and GPIO number) of the distal joint's (inverted) endstop in <see cref="ScaraWithEndstopsSetupCommands"/>.
    /// </summary>
    public const byte ENDSTOP_PIN_DISTAL = 2;

    /// <summary>
    /// The identity a simulated board (<see cref="Fakes.FakeBoard"/>, the desktop firmware) reports: a 180 MHz clock, a
    /// 4096 byte command buffer and pins GPIO0 to GPIO29 named like an RP2040's, where GPIO26 to GPIO29 can also read
    /// analog values. A pin's id is its GPIO number.
    /// </summary>
    /// <returns>The identity.</returns>
    public static BoardIdentity Identity() => new(
        "Epsilon Desktop",
        Constants.FIRMWARE_VERSION,
        CommunicationSchema.Definition.Value!.Hash,
        RestartId: 1,
        Frequency.FromHertz(Fakes.FakeBoard.CLOCK_HZ),
        CommandBufferBytes: 4096,
        UniqueId: [(byte)'D', (byte)'E', (byte)'S', (byte)'K', 0, 0, 0, 0],
        [.. Enumerable.Range(0, 30).Select(gpio => new BoardPin((byte)gpio, $"GPIO{gpio}",
            PinCapabilities.DigitalInput | PinCapabilities.DigitalOutput | PinCapabilities.Pwm |
            (gpio >= 26 ? PinCapabilities.AnalogInput : PinCapabilities.None)))]);

    /// <summary>
    /// Creates a board on communicator <see cref="COMMUNICATOR_ID"/> with <see cref="Identity"/>.
    /// </summary>
    /// <param name="name">Name of the board.</param>
    /// <returns>The board.</returns>
    public static Board Board(string name = "Test Board") => new(name, COMMUNICATOR_ID, Identity());

    /// <summary>
    /// The communicator definition the test machines' board uses (<see cref="COMMUNICATOR_ID"/>). It is only data: it
    /// can't connect, since engine tests connect a <see cref="Fakes.FakeBoard"/> with <see cref="FakeCommunicator"/>.
    /// </summary>
    public static readonly CommunicatorDefinition Communicator = new CustomDefinition(COMMUNICATOR_ID, "Test Communicator",
        () => new InvalidOperationException("The test machines' communicator definition can't connect: use FakeCommunicator."));

    /// <summary>
    /// The commands that add the test board: <see cref="Communicator"/>, then the board on it.
    /// </summary>
    /// <param name="name">Name of the board.</param>
    /// <param name="identity">What the board reported, or null for <see cref="Identity"/>.</param>
    /// <returns>The commands, in order.</returns>
    public static ICommand[] AddBoard(string name = "Test Board", BoardIdentity? identity = null) =>
    [
        new AddCommunicatorDefinitionCommand(Communicator),
        new AddBoardCommand(new Board(name, COMMUNICATOR_ID, identity ?? Identity())),
    ];

    /// <summary>
    /// A definition that connects a fake board as communicator <see cref="COMMUNICATOR_ID"/>.
    /// </summary>
    /// <param name="board">The board.</param>
    /// <returns>The definition, to pass to <see cref="Engine.EpsilonEngine.Connect"/>.</returns>
    public static CommunicatorDefinition FakeCommunicator(Fakes.FakeBoard board) =>
        new CustomDefinition(COMMUNICATOR_ID, board.Name, () => board);

    /// <summary>
    /// Creates a digital output pin on board 0.
    /// </summary>
    /// <param name="gpio">The pin's GPIO number, which is also its id on the board.</param>
    /// <returns>The pin.</returns>
    public static Pin OutputPin(byte gpio = 0) =>
        new($"GPIO{gpio}", $"Output {gpio}", boardId: 0, isOutput: true, isDigital: true);

    /// <summary>
    /// The commands that build a homed SCARA machine on one board: linear axes X (id 0) and Y (id 1), both from -60 mm
    /// to 60 mm, starting at <paramref name="startX"/>, <paramref name="startY"/>, driven by two rotational steppers.
    /// No endstops, so it can't home, but it can move at once.
    /// </summary>
    /// <param name="startX">Starting X position.</param>
    /// <param name="startY">Starting Y position.</param>
    /// <returns>The setup commands, in order.</returns>
    public static IReadOnlyList<ICommand> ScaraSetupCommands(Length startX, Length startY)
    {
        AxisLinear x = new("X", KinematicSystemId: 0,
            PosMin: Length.FromMillimeters(-60), PosMax: Length.FromMillimeters(60), Pos: startX);
        AxisLinear y = new("Y", KinematicSystemId: 0,
            PosMin: Length.FromMillimeters(-60), PosMax: Length.FromMillimeters(60), Pos: startY);

        return
        [
            .. AddBoard(),
            new AddLinearAxisCommand(x),
            new AddLinearAxisCommand(y),
            new AddActuatorRotationalCommand(Motor("Proximal")),
            new AddActuatorRotationalCommand(Motor("Distal")),
            new AddKinematicsCommand(new KinematicsScara2D("SCARA", ArmLength, ArmLength), [], [0, 1], [0, 1], [], []),
        ];
    }

    /// <summary>
    /// The board's pin id (and GPIO number) of the proximal stepper's step pin in <see cref="ScaraWithDriversSetupCommands"/>;
    /// its direction pin is the next one, and the distal stepper's step and direction pins follow.
    /// </summary>
    public const byte FIRST_DRIVER_PIN = 10;

    /// <summary>
    /// The send pin of the TMC2209 UART in <see cref="ScaraWithTmcSetupCommands"/>, as on the SKR Pico.
    /// </summary>
    public const byte UART_TX_PIN = 8;

    /// <summary>
    /// The receive pin of the TMC2209 UART in <see cref="ScaraWithTmcSetupCommands"/>, as on the SKR Pico.
    /// </summary>
    public const byte UART_RX_PIN = 9;

    /// <summary>
    /// The UART addresses of the proximal and distal drivers in <see cref="ScaraWithTmcSetupCommands"/>: the SKR Pico's
    /// X and Y sockets.
    /// </summary>
    public static readonly byte[] TmcAddresses = [0, 2];

    /// <summary>
    /// The SCARA machine of <see cref="ScaraSetupCommands"/>, with step/direction drivers 0 and 1 on the board for both
    /// steppers (pins from <see cref="FIRST_DRIVER_PIN"/>), so moves send curves: the proximal motor is the board's
    /// stepper 0 and the distal one stepper 1.
    /// </summary>
    /// <param name="startX">Starting X position, or null for unhomed.</param>
    /// <param name="startY">Starting Y position, or null for unhomed.</param>
    /// <returns>The setup commands, in order.</returns>
    public static IReadOnlyList<ICommand> ScaraWithDriversSetupCommands(Length? startX, Length? startY)
    {
        AxisLinear x = new("X", KinematicSystemId: 0,
            PosMin: Length.FromMillimeters(-60), PosMax: Length.FromMillimeters(60), Pos: startX);
        AxisLinear y = new("Y", KinematicSystemId: 0,
            PosMin: Length.FromMillimeters(-60), PosMax: Length.FromMillimeters(60), Pos: startY);
        Pin[] pins = [.. Enumerable.Range(FIRST_DRIVER_PIN, 4).Select(gpio => OutputPin((byte)gpio))];

        return
        [
            .. AddBoard(),
            .. pins.Select(pin => new AddPinCommand(pin)),
            new AddLinearAxisCommand(x),
            new AddLinearAxisCommand(y),
            new AddStepperDriverCommand(new StepDirDriver(0, "Proximal Driver", pins[0], pins[1])),
            new AddStepperDriverCommand(new StepDirDriver(1, "Distal Driver", pins[2], pins[3])),
            new AddActuatorRotationalCommand(Motor("Proximal") with { DriverId = 0 }),
            new AddActuatorRotationalCommand(Motor("Distal") with { DriverId = 1 }),
            new AddKinematicsCommand(new KinematicsScara2D("SCARA", ArmLength, ArmLength), [], [0, 1], [0, 1], [], []),
        ];
    }

    /// <summary>
    /// Setup commands for the SCARA arm of <see cref="ScaraWithDriversSetupCommands"/> at (40, 10), with TMC2209
    /// drivers on the UART of pins <see cref="UART_TX_PIN"/> and <see cref="UART_RX_PIN"/>, at
    /// <see cref="TmcAddresses"/>.
    /// </summary>
    /// <param name="runCurrent">Both drivers' run current.</param>
    /// <returns>The commands.</returns>
    public static IReadOnlyList<ICommand> ScaraWithTmcSetupCommands(ElectricCurrent runCurrent)
    {
        Pin tx = OutputPin(UART_TX_PIN);
        Pin rx = new($"GPIO{UART_RX_PIN}", "UART RX", boardId: 0, isOutput: false, isDigital: true);
        List<ICommand> commands = [];
        int joint = 0;
        foreach (ICommand command in ScaraWithDriversSetupCommands(Length.FromMillimeters(40), Length.FromMillimeters(10)))
        {
            if (command is AddStepperDriverCommand { Driver.Value: StepDirDriver driver })
            {
                if (joint == 0)
                {
                    commands.Add(new AddPinCommand(tx));
                    commands.Add(new AddPinCommand(rx));
                }
                Tmc2209 tmc = new(tx, rx, TmcAddresses[joint++], runCurrent);
                commands.Add(new AddStepperDriverCommand(new Tmc2209Driver(driver.Id, driver.Name, driver.Step, driver.Direction, tmc)));
                continue;
            }
            commands.Add(command);
        }
        return commands;
    }

    /// <summary>
    /// Setup commands for the SCARA arm of <see cref="ScaraSetupCommands"/> with a min endstop for each joint: pin
    /// <see cref="ENDSTOP_PIN_PROXIMAL"/> (triggered when high) and pin <see cref="ENDSTOP_PIN_DISTAL"/> (inverted,
    /// triggered when low), read through digital inputs Endstop 0 and Endstop 1. Endstop ids are 0 and 1.
    /// </summary>
    /// <param name="withDrivers">True to give both steppers drivers as in <see cref="ScaraWithDriversSetupCommands"/>
    /// (pins from <see cref="FIRST_DRIVER_PIN"/>), so homing moves them: the proximal motor is the board's stepper 0
    /// and the distal one stepper 1.</param>
    /// <param name="debounce">The endstops' inputs' <see cref="DigitalInput.Debounce"/>, or null for the default.</param>
    /// <returns>The setup commands, in order.</returns>
    public static IReadOnlyList<ICommand> ScaraWithEndstopsSetupCommands(bool withDrivers = false, Duration? debounce = null)
    {
        Duration endstopDebounce = debounce ?? DigitalInput.DefaultDebounce;
        Pin[] driverPins = withDrivers ? [.. Enumerable.Range(FIRST_DRIVER_PIN, 4).Select(gpio => OutputPin((byte)gpio))] : [];
        Pin proximalPin = new($"GPIO{ENDSTOP_PIN_PROXIMAL}", "Endstop Proximal", boardId: 0, isOutput: false, isDigital: true);
        Pin distalPin = new($"GPIO{ENDSTOP_PIN_DISTAL}", "Endstop Distal", boardId: 0, isOutput: false, isDigital: true);
        AxisLinear x = new("X", KinematicSystemId: 0,
            PosMin: Length.FromMillimeters(-60), PosMax: Length.FromMillimeters(60), Pos: Length.FromMillimeters(40));
        AxisLinear y = new("Y", KinematicSystemId: 0,
            PosMin: Length.FromMillimeters(-60), PosMax: Length.FromMillimeters(60), Pos: Length.FromMillimeters(10));

        return
        [
            .. AddBoard(),
            new AddPinCommand(proximalPin),
            new AddPinCommand(distalPin),
            .. driverPins.Select(pin => new AddPinCommand(pin)),
            new AddIoDeviceCommand(new DigitalInput(new IoDeviceKey(IoDeviceType.Endstop, 0), "Proximal Endstop", proximalPin)
            {
                Debounce = endstopDebounce,
            }),
            new AddIoDeviceCommand(new DigitalInput(new IoDeviceKey(IoDeviceType.Endstop, 1), "Distal Endstop", distalPin, Inverted: true)
            {
                Debounce = endstopDebounce,
            }),
            new AddEndstopCommand(new Endstop("Proximal Endstop", new IoDeviceKey(IoDeviceType.Endstop, 0), isMinEndstop: true)),
            new AddEndstopCommand(new Endstop("Distal Endstop", new IoDeviceKey(IoDeviceType.Endstop, 1), isMinEndstop: true)),
            new AddLinearAxisCommand(x),
            new AddLinearAxisCommand(y),
            .. (withDrivers
                ? (ICommand[])[
                    new AddStepperDriverCommand(new StepDirDriver(0, "Proximal Driver", driverPins[0], driverPins[1])),
                    new AddStepperDriverCommand(new StepDirDriver(1, "Distal Driver", driverPins[2], driverPins[3]))]
                : []),
            new AddActuatorRotationalCommand(Motor("Proximal") with { DriverId = withDrivers ? 0 : null }),
            new AddActuatorRotationalCommand(Motor("Distal") with { DriverId = withDrivers ? 1 : null }),
            new AddKinematicsCommand(new KinematicsScara2D("SCARA", ArmLength, ArmLength),
                [], [0, 1], [0, 1], [], [EndstopSet.MinOnly(0), EndstopSet.MinOnly(1)]),
        ];
    }

    /// <summary>
    /// The id of the Z stepper's driver in <see cref="ScaraWithZSetupCommands"/>: after the SCARA's drivers 0 and 1.
    /// </summary>
    public const uint Z_DRIVER = 2;

    /// <summary>
    /// The Z axis's id in <see cref="ScaraWithZSetupCommands"/>: after the SCARA's X and Y.
    /// </summary>
    public const uint Z_AXIS = 2;

    /// <summary>
    /// The Z stepper's board stepper in <see cref="ScaraWithZSetupCommands"/>: after the SCARA's two.
    /// </summary>
    public const byte Z_STEPPER = 2;

    /// <summary>
    /// The board's pin id (and GPIO number) of the Z endstop in <see cref="ScaraWithZSetupCommands"/>.
    /// </summary>
    public const byte Z_ENDSTOP_PIN = 3;

    /// <summary>
    /// The board's pin id (and GPIO number) of the Z probe in <see cref="ScaraWithZSetupCommands"/>.
    /// </summary>
    public const byte Z_PROBE_PIN = 4;

    /// <summary>
    /// The Z stepper's microsteps per mm in <see cref="ScaraWithZSetupCommands"/>: 200 × 16 per 8 mm.
    /// </summary>
    public const double Z_MICROSTEPS_PER_MM = 400;

    /// <summary>
    /// The SCARA arm with drivers of <see cref="ScaraWithDriversSetupCommands"/> at (40, 10) with a Z axis (id
    /// <see cref="Z_AXIS"/>, from -10 to 100 mm, at 0, homed by min endstop 0 at 0 on pin <see cref="Z_ENDSTOP_PIN"/>, input Endstop 0)
    /// on its own <see cref="KinematicsLinear"/>, driven by board stepper <see cref="Z_STEPPER"/> (pins 14 and 15), and
    /// Z probe 0 on pin <see cref="Z_PROBE_PIN"/> (input ZProbe 0, triggered when high, offset 5 mm along X, no Z offset).
    /// </summary>
    /// <param name="probeSpeed">The probe's <see cref="ZProbe.Speed"/>, or null for the default.</param>
    /// <param name="zHomed">False to leave Z unhomed (no position).</param>
    /// <param name="scaraHomed">False to leave X and Y unhomed (no positions).</param>
    /// <returns>The setup commands, in order.</returns>
    public static IReadOnlyList<ICommand> ScaraWithZSetupCommands(Speed? probeSpeed = null, bool zHomed = true,
        bool scaraHomed = true)
    {
        Pin step = OutputPin(14);
        Pin direction = OutputPin(15);
        Pin endstopPin = new($"GPIO{Z_ENDSTOP_PIN}", "Z Endstop", boardId: 0, isOutput: false, isDigital: true);
        Pin probePin = new($"GPIO{Z_PROBE_PIN}", "Z Probe", boardId: 0, isOutput: false, isDigital: true);
        return
        [
            .. ScaraWithDriversSetupCommands(scaraHomed ? Length.FromMillimeters(40) : null,
                scaraHomed ? Length.FromMillimeters(10) : null),
            new AddPinCommand(step),
            new AddPinCommand(direction),
            new AddPinCommand(endstopPin),
            new AddPinCommand(probePin),
            new AddIoDeviceCommand(new DigitalInput(new IoDeviceKey(IoDeviceType.Endstop, 0), "Z Endstop", endstopPin)),
            new AddIoDeviceCommand(new DigitalInput(new IoDeviceKey(IoDeviceType.ZProbe, 0), "Z Probe", probePin)),
            new AddEndstopCommand(new Endstop("Z Endstop", new IoDeviceKey(IoDeviceType.Endstop, 0), isMinEndstop: true)),
            new AddLinearAxisCommand(new AxisLinear("Z", KinematicSystemId: 0, PosMin: Length.FromMillimeters(-10),
                PosMax: Length.FromMillimeters(100), PosAtMinEndstop: Length.Zero, Pos: zHomed ? Length.Zero : null)),
            new AddStepperDriverCommand(new StepDirDriver(Z_DRIVER, "Z Driver", step, direction)),
            new AddActuatorLinearCommand(new StepperMotorLinear(0, "Z Motor", 0, 200, 16,
                Speed.FromMillimetersPerSecond(20), Speed.FromMillimetersPerSecond(5), Speed.FromMillimetersPerSecond(5),
                Acceleration.FromMillimetersPerSecondSquared(500), Length.FromMillimeters(8), Z_DRIVER)),
            new AddKinematicsCommand(new KinematicsLinear("Z"), [0], [], [Z_AXIS], [], [EndstopSet.MinOnly(0)]),
            new AddZProbeCommand(new ZProbe("Probe", new IoDeviceKey(IoDeviceType.ZProbe, 0), 0, 1, Z_AXIS)
            {
                OffsetX = Length.FromMillimeters(5),
                Speed = probeSpeed ?? ZProbe.DefaultSpeed,
            }),
        ];
    }

    /// <summary>
    /// Builds a homed SCARA machine (see <see cref="ScaraSetupCommands"/>) without an engine.
    /// </summary>
    /// <param name="startX">Starting X position in mm.</param>
    /// <param name="startY">Starting Y position in mm.</param>
    /// <returns>The machine after its setup commands.</returns>
    /// <exception cref="InvalidOperationException">A setup command was refused.</exception>
    public static MachineStatePredicted Scara(double startX = 40, double startY = 10) =>
        Build(ScaraSetupCommands(Length.FromMillimeters(startX), Length.FromMillimeters(startY)));

    /// <summary>
    /// Builds a homed SCARA machine with drivers (see <see cref="ScaraWithDriversSetupCommands"/>) without an engine.
    /// </summary>
    /// <param name="startX">Starting X position in mm.</param>
    /// <param name="startY">Starting Y position in mm.</param>
    /// <returns>The machine after its setup commands.</returns>
    /// <exception cref="InvalidOperationException">A setup command was refused.</exception>
    public static MachineStatePredicted ScaraWithDrivers(double startX = 40, double startY = 10) =>
        Build(ScaraWithDriversSetupCommands(Length.FromMillimeters(startX), Length.FromMillimeters(startY)));

    /// <summary>
    /// Builds a machine from setup commands without an engine.
    /// </summary>
    /// <param name="commands">The setup commands.</param>
    /// <returns>The machine after them.</returns>
    /// <exception cref="InvalidOperationException">A setup command was refused.</exception>
    public static MachineStatePredicted Build(IEnumerable<ICommand> commands)
    {
        MotionPlanner planner = new(Empty());
        foreach (ICommand command in commands)
        {
            PlanStep step = planner.Plan(command);
            if (step.Kind != PlanStepKind.Planned)
                throw new InvalidOperationException($"Setup command '{command.Description}' failed: {step.Error}");
        }
        planner.Flush();
        return planner.State;
    }

    /// <summary>
    /// Where a SCARA machine's steppers (<see cref="Motor"/>) are for its axis positions, as a board counts them:
    /// whole microsteps, in substeps.
    /// </summary>
    /// <param name="machine">A machine built from <see cref="ScaraSetupCommands"/> or <see cref="ScaraWithDriversSetupCommands"/>.</param>
    /// <returns>The proximal and distal steppers' rounded positions in substeps.</returns>
    public static (long Proximal, long Distal) ScaraStepperSubsteps(MachineStatePredicted machine)
    {
        double microstepsPerRadian = 200 * 16 / (2 * Math.PI);
        CompositeKinematicSystem kinematics = machine.MotionSystem.CompositeKinematicSystem;
        IReadOnlyList<Length?> positions = [.. kinematics.GetAxesLinear(machine.Entities).Select(axis => axis.Pos)];
        IReadOnlyList<Angle?> angles = kinematics.InverseKinematics(positions, []).Value!.Item2;
        long Substeps(Angle? angle) =>
            (long)Math.Round(angle!.Value.Radians * microstepsPerRadian) * CurveFitter.SUBSTEPS_PER_MICROSTEP;
        return (Substeps(angles[0]), Substeps(angles[1]));
    }

    /// <summary>
    /// Creates a machine state with no hardware.
    /// </summary>
    /// <returns>The empty machine.</returns>
    public static MachineStatePredicted Empty() =>
        new("Test Machine", DisplayUnits.DefaultMetric, new CollectingLogger(), MotionSystemPrecisions.New);

    /// <summary>
    /// Creates a stepper motor on board 0 with generous limits.
    /// </summary>
    /// <param name="name">Name of the motor.</param>
    /// <returns>The motor.</returns>
    public static StepperMotor Motor(string name) => new(
        name,
        boardId: 0,
        fullStepsPerRotation: 200,
        microstepsPerFullStep: 16,
        maxSpeed: RotationalSpeed.FromDegreesPerSecond(360),
        maxSquareCornerSpeed: RotationalSpeed.FromRevolutionsPerMinute(10),
        homingSpeed: RotationalSpeed.FromDegreesPerSecond(100),
        maxAcceleration: RotationalAcceleration.FromDegreesPerSecondSquared(3000));
}
