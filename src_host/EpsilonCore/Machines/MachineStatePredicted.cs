using EpsilonCore.Display;
using EpsilonCore.Machines.Faults;
using EpsilonCore.Machines.Triggers;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Probing;
using EpsilonCore.Units;
using System.Collections.Immutable;

namespace EpsilonCore.Machines;


/// <summary>
/// An immutable snapshot of a <see cref="Machine"/>'s configuration and commanded state: its hardware, motion system
/// and axis positions. Each command applied to a snapshot produces a new one, which is what lets queued commands be
/// discarded by going back to an earlier snapshot. Measured values are not part of it; see <see cref="Machine.Measured"/>.
/// </summary>
public record MachineStatePredicted
{
    /// <summary>
    /// Creates the state of a machine with no hardware.
    /// </summary>
    /// <param name="name">Name of the machine.</param>
    /// <param name="displayUnits">Units used when displaying physical quantities.</param>
    /// <param name="resultMessageLogger">Logger used to display messages.</param>
    /// <param name="precisions">Precisions used by the motion system.</param>
    public MachineStatePredicted(
        string name,
        DisplayUnits displayUnits,
        IResultMessageLogger resultMessageLogger,
        MotionSystemPrecisions precisions)
    {
        Name = name;
        DisplayUnits = displayUnits;
        ResultMessageLogger = resultMessageLogger;
        Entities = new Entities();
        MotionSystem = new MotionSystem(precisions);
    }


    public string Name { get; init; }

    public Entities Entities { get; init; }

    /// <summary>
    /// Set of units used when displaying physical quantities.
    /// </summary>
    public DisplayUnits DisplayUnits { get; init; }

    /// <summary>
    /// The logger used to display messages.
    /// </summary>
    public IResultMessageLogger ResultMessageLogger { get; init; }

    public MotionSystem MotionSystem { get; init; }

    /// <summary>
    /// Which fault types may be cleared automatically. Changed with a
    /// <see cref="Commands.SetupCommands.SetFaultPolicyCommand"/>.
    /// </summary>
    public FaultPolicy FaultPolicy { get; init; } = FaultPolicy.Default;

    /// <summary>
    /// Trigger definitions, keyed by <see cref="Trigger.Id"/>. Changed with
    /// <see cref="Commands.TriggerCommands.AddTriggerCommand"/>, <see cref="Commands.TriggerCommands.SetTriggerEnabledCommand"/>
    /// and <see cref="Commands.TriggerCommands.RemoveTriggerCommand"/>. Triggers run from <see cref="Machine.CurrentState"/>,
    /// so a change takes effect when its command resolves.
    /// </summary>
    public IImmutableDictionary<uint, Trigger> Triggers { get; init; } = ImmutableDictionary<uint, Trigger>.Empty;

    /// <summary>
    /// Registered scripts, keyed by <see cref="Scripting.ScriptDefinition.Name"/> (ignoring case): only these can be
    /// called (<see cref="Commands.ScriptCommands.RunScriptCommand"/>). Added with
    /// <see cref="Commands.ScriptCommands.AddScriptCommand"/>; the engine adds the supported scripts to every machine.
    /// Kept, like <see cref="Triggers"/>, when the machine is rebuilt after a communication fault.
    /// </summary>
    public IImmutableDictionary<string, Scripting.ScriptDefinition> Scripts { get; init; } =
        ImmutableDictionary<string, Scripting.ScriptDefinition>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The active tool's key (a key, not a copy of the <see cref="Tools.Tool"/>, so a changed offset can't leave a
    /// stale copy), or null if no tool is loaded. A machine starts with none, and the startup script declares the one
    /// that is mounted with <see cref="Commands.ToolCommands.SetActiveToolCommand"/>, which also puts in the tool's
    /// offset. Kept when the machine is rebuilt after a communication fault, since the tool is still physically
    /// mounted: adding the tool again puts its offset back in.
    /// </summary>
    public ToolKey? ActiveToolId { get; init; }

    /// <summary>
    /// The active tool, or null if no tool is loaded or the <see cref="ActiveToolId"/> names no tool (as after a
    /// rebuild, until the tool is added again).
    /// </summary>
    public Tools.Tool? ActiveTool => ActiveToolId is ToolKey key ? Entities.Tools.GetValueOrDefault(key.Id) : null;

