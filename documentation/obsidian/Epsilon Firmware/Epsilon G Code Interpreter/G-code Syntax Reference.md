The G-code dialect Epsilon Firmware accepts. For the reasons behind each rule see [[G-code Syntax]]. For the commands themselves see [[Supported G-code Commands]].

# Lines
- **Each line is one block.** It may hold several commands: `G90 G1 X10` is a `G90`, then a `G1 X10`.
- A line may be empty or only whitespace. Otherwise it must start with a command, a line number or a `;` comment.
- `;` starts a comment that runs to the end of the line, except inside a quoted string.
- Lines end in `\n` or `\r\n`.

# Words
A **word** is a name, then an optional `=`, then an optional value:
```gcode
X10      X=10      X = 10      SPEED=50mm/s      G28 X
```
- **Names** are letters and `_`, starting with a letter. A name can't contain digits, because `TEMP2` couldn't be told apart from `TEMP` with the value 2.
- **Classic command names include their number**: `G1`, `M104`, `M862.1`. Leading zeros don't matter (`G01` is `G1`), but decimals do (`G38.2` isn't `G38`). `T` is the exception: its number, sign included, is its `TOOL` parameter, so `T1` is `T TOOL=1` and `T-1` is `T TOOL=-1`. A `T` word that is a parameter of the command before it (`M104 T1`) stays a parameter.
- **Case:** names are case-insensitive (`move x10` is `MOVE X10`). Units and text inside quotes are case-sensitive.
- **Whitespace** is allowed around `=` but nowhere else inside a word. `X 10` is the word `X` without a value, followed by a number without a name, which is an error.
- **Glued words:** classic one-letter words may be written without spaces (`G1X10Y20`). Each group of letters is one name and the number after it is its value. Named words must be separated by whitespace: `MOVEX10` is the name `MOVEX`, not `MOVE X10`.

## How a group of letters is read
Reading left to right, each group of letters is tried, in this order, against the command being read:
1. **A parameter** of the command (by name or alias), or **a unit** of the previous parameter. If it could be both, the line is an error (see [[#Units that are also parameter names]]).
2. **A command** (by name or alias). The command being read ends and the new one begins.
3. **Several one-letter parameters** that take no value: `G28 XY` is `G28 X Y`, unless `XY` is itself a parameter.
4. For a command that takes axes, **an axis word**, bound to one of the machine's axes when the command is planned (see below).
5. Otherwise, **an error**: nothing has that name.

# Values
- **Numbers:** an optional sign and an optional decimal point: `10`, `-1.5`, `+2`, `.5`, `-.5`. There are no exponents, because `1e5` would read as an `E` word.
- **Strings:** in double quotes. `\"` is a quote, `\\` a backslash, `\n` a new line and `\t` a tab. Any other `\` escape is an error. A `;` inside quotes is part of the string.
- **Rest of the line:** a few commands (`M117`) take everything after their name, unquoted, as one string, up to a `;`.
- **Value modes:** each parameter either requires a value, forbids one or allows either. `G28 X` gives `X` no value. `M84 X10` is an error, because `M84`'s axes take none.

# Units
A value can be followed by a unit, either glued or after whitespace:
```gcode
G1 X10mm Y1 in SPEED=50 mm/s
M104 S200°C
G4 S2s
```
- A unit runs to the next whitespace, `;` or the end of the line, so it may contain `/`, `°`, `²` and `^`.
- ⚠️ **Units are case-sensitive.** `mm` is a millimetre and `Mm` a megametre. `ms` is a millisecond and `Ms` a megasecond. To keep a typo from becoming a move a billion times too long, **only a short list of units is accepted** for each kind of value, and anything else is an error naming the line. The list is in [[The G-code Schema#Unit types|the schema]]:

| Kind | Accepted units |
|---|---|
| Length | `µm` `um` `mm` `cm` `m` `in` `ft` |
| Angle | `°` `deg` `rad` |
| Speed | `mm/s` `mm/min` `cm/s` `m/s` `m/min` `in/s` `in/min` `ft/min` |
| Rotational speed | `°/s` `deg/s` `°/min` `deg/min` `rpm` |
| Acceleration | `mm/s²` `mm/s^2` `m/s²` `m/s^2` `in/s²` `in/s^2` |
| Duration | `ms` `s` `min` `h` |
| Temperature | `°C` `°F` `K` |

- **A value without a unit** is in its parameter's default unit for the current unit set. `G21` (metric) is the default and `G20` selects imperial. Each parameter has its own default: `F` is in mm/min (in/min under `G20`), as in every G-code dialect, while `SPEED` is in mm/s (in/s). Axis positions are in mm or inches for linear axes and in degrees for rotational ones.
- **An explicit unit always wins:** `X1in` is an inch under `G21` too.
- The unit set is read where the command runs, not where it's written. The translator keeps no state, so it can't know the unit set.

## Units that are also parameter names
A token like `s` could be a unit of the previous value or a parameter of the command. If it can only be one of the two, it is that one. If it could be both, it's ambiguous and the line is an error. Since units are case-sensitive and names aren't, few tokens can clash, and the schema currently has none. An axis name that is also a unit, written after whitespace following a value, is refused when the command is bound.

# Axis words
Commands that take axes (`G0`, `G1`, `G28`, `G92`, `M17`, `M18`, `M84`, `M290`) accept any name that isn't one of their parameters, a unit or a command, and bind it to the machine's axis of that name when they are planned:
```gcode
G1 X10 Y20 MY_CUSTOM_AXIS=30
G28 XY          ; homes X and Y
```
- An axis added earlier in the program can be used on later lines, because binding sees the machine as it will be at that point.
- A typo in an axis name in such a command (`SPED=10`) is found when the command is bound, not when the program is parsed. Previewing the program (`EpsilonEngine.EstimateRunTime`) still reports it before anything runs.
- An axis can't be moved from G-code if its name is a parameter alias of a movement command (`F`, `SPEED`, …), reads as a command (`G1`, `M3`, `T0`) or reads as a line number (`N`, `LINE`). The binder refuses such an axis with an error naming it.

# Line numbers
`N50` or `LINE=50` at the start of a line sets the line's number in messages, as a host that streams G-code numbers its lines. Without one, a command's line is its line in the file. If a line has `LINE=`, an `N` word later on it is an ordinary parameter (and so an error unless the command has an `N` parameter).

# Not supported
| Syntax | Why |
|---|---|
| `( … )` comments | `;` is enough. |
| `%` program start/end | A paper tape marker. |
| `/` block delete | Optional lines belong in a script. |
| `*` checksums | The board link already checks every frame with a CRC, and the host parses G-code, not the board. |
| `:` lists (`M584 X0:1`) | Not needed yet. |
| `{}` expressions, `#` variables, `O` words, meta-commands | Use a C# script. |
| Grbl's `$ ? ~ !` | Immediate commands and scripts cover them. |
| Exponents (`1e5`) | `e` would read as an `E` word. |
