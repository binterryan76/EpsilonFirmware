using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Commands.ToolCommands;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Planning;
using EpsilonCore.Probing;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Scripting;

/// <summary>
/// What the supported scripts (<see cref="SupportedScripts"/>) enqueue, built here so the scripts and their estimates
/// (<see cref="ScriptDefinition.Estimate"/>) share it: a script can't be dry-run, but these commands can be previewed.
/// The scripts themselves (<c>EpsilonCore/Scripts</c>) call these and enqueue the result.
/// </summary>
public static class SupportedScriptCommands
{
    /// <summary>
    /// The commands of <see cref="SupportedScripts.HOME"/>: one <see cref="MoveIntoEndstopsCommand"/> per kinematics,
    /// in the order the kinematics were added (so a SCARA arm added before Z is homed before Z), each moving into the
    /// endstops of that kinematics' endstop sets that home the requested axes. A kinematics whose endstops home its
    /// actuators rather than its axes (such as a SCARA arm) has every axis depend on every actuator, so homing any of
    /// its axes homes all of them. Each set homes with its min endstop if it has one, otherwise its max endstop.
    /// </summary>
    /// <param name="machine">The machine at the call.</param>
    /// <param name="args">The call's arguments: <c>Axes</c>, the names of the axes to home separated by spaces or
    /// commas (such as "X Y"), or empty for every axis that has an endstop (leaving axes without one, such as
    /// filament axes, alone).</param>
    /// <param name="source">The source to tag the commands with, or null.</param>
    /// <returns>The commands, or an <see cref="ArgumentException"/> if an axis doesn't exist, isn't part of the
    /// kinematics or has no endstop.</returns>
    public static Result<IReadOnlyList<ICommand>> Home(MachineStatePredicted machine, ScriptArguments args, CommandSource? source)
    {
        CompositeKinematicSystem system = machine.MotionSystem.CompositeKinematicSystem;
        string[] names = args.GetOr("Axes", "").Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries);

