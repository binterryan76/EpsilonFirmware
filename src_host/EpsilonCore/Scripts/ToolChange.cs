// Supported script "ToolChange": changes to tool Tool (a tool number, or -1 for none), as G-code's T does. If the tool
// isn't changing it does nothing, not even its hooks. Otherwise it calls, in order: the free hook of the old tool, the
// pre hook of the new one, then makes the new tool active (SetActiveToolCommand, which puts in its offset and moves
// nothing), then calls the post hook of the new one. To no tool, only the free hook runs before the tool is put away.
//
// Each hook is a registered script: the per-tool one (ToolFree0, ToolPre1, ToolPost1) if there is one, otherwise the
// generic one (ToolFree, ToolPre, ToolPost, given the tool as its Tool argument if it declares one), otherwise none.
// Register a G-code hook with RegisterGCodeScript("ToolFree0", "tfree0.gcode"). Hooks deactivate and reactivate the
// tool's entities themselves if the tool is unplugged; changing tools doesn't.
//
// Register your own ToolChange to replace this one. The commands are built by SupportedScriptCommands.ToolChange,
// which the script's estimate (the sum of its hooks' estimates) previews too.
using EpsilonCore.Commands;
using EpsilonCore.Scripting;
using GenericHelpers;

ScriptCall call = Call ?? throw new InvalidOperationException("ToolChange is called with a RunScriptCommand.");
Result<IReadOnlyList<ICommand>> commands = SupportedScriptCommands.ToolChange(call.State, Args, call.Source);
return commands.IsError ? (Result)commands.Exception : call.Enqueue(commands.Value!);
