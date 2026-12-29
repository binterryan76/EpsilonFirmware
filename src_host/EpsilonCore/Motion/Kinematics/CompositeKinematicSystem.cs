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
/// system's lists, and are worked out again whenever the system is built.
/// </summary>
/// <param name="ActuatorIsLinear">True if the actuator is in <see cref="CompositeKinematicSystem.ActuatorsLinear"/>,
/// false if it is in <see cref="CompositeKinematicSystem.ActuatorsRotational"/>.</param>
/// <param name="ActuatorIndex">The actuator's index in that list.</param>
/// <param name="AxisIsLinear">True if the axis is in <see cref="CompositeKinematicSystem.AxisIdsLinear"/>, false if it
/// is in <see cref="CompositeKinematicSystem.AxisIdsRotational"/>.</param>
/// <param name="AxisIndex">The axis's index in that list.</param>
public sealed record EndstopTarget(bool ActuatorIsLinear, int ActuatorIndex, bool AxisIsLinear, int AxisIndex);

/// <summary>
/// Every kinematics of a machine together, with the axes and actuators they use, in kinematics order. It is derived:
/// built (<see cref="Build"/>) from the <see cref="KinematicsDefinition"/>s in <see cref="Entities.Kinematics"/> each
/// time one is added, keeping its <see cref="Compensations"/>, the only thing it holds of its own.
/// </summary>
public record CompositeKinematicSystem
{
    /// <summary>
    /// The total degrees of freedom of the <see cref="Kinematics"/>.
    /// </summary>
    public uint DegreesOfFreedom { get; init; }

    /// <summary>
    /// The kinematics, in id order (the order they were added).
    /// </summary>
    public IImmutableList<IKinematics> Kinematics { get; init; }

    /// <summary>
    /// The id of each of the <see cref="Kinematics"/> in <see cref="Entities.Kinematics"/>, in the same order.
    /// </summary>
    public IImmutableList<uint> KinematicsIds { get; init; }

    /// <summary>
    /// Ids of the linear actuators used by the <see cref="Kinematics"/>, in kinematics order. The actuators are stored
    /// in <see cref="Entities.ActuatorsLinear"/>; <see cref="ActuatorsLinear"/> holds them in this order.
    /// </summary>
    public IImmutableList<uint> ActuatorIdsLinear { get; init; }

    /// <summary>
    /// Ids of the rotational actuators used by the <see cref="Kinematics"/>, in kinematics order. The actuators are
    /// stored in <see cref="Entities.ActuatorsRotational"/>; <see cref="ActuatorsRotational"/> holds them in this order.
    /// </summary>
    public IImmutableList<uint> ActuatorIdsRotational { get; init; }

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

    /// <summary>
    /// The actuators of <see cref="ActuatorIdsLinear"/>, looked up in <see cref="Entities.ActuatorsLinear"/> when the
    /// system was built, so the motion code can read them without the entities. Actuators don't change once added.
    /// </summary>
    public IImmutableList<IActuatorLinear> ActuatorsLinear { get; init; }

    /// <summary>
    /// The actuators of <see cref="ActuatorIdsRotational"/>, looked up in <see cref="Entities.ActuatorsRotational"/>
    /// when the system was built.
    /// </summary>
    public IImmutableList<IActuatorRotational> ActuatorsRotational { get; init; }

