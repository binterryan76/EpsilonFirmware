// The stage 5 hardware check: a BTT SKR Pico running epsilon_rp2040.uf2 turns two stepper motors, plugged into its X
// and Y driver sockets, along curves: the joints of a small SCARA arm (two 30 mm links) moving its tip back and forth.
// Nothing needs to be attached to the motors. Run it from EpsilonDesktop with "Send code file".
//
// Before running it:
// 1. Flash the board (see SkrPicoBlink.cs) and set PORT_NAME below.
// 2. Plug motors into the X and Y sockets and power the board from its 12/24 V supply (the drivers need it).
// 3. Check RUN_CURRENT against your motors' rated current (use about 70 % of it; start low). The host sets each
//    TMC2209 over the board's UART (GPIO8 and GPIO9; X is address 0, Y address 2): MICROSTEPS, the current and
//    spreadCycle. The drivers only answer with motor power on; without it the log shows a DriverUnreachable fault.
//    Without a motor in the Y socket, set USE_Y = false.
//
// What to look for: smooth, quiet moves with no stalls; both motors end where they started after each back and forth
// (mark the shafts with tape); the log shows no faults.

using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Communication;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Units;
using GenericHelpers;
using System;
using System.Collections.Immutable;
using System.Threading.Tasks;
using UnitsNet;

const string PORT_NAME = "COM5";
const int MICROSTEPS = 16;
const double RUN_CURRENT_AMPERES = 0.6;
const bool USE_Y = true;
const int BACK_AND_FORTH = 5;

MotionSystemPrecisions precisions = new(
    Length.FromMillimeters(0.0001),
    Angle.FromDegrees(0.001),
    Duration.FromMicroseconds(10));

Machine picoMachine = new(
    "SKR Pico Steppers",
    DisplayUnits.DefaultMetric,
    Logger,
    precisions);

// How the host reaches the board: its USB serial port, at a baud rate USB CDC ignores (but not 1200, which reboots the
// board into its bootloader). A UsbSerialDefinition with the board's serial number (its unique id, logged when it is
// identified) would find it even if Windows gives it another COM port.
CommunicatorDefinition picoCommunicator = new SerialPortDefinition(0, "SKR Pico USB", PORT_NAME);

// A digital output on the board, by its GPIO name.
Pin Output(string gpio, string name) => new(gpio, name, boardId: 0, isOutput: true, isDigital: true);

// The UART every TMC2209 on the SKR Pico shares.
Pin uartTx = Output("GPIO8", "TMC UART TX");
Pin uartRx = new("GPIO9", "TMC UART RX", boardId: 0, isOutput: false, isDigital: true);

// A driver in one of the SKR Pico's sockets (enable pins are active low), set up over the UART at an address.
StepperDriver Driver(uint id, string name, Pin step, Pin direction, Pin enable, byte address) =>
    new Tmc2209Driver(id, name, step, direction,
        new Tmc2209(uartTx, uartRx, address, ElectricCurrent.FromAmperes(RUN_CURRENT_AMPERES)), enable);

// A motor on the driver with an id, or on none.
StepperMotor Motor(string name, uint? driverId) => new(
    name,
    boardId: 0,
    fullStepsPerRotation: 200,
    microstepsPerFullStep: MICROSTEPS,
    maxSpeed: RotationalSpeed.FromRevolutionsPerSecond(2),
    maxSquareCornerSpeed: RotationalSpeed.FromRevolutionsPerMinute(10),
    homingSpeed: RotationalSpeed.FromDegreesPerSecond(100),
    maxAcceleration: RotationalAcceleration.FromDegreesPerSecondSquared(3000),
    driverId: driverId);

