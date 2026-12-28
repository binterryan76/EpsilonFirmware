using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Communication;
using EpsilonCore.Engine;
using EpsilonCore.Helpers;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Units;
using GenericHelpers;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using UnitsNet;
using System.Linq;
using System.Threading.Tasks;

MotionSystemPrecisions precisions = new(
    Length.FromMillimeters(0.0001),
    Angle.FromDegrees(0.001),
    Duration.FromMicroseconds(10));

Machine mainMachine = new(
    "Binter Printer",
    DisplayUnits.DefaultMetric,
    Logger,
    precisions);

KinematicsScara2D kinematics = new(
    "Kinematics Scara 2D",
    Length.FromMillimeters(30),
    Length.FromMillimeters(30));

StepperMotor stepperMotorProximal = new(
    "Proximal Motor",
    boardId: 0,
    fullStepsPerRotation: 200,
    microstepsPerFullStep: 16,
    maxSpeed: RotationalSpeed.FromDegreesPerSecond(360),
    maxSquareCornerSpeed: RotationalSpeed.FromRevolutionsPerMinute(10),
    homingSpeed: RotationalSpeed.FromDegreesPerSecond(100),
    maxAcceleration: RotationalAcceleration.FromDegreesPerSecondSquared(3000));

StepperMotor stepperMotorDistal = new(
    "Distal Motor",
    boardId: 0,
    fullStepsPerRotation: 200,
    microstepsPerFullStep: 16,
    maxSpeed: RotationalSpeed.FromDegreesPerSecond(200),
    maxSquareCornerSpeed: RotationalSpeed.FromRevolutionsPerMinute(15),
    homingSpeed: RotationalSpeed.FromDegreesPerSecond(100),
    maxAcceleration: RotationalAcceleration.FromDegreesPerSecondSquared(2000));

AxisLinear x = new(
    "X",
    KinematicSystemId: 0,
    PosMin: Length.FromMillimeters(0),
    PosMax: Length.FromMillimeters(400),
    PosAtMinEndstop: Length.FromMillimeters(0),
    PosAtMaxEndstop: Length.FromMillimeters(400),
    Pos: Length.FromMillimeters(5));

AxisLinear y = new(
    "Y",
    KinematicSystemId: 0,
    PosMin: Length.FromMillimeters(0),
    PosMax: Length.FromMillimeters(300),
    PosAtMinEndstop: Length.FromMillimeters(0),
    PosAtMaxEndstop: Length.FromMillimeters(300),
    Pos: Length.FromMillimeters(5));

AxisLinear z = new(
    "Z",
    KinematicSystemId: 0,
    PosMin: Length.FromMillimeters(0),
    PosMax: Length.FromMillimeters(200),
    PosAtMinEndstop: Length.FromMillimeters(0),
    PosAtMaxEndstop: Length.FromMillimeters(200));
	
AxisLinear w = new(
    "W",
    KinematicSystemId: 0,
    PosMin: Length.FromMillimeters(0),
    PosMax: Length.FromMillimeters(200),
    PosAtMinEndstop: Length.FromMillimeters(0),
    PosAtMaxEndstop: Length.FromMillimeters(200));


// How the host reaches the Octopus Pro: its USB serial port (set the port it shows up on).
CommunicatorDefinition mainCommunicator = new SerialPortDefinition(0, "Octopus Pro USB", "COM3");


// Builds the machine from an empty state. The engine runs it again to rebuild the machine after a communication
// fault that needs it (a board rebooted or was lost for too long), so it must only enqueue commands.
async Task<Result> InitializeMainMachine(EpsilonEngine engine, uint machineId)
{
    // The board reports its pins, clock and buffer; asked again on every rebuild, in case it was reflashed.
    Result<BoardIdentity> identity = await engine.ConnectBoardAsync(machineId, mainCommunicator);
    if (identity.IsError)
        return identity.Exception!;

    // The X and Y endstops are on the Octopus Pro's ENDSTOP_0 (PG6) and ENDSTOP_1 (PG9) inputs.
    engine.EnqueueCommand(machineId, new AddCommunicatorDefinitionCommand(mainCommunicator, CommandSource.Here("StartupFile.cs")));
    engine.EnqueueCommand(machineId, new AddBoardCommand(
        new Board("BTT Octopus Pro V1.0", mainCommunicator.Id, identity.Value!), CommandSource.Here("StartupFile.cs")));
    engine.EnqueueCommand(machineId, new AddPinCommand(
        new Pin("PG6", "X Endstop Pin", boardId: 0, isOutput: false, isDigital: true), CommandSource.Here("StartupFile.cs")));
    engine.EnqueueCommand(machineId, new AddPinCommand(
        new Pin("PG9", "Y Endstop Pin", boardId: 0, isOutput: false, isDigital: true), CommandSource.Here("StartupFile.cs")));

    Result boardResult = await engine.WhenAllCommandsComplete(machineId);
    if (boardResult.IsError)
        return boardResult;

    IEnumerable<IPin> pins = engine.GetMachine(machineId)!.CurrentState.Entities.Pins.Values;
    IPin endstopPinX = pins.First(pin => pin.Name == "X Endstop Pin");
    IPin endstopPinY = pins.First(pin => pin.Name == "Y Endstop Pin");
    IoDeviceKey endstopInputX = new(IoDeviceType.Endstop, 0);
    IoDeviceKey endstopInputY = new(IoDeviceType.Endstop, 1);
    Endstop endstopX = new("X Endstop", endstopInputX, isMinEndstop: true);
    Endstop endstopY = new("Y Endstop", endstopInputY, isMinEndstop: true);
    EndstopSet endstopSetX = EndstopSet.MinOnly(0);
    EndstopSet endstopSetY = EndstopSet.MinOnly(1);

    List<ICommand> commands =
    [
        new AddIoDeviceCommand(new DigitalInput(endstopInputX, "X Endstop", endstopPinX), CommandSource.Here("StartupFile.cs")),
        new AddIoDeviceCommand(new DigitalInput(endstopInputY, "Y Endstop", endstopPinY), CommandSource.Here("StartupFile.cs")),
        new AddEndstopCommand(endstopX, CommandSource.Here("StartupFile.cs")),
        new AddEndstopCommand(endstopY, CommandSource.Here("StartupFile.cs")),
        new AddLinearAxisCommand(x, CommandSource.Here("StartupFile.cs")),
        new AddLinearAxisCommand(y, CommandSource.Here("StartupFile.cs")),
        new AddLinearAxisCommand(z, CommandSource.Here("StartupFile.cs")),
    	new AddLinearAxisCommand(w, CommandSource.Here("StartupFile.cs")),
        new AddActuatorRotationalCommand(stepperMotorProximal, CommandSource.Here("StartupFile.cs")),
        new AddActuatorRotationalCommand(stepperMotorDistal, CommandSource.Here("StartupFile.cs")),
        new AddKinematicsCommand(kinematics, [], [0, 1], [0, 1], [], [endstopSetX, endstopSetY], CommandSource.Here("StartupFile.cs")),
    ];

    engine.EnqueueCommands(machineId, commands);
    Result setupResult = await engine.WhenAllCommandsComplete(machineId);
    if (setupResult.IsError)
        return setupResult;

    return Result.Success;
}

Engine.AddMachineQueue(mainMachine, InitializeMainMachine);
Result initializeResult = await InitializeMainMachine(Engine, mainMachine.Id);
if (initializeResult.IsError)
    throw initializeResult.Exception!;