    /// <summary>
    /// Sets of min and max endstops for all kinematics (each kinematics' <see cref="KinematicsDefinition.EndstopSets"/>), in kinematics order. Each kinematics has at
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
    /// Finds the actuator a linear axis drives on its own, one to one (an axis of a <see cref="KinematicsLinear"/>,
    /// <see cref="KinematicsCartesian3D"/> or <see cref="KinematicsExtruder"/>), so a babystep of the actuator shifts
    /// only that axis by the same distance.
    /// </summary>
    /// <param name="axisId">The linear axis's id.</param>
    /// <returns>The actuator, or null if no kinematics uses the axis or its kinematics mixes its actuators (such as a
    /// SCARA arm).</returns>
    public IActuatorLinear? FindOwnActuatorLinear(uint axisId)
    {
        if (FindKinematicsOfAxis(axisId, true) is not { } found ||
            found.Kinematics is not (KinematicsLinear or KinematicsCartesian3D or KinematicsExtruder))
            return null;
        int index = AxisIdsLinear.IndexOf(axisId) - found.FirstAxisLinear;
        return ActuatorsLinear[found.FirstActuatorLinear + index];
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
        KinematicsIds = [];
        ActuatorIdsLinear = [];
        ActuatorIdsRotational = [];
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
        IImmutableList<uint> kinematicsIds,
        IImmutableList<uint> axisIdsLinear,
        IImmutableList<uint> axisIdsRotational,
        IImmutableList<uint> actuatorIdsLinear,
        IImmutableList<uint> actuatorIdsRotational,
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
        KinematicsIds = kinematicsIds;
        AxisIdsLinear = axisIdsLinear;
        AxisIdsRotational = axisIdsRotational;
        ActuatorIdsLinear = actuatorIdsLinear;
        ActuatorIdsRotational = actuatorIdsRotational;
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
    /// Checks that a kinematics can be added to a machine: its actuators and axes match its degrees of freedom, have
    /// been added and aren't used by another kinematics, and its endstops have been added, at most one set per degree
    /// of freedom.
    /// </summary>
    /// <param name="entities">The machine's entities, without the kinematics.</param>
    /// <param name="definition">The kinematics.</param>
    /// <param name="machineName">The machine's name, for messages.</param>
    /// <returns><see cref="Result.Success"/>, or an <see cref="ArgumentException"/> saying what is wrong.</returns>
    internal static Result Validate(Entities entities, KinematicsDefinition definition, string machineName)
    {
        IKinematics kinematics = definition.Kinematics;
        if (entities.Kinematics.ContainsKey(definition.Id))
            return new ArgumentException($"Cannot add kinematics '{kinematics.Name}' because {new KinematicsKey(definition.Id)} is already in use.");

        int actuatorCount = definition.ActuatorIdsLinear.Count + definition.ActuatorIdsRotational.Count;
        int axisCount = definition.AxisIdsLinear.Count + definition.AxisIdsRotational.Count;
        if (kinematics.DegreesOfFreedom != actuatorCount)
            return new ArgumentException(
                $"Cannot add kinematics '{kinematics.Name}' because its degrees of freedom ({kinematics.DegreesOfFreedom}) must match the number of actuators ({actuatorCount}).");
        if (kinematics.DegreesOfFreedom != axisCount)
            return new ArgumentException(
                $"Cannot add kinematics '{kinematics.Name}' because its degrees of freedom ({kinematics.DegreesOfFreedom}) must match the number of axes ({axisCount}).");
        if (kinematics.ActuatorLinearCount != definition.ActuatorIdsLinear.Count || kinematics.AxisLinearCount != definition.AxisIdsLinear.Count)
            return new ArgumentException(
                $"Cannot add kinematics '{kinematics.Name}' because it takes {kinematics.ActuatorLinearCount} linear actuators and {kinematics.AxisLinearCount} linear axes.");

        string? missing =
            Missing("linear actuator", definition.ActuatorIdsLinear, entities.ActuatorsLinear.ContainsKey) ??
            Missing("rotational actuator", definition.ActuatorIdsRotational, entities.ActuatorsRotational.ContainsKey) ??
            Missing("linear axis", definition.AxisIdsLinear, entities.AxesLinear.ContainsKey) ??
            Missing("rotational axis", definition.AxisIdsRotational, entities.AxesRotational.ContainsKey) ??
            Missing("endstop", [.. definition.EndstopSets.SelectMany(set => new[] { set.MinEndstopId, set.MaxEndstopId }).WhereNotNull()],
                entities.Endstops.ContainsKey);
        if (missing is not null)
            return new ArgumentException($"Cannot add kinematics '{kinematics.Name}' because {missing} must first be added to machine '{machineName}'.");

        if (definition.EndstopSets.Count > kinematics.DegreesOfFreedom)
            return new ArgumentException(
                $"Cannot add kinematics '{kinematics.Name}' because it has {definition.EndstopSets.Count} endstop sets but only {kinematics.DegreesOfFreedom} degrees of freedom.");

        IEnumerable<KinematicsDefinition> others = entities.Kinematics.Values;
        string? shared =
            Shared("linear actuator", definition.ActuatorIdsLinear, others.SelectMany(other => other.ActuatorIdsLinear)) ??
            Shared("rotational actuator", definition.ActuatorIdsRotational, others.SelectMany(other => other.ActuatorIdsRotational)) ??
            Shared("linear axis", definition.AxisIdsLinear, others.SelectMany(other => other.AxisIdsLinear)) ??
            Shared("rotational axis", definition.AxisIdsRotational, others.SelectMany(other => other.AxisIdsRotational));
        if (shared is not null)
            return new ArgumentException($"Cannot add kinematics '{kinematics.Name}' because {shared} already used by another kinematics.");
        return Result.Success;
    }

    /// <summary>
    /// Describes the ids of a kind that haven't been added.
    /// </summary>
    /// <param name="kind">The kind, such as "linear axis".</param>
    /// <param name="ids">The ids.</param>
    /// <param name="added">Whether an id has been added.</param>
    /// <returns>Such as "linear axis (3)", or null if every id has been added.</returns>
    private static string? Missing(string kind, IEnumerable<uint> ids, Func<uint, bool> added)
    {
        uint[] missing = [.. ids.Where(id => !added(id))];
        return missing.Length > 0 ? $"{kind} ({string.Join(", ", missing)})" : null;
    }

    /// <summary>
    /// Describes the ids of a kind that another kinematics already uses.
    /// </summary>
    /// <param name="kind">The kind, such as "linear axis".</param>
    /// <param name="ids">The ids.</param>
    /// <param name="inUse">The ids the other kinematics use.</param>
    /// <returns>Such as "linear axis (3) is", or null if none is used.</returns>
    private static string? Shared(string kind, IEnumerable<uint> ids, IEnumerable<uint> inUse)
    {
        uint[] shared = [.. ids.Intersect(inUse)];
        return shared.Length > 0 ? $"{kind} ({string.Join(", ", shared)}) {(shared.Length > 1 ? "are" : "is")}" : null;
    }

    /// <summary>
    /// Builds the composite system from a machine's kinematics (<see cref="Entities.Kinematics"/>), in id order:
    /// the order of axes and actuators, the actuators themselves, the endstop sets and what they home, the extrusion
    /// flags and the buffers kinematics run in. Everything but the compensations is derived from the entities.
    /// </summary>
    /// <param name="entities">The machine's entities, which have been checked with <see cref="Validate"/>.</param>
    /// <param name="compensations">The compensations to keep.</param>
    /// <returns>The system.</returns>
    /// <exception cref="KeyNotFoundException">Thrown if a kinematics refers to an actuator that hasn't been added,
    /// which <see cref="Validate"/> refuses.</exception>
    internal static CompositeKinematicSystem Build(Entities entities, IImmutableList<ICompensation> compensations)
    {
        KinematicsDefinition[] definitions = [.. entities.Kinematics.Values.OrderBy(definition => definition.Id)];
        IImmutableList<IKinematics> kinematics = [.. definitions.Select(definition => definition.Kinematics)];
        IImmutableList<uint> actuatorIdsLinear = [.. definitions.SelectMany(definition => definition.ActuatorIdsLinear)];
        IImmutableList<uint> actuatorIdsRotational = [.. definitions.SelectMany(definition => definition.ActuatorIdsRotational)];
        IImmutableList<uint> axisIdsLinear = [.. definitions.SelectMany(definition => definition.AxisIdsLinear)];
        IImmutableList<uint> axisIdsRotational = [.. definitions.SelectMany(definition => definition.AxisIdsRotational)];

        List<EndstopSet> endstopSets = [];
        List<EndstopTarget> endstopTargets = [];
        int firstActuatorLinear = 0, firstActuatorRotational = 0, firstAxisLinear = 0, firstAxisRotational = 0;
        foreach (KinematicsDefinition definition in definitions)
        {
            IKinematics kin = definition.Kinematics;
            for (int i = 0; i < definition.EndstopSets.Count; i++)
            {
                endstopSets.Add(definition.EndstopSets[i]);
                endstopTargets.Add(new EndstopTarget(
                    i < kin.ActuatorLinearCount,
                    i < kin.ActuatorLinearCount ? firstActuatorLinear + i : firstActuatorRotational + i - (int)kin.ActuatorLinearCount,
                    i < kin.AxisLinearCount,
                    i < kin.AxisLinearCount ? firstAxisLinear + i : firstAxisRotational + i - (int)kin.AxisLinearCount));
            }
            firstActuatorLinear += (int)kin.ActuatorLinearCount;
            firstActuatorRotational += (int)kin.ActuatorRotationalCount;
            firstAxisLinear += (int)kin.AxisLinearCount;
            firstAxisRotational += (int)kin.AxisRotationalCount;
        }

        Length?[] actuatorPositionsLinear = new Length?[actuatorIdsLinear.Count];
        Angle?[] actuatorPositionsRotational = new Angle?[actuatorIdsRotational.Count];
        Length?[] axisPositionsLinear = new Length?[axisIdsLinear.Count];
        Angle?[] axisPositionsRotational = new Angle?[axisIdsRotational.Count];
        List<Memory<Length?>> actuatorMemoriesLinear = [];
        List<Memory<Angle?>> actuatorMemoriesRotational = [];
        List<Memory<Length?>> axisMemoriesLinear = [];
        List<Memory<Angle?>> axisMemoriesRotational = [];

        // Lay out the memory for each kinematics contained in the CompositeKinematicSystem.
        int actuatorLinear = 0, actuatorRotational = 0, axisLinear = 0, axisRotational = 0;
        foreach (IKinematics kin in kinematics)
        {
            actuatorMemoriesLinear.Add(new(actuatorPositionsLinear, actuatorLinear, (int)kin.ActuatorLinearCount));
            actuatorLinear += (int)kin.ActuatorLinearCount;
            actuatorMemoriesRotational.Add(new(actuatorPositionsRotational, actuatorRotational, (int)kin.ActuatorRotationalCount));
            actuatorRotational += (int)kin.ActuatorRotationalCount;
            axisMemoriesLinear.Add(new(axisPositionsLinear, axisLinear, (int)kin.AxisLinearCount));
            axisLinear += (int)kin.AxisLinearCount;
            axisMemoriesRotational.Add(new(axisPositionsRotational, axisRotational, (int)kin.AxisRotationalCount));
            axisRotational += (int)kin.AxisRotationalCount;
        }

        return new CompositeKinematicSystem(
            (uint)kinematics.Sum(k => k.DegreesOfFreedom),
            kinematics,
            [.. definitions.Select(definition => definition.Id)],
            axisIdsLinear,
            axisIdsRotational,
            actuatorIdsLinear,
            actuatorIdsRotational,
            [.. actuatorIdsLinear.Select(id => entities.ActuatorsLinear[id])],
            [.. actuatorIdsRotational.Select(id => entities.ActuatorsRotational[id])],
            [.. endstopSets],
            [.. endstopTargets],
            actuatorPositionsLinear,
            actuatorPositionsRotational,
            axisPositionsLinear,
            axisPositionsRotational,
            actuatorMemoriesLinear,
            actuatorMemoriesRotational,
            axisMemoriesLinear,
            axisMemoriesRotational)
        {
            Compensations = compensations,
        };
    }
}