        HashSet<int> linearIndices = [];
        HashSet<int> rotationalIndices = [];
        if (names.Length <= 0)
        {
            // Every axis that has an endstop.
            for (int set = 0; set < system.EndstopSets.Count; set++)
            {
                if ((system.EndstopSets[set].MinEndstopId ?? system.EndstopSets[set].MaxEndstopId) is null)
                    continue;
                EndstopTarget target = system.EndstopTargets[set];
                (target.AxisIsLinear ? linearIndices : rotationalIndices).Add(target.AxisIndex);
            }
        }
        foreach (string name in names)
        {
            uint? linearId = machine.Entities.AxesLinear.Values.FirstOrDefault(axis => axis.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Id;
            uint? rotationalId = machine.Entities.AxesRotational.Values.FirstOrDefault(axis => axis.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Id;
            int index = linearId is uint linear ? system.AxisIdsLinear.IndexOf(linear)
                : rotationalId is uint rotational ? system.AxisIdsRotational.IndexOf(rotational)
                : -1;
            if (index < 0)
                return new ArgumentException($"Machine '{machine.Name}' has no axis '{name}' in its kinematics.");
            (linearId is not null ? linearIndices : rotationalIndices).Add(index);
        }

        List<ICommand> commands = [];
        HashSet<int> homedLinear = [];
        HashSet<int> homedRotational = [];
        int firstLinear = 0, firstRotational = 0;
        foreach (IKinematics kinematics in system.Kinematics)
        {
            int linearEnd = firstLinear + (int)kinematics.AxisLinearCount;
            int rotationalEnd = firstRotational + (int)kinematics.AxisRotationalCount;
            bool InKinematics(EndstopTarget target) => target.AxisIsLinear
                ? target.AxisIndex >= firstLinear && target.AxisIndex < linearEnd
                : target.AxisIndex >= firstRotational && target.AxisIndex < rotationalEnd;
            bool requested = linearIndices.Any(index => index >= firstLinear && index < linearEnd) ||
                rotationalIndices.Any(index => index >= firstRotational && index < rotationalEnd);

            List<uint> endstops = [];
            for (int set = 0; set < system.EndstopSets.Count; set++)
            {
                EndstopTarget target = system.EndstopTargets[set];
                if (!InKinematics(target))
                    continue;
                bool wanted = kinematics.AcceptsHomingActuators
                    ? requested
                    : (target.AxisIsLinear ? linearIndices : rotationalIndices).Contains(target.AxisIndex);
                if (!wanted || (system.EndstopSets[set].MinEndstopId ?? system.EndstopSets[set].MaxEndstopId) is not uint endstop)
                    continue;
                endstops.Add(endstop);
                (target.AxisIsLinear ? homedLinear : homedRotational).Add(target.AxisIndex);
                if (kinematics.AcceptsHomingActuators)
                {
                    // Every axis of the kinematics is homed with its actuators.
                    homedLinear.UnionWith(Enumerable.Range(firstLinear, (int)kinematics.AxisLinearCount));
                    homedRotational.UnionWith(Enumerable.Range(firstRotational, (int)kinematics.AxisRotationalCount));
                }
            }
            if (endstops.Count > 0)
                commands.Add(new MoveIntoEndstopsCommand([.. endstops], source));

            firstLinear = linearEnd;
            firstRotational = rotationalEnd;
        }

        foreach (int index in linearIndices.Except(homedLinear))
            return new ArgumentException($"Linear axis '{machine.Entities.AxesLinear[system.AxisIdsLinear[index]].Name}' has no endstop to home it.");
        foreach (int index in rotationalIndices.Except(homedRotational))
            return new ArgumentException($"Rotational axis '{machine.Entities.AxesRotational[system.AxisIdsRotational[index]].Name}' has no endstop to home it.");
        return commands;
    }

    /// <summary>
    /// Estimates <see cref="SupportedScripts.HOME"/> by previewing its <see cref="Home"/> commands: each kinematics'
    /// homing counts <see cref="Helpers.Constants.HOMING_ESTIMATE_SECONDS_PER_AXIS"/> per axis.
    /// </summary>
    /// <param name="machine">The machine at the call.</param>
    /// <param name="args">The call's arguments.</param>
    /// <returns>The estimate.</returns>
    /// <exception cref="ArgumentException">The call would fail (see <see cref="Home"/>).</exception>
    public static Duration EstimateHome(MachineStatePredicted machine, ScriptArguments args) =>
        Preview(machine, Home(machine, args, null));

    /// <summary>
    /// The commands of <see cref="SupportedScripts.PROBE_MESH"/>: Z goes up to <c>Clearance</c>, then for each grid
    /// point (row by row, every other row backwards, so travel stays short) a move puts the probe over it, a
    /// <see cref="ProbeCommand"/> probes and Z goes back up, and finally a <see cref="BuildBedMeshCommand"/> builds the
    /// mesh from the measurements.
    /// </summary>
    /// <param name="machine">The machine at the call.</param>
    /// <param name="args">The call's arguments: <c>Probe</c>, <c>MinX</c>, <c>MaxX</c>, <c>MinY</c>, <c>MaxY</c>,
    /// <c>CountX</c>, <c>CountY</c>, <c>FadeHeight</c>, <c>Clearance</c>, <c>TravelSpeed</c> and <c>LiftSpeed</c>
    /// (see <see cref="SupportedScripts.All"/>).</param>
    /// <param name="source">The source to tag the commands with, or null.</param>
    /// <returns>The commands, or why the call is invalid (no such probe, counts that aren't whole numbers, moves that
    /// can't be made).</returns>
    public static Result<IReadOnlyList<ICommand>> ProbeMesh(MachineStatePredicted machine, ScriptArguments args, CommandSource? source)
    {
        uint probeId = (uint)args.GetOr("Probe", 0.0);
        if (!machine.Entities.ZProbes.TryGetValue(probeId, out ZProbe? probe))
            return new ArgumentException($"Machine '{machine.Name}' has no Z probe {probeId}.");

        double countX = args.GetOr("CountX", 3.0), countY = args.GetOr("CountY", 3.0);
        if (countX != Math.Floor(countX) || countY != Math.Floor(countY))
            return new ArgumentException("CountX and CountY must be whole numbers.");

        BuildBedMeshCommand mesh = new(probeId,
            args.Get<Length>("MinX").Value, args.Get<Length>("MaxX").Value,
            args.Get<Length>("MinY").Value, args.Get<Length>("MaxY").Value,
            (int)countX, (int)countY,
            args.Has("FadeHeight") ? args.Get<Length>("FadeHeight").Value : null,
            source);
        Length clearance = args.Get<Length>("Clearance").Value;
        Speed travelSpeed = args.Get<Speed>("TravelSpeed").Value;
        Speed liftSpeed = args.Get<Speed>("LiftSpeed").Value;

        List<ICommand> commands = [];
        Result<MoveCommand> up = MoveCommand.New(ImmutableDictionary<uint, Length>.Empty.Add(probe.AxisIdZ, clearance), liftSpeed, source: source);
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
                    .Add(probe.AxisIdY, mesh.Y(row) - probe.OffsetY), travelSpeed, source: source);
                if (over.IsError)
                    return over.Exception;
                commands.Add(over.Value!);
                commands.Add(new ProbeCommand(probe.Id, source));
                commands.Add(up.Value!);
            }
        }

        commands.Add(mesh);
        return commands;
    }

    /// <summary>
    /// Estimates <see cref="SupportedScripts.PROBE_MESH"/> by previewing its <see cref="ProbeMesh"/> commands: the
    /// moves between points and each probe's estimate.
    /// </summary>
    /// <param name="machine">The machine at the call.</param>
    /// <param name="args">The call's arguments.</param>
    /// <returns>The estimate.</returns>
    /// <exception cref="ArgumentException">The call would fail (see <see cref="ProbeMesh"/>).</exception>
    public static Duration EstimateProbeMesh(MachineStatePredicted machine, ScriptArguments args) =>
        Preview(machine, ProbeMesh(machine, args, null));

    /// <summary>
    /// The commands of <see cref="SupportedScripts.TOOL_CHANGE"/>. If the tool isn't changing, none (its hooks aren't
    /// called either, as RepRapFirmware does for <c>T</c> of the current tool). Otherwise, in order: the free hook of
    /// the old tool (if one is active), the pre hook of the new one, a <see cref="SetActiveToolCommand"/> and the post
    /// hook of the new one; to no tool (<c>Tool</c> −1), only the free hook and the <see cref="SetActiveToolCommand"/>.
    /// Each hook is a call of a registered script: the per-tool one (<c>ToolFree0</c>) if there is one, otherwise the
    /// generic one (<c>ToolFree</c>, given the tool as its <c>Tool</c> argument if it declares that parameter),
    /// otherwise none. The hooks are calls, so their commands run before the line after the tool change.
    /// </summary>
    /// <param name="machine">The machine at the call; its <see cref="MachineStatePredicted.ActiveToolId"/> is the old tool.</param>
    /// <param name="args">The call's arguments: <c>Tool</c>, the tool number, or −1 for none.</param>
    /// <param name="source">The source to tag the commands with, or null.</param>
    /// <returns>The commands, or an <see cref="ArgumentException"/> if the tool number isn't a whole number from −1
    /// up or the machine has no such tool.</returns>
    public static Result<IReadOnlyList<ICommand>> ToolChange(MachineStatePredicted machine, ScriptArguments args, CommandSource? source)
    {
        double number = args.GetOr("Tool", -1.0);
        if (number != Math.Floor(number) || number < -1 || number > uint.MaxValue)
            return new ArgumentException($"The tool must be a whole number from -1 up, not {number}.");
        ToolKey? next = number < 0 ? null : new ToolKey((uint)number);
        if (next is ToolKey wanted && !machine.Entities.Tools.ContainsKey(wanted.Id))
            return new ArgumentException($"Machine '{machine.Name}' has no tool {wanted.Id}.");

        ToolKey? current = machine.ActiveToolId;
        List<ICommand> commands = [];
        if (current == next)
            return commands;

        if (current is ToolKey old)
            AddHook(machine, SupportedScripts.TOOL_FREE, old.Id, source, commands);
        if (next is ToolKey pre)
            AddHook(machine, SupportedScripts.TOOL_PRE, pre.Id, source, commands);
        commands.Add(new SetActiveToolCommand(next, source));
        if (next is ToolKey post)
            AddHook(machine, SupportedScripts.TOOL_POST, post.Id, source, commands);
        return commands;
    }

    /// <summary>
    /// Adds the call of a tool change hook, if one is registered: the per-tool script (such as <c>ToolFree0</c>),
    /// otherwise the generic one with the tool as its <c>Tool</c> argument if it declares that parameter.
    /// </summary>
    /// <param name="machine">The machine at the call.</param>
    /// <param name="hook">The hook's generic name, such as <see cref="SupportedScripts.TOOL_FREE"/>.</param>
    /// <param name="tool">The tool number.</param>
    /// <param name="source">The source to tag the call with, or null.</param>
    /// <param name="commands">Receives the call.</param>
    private static void AddHook(MachineStatePredicted machine, string hook, uint tool, CommandSource? source, List<ICommand> commands)
    {
        string perTool = $"{hook}{tool}";
        if (machine.Scripts.ContainsKey(perTool))
        {
            commands.Add(new RunScriptCommand(perTool, null, source));
            return;
        }
        if (!machine.Scripts.TryGetValue(hook, out ScriptDefinition? generic))
            return;
        bool takesTool = generic.Parameters.Any(parameter => parameter.Name.Equals("Tool", StringComparison.OrdinalIgnoreCase));
        commands.Add(new RunScriptCommand(hook,
            takesTool ? ImmutableDictionary<string, object>.Empty.Add("Tool", (double)tool) : null, source));
    }

    /// <summary>
    /// Estimates <see cref="SupportedScripts.TOOL_CHANGE"/> by previewing its <see cref="ToolChange"/> commands: the
    /// sum of its hooks' estimates.
    /// </summary>
    /// <param name="machine">The machine at the call.</param>
    /// <param name="args">The call's arguments.</param>
    /// <returns>The estimate.</returns>
    /// <exception cref="ArgumentException">The call would fail (see <see cref="ToolChange"/>).</exception>
    public static Duration EstimateToolChange(MachineStatePredicted machine, ScriptArguments args) =>
        Preview(machine, ToolChange(machine, args, null));

    /// <summary>
    /// Previews a script's commands from the machine at the call. Heaters start from
    /// <see cref="Helpers.Constants.ESTIMATE_START_TEMPERATURE"/>; a command that is invalid in the preview ends it,
    /// and the commands before it are counted.
    /// </summary>
    /// <param name="machine">The machine at the call.</param>
    /// <param name="commands">The commands, or why the script would fail.</param>
    /// <returns>Their estimated run time.</returns>
    /// <exception cref="ArgumentException">The script would fail.</exception>
    private static Duration Preview(MachineStatePredicted machine, Result<IReadOnlyList<ICommand>> commands)
    {
        if (commands.IsError)
            throw new ArgumentException(commands.Exception.Message, commands.Exception);
        RunTimePreview preview = new(machine, commands.Value!, _ => null);
        preview.Advance(TimeSpan.MaxValue);
        return preview.Total;
    }
}
