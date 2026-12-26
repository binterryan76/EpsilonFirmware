using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Compensation;
using EpsilonCore.Motion.Kinematics;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Loads a <see cref="BedMesh"/> into the machine's <see cref="CompositeKinematicSystem.Compensations"/> (replacing
/// the one there, or ahead of every other compensation), or clears it. The machine doesn't move: the axes' logical
/// positions change so their physical ones stay where they are, so the next move starts where the last one ended. A
/// Z position becomes unknown if X or Y is unknown while a mesh is set. Sends nothing.
/// </summary>
/// <param name="Mesh">The mesh to load, or null to clear the mesh.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetBedMeshCommand(BedMesh? Mesh, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => Mesh is null
        ? "Clear the bed mesh"
        : $"Load a {Mesh.CountX} × {Mesh.CountY} bed mesh";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        CompositeKinematicSystem system = initialMachine.MotionSystem.CompositeKinematicSystem;
        if (Mesh is null && system.BedMesh is null)
            return QueuedCommand.Unnecessary(this, "There is no bed mesh to clear");

        Result<MachineStatePredicted> resultantMachine = Load(initialMachine, Mesh);
        if (resultantMachine.IsError)
            return QueuedCommand.Error(this, resultantMachine.Exception.Message);

        return QueuedCommand.Success(this, initialMachine, resultantMachine.Value!);
    }

    /// <summary>
    /// Loads or clears a machine's bed mesh, keeping its physical positions (see <see cref="SetBedMeshCommand"/>).
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="mesh">The mesh, or null to clear it.</param>
    /// <returns>The machine with the mesh, or an error if the mesh's axes aren't the machine's.</returns>
    internal static Result<MachineStatePredicted> Load(MachineStatePredicted machine, BedMesh? mesh)
    {
        CompositeKinematicSystem system = machine.MotionSystem.CompositeKinematicSystem;
        if (mesh is not null)
        {
            foreach (uint axisId in (uint[])[mesh.AxisIdX, mesh.AxisIdY, mesh.AxisIdZ])
            {
                if (!system.AxisIdsLinear.Contains(axisId))
                    return new ArgumentException($"Linear axis {axisId} of the bed mesh isn't in the machine's kinematics");
                if (machine.Entities.IsExtrusionAxis(axisId))
                    return new ArgumentException($"Axis {axisId} of the bed mesh is an extruder's filament axis");
            }
        }

        IImmutableList<ICompensation> compensations = system.Compensations.RemoveAll(compensation => compensation is BedMesh);
        if (mesh is not null)
            compensations = compensations.Insert(0, mesh);
        return KeepPhysicalPositions(machine, system, system with { Compensations = compensations });
    }

    /// <summary>
    /// Puts a new kinematic system into the machine, changing the axes' logical positions so their physical ones
    /// don't change.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="oldSystem">The machine's kinematic system.</param>
    /// <param name="newSystem">The same system with different <see cref="CompositeKinematicSystem.Compensations"/>.</param>
    /// <returns>The machine with the new system and positions, or an error if a compensation fails.</returns>
    private static Result<MachineStatePredicted> KeepPhysicalPositions(MachineStatePredicted machine,
        CompositeKinematicSystem oldSystem, CompositeKinematicSystem newSystem)
    {
        IImmutableList<AxisLinear> axesLinear = oldSystem.GetAxesLinear(machine.Entities);
        IImmutableList<AxisRotational> axesRotational = oldSystem.GetAxesRotational(machine.Entities);
        Result<(IImmutableList<Length?>, IImmutableList<Angle?>)> physical = oldSystem.ToPhysical(
            [.. axesLinear.Select(axis => axis.Pos)], [.. axesRotational.Select(axis => axis.Pos)]);
        if (physical.IsError)
            return physical.Exception;
        Result<(IImmutableList<Length?> Linear, IImmutableList<Angle?> Rotational)> logical =
            newSystem.ToLogical(physical.Value.Item1, physical.Value.Item2);
        if (logical.IsError)
            return logical.Exception;

        IImmutableDictionary<uint, AxisLinear> newLinear = machine.Entities.AxesLinear;
        for (int i = 0; i < axesLinear.Count; i++)
            newLinear = newLinear.SetItem(oldSystem.AxisIdsLinear[i], axesLinear[i] with { Pos = logical.Value.Linear[i] });
        IImmutableDictionary<uint, AxisRotational> newRotational = machine.Entities.AxesRotational;
        for (int i = 0; i < axesRotational.Count; i++)
            newRotational = newRotational.SetItem(oldSystem.AxisIdsRotational[i], axesRotational[i] with { Pos = logical.Value.Rotational[i] });

        MachineStatePredicted withAxes = machine.WithAxes(newLinear, newRotational);
        return withAxes with { MotionSystem = withAxes.MotionSystem with { CompositeKinematicSystem = newSystem } };
    }
}
