Decided 2026-12-23 in a design discussion about the G-code translator: which parts of G-code syntax Epsilon Firmware accepts, how named words make it easier to read, and how each block becomes commands.

This note records the decisions and their reasons. The syntax and the interpreter as built are documented for readers in [[Epsilon G Code Interpreter]] and [[Scripts, Macros and Command Binding]].

# Summary
**Original questions:** what are the actual rules of G-code syntax? Is there at most one block per line? Which special characters are there? How can named words (`MOVE X10 SPEED=10` for `G1 X10 F10`) be added for people new to machine code?

**Background:** there is no single G-code standard. RS-274D / ISO 6983 defines the word structure, NIST RS274/NGC (LinuxCNC) is the most rigorous written specification (several commands per block, variables, expressions, subroutines), and printer firmware (Marlin, RepRapFirmware, Klipper) uses simplified dialects with one command per line plus its own extensions (RepRapFirmware's quoted strings, `:` lists and `{}` expressions; Klipper's extended commands `NAME PARAM=value`). In every dialect a line is a block.

**Conclusion:** a small dialect: classic words (`G1 X10`), named words (`MOVE X10 SPEED=10mm/s`), optional `=` separators, units on values, quoted strings, `;` comments and line numbers. Anything that needs variables, expressions or control flow is written as a C# script instead. A schema file lists the commands, their aliases and their parameters, and the parser resolves each group of letters by looking it up. The translator keeps no state: each block becomes one or more commands, and G-code's modal state (absolute/relative positioning and so on) is set by commands on the [[MachineStatePredicted]].

# Decisions

## Supported and rejected syntax
| Syntax | Decision | Reason |
|---|---|---|
| `;` comment to the end of the line | Supported | What slicers write. |
| `( … )` inline comment | Rejected | `;` is enough. |
| `%` program start/end | Rejected | A paper tape marker. |
| `/` block delete at the start of a line | Rejected | Optional lines are written as a script instead. |
| `N50` line number | Supported | Also `LINE=50`; see Line numbers below. |
| `*` checksum | Rejected | The [[Communication Protocol]] already checks every frame with a CRC, and the host parses G-code, not the board. |
| `:` lists (`M584 X0:1`) | Rejected | Until a need is found. `:` is not a separator either. |
| `"…"` quoted strings | Supported | With `\` as the escape character. |
| `{}` expressions, `#` variables, `O` words, RepRapFirmware meta-commands | Rejected | That is what C# scripting is for. |
| Grbl's `$ ? ~ !` system and real-time commands | Rejected | Immediate commands and scripts cover them. |
| Several commands on one line (`G90 G1 X10`) | Supported | Resolved by lookup; see Resolving letter groups below. |
| Exponents in numbers (`1e5`) | Rejected | `e` would read as an E word. |

## Its own project
- The G-code interpreter is its own project in the solution (EpsilonGCodeInterpreter), because it will have many classes used only for parsing (tokens, the schema model, the binders), and those stay `internal` instead of being visible to the rest of the firmware.
- Its public entry point is a static `GCodeInterpreter` class, which takes G-code and converts it into commands EpsilonCore understands.
- The interpreter references EpsilonCore; EpsilonCore doesn't know about the interpreter. Code that runs G-code (the desktop UI, scripts) references both.

## Words
- A **word** is a name, then an optional `=`, then an optional value: `X10`, `X=10`, `X = 10`, `SPEED=10`, `G28 X`. Whitespace is allowed around `=` but nowhere else inside a word: `X 10` is the name `X` without a value, then a number without a name, which is an error.
- **Names** are letters and `_` only, starting with a letter. A name with digits can't be told apart from a name followed by a value (`TEMP2`).
- **Classic command names include their number:** `G1`, `M104`, `G38.2`. Leading zeros don't matter (`G01` is `G1`); decimals do (`G38.2` is not `G38`).
- **Named words must be separated by whitespace.** Classic words may still be glued (`G1X10Y20`): each group of consecutive letters is one name, and the number after it is its value. So `MOVEX10` is the name `MOVEX` with the value 10, not `MOVE X10`.
- **Case:** names are case-insensitive (`move` is `MOVE`). Text inside quotes keeps its case, and units are case-sensitive (see Units below).

## Values
- **Numbers:** an optional sign and an optional decimal point (`10`, `-1.5`, `+2`, `.5`, `-.5`), with no exponent.
- **Strings:** in double quotes, with `\` as the escape character: `\"` is a quote, `\\` a backslash, `\n` a new line and `\t` a tab. `\` followed by anything else is an "unrecognized escape sequence" error. A `;` inside quotes is part of the string, not a comment.
- **Rest of the line:** a command can be marked in the schema to take everything after its name as one string, unquoted, as slicers write `M117 Printing layer 5`. A `;` ends the string and starts a comment, as in other G-code dialects.
- **Value mode:** each parameter is `VALUE_REQUIRED`, `VALUE_DISALLOWED` or `VALUE_OPTIONAL` in the schema. `G28 X` uses an optional value, `M84 E` a disallowed one.

