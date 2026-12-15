using UnitsNet;

namespace EpsilonCore.Probing;

/// <summary>
/// One bed height measured by a <see cref="Commands.MotionCommands.ProbeCommand"/>, in physical coordinates (no
/// compensation), kept in <see cref="Machines.MachineStatePredicted.ProbeMeasurements"/> until a
/// <see cref="Commands.SetupCommands.BuildBedMeshCommand"/> uses it.
/// </summary>
/// <param name="ProbeId">The <see cref="ZProbe"/> that measured it.</param>
/// <param name="X">Where the probe touched the bed, along the probe's X axis.</param>
/// <param name="Y">Where the probe touched the bed, along the probe's Y axis.</param>
/// <param name="Height">The bed's height there: where Z = 0 really is.</param>
public sealed record ProbeMeasurement(uint ProbeId, Length X, Length Y, Length Height);
