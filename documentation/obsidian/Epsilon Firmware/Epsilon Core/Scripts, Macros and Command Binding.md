How EpsilonCore runs C# scripts, how G-code macros and script calls fit into the command queue, how commands are bound to the machine just before they're planned, and how the call stack works. The design decisions are in [[G-code Syntax]] (sections "Binding when queued", "Calling macros and scripts" and "Scripting moves into its own project"). The G-code side is in [[Epsilon G Code Interpreter]].

# Overview
| Concept | What it is | Where |
|---|---|---|
| **Top-level script** | A C# script run from outside the queue: the startup script, code typed in the UI, a `.cs` file sent from the UI. It needn't be registered. | `ScriptRunner.RunAsync` |
| **Registered script** | A script added to a machine by name with `AddScriptCommand`. Only these can be *called*. | `MachineStatePredicted.Scripts` |
| **Script call** | A `RunScriptCommand` in the queue: G-code's `M98 P"ProbeMesh"`, `G28`, a UI button, or another script. | [[RunScriptCommand]] |
| **Macro** | A G-code file called from G-code (`M98 P"purge.gcode"`). It is expanded when the G-code is translated, so it never reaches the queue as a call. | [[GCodeInterpreter]] |
| **Unbound command** | A command whose names and numbers are tied to the machine when it's planned, not when it's made. | [[IUnboundCommand]] |
| **Frame** | One level of the planner's call stack: the program's pending commands, or those of one running script call. | `PlanFrame`, `MachinePlan.Frames` |

# Roslyn and the EpsilonScripting project
Scripts are C# compiled at run time with Roslyn (`Microsoft.CodeAnalysis.CSharp.Scripting` 5.12.0, which supports C# 15, so scripts use the same language as the rest of the host).

**Roslyn lives in EpsilonScripting, not EpsilonCore.** It is a large dependency, and EpsilonCore shouldn't carry a compiler. A future headless host, or the tests, can run scripts without WPF. EpsilonCore only declares what it needs:
- [[IScriptRunner]]: `SupportedScripts` and `Result Run(ScriptCall call)`. Set it as `EpsilonEngine.ScriptRunner` before adding machines.
- [[ICompiledScript]]: a compiled script behind an interface, carried by `AddScriptCommand`.
- [[ScriptDefinition]], [[ScriptParameter]], [[ScriptArguments]], [[ScriptCall]] and [[SupportedScripts]].

There is no reference cycle: EpsilonScripting references EpsilonCore and EpsilonGCodeInterpreter (scripts send G-code), and the interpreter only makes `RunScriptCommand`s.

## ScriptRunner
[[ScriptRunner]] is EpsilonScripting's [[IScriptRunner]]:
- **References and imports.** Scripts can use EpsilonCore, EpsilonGCodeInterpreter, EpsilonScripting, GenericHelpers, UnitsNet and UnitsNetHelpers, plus any assemblies the host adds. `DEFAULT_IMPORTS` lists the namespaces available without `using`, and the host can add more.
- **Compiling.** `Compile(definition)` and `CreateAddScriptCommand(name, code, parameters, path, source)` return a `Result` holding the compile errors with their lines. Compiling takes seconds, so it **never happens on the planner thread**. A script is compiled *before* its `AddScriptCommand` exists, so compile errors show up when the script is registered, not halfway through a print.
- **Caching.** Compiled scripts are cached **by their code**, so registering or calling the same script again doesn't recompile it, and the same code under another name shares the compiled code. `MachineStatePredicted.Scripts` holds only the `ScriptDefinition` (name, code, parameters, path). Roslyn objects stay out of the immutable machine state.
- **Supported scripts** (`Home`, `ProbeMesh`, `ToolChange`) live in `EpsilonCore/Scripts`. They are excluded from EpsilonCore's build (`<Compile Remove="Scripts\**" />`) and embedded as resources. The runner starts compiling them in the background as soon as it's created, and the engine registers them on every machine it adds, before anything else. A machine overrides one by registering its own script under the same name, like Klipper's `homing_override`.