## Units
- A parameter with a unit type in the schema (speed, length, duration, temperature, …) can be followed by a unit, glued or after whitespace: `SPEED=10mm/s` and `SPEED=10 mm/s` are the same.
- A unit runs to the next whitespace, `;` or the end of the line, so it can hold `/` and `°` (`mm/s`, `°C`).
- **Units are case-sensitive, because UnitsNet's are.** `mm` is a millimetre and `Mm` a megametre; `ms` is a millisecond and `Ms` a megasecond. ⚠️ **This is important for safety:** someone who doesn't know it could write `X10 Mm` and ask for a move a billion times longer than they meant, which could crash the machine. It must be stated prominently in the user documentation, and the parser refuses such units rather than accepting them (see the next point).
- **Only a narrow list of units is accepted**, not every unit UnitsNet can parse: for lengths, say, `µm`, `mm`, `cm`, `m`, `in` and `ft`; for speeds those per `s` and per `min`; and so on. An exotic unit that's probably a typo in case, such as `Mm`, is an error naming the line instead of a megametre. The list is in the schema, for each unit type.
- A value without a unit is in the default unit of the machine's current unit set, which `G21` (metric, the default) and `G20` (imperial) choose. Each parameter's default unit comes from the schema for each unit set, because parameters of the same quantity can differ: `F` is in mm/min (in/min under `G20`), as G-code means, while `SPEED` can be in mm/s. Axis positions without a unit use the unit set's unit for the axis's type: `Length` for a linear axis, `Angle` for a rotational one.
- An explicit unit always wins over the unit set: `X1 in` is an inch under `G21` too.
- Because the translator keeps no state, it doesn't know the unit set: a value without a unit stays a plain number with a reference to its parameter, and the command converts it with the unit set of the [[MachineStatePredicted]] it is queued on.
- In `MOVE X10 SPEED=10 mm/s Y20 in MY_CUSTOM_AXIS_NAME=30`, X is 10 in the default length unit, `mm/s` is SPEED's unit because `mm/s` isn't a parameter of `MOVE`, and Y is 20 inches.

## Units that are also parameter names
A token such as `s` or `m` may be both a unit of the previous parameter and a parameter name of the command (`TIME=5 s` on a command with an `S` parameter).
- If it's only one of the two, it is that one.
- If it's both, it is truly ambiguous. Every such clash must be identified in the schema, and a test enforces it: for each command, it compares the units of its parameters' unit types with its parameter names and aliases, and fails on any clash the schema doesn't identify. Both lists are finite (the schema's unit list and each command's parameters), so this can be checked ahead of time.
- Commands whose axes are bound later (`MOVE MY_CUSTOM_AXIS_NAME=30`) can't be checked ahead of time, because the axis names come from the machine. For those the check happens when the axes are bound: a token that is a unit of the previous parameter and also an axis of the machine is an error naming the line.
- **A clash is an error**, with no special recovery: these should be very rare in practice. An identified clash found while parsing fails the translation at that line; one found when axes are bound fails that command like any invalid command (`CommandInvalid`), and nothing after it is processed.
- Fewer tokens clash than it seems, because units are case-sensitive while names aren't: `S` is never a unit (a second is `s`), and a token without a value can't be a parameter whose value mode is `VALUE_REQUIRED`.

## Resolving letter groups
The parser reads a line from left to right. For each group of letters (with the value glued to it or after `=`), it tries these in order, within the command being read:
1. **A parameter** of the command (by name or alias), or **a unit** of the previous parameter (if that parameter has a unit type, a value and no unit yet, and the token is one of its units). If it's only one of the two, it's that one; if both, see Units that are also parameter names above. If the value doesn't fit the parameter's value mode, that's an error.
2. **A command** (by name or alias, with a classic command's number: `G` with the value 1 is `G1`). The command being read ends and the new one begins.
3. **Several single-letter parameters**, if the group has no value and each of its letters is a parameter of the command that accepts no value: `G28 XY` homes X and Y, unless `XY` is itself a parameter of `G28` (step 1).
4. Otherwise, an **error**: no parameter or command has that name.

A line may start only with a command (step 2), a line number, or a `;` comment, or be empty (or only whitespace).

Example: in `G90 G1 X10`, after `G90` the group `G` with the value 1 isn't a parameter of `G90`, and `G90` has no parameter with a unit type, so it isn't a unit either (step 1); `G1` is a command (step 2), so `G90` ends and `G1` begins. Then `X10` is a parameter of `G1`.

## Line numbers
- `N50` and `LINE=50` set the number of the line, carried by every command made from it (the `LineNumber` of its `ICommand.Source`).
- A line number must come at the start of the line, if there is one.
- If a line has a `LINE` word, it is the line number, because it's more explicit, and an `N` word on the same line is looked up as an ordinary parameter, which is an error unless the command has one.

## The schema
- One JSON file lists:
  - each supported command, with its aliases (`G1`, `MOVE`), whether it takes the rest of the line as a string, and whether it takes axes;
  - each command's parameters, with their aliases (`F`, `SPEED`), unit type, default unit in each unit set and value mode;
  - the accepted units of each unit type;
  - the clashes between units and parameter names (see Units that are also parameter names).
- It lives in the EpsilonGCodeInterpreter project, with a JSON Schema file describing its format, so editors validate and autocomplete it.
- It allows comments (and trailing commas): `System.Text.Json` reads it with `JsonCommentHandling.Skip`.
- Tests check it: that it loads and matches its JSON Schema, that every schema command has the code that builds its commands and every piece of that code has a schema command (as `CommandEncodingTests` covers every command type), and that every unit/parameter clash is identified.

## Translation keeps no state
- The translator turns each block into a list of commands, and one block may become several commands. It doesn't remember anything from earlier lines.
- G-code's modal state is set by commands that change the [[MachineStatePredicted]], and the commands that depend on it read it when they are queued:
  - a command that sets the absolute positioning flag (`G90`/`G91`);
  - a command that sets the unit set (`G21` metric, `G20` imperial);
  - `SetFeedrateCommand`: `G1 X10 F3000` becomes a `SetFeedrateCommand` followed by a `MoveCommand`, and a move without `F` uses the last feed rate, as G-code means.
- **Axis names are bound when queued.** `MY_CUSTOM_AXIS_NAME=30` and `G28 XY` depend on the machine's axes, so not every parameter name is known ahead of time. Giving the translator the machine's axis names would break statelessness, because a command that adds an axis halfway through a program (say `DEFINE_NEW_AXIS`) changes which names are valid on later lines. So for a command that takes axes, a group that isn't one of its known parameters, a unit or a command (steps 1 and 2) becomes an **unbound axis word**: its name, its value, and its unit if any (accepted if it's a unit of any axis quantity, `Length` or `Angle`). It is bound against the [[MachineStatePredicted]] the command is queued on: an axis by that name, otherwise (with no value) one axis per letter, as `G28 XY`, otherwise an error naming the line ("no parameter or axis SPED"). An axis added on an earlier line then works on later lines, because it's in that state.
  - The cost: a typo in a command that takes axes is found when the command is queued, not when the program is parsed. Previewing a program (`EpsilonEngine.EstimateRunTime`) queues it on a predicted state, so it still reports them all before the program runs.
  - Axis names need the same letters-and-`_` rule, checked when an axis is added.
  - **No axis may be named after a parameter alias of a movement command** (`SPEED`, `F`, …): step 1 would always read it as the parameter, so the axis could never be moved from G-code. The same goes for names a line reads as something else: `G`, `M` and `T` with a number are commands, and `N` and `LINE` are line numbers. EpsilonCore doesn't know the schema, so it can't refuse such an axis when it's added; the interpreter refuses it when it binds a command that takes axes, with an error naming the axis and the alias.
