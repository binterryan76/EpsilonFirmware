using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Kinematics;
using GenericHelpers;
using System.Collections.Immutable;

namespace EpsilonCore.Commands.Macros;

/// <summary>
/// Macros that home axes with their endstops (<see cref="MoveIntoEndstopsCommand"/>), for example from the desktop's
/// Home buttons.
/// </summary>
public static class HomingMacros
{
    /// <summary>
    /// The commands that home the given axes: one <see cref="MoveIntoEndstopsCommand"/> per kinematics, in the order
    /// the kinematics were added (so a SCARA arm added before Z is homed before Z), each moving into the endstops of
    /// that kinematics' <see cref="CompositeKinematicSystem.EndstopSets"/> that home the axes.
    ///
    /// A kinematics whose endstops home its actuators rather than its axes
    /// (<see cref="IKinematics.AcceptsHomingActuators"/>, such as a SCARA arm) has every axis depend on every
    /// actuator, so homing any of its axes homes all of them. Each set homes with its min endstop if it has one,
    /// otherwise its max endstop.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="linearAxisIds">Ids of the linear axes to home.</param>
    /// <param name="rotationalAxisIds">Ids of the rotational axes to home.</param>
    /// <returns>The commands in order, or an error if an axis doesn't exist, isn't part of the kinematics or has no
    /// endstop.</returns>
    public static Result<IReadOnlyList<ICommand>> Home(MachineStatePredicted machine, IEnumerable<uint> linearAxisIds,
        IEnumerable<uint> rotationalAxisIds)
    {
        CompositeKinematicSystem system = machine.MotionSystem.CompositeKinematicSystem;
        HashSet<int> linearIndices = [];
        foreach (uint id in linearAxisIds)
        {
            int index = system.AxisIdsLinear.IndexOf(id);
            if (index < 0)
                return new ArgumentException($"Linear axis {id} isn't part of the kinematics of machine '{machine.Name}'.");
            linearIndices.Add(index);
        }
        HashSet<int> rotationalIndices = [];
        foreach (uint id in rotationalAxisIds)
        {
            int index = system.AxisIdsRotational.IndexOf(id);
            if (index < 0)
                return new ArgumentException($"Rotational axis {id} isn't part of the kinematics of machine '{machine.Name}'.");
            rotationalIndices.Add(index);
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
                commands.Add(new MoveIntoEndstopsCommand([.. endstops]));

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
    /// The commands that home every axis that has an endstop (see <see cref="Home"/>); axes without one, such as
    /// filament axes, are left alone.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>The commands in order (none if no axis has an endstop).</returns>
    public static Result<IReadOnlyList<ICommand>> HomeAll(MachineStatePredicted machine)
    {
        CompositeKinematicSystem system = machine.MotionSystem.CompositeKinematicSystem;
        List<EndstopTarget> homed = [.. system.EndstopTargets.Where((_, set) =>
            (system.EndstopSets[set].MinEndstopId ?? system.EndstopSets[set].MaxEndstopId) is not null)];
        return Home(machine,
            homed.Where(target => target.AxisIsLinear).Select(target => system.AxisIdsLinear[target.AxisIndex]),
            homed.Where(target => !target.AxisIsLinear).Select(target => system.AxisIdsRotational[target.AxisIndex]));
    }
}
