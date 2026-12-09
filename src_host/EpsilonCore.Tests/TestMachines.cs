using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Display;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Planning;
using EpsilonCore.Units;
using System.Collections.Concurrent;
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
    /// The board's pin id of the proximal joint's endstop in <see cref="ScaraWithEndstopsSetupCommands"/>.
    /// </summary>
    public const byte ENDSTOP_PIN_PROXIMAL = 1;

    /// <summary>
    /// The board's pin id of the distal joint's (inverted) endstop in <see cref="ScaraWithEndstopsSetupCommands"/>.
    /// </summary>
    public const byte ENDSTOP_PIN_DISTAL = 2;

    /// <summary>
    /// Creates a board like the BTT Octopus Pro (180 MHz, 32 bit ints and floats) on communicator
    /// <see cref="COMMUNICATOR_ID"/>.
    /// </summary>
    /// <param name="name">Name of the board.</param>
    /// <returns>The board.</returns>
    public static Board Board(string name = "Test Board")
    {
        BoardTimer timerLowPrecision = BoardTimer.New("Low Precision", Duration.FromMilliseconds(uint.MaxValue), Duration.FromMilliseconds(1)).Value;
        BoardTimer timerMotor = BoardTimer.New("Motor", Duration.FromMicroseconds(ushort.MaxValue), Duration.FromMicroseconds(1)).Value;
        return new Board(name, COMMUNICATOR_ID, Frequency.FromMegahertz(180), timerLowPrecision, timerMotor,
            Boards.Board.IntSize.Bits32, Boards.Board.FloatSize.Bits32);
    }

    /// <summary>
    /// Creates a digital output pin on board 0.
    /// </summary>
    /// <param name="boardsPinId">The pin's id on the board.</param>
    /// <returns>The pin.</returns>
    public static Pin OutputPin(byte boardsPinId = 0) =>
        new(boardsPinId, $"P{boardsPinId}", boardId: 0, isOutput: true, isDigital: true);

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
        AxisLinear x = new("X", KinematicSystemId: 0, IsExtrusionAxis: false,
            PosMin: Length.FromMillimeters(-60), PosMax: Length.FromMillimeters(60), Pos: startX);
        AxisLinear y = new("Y", KinematicSystemId: 0, IsExtrusionAxis: false,
            PosMin: Length.FromMillimeters(-60), PosMax: Length.FromMillimeters(60), Pos: startY);

        return
        [
            new AddBoardCommand(Board()),
            new AddLinearAxisCommand(x),
            new AddLinearAxisCommand(y),
            new AddActuatorRotationalCommand(Motor("Proximal")),
            new AddActuatorRotationalCommand(Motor("Distal")),
            new AddKinematicsCommand(new KinematicsScara2D("SCARA", ArmLength, ArmLength), [], [0, 1], [0, 1], [], []),
        ];
    }

    /// <summary>
    /// Setup commands for the SCARA arm of <see cref="ScaraSetupCommands"/> with a min endstop for each joint: pin
    /// <see cref="ENDSTOP_PIN_PROXIMAL"/> (triggered when high) and pin <see cref="ENDSTOP_PIN_DISTAL"/> (inverted,
    /// triggered when low). Endstop ids are 0 and 1.
    /// </summary>
    /// <returns>The setup commands, in order.</returns>
    public static IReadOnlyList<ICommand> ScaraWithEndstopsSetupCommands()
    {
        Pin proximalPin = new(ENDSTOP_PIN_PROXIMAL, "Endstop Proximal", boardId: 0, isOutput: false, isDigital: true);
        Pin distalPin = new(ENDSTOP_PIN_DISTAL, "Endstop Distal", boardId: 0, isOutput: false, isDigital: true);
        AxisLinear x = new("X", KinematicSystemId: 0, IsExtrusionAxis: false,
            PosMin: Length.FromMillimeters(-60), PosMax: Length.FromMillimeters(60), Pos: Length.FromMillimeters(40));
        AxisLinear y = new("Y", KinematicSystemId: 0, IsExtrusionAxis: false,
            PosMin: Length.FromMillimeters(-60), PosMax: Length.FromMillimeters(60), Pos: Length.FromMillimeters(10));

        return
        [
            new AddBoardCommand(Board()),
            new AddPinCommand(proximalPin),
            new AddPinCommand(distalPin),
            new AddEndstopCommand(new Endstop("Proximal Endstop", proximalPin, isMinEndstop: true, inverted: false, activated: false)),
            new AddEndstopCommand(new Endstop("Distal Endstop", distalPin, isMinEndstop: true, inverted: true, activated: false)),
            new AddLinearAxisCommand(x),
            new AddLinearAxisCommand(y),
            new AddActuatorRotationalCommand(Motor("Proximal")),
            new AddActuatorRotationalCommand(Motor("Distal")),
            new AddKinematicsCommand(new KinematicsScara2D("SCARA", ArmLength, ArmLength),
                [], [0, 1], [0, 1], [], [EndstopSet.MinOnly(0), EndstopSet.MinOnly(1)]),
        ];
    }

    /// <summary>
    /// Builds a homed SCARA machine (see <see cref="ScaraSetupCommands"/>) without an engine.
    /// </summary>
    /// <param name="startX">Starting X position in mm.</param>
    /// <param name="startY">Starting Y position in mm.</param>
    /// <returns>The machine after its setup commands.</returns>
    /// <exception cref="InvalidOperationException">A setup command was refused.</exception>
    public static MachineStatePredicted Scara(double startX = 40, double startY = 10)
    {
        MotionPlanner planner = new(Empty());
        foreach (ICommand command in ScaraSetupCommands(Length.FromMillimeters(startX), Length.FromMillimeters(startY)))
        {
            PlanStep step = planner.Plan(command);
            if (step.Kind != PlanStepKind.Planned)
                throw new InvalidOperationException($"Setup command '{command.Description}' failed: {step.Error}");
        }
        planner.Flush();
        return planner.State;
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
    private static StepperMotor Motor(string name) => new(
        name,
        boardId: 0,
        fullStepsPerRotation: 200,
        microstepsPerFullStep: 16,
        maxSpeed: RotationalSpeed.FromDegreesPerSecond(360),
        squareCornerSpeed: RotationalSpeed.FromRevolutionsPerMinute(10),
        homingSpeed: RotationalSpeed.FromDegreesPerSecond(100),
        maxAcceleration: RotationalAcceleration.FromDegreesPerSecondSquared(3000));
}
