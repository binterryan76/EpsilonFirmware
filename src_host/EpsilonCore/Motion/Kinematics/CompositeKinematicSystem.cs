using EpsilonCore.Actuator;
using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Compensation;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Motion.Kinematics;

/// <summary>
/// What an <see cref="EndstopSet"/> homes: one actuator and one axis of the kinematics it was added with (set i of a
/// kinematics homes its actuator i and its axis i, counting its linear ones first). Indices are into the composite
/// system's lists, which only ever grow at their ends, so they stay valid as more kinematics are added.
/// </summary>
/// <param name="ActuatorIsLinear">True if the actuator is in <see cref="CompositeKinematicSystem.ActuatorsLinear"/>,
/// false if it is in <see cref="CompositeKinematicSystem.ActuatorsRotational"/>.</param>
/// <param name="ActuatorIndex">The actuator's index in that list.</param>
/// <param name="AxisIsLinear">True if the axis is in <see cref="CompositeKinematicSystem.AxisIdsLinear"/>, false if it
/// is in <see cref="CompositeKinematicSystem.AxisIdsRotational"/>.</param>
/// <param name="AxisIndex">The axis's index in that list.</param>
public sealed record EndstopTarget(bool ActuatorIsLinear, int ActuatorIndex, bool AxisIsLinear, int AxisIndex);

/// <summary>
/// Every kinematics of a machine together, with the axes and actuators they use, in kinematics order.
/// </summary>
public record CompositeKinematicSystem
{
    public uint DegreesOfFreedom { get; init; }
    public IImmutableList<IKinematics> Kinematics { get; init; }

    /// <summary>
    /// Ids of the <see cref="AxisLinear"/>s used by the <see cref="Kinematics"/>, in kinematics order.
    /// The axes themselves are stored only in <see cref="Entities.AxesLinear"/>; use <see cref="GetAxesLinear"/> to look them up.
    /// </summary>
    public IImmutableList<uint> AxisIdsLinear { get; init; }

    /// <summary>
    /// Ids of the <see cref="AxisRotational"/>s used by the <see cref="Kinematics"/>, in kinematics order.
    /// The axes themselves are stored only in <see cref="Entities.AxesRotational"/>; use <see cref="GetAxesRotational"/> to look them up.
    /// </summary>
    public IImmutableList<uint> AxisIdsRotational { get; init; }

    public IImmutableList<IActuatorLinear> ActuatorsLinear { get; init; }
    public IImmutableList<IActuatorRotational> ActuatorsRotational { get; init; }

    /// <summary>
    /// Sets of min and max endstops for all kinematics, in the order their kinematics were added. Each kinematics has at
    /// most as many as its degrees of freedom: its set i homes its actuator i and its axis i, counting its linear ones
    /// first (see <see cref="EndstopTargets"/>), and its other degrees of freedom have no endstops (an extruder's).
    /// </summary>
    public IImmutableList<EndstopSet> EndstopSets { get; init; }

    /// <summary>
    /// What each of the <see cref="EndstopSets"/> homes, in the same order.
    /// </summary>
    public IImmutableList<EndstopTarget> EndstopTargets { get; init; }

    /// <summary>
    /// For each of the <see cref="AxisIdsLinear"/>, whether it belongs to a <see cref="KinematicsExtruder"/> (it is an
    /// extruder's filament axis).
    /// </summary>
    public IImmutableList<bool> ExtrusionAxesLinear { get; init; }

    /// <summary>
    /// For each of the <see cref="ActuatorsLinear"/>, whether it belongs to a <see cref="KinematicsExtruder"/> (it
    /// drives an extruder).
    /// </summary>
    public IImmutableList<bool> ExtrusionActuatorsLinear { get; init; }

    /// <summary>
    /// Corrections between logical and physical axis positions, such as a <see cref="Compensation.BedMesh"/>: applied
    /// in order before <see cref="InverseKinematics"/> and, inverted, in reverse order after
    /// <see cref="ForwardKinematics"/>, so axis positions are always logical and actuator positions physical.
    /// </summary>
    public IImmutableList<ICompensation> Compensations { get; init; } = [];

    /// <summary>
    /// The <see cref="Compensation.BedMesh"/> among the <see cref="Compensations"/>, or null if there is none.
    /// </summary>
    public BedMesh? BedMesh => Compensations.OfType<BedMesh>().FirstOrDefault();

