How to change the G-code the interpreter accepts. The schema's format is described in [[The G-code Schema]]. Before adding a command, keep to these rules from [[G-code Syntax]]:
- **Only add G-code that slicers write.** Configuration and special behaviour belong in C# scripts. A script can be called from G-code with `M98 P"Name"`.
- **Follow RepRapFirmware's numbering and parameters** for a classic command, and give it a readable alias (letters and `_`, such as `SET_BED_TEMPERATURE`).
- **Keep commands minimal.** A binder combines existing EpsilonCore commands (`M109` is a set temperature and a wait). If a behaviour needs a new kind of command, add it to EpsilonCore first, as an `ICommand` with its own tests.

# Adding a command
1. **Add it to `Schema/gcode.schema.jsonc`**, near related commands:
   ```jsonc
   {
     "name": "M141", "aliases": ["SET_CHAMBER_TEMPERATURE"],
     "description": "Sets the chamber's temperature (0 turns it off).",
     "parameters": [
       { "name": "S", "aliases": ["TARGET"], "unitType": "Temperature",
         "defaultUnits": { "Metric": "°C", "Imperial": "°C" }, "description": "The target temperature." }
     ]
   }
   ```
   Your editor validates the entry against `gcode-schema-format.schema.json` as you type.
2. **Add its binder to `Binders.ByCommand`** in `Binding/Binders.cs`, under the same name (the dictionary ignores case):
   ```csharp
   ["M141"] = context => Heat(context, HeaterKind.Chamber, wait: false),
   ```
   A binder takes a `BindContext` and returns `Result<IReadOnlyList<ICommand>>`. It runs on the planner thread, against the machine state where the command runs, so it must be quick and must not block. Use the context:
   - `context.Has("S")`: was the parameter given (by any of its names)?
   - `context.Quantity<Temperature>("S")`: the value as a UnitsNet quantity, with a plain number read in the state's unit set.
   - `context.Number("P", 0)`: a plain number, or a fallback.
   - `context.Text("P")`: a quoted string.
   - `context.Axes()`: the axis words bound to the machine's axes, with their values converted.
   - `context.State`: the [[MachineStatePredicted]] at that point (`ProgramModes`, `Entities`, `Scripts`, …).
   - `context.Source`: pass it to every command you make, so messages name the line.
   - `context.Error("…")`: an error that names the command as written.

   Return one command with `One(...)`, several in order with a list, or an empty list for nothing to do. Use `Skip(context, why)` for a command that can do nothing here. **A barrier** (a script call, homing, probing, a wait whose result can't be predicted) **may only be the last command in the list.**
3. **Make the result mean the same wherever it runs.** A command may be planned again after a pause without being bound again, so turn anything relative to the state into absolute values: relative moves into targets, `G92` into absolute offsets.
4. **Add tests** in `EpsilonCore.Tests/GCode`: parsing in `GCodeParserTests` if the syntax is new, what it binds to in `GCodeBindingTests`, and in `GCodeEngineTests` if it should be run on the fake board. If it makes a new EpsilonCore command type, `CommandEncodingTests` needs a case for that type.
5. **Update the docs:** [[Supported G-code Commands]], and [[G-code Syntax]] if a decision was made.

# Other changes
- **An alias:** add it to the command's or parameter's `aliases`. Nothing else is needed, because binders find parameters by any of their names. A name or alias may be used by only one command, and a parameter's names must be unique within its command.
- **A parameter:** add it to the command's `parameters`, then read it in the binder. A quantity needs `unitType` and `defaultUnits` for both unit sets. If it takes no value, or may be given without one, set `valueMode`, and check that it doesn't create a clash (see below).
- **Marking a command unsupported:** for something slicers write that isn't built yet, add `"unsupported": true` with a description of what it does. Add `"ignoresParameters": true` if its words are of no interest, or `"restOfLine": true` if it takes free text. **Don't add a binder:** an unsupported command shares `Binders.Unsupported`, and the test refuses a binder for one. When the feature is built, remove `unsupported` and add the binder.
- **A unit:** add it to its unit type's `units`, written exactly as G-code would write it and mapped to the UnitsNet unit's enum name (`"mm/min": "MillimeterPerMinute"`). Keep the list narrow. Never add a unit that differs from a common one only by case (`Mm`, `Ms`), because the narrow list is what protects against those typos.
- **A unit type:** add it to `unitTypes` with a UnitsNet quantity name (`"quantity": "Pressure"`), then use it as a parameter's `unitType`.
- **Default units** of a parameter can differ between parameters of the same quantity. Follow what G-code means for classic parameters (`F` in mm/min, `G4 P` in milliseconds) and use the clearest unit for named ones (`SPEED` in mm/s).

# Clashes
A clash is a token that could be both a unit and a parameter name, such as `TIME=5 s` on a command that also has an `S` parameter that may be given without a value. If a change creates one, `EveryClashIsIdentified` fails and names it. Either:
- avoid it, by making the parameter require a value (then a bare `s` can only be a unit) or by renaming the alias; or
- list it in `"clashes"` (`{ "command": "G4", "unit": "s", "parameter": "S" }`). A line where the token is ambiguous then fails with an error naming the line.

Prefer avoiding it. A listed clash that isn't really a clash makes the schema fail to load.

# What the tests check
`EpsilonCore.Tests/GCode/GCodeSchemaTests`:

| Test | Fails when |
|---|---|
| `SchemaLoads` | `GCodeSchema` refuses the schema: an unknown quantity or UnitsNet unit, a unit that isn't of its quantity, a parameter with an unknown unit type or without default units, a name used twice, a listed clash that isn't one. |
| `SchemaMatchesItsFormat` | The schema doesn't match `gcode-schema-format.schema.json` (a misspelt property, a wrong value mode, a name with digits in the wrong place). |
| `SchemaWithAnUnknownPropertyIsRefused` | A typo in a property name would be ignored silently. |
| `EveryCommandHasABinderAndEveryBinderACommand` | A supported command has no binder, or a binder has no supported command (a misspelt name, or a binder left behind for an unsupported or removed command). |
| `EveryClashIsIdentified` | The listed clashes aren't exactly the ones the schema has. |

Run them with:
```sh
dotnet test src_host/EpsilonCore.Tests --filter "FullyQualifiedName~GCode"
```

# Changing the format itself
A new command or parameter property (such as a new flag like `restOfLine`) needs four changes together:
1. the property in `gcode-schema-format.schema.json`, with a description;
2. the matching property in the definition records in `GCodeSchema.cs`, plus any meaning check in `GCodeSchema.Load`;
3. its use in `LineParser` or the binders;
4. this note and [[The G-code Schema]].