## What a script sees
Roslyn fixes a script's globals type when it compiles, and has no argument passing of its own. So every script, called or top-level, gets the same [[ScriptGlobals]]:

| Global | Meaning |
|---|---|
| `Engine` | The [[EpsilonEngine]]: add machines, enqueue commands, send immediate commands, wait for commands. |
| `Logger` | Where messages for the user go ([[IResultMessageLogger]]). |
| `Args` | The call's arguments, already checked against the script's declared parameters, with defaults filled in: `Args.Get<Length>("Clearance")` returns a `Result`, and `Args.GetOr("Axes", "")` a value. Empty for a top-level run. |
| `Call` | The [[ScriptCall]], or null for a top-level run: the machine's id, its state when the script started (`Call.State`), the script's frame (`Call.Source`), `Call.Enqueue(...)`, `Call.WhenCommandsComplete()` and `Call.Cancellation`. |
| `GCode(text)` | Translates G-code and enqueues it: into the call's frame in a called script, otherwise at the end of the named machine's queue. |
| `RegisterScript(name, code)`, `RegisterScriptFile(path)` | Compiles a script and enqueues the `AddScriptCommand` that registers it, in the same place `GCode` would enqueue. Compile errors are returned with their lines, and nothing is enqueued. `RegisterScriptFile` names the script after its file (`Purge.cs` is `Purge`) unless given a name. Both take an `estimate` (see [[#Estimates]]): a function of the state and arguments, or a constant `Duration`. |
| `RegisterGCodeScript(name, path)` | Translates a G-code file once and registers it as a script (see [[#G-code scripts]]). Syntax errors are returned with their lines. |
| `Runner` | The [[ScriptRunner]] running the script, for `Compile` and `RunAsync`. |

Arguments are never parsed by the script. A `RunScriptCommand` carries values already parsed with their units: the interpreter parses `CLEARANCE=5mm`, and a script or the UI builds them directly. A parameter is a UnitsNet quantity, a number (`double`), a `string` or a flag (`bool`), with a default or marked required.

## Writing a registered script
```csharp
// Registering it (from the startup script): compiles it, then enqueues its AddScriptCommand on the machine.
Result registered = RegisterScriptFile("Purge.cs", machine,
    [new ScriptParameter("Length", typeof(Length), "Filament to push out", Length.FromMillimeters(30))]);
if (registered.IsError)
    return registered;                                      // compile errors, with their lines

// Its code:
ScriptCall call = Call ?? throw new InvalidOperationException("Purge is called with a RunScriptCommand.");
Length length = Args.GetOr("Length", Length.FromMillimeters(30));
Result sent = GCode($"G1 E{length.Millimeters} F300");      // goes into this call's frame
if (sent.IsError)
    return sent;                                            // an error Result fails the script
Result done = await call.WhenCommandsComplete();            // wait until they have run
return done;
```
- **Enqueue through `Call`** (or `GCode`), never through `Engine.EnqueueCommands`. The engine's enqueue puts commands at the end of the program, after the lines following the call.
- `call.State` is real: everything before the call has run, so positions, measured values and probe measurements are known.
- To read results of the script's own commands, `await call.WhenCommandsComplete()`, then read the machine's current state from the engine.
- Tag commands with `call.Source` (or `call.Source.AtLine(n)`) so messages name the script and the call.
- Pass `call.Cancellation` to anything the script waits on.

# Command binding
## Why commands are bound late
A G-code line like `G1 X10` can't become a `MoveCommand` when it's read. The meaning of `10` depends on the unit set (`G20`/`G21`), whether it's a target or a distance depends on `G90`/`G91`, and `X` must be matched to an axis id. All of these are state of the program **at the point where the command runs**, and a script or an earlier line may change them (a line may even add an axis). Giving the translator that state would make it a second, partial planner.

So the interpreter keeps no state, and every command arrives as an [[IUnboundCommand]]:
```csharp
public interface IUnboundCommand
{
    string Description { get; }
    CommandSource? Source { get; }
    Result<IReadOnlyList<ICommand>> Bind(MachineStatePredicted state);
}
```
`Bind` returns an **ordered list**, because one G-code command often becomes several: `M109` is a set temperature and a wait, `G1 … F3000` a feed rate and a move, `G28` a reset of program offsets and a call of `Home`. An empty list means there is nothing to do.

`ICommand` and `IUnboundCommand` are separate types holding different data (ids and UnitsNet quantities, against names and plain numbers). An `ICommand` enqueued directly is wrapped in the internal `BoundCommand` (`command.AsUnbound()`), which binds to itself, so **every command goes down the same path: bind, then plan.** `EpsilonEngine.EnqueueCommand(s)`, `EstimateRunTime`, `RunTimePreview` and `ScriptCall.Enqueue` accept either kind.

## Where binding happens
[[MotionPlanner]]`.Plan(IUnboundCommand)` binds against its `State` (the latest planned state) and then plans each bound command in order. Binding happens there, and not inside a wrapper's `EnqueueCommandSpecific`, because the planner and the I/O thread decide what to do by the command's type (`is MoveCommand`, `is IConditionalCommand`), and a wrapper would hide it.

Consequences:
- The engine and the previews (`RunTimePreview`) plan through the same `MotionPlanner`, so they bind the same way. A preview reports bind errors (a misspelt axis) before the program runs.
- **A command after a barrier is bound only once the barrier has resolved**, so it sees the real state: the position after homing, the measurements after probing, the state a script left.
- **A barrier may only be the last command of a bind.** Nothing after a barrier can be planned until it resolves, so a barrier in the middle would leave the rest of the list planned from a guess. `Plan` makes such a bind an invalid command.
- Binders run on a planner worker, so they must be quick and must not block.
- **Commands planned again after a pause are the bound ones** and aren't bound again. Binders turn anything relative into absolute values (a relative move into a target, `G92` into absolute offsets), so a command bound once means the same thing wherever it ends up running.

## Bind errors
A bind that fails (no such axis, a relative move of an unhomed axis, a missing feed rate, a call of an unregistered script) is an **invalid command where the planner reaches it**: the planner posts `PlanFailedMessage`, `FaultType.CommandInvalid` is latched, the pending commands are discarded and planning stops until the faults are cleared. **The commands before it still run.** The error message names the command's [[CommandSource]], such as "line 12 of `purge.gcode`, called from line 3 of `print.gcode`".

# Macros
`M98 P"purge.gcode"` (a path ending in `.gcode`, `.g` or `.txt`) is a **macro**. It is expanded by [[GCodeInterpreter]] at translation time: the file is read with `GCodeOptions.ReadFile` (a relative path is resolved against the calling file's folder) and its translated lines replace the `M98`. A macro file is input, not machine state, so expanding it keeps the translator stateless. Each of its commands carries a [[CommandSource]] frame for the file, called from the `M98`'s line.

- **Loops are detected**: a macro that calls a file already on its call stack (`CommandSource.Contains`) would expand forever, so it is a translation error.
- **Depth is limited** to `Constants.MAX_SCRIPT_CALL_DEPTH` (16).
- **Macros take no arguments.** Anything that needs arguments or logic is a script.
- A syntax error in a macro fails the whole program before anything runs, like one in the main file.

# G-code scripts
A G-code file can be registered as a script under a name: `RegisterGCodeScript("ToolFree0", "tfree0.gcode")`. Unlike a macro, it is called by name (`M98 P"ToolFree0"`, or a `RunScriptCommand` from another script), so a script such as a tool change can call a hook that may or may not exist, and a machine can replace it.

- **Translated once, at registration**, macros included, into a [[GCodeScript]]: its [[ScriptDefinition]] holds the commands (`GCodeCommands`) and the G-code (`Code`). Syntax errors show up at setup, and nothing reads files during a print. EpsilonCore knows nothing of G-code, so the translation happens in EpsilonScripting and EpsilonCore only stores the commands.
- **No parameters**: G-code has none, which is why per-tool hooks have per-tool names.
- **Called like any script**: the call is a barrier with a frame of its own. When it is reached, the planner puts the commands into the frame and the script returns at once. It needs no runner and no thread.
- **Its call stack is the call's**: the commands were translated with frames from the file and no caller, and each call puts the call under them (`IUnboundCommand.WithCaller`, `CommandSource.CalledFrom`), so a message reads "line 3 of `tfree0.gcode`, called from line 12 of `print.gcode`". The G-code interpreter's commands bind with their current source, so the commands they bind to carry it too. An `ICommand` enqueued directly keeps its source.
- **Bound at the call**, like everything else, against the machine as it is there.

# Tool changes
The supported `ToolChange` script (decided in [[Tools and Detachable Hardware]]) changes to tool `Tool` (−1 for none) through hooks, which are ordinary registered scripts, usually G-code scripts:

| Step | Runs when | Per-tool hook | Generic hook |
|---|---|---|---|
| Free the old tool | a tool is active | `ToolFree0` | `ToolFree` |
| Before the new tool | changing to a tool | `ToolPre1` | `ToolPre` |
| Make the new tool active | always | `SetActiveToolCommand` | |
| After the new tool | changing to a tool | `ToolPost1` | `ToolPost` |

- **Per-tool names first**, then the generic one, which gets the tool as its `Tool` argument if it declares that parameter (a G-code script has none); a missing hook is skipped.
- **Nothing happens** when the tool isn't changing, not even the hooks.
- **Hooks are calls**, so each one's commands run, in its own frame, before the next step and before the line after the tool change.
- **The active tool is read from the call's state** (`MachineStatePredicted.ActiveToolId`), so it is right even after earlier commands changed it.
- **Changing tools moves nothing**: `SetActiveToolCommand` only swaps the `ToolOffset` compensation, so moving to the new tool's position is the hooks' job.

# Estimates
A script can't be dry-run to estimate it, because a C# script is arbitrary code with side effects. So whoever registers a script says how long a call takes: `ScriptDefinition.Estimate`, a `Func<MachineStatePredicted, ScriptArguments, Duration>` (an overload takes a constant `Duration`), given to `AddScriptCommand`, `RegisterScript` or `RegisterScriptFile`. It is stored on the definition, so it survives the rebuild.

- The **run-time preview** ([[RunTimePreview]], `EpsilonEngine.EstimateRunTime`) calls it with the state at the call and the call's arguments (with defaults filled in), through [[RunTimeEstimator]]. The commands after the call are previewed from the state before it.
- A script **without an estimate** counts as zero, with a warning in the preview (`RunTimePreview.Warnings`, or the `warnings` collection given to `EstimateRunTime`). Each warning is given once, and warnings found inside a script's estimate reach the preview that called it.
- A **G-code script's default estimate previews its own commands** against that state. This is safe, because G-code has no side effects. A script that calls itself stops at `MAX_SCRIPT_CALL_DEPTH`, with a warning.
- The **supported scripts** are estimated from the commands they would enqueue: their commands are built by `SupportedScriptCommands` in EpsilonCore (`Home`, `ProbeMesh`, `ToolChange`), which the scripts call and the estimates preview (`EstimateHome`, `EstimateProbeMesh`, `EstimateToolChange`). A tool change is therefore estimated as the sum of its hooks' estimates.
- The **engine's planner doesn't estimate script calls** (`RunTimeEstimator.EstimateScripts` is false there): it plans and estimates the script's own commands when they are enqueued, so counting the call too would count them twice.

# Script calls and the call stack
Any other `M98 P"Name"` is a [[RunScriptCommand]] for that registered script, with the line's other words converted to the script's parameter types. `G28` calls `Home`, and the desktop's Home buttons send `RunScriptCommand("Home")` with `CommandSource.UserInterface`.

## Why a script call needs frames
A script call is a **barrier**: the script must run once everything before it has run, so it can read real positions and measurements, and its commands must run *before* the lines after the call. But an ordinary barrier stops *all* planning until it resolves. If the call only resolved when the script returned, a script that waits for its own commands (to read a probe measurement, say) would wait forever, because its commands would be stuck behind its own call.

So the barrier is tied to a frame of a call stack:
- **The planner's pending commands are a stack of frames** (`MachinePlan.Frames`). The program is the bottom frame, and **planning always takes from the top frame**.
- **Reaching the call.** `RunScriptCommand` needs rest, sends nothing and is a barrier. It goes to the I/O thread like any command and resolves once everything before it has run. When the planner gets `BarrierResolvedMessage` for it, it binds the arguments against the real state, **pushes a new frame** and starts the script.
- **While the script runs**, the commands after the call wait in their frame. The script enqueues into its own frame with `Call.Enqueue` (`CommandsEnqueuedMessage` with the frame's id), and those commands are planned and run at once. A script that calls another script, or sends G-code containing `M98`, pushes another frame on top.
- **When the script returns** (`ScriptReturnedMessage`) and every command in its frame has been planned, **the frame is popped** and the calling frame carries on, planned from the state the script's commands left. A frame whose last command is a script call that hasn't started yet isn't popped, so a script that calls itself as its last act still counts toward the depth limit.
- Commands enqueued through `EpsilonEngine.EnqueueCommands` while frames are open go to the **end of the bottom frame**. `EpsilonEngine.WhenAllCommandsComplete` waits for every frame.
- **Nothing is previewed while a script runs**: what the script will enqueue isn't known, so the run-time preview only runs while the program's frame is the only one.
- Immediate commands are unaffected. They skip every queue and frame.

```
  Frames (top is planned)       Program: G1 X10 / M98 P"ProbeMesh" / G1 Z5 / ...
 ┌────────────────────────┐
 │ ProbeMesh: probe, move,│ ◄── planned and running now
 │ probe, BuildBedMesh    │
 ├────────────────────────┤
 │ Program: G1 Z5, ...    │ ◄── waits until ProbeMesh returns and its frame is planned
 └────────────────────────┘
```

## Why each script runs on its own thread
The planner starts every called C# script on **a new background thread of its own** (a G-code script needs none) (named `Script '<name>'`). Top-level scripts run on their own thread too (`ScriptRunner.RunAsync`, a long-running task). A script can't run on any of the engine's existing threads:
- **Not on the planner.** Planning is cooperative: a worker holds a machine for a 10 ms chunk and the scheduler serves every machine. A script may block for minutes (waiting for its commands, a heater or a probe) and may take seconds to compile. On a worker, that would stall planning for that machine, and since the script's own frame must keep being planned while it waits, `WhenCommandsComplete` would **deadlock**.
- **Not on the I/O thread.** It runs at the highest priority, must answer boards and meet recovery deadlines, and resolves the very commands the script waits for, so blocking it would deadlock too. `SendImmediate` must never be called on it.
- **Not on the UI thread.** It would freeze the UI, and a script blocked in `SendImmediate` while a trigger effect needs the UI thread would deadlock. This is also why the desktop's `MachineAdded` handler creates the machine's tab with `Dispatcher.Invoke`, and why trigger effects use `BeginInvoke`.
- **Not on the caller's thread.** For a call in a G-code file there is no caller: the call is reached by the planner.
- **One thread per call**, because a script that enqueues another script's call may keep running past it, or block waiting for it. `MAX_SCRIPT_CALL_DEPTH` bounds how many script threads a machine can have.

[[IScriptRunner]]`.Run` is synchronous. The engine owns the thread, catches whatever the script throws and posts its result to the planner. EpsilonScripting only compiles and runs.

## Errors and cancellation
| What happens | Result |
|---|---|
| The script doesn't compile | `CreateAddScriptCommand`/`Compile` return the errors with their lines, so the script is never registered. For a top-level run, `RunAsync`'s result holds them. |
| The called script isn't registered, its arguments don't fit its parameters (unknown, missing, wrong type or unit), the call is deeper than `MAX_SCRIPT_CALL_DEPTH`, or the engine has no runner (for a C# script) | `FaultType.ScriptFailed` when the call is reached. Planning stops, and the commands before the call still run. |
| The script throws, or returns a `Result` that is an error | The frame is marked failed. **What the script enqueued before failing still runs.** When its frame is popped, planning stops with `FaultType.ScriptFailed`, naming the script and its call. |
| A bound command in the script's frame is invalid | `FaultType.CommandInvalid`, like any invalid command. |
| A fault, an emergency stop or a failed plan | **Every script is cancelled.** Their frames and pending commands are discarded, leaving only the program's frame, and each frame's `CancellationToken` is cancelled. A cancelled script's later `Enqueue` and `WhenCommandsComplete` calls are refused, and its result is ignored. |
| A pause | Scripts are **not** cancelled. Their frames stay, the discarded commands are planned again on resume, and waits for their commands (`WhenCommandsComplete`, like `WhenAllCommandsComplete`) fail with an error the script can handle. |

`ScriptFailed`, like `CommandInvalid`, stops the queue until `ClearFaults`. Because a script runs on its own thread, a script that ignores its cancellation token keeps running until it returns, but it can no longer enqueue anything.

# Key types
| Type | Project | Role |
|---|---|---|
| [[IUnboundCommand]] | EpsilonCore | A command bound to the machine when planned. |
| `BoundCommand` | EpsilonCore (internal) | Wraps an `ICommand` as an unbound command that binds to itself. |
| `UnboundCommand` | EpsilonGCodeInterpreter (internal) | A G-code command: its text, source and binder. |
| [[MotionPlanner]] | EpsilonCore | `Plan(IUnboundCommand)` binds, then plans. |
| [[RunScriptCommand]], `AddScriptCommand` | EpsilonCore | Calls and registers scripts. |
| [[ScriptDefinition]], [[GCodeScript]] | EpsilonCore | What a machine keeps of a script, with its estimate; a G-code script's translated commands. |
| `SupportedScriptCommands` | EpsilonCore | The commands the supported scripts enqueue, shared with their estimates. |
| [[RunTimeEstimator]], [[RunTimePreview]] | EpsilonCore | Estimate script calls with their scripts' estimates, and collect warnings. |
| `PlanFrame`, `MachinePlan.Frames` | EpsilonCore (internal) | The planner's call stack. |
| [[Planner]] | EpsilonCore (internal) | `StartScript`, `PopReturnedFrames`, `CancelScripts`. |
| [[ScriptCall]] | EpsilonCore | What a called script is given. |
| [[CommandSource]] | EpsilonCore | Where a command came from, with the whole call stack, for messages, loop checks and the depth limit. |
| [[ScriptRunner]], [[ScriptGlobals]], `CompiledScript` | EpsilonScripting | Roslyn: compiling, caching and running. |

Tests: `ScriptArgumentsTests`, `SupportedScriptTests` (including registering G-code scripts and estimates), `ScriptEstimateTests` (estimates in the preview, G-code scripts' call stacks), `ScriptCallTests` (frames, failures, cancellation, G-code script calls) and `CommandSourceTests`. `Scripting/ScriptHarness` runs scripts without an engine, and `DelegateScriptRunner` gives engine tests scripts written as C# functions.
