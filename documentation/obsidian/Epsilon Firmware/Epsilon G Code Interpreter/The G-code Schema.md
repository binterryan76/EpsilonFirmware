`EpsilonGCodeInterpreter/Schema/gcode.schema.jsonc` is the single list of the G-code the interpreter accepts. The parser reads it to know which names are commands, which are parameters, which values take which units and which commands take axes. To change it, see [[Modifying the G-code Schema]].

# Files
| File | Role |
|---|---|
| `gcode.schema.jsonc` | The schema itself. JSON with comments and trailing commas allowed: `System.Text.Json` reads it with `JsonCommentHandling.Skip`. |
| `gcode-schema-format.schema.json` | A [JSON Schema](https://json-schema.org/) (draft 2020-12) describing the schema's format. The schema names it in `"$schema"`, so editors such as Rider and VS Code validate and autocomplete it as it's edited. |
| `GCodeSchema.cs` | Loads both files (embedded in the assembly as resources) and checks what JSON Schema can't, such as whether a unit really is a unit of its quantity. `GCodeSchema.Default` is the loaded schema. An invalid embedded schema throws when it's first used, and the tests catch it first. |

The schema is embedded with `<EmbeddedResource>` in `EpsilonGCodeInterpreter.csproj`, so it ships inside the DLL and can't drift from the code that reads it.

# Top level
```jsonc
{
  "$schema": "./gcode-schema-format.schema.json",
  "unitTypes": [ ... ],        // the units each kind of value accepts
  "axisDefaultUnits": { ... }, // the unit of an axis position given without one
  "commands": [ ... ],         // every command, its aliases and parameters
  "clashes": [ ... ]           // units that are also parameter names
}
```
All four properties are required, and no others are allowed.

# Unit types
Each unit type names a UnitsNet quantity and the units it accepts. Each unit is written as G-code writes it (case-sensitive) and mapped to the name of its UnitsNet unit:
```jsonc
{
  "name": "Speed",                // what parameters refer to in "unitType"
  "quantity": "Speed",            // the UnitsNet quantity
  "units": { "mm/s": "MillimeterPerSecond", "mm/min": "MillimeterPerMinute", ... }
}
```
- The list is **deliberately narrow**. A unit that isn't listed is an error, so a case typo such as `Mm` (a megametre) can't turn into a huge move.
- One UnitsNet unit may be written several ways (`"°"` and `"deg"` are both `Degree`).
- A unit can't start with whitespace, `;`, `"`, a digit, `+`, `-`, `.` or `=`, and can't contain whitespace, `;` or `"`, because those would end it or read as a value.

# Axis default units
```jsonc
"axisDefaultUnits": {
  "linear":     { "unitType": "Length", "Metric": "mm", "Imperial": "in" },
  "rotational": { "unitType": "Angle",  "Metric": "°",  "Imperial": "°" }
}
```
This is the unit of an axis position given without one, under `G21` (Metric) and `G20` (Imperial). Script arguments that are lengths or angles use the same defaults.

# Commands
```jsonc
{
  "name": "G1",                 // a classic name includes its number; a named command is letters and _
  "aliases": ["MOVE"],          // other names, used interchangeably
  "description": "Linear move at the feed rate.",
  "takesAxes": true,            // unknown words are axis words, bound to the machine's axes
  "axisValues": "VALUE_REQUIRED",
  "parameters": [ ... ]
}
```
| Property | Meaning |
|---|---|
| `name` | Required. Matched ignoring case. Leading zeros don't matter (`G01` is `G1`). |
| `aliases` | Other names for it. A name or alias may be used only once across all commands. |
| `description` | Required. Shown in warnings (an unsupported command's warning reads its description) and useful to readers. |
| `parameters` | Its parameters (below). |
| `takesAxes` | Words that aren't parameters, units or commands are axis words, bound when planned. |
| `axisValues` | Whether axis words need a value: `VALUE_REQUIRED` (the default), `VALUE_OPTIONAL` (`G28 X`) or `VALUE_DISALLOWED` (`M84 X`). |
| `takesArguments` | Words that aren't parameters are script arguments (only `M98`). |
| `numberParameter` | For a one-letter command, the number parameter its classic form's number is, sign included (only `T`: `T1` is `T` with `TOOL` 1). |
| `restOfLine` | The rest of the line, up to a `;`, is one unquoted string (`M117 Printing layer 5`). |
| `ignoresParameters` | Any words after it on the line belong to it and are ignored (`M600`, `M116`). |
| `unsupported` | It parses, but binds to a `SkippedCommand` with an unsupported command warning. It needs no binder of its own. |

# Parameters
```jsonc
{
  "name": "S",
  "aliases": ["TIME"],
  "description": "How long, in seconds.",
  "valueType": "Number",        // Number (the default) or String
  "unitType": "Duration",       // makes it a quantity; needs defaultUnits
  "defaultUnits": { "Metric": "s", "Imperial": "s" },
  "valueMode": "VALUE_REQUIRED" // VALUE_REQUIRED (the default), VALUE_OPTIONAL or VALUE_DISALLOWED
}
```
- A number with a `unitType` is a quantity. Its value without a unit is in `defaultUnits` for the program's unit set. Parameters of the same quantity may have different defaults: `F` is in mm/min and `SPEED` in mm/s.
- `unitType` and `defaultUnits` are given together or not at all.
- A number without a `unitType` is a plain number (a fan's number, a percentage).
- A parameter's names and aliases must be unique within its command.

# Clashes
```jsonc
"clashes": [ { "command": "G4", "unit": "s", "parameter": "S" } ]
```
A clash is a unit (case-sensitive) that equals, ignoring case, a name or alias of a parameter of the same command that may be given without a value (`VALUE_OPTIONAL` or `VALUE_DISALLOWED`). For a command with `takesAxes` the axis units count, and for one with `takesArguments` every unit counts. Such a token is ambiguous, and a line where it occurs is an error. The list must contain **exactly** the clashes the schema has: a test computes them and fails on a missing one, and `GCodeSchema` refuses a listed one that isn't a clash. There are none today. `G4`'s `S` requires a value, so `s` after a number is always a unit.
