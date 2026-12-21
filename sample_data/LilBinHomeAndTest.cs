// Homes "Lil Bin" (the SCARA printer on an SKR Pico), probes the bed, heats the hotend and runs test moves. Run LilBinSkrPico.cs first
// (it is the startup script) and check the wiring with LilBinCheckWiring.cs, then send this one with "Send code file".
//
// Before running it: raise the nozzle well clear of the bed, because homing spins the bed and swings the arm before Z
// is homed.
//
// With EXTRUDE set, the hotend heats to HOTEND_TEMP_C while the machine homes and probes (with the hotend fan on), the
// square waits until it is within 3 °C, extrudes along it, and the heater turns off at the end. Check the hotend
// settings at the top of LilBinSkrPico.cs and load filament first. Without EXTRUDE nothing heats or extrudes.

using EpsilonCore.Commands;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Commands.ThermalCommands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Probing;
using GenericHelpers;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using UnitsNet;

// True to heat the hotend and extrude during the test moves.
const bool EXTRUDE = true;

// The hotend's temperature for extruding (PLA).
const double HOTEND_TEMP_C = 210;

// Temperature controller 0 is the hotend (LilBinSkrPico.cs).
const uint HOTEND = 0;

// Axis and endstop ids, in the order LilBinSkrPico.cs adds them.
const uint X_AXIS = 0, Y_AXIS = 1, Z_AXIS = 2, E_AXIS = 3;
const uint PROXIMAL_ENDSTOP = 0, DISTAL_ENDSTOP = 1, Z_ENDSTOP = 2;

Machine lilBin = Engine.GetMachine("Lil Bin")
    ?? throw new InvalidOperationException("There is no machine named 'Lil Bin': run LilBinSkrPico.cs first.");

// A move of the nozzle (X and Y in mm, Z in mm or null to stay), at a speed in mm/s, extruding e mm (or none).
MoveCommand Move(double xMm, double yMm, double? zMm = null, double speed = 20, double? eMm = null)
{
    ImmutableDictionary<uint, Length> targets = ImmutableDictionary<uint, Length>.Empty
        .Add(X_AXIS, Length.FromMillimeters(xMm))
        .Add(Y_AXIS, Length.FromMillimeters(yMm));
    if (zMm is double zTarget)
        targets = targets.Add(Z_AXIS, Length.FromMillimeters(zTarget));
    if (eMm is double eTarget)
        targets = targets.Add(E_AXIS, Length.FromMillimeters(eTarget));
    return MoveCommand.New(targets, Speed.FromMillimetersPerSecond(speed)).Value!;
}

// A move of Z alone, in mm, at a speed in mm/s.
MoveCommand MoveZ(double zMm, double speed = 3) =>
    MoveCommand.New(ImmutableDictionary<uint, Length>.Empty.Add(Z_AXIS, Length.FromMillimeters(zMm)),
        Speed.FromMillimetersPerSecond(speed)).Value!;

// Runs the queued commands and stops the script with the error if they fail.
async Task RunOrThrow(string what)
{
    Result result = await Engine.WhenAllCommandsComplete(lilBin.Id);
    if (result.IsError)
        throw new Exception($"{what} failed: {result.Exception!.Message}", result.Exception);
    TextboxResultLogger.Log($"{what} finished.");
}

// Start heating first, so the hotend heats while the machine homes and probes. The board turns the heater off on any
// fault, and the logged temperature shows how it heats (LilBinSkrPico.cs logs it every 5 s).
if (EXTRUDE)
{
    uint fanPinId = lilBin.CurrentState.Entities.Pins.Values.First(pin => pin.Name == "FAN2 (hotend fan)").Id;
    Result fanOn = await Engine.SendImmediateAsync(lilBin.Id, new SetPinOutputCommand(fanPinId, 1));
    if (fanOn.IsError)
        throw new Exception($"Turning the hotend fan on failed: {fanOn.Exception!.Message}", fanOn.Exception);
    Engine.EnqueueCommands(lilBin.Id, [new SetTargetTempCommand(HOTEND, Temperature.FromDegreesCelsius(HOTEND_TEMP_C))]);
}