- **Numbers without units stay plain numbers until queued**, and are converted with the unit set of the state the command is queued on.

## Binding when queued
The existing commands stay as they are: typed (UnitsNet quantities, axes by id), with no unit-less or axis-name variants. The interpreter's output is bound to the machine in one step in front of them.

### UnboundCommand
- EpsilonCore exposes an interface `IUnboundCommand`: a `Description`, a `Source` (`CommandSource`) and `Result<IReadOnlyList<ICommand>> Bind(MachineStatePredicted state)`, which returns an **ordered list** of commands (see below). It knows nothing about G-code: it is "a command whose names and numbers are bound to the machine's axes, entities and units when it is queued". Its documentation says that it is implemented by EpsilonGCodeInterpreter (and inside EpsilonCore only by the wrapper below).
- The name: "deferred" didn't say what is deferred, and "resolve" already means something else here (a command **resolves** when it finishes on the boards: `CommandResolvedEvent`, `IConditionalCommand.Resolve`, "unresolved commands" in [[MachineIo]]), so `UnresolvedCommand` would read as "a command that hasn't finished". `UnboundCommand` and `Bind` were chosen over `CommandTemplate`, `StateDependentCommand`, `LateBoundCommand` and `CommandRequest`.
- The interpreter's implementation is one `internal` record, `UnboundCommand`: a description, a line number and a binder function. Each schema command's code is just its binder, which is also what the schema test pairs with the schema. A binder looks up axis names, converts numbers with the state's unit set, reads the positioning flags and the feed rate, and calls the existing factory (such as `MoveCommand.New` with axis ids, `Length`s and `absoluteMove`).
- **Binding returns an ordered list**, because common G-code commands expand into several commands, some depending on the machine: `M109` is a set temperature and a wait, `M190 S60` the same for the bed, and `G1 … F3000` a feed rate and a move. A direct command binds to a list of one. An empty list is allowed (a command with nothing to do).
- Every command the interpreter makes is unbound, so every G-code command has the same life cycle: parsed, bound when queued, then planned. Few could skip binding anyway: any with a number depends on the unit set, and any that names an entity depends on the machine (`T0` is a temperature controller, `P0` a fan, axes as above). Commands like `G90` and `G21` bind to their command at once.
- The modal state on [[MachineStatePredicted]] is named for what it is, not for G-code (say a `ProgramModes` record: the unit set, absolute positioning for axes and for extruders, the feed rate), with a command to set each.

