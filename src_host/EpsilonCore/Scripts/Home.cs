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
//
// The commands are built by SupportedScriptCommands.Home, which the script's estimate previews too.
using EpsilonCore.Commands;
using EpsilonCore.Scripting;
using GenericHelpers;

ScriptCall call = Call ?? throw new InvalidOperationException("Home is called with a RunScriptCommand.");
Result<IReadOnlyList<ICommand>> commands = SupportedScriptCommands.Home(call.State, Args, call.Source);
return commands.IsError ? (Result)commands.Exception : call.Enqueue(commands.Value!);