    /// <summary>
    /// The <see cref="Compensation.ProgramOffsets"/> among the <see cref="Compensations"/>, or
    /// <see cref="Compensation.ProgramOffsets.None"/>.
    /// </summary>
    public ProgramOffsets ProgramOffsets => Compensations.OfType<ProgramOffsets>().FirstOrDefault() ?? ProgramOffsets.None;

    /// <summary>
    /// The <see cref="Compensation.ToolOffset"/> among the <see cref="Compensations"/>, or null if no tool with an
    /// offset is active.
    /// </summary>
    public ToolOffset? ToolOffset => Compensations.OfType<ToolOffset>().FirstOrDefault();

    /// <summary>
    /// Returns a copy with a compensation replacing any of the same type, in the order compensations run: the
    /// <see cref="Compensation.ProgramOffsets"/> first, then the others, then the <see cref="Compensation.BedMesh"/>,
    /// so the mesh works in the machine's own coordinates, then the <see cref="Compensation.ToolOffset"/>, so the
    /// mesh is evaluated where the tool's tip is. Axis positions are not changed.
    /// </summary>
    /// <typeparam name="T">The compensation's type.</typeparam>
    /// <param name="compensation">The compensation, or null to remove the one of type <typeparamref name="T"/>.</param>
    /// <returns>The system with the new compensations.</returns>
    public CompositeKinematicSystem WithCompensation<T>(T? compensation) where T : class, ICompensation
    {
        IEnumerable<ICompensation> kept = Compensations.Where(existing => existing is not T);
        if (compensation is not null)
            kept = kept.Append(compensation);
        return this with { Compensations = [.. kept.OrderBy(CompensationRank)] };
    }

    /// <summary>
    /// Where a compensation runs in the chain.
    /// </summary>
    /// <param name="compensation">The compensation.</param>
    /// <returns>0 for program offsets, 2 for a bed mesh, 3 for a tool offset, 1 otherwise.</returns>
    private static int CompensationRank(ICompensation compensation) => compensation switch
    {
        Compensation.ProgramOffsets => 0,
        Compensation.BedMesh => 2,
        Compensation.ToolOffset => 3,
        _ => 1,
    };

    /// <summary>
    /// Finds the kinematics that uses an axis, and where its axes and actuators are in this system's lists.
    /// </summary>
    /// <param name="axisId">The axis's id.</param>
    /// <param name="isLinear">True for a linear axis, false for a rotational one.</param>
    /// <returns>The kinematics with the index of its first linear and rotational axis and actuator, or null if no
    /// kinematics uses the axis.</returns>
    public (IKinematics Kinematics, int FirstAxisLinear, int FirstAxisRotational, int FirstActuatorLinear, int FirstActuatorRotational)?
        FindKinematicsOfAxis(uint axisId, bool isLinear)
    {
        int axisLinear = 0, axisRotational = 0, actuatorLinear = 0, actuatorRotational = 0;
        foreach (IKinematics kinematics in Kinematics)
        {
            IEnumerable<uint> axes = isLinear
                ? AxisIdsLinear.Skip(axisLinear).Take((int)kinematics.AxisLinearCount)
                : AxisIdsRotational.Skip(axisRotational).Take((int)kinematics.AxisRotationalCount);
            if (axes.Contains(axisId))
                return (kinematics, axisLinear, axisRotational, actuatorLinear, actuatorRotational);
            axisLinear += (int)kinematics.AxisLinearCount;
            axisRotational += (int)kinematics.AxisRotationalCount;
            actuatorLinear += (int)kinematics.ActuatorLinearCount;
            actuatorRotational += (int)kinematics.ActuatorRotationalCount;
        }
        return null;
    }

    /// <summary>
    /// Guards the buffers below: the planner and the I/O thread (correcting positions after a stop) can both run
    /// kinematics on the same system. Copies made with <c>with</c> share the buffers, so they share the lock too.
    /// </summary>
    private readonly object buffersLock = new();