// Home the bed and the arm together: the nozzle ends at (90, 0), the arm stretched out against its endstop.
Engine.EnqueueCommands(lilBin.Id, [new MoveIntoEndstopsCommand([PROXIMAL_ENDSTOP, DISTAL_ENDSTOP])]);
await RunOrThrow("Homing the bed and the arm");

// Home Z with the PINDA away from the bed's edge and center, then lift.
Engine.EnqueueCommands(lilBin.Id,
[
    Move(40, 0, speed: 20),
    new MoveIntoEndstopsCommand([Z_ENDSTOP]),
    MoveZ(5),
]);
await RunOrThrow("Homing Z");

// Probe four points around the bed (M557 R85 S15 probed a disc; a full mesh needs the moves around the center and
// across -X that the kinematics can't do well yet).
foreach ((double px, double py) in (List<(double, double)>)[(40, 0), (40, 40), (0, 60), (60, -40)])
    Engine.EnqueueCommands(lilBin.Id, [Move(px, py, zMm: 5, speed: 30), new ProbeCommand(0), MoveZ(5)]);
await RunOrThrow("Probing");
foreach (ProbeMeasurement measurement in lilBin.CurrentState.ProbeMeasurements)
    TextboxResultLogger.Log($"Bed at ({measurement.X.Millimeters:0.0}, {measurement.Y.Millimeters:0.0}): Z {measurement.Height.Millimeters:0.000} mm.");

// lower pen to print surface -0.6mm 
Engine.EnqueueCommands(lilBin.Id, [MoveZ(-0.6)]);

// A square, slow then faster, joined without stopping, kept clear of the center, the edge and the -X line. With
// EXTRUDE it waits for the hotend, primes 5 mm and extrudes like a 0.4 mm line 0.2 mm high (1.75 mm filament), 2 mm
// above the bed.
double extrusionPerMm = EXTRUDE ? 0.4 * 0.2 / (Math.PI * 0.875 * 0.875) : 0;
double extruded = 0;
(double X, double Y)[] square = [(60, 10), (60, 50), (20, 50), (20, 10)];
Engine.EnqueueCommands(lilBin.Id, [Move(20, 10, zMm: 2, speed: 30)]);
if (EXTRUDE)
{
    Engine.EnqueueCommands(lilBin.Id,
    [
        WaitForTempCommand.AroundTarget(HOTEND, Temperature.FromDegreesCelsius(HOTEND_TEMP_C), TemperatureDelta.FromKelvins(3),
            Duration.FromMinutes(5)),
        Move(20, 10, speed: 3, eMm: 5),
    ]);
    extruded = 5;
}
(double X, double Y) from = (20, 10);
foreach (double speed in (double[])[10, 20, 40])
{
    foreach ((double X, double Y) corner in square)
    {
        extruded += Math.Sqrt(Math.Pow(corner.X - from.X, 2) + Math.Pow(corner.Y - from.Y, 2)) * extrusionPerMm;
        Engine.EnqueueCommands(lilBin.Id, [Move(corner.X, corner.Y, speed: speed, eMm: EXTRUDE ? extruded : null)]);
        from = corner;
    }
}
Engine.EnqueueCommands(lilBin.Id, [MoveZ(10), Move(40, 0, speed: 30)]);
if (EXTRUDE)
    Engine.EnqueueCommands(lilBin.Id, [new TurnHeaterOffCommand(HOTEND)]);
await RunOrThrow("Test moves");

AxisLinear finalX = lilBin.CurrentState.Entities.AxesLinear[X_AXIS], finalY = lilBin.CurrentState.Entities.AxesLinear[Y_AXIS];
TextboxResultLogger.Log($"Ended at X {finalX.Pos}, Y {finalY.Pos}.");
