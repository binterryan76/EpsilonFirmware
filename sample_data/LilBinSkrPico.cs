// Startup script for "Lil Bin", a SCARA printer on a BTT SKR Pico V1.0 running epsilon_rp2040.uf2. It sets up the
// machine and connects to it, and is EpsilonDesktop's startup script (or run it with "Send code file"). Its settings
// come from the machine's old RepRapFirmware config.g (Duet WiFi). LilBinCheckWiring.cs runs on the machine it adds,
// found by its name ("Lil Bin"), with "Send code file" once this one has finished: it switches the LED on and turns
// each motor a little forward and back, to check directions and inputs before homing. The motors start disabled, so
// the bed and the arm turn by hand until the first move or home.
// Once set up, every change of the endstops and the probe is logged (press each switch, hold metal under the PINDA),
// and the hotend's temperature every 5 s while its heater is on. The hotend (its heater, thermistor and fan) is tool 0,
// active from the start.
//
// The machine: the bed spins (the proximal joint, about the bed's center, continuously) and the arm (the distal
// joint) pivots 45 mm off the bed's center, is 45 mm long and sweeps 180°: from pointing away from the center (the
// nozzle 90 mm out, where its endstop is) to pointing at it (the nozzle over the center). Seen from the bed, this is a
// SCARA arm with two 45 mm links, and both ends of the arm's sweep are singularities of the kinematics.
//
// Wiring on the SKR Pico:
//   X driver   proximal (bed) motor    step GPIO11, dir GPIO10, enable GPIO12, TMC2209 UART address 0
//   Y driver   distal (arm) motor      step GPIO6,  dir GPIO5,  enable GPIO7,  address 2
//   Z driver   Z motor                 step GPIO19, dir GPIO28, enable GPIO2,  address 1
//   E driver   extruder motor          step GPIO14, dir GPIO13, enable GPIO15, address 3
//   X-STOP     proximal endstop        GPIO4
//   Y-STOP     distal endstop          GPIO3
//   Z-STOP     PINDA probe             GPIO25 (also homes Z)
//   HE         hotend heater           GPIO23 (24 V)
//   TH0        hotend thermistor       GPIO27
//   FAN1       LED                     GPIO17
//   FAN2       hotend fan              GPIO18
// Every TMC2209 shares the UART on GPIO8 (TX) and GPIO9 (RX).
//
// What works today: the steppers (set up over the UART), homing the bed and the arm with their endstops, homing Z
// with the PINDA, moves with extrusion, probing, switching the LED, the hotend fan and the hotend heater: the
// board reads the thermistor, holds the heater at its target with a PID loop and faults (heater off, motors off) if the
// thermistor reads above MAX_HOTEND_TARGET_C + 15 °C, reads below 0 °C while heating (unplugged), or the heater stops
// heating or falls away from its target (HeaterUnreachable, HeaterRunaway). The hotend fan is temperature controlled:
// the board runs it while the hotend thermistor reads HOTEND_FAN_ON_C or more (until it cools HOTEND_FAN_HYSTERESIS_C
// below that), whatever else happens (faults, emergency stops, no host). The board saves it, so after a power cycle it
// runs the fan before the host connects. It can't be switched from the host or the Outputs box.
//
// Hotend settings to check against the Duet's config.g before the first heat:
//   - HOTEND_THERMISTOR: the M308 line for the hotend's sensor (T = resistance at 25 °C, B = beta, C). The default is
//     the Semitec 104GT-2 (T100000 B4725 C7.06e-8). A wrong model reads wrong temperatures; check that the logged
//     temperature is the room's before heating.
//   - HOTEND_PID: the heater's PID gains. RepRapFirmware's M307 model doesn't carry over; start with Klipper's example
//     gains below, watch the logged temperature settle, and lower Kp if it oscillates.
//   - MAX_HOTEND_TARGET_C (M143's limit).
//
// Mirroring: Epsilon's SCARA kinematics always bends the elbow one way (the distal angle runs from 0° when the arm
// points away from the center to 180° at the center). Stand at the bed's center and look out toward the arm's pivot,
// from above: if the nozzle swings to your LEFT as the arm folds in, the motor directions are right and prints come
// out the right way round. If it swings to the RIGHT, invert the proximal motor too: homing and moves then work, but
// every print is mirrored (Y flipped) until the kinematics gets an option for the other elbow.
//
// Limits of the current kinematics on this machine (programs should avoid them):
//   - The bed can turn forever, but the kinematics gives the bed angle from -270° to 180°, so a move that crosses the
//     line from the bed's center out along -X (Y = 0, X < 0) makes the bed turn a whole revolution backward.
//   - The bed's center and the 90 mm circle are singularities: moves through or along them are very slow there.
//
// Before running it: flash the board (see CLAUDE.md), set PORT_NAME below and power the board from its 24 V supply
// (the drivers only answer over the UART with motor power on; without it the log shows a DriverUnreachable fault). The
// RP2040 reads inputs without a pull-up, so a switch that only pulls to ground needs the board's own pull-up resistor
// (or the switch wired between 3.3 V and signal).

