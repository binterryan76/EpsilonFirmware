// Supported script "ProbeMesh": probes a grid and loads the mesh. Z goes up to Clearance, then for each grid point
// (row by row, every other row backwards, so travel stays short) a move puts the probe over it, a ProbeCommand probes
// and Z goes back up, and finally a BuildBedMeshCommand builds the mesh from the measurements. The machine must be
// homed. Moves go through the mesh already loaded, if any; the measurements are physical, so it doesn't change the
// new mesh.
//
// Arguments: Probe (the Z probe's id, default 0), MinX, MaxX, MinY, MaxY (the grid's corners, where the probe touches
// the bed), CountX and CountY (points per row and rows, default 3), FadeHeight (optional), Clearance (the Z to travel
// at, default 5 mm), TravelSpeed (default 50 mm/s) and LiftSpeed (default 10 mm/s).
using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Probing;
using EpsilonCore.Scripting;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

ScriptCall call = Call ?? throw new InvalidOperationException("ProbeMesh is called with a RunScriptCommand.");
uint probeId = (uint)Args.GetOr("Probe", 0.0);
if (!call.State.Entities.ZProbes.TryGetValue(probeId, out ZProbe? probe))
    return (Result)new ArgumentException($"Machine '{call.State.Name}' has no Z probe {probeId}.");

double countX = Args.GetOr("CountX", 3.0), countY = Args.GetOr("CountY", 3.0);
if (countX != Math.Floor(countX) || countY != Math.Floor(countY))
    return (Result)new ArgumentException("CountX and CountY must be whole numbers.");

BuildBedMeshCommand mesh = new(probeId,
    Args.Get<Length>("MinX").Value, Args.Get<Length>("MaxX").Value,
    Args.Get<Length>("MinY").Value, Args.Get<Length>("MaxY").Value,
    (int)countX, (int)countY,
    Args.Has("FadeHeight") ? Args.Get<Length>("FadeHeight").Value : null,
    call.Source);
Length clearance = Args.Get<Length>("Clearance").Value;
Speed travelSpeed = Args.Get<Speed>("TravelSpeed").Value;
Speed liftSpeed = Args.Get<Speed>("LiftSpeed").Value;

List<ICommand> commands = [];
Result<MoveCommand> up = MoveCommand.New(ImmutableDictionary<uint, Length>.Empty.Add(probe.AxisIdZ, clearance), liftSpeed, source: call.Source);
if (up.IsError)
    return (Result)up.Exception;
commands.Add(up.Value!);

for (int row = 0; row < mesh.CountY; row++)
{
    for (int i = 0; i < mesh.CountX; i++)
    {
        int column = row % 2 == 0 ? i : mesh.CountX - 1 - i;
        Result<MoveCommand> over = MoveCommand.New(ImmutableDictionary<uint, Length>.Empty
            .Add(probe.AxisIdX, mesh.X(column) - probe.OffsetX)
            .Add(probe.AxisIdY, mesh.Y(row) - probe.OffsetY), travelSpeed, source: call.Source);
        if (over.IsError)
            return (Result)over.Exception;
        commands.Add(over.Value!);
        commands.Add(new ProbeCommand(probe.Id, call.Source));
        commands.Add(up.Value!);
    }
}

commands.Add(mesh);
return call.Enqueue(commands);
