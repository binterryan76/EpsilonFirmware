// Supported script "ProbeMesh": probes a grid and loads the mesh. Z goes up to Clearance, then for each grid point
// (row by row, every other row backwards, so travel stays short) a move puts the probe over it, a ProbeCommand probes
// and Z goes back up, and finally a BuildBedMeshCommand builds the mesh from the measurements. The machine must be
// homed. Moves go through the mesh already loaded, if any; the measurements are physical, so it doesn't change the
// new mesh.
//
// Arguments: Probe (the Z probe's id, default 0), MinX, MaxX, MinY, MaxY (the grid's corners, where the probe touches
// the bed), CountX and CountY (points per row and rows, default 3), FadeHeight (optional), Clearance (the Z to travel
// at, default 5 mm), TravelSpeed (default 50 mm/s) and LiftSpeed (default 10 mm/s).
//
// The commands are built by SupportedScriptCommands.ProbeMesh, which the script's estimate previews too.
using EpsilonCore.Commands;
using EpsilonCore.Scripting;
using GenericHelpers;

ScriptCall call = Call ?? throw new InvalidOperationException("ProbeMesh is called with a RunScriptCommand.");
Result<IReadOnlyList<ICommand>> commands = SupportedScriptCommands.ProbeMesh(call.State, Args, call.Source);
return commands.IsError ? (Result)commands.Exception : call.Enqueue(commands.Value!);