using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Commands.ToolCommands;
using EpsilonCore.Commands.TriggerCommands;
using EpsilonCore.Communication;
using EpsilonCore.Engine;
using EpsilonCore.Extrusion;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Triggers;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Probing;
using EpsilonCore.Scripting;
using EpsilonCore.Thermal;
using EpsilonCore.Tools;
using EpsilonCore.Units;
using GenericHelpers;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using UnitsNet;

const string PORT_NAME = "COM5";

// Motor directions, checked with LilBinCheckWiring.cs. The Duet's M569 values don't carry over (different drivers, and
// Epsilon's elbow angle has the opposite sign from RepRapFirmware's B axis).
// The bed and the arm must turn opposite ways (seen from above) when both move forward: if only one is flipped, straight
// lines come out as curves.
const bool INVERT_PROXIMAL = false;
const bool INVERT_DISTAL = false;
const bool INVERT_Z = true;
const bool INVERT_EXTRUDER = false;

// Endstop and probe polarities, checked with LilBinCheckWiring.cs: false means triggered when the pin reads high
// (RepRapFirmware's "active high").
const bool INVERT_PROXIMAL_ENDSTOP = false;
const bool INVERT_DISTAL_ENDSTOP = false;
const bool INVERT_PROBE = false;

// The TMC2209s' RMS run current (M906 800 mA; Epsilon sets the RMS current, so lower it if the motors run hot).
const double RUN_CURRENT_AMPERES = 0.8;

// The TMC2209s' UART rate. Klipper's 40000 rather than Epsilon's default 115200: the drivers share one line through a
// resistor, and at 115200 writes failed now and then with DriverUnreachable.
const uint TMC_BAUD_RATE = 40000;

// The nozzle's height when the PINDA triggers (G31 Z1.5).
const double PROBE_TRIGGER_HEIGHT_MM = 1.5;

// The hotend's thermistor and the SKR Pico's pull-up on TH0 (4.7 kOhm to 3.3 V). See the top of this file.
Thermistor HOTEND_THERMISTOR = Thermistor.Semitec104Gt2;
ElectricResistance THERMISTOR_PULLUP = ElectricResistance.FromOhms(4700);

// The hotend heater's PID gains (Klipper's example values for a 40 W hotend, on Marlin's 0 to 255 scale).
PidGains HOTEND_PID = PidGains.FromMarlin(22.2, 1.08, 114);

// The highest hotend target. The board faults 15 °C above it.
const double MAX_HOTEND_TARGET_C = 275;

// The hotend fan runs from this hotend temperature up, and stops once the hotend has cooled HOTEND_FAN_HYSTERESIS_C
// below it (RepRapFirmware's config.g ran it above 45 °C).
const double HOTEND_FAN_ON_C = 50;
const double HOTEND_FAN_HYSTERESIS_C = 5;

