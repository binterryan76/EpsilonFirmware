using EpsilonCore.Machines;
using EpsilonCore.Motion.Compensation;
using EpsilonCore.Probing;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Builds a <see cref="BedMesh"/> from the <see cref="MachineStatePredicted.ProbeMeasurements"/> a
/// <see cref="ZProbe"/> just took and loads it like a <see cref="SetBedMeshCommand"/> (the machine doesn't move). The
/// grid is <paramref name="CountX"/> × <paramref name="CountY"/> evenly spaced points from (<paramref name="MinX"/>,
/// <paramref name="MinY"/>) to (<paramref name="MaxX"/>, <paramref name="MaxY"/>) on the probe's axes; each point uses
/// the latest measurement of that probe within <see cref="Tolerance"/> of it. The measurements are cleared. Sends
/// nothing. The supported script <c>ProbeMesh</c> (<see cref="Scripting.SupportedScripts.PROBE_MESH"/>) probes the grid and ends with this command.
/// </summary>
/// <param name="ProbeId">Id of the <see cref="ZProbe"/> whose measurements to use.</param>
/// <param name="MinX">X of the first column.</param>
/// <param name="MaxX">X of the last column.</param>
/// <param name="MinY">Y of the first row.</param>
/// <param name="MaxY">Y of the last row.</param>
/// <param name="CountX">Points per row, at least 2.</param>
/// <param name="CountY">Rows, at least 2.</param>
/// <param name="FadeHeight">The mesh's <see cref="BedMesh.FadeHeight"/>, or null for none.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record BuildBedMeshCommand(
    uint ProbeId,
    Length MinX,
    Length MaxX,
    Length MinY,
    Length MaxY,
    int CountX,
    int CountY,
    Length? FadeHeight = null,
    CommandSource? Source = null) : ICommand
{
    /// <summary>
    /// <see cref="Tolerance"/> when it isn't set: 0.1 mm.
    /// </summary>
    public static readonly Length DefaultTolerance = Length.FromMillimeters(0.1);

    /// <inheritdoc />
    public string Description => $"Build a {CountX} × {CountY} bed mesh from Z probe {ProbeId}'s measurements";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <summary>
    /// How far a measurement may be from its grid point.
    /// </summary>
    public Length Tolerance { get; init; } = DefaultTolerance;

    /// <summary>
    /// The X of a column of the grid.
    /// </summary>
    /// <param name="column">The column, from 0 to <see cref="CountX"/> - 1.</param>
    /// <returns>Its X.</returns>
    public Length X(int column) => MinX + ((MaxX - MinX) * column / (CountX - 1));

    /// <summary>
    /// The Y of a row of the grid.
    /// </summary>
    /// <param name="row">The row, from 0 to <see cref="CountY"/> - 1.</param>
    /// <returns>Its Y.</returns>
    public Length Y(int row) => MinY + ((MaxY - MinY) * row / (CountY - 1));

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (!initialMachine.Entities.ZProbes.TryGetValue(ProbeId, out ZProbe? probe))
            return QueuedCommand.Error(this, $"Z probe {ProbeId} doesn't exist in machine '{initialMachine.Name}'");
        if (CountX < 2 || CountY < 2)
            return QueuedCommand.Error(this, "A bed mesh needs at least 2 rows of at least 2 points");

        List<IReadOnlyList<Length>> heights = [];
        for (int row = 0; row < CountY; row++)
        {
            List<Length> rowHeights = [];
            for (int column = 0; column < CountX; column++)
            {
                Length x = X(column);
                Length y = Y(row);
                ProbeMeasurement? measurement = initialMachine.ProbeMeasurements.LastOrDefault(measurement =>
                    measurement.ProbeId == ProbeId &&
                    UnitsNetHelpers.Helpers.Distance(new Length[] { measurement.X - x, measurement.Y - y }) <= Tolerance);
                if (measurement is null)
                    return QueuedCommand.Error(this, $"Z probe '{probe.Name}' has no measurement at ({x}, {y})");
                rowHeights.Add(measurement.Height);
            }
            heights.Add(rowHeights);
        }

        Result<BedMesh> mesh = BedMesh.Create(probe.AxisIdX, probe.AxisIdY, probe.AxisIdZ, MinX, MaxX, MinY, MaxY, heights, FadeHeight);
        if (mesh.IsError)
            return QueuedCommand.Error(this, mesh.Exception.Message);

        Result<MachineStatePredicted> loaded = SetBedMeshCommand.Load(
            initialMachine with { ProbeMeasurements = ImmutableList<ProbeMeasurement>.Empty }, mesh.Value!);
        if (loaded.IsError)
            return QueuedCommand.Error(this, loaded.Exception.Message);

        return QueuedCommand.Success(this, initialMachine, loaded.Value!);
    }
}