    // these are all just internal buffers initialized once for performance
    // reasons and so we can make Memory objects pointing to subsections of the arrays.
    private Length?[] ActuatorPositionsLinear { get; set; }
    private Angle?[] ActuatorPositionsRotational { get; set; }
    private Length?[] AxisPositionsLinear { get; set; }
    private Angle?[] AxisPositionsRotational { get; set; }
    private List<Memory<Length?>> ActuatorMemoriesLinear { get; set; }
    private List<Memory<Angle?>> ActuatorMemoriesRotational { get; set; }
    private List<Memory<Length?>> AxisMemoriesLinear { get; set; }
    private List<Memory<Angle?>> AxisMemoriesRotational { get; set; }

    internal CompositeKinematicSystem()
    {
        DegreesOfFreedom = 0;
        Kinematics = [];
        AxisIdsLinear = [];
        AxisIdsRotational = [];
        ActuatorsLinear = [];
        ActuatorsRotational = [];
        ActuatorPositionsLinear = [];
        ActuatorPositionsRotational = [];
        AxisPositionsLinear = [];
        AxisPositionsRotational = [];
        ActuatorMemoriesLinear = [];
        ActuatorMemoriesRotational = [];
        AxisMemoriesLinear = [];
        AxisMemoriesRotational = [];
        EndstopSets = [];
        EndstopTargets = [];
        ExtrusionAxesLinear = [];
        ExtrusionActuatorsLinear = [];
    }

    private CompositeKinematicSystem(
        uint degreesOfFreedom,
        IImmutableList<IKinematics> kinematics,
        IImmutableList<uint> axisIdsLinear,
        IImmutableList<uint> axisIdsRotational,
        IImmutableList<IActuatorLinear> actuatorsLinear,
        IImmutableList<IActuatorRotational> actuatorsRotational,
        IImmutableList<EndstopSet> endstopSets,
        IImmutableList<EndstopTarget> endstopTargets,
        Length?[] actuatorPositionsLinear,
        Angle?[] actuatorPositionsRotational,
        Length?[] axisPositionsLinear,
        Angle?[] axisPositionsRotational,
        List<Memory<Length?>> actuatorMemoriesLinear,
        List<Memory<Angle?>> actuatorMemoriesRotational,
        List<Memory<Length?>> axisMemoriesLinear,
        List<Memory<Angle?>> axisMemoriesRotational)
    {
        DegreesOfFreedom = degreesOfFreedom;
        Kinematics = kinematics;
        AxisIdsLinear = axisIdsLinear;
        AxisIdsRotational = axisIdsRotational;
        ActuatorsLinear = actuatorsLinear;
        ActuatorsRotational = actuatorsRotational;
        EndstopSets = endstopSets;
        EndstopTargets = endstopTargets;
        ExtrusionAxesLinear = [.. kinematics.SelectMany(k => Enumerable.Repeat(k is KinematicsExtruder, (int)k.AxisLinearCount))];
        ExtrusionActuatorsLinear = [.. kinematics.SelectMany(k => Enumerable.Repeat(k is KinematicsExtruder, (int)k.ActuatorLinearCount))];
        ActuatorPositionsLinear = actuatorPositionsLinear;
        ActuatorPositionsRotational = actuatorPositionsRotational;
        AxisPositionsLinear = axisPositionsLinear;
        AxisPositionsRotational = axisPositionsRotational;
        ActuatorMemoriesLinear = actuatorMemoriesLinear;
        ActuatorMemoriesRotational = actuatorMemoriesRotational;
        AxisMemoriesLinear = axisMemoriesLinear;
        AxisMemoriesRotational = axisMemoriesRotational;
    }

    /// <summary>
    /// Looks up the <see cref="AxisLinear"/>s used by the <see cref="Kinematics"/> in the machine's master list.
    /// </summary>
    /// <param name="entities">The entities of the machine this kinematic system belongs to.</param>
    /// <returns>The linear axes, in the same order as <see cref="AxisIdsLinear"/>.</returns>
    /// <exception cref="KeyNotFoundException">Thrown if <paramref name="entities"/> doesn't contain one of the axes,
    /// which means it belongs to a different machine.</exception>
    public IImmutableList<AxisLinear> GetAxesLinear(Entities entities) =>
        [.. AxisIdsLinear.Select(id => entities.AxesLinear[id])];