MotionSystemPrecisions precisions = new(
    Length.FromMillimeters(0.0001),
    Angle.FromDegrees(0.001),
    Duration.FromMicroseconds(10));

Machine lilBin = new(
    "Lil Bin",
    DisplayUnits.DefaultMetric,
    Logger,
    precisions);

// How the host reaches the board: its USB serial port, at a baud rate USB CDC ignores (but not 1200, which reboots the
// board into its bootloader). A UsbSerialDefinition with the board's serial number (its unique id, logged when it is
// identified) would find it even if Windows gives it another COM port.
CommunicatorDefinition picoCommunicator = new SerialPortDefinition(0, "SKR Pico USB", PORT_NAME);

// Pins, by the SKR Pico's GPIO names.
Pin Output(string gpio, string name) => new(gpio, name, boardId: 0, isOutput: true, isDigital: true);
Pin Input(string gpio, string name) => new(gpio, name, boardId: 0, isOutput: false, isDigital: true);

Pin uartTx = Output("GPIO8", "TMC UART TX");
Pin uartRx = Input("GPIO9", "TMC UART RX");

Pin proximalStep = Output("GPIO11", "Proximal Step"), proximalDir = Output("GPIO10", "Proximal Dir"), proximalEnable = Output("GPIO12", "Proximal Enable");
Pin distalStep = Output("GPIO6", "Distal Step"), distalDir = Output("GPIO5", "Distal Dir"), distalEnable = Output("GPIO7", "Distal Enable");
Pin zStep = Output("GPIO19", "Z Step"), zDir = Output("GPIO28", "Z Dir"), zEnable = Output("GPIO2", "Z Enable");
Pin extruderStep = Output("GPIO14", "Extruder Step"), extruderDir = Output("GPIO13", "Extruder Dir"), extruderEnable = Output("GPIO15", "Extruder Enable");

Pin proximalEndstopPin = Input("GPIO4", "X-STOP (proximal endstop)");
Pin distalEndstopPin = Input("GPIO3", "Y-STOP (distal endstop)");
Pin probePin = Input("GPIO25", "Z-STOP (PINDA)");

Pin heaterPin = Output("GPIO23", "HE (hotend heater)");
Pin thermistorPin = new("GPIO27", "TH0 (hotend thermistor)", boardId: 0, isOutput: false, isDigital: false);
Pin ledPin = Output("GPIO17", "FAN1 (LED)");
Pin hotendFanPin = Output("GPIO18", "FAN2 (hotend fan)");

// Stepper driver ids, chosen here: one per motor.
const uint PROXIMAL_DRIVER = 0, DISTAL_DRIVER = 1, Z_DRIVER = 2, EXTRUDER_DRIVER = 3;

// A driver on the SKR Pico (enable pins are active low), set up over the UART at its address with its stepper.
StepperDriver Driver(uint id, string name, Pin step, Pin direction, Pin enable, bool invert, byte address) =>
    new Tmc2209Driver(id, name, step, direction,
        new Tmc2209(uartTx, uartRx, address, ElectricCurrent.FromAmperes(RUN_CURRENT_AMPERES))
        {
            BaudRate = TMC_BAUD_RATE,
        },
        enable, InvertDirection: invert);

// The bed: M92 X46.0444 steps/° at RepRapFirmware's default 16 microsteps is 1036 full steps per turn of the bed (a
// 200 step motor geared 5.18:1). At 518 (taking M92 to be at 32 microsteps) every move turned the bed half as far as
// planned: a 20 mm square came out as a curved parallelogram about half its size.
// M203 X12000 °/min, M201 X400 °/s², M566 X300 °/min. Homing must stop at once, so its homing speed is at most its
// instant stop speed; 30 °/s finds the endstop within 12 s from anywhere.
StepperMotor proximalMotor = new(
    "Proximal (bed)",
    boardId: 0,
    fullStepsPerRotation: 1036,
    microstepsPerFullStep: 32,
    maxSpeed: RotationalSpeed.FromDegreesPerSecond(200),
    maxSquareCornerSpeed: RotationalSpeed.FromDegreesPerSecond(5),
    homingSpeed: RotationalSpeed.FromDegreesPerSecond(30),
    maxAcceleration: RotationalAcceleration.FromDegreesPerSecondSquared(400),
    driverId: PROXIMAL_DRIVER,
    instantStopSpeed: RotationalSpeed.FromDegreesPerSecond(30));

