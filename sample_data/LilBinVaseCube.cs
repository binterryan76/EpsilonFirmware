// Prints a 20 mm calibration cube in vase mode on "Lil Bin" (the SCARA printer on an SKR Pico): solid bottom layers,
// then one wall as a continuous spiral that rises the whole time, with an open top. Run LilBinSkrPico.cs first (it is
// the startup script), then send this one with "Send code file".
//
// It heats the hotend to HOTEND_TEMP_C (with the hotend fan on) while it homes, probes the bed at the cube's center
// and prints relative to that height, waits for the hotend, prints a skirt to prime the nozzle, then the cube, and
// turns the heater off at the end (the hotend fan stays on to cool the hotend).
//
// Before running it:
//   - Load filament (1.75 mm PLA) and raise the nozzle well clear of the bed: homing spins the bed and swings the arm
//     before Z is homed.
//   - The first layer's height: Z = 0 is where the PINDA says the bed is (PROBE_TRIGGER_HEIGHT_MM in LilBinSkrPico.cs).
//     LilBinHomeAndTest.cs found the print surface about 0.6 mm below that; if so, set PROBE_TRIGGER_HEIGHT_MM in
//     LilBinSkrPico.cs 0.6 mm higher (2.1) and run it again rather than using Z_OFFSET_MM, since the Z axis stops at
//     -0.3 mm. Use Z_OFFSET_MM for fine tuning: negative squishes the first layer more. Watch the skirt: stop the print
//     (Pause, or Emergency Stop) if it doesn't stick or the nozzle scrapes the bed.
//   - Lil Bin has no part cooling fan, so each layer takes at least MIN_LAYER_SECONDS for the plastic to set.

using EpsilonCore.Commands;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.ThermalCommands;
using EpsilonCore.Machines;
using EpsilonCore.Probing;
using GenericHelpers;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using UnitsNet;

// The hotend's printing temperature (PLA).
const double HOTEND_TEMP_C = 205;

// The cube's size and where its center is on the bed, in mm. The cube stays between 36 and 64 mm from the bed's
// center, clear of the center, the 90 mm edge and the -X line (see the kinematics' limits in LilBinSkrPico.cs).
const double CUBE_MM = 20;
const double CUBE_CENTER_X = 40, CUBE_CENTER_Y = 30;

// Layers and lines: a 0.4 mm nozzle laying 0.45 mm wide lines 0.2 mm high, from 1.75 mm filament.
const double NOZZLE_MM = 0.4;
const double LINE_WIDTH_MM = 0.45;
const double LAYER_HEIGHT_MM = 0.2;
const double FILAMENT_DIAMETER_MM = 1.75;

// Solid layers at the bottom before the spiral starts.
const int BOTTOM_LAYERS = 3;

// Added to every layer's height, in mm: negative squishes the first layer more.
const double Z_OFFSET_MM = 0.2;

// Speeds in mm/s. The wall is slowed further so each layer takes at least MIN_LAYER_SECONDS.
const double FIRST_LAYER_SPEED = 10;
const double BOTTOM_SPEED = 15;
const double WALL_SPEED = 15;
const double TRAVEL_SPEED = 30;
const double MIN_LAYER_SECONDS = 6;

// The skirt: loops around the cube on the first layer, starting this far from it, to prime the nozzle.
const int SKIRT_LOOPS = 2;
const double SKIRT_DISTANCE_MM = 4;

// Filament pulled back at the end, in mm, at mm/s.
const double RETRACT_MM = 2;
const double RETRACT_SPEED = 20;

// Temperature controller 0 is the hotend (LilBinSkrPico.cs).
const uint HOTEND = 0;

// Axis, endstop and probe ids, in the order LilBinSkrPico.cs adds them.
const uint X_AXIS = 0, Y_AXIS = 1, Z_AXIS = 2, E_AXIS = 3;
const uint PROXIMAL_ENDSTOP = 0, DISTAL_ENDSTOP = 1, Z_ENDSTOP = 2;
const uint PINDA = 0;

Machine lilBin = Engine.GetMachine("Lil Bin")
    ?? throw new InvalidOperationException("There is no machine named 'Lil Bin': run LilBinSkrPico.cs first.");