    /// <summary>
    /// Looks up the <see cref="AxisRotational"/>s used by the <see cref="Kinematics"/> in the machine's master list.
    /// </summary>
    /// <param name="entities">The entities of the machine this kinematic system belongs to.</param>
    /// <returns>The rotational axes, in the same order as <see cref="AxisIdsRotational"/>.</returns>
    /// <exception cref="KeyNotFoundException">Thrown if <paramref name="entities"/> doesn't contain one of the axes,
    /// which means it belongs to a different machine.</exception>
    public IImmutableList<AxisRotational> GetAxesRotational(Entities entities) =>
        [.. AxisIdsRotational.Select(id => entities.AxesRotational[id])];

    /// <summary>
    /// Used to convert actuator positions to axis positions.
    /// </summary>
    /// <param name="actuatorPositionsLinear"></param>
    /// <param name="actuatorPositionsRotational"></param>
    /// <returns></returns>
    public Result<(IImmutableList<Length?>, IImmutableList<Angle?>)> ForwardKinematics(
        IReadOnlyList<Length?> actuatorPositionsLinear,
        IReadOnlyList<Angle?> actuatorPositionsRotational)
    {
        if (actuatorPositionsLinear.Count != ActuatorPositionsLinear.Length)
            return new ArgumentException($"{ActuatorPositionsLinear.Length} linear actuators are required but {actuatorPositionsLinear.Count} were provided.");

        if (actuatorPositionsRotational.Count != ActuatorPositionsRotational.Length)
            return new ArgumentException($"{ActuatorPositionsRotational.Length} rotational actuators are required but {actuatorPositionsRotational.Count} were provided.");

        lock (buffersLock)
        {
            // enter input data into private input arrays since the memory objects are already pointing to these lists
            for (int i = 0; i < actuatorPositionsLinear.Count; i++)
                ActuatorPositionsLinear[i] = actuatorPositionsLinear[i];

            for (int i = 0; i < actuatorPositionsRotational.Count; i++)
                ActuatorPositionsRotational[i] = actuatorPositionsRotational[i];

            // run forward kinematics on everything, any kinematics with a null input will be skipped and will output null
            for (int i = 0; i < Kinematics.Count; i++)
            {
                Result error = Kinematics[i].ForwardKinematics(
                    ActuatorMemoriesLinear[i].Span,
                    ActuatorMemoriesRotational[i].Span,
                    AxisMemoriesLinear[i],
                    AxisMemoriesRotational[i]);

                if (error.IsError)
                    return error.Exception;
            }

            Result logical = ApplyToLogical(AxisPositionsLinear, AxisPositionsRotational);
            if (logical.IsError)
                return logical.Exception;

            return (AxisPositionsLinear.ToImmutableList(), AxisPositionsRotational.ToImmutableList());
        }
    }

    /// <summary>
    /// Used to convert axis positions to actuator positions.
    /// </summary>
    /// <param name="axisPositionsLinear"></param>
    /// <param name="axisPositionsRotational"></param>
    /// <returns></returns>
    public Result<(IImmutableList<Length?>, IImmutableList<Angle?>)> InverseKinematics(
        IReadOnlyList<Length?> axisPositionsLinear,
        IReadOnlyList<Angle?> axisPositionsRotational)
    {
        if (axisPositionsLinear.Count != AxisPositionsLinear.Length)
            return new ArgumentException($"{AxisPositionsLinear.Length} linear axes are required but {axisPositionsLinear.Count} were provided.");

        if (axisPositionsRotational.Count != AxisPositionsRotational.Length)
            return new ArgumentException($"{AxisPositionsRotational.Length} rotational axes are required but {axisPositionsRotational.Count} were provided.");

        lock (buffersLock)
        {
            // enter input data into private input arrays since the memory objects are already pointing to these lists
            for (int i = 0; i < axisPositionsLinear.Count; i++)
                AxisPositionsLinear[i] = axisPositionsLinear[i];

            for (int i = 0; i < axisPositionsRotational.Count; i++)
                AxisPositionsRotational[i] = axisPositionsRotational[i];

            Result physical = ApplyToPhysical(AxisPositionsLinear, AxisPositionsRotational);
            if (physical.IsError)
                return physical.Exception;

            // run inverse kinematics on everything, any kinematics with a null input will be skipped and will output null
            for (int i = 0; i < Kinematics.Count; i++)
            {
                Result error = Kinematics[i].InverseKinematics(
                    AxisMemoriesLinear[i].Span,
                    AxisMemoriesRotational[i].Span,
                    ActuatorMemoriesLinear[i],
                    ActuatorMemoriesRotational[i]);

                if (error.IsError)
                    return error.Exception;
            }

            return (ActuatorPositionsLinear.ToImmutableList(), ActuatorPositionsRotational.ToImmutableList());
        }
    }