// The arm: M92 Y17.7778 steps/° at 16 microsteps is a direct 400 step (0.9°) motor. Same speeds as the bed.
StepperMotor distalMotor = new(
    "Distal (arm)",
    boardId: 0,
    fullStepsPerRotation: 400,
    microstepsPerFullStep: 32,
    maxSpeed: RotationalSpeed.FromDegreesPerSecond(200),
    maxSquareCornerSpeed: RotationalSpeed.FromDegreesPerSecond(5),
    homingSpeed: RotationalSpeed.FromDegreesPerSecond(20),
    maxAcceleration: RotationalAcceleration.FromDegreesPerSecondSquared(400),
    driverId: DISTAL_DRIVER,
    instantStopSpeed: RotationalSpeed.FromDegreesPerSecond(20));

// Z: M92 Z1600 steps/mm at 16 microsteps is 2 mm per turn of a 200 step motor. M203 Z200 mm/min, M201 Z10 mm/s²,
// M566 Z5 mm/min; homes with the PINDA at M558 F120 mm/min.
StepperMotorLinear zMotor = new(
    0,
    "Z",
    0,
    fullStepsPerRotation: 200,
    microstepsPerFullStep: 16,
    maxSpeed: Speed.FromMillimetersPerSecond(3.33),
    maxSquareCornerSpeed: Speed.FromMillimetersPerSecond(0.083),
    homingSpeed: Speed.FromMillimetersPerSecond(2),
    maxAcceleration: Acceleration.FromMillimetersPerSecondSquared(10),
    rotationDistance: Length.FromMillimeters(2),
    driverId: Z_DRIVER,
    instantStopSpeed: Speed.FromMillimetersPerSecond(2),
    // Babysteps (live Z adjustments, and LilBinCheckWiring.cs) at twice the square corner speed, so they can be seen.
    babystepSpeed: Speed.FromMillimetersPerSecond(0.167));

// The extruder: M92 E415 steps/mm at 16 microsteps is 7.711 mm per turn of a 200 step motor. M203 E1200 mm/min,
// M201 E250 mm/s², M566 E400 mm/min.
StepperMotorLinear extruderMotor = new(
    0,
    "Extruder",
    0,
    fullStepsPerRotation: 200,
    microstepsPerFullStep: 16,
    maxSpeed: Speed.FromMillimetersPerSecond(20),
    maxSquareCornerSpeed: Speed.FromMillimetersPerSecond(6.67),
    homingSpeed: Speed.FromMillimetersPerSecond(10),
    maxAcceleration: Acceleration.FromMillimetersPerSecondSquared(250),
    rotationDistance: Length.FromMillimeters(200.0 * 16 / 415),
    driverId: EXTRUDER_DRIVER,
    // Babysteps (LilBinCheckWiring.cs) faster than its square corner speed, so they can be seen. They can't be faster
    // than its instant-stop speed, since a board that stops drops them at once.
    instantStopSpeed: Speed.FromMillimetersPerSecond(11.1),
    babystepSpeed: Speed.FromMillimetersPerSecond(11.1));

// Axes (M208): X and Y from -90 to 90 mm (only the 90 mm circle is reachable), Z from -0.3 to 141 mm.
// Homing sets an axis by the endstop of the same index in its kinematics: the bed's endstop (min, at its 0°) gives X,
// the arm's (min: Epsilon's elbow angle is 0° with the arm pointing away from the center) gives Y. With both joints
// at 0° the nozzle is at (90, 0).
const uint X_AXIS = 0, Y_AXIS = 1, Z_AXIS = 2, E_AXIS = 3;
AxisLinear x = new("X", KinematicSystemId: 0,
    PosMin: Length.FromMillimeters(-90), PosMax: Length.FromMillimeters(90), PosAtMinEndstop: Length.FromMillimeters(90));
