// Checks the wiring of "Lil Bin" (the SCARA printer on an SKR Pico) before homing. Run LilBinSkrPico.cs first (it is
// the startup script), then send this one with "Send code file". It doesn't home or move the machine: it switches the
// LED on, then turns each motor a little forward and back, one at a time, so you can check the directions (the hotend
// fan is temperature controlled, so it is checked by heating: it should start once the hotend reaches HOTEND_FAN_ON_C
// in LilBinSkrPico.cs):
//   - Proximal (+30°): seen from the bed's frame, the arm turns counter-clockwise, so the bed turns CLOCKWISE seen
//     from above (but see the mirroring note in LilBinSkrPico.cs).
//   - Distal (+30°): the arm folds in, toward the bed's center (away from its endstop).
//   - Z (+Z_MM): the nozzle moves up, away from the bed.
//   - Extruder (+EXTRUDER_MM): filament is pushed toward the nozzle (take it out first).
// Flip INVERT_* in LilBinSkrPico.cs for any motor that goes the wrong way, and restart EpsilonDesktop.
//
// LilBinSkrPico.cs logs every change of the endstops and the probe, during this check and after it: press each switch
// and hold metal under the PINDA. A switch should be logged as triggered when pressed; if it isn't, flip its
// INVERT_*_ENDSTOP (or INVERT_PROBE) in LilBinSkrPico.cs.
//
// Before running it: leave the arm partway through its sweep (or against its endstop), so folding in 30° can't hit
// anything, and give Z room to rise.
//
// Each motor moves at its babystep speed (set in LilBinSkrPico.cs).

using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using GenericHelpers;
using System;
using System.Linq;
using System.Threading.Tasks;
using UnitsNet;

// How far the wiring check turns each motor.
const double PROXIMAL_DEGREES = 30, DISTAL_DEGREES = 30;
const double Z_MM = 5, EXTRUDER_MM = 50;

// Actuator ids, in the order LilBinSkrPico.cs adds them.
const uint PROXIMAL = 0, DISTAL = 1;
const uint Z = 0, EXTRUDER = 1;

Machine lilBin = Engine.GetMachine("Lil Bin")
    ?? throw new InvalidOperationException("There is no machine named 'Lil Bin': run LilBinSkrPico.cs first.");

// Sends an immediate command and stops the script with the error if it fails.
async Task SendOrThrow(IImmediateCommand command)
{
    Result result = await Engine.SendImmediateAsync(lilBin.Id, command);
    if (result.IsError)
        throw new Exception($"'{command.Description}' failed: {result.Exception!.Message}", result.Exception);
}

// Turns one motor forward and back, waiting for each half to finish plus a second, so only one motor moves at a time.
// The distance is in the motor's units (degrees or mm) and its limits in microsteps.
async Task Nudge(string what, BabystepImmediateCommand forward, BabystepImmediateCommand back, double distance, double microstepsPerUnit,
    StepperLimits limits)
{
    double microsteps = distance * microstepsPerUnit;
    double seconds = microsteps / limits.BabystepSpeed + limits.BabystepSpeed / limits.BabystepAcceleration;
    int halfMs = (int)Math.Ceiling(1000 * seconds) + 1000;
    Logger.Log($"{what} ({2 * halfMs / 1000.0:0} s)...");
    await SendOrThrow(forward);
    await Task.Delay(halfMs);
    await SendOrThrow(back);
    await Task.Delay(halfMs);
}

await SendOrThrow(new SetPinOutputImmediateCommand(new IoDeviceKey(IoDeviceType.Led, 0), 1));
Logger.Log("The LED should be on. Press each endstop and hold metal under the PINDA; each change is logged.");
Logger.Log("The hotend fan is switched by its board: it should start once the hotend heats past HOTEND_FAN_ON_C (set in LilBinSkrPico.cs) and stay on while it is that hot.");
// A cold hotend's thermistor should read about the room's temperature; far off, check the thermistor in LilBinSkrPico.cs.
Logger.Log(lilBin.Measured.GetTemp(0) is UnitsNet.Temperature hotendTemperature
    ? $"The hotend thermistor reads {hotendTemperature.DegreesCelsius:0.0} °C."
    : "The hotend thermistor hasn't reported a temperature.");

StepperMotor proximal = (StepperMotor)lilBin.CurrentState.Entities.ActuatorsRotational[PROXIMAL];
StepperMotor distal = (StepperMotor)lilBin.CurrentState.Entities.ActuatorsRotational[DISTAL];
StepperMotorLinear z = (StepperMotorLinear)lilBin.CurrentState.Entities.ActuatorsLinear[Z];
StepperMotorLinear extruder = (StepperMotorLinear)lilBin.CurrentState.Entities.ActuatorsLinear[EXTRUDER];

// Microsteps per degree and per mm.
double PerDegree(StepperMotor motor) => motor.MicrostepsPerUnit * Math.PI / 180;
double PerMm(StepperMotorLinear motor) => motor.MicrostepsPerUnit / 1000;

await Nudge($"Proximal +{PROXIMAL_DEGREES}°: the bed turns clockwise seen from above (see the mirroring note), then back",
    BabystepImmediateCommand.Rotational(PROXIMAL, Angle.FromDegrees(PROXIMAL_DEGREES)), BabystepImmediateCommand.Rotational(PROXIMAL, Angle.Zero),
    PROXIMAL_DEGREES, PerDegree(proximal), proximal.Limits);
await Nudge($"Distal +{DISTAL_DEGREES}°: the arm folds toward the bed's center, then back",
    BabystepImmediateCommand.Rotational(DISTAL, Angle.FromDegrees(DISTAL_DEGREES)), BabystepImmediateCommand.Rotational(DISTAL, Angle.Zero),
    DISTAL_DEGREES, PerDegree(distal), distal.Limits);
await Nudge($"Z +{Z_MM} mm: the nozzle rises, then back",
    BabystepImmediateCommand.Linear(Z, Length.FromMillimeters(Z_MM)), BabystepImmediateCommand.Linear(Z, Length.Zero),
    Z_MM, PerMm(z), z.Limits);
await Nudge($"Extruder +{EXTRUDER_MM} mm: filament goes toward the nozzle, then back",
    BabystepImmediateCommand.Linear(EXTRUDER, Length.FromMillimeters(EXTRUDER_MM)), BabystepImmediateCommand.Linear(EXTRUDER, Length.Zero),
    EXTRUDER_MM, PerMm(extruder), extruder.Limits);

Logger.Log("Wiring check finished. Send LilBinHomeAndTest.cs to home and run the test moves.");