    /// <summary>
    /// Entities that are detached or turned off (a tool's board unplugged by a tool changer), changed with
    /// <see cref="Commands.SetupCommands.SetEntitiesActiveCommand"/>. Stored apart from the entities, so changing it
    /// rewrites none of them, and inherited (<see cref="IsInactive(EntityKey)"/>): everything on an inactive board is inactive.
    /// An inactive entity stays stored and keeps its key. Kept when the machine is rebuilt after a communication fault,
    /// since detached hardware is still detached.
    /// </summary>
    public IImmutableSet<EntityKey> InactiveEntities { get; init; } = ImmutableHashSet<EntityKey>.Empty;

    /// <summary>
    /// Finds an inactive actuator of the kinematics that moves an axis: the axis can't move while there is one.
    /// </summary>
    /// <param name="axisId">The axis's id.</param>
    /// <param name="isLinear">True for a linear axis, false for a rotational one.</param>
    /// <returns>The inactive actuator, or null if every actuator of the axis's kinematics is active (or no kinematics
    /// moves it).</returns>
    public Actuator.IActuator? InactiveActuatorOfAxis(uint axisId, bool isLinear)
    {
        if (InactiveEntities.Count <= 0)
            return null;
        CompositeKinematicSystem system = MotionSystem.CompositeKinematicSystem;
        if (system.FindKinematicsOfAxis(axisId, isLinear) is not { } found)
            return null;
        foreach (Actuator.IActuatorLinear actuator in system.ActuatorsLinear.Skip(found.FirstActuatorLinear).Take((int)found.Kinematics.ActuatorLinearCount))
            if (IsInactive(new ActuatorLinearKey(actuator.Id)))
                return actuator;
        foreach (Actuator.IActuatorRotational actuator in system.ActuatorsRotational.Skip(found.FirstActuatorRotational).Take((int)found.Kinematics.ActuatorRotationalCount))
            if (IsInactive(new ActuatorRotationalKey(actuator.Id)))
                return actuator;
        return null;
    }

    /// <summary>
    /// True if an entity is inactive: listed in <see cref="InactiveEntities"/>, or referring (directly or through
    /// others, <see cref="Entities.References"/>) to an entity that is, such as a heater on an inactive board.
    /// </summary>
    /// <param name="key">The entity's key.</param>
    /// <returns>True if it is inactive.</returns>
    public bool IsInactive(EntityKey key) => InactiveEntities.Count > 0 && IsInactive(key, []);

    /// <summary>
    /// <see cref="IsInactive(EntityKey)"/>, without following a reference twice.
    /// </summary>
    /// <param name="key">The entity's key.</param>
    /// <param name="visited">The keys already followed.</param>
    /// <returns>True if it is inactive.</returns>
    private bool IsInactive(EntityKey key, HashSet<EntityKey> visited)
    {
        if (InactiveEntities.Contains(key))
            return true;
        if (!visited.Add(key))
            return false;
        return Entities.References(key).Any(reference => IsInactive(reference, visited));
    }

    /// <summary>
    /// The communicator ids of the inactive boards, whose messages can't be sent.
    /// </summary>
    public IImmutableSet<uint> InactiveCommunicators => InactiveEntities.Count <= 0
        ? ImmutableHashSet<uint>.Empty
        : Entities.Boards.Values.Where(board => IsInactive(new BoardKey(board.Id))).Select(board => board.CommunicatorId).ToImmutableHashSet();

    /// <summary>
    /// The boards that are active, for commands sent to every board (a dwell, a marker, the time scale).
    /// </summary>
    public IEnumerable<Boards.Board> ActiveBoards => InactiveEntities.Count <= 0
        ? Entities.Boards.Values
        : Entities.Boards.Values.Where(board => !IsInactive(new BoardKey(board.Id)));

    /// <summary>
    /// Bed heights measured by <see cref="Commands.MotionCommands.ProbeCommand"/>s, oldest first, for a
    /// <see cref="Commands.SetupCommands.BuildBedMeshCommand"/> to build a mesh from (which clears them).
    /// </summary>
    public IImmutableList<ProbeMeasurement> ProbeMeasurements { get; init; } = ImmutableList<ProbeMeasurement>.Empty;

    /// <summary>
    /// The program's modal state: the unit set, absolute or relative positioning, the feed rate, the move
    /// accelerations and the program's speed factor. Read by commands when they are bound or queued.
    /// </summary>
    public ProgramModes ProgramModes { get; init; } = ProgramModes.Default;

    /// <summary>
    /// Returns true if the machine contains either a linear or rotational axis with the given name.
    /// </summary>
    /// <param name="axisName"></param>
    /// <returns></returns>
    public bool ContainsAxisName(string axisName) =>
        Entities.AxesLinear.Any(kvp => kvp.Value.Name == axisName) ||
        Entities.AxesRotational.Any(kvp => kvp.Value.Name == axisName);

