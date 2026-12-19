// Homes "Lil Bin" (the SCARA printer on an SKR Pico), probes the bed and runs test moves. Run LilBinSkrPico.cs first
// (it is the startup script) and check the wiring with LilBinCheckWiring.cs, then send this one with "Send code file".
//
// Before running it: raise the nozzle well clear of the bed, because homing spins the bed and swings the arm before Z
// is homed.
//
// The hotend can't heat yet (see LilBinSkrPico.cs), so the test moves only extrude if ALLOW_COLD_EXTRUSION is set
// (take the filament out first).

using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Probing;
using GenericHelpers;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading.Tasks;
using UnitsNet;

// True to extrude during the test moves although the hotend can't heat yet. Only with the filament taken out.
const bool ALLOW_COLD_EXTRUSION = false;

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

// A square, slow then faster, joined without stopping, kept clear of the center, the edge and the -X line. With
// ALLOW_COLD_EXTRUSION it extrudes like a 0.4 mm line 0.2 mm high (1.75 mm filament), 2 mm above the bed.
double extrusionPerMm = ALLOW_COLD_EXTRUSION ? 0.4 * 0.2 / (Math.PI * 0.875 * 0.875) : 0;
double extruded = 0;
(double X, double Y)[] square = [(60, 10), (60, 50), (20, 50), (20, 10)];
Engine.EnqueueCommands(lilBin.Id, [Move(20, 10, zMm: 2, speed: 30)]);
(double X, double Y) from = (20, 10);
foreach (double speed in (double[])[10, 20, 40])
{
    foreach ((double X, double Y) corner in square)
    {
        extruded += Math.Sqrt(Math.Pow(corner.X - from.X, 2) + Math.Pow(corner.Y - from.Y, 2)) * extrusionPerMm;
        Engine.EnqueueCommands(lilBin.Id, [Move(corner.X, corner.Y, speed: speed, eMm: ALLOW_COLD_EXTRUSION ? extruded : null)]);
        from = corner;
    }
}
Engine.EnqueueCommands(lilBin.Id, [MoveZ(10), Move(40, 0, speed: 30)]);
await RunOrThrow("Test moves");

AxisLinear finalX = lilBin.CurrentState.Entities.AxesLinear[X_AXIS], finalY = lilBin.CurrentState.Entities.AxesLinear[Y_AXIS];
TextboxResultLogger.Log($"Ended at X {finalX.Pos}, Y {finalY.Pos}.");
