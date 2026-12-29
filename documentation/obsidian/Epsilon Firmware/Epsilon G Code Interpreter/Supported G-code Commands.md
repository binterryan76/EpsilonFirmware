Every command the interpreter knows, from `Schema/gcode.schema.jsonc` (see [[The G-code Schema]]) and the binders in `Binding/Binders.cs`. Each command also has a named alias for people new to G-code (`MOVE` for `G1`), and the two are interchangeable. Only commands that slicers write are supported. Machine setup and special behaviour (triggers, mesh probing, homing overrides) are C# scripts.

A command that isn't in the schema at all is a syntax error, so the program doesn't start.

# Motion
| G-code | Alias | Parameters | Becomes |
|---|---|---|---|
| `G0` | `RAPID` | axes, `F` (mm/min), `SPEED` (mm/s) | A move as fast as the actuators' limits allow. A feed rate given here is kept for later moves. |
| `G1` | `MOVE` | axes, `F` (mm/min), `SPEED` (mm/s) | A `SetFeedrateCommand` if it gives a feed rate, then a `MoveCommand`. |
| `G4` | `DWELL` | `P` (ms), `S`/`TIME` (s) | A `DwellCommand`. |
| `G28` | `HOME` | axes without values | `ResetProgramOffsetsCommand` for the axes to home, then `RunScriptCommand("Home")` with their names. With no axes, every axis that has an endstop is homed. Axis values are ignored. A machine can override `Home` by registering its own script under that name. |
| `G92` | `SET_POSITION` | axes | `SetAxisPositionsCommand`: the given axes read as those positions without moving (program offsets). The axes must be homed. |
| `M17` | `MOTORS_ON` | axes without values | `SetMotorsEnabledCommand` on the given axes' kinematics, or on all of them. |
| `M18`, `M84` | `MOTORS_OFF` | axes without values | Disables motors in the same way and unhomes those kinematics' axes, except those that keep their position when unpowered (`KeepsPositionWhenUnpowered`; filament axes by default). |
| `M204` | `SET_ACCELERATION` | `P`/`PRINT`, `T`/`TRAVEL`, `S` (mm/s²) | `SetMoveAccelerationCommand`: the toolhead's acceleration for moves that extrude (P) and travel moves (T). S sets both. |
| `M220` | `SET_SPEED_FACTOR` | `S`/`PERCENT` | `SetSpeedFactorQueueableCommand` (the program's speed factor). Without S it is skipped. |
| `M290` | `BABYSTEP` | axes | `BabystepQueueableCommand`, only for axes that drive one actuator of their own. |
| `M400` | `WAIT_FOR_MOVES` | | `WaitForMovesCommand`. |
| `M2` | `PROGRAM_END` | | `WaitForMovesCommand`. The lines after it still run. |

Notes on moves:
- `G1`'s feed rate is the toolhead's linear speed. Filament axes are left out of it. A move of rotational axes only reads the feed rate as degrees per minute.
- A `G1` with no feed rate, on it or earlier in the program, is an error.
- A relative move (`G91`) is bound to an **absolute target**, so a move planned again after a pause still goes to the same place. A relative move of an axis that isn't homed is an error.
- A move to where the axes already are is left out.

# Program modes
| G-code | Alias | Becomes |
|---|---|---|
| `G20` / `G21` | `USE_INCHES` / `USE_MILLIMETERS` | `SetUnitSetCommand`: plain numbers are in inches / millimetres (the default). |
| `G90` / `G91` | `ABSOLUTE_POSITIONING` / `RELATIVE_POSITIONING` | `SetPositioningCommand`: axis positions are absolute / relative, extruders' included (as in RepRapFirmware). |
| `M82` / `M83` | `ABSOLUTE_EXTRUSION` / `RELATIVE_EXTRUSION` | `SetExtrusionPositioningCommand`: only the extruders' positioning. |

# Heaters and fans
| G-code | Alias | Becomes |
|---|---|---|
| `M104` | `SET_HOTEND_TEMPERATURE` | `SetTargetTempCommand` on the hotend controller of tool `T`, or of the active tool, or else the machine's one `Hotend` controller (a target of 0 or less turns it off). See [[#Tools]]. |
| `M109` | `WAIT_FOR_HOTEND_TEMPERATURE` | The same, then `WaitForTempCommand` (±3 K, up to 10 minutes). |
| `M140` / `M190` | `SET_BED_TEMPERATURE` / `WAIT_FOR_BED_TEMPERATURE` | The same on the `Bed` controller (±2 K, 30 minutes). |
| `M141` / `M191` | `SET_CHAMBER_TEMPERATURE` / `WAIT_FOR_CHAMBER_TEMPERATURE` | The same on the `Chamber` controller (±5 K, 60 minutes). |
| `M116` | `WAIT_FOR_TEMPERATURES` | `WaitForTempCommand` for every heater that is on. With none on it is skipped. |
| `M106` | `FAN_ON` | `SetPinOutputQueueableCommand` on the `Fan` I/O device `P` (0 if left out). If `S` is above 1 it is on a 0 to 255 scale, otherwise it is a fraction. With no `S` the fan is fully on. A temperature controlled fan (one with a `TemperatureControl`) is skipped with a warning, since only its board sets it. |
| `M107` | `FAN_OFF` | The same, set to 0. |

Temperatures are in °C unless a unit is given. Having no controller of the right kind, or more than one, is an error.

# Tools
Tools are defined in setup scripts (`AddToolCommand`), not in G-code; see [[Tools and Detachable Hardware]].

| G-code | Alias | Parameters | Becomes |
|---|---|---|---|
| `T<n>` | `TOOL_CHANGE` | `TOOL` (the number in `T1`), or `NAME="Left"` | `RunScriptCommand("ToolChange")` with `Tool` = the tool number, which runs the tool change hooks (see [[Scripts, Macros and Command Binding#Tool changes]]). `T-1` puts the tool away. The tool is changed at once, as in RepRapFirmware, Marlin and Klipper. An unknown tool is an error; on a machine with no tools, `T` is skipped (slicers write `T0` for one extruder). |
| `G10` | | `P`, axes | With `P` and axis words, `SetToolOffsetCommand` for tool P (RepRapFirmware). Without P (firmware retraction), with `S`/`R` (tool temperatures) or with `L` (work coordinates) it is skipped as unsupported. |
| `M218` | | `T`, axes | `SetToolOffsetCommand` for tool T, or the active tool (Marlin's hotend offset). |
| `M6` | | | Skipped: `T` already changed the tool. `M6 T1` changes to tool 1, since `T1` is its own command. |
| `M563` | | ignored | Skipped: tools are defined in setup scripts. |

**Defaults follow the tool.** `M104`/`M109` use the hotend controller of the tool `T` names (active or not) or else of the active tool, and an `E` word moves the active tool's extruder, whatever its filament axis is named. A tool with exactly one entity of the kind uses it; a tool with none, or no active tool, falls back to the machine's (the one hotend controller; the axis named E), so machines without tools work as before; a tool with several is an error that names the tool. A tool has an entity if it lists it, or lists anything the entity refers to: a tool that lists a board has everything on it, and one that lists a heater has the controller and extruder of that heater.

# Program flow
| G-code | Alias | Becomes |
|---|---|---|
| `M98` | `CALL` | `P"file.gcode"` (ending in `.gcode`, `.g` or `.txt`) expands the macro in place. Any other `P` is a `RunScriptCommand` of that registered script, with the line's other words as its arguments. See [[Scripts, Macros and Command Binding]]. |
| `M25`, `M226`, `M601` | `PAUSE` | `PauseQueueableCommand`: pauses once everything before it has run. |
| `M600` | `FILAMENT_CHANGE` | A pause, as `M25`. Its parameters are ignored. |
| `M112` | `EMERGENCY_STOP` | `EmergencyStopQueueableCommand`: every board stops when the queue gets there. |
| `M105`, `M114`, `M119` | `REPORT_TEMPERATURES`, `REPORT_POSITION`, `REPORT_ENDSTOPS` | `StatusQueryQueueableCommand`. |

# Skipped with a warning
A command that can never do anything inside a program becomes a `SkippedCommand` with an **unnecessary command** warning, naming its source:

| G-code | Why |
|---|---|
| `M24` (`RESUME`) | A program only runs while the machine is running. |
| `M108` | Commands wait for heaters only when the queue reaches them, so there is no heating to cancel. |
| `M999` | A program only runs with no faults latched. |
| `M6` | `T` already changed the tool. |
| `M563` | Tools are defined in setup scripts. |

Commands that slicers write but that aren't supported yet are marked `unsupported` in the schema. They become a `SkippedCommand` with an **unsupported command** warning: `M73`, `M92`, `M115`, `M117`, `M201`, `M203`, `M205`, `M221`, `M486`, `M572`, `M593`, `M862.1` to `M862.6`, `M900`, `M906`, and `G29` (call the `ProbeMesh` script with `M98` instead).

# Planned
`G2`/`G3` (arcs), `G54` (work offsets), `M3`/`M4`/`M5` (spindle), `M92`, `M201`, `M203`, `M572` and `M117`. `M42` (set a GPIO pin) won't be supported, because no slicer writes it. Named commands or scripts set other outputs.
