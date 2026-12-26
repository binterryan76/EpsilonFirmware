// Supported script "Home": homes axes with their endstops, one MoveIntoEndstopsCommand per kinematics, in the order
// the kinematics were added (so a SCARA arm added before Z is homed before Z), each moving into the endstops of that
// kinematics' endstop sets that home the requested axes.
//
// Argument Axes: the names of the axes to home, separated by spaces or commas (such as "X Y"); empty (the default)
// homes every axis that has an endstop, leaving axes without one (such as filament axes) alone.
//
// A kinematics whose endstops home its actuators rather than its axes (such as a SCARA arm) has every axis depend on
// every actuator, so homing any of its axes homes all of them. Each set homes with its min endstop if it has one,
// otherwise its max endstop. Fails if an axis doesn't exist, isn't part of the kinematics or has no endstop.
using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Scripting;
using GenericHelpers;
using System.Collections.Immutable;

ScriptCall call = Call ?? throw new InvalidOperationException("Home is called with a RunScriptCommand.");
MachineStatePredicted machine = call.State;
CompositeKinematicSystem system = machine.MotionSystem.CompositeKinematicSystem;
string[] names = Args.GetOr("Axes", "").Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries);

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
        return (Result)new ArgumentException($"Machine '{machine.Name}' has no axis '{name}' in its kinematics.");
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
        commands.Add(new MoveIntoEndstopsCommand([.. endstops], call.Source));

    firstLinear = linearEnd;
    firstRotational = rotationalEnd;
}

foreach (int index in linearIndices.Except(homedLinear))
    return (Result)new ArgumentException($"Linear axis '{machine.Entities.AxesLinear[system.AxisIdsLinear[index]].Name}' has no endstop to home it.");
foreach (int index in rotationalIndices.Except(homedRotational))
    return (Result)new ArgumentException($"Rotational axis '{machine.Entities.AxesRotational[system.AxisIdsRotational[index]].Name}' has no endstop to home it.");

return call.Enqueue(commands);