// A move of the given axes (in mm) at a toolhead speed in mm/s.
MoveCommand MoveAxes(double speed, params (uint Axis, double Mm)[] targets) =>
    MoveCommand.New(
        targets.ToImmutableDictionary(target => target.Axis, target => Length.FromMillimeters(target.Mm)),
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
// fault, and LilBinSkrPico.cs logs the temperature every 5 s.
uint fanPinId = lilBin.CurrentState.Entities.Pins.Values.First(pin => pin.Name == "FAN2 (hotend fan)").Id;
Result fanOn = await Engine.SendImmediateAsync(lilBin.Id, new SetPinOutputCommand(fanPinId, 1));
if (fanOn.IsError)
    throw new Exception($"Turning the hotend fan on failed: {fanOn.Exception!.Message}", fanOn.Exception);
Engine.EnqueueCommands(lilBin.Id, [new SetTargetTempCommand(HOTEND, Temperature.FromDegreesCelsius(HOTEND_TEMP_C))]);

// Home the bed and the arm together (the nozzle ends at (90, 0)), then Z with the PINDA away from the bed's edge and
// center, then probe the bed at the cube's center.
Engine.EnqueueCommands(lilBin.Id, [new MoveIntoEndstopsCommand([PROXIMAL_ENDSTOP, DISTAL_ENDSTOP])]);
await RunOrThrow("Homing the bed and the arm");
Engine.EnqueueCommands(lilBin.Id,
[
    MoveAxes(20, (X_AXIS, 40), (Y_AXIS, 0)),
    new MoveIntoEndstopsCommand([Z_ENDSTOP]),
    MoveAxes(3, (Z_AXIS, 5)),
    MoveAxes(TRAVEL_SPEED, (X_AXIS, CUBE_CENTER_X), (Y_AXIS, CUBE_CENTER_Y)),
    new ProbeCommand(PINDA),
    MoveAxes(3, (Z_AXIS, 5)),
]);
await RunOrThrow("Homing Z and probing");

ProbeMeasurement bed = lilBin.CurrentState.ProbeMeasurements.Last();
double bedZ = bed.Height.Millimeters + Z_OFFSET_MM;
TextboxResultLogger.Log($"Bed at the cube's center: Z {bed.Height.Millimeters:0.000} mm; printing from Z {bedZ:0.000} mm.");

double zMin = lilBin.CurrentState.Entities.AxesLinear[Z_AXIS].PosMin.Millimeters;
if (bedZ + LAYER_HEIGHT_MM < zMin)
    throw new Exception($"The first layer (Z {bedZ + LAYER_HEIGHT_MM:0.000} mm) is below the Z axis' minimum ({zMin} mm): " +
        "raise PROBE_TRIGGER_HEIGHT_MM in LilBinSkrPico.cs instead of lowering Z_OFFSET_MM.");

// Where the toolhead is as the print is built, and the extruder's position (it carries on from wherever it is).
double atX = CUBE_CENTER_X, atY = CUBE_CENTER_Y, atZ = 5;
double extruded = lilBin.CurrentState.Entities.AxesLinear[E_AXIS].Pos?.Millimeters ?? 0;
double extrudedAtStart = extruded;

// Filament per mm of line: the line's cross-section (a rectangle with rounded sides, as slicers model it) over the
// filament's.
double filamentPerMm = ((LINE_WIDTH_MM - LAYER_HEIGHT_MM) * LAYER_HEIGHT_MM + Math.PI * Math.Pow(LAYER_HEIGHT_MM / 2, 2))
    / (Math.PI * Math.Pow(FILAMENT_DIAMETER_MM / 2, 2));

List<ICommand> print = [];

// A move without extruding; Z first when going up, so it never drags across the print.
void Travel(double x, double y, double z)
{
    if (z > atZ)
        print.Add(MoveAxes(3, (Z_AXIS, z)));
    print.Add(MoveAxes(TRAVEL_SPEED, (X_AXIS, x), (Y_AXIS, y)));
    if (z < atZ)
        print.Add(MoveAxes(3, (Z_AXIS, z)));
    (atX, atY, atZ) = (x, y, z);
}

// A line to (x, y, z), extruding flow × a full line's filament for its length in XY.
void Line(double x, double y, double z, double speed, double flow = 1)
{
    extruded += Math.Sqrt(Math.Pow(x - atX, 2) + Math.Pow(y - atY, 2)) * filamentPerMm * flow;
    print.Add(MoveAxes(speed, (X_AXIS, x), (Y_AXIS, y), (Z_AXIS, z), (E_AXIS, extruded)));
    (atX, atY, atZ) = (x, y, z);
}

// The corners of a square around the cube's center whose half side is halfSide, counterclockwise from the bottom left.
(double X, double Y)[] Square(double halfSide) =>
[
    (CUBE_CENTER_X - halfSide, CUBE_CENTER_Y - halfSide),
    (CUBE_CENTER_X + halfSide, CUBE_CENTER_Y - halfSide),
    (CUBE_CENTER_X + halfSide, CUBE_CENTER_Y + halfSide),
    (CUBE_CENTER_X - halfSide, CUBE_CENTER_Y + halfSide),
];

// One flat loop around a square at height z.
void Loop(double halfSide, double z, double speed)
{
    (double X, double Y)[] corners = Square(halfSide);
    Travel(corners[0].X, corners[0].Y, z);
    foreach ((double X, double Y) corner in corners.Skip(1).Append(corners[0]))
        Line(corner.X, corner.Y, z, speed);
}

// The wall's centerline: half a line in from the cube's faces.
double wallHalf = (CUBE_MM - LINE_WIDTH_MM) / 2;

// Wait for the hotend, then the skirt on the first layer, from the outside in.
print.Add(WaitForTempCommand.AroundTarget(HOTEND, Temperature.FromDegreesCelsius(HOTEND_TEMP_C),
    TemperatureDelta.FromKelvins(3), Duration.FromMinutes(5)));
double firstLayerZ = bedZ + LAYER_HEIGHT_MM;
for (int loop = SKIRT_LOOPS - 1; loop >= 0; loop--)
    Loop(CUBE_MM / 2 + SKIRT_DISTANCE_MM + loop * LINE_WIDTH_MM, firstLayerZ, FIRST_LAYER_SPEED);

// The solid bottom: on each layer the wall, then zigzag infill inside it, along Y on even layers and along X on odd
// ones. The infill overlaps the wall by 15% of a line so they bond.
double infillHalf = wallHalf - LINE_WIDTH_MM * 0.85;
int infillLines = (int)Math.Floor(2 * infillHalf / LINE_WIDTH_MM) + 1;
double infillSpacing = 2 * infillHalf / (infillLines - 1);
for (int layer = 0; layer < BOTTOM_LAYERS; layer++)
{
    double z = bedZ + (layer + 1) * LAYER_HEIGHT_MM;
    double speed = layer == 0 ? FIRST_LAYER_SPEED : BOTTOM_SPEED;
    Loop(wallHalf, z, speed);

    bool alongY = layer % 2 == 0;
    for (int i = 0; i < infillLines; i++)
    {
        double across = -infillHalf + i * infillSpacing;
        double from = i % 2 == 0 ? -infillHalf : infillHalf;
        (double X, double Y) start = alongY ? (CUBE_CENTER_X + across, CUBE_CENTER_Y + from) : (CUBE_CENTER_X + from, CUBE_CENTER_Y + across);
        (double X, double Y) end = alongY ? (CUBE_CENTER_X + across, CUBE_CENTER_Y - from) : (CUBE_CENTER_X - from, CUBE_CENTER_Y + across);
        if (i == 0)
            Travel(start.X, start.Y, z);
        else
            Line(start.X, start.Y, z, speed);
        Line(end.X, end.Y, z, speed);
    }
}

// The spiral: from the top of the bottom layers to the cube's top, rising one layer per loop. The first loop rises
// from nothing above the last bottom layer, so its flow ramps up from 0 in short pieces.
double wallPerimeter = 4 * 2 * wallHalf;
double wallSpeed = Math.Min(WALL_SPEED, wallPerimeter / MIN_LAYER_SECONDS);
double spiralStartZ = bedZ + BOTTOM_LAYERS * LAYER_HEIGHT_MM;
int spiralLoops = (int)Math.Round((CUBE_MM - BOTTOM_LAYERS * LAYER_HEIGHT_MM) / LAYER_HEIGHT_MM);
(double X, double Y)[] wallCorners = Square(wallHalf);
Travel(wallCorners[0].X, wallCorners[0].Y, spiralStartZ);
for (int loop = 0; loop < spiralLoops; loop++)
{
    int piecesPerSide = loop == 0 ? 4 : 1;
    int pieces = 4 * piecesPerSide;
    for (int piece = 1; piece <= pieces; piece++)
    {
        (double X, double Y) from = wallCorners[(piece - 1) / piecesPerSide];
        (double X, double Y) to = wallCorners[((piece - 1) / piecesPerSide + 1) % 4];
        double along = (double)((piece - 1) % piecesPerSide + 1) / piecesPerSide;
        double fraction = (double)piece / pieces;
        double flow = loop == 0 ? (piece - 0.5) / pieces : 1;
        Line(from.X + (to.X - from.X) * along, from.Y + (to.Y - from.Y) * along,
            spiralStartZ + (loop + fraction) * LAYER_HEIGHT_MM, wallSpeed, flow);
    }
}

// Pull the filament back, lift clear of the cube, move away and turn the heater off.
extruded -= RETRACT_MM;
print.Add(MoveAxes(RETRACT_SPEED, (E_AXIS, extruded)));
Travel(40, 0, atZ + 10);
print.Add(new TurnHeaterOffCommand(HOTEND));

TextboxResultLogger.Log($"Printing a {CUBE_MM} mm vase cube: {BOTTOM_LAYERS} bottom layers and {spiralLoops} spiral loops " +
    $"at {wallSpeed:0.0} mm/s, {extruded + RETRACT_MM - extrudedAtStart:0} mm of filament, {print.Count} commands.");
Engine.EnqueueCommands(lilBin.Id, print);
await RunOrThrow("Printing the cube");
TextboxResultLogger.Log("The cube is done. Let the hotend cool before turning the hotend fan off.");
