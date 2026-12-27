The EpsilonGCodeInterpreter project translates G-code into commands EpsilonCore can run. This folder documents it as it is built. The reasons behind it are in [[G-code Syntax]] (in Architecture Decisions).

- [[G-code Syntax Reference]]: what a G-code line may contain (words, values, units, comments, line numbers).
- [[Supported G-code Commands]]: every command the interpreter knows and what it becomes.
- [[The G-code Schema]]: the schema file that lists the commands, their parameters and the accepted units.
- [[Modifying the G-code Schema]]: how to add or change a command, a parameter, an alias or a unit, and what the tests check.
- [[Scripts, Macros and Command Binding]] (in Epsilon Core): how G-code commands are bound to the machine, and how `M98` calls macros and scripts.

# Why G-code is supported at all
G-code is supported **only so existing slicers can be used**. Epsilon Firmware's own way of configuring and customizing a machine is a C# script. Anything that needs variables, expressions or control flow is written as a script, not as G-code, so the dialect stays small:
- classic words (`G1 X10 F3000`), as slicers write them;
- named words for people new to machine code (`MOVE X10 SPEED=50mm/s`);
- units on values (`X1in`, `S200°C`);
- quoted strings, `;` comments and line numbers.

Command numbering follows RepRapFirmware.

# How a program runs
```
G-code text ──► GCodeInterpreter.Translate ──► IUnboundCommands ──► EpsilonEngine.EnqueueCommands
                  (parse every line now,                             │
                   expand macros)                                    ▼
                                         MotionPlanner.Plan binds each one against the state where it runs
                                                                     │
                                                                     ▼
                                                     ICommands, planned and sent as usual
```
1. **Parse.** [[GCodeInterpreter]]`.Translate` (or `TranslateFile`) parses **every line before anything runs**. A syntax error (an unknown command, a bad unit, a value where none is allowed) fails the whole program and names its line and column, so a half-valid file never starts printing.
2. **Expand macros.** `M98 P"purge.gcode"` is replaced by the translated lines of that file (see [[Scripts, Macros and Command Binding#Macros]]).
3. **Make unbound commands.** Each parsed command becomes an internal `UnboundCommand`: its text, its [[CommandSource]] (file and line, with the macros that led there) and its binder.
4. **Bind when planned.** The planner binds each command against the machine state **at that point in the program**: plain numbers take the unit set there (`G20`/`G21`), relative positions the positions there, `X` and `MY_AXIS` the machine's axes there. A bind error (no such axis, a relative move before homing) is an invalid command where the planner reaches it ([[FaultType]]`.CommandInvalid`). The commands before it still run.

The translator keeps **no state** between lines. G-code's modal state (unit set, absolute or relative positioning, feed rate, accelerations, speed factor) is `ProgramModes` on [[MachineStatePredicted]], changed by commands like any other state. This is why a command can be bound late, and why it means the same thing wherever it ends up running.

# Using it
From a script, `GCode` sends G-code. In a called script it goes into the call's frame. In a top-level script it goes to the end of the named machine's queue:
```csharp
GCode("G28\nG1 X10 Y10 F3000", machine);
```
From C#:
```csharp
Result<IReadOnlyList<IUnboundCommand>> commands = GCodeInterpreter.TranslateFile("print.gcode");
if (commands.IsSuccess)
    engine.EnqueueCommands(machine.Id, commands.Value!);
```
`GCodeOptions.ReadFile` replaces how macro files are read, for example in tests. `EpsilonEngine.EstimateRunTime` previews a translated program on a predicted state, so bind errors (typos in axis names, say) show up before it runs.

In EpsilonDesktop, the Send button translates a `.gcode`, `.gco` or `.g` file and enqueues it on the selected machine.

# Project layout
| Path | What it holds |
|---|---|
| `GCodeInterpreter.cs` | The public entry point: [[GCodeInterpreter]] (`Translate`, `TranslateFile`, `MacroExtensions`, `CommandNames`), `GCodeOptions` and the internal `UnboundCommand`. |
| `Schema/gcode.schema.jsonc` | The schema: every command, parameter, alias and accepted unit. See [[The G-code Schema]]. |
| `Schema/gcode-schema-format.schema.json` | A JSON Schema describing the schema's format, so editors validate and autocomplete it. |
| `Schema/GCodeSchema.cs` | Loads both embedded files and checks the schema's meaning (known quantities and units, no duplicate names, valid clashes). |
| `Parsing/LineParser.cs` | Parses one line into `ParsedCommand`s made of `Word`s. |
| `Parsing/ParsedCommand.cs` | A parsed command: its schema definition, parameters, axis words and script arguments. |
| `Binding/Binders.cs` | One binder per supported command, by name. Unsupported commands share one binder. |
| `Binding/BindContext.cs` | What a binder works with: the parsed command, the state, the source and the schema, with helpers to read quantities in the state's unit set and to bind axis words. |

Everything except [[GCodeInterpreter]] and `GCodeOptions` is `internal`. The project references EpsilonCore, and EpsilonCore knows nothing about it. EpsilonScripting references it, so scripts can send G-code.

Tests are in `EpsilonCore.Tests/GCode`: `GCodeParserTests` (syntax), `GCodeBindingTests` (what each command binds to), `GCodeEngineTests` (programs run on a fake board) and `GCodeSchemaTests` (the schema itself; see [[Modifying the G-code Schema#What the tests check]]).