AxisLinear y = new("Y", KinematicSystemId: 0,
    PosMin: Length.FromMillimeters(-90), PosMax: Length.FromMillimeters(90), PosAtMinEndstop: Length.Zero);
AxisLinear z = new("Z", KinematicSystemId: 0,
    PosMin: Length.FromMillimeters(-0.3), PosMax: Length.FromMillimeters(141),
    PosAtMinEndstop: Length.FromMillimeters(PROBE_TRIGGER_HEIGHT_MM));
AxisLinear e = new("E", KinematicSystemId: 0,
    PosMin: Length.FromMeters(-1000), PosMax: Length.FromMeters(1000));

// Endstop ids, in the order they are added.
const uint PROXIMAL_ENDSTOP = 0, DISTAL_ENDSTOP = 1, Z_ENDSTOP = 2;

// The digital inputs the endstops and the probe read. The PINDA is both the Z endstop and the Z probe.
IoDeviceKey proximalEndstopInput = new(IoDeviceType.Endstop, 0);
IoDeviceKey distalEndstopInput = new(IoDeviceType.Endstop, 1);
IoDeviceKey pindaInput = new(IoDeviceType.ZProbe, 0);


// Builds the machine from an empty state; the engine runs it again to rebuild the machine after a fault that needs it,
// so it only enqueues commands.
async Task<Result> InitializeLilBin(EpsilonEngine engine, uint machineId)
{
    Result<BoardIdentity> identity = await engine.ConnectBoardAsync(machineId, picoCommunicator);
    if (identity.IsError)
        return identity.Exception!;
    BoardIdentity board = identity.Value!;
    Logger.Log($"Identified '{board.BoardName}': firmware {board.FirmwareVersion}, clock {board.ClockFrequency}.");

    engine.EnqueueCommands(machineId,
    [
        new AddCommunicatorDefinitionCommand(picoCommunicator),
        new AddBoardCommand(new Board("SKR Pico", picoCommunicator.Id, board)),

        new AddPinCommand(uartTx), new AddPinCommand(uartRx),
        new AddPinCommand(proximalStep), new AddPinCommand(proximalDir), new AddPinCommand(proximalEnable),
        new AddPinCommand(distalStep), new AddPinCommand(distalDir), new AddPinCommand(distalEnable),
        new AddPinCommand(zStep), new AddPinCommand(zDir), new AddPinCommand(zEnable),
        new AddPinCommand(extruderStep), new AddPinCommand(extruderDir), new AddPinCommand(extruderEnable),
        new AddPinCommand(proximalEndstopPin), new AddPinCommand(distalEndstopPin), new AddPinCommand(probePin),
        new AddPinCommand(heaterPin), new AddPinCommand(thermistorPin),
        new AddPinCommand(ledPin, LiveAdjustable: true),
        // Not live adjustable: the board switches the hotend fan by temperature.
        new AddPinCommand(hotendFanPin),

        // The endstops' switches and the PINDA as digital inputs: Endstop 0, Endstop 1 and ZProbe 0.
        new AddIoDeviceCommand(new DigitalInput(proximalEndstopInput, "Proximal Endstop", proximalEndstopPin, INVERT_PROXIMAL_ENDSTOP)),
        new AddIoDeviceCommand(new DigitalInput(distalEndstopInput, "Distal Endstop", distalEndstopPin, INVERT_DISTAL_ENDSTOP)),
        new AddIoDeviceCommand(new DigitalInput(pindaInput, "PINDA", probePin, INVERT_PROBE)),

        // M574 X1 S1, Y2 S1 (the arm's high end in RepRapFirmware is its low end here), and Z with the probe (M574 Z1 S2).
        new AddEndstopCommand(new Endstop("Proximal Endstop", proximalEndstopInput, isMinEndstop: true)),
        new AddEndstopCommand(new Endstop("Distal Endstop", distalEndstopInput, isMinEndstop: true)),
        new AddEndstopCommand(new Endstop("Z Probe Endstop", pindaInput, isMinEndstop: true)),

        new AddLinearAxisCommand(x),
        new AddLinearAxisCommand(y),
        new AddLinearAxisCommand(z),
        new AddLinearAxisCommand(e),

        // The TMC2209s in the X, Y, Z and E sockets.
        new AddStepperDriverCommand(Driver(PROXIMAL_DRIVER, "X Driver (bed)", proximalStep, proximalDir, proximalEnable, INVERT_PROXIMAL, address: 0)),
        new AddStepperDriverCommand(Driver(DISTAL_DRIVER, "Y Driver (arm)", distalStep, distalDir, distalEnable, INVERT_DISTAL, address: 2)),
        new AddStepperDriverCommand(Driver(Z_DRIVER, "Z Driver", zStep, zDir, zEnable, INVERT_Z, address: 1)),
        new AddStepperDriverCommand(Driver(EXTRUDER_DRIVER, "E Driver", extruderStep, extruderDir, extruderEnable, INVERT_EXTRUDER, address: 3)),

        new AddActuatorRotationalCommand(proximalMotor),
        new AddActuatorRotationalCommand(distalMotor),
        new AddActuatorLinearCommand(zMotor),
        new AddActuatorLinearCommand(extruderMotor),

        // M669 K4 P45 D45: seen from the bed, a SCARA arm with two 45 mm links about the bed's center.
        new AddKinematicsCommand(
            new KinematicsScara2D("SCARA (bed and arm)", Length.FromMillimeters(45), Length.FromMillimeters(45)),
            [], [0, 1], [X_AXIS, Y_AXIS], [], [EndstopSet.MinOnly(PROXIMAL_ENDSTOP), EndstopSet.MinOnly(DISTAL_ENDSTOP)]),
        new AddKinematicsCommand(new KinematicsLinear("Z"), [0], [], [Z_AXIS], [], [EndstopSet.MinOnly(Z_ENDSTOP)]),

        // Heater 0, thermometer 0 and temperature controller 0: the hotend.
        new AddHeaterCommand(new Heater("Hotend Heater", heaterPin, Activated: false, HeaterKind.Hotend)),
        new AddThermometerCommand(new Thermometer("Hotend Thermistor", thermistorPin, HOTEND_THERMISTOR, THERMISTOR_PULLUP)),
        new AddTempControllerCommand(new TempController("Hotend", heaterId: 0, thermometerId: 0,
            Temperature.FromDegreesCelsius(MAX_HOTEND_TARGET_C), HOTEND_PID)),
        new AddExtruderCommand(new Extruder("Extruder", E_AXIS, 1, HeaterId: 0)),

        // M558 P5 F120 with G31 X0 Y0 Z1.5: the PINDA is at the nozzle and triggers 1.5 mm above the bed.
        new AddZProbeCommand(new ZProbe("PINDA", pindaInput, X_AXIS, Y_AXIS, Z_AXIS)
        {
            ZOffset = Length.FromMillimeters(PROBE_TRIGGER_HEIGHT_MM),
            Speed = Speed.FromMillimetersPerSecond(2),
        }),
    ]);
    Result setup = await engine.WhenAllCommandsComplete(machineId);
    if (setup.IsError)
        return setup;

    // The LED and the hotend fan, as I/O devices (LED 0 and fan 0). The LED is switched with
    // SetPinOutputImmediateCommand (on its live adjustable pin); the board switches the fan by the hotend thermistor
    // (thermometer 0).
    IoDeviceKey hotendFan = new(IoDeviceType.Fan, 0);
    engine.EnqueueCommands(machineId,
    [
        new AddIoDeviceCommand(new DigitalOutput(new IoDeviceKey(IoDeviceType.Led, 0), "LED", ledPin)),
        new AddIoDeviceCommand(new DigitalOutput(hotendFan, "Hotend Fan", hotendFanPin)
        {
            TemperatureControl = new TemperatureControl(0, Temperature.FromDegreesCelsius(HOTEND_FAN_ON_C))
            {
                Hysteresis = TemperatureDelta.FromKelvins(HOTEND_FAN_HYSTERESIS_C),
            },
        }),

        // Tool 0, the hotend: its heater, thermistor and fan (its temperature controller and the extruder come with
        // the heater). It has no offset, and it is mounted, so it is active from the start.
        new AddToolCommand(new Tool(0, "Hotend") { Entities = [new HeaterKey(0), new ThermometerKey(0), hotendFan] }),
        new SetActiveToolCommand(new ToolKey(0)),

        // The board enables each driver when it sets its stepper up, which would hold the motors locked from the
        // start: free them, so the bed and the arm can be turned by hand. The next move or home enables them again.
        new SetMotorsEnabledCommand(false),
    ]);
    return await engine.WhenAllCommandsComplete(machineId);
}