    /// <summary>
    /// Turns logical axis positions into physical ones with the <see cref="Compensations"/>, without kinematics.
    /// </summary>
    /// <param name="axisPositionsLinear">The linear axis positions, in <see cref="AxisIdsLinear"/> order.</param>
    /// <param name="axisPositionsRotational">The rotational axis positions, in <see cref="AxisIdsRotational"/> order.</param>
    /// <returns>The physical positions, or an error if the counts are wrong or a compensation fails.</returns>
    public Result<(IImmutableList<Length?>, IImmutableList<Angle?>)> ToPhysical(
        IReadOnlyList<Length?> axisPositionsLinear,
        IReadOnlyList<Angle?> axisPositionsRotational) =>
        Compensate(axisPositionsLinear, axisPositionsRotational, toPhysical: true);

    /// <summary>
    /// Turns physical axis positions into logical ones with the inverse <see cref="Compensations"/>, without
    /// kinematics.
    /// </summary>
    /// <param name="axisPositionsLinear">The linear axis positions, in <see cref="AxisIdsLinear"/> order.</param>
    /// <param name="axisPositionsRotational">The rotational axis positions, in <see cref="AxisIdsRotational"/> order.</param>
    /// <returns>The logical positions, or an error if the counts are wrong or a compensation fails.</returns>
    public Result<(IImmutableList<Length?>, IImmutableList<Angle?>)> ToLogical(
        IReadOnlyList<Length?> axisPositionsLinear,
        IReadOnlyList<Angle?> axisPositionsRotational) =>
        Compensate(axisPositionsLinear, axisPositionsRotational, toPhysical: false);

    /// <summary>
    /// Runs the <see cref="Compensations"/> one way on copies of axis positions.
    /// </summary>
    /// <param name="axisPositionsLinear">The linear axis positions.</param>
    /// <param name="axisPositionsRotational">The rotational axis positions.</param>
    /// <param name="toPhysical">True for logical to physical, false for physical to logical.</param>
    /// <returns>The compensated positions, or an error.</returns>
    private Result<(IImmutableList<Length?>, IImmutableList<Angle?>)> Compensate(
        IReadOnlyList<Length?> axisPositionsLinear,
        IReadOnlyList<Angle?> axisPositionsRotational,
        bool toPhysical)
    {
        if (axisPositionsLinear.Count != AxisIdsLinear.Count)
            return new ArgumentException($"{AxisIdsLinear.Count} linear axes are required but {axisPositionsLinear.Count} were provided.");
        if (axisPositionsRotational.Count != AxisIdsRotational.Count)
            return new ArgumentException($"{AxisIdsRotational.Count} rotational axes are required but {axisPositionsRotational.Count} were provided.");

        Length?[] linear = [.. axisPositionsLinear];
        Angle?[] rotational = [.. axisPositionsRotational];
        Result result = toPhysical ? ApplyToPhysical(linear, rotational) : ApplyToLogical(linear, rotational);
        if (result.IsError)
            return result.Exception;
        return (linear.ToImmutableList(), rotational.ToImmutableList());
    }

    /// <summary>
    /// Runs every compensation's <see cref="ICompensation.ToPhysical"/> in order, in place.
    /// </summary>
    /// <param name="linear">The linear axis positions.</param>
    /// <param name="rotational">The rotational axis positions.</param>
    /// <returns><see cref="Result.Success"/>, or the first compensation's error.</returns>
    private Result ApplyToPhysical(Span<Length?> linear, Span<Angle?> rotational)
    {
        foreach (ICompensation compensation in Compensations)
        {
            Result result = compensation.ToPhysical(this, linear, rotational);
            if (result.IsError)
                return result;
        }
        return Result.Success;
    }

    /// <summary>
    /// Runs every compensation's <see cref="ICompensation.ToLogical"/> in reverse order, in place.
    /// </summary>
    /// <param name="linear">The linear axis positions.</param>
    /// <param name="rotational">The rotational axis positions.</param>
    /// <returns><see cref="Result.Success"/>, or the first compensation's error.</returns>
    private Result ApplyToLogical(Span<Length?> linear, Span<Angle?> rotational)
    {
        for (int i = Compensations.Count - 1; i >= 0; i--)
        {
            Result result = Compensations[i].ToLogical(this, linear, rotational);
            if (result.IsError)
                return result;
        }
        return Result.Success;
    }

