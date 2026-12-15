using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Probing;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Commands.Macros;

/// <summary>
/// Macros for mesh bed leveling.
/// </summary>
public static class BedMeshMacros
{
    /// <summary>
    /// The commands that probe a grid and load the mesh: Z up to <paramref name="clearance"/>, then for each grid point
    /// (row by row, every other row backwards, so travel stays short) a move putting the probe over it, a
    /// <see cref="ProbeCommand"/> and Z back up, and finally the <paramref name="mesh"/> command, which builds the mesh
    /// from the measurements. The machine must be homed. Moves go through the mesh already loaded, if any; the
    /// measurements are physical, so it doesn't change the new mesh.
    /// </summary>
    /// <param name="probe">The probe, as the machine has it (<see cref="Machines.Entities.ZProbes"/>, so its id is set).</param>
    /// <param name="mesh">The mesh to build: its grid is where the probe touches the bed.</param>
    /// <param name="clearance">The Z to travel at between points.</param>
    /// <param name="travelSpeed">The speed of the moves between points.</param>
    /// <param name="liftSpeed">The speed of the moves up to <paramref name="clearance"/>.</param>
    /// <returns>The commands in order, or an error if the probe isn't the mesh's or a move can't be made.</returns>
    public static Result<IReadOnlyList<ICommand>> ProbeMesh(ZProbe probe, BuildBedMeshCommand mesh, Length clearance,
        Speed travelSpeed, Speed liftSpeed)
    {
        if (probe.Id != mesh.ProbeId)
            return new ArgumentException($"The mesh is built from Z probe {mesh.ProbeId}, not '{probe.Name}' ({probe.Id}).");

        List<ICommand> commands = [];
        Result<MoveCommand> up = MoveCommand.New(ImmutableDictionary<uint, Length>.Empty.Add(probe.AxisIdZ, clearance), liftSpeed);
        if (up.IsError)
            return up.Exception;
        commands.Add(up.Value!);

        for (int row = 0; row < mesh.CountY; row++)
        {
            for (int i = 0; i < mesh.CountX; i++)
            {
                int column = row % 2 == 0 ? i : mesh.CountX - 1 - i;
                Result<MoveCommand> over = MoveCommand.New(ImmutableDictionary<uint, Length>.Empty
                    .Add(probe.AxisIdX, mesh.X(column) - probe.OffsetX)
                    .Add(probe.AxisIdY, mesh.Y(row) - probe.OffsetY), travelSpeed);
                if (over.IsError)
                    return over.Exception;
                commands.Add(over.Value!);
                commands.Add(new ProbeCommand(probe.Id));
                commands.Add(up.Value!);
            }
        }

        commands.Add(mesh);
        return commands;
    }
}