// Sends an immediate command and stops the script with the error if it fails.
async Task SendOrThrow(IImmediateCommand command)
{
    Result result = await Engine.SendImmediateAsync(lilBin.Id, command);
    if (result.IsError)
        throw new Exception($"'{command.Description}' failed: {result.Exception!.Message}", result.Exception);
}

Engine.AddMachineQueue(lilBin, InitializeLilBin);

// Log every endstop and probe change (from WatchPinImmediateCommand below).
Engine.EnqueueCommands(lilBin.Id,
[
    new AddTriggerCommand(Trigger.On<DigitalInputChangedEvent>("Log input changes", null, (change, machine) =>
    {
        string name = machine.CurrentState.Entities.IoDevices.TryGetValue(change.Input, out IoDevice input) ? input.Name : change.Input.ToString();
        Logger.Log($"{name} is now {(change.Active ? "triggered" : "not triggered")} (its pin reads {(change.High ? "high" : "low")}).");
    })),

    // Log the hotend's temperature and heater power every 5 s while the heater is on.
    new AddTriggerCommand(Trigger.OnTimer("Log hotend temperature", Duration.FromSeconds(5),
        (_, machine) => machine.CurrentState.Entities.Heaters.TryGetValue(0, out Heater heater) && heater.Activated,
        (_, machine) =>
        {
            TempController hotend = machine.CurrentState.Entities.TempControllers[0];
            string temperature = machine.Measured.GetTemp(hotend.ThermometerId) is Temperature measured
                ? $"{measured.DegreesCelsius:0.0} °C"
                : "not read yet";
            double power = machine.Measured.HeaterPowers.TryGetValue(hotend.Id, out double reported) ? reported : 0;
            Logger.Log($"Hotend {temperature} (target {hotend.TargetTemp.DegreesCelsius:0} °C, power {power:P0}).");
        })),
]);