// Builds the machine from an empty state; the engine runs it again to rebuild the machine after a fault that needs it.
async Task<Result> InitializePicoMachine(EpsilonEngine engine, uint machineId)
{
    Result<BoardIdentity> identity = await engine.ConnectBoardAsync(machineId, picoCommunicator);
    if (identity.IsError)
        return identity.Exception!;
    BoardIdentity board = identity.Value!;
    Logger.Log($"Identified '{board.BoardName}': firmware {board.FirmwareVersion}, clock {board.ClockFrequency}.");

    // The SKR Pico's X driver: step GPIO11, direction GPIO10, enable GPIO12; Y: step GPIO6, direction GPIO5, enable GPIO7.
    Pin xStep = Output("GPIO11", "X Step"), xDirection = Output("GPIO10", "X Direction"), xEnable = Output("GPIO12", "X Enable");
    Pin yStep = Output("GPIO6", "Y Step"), yDirection = Output("GPIO5", "Y Direction"), yEnable = Output("GPIO7", "Y Enable");
    Length arm = Length.FromMillimeters(30);

    // The arm's tip starts at (40, 10), homed: wherever the motors are now counts as there.
    AxisLinear x = new("X", KinematicSystemId: 0,
        PosMin: Length.FromMillimeters(-60), PosMax: Length.FromMillimeters(60), Pos: Length.FromMillimeters(40));
    AxisLinear y = new("Y", KinematicSystemId: 0,
        PosMin: Length.FromMillimeters(-60), PosMax: Length.FromMillimeters(60), Pos: Length.FromMillimeters(10));

    // Without a Y motor, the distal joint is planned but no board drives it.
    engine.EnqueueCommands(machineId,
    [
        new AddCommunicatorDefinitionCommand(picoCommunicator),
        new AddBoardCommand(new Board("SKR Pico", picoCommunicator.Id, board)),
        new AddPinCommand(uartTx), new AddPinCommand(uartRx),
        new AddPinCommand(xStep), new AddPinCommand(xDirection), new AddPinCommand(xEnable),
        new AddPinCommand(yStep), new AddPinCommand(yDirection), new AddPinCommand(yEnable),
        new AddLinearAxisCommand(x),
        new AddLinearAxisCommand(y),
        new AddStepperDriverCommand(Driver(0, "X Driver", xStep, xDirection, xEnable, address: 0)),
        new AddStepperDriverCommand(Driver(1, "Y Driver", yStep, yDirection, yEnable, address: 2)),
        new AddActuatorRotationalCommand(Motor("Proximal (X socket)", driverId: 0)),
        new AddActuatorRotationalCommand(Motor("Distal (Y socket)", driverId: USE_Y ? 1 : null)),
        new AddKinematicsCommand(new KinematicsScara2D("SCARA", arm, arm), [], [0, 1], [0, 1], [], []),
    ]);
    return await engine.WhenAllCommandsComplete(machineId);
}

// A move of the arm's tip, in mm, at a speed in mm/s.
MoveCommand Move(double xMm, double yMm, double speed) =>
    MoveCommand.New(
        ImmutableDictionary<uint, Length>.Empty.Add(0, Length.FromMillimeters(xMm)).Add(1, Length.FromMillimeters(yMm)),
        Speed.FromMillimetersPerSecond(speed)).Value!;

Engine.AddMachineQueue(picoMachine, InitializePicoMachine);
Result initialized = await InitializePicoMachine(Engine, picoMachine.Id);
if (initialized.IsError)
    throw initialized.Exception!;

// Wait for the clock sync to be measured (it needs 2 s of samples), so the moves are scheduled on the board's clock.
await Task.Delay(3000);

// Slow, then faster, then a zigzag of short moves joined without stopping; each pass ends back at (40, 10).
for (int pass = 0; pass < BACK_AND_FORTH; pass++)
{
    double speed = 20 + (pass * 20);
    Engine.EnqueueCommands(picoMachine.Id,
    [
        Move(-10, 45, speed),
        Move(10, 30, speed),
        Move(20, 40, speed),
        Move(30, 25, speed),
        Move(40, 10, speed),
    ]);
}

Result moved = await Engine.WhenAllCommandsComplete(picoMachine.Id);
Logger.Log(moved.IsSuccess
    ? $"Moves finished at X {picoMachine.CurrentState.Entities.AxesLinear[0].Pos}, Y {picoMachine.CurrentState.Entities.AxesLinear[1].Pos}."
    : $"Moves failed: {moved.Exception!.Message}");