### Commands and unbound commands are separate types
- An `ICommand` and an `IUnboundCommand` hold different data (ids and UnitsNet quantities against names and plain numbers), so they are two separate types: `ICommand` doesn't extend `IUnboundCommand`, and no command contains an unbound command.
- **EpsilonCore wraps each `ICommand` in an `IUnboundCommand` that binds to itself** (an `internal` wrapper), so every command that comes in goes down the same path: bind, then plan.
- `EpsilonEngine.EnqueueCommand`, `EnqueueCommands` and `EstimateRunTime` have overloads for `ICommand`s (which wrap them) and for `IUnboundCommand`s. `MachinePlan.Pending` holds `IUnboundCommand`s.
- [[MotionPlanner]]`.Plan` binds each command against `State` before anything else, and plans the commands it returns, in order. A failed bind is an invalid command, like a failed `EnqueueCommandSpecific`. Binding has to happen there, not inside a wrapper's `EnqueueCommandSpecific`, because the planner and the I/O thread decide what to do by the command's type (`is MoveCommand`, `is IConditionalCommand`), which a wrapper would hide. `Planner` tests the bound command's type for barriers (`queuedCommand.Command`), not the pending one's.
- Because the engine and the previews (`RunTimePreview`) both plan through `MotionPlanner`, both bind the same way. A command after a barrier (such as homing) is bound only once the barrier has resolved, so it sees the real state.
- **Rejected:**
  - every command type with two kinds of constructor, one taking everything it needs and one taking incomplete information (axis names, plain numbers) evaluated when bound: each type would carry both forms, with fields that are only valid in one, it would move G-code knowledge (each parameter's default unit in each unit set) into EpsilonCore, and it would repeat across every command type;
  - `ICommand` extending `IUnboundCommand` with a default `Bind(state) => this`: it avoids the wrapper, but makes a command a kind of unbound command although their contents differ;
  - a command containing an `IUnboundCommand`.

## Immediate and queueable versions
Every immediate command except resume and clear faults gets a queueable version, so that a C# script can conditionally send G-code files containing any of them (an emergency stop, a pause, a status query, …). The two versions are separate commands, because their implementations differ:
- an immediate one is an `IImmediateCommand`, sent with `EpsilonEngine.SendImmediateAsync`, handled on the I/O thread at once, with an immediate protocol message (codes 128 to 191);
- a queueable one is an `ICommand`, planned in order and run when the program gets there, with queued protocol messages (codes 1 to 127) or a host-side equivalent; a change it makes is predicted in [[MachineStatePredicted]] where later commands are planned with it (a queued speed factor changes how the moves after it are solved), whereas live adjustments are mutable `Machine.LiveAdjustments`, never reverted.

They are named `<Name>ImmediateCommand` and `<Name>QueueableCommand`, so the existing commands are renamed:

| Immediate (renamed from) | Queueable | G-code |
|---|---|---|
| `EmergencyStopImmediateCommand` (`EmergencyStopCommand`) | `EmergencyStopQueueableCommand` | `M112` |
| `PauseImmediateCommand` (`PauseCommand`) | `PauseQueueableCommand` | `M25`, `M600`, `M601` |
| `ResumeImmediateCommand` (`ResumeCommand`) | None | `M24` |
| `ClearFaultsImmediateCommand` (`ClearFaultsCommand`) | None | `M999` |
| `StatusQueryImmediateCommand` (`StatusQueryCommand`) | `StatusQueryQueueableCommand` | `M105`, `M114`, `M119` |
| `WatchPinImmediateCommand` (`WatchPinCommand`) | `WatchPinQueueableCommand` | — |
| `SetSpeedFactorImmediateCommand` (`SetSpeedFactorCommand`) | `SetSpeedFactorQueueableCommand` | `M220` |
| `SetPinOutputImmediateCommand` (`SetPinOutputCommand`) | `SetPinOutputQueueableCommand` | `M106`, `M107` |
| `BabystepImmediateCommand` (`BabystepCommand`) | `BabystepQueueableCommand` | `M290` |
| `SetTemperatureOffsetImmediateCommand` (`SetTemperatureOffsetCommand`) | `SetTemperatureOffsetQueueableCommand` | — |

- The interpreter only makes queueable commands. UI buttons and the terminal send immediate ones.
- **Resume and clear faults have no queueable version**, because one could never do anything: a paused machine doesn't run queued commands, so a queued resume behind a pause never runs; and a fault discards every unresolved command and stops the queue, so a queued clear is discarded, or, queued afterwards, waits until the faults are cleared some other way. Whenever either ran, the machine would already be running with no faults. So `M24` and `M999` in G-code are an **unnecessary command warning** (with the line number) and are skipped.
- **The queueable emergency stop** sends an emergency stop once everything before it has run. It is a queued message on each board (a queued code, 1 to 127), so the boards stop at the same scheduled time as the rest of the queue (one shared `AtClock` start across boards), and then behave as after an immediate emergency stop: the machine is `EmergencyStopped`.
- This replaces the earlier decision that an emergency stop in G-code is an error and a status query is skipped with a warning.

## Supported G-code commands
- **Only G-code that slicers write is supported.** G-code and unbound commands exist only to support existing slicers; a new slicer could write a C# script that makes the part, which is the ideal. Machine configuration and special behaviour (triggers, mesh probing, …) are scripts.
- **Numbering follows RepRapFirmware**, because many of its configuration possibilities are wanted. Setup done from scripts may still use named commands whose parameters come from the RepRapFirmware configuration command they correspond to.
- **Commands are minimal; combinations are macros or scripts.** An `ICommand` is the smallest piece needed for a behaviour. Anything that combines them is a macro (a G-code file) or a script, and sample ones are provided (bed leveling: a series of probe measurements and moves, with some maths about the Z motors' positions relative to the bed, is a script). Setting only the motor current (`M906`) could read the motor's current definition and set it up again with a different current.
- A G-code file may call another G-code file or a C# script with `M98` (see Calling macros and scripts).
- **Warnings:** a command that can never do anything in a file is an **unnecessary command** warning; a command that is recognized but whose feature doesn't exist yet is an **unsupported command** warning. Both are skipped, with the line number.

**Supported first:**

| G-code | Meaning | Becomes |
|---|---|---|
| `G0` | Rapid linear move | A move with a very large feed rate, for that move only (not latching), so the planner's actuator limits make it the fastest the involved actuators allow |
| `G1` | Linear move | A move (after a `SetFeedrateCommand` if it has `F`) |
| `G4` | Dwell | A dwell |
| `G20` / `G21` | Units: inches / mm | Sets the unit set |
| `G28` | Home | Homing |
| `G90` / `G91` | Absolute / relative positioning | Sets the positioning flag |
| `G92` | Set axis positions | Sets the program offset transform (see Coordinate transforms) |
| `M2` | Program end | An alias of waiting for the queued commands to finish |
| `M17` / `M18` | Enable / disable motors | Their own commands (motors aren't I/O devices: see [[IO Devices]]); disabling unhomes the axes |
| `M84` | Disable motors | An alias of `M18` |
| `M82` / `M83` | Absolute / relative extrusion | Sets the extruders' positioning flag |
| `M104` | Set extruder temperature | `SetTargetTempCommand` |
| `M106` / `M107` | Fan on / off | A generic pin output command on a fan ([[IO Devices]]) |
| `M108` | Cancel heating | **Unnecessary command** warning in a file; no queueable version |
| `M109` | Set extruder temperature and wait | `SetTargetTempCommand`, then `WaitForTempCommand` |
| `M112` | Emergency stop | `EmergencyStopQueueableCommand` |
| `M116` | Wait for temperatures | `WaitForTempCommand` |
| `M140` / `M141` | Set bed / chamber temperature | `SetTargetTempCommand` on the heater of that kind (`HeaterKind.Bed`, `HeaterKind.Chamber`) |
| `M190` / `M191` | Set the bed / chamber temperature and wait | `SetTargetTempCommand`, then `WaitForTempCommand`, on the heater of that kind |
| `M204` | Acceleration | Sets the print and travel acceleration limits (see Acceleration) |
| `M220` | Speed factor | `SetSpeedFactorQueueableCommand` |
| `M221` | Extrusion factor | Recognized; **unsupported command** warning until the feature exists |
| `M226` | Pause at this point | `PauseQueueableCommand` |
| `M290` | Babystep | `BabystepQueueableCommand` |
| `M400` | Wait for the moves to finish | A command that needs rest and takes no time |

- **One extruder for now:** `M104`, `M109` and `M116` assume a single extruder with its heater; any other machine is an error until tools (`T`) are supported. Likewise `M140`/`M190` and `M141`/`M191` use the one heater of their kind, and several are an error.
- **Extrusion mode:** `M82`/`M83` set a separate positioning flag for extruder axes, next to the axes' flag that `G90`/`G91` set.

**Not supported:** `M42` (set a GPIO pin): no slicer writes it. Other outputs are set with named commands instead, such as `SET_RELAY_HIGH` or `BUZZER_ON`.

**Later:** `T` (change tool), `G2` / `G3` (arcs), `G54` (work offset), `M3` / `M4` / `M5` (spindle clockwise, counterclockwise, off), `M92` (steps per unit), `M201` (maximum acceleration), `M203` (maximum feed rate), `M572` (pressure advance), `M117` (display message).

**Perhaps, or only from scripts** (rare in G-code files): `M917` (standstill current reduction), `M970` (phase stepping), `M906` (motor currents), `M593` (input shaping), `M303` (heater tuning), firmware updates, restarting the machine (`M999` in RepRapFirmware), saving on power loss, stall detection, network setup, axis skew compensation, backlash compensation, bed leveling commands, and the setup commands.

## Coordinate transforms
- `G92` (set axis positions), `G54` (work offsets) and, later, axis skew correction are coordinate transforms in the chain that already runs before inverse kinematics and, inverted, after forward kinematics (`CompositeKinematicSystem.Compensations`), so moves, homing, probing and stepper positions all go through them.
- `G92` can't simply overwrite an axis position: on a SCARA the axes are computed from the joints, so it shifts the frame instead. Its binder reads the current position and offset from the state and sets the offset that makes the current position read as the given values. `G92 E0` is the same on the extruder axis.
- **Each transform is stored separately and combined when applied** (program offsets, then skew, then the bed mesh), so changing one doesn't mean recomputing the others. The offsets and skew are affine; the mesh isn't.

## Acceleration
- Slicers set the acceleration with `M204` and rely on the firmware to pick a limit by the kind of move: RepRapFirmware's `P` is for moves that extrude, `T` for travel moves, and PrusaSlicer and OrcaSlicer also write `S` for both.
- **Chosen (option A):** `M204` sets the two limits as modal state, like the feed rate. The move's binder knows whether the move extrudes and copies the limit that applies into the move command, which takes an acceleration limit of its own (capped by the machine's limits).
- **Rejected (option B):** a set acceleration command, the move, and another set acceleration command: three commands per move, and the limits still have to be stored somewhere.

## Calling macros and scripts
- `M98` calls a macro or a script: `M98 P"macro.gcode"` (a path ending in `.gcode`, `.g` or `.txt`) is a macro file; anything else is the name of a registered script (`M98 P"ProbeMesh"`, see Registering scripts below), with its arguments as further parameters.
- **A macro is expanded at translation time:** its file is input, not machine state, so the interpreter reads and translates it in place and stays stateless.
- **A script is a barrier until it returns:** nothing after the call is planned until the script has finished, so the commands it enqueues come before the lines after the call.
- **A script call is a `RunScriptCommand`** (the script's registered name, its arguments and the caller's source), so `M98 P"script.cs"` translates to an ordinary command, and scripts and triggers can queue a script call the same way. It is the barrier in the queue: reaching it pushes a frame and starts the script (see below), and it resolves when the script returns. It is resolved by the host, not by a board, and sends no messages.
- **Loops in macros are detected with a call stack.** The interpreter keeps a stack of the macro files being expanded; an `M98` that calls a file already on the stack would expand forever, so it is an error.
- **Scripts get a maximum call depth instead.** A script that calls itself (directly or through macros) isn't necessarily infinite, because scripts have conditional logic, and there is no reliable way to detect an infinite loop inside a script. Scripts also have a call stack, and calls deeper than a maximum depth are an error. Scripts must still be written with care.
- **Every command carries its source.** A `CommandSource` record replaces `ICommand.LineNumber`: where the command came from (a file's path, a script, the UI, the terminal), its line number in that file, and the source of the call that led there (null at the top), so it holds the whole call stack. Errors then read "line 12 of `purge.gcode`, called from line 3 of `print.gcode`", and the chain is the same call stack the loop check and the depth limit use.

### Barriers tied to the call stack
A script call can't be an ordinary barrier: a barrier stops all planning after it until it resolves, and if it only resolved when the script returned, a script that waits for its own commands (to read a probe measurement, say) would wait forever. So the barrier is tied to its frame of the call stack:
- **Pending commands are a stack of frames**, not one queue. The program is the bottom frame. Planning takes commands from the top frame.
- **Reaching a script call** (once everything before it has run, like any barrier, so the script can read measured values) pushes a new frame and starts the script. The barrier blocks only the frame that made the call: the lines after the `M98` wait in their frame, while the script's frame is planned and runs.
- **The script enqueues into its own frame**, through a handle it is given (a script context), not through the engine's global enqueue, so its commands land at the call and not after the rest of the program. A script it calls, or a macro it sends, pushes another frame on top.
- **When the script returns** and its frame's commands have been planned, the frame is popped and the calling frame carries on, planned from the state the script's commands left.
- Commands enqueued through the global `EpsilonEngine.EnqueueCommand` while frames are open go to the end of the bottom frame.
- Immediate commands are unaffected: they skip every queue and frame and run at once, as they do now.
- **The script runs on its own thread**, never on the planner, I/O or UI thread. Being a barrier only holds back the calling frame; the script's own frame has to keep being planned and run while the script runs, and a script may block (`SendImmediate`, waiting for its commands to complete, waiting for a probe result). On the planner or I/O thread that would wait forever; on the thread that reached the call there is none to use, since a call in a G-code file is reached by the planner. A script that queues another script's call can also keep running past it, so each running script needs a thread of its own; the maximum call depth bounds how many there are. This also moves scripts off the UI thread, where they run today.
- **A fault or emergency stop cancels every script.** Each script's context carries a cancellation token; a fault or emergency stop cancels all of them, discards every script frame and goes back to the bottom frame only. A cancelled script's later enqueues are refused.

## Scripting moves into its own project
- Roslyn (`Microsoft.CodeAnalysis.CSharp.Scripting`) was referenced only by EpsilonDesktop, which ran scripts in `MainViewModel`. Scripting is a core feature of the firmware, and `M98` has to run scripts, so it moves out of EpsilonDesktop into its own project, **EpsilonScripting**, rather than EpsilonCore, so EpsilonCore doesn't carry a compiler.
- **What goes in it:** the script globals (moved from EpsilonDesktop's `ScriptGlobals`), the runner (compile options, references and imports, caching compiled scripts, running each on its own thread), the script context (the frame handle scripts enqueue through, the call depth, cancellation), and mapping compile and run errors to a `CommandSource`. Not much code, but it keeps Roslyn's large dependency out of EpsilonCore, and any host (EpsilonDesktop, a future headless host) can run scripts without WPF.
- **No reference cycle:** EpsilonCore declares the interface for running a script (`IScriptRunner`, given to the engine), and `RunScriptCommand` uses it. EpsilonScripting implements it and references the interpreter (scripts send G-code); the interpreter only makes `RunScriptCommand`s and never references EpsilonScripting.
- **Supported scripts** (homing and bed mesh probing, formerly `EpsilonCore/Commands/Macros`) live in `EpsilonCore/Scripts`, excluded from EpsilonCore's build (`<Compile Remove="Scripts\**" />`) and embedded as resources so they ship with the library; EpsilonScripting compiles them on startup. The desktop's Home buttons send a `RunScriptCommand`.
- Roslyn is upgraded to 5.12.0, which supports C# 15, so scripts can use the same language as the rest of the host.

## Registering scripts
- **Only registered scripts can be called.** `AddScriptCommand` registers a script under a name; `RunScriptCommand`, `M98` and triggers call it by that name, never by a path. Adding a script under a name already used replaces it, which is how a machine overrides a supported script (like Klipper's `homing_override`). A script run from the UI (its startup script, the text box, a file sent from the UI) is a top-level run, not a call, and needn't be registered.
- **Compiled before it is queued:** compiling takes seconds, so it never happens on the planner thread. EpsilonScripting compiles the script first and returns a `Result` (compile errors with their lines), and only then is the `AddScriptCommand` made, carrying the compiled script behind an interface EpsilonCore declares, the way `MoveCommand.New` refuses an invalid move before anything is queued. Compile errors therefore show up when the script is added, not in the middle of a print.
- **Roslyn stays out of the machine state:** `MachineStatePredicted` stores only each script's definition (name, source and parameters) in a dictionary keyed by name; the compiled code lives in EpsilonScripting's cache.
- **Scripts declare their parameters** when registered: name, type (a UnitsNet quantity, number, string or flag), default and whether it is required. The binder checks a call's arguments against them (missing, unknown or wrong unit is an error), so a bad call fails when it is bound, not when the script runs. Later, a registered script can also become a named G-code command (`PROBE_MESH CLEARANCE=5mm`), like Klipper's G-code macros.

### How it was built (decided 2026-12-26, while building it)
- **The call resolves when its script starts, not when it returns.** The `RunScriptCommand` goes to the I/O thread like any command and resolves once everything before it has run; that is when the planner pushes the frame and starts the script. The frame, not the command, then holds back the commands after the call until the script returns and its frame is planned. This uses the existing barrier path (`BarrierResolvedMessage`) unchanged.
- **The engine starts each script's thread** and the runner's `Run` is synchronous, so EpsilonCore owns the thread, catches what the script throws and reports its return; EpsilonScripting only compiles and runs. Top-level scripts run on a thread of their own through `ScriptRunner.RunAsync`, so the desktop's `MachineAdded` handler makes the machine's tab on the UI thread with `Dispatcher.Invoke`.
- **A script fails** by throwing or by returning a `Result` that is an error. A failed script, a call deeper than the limit, an unregistered script or a missing runner latch the new `FaultType.ScriptFailed`, which stops planning like an invalid command (what was planned still runs; the commands the script enqueued before failing run too).
- **A frame isn't popped while its last command is a script call that hasn't started**, so a script that calls itself as its last act still counts toward the depth limit (`Constants.MAX_SCRIPT_CALL_DEPTH`, 16).
- **The supported scripts are registered on every machine by the engine** (from `IScriptRunner.SupportedScripts`) when it is added, before anything else, and a rebuild after a communication fault keeps registered scripts as it keeps triggers.
- **The compiled code is cached by the runner by the script's code**; `MachineStatePredicted.Scripts` holds only the `ScriptDefinition`s.
- **A pause doesn't cancel scripts**; it fails their waits for their own commands, as it fails `WhenAllCommandsComplete`.
- **The globals are `Engine`, `Logger` (renamed from the desktop's `TextboxResultLogger`), `Args` and `Call`.** The homing script's `Axes` argument takes axis names, as `G28 X Y` will.

## Script arguments
- Roslyn has no argument parsing: a script gets its inputs only through its globals object (`ScriptGlobals`), whose type is fixed when it is compiled. So the globals carry an `Args` property, with typed getters that return a `Result` (`Args.Get<Length>("clearance")`), and the defaults of the declared parameters filled in.
- `RunScriptCommand` carries the arguments as values already parsed with their units (the interpreter parses `CLEARANCE=5mm`; a script or the UI builds them directly), so scripts never parse text.

## Speed limits
- Each actuator has two speed limits:
  - an **absolute limit**: the real physical limit of the hardware, never exceeded, even with a speed factor;
  - a **quality limit**: respected for print quality, which a speed factor can exceed, up to the absolute limit.
- A move's speed is then its requested speed, capped by the quality limit, times the speed factor S, capped by the absolute limit. This makes `G0`'s very large feed rate work with the speed factor: the rapid runs at the quality limit × S, so `M220 S50` halves rapids and `M220 S150` speeds them up, never past the absolute limit.
- **Acceleration has the same two tiers**, and S scales it too, by **S²**: the move's acceleration (from `M204`, capped by the quality limit) times S², capped by the absolute limit. Below the absolute limits a speed factor is then a pure time scale (speeds × S, accelerations × S²), the same motion as the boards' k gives in the frozen window, so a replanned move matches a time-scaled one; a high S just reaches the absolute acceleration sooner. Klipper, Marlin and RepRapFirmware scale only the feed rate with `M220` and leave acceleration alone.
- **Names:** the actuators' existing `MaxSpeed` and `MaxAcceleration` are the absolute limits, and `QualitySpeed` and `QualityAcceleration` are added. Moves are planned with the quality limits (scaled by S and S², capped by the absolute ones); the stop tail uses `MaxAcceleration`.
- **Square corner speeds have the same two tiers (decided 2026-12-26, while building it):** `MaxSquareCornerSpeed` (the old `SquareCornerSpeed`, renamed) is the absolute limit and `QualitySquareCornerSpeed` (defaulting to it) the quality one, and a corner is taken at the quality one × S, capped by the max one. Below every absolute limit the speed factor is then a pure time scale through junctions too. The junction angle weighs the actuators by their quality square corner speeds, so it doesn't change with S. The instant-stop speed must be at least the max square corner speed, since a corner can reach it.
- **Limits are per actuator only.** Only actuators physically have force and speed limits, so limiting each actuator covers every kinematics. `M201`/`M203`, which RepRapFirmware gives per axis, can only map onto an actuator where an axis drives exactly one actuator (a Cartesian axis or an extruder); elsewhere (a SCARA's X and Y) they give a warning and are skipped.

## The interpreter as built (decided 2026-12-26, while building it)
- **Project layout.** `EpsilonGCodeInterpreter` holds the schema (`Schema/gcode.schema.jsonc` and its format, `Schema/gcode-schema-format.schema.json`, both embedded; `GCodeSchema` loads and checks them), the parser (`Parsing/LineParser`, one line at a time, into `ParsedCommand`s of `Word`s), the binders (`Binding/Binders`, one per command, with `BindContext` reading parameters in the state's unit set and binding axis words) and the public `GCodeInterpreter` (`Translate`, `TranslateFile`, `GCodeOptions` with the macro file reader). EpsilonScripting references it and imports its namespace, and `ScriptGlobals.GCode(text)` sends G-code from a script (into the call's frame in a called script). The desktop's Send button translates a `.gcode`, `.gco` or `.g` file and enqueues it on the selected machine.
- **A syntax error fails the whole program** before anything is enqueued, naming its line and column; a bind error is an invalid command where the planner gets to it (`CommandInvalid`), and the commands before it still run.
- **Line numbers.** A command's `CommandSource` line is its `LINE=` or `N` number if it has one, otherwise its line in the file.
- **Glued words.** After a value, the characters up to the next whitespace are its unit if they are a unit it accepts; otherwise letters followed by a value are the next classic word (`X10Y20`), only after a one-letter word. Letters alone that aren't an accepted unit are an unknown unit, so `X10Mm` is an error rather than an axis `Mm`.
- **Units in the schema map to UnitsNet units by name**, per unit type, and the schema has the default units of axis positions per unit set (mm or in; degrees for rotational axes). Script arguments that are lengths or angles take those defaults; other quantities need a unit.
- **Clashes** are a unit (case-sensitive) that equals, ignoring case, a name of a parameter of the same command that may be given without a value (`VALUE_OPTIONAL` or `VALUE_DISALLOWED`), counting axis units for a command that takes axes and every unit for one that takes script arguments. The schema has none yet. An axis named like a unit written after whitespace is refused when bound.
- **Commands slicers write that aren't supported** are in the schema marked `unsupported` (`M73`, `M486`, `M862.x`, `M115`, `M117`, `M900`, `M572`, `M201`, `M203`, `M205`, `M92`, `M593`, `M906`, `G29`, `M221`); they are skipped with an unsupported command warning and their source. A command that isn't in the schema is an error. A command can be marked `ignoresParameters` (the rest of the line is its own and ignored) or `restOfLine` (the rest of the line is one string).
- **`G90`/`G91` set both the axes' and the extruders' positioning, and `M82`/`M83` only the extruders'**, as RepRapFirmware does.
- **`M2` only waits for the moves**; the lines after it still run.
- **Binding.** `MotionPlanner.Plan(IUnboundCommand)` binds against its `State` (the latest planned state) and plans each bound command in order. A barrier may only be the last command a command binds to (`G28` binds to `ResetProgramOffsetsCommand` then `RunScriptCommand("Home")`). Commands enqueued as `ICommand`s are wrapped in `BoundCommand`, and commands replanned after a pause are the bound ones, not bound again. Relative moves bind to absolute targets and `G92` to absolute positions, so a command bound once means the same thing wherever it ends up running.
- **Modal state is `ProgramModes`** in `MachineStatePredicted` (unit set, absolute axes, absolute extrusion, feed rate, print and travel accelerations, program speed factor), changed by `SetUnitSetCommand`, `SetPositioningCommand`, `SetExtrusionPositioningCommand`, `SetFeedrateCommand`, `SetMoveAccelerationCommand` and `SetSpeedFactorQueueableCommand`. A `G1` without a feed rate, on it or before it, is an error. A move to where the axes already are is left out.
- **Moves.** `G0` asks for 1000 m/s, so the actuators' limits decide. `G1`'s feed rate is the toolhead's linear speed; a move of rotational axes only reads it as degrees per minute. `MoveCommand` gained `RequestedAcceleration`: the toolhead's limit along a linear path, scaled by S² like the quality accelerations (`M204` P for moves that extrude, T for travel). A move is solved at the program's speed factor (`M220`) times the live one.
- **Program offsets** (`G92`) are a compensation, `ProgramOffsets`, always first in `CompositeKinematicSystem.Compensations` (the bed mesh is always last: `CompositeKinematicSystem.WithCompensation` keeps the order). `SetAxisPositionsCommand` needs the axes homed (filament axes always are) and `ResetProgramOffsetsCommand` removes them; travel limits are checked where the axes really are.
- **Queueable versions.** Pause, status query, pin watch, babystep and temperature offset are `IQueuedImmediateCommand`s: each sends a `MARKER` to every board, and when it resolves (every board has reached it) the I/O thread sends its immediate command. The queued pause is also a barrier and needs rest. The emergency stop (`QUEUED_EMERGENCY_STOP`) and the pin output (`QUEUED_SET_PIN_OUTPUT`) are board messages, and the speed factor is `ProgramModes.SpeedFactor`, applied when moves are planned. New board messages: `DWELL`, `SET_MOTORS_ENABLED`, `QUEUED_SET_PIN_OUTPUT`, `QUEUED_EMERGENCY_STOP` and `MARKER` (firmware version 12).
- **Commands that can never do anything in a program** (`M24`, `M108`, `M999`) are `SkippedCommand`s with an unnecessary command warning, as are a `G4` of no time, an `M220` without S and an `M116` with no heater on.
- **Heaters.** `M104`/`M109` use the one temperature controller whose heater is a `Hotend`, `M140`/`M190` the `Bed` one and `M141`/`M191` the `Chamber` one; none or several is an error, and `T` is refused. A target of 0 °C or less turns the heater off. The waits are ±3 K (hotend, 10 minutes), ±2 K (bed, 30 minutes) and ±5 K (chamber, 60 minutes); `M116` waits for every heater that is on.
- **Fans.** `M106 P<n>` is the `IoDeviceType.Fan` device with id n; S above 1 is 0 to 255, otherwise a fraction, as RepRapFirmware reads it; a digital fan is on for anything above 0, and a temperature controlled fan is skipped with a warning (only its board sets it). The boards drive queued pin outputs digitally for now.
- **Motors.** `M17`/`M18`/`M84` with axes act on every actuator of those axes' kinematics; disabling unhomes the kinematics' axes (not filament axes).
- **`M290`** babysteps axes that drive one actuator of their own (a `KinematicsLinear`, `KinematicsCartesian3D` or `KinematicsExtruder`).
- **Macros** are expanded when translated, read with `GCodeOptions.ReadFile` (relative to the calling file's folder), refused if one calls itself or calls deeper than `Constants.MAX_SCRIPT_CALL_DEPTH`, and take no arguments. Any other `M98 P"name"` is a `RunScriptCommand`, its other words converted to the script's parameter types (a flag without a value is true).

# Open Questions
- **A G-code terminal:** the UI's terminal turns `M112`, `M25`, `M24` and the like into immediate commands itself, outside the interpreter.
- **`M2`:** should it also end the program (lines after it ignored, as RS274/NGC does)? For now it only waits for the moves.
- **Analog queued pin outputs:** the boards drive `QUEUED_SET_PIN_OUTPUT` (and `SET_PIN_OUTPUT`) digitally, so a PWM fan is on or off.