// Lil Bin's own Home script, replacing the supported one, so G28 and the Home buttons use it. The supported one homes
// Z with the PINDA wherever homing the bed and the arm left the nozzle: at (90, 0), on the bed's edge, where the PINDA
// is only partly over the sheet and triggers late, so the nozzle ends up lower than Z says (a slicer's "G1 Z.2" then
// presses it into the bed and the arm can't fold in). This one homes Z away from the edge and center, at
// (Z_HOME_X_MM, 0), then lifts to Z_HOME_LIFT_MM. Homing Z homes the
// bed and the arm first if they aren't homed, since the nozzle has to move there. Before homing the bed and the arm it
// lifts Z to Z_HOME_LIFT_MM if Z is homed and lower.
const double Z_HOME_X_MM = 40;
const double Z_HOME_LIFT_MM = 5;
string lilBinHome = $$"""
    using System.Collections.Immutable;
    using EpsilonCore.Commands.MotionCommands;

    ScriptCall call = Call ?? throw new InvalidOperationException("Home is called with a RunScriptCommand.");
    string[] names = Args.GetOr("Axes", "").Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries);
    string? unknown = names.FirstOrDefault(name => name.ToUpperInvariant() is not ("X" or "Y" or "Z"));
    if (unknown is not null)
        return (Result)new ArgumentException($"Lil Bin can't home axis '{unknown}': only X, Y and Z have endstops.");

    bool homeZ = names.Length == 0 || names.Any(name => name.Equals("Z", StringComparison.OrdinalIgnoreCase));
    bool armHomed = call.State.Entities.AxesLinear[{{X_AXIS}}].Pos is not null && call.State.Entities.AxesLinear[{{Y_AXIS}}].Pos is not null;
    bool homeArm = names.Length == 0 || names.Any(name => !name.Equals("Z", StringComparison.OrdinalIgnoreCase)) || !armHomed;

    MoveCommand Move(uint axis, double mm, double speed) => MoveCommand.New(
        ImmutableDictionary<uint, Length>.Empty.Add(axis, Length.FromMillimeters(mm)),
        Speed.FromMillimetersPerSecond(speed), source: call.Source).Value!;

    List<ICommand> commands = [];
    // Homing spins the bed and swings the arm, so a nozzle near the bed would be dragged: if Z is known, lift it to
    // Z_HOME_LIFT_MM first (an unhomed Z can't move; raise it by hand before the first home after power-up).
    Length? z = call.State.Entities.AxesLinear[{{Z_AXIS}}].Pos;
    if (homeArm && z is Length height && height < Length.FromMillimeters({{Z_HOME_LIFT_MM}}))
        commands.Add(Move({{Z_AXIS}}, {{Z_HOME_LIFT_MM}}, 3));
    if (homeArm)
        commands.Add(new MoveIntoEndstopsCommand([{{PROXIMAL_ENDSTOP}}, {{DISTAL_ENDSTOP}}], call.Source));
    if (homeZ)
    {
        commands.Add(MoveCommand.New(
            ImmutableDictionary<uint, Length>.Empty
                .Add({{X_AXIS}}, Length.FromMillimeters({{Z_HOME_X_MM}}))
                .Add({{Y_AXIS}}, Length.Zero),
            Speed.FromMillimetersPerSecond(20), source: call.Source).Value!);
        commands.Add(new MoveIntoEndstopsCommand([{{Z_ENDSTOP}}], call.Source));
        commands.Add(Move({{Z_AXIS}}, {{Z_HOME_LIFT_MM}}, 3));
    }
    return call.Enqueue(commands);
    """;