    /// <summary>
    /// Returns a copy of this machine with the given axes.
    /// Axes are stored only in <see cref="Entities"/>; the <see cref="CompositeKinematicSystem"/> refers to them by id.
    /// </summary>
    /// <param name="axesLinear">All linear axes, keyed by id.</param>
    /// <param name="axesRotational">All rotational axes, keyed by id.</param>
    /// <returns>The machine with the new axes.</returns>
    public MachineStatePredicted WithAxes(
        IImmutableDictionary<uint, AxisLinear> axesLinear,
        IImmutableDictionary<uint, AxisRotational> axesRotational) =>
        this with { Entities = Entities with { AxesLinear = axesLinear, AxesRotational = axesRotational } };

    /// <summary>
    /// Returns a copy of this machine after motors lost power (<c>M84</c>, a shutdown, the board-side hold expiring):
    /// the given axes are unhomed, except those that keep their position while unpowered
    /// (<see cref="Entities.KeepsPositionWhenUnpowered(AxisLinear)"/>). The boards were at rest, so no steps were lost;
    /// an emergency stop uses <see cref="WithAllAxesUnhomed"/> instead.
    /// </summary>
    /// <param name="linear">Ids of the linear axes whose motors lost power, or null for every one.</param>
    /// <param name="rotational">Ids of the rotational axes whose motors lost power, or null for every one.</param>
    /// <returns>The machine with those axes unhomed.</returns>
    public MachineStatePredicted WithAxesUnpowered(IReadOnlySet<uint>? linear = null, IReadOnlySet<uint>? rotational = null) => WithAxes(
        Entities.AxesLinear.ToImmutableDictionary(pair => pair.Key, pair =>
            (linear is null || linear.Contains(pair.Key)) && !Entities.KeepsPositionWhenUnpowered(pair.Value) ? pair.Value with { Pos = null } : pair.Value),
        Entities.AxesRotational.ToImmutableDictionary(pair => pair.Key, pair =>
            (rotational is null || rotational.Contains(pair.Key)) && !Entities.KeepsPositionWhenUnpowered(pair.Value) ? pair.Value with { Pos = null } : pair.Value));

    /// <summary>
    /// Returns a copy of this machine where no axis has a known position, except extruders' filament axes
    /// (<see cref="Entities.IsExtrusionAxis"/>): they are only counted from where the extruder was added, so there is
    /// nothing to home and they keep their positions.
    /// Used when the true positions are lost, for example after an emergency stop, whatever the axes'
    /// <see cref="AxisLinear.KeepsPositionWhenUnpowered"/> says, since steps may have been lost.
    /// </summary>
    /// <returns>The machine with every other axis position unknown.</returns>
    public MachineStatePredicted WithAllAxesUnhomed() => WithAxes(
        Entities.AxesLinear.ToImmutableDictionary(kvp => kvp.Key,
            kvp => Entities.IsExtrusionAxis(kvp.Key) ? kvp.Value : kvp.Value with { Pos = null }),
        Entities.AxesRotational.ToImmutableDictionary(kvp => kvp.Key, kvp => kvp.Value with { Pos = null }));

    /// <summary>
    /// Returns a copy of this machine whose heaters on the given boards are off (<see cref="Thermal.Heater.Activated"/>
    /// false), as a board leaves them after an emergency stop, a fault of its own, a shutdown or the board-side hold
    /// expiring. Without this a later <see cref="Commands.ThermalCommands.SetTargetTempCommand"/> for the old target
    /// would be skipped as unnecessary and a <see cref="Commands.ThermalCommands.WaitForTempCommand"/> would wait
    /// for a heater that is off.
    /// </summary>
    /// <param name="boardIds">Ids of the boards whose heaters were turned off, or null for every board.</param>
    /// <returns>The machine with those heaters off, or this machine if none was on.</returns>
    public MachineStatePredicted WithHeatersOff(IReadOnlySet<uint>? boardIds = null)
    {
        bool TurnsOff(Thermal.Heater heater) => heater.Activated && (boardIds is null || boardIds.Contains(heater.Pin.BoardId));
        if (!Entities.Heaters.Values.Any(TurnsOff))
            return this;
        return this with
        {
            Entities = Entities with
            {
                Heaters = Entities.Heaters.ToImmutableDictionary(pair => pair.Key,
                    pair => TurnsOff(pair.Value) ? pair.Value with { Activated = false } : pair.Value),
            }
        };
    }
}