    /// <summary>
    /// Returns a new CompositeKinematicSystem with an additional <see cref="IKinematics"/>.
    /// It returns a <see cref="Result{T}"/> because this can fail if the number of actuators/axes 
    /// doesn't match the degrees of freedom, it the machine hasn't been assigned these actuators/axes, 
    /// or if the machine already uses these actuators/axes in another <see cref="IKinematics"/>.
    /// </summary>
    /// <param name="initialMachine"></param>
    /// <param name="kinematicsToAdd"></param>
    /// <param name="actuatorIdsToAddLinear"></param>
    /// <param name="actuatorIdsToAddRotational"></param>
    /// <param name="axisIdsToAddLinear"></param>
    /// <param name="axisIdsToAddRotational"></param>
    /// <param name="endstopSetsToAdd"></param>
    /// <returns></returns>
    internal Result<CompositeKinematicSystem> AddKinematics(
        MachineStatePredicted initialMachine,
        IKinematics kinematicsToAdd,
        IReadOnlyList<uint> actuatorIdsToAddLinear,
        IReadOnlyList<uint> actuatorIdsToAddRotational,
        IReadOnlyList<uint> axisIdsToAddLinear,
        IReadOnlyList<uint> axisIdsToAddRotational,
        IReadOnlyList<EndstopSet> endstopSetsToAdd)
    {
        // First validate inputs.
        // Make sure the number of actuators and axes matches the degrees of freedom.
        int actuatorsToAddCount = actuatorIdsToAddLinear.Count + actuatorIdsToAddRotational.Count;
        int axesToAddCount = axisIdsToAddLinear.Count + axisIdsToAddRotational.Count;

        if (kinematicsToAdd.DegreesOfFreedom != actuatorsToAddCount)
            return new ArgumentException(
                $"Cannot add kinematics '{kinematicsToAdd}' because it's degrees of freedom ({kinematicsToAdd.DegreesOfFreedom}) must match the number of actuators ({actuatorsToAddCount}).");

        if (kinematicsToAdd.DegreesOfFreedom != axesToAddCount)
            return new ArgumentException(
               $"Cannot add kinematics '{kinematicsToAdd}' because it's degrees of freedom ({kinematicsToAdd.DegreesOfFreedom}) must match the number of axes ({axesToAddCount}).");

        // Ensure axes and actuators have been added to the machine.
        IEnumerable<uint> missingActuatorIdsLinear = actuatorIdsToAddLinear.Except(initialMachine.Entities.ActuatorsLinear.Keys);
        IEnumerable<uint> missingActuatorIdsRotational = actuatorIdsToAddRotational.Except(initialMachine.Entities.ActuatorsRotational.Keys);
        IEnumerable<uint> missingAxisIdsLinear = axisIdsToAddLinear.Except(initialMachine.Entities.AxesLinear.Keys);
        IEnumerable<uint> missingAxisIdsRotational = axisIdsToAddRotational.Except(initialMachine.Entities.AxesRotational.Keys);

        if (missingActuatorIdsLinear.Any())
            return new ArgumentException(
                $"Cannot add kinematics '{kinematicsToAdd.Name}' because linear axis(s) " +
                $"({string.Join(", ", missingActuatorIdsLinear)}) must first be assigned to machine '{initialMachine.Name}'.");

        if (missingActuatorIdsRotational.Any())
            return new ArgumentException(
                $"Cannot add kinematics '{kinematicsToAdd.Name}' because rotaional axis(s) " +
                $"({string.Join(", ", missingActuatorIdsRotational)}) must first be assigned to machine '{initialMachine.Name}'.");

        if (missingAxisIdsLinear.Any())
            return new ArgumentException(
                $"Cannot add kinematics '{kinematicsToAdd.Name}' because linear axis(s) " +
                $"({string.Join(", ", missingAxisIdsLinear)}) must first be assigned to machine '{initialMachine.Name}'.");

        if (missingAxisIdsRotational.Any())
            return new ArgumentException(
                $"Cannot add kinematics '{kinematicsToAdd.Name}' because rotaional axis(s) " +
                $"({string.Join(", ", missingAxisIdsRotational)}) must first be assigned to machine '{initialMachine.Name}'.");

        // Ensure endstops have been added to the machine.
        IEnumerable<uint> allEndstopIdsToAdd = endstopSetsToAdd
            .SelectMany(set => new[] { set.MinEndstopId, set.MaxEndstopId })
            .WhereNotNull();

        if (endstopSetsToAdd.Count > kinematicsToAdd.DegreesOfFreedom)
            return new ArgumentException(
                $"Cannot add kinematics '{kinematicsToAdd.Name}' because it has {endstopSetsToAdd.Count} endstop sets but only {kinematicsToAdd.DegreesOfFreedom} degrees of freedom.");

        IEnumerable<uint> missingEndstopIds = allEndstopIdsToAdd.Except(initialMachine.Entities.Endstops.Keys);

        if (missingEndstopIds.Any())
            return new ArgumentException(
                $"Cannot add kinematics '{kinematicsToAdd.Name}' because endstop(s) " +
                $"({string.Join(", ", missingEndstopIds)}) must first be assigned to machine '{initialMachine.Name}'.");

        // Make sure no other kinematic systems use the same axes or actuators.
        IEnumerable<uint> actuatorIdsInUseLinear = ActuatorsLinear.Select(actuator => actuator.Id);
        IEnumerable<uint> actuatorIdsInUseRotational = ActuatorsRotational.Select(actuator => actuator.Id);
        IEnumerable<uint> axisIdsInUseLinear = AxisIdsLinear;
        IEnumerable<uint> axisIdsInUseRotational = AxisIdsRotational;

        IEnumerable<uint> actuatorIdsUsedTwiceLinear = actuatorIdsToAddLinear.Intersect(actuatorIdsInUseLinear);
        IEnumerable<uint> actuatorIdsUsedTwiceRotational = actuatorIdsToAddRotational.Intersect(actuatorIdsInUseRotational);
        IEnumerable<uint> axisIdsUsedTwiceLinear = axisIdsToAddLinear.Intersect(axisIdsInUseLinear);
        IEnumerable<uint> axisIdsUsedTwiceRotational = axisIdsToAddRotational.Intersect(axisIdsInUseRotational);

        if (actuatorIdsUsedTwiceLinear.Any())
            return new ArgumentException(
                $"Cannot add kinematics '{kinematicsToAdd.Name}' because linear axis(s) " +
                $"({string.Join(", ", actuatorIdsUsedTwiceLinear)}) are already in use by another kinematics.");

        if (actuatorIdsUsedTwiceRotational.Any())
            return new ArgumentException(
                $"Cannot add kinematics '{kinematicsToAdd.Name}' because rotational axis(s) " +
                $"({string.Join(", ", actuatorIdsUsedTwiceRotational)}) are already in use by another kinematics.");

        if (axisIdsUsedTwiceLinear.Any())
            return new ArgumentException(
                $"Cannot add kinematics '{kinematicsToAdd.Name}' because linear axis(s) " +
                $"({string.Join(", ", axisIdsUsedTwiceLinear)}) are already in use by another kinematics.");

        if (axisIdsUsedTwiceRotational.Any())
            return new ArgumentException(
                $"Cannot add kinematics '{kinematicsToAdd.Name}' because rotational axis(s) " +
                $"({string.Join(", ", axisIdsUsedTwiceRotational)}) are already in use by another kinematics.");

        // Validation complete, now work on returning modified copy with additional actuators, axes, and kinematics.
        // Actuators and axes keep the order they were given in, since that's the order the kinematics expects them in.
        IEnumerable<IActuatorLinear> actuatorsToAddLinear = actuatorIdsToAddLinear
            .Select(id => initialMachine.Entities.ActuatorsLinear[id]);

        IEnumerable<IActuatorRotational> actuatorsToAddRotational = actuatorIdsToAddRotational
            .Select(id => initialMachine.Entities.ActuatorsRotational[id]);

        IImmutableList<IKinematics> kinematics = Kinematics.Add(kinematicsToAdd);
        IImmutableList<IActuatorLinear> allActuatorsLinear = ActuatorsLinear.AddRange(actuatorsToAddLinear);
        IImmutableList<IActuatorRotational> allActuatorsRotational = ActuatorsRotational.AddRange(actuatorsToAddRotational);
        IImmutableList<uint> allAxisIdsLinear = AxisIdsLinear.AddRange(axisIdsToAddLinear);
        IImmutableList<uint> allAxisIdsRotational = AxisIdsRotational.AddRange(axisIdsToAddRotational);
        IImmutableList<EndstopSet> allEndstopSets = EndstopSets.AddRange(endstopSetsToAdd);
        IImmutableList<EndstopTarget> allEndstopTargets = EndstopTargets.AddRange(
            Enumerable.Range(0, endstopSetsToAdd.Count).Select(i => new EndstopTarget(
                i < kinematicsToAdd.ActuatorLinearCount,
                i < kinematicsToAdd.ActuatorLinearCount ? ActuatorsLinear.Count + i : ActuatorsRotational.Count + i - (int)kinematicsToAdd.ActuatorLinearCount,
                i < kinematicsToAdd.AxisLinearCount,
                i < kinematicsToAdd.AxisLinearCount ? AxisIdsLinear.Count + i : AxisIdsRotational.Count + i - (int)kinematicsToAdd.AxisLinearCount)));

        // Next, initialize arrays to use for calculating forward and inverse kinematics.
        uint degreesOfFreedom = (uint)kinematics.Sum(k => k.DegreesOfFreedom);
        uint axisLinearCount = (uint)allAxisIdsLinear.Count;
        uint axisRotationalCount = (uint)allAxisIdsRotational.Count;
        uint actuatorLinearCount = (uint)(ActuatorsLinear.Count + actuatorIdsToAddLinear.Count);
        uint actuatorRotationalCount = (uint)(ActuatorsRotational.Count + actuatorIdsToAddRotational.Count);

        Length?[] actuatorPositionsLinear = new Length?[actuatorLinearCount];
        Angle?[] actuatorPositionsRotational = new Angle?[actuatorRotationalCount];
        Length?[] axisPositionsLinear = new Length?[axisLinearCount];
        Angle?[] axisPositionsRotational = new Angle?[axisRotationalCount];
        List<Memory<Length?>> actuatorMemoriesLinear = [];
        List<Memory<Angle?>> actuatorMemoriesRotational = [];
        List<Memory<Length?>> axisMemoriesLinear = [];
        List<Memory<Angle?>> axisMemoriesRotational = [];

        int actuatorMemoryIndexLinear = 0;
        int actuatorMemoryIndexRotational = 0;
        int axisMemoryIndexLinear = 0;
        int axisMemoryIndexRotational = 0;

        // Layout the memory for each kinematics contained in the CompositeKinematicSystem.
        foreach (IKinematics kin in kinematics)
        {
            actuatorMemoriesLinear.Add(new(
                actuatorPositionsLinear,
                actuatorMemoryIndexLinear,
                (int)kin.ActuatorLinearCount));

            actuatorMemoryIndexLinear += (int)kin.ActuatorLinearCount;

            actuatorMemoriesRotational.Add(new(
                actuatorPositionsRotational,
                actuatorMemoryIndexRotational,
                (int)kin.ActuatorRotationalCount));

            actuatorMemoryIndexRotational += (int)kin.ActuatorRotationalCount;

            axisMemoriesLinear.Add(new(
                axisPositionsLinear,
                axisMemoryIndexLinear,
                (int)kin.AxisLinearCount));

            axisMemoryIndexLinear += (int)kin.AxisLinearCount;

            axisMemoriesRotational.Add(new(
                axisPositionsRotational,
                axisMemoryIndexRotational,
                (int)kin.AxisRotationalCount));

            axisMemoryIndexRotational += (int)kin.AxisRotationalCount;
        }

        return new CompositeKinematicSystem(
            degreesOfFreedom,
            kinematics,
            allAxisIdsLinear,
            allAxisIdsRotational,
            allActuatorsLinear,
            allActuatorsRotational,
            allEndstopSets,
            allEndstopTargets,
            actuatorPositionsLinear,
            actuatorPositionsRotational,
            axisPositionsLinear,
            axisPositionsRotational,
            actuatorMemoriesLinear,
            actuatorMemoriesRotational,
            axisMemoriesLinear,
            axisMemoriesRotational)
        {
            Compensations = Compensations,
        };
    }
}