Result homeRegistered = RegisterScript(SupportedScripts.HOME, lilBinHome, lilBin,
    [new ScriptParameter("Axes", typeof(string), "The axes to home (X, Y, Z), separated by spaces or commas; empty for all", "")],
    estimate: (state, args) => SupportedScriptCommands.EstimateHome(state, args) + Duration.FromSeconds(10));
if (homeRegistered.IsError)
    throw homeRegistered.Exception!;

Result initialized = await InitializeLilBin(Engine, lilBin.Id);
if (initialized.IsError)
    throw initialized.Exception!;

// Wait for the clock sync to be measured (it needs 2 s of samples), so commands are scheduled on the board's clock.
await Task.Delay(3000);

foreach (IoDeviceKey input in (IoDeviceKey[])[proximalEndstopInput, distalEndstopInput, pindaInput])
    await SendOrThrow(new WatchPinImmediateCommand(input, Duration.FromMilliseconds(5)));

// The thermistor reports every 250 ms; at room temperature it should read about the room's temperature.
await Task.Delay(500);
Logger.Log(lilBin.Measured.GetTemp(0) is Temperature hotendTemperature
    ? $"The hotend thermistor reads {hotendTemperature.DegreesCelsius:0.0} °C."
    : "The hotend thermistor hasn't reported yet.");

Logger.Log("Lil Bin is set up. Send LilBinCheckWiring.cs to check its wiring, or home it and send a G-code file.");
