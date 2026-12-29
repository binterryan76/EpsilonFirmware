Decided 2026-12-27 and 2026-12-28 in a design discussion: how G-code's `T` commands, tools and hardware that can be unplugged and plugged back in (such as powered toolheads on pogo pins) are modelled. The stages are in [[To Do]].

# Summary
**Original question:** should `T0` just mean "run the tool change script with the tool number 0", so all tool change behaviour is written in the script, with as few assumptions as possible about what a tool is? And should a tool know which entities belong to it, so the firmware knows what is unreachable when that tool isn't selected?

**Before:** `T` isn't a command (`T0` fails as an unknown command), `M104`/`M109` list a `T` parameter as "not supported yet", and `M6`, `G10`, `M218` and `M563` aren't in the schema. Every board is expected to stay connected: a silent board is a communication fault. Setup commands build their board messages inside `EnqueueCommandSpecific`, and a [[StepperDriver]] is a record inside its stepper, not an entity.

**Conclusion:** a tool is a small entity (id, name, X/Y/Z offset, associated entities). `Tn` calls a supported `ToolChange` script, which calls hook scripts (G-code or C#) and sets the active tool. Separately, any entity can be made **inactive**, which is how hardware is unplugged and plugged back in, and every configured entity can regenerate its board setup, so a reattached board can be configured again.

# Decisions

## Tools
- A `Tool` entity, kept in `Entities.Tools` by a `ToolKey`, with:
	- an id, which is the tool number;
	- a name;
	- an X, Y, Z offset;
	- its associated entities, as a set of `EntityKey`s.
- `AddToolCommand` adds one and checks that every associated key resolves.
- `SetToolOffsetCommand` changes the offset.
- `M563` (RepRapFirmware's tool definition) is skipped: tools are defined in setup scripts, not in G-code.
- **The active tool** is `MachineStatePredicted.ActiveToolId`, an `Option<ToolKey>`. None means no tool is loaded.
	- It is a key, not a copy of the `Tool`, so a changed offset can't leave a stale copy (each fact stored once).
	- A machine starts with no tool, and the startup script declares the one that is mounted.
	- `ActiveToolId` survives the rebuild after a communication fault, like triggers and scripts, if the tool still exists, because the tool is still physically mounted.
- **`SetActiveToolCommand(tool or none)`** sets `ActiveToolId` and puts in the tool's offset. It is `Unnecessary` when that tool is already active.
- **The tool offset is a compensation** (`ToolOffset`, an [[ICompensation]]) that runs **last**, after the [[BedMesh]], so the mesh is evaluated where the tip really is. `BedMesh` is therefore no longer always last.
	- The offset is the tip's position relative to the reference point (tool 0, or the bare carriage), so physical = logical − offset.
	- Changing tools moves nothing. The tip's logical position jumps by the difference between the offsets, so the next move (`G1 X10`, which keeps the new logical Z) moves the carriage by that difference, as in RepRapFirmware. Any move to make up for it is the hooks' job.
- **Associated entities** are used for lookups (see G-code). Any entity can be associated, a [[Board]] included. Associating a board makes everything on it the tool's: its pins, their entities and its steppers.
- **Association is not inactivity.** Idle tools that stay powered (IDEX machines, tool changers whose heaters are wired to the mainboard) must stay usable, for example to preheat with `M104 T1`. So `SetActiveToolCommand` never deactivates anything. The hooks deactivate and reactivate entities themselves, with `SetEntitiesActiveCommand`.

## Changing tools: the supported `ToolChange` script and its hooks
- `Tn` binds to `RunScriptCommand("ToolChange", Tool = n)`. It changes the tool at once (RepRapFirmware, Marlin and Klipper style; `M6` is skipped with a warning).
	- `ToolChange` is a **supported script**, embedded next to `Home` and `ProbeMesh`.
	- It takes one Number parameter, `Tool`, where −1 means no tool.
	- A user who wants full control registers their own `ToolChange`, which replaces it under the existing replace-by-name rule and is always called.
- **The supported script** reads the active tool from its call's state.
	- If the tool isn't changing it does nothing. That includes not calling its hooks, as RepRapFirmware does for `T` of the current tool.
	- Otherwise it does these in order:
		1. calls the free hook for the old tool;
		2. calls the pre hook for the new tool;
		3. enqueues `SetActiveToolCommand(new)`;
		4. calls the post hook for the new tool.
	- `T-1` calls only the free hook, then `SetActiveToolCommand(none)`.
- **Hooks** are ordinary registered scripts, called through the call stack, so their commands land before the next line of the program.
	- For each hook the script first looks for a per-tool script (`ToolFree0`, `ToolPre1`, `ToolPost1`) and otherwise uses the generic one (`ToolFree`, `ToolPre`, `ToolPost`, with `Tool` as their argument).
	- A missing hook does nothing.
	- RepRapFirmware's `tfree0.g`, `tpre0.g` and `tpost0.g` therefore become one registration each: `RegisterGCodeScript("ToolFree0", "tfree0.gcode")`.
- **Why not triggers:** trigger effects run when the I/O thread publishes an event, after the rest of the program has been planned and sent, and what they enqueue goes to the end of the bottom frame. A "tool freed" trigger would put the docking moves after the print, so making triggers work would need a new concept anyway.
- **Why not a non-barrier macro expansion:** a tool change needs rest anyway, so the script call being a barrier costs nothing, and hooks keep working with what already exists (frames, registered scripts, binding against the state).
- `T` with no number, or with a tool that doesn't exist, is an error when planned.
- The long syntax accepts a name: `TOOL_CHANGE NAME="Left"` resolves to the tool's id when bound. An unknown name is an error.

## G-code scripts and script estimates
- **G-code files can be registered as scripts:** `AddScriptCommand` with a G-code `ICompiledScript`, through `ScriptGlobals.RegisterGCodeScript(name, path)`.
	- The file is translated once, at registration, so syntax errors show up at setup and nothing reads files during a print.
	- When called, it enqueues its unbound commands into its frame.
	- G-code has no parameters, which is why hooks have per-tool names.
- **Estimates:** a script can't be dry-run to estimate it, because a C# script is arbitrary code with side effects.
	- `AddScriptCommand`, `RegisterScript` and `RegisterScriptFile` take an optional `Func<MachineStatePredicted, ScriptArguments, Duration>`, stored on the [[ScriptDefinition]], so it survives the rebuild.
	- An overload takes a constant `Duration`.
	- A missing estimate counts as zero, with a warning in the preview.
	- The run-time preview calls it with the state at the call.
	- A G-code script's default estimate previews its own commands against that state; this is safe because G-code has no side effects.
	- The supported scripts get real estimates: `Home` from the homing commands' `EstimateDuration`, and `ToolChange` as the sum of its hooks' estimates.

## Tools in G-code
- `T<n>` and `TOOL_CHANGE TOOL=<n>` or `NAME="<name>"` change the tool, and `T-1` deselects it.
- `M6` and `M563` are skipped with a warning.
- `G10 P<n> X Y Z` (RepRapFirmware) and `M218 T<n> X Y Z` (Marlin) bind to `SetToolOffsetCommand`.
- **Defaults follow the active tool.**
	- `M104`/`M109` without `T` use the active tool's temperature controller, and `E` moves use its extruder.
	- `M104 T1` uses tool 1's temperature controller even when tool 1 isn't active, unless that controller is inactive.
	- Rule: a tool with exactly one entity of the kind needed uses that one; a tool with none falls back to today's behaviour (so machines without tools work as before); a tool with several is an error that names the tool.

## Entity keys
- An `EntityKey` is a C# 15 **union** of typed keys: the existing `IoDeviceKey` plus one small key struct per other `Entities` dictionary (`BoardKey`, `PinKey`, `AxisLinearKey`, `TempControllerKey`, `ToolKey`, `StepperDriverKey`, `CommunicatorKey`, …).
	- A `switch` on it is checked for missing cases, so a new dictionary must be handled in `Entities.Find(EntityKey)`.
	- One key type lets a tool keep all its entities in one `HashSet<EntityKey>`, rather than one set of `uint`s per dictionary, and gives one place to check that keys resolve.
- Rejected: `EntityKey(EntityKind, uint)`, which needs an extra field that only I/O devices use, because their ids are only unique within a device type. Also rejected: folding the I/O device types into `EntityKind`, which couples two enums.

## Setup regenerated from the entities
- Every configured entity's board setup can be produced again, so a reattached board can be configured the same way it was the first time.
- **Each Add command is split** into its state change and a `CreateMessages(entities)`, which the command itself and a reattach both use. Setting up and reattaching then share the code that builds the messages and can't drift apart.
	- A reattach sends the messages in the order the entities were added, so dependencies come out right on their own: pins before what uses them, TMC UART before the stepper, the thermistor before the heater.
	- It also restores the pin watches on the board's inputs. Outputs, heater targets and motor enables start off.
- **`ToSetupCommand()`** on every configured entity returns the Add command that would recreate it. It is only for a future "export the machine as a setup script". That export must list anything it can't export, such as a `Custom` communicator.
- Rejected:
	- Replaying the real Add commands against a copy of the state with the board's entities removed: it reuses everything, but needs a correct removal across kinematics and extruders, which would be its own source of bugs.
	- Recording each entity's setup messages in the state: simplest, but a second copy of facts.
- **Stepper drivers become entities:** a C# union `StepperDriver` of `StepDirDriver` and `Tmc2209Driver`, with an `IStepperDriver` interface for what they share (step, direction and enable pins, inverted).
	- They live in `Entities.StepperDrivers` by `StepperDriverKey`, and steppers refer to their driver by key.
	- A `Tmc2209Driver` stores **settings** (microsteps, run and hold current, chopper and StealthChop), and the registers are worked out from them when sending.
	- `ConfigureStepperDriverCommand` changes them, so a reattach or rebuild reproduces them; raw register writes would be lost.

## Communicator definitions
- A `CommunicatorDefinition` entity says **how to reach** a board. It is pure data, never a live connection.
	- It is a C# union whose cases each implement `Result<ICommunicator> Connect()`. Returning a new mutable object doesn't make the record mutable, and there are no factory objects.
	- `UsbSerial(UsbSerialNumber, Baud)` finds the port by its USB serial number. The RP2040 port already reports the flash chip's unique id as its serial number, so a board that re-enumerates under a different COM port is still found.
	- `SerialPort(PortName, Baud)` opens a fixed port.
	- `Custom(Name, Func<Result<ICommunicator>> Connect)` stores a delegate for tests (a [[FakeBoard]]) and one-off transports. It compares by reference and can't be exported.
	- `CanBridge(BridgeBoardKey, CanId)` comes later.
- It is added with `AddCommunicatorDefinitionCommand`. [[Board]] refers to it by `CommunicatorKey`.
	- It is a separate entity, not a field on the board, because several boards will share one CAN bus.
	- The live `ICommunicator` stays on `MachineQueue`, as today.
- Scripts and tests stop constructing [[SerialCommunicator]]s themselves.

## Inactive entities and detachable hardware
- Hardware can be swapped for reasons other than tool changes, so inactivity is **stored**, not derived from the active tool. It is kept in a separate `ImmutableHashSet<EntityKey> InactiveEntities` on [[MachineStatePredicted]], not as a status on every entity.
	- Changing it rewrites no entity and none of the records that hold one.
	- Inactivity is inherited: everything on an inactive board is inactive, so a detached board needs one key.
	- The key stays reserved, and the entity stays stored.
	- `InactiveEntities` survives the rebuild after a communication fault.
- **`SetEntitiesActiveCommand(keys, active)`**, sent by hooks or any script, changes the set.
- **Deactivating** first turns the entities off on their board while it is still connected: heater targets to off (also in the predicted state), motors disabled and outputs to 0. It needs rest, like `SetMotorsEnabledCommand`.
	- Unplugging a hot heater or an energised stepper is the case to make safe, not to forbid.
	- Once a deactivated board's off messages are acknowledged, its communicator is closed and disposed. Its `BoardIo` and id stay reserved, and frames from it are ignored.
- **What "inactive" refuses** (as errors when planned, so `CommandInvalid`):
	- any command that uses an inactive entity;
	- a move that would change the position of an axis whose actuator is inactive.
- The motion encoder leaves inactive boards out of `MOVE` slices, so they can't fault with `RAN_DRY`.
- **The I/O side** treats an inactive board as expected to be gone: no clock sync, no polling for loss, no board lost, and the other boards don't hold for `Constants.COMMUNICATION_HOLD_SECONDS`.
	- Sends to an inactive board are refused.
	- An **active** board that drops off (a tool knocked off in a crash, pogo pins bouncing) is still a communication fault, as today.
- **Reactivating a board** is an `IConditionalCommand` whose result is predictable, so it isn't a barrier. (As built, it is a plain `ICommand` that the I/O thread holds at the front of the send queue while it reattaches the board, since nothing about its result is unknown; see stage 10 in [[To Do]].) It:
	1. calls its definition's `Connect()`, retrying until a timeout (a parameter, about 5 s by default, since USB enumeration is slow);
	2. sends `RESET` and `IDENTIFY`;
	3. checks the unique id;
	4. resends the setup;
	5. resolves once that is acknowledged.
- Later commands for that board wait to be identified and clock synced, as at startup.
- A failure latches a new `FaultType.ReattachFailed`, whose message says which failure it was: not found, timed out, or a different board. A different board catches a changer that picked up the wrong tool.
- A board with no communicator definition can't be reactivated (an error when planned).
- **Keeping position when unpowered:** a `bool? KeepsPositionWhenUnpowered` on `AxisLinear` and `AxisRotational`. Null means the default, which is derived: true for an extrusion axis, false otherwise. It is derived because an axis is added before an extruder claims it, and whether an axis is an extruder's isn't stored.
	- One rule replaces the extruder special case in `SetMotorsEnabledCommand`: powering off any actuator of a kinematics unhomes that kinematics' axes, except the flagged ones.
	- The rule applies to every way motors lose power: `M18`/`M84`, deactivating, and the board-side hold expiring.
	- An emergency stop still unhomes everything, because a stop at once can lose steps.
	- Axes on inactive actuators otherwise keep their positions.
- **Transports:** this feature builds USB reattachment only. CAN bridging (frames forwarded by another board, a tunnelling communicator, a CAN tool board port) is its own later stage, behind the same `CommunicatorDefinition.Connect()`.

## Events and the desktop
- `ActiveToolChangedEvent` (old and new tool) and `EntitiesActivityChangedEvent` (the keys deactivated and the keys reactivated) are published when their commands resolve.
- A machine tab gets a **Tools** group box, hidden while there are no tools. It shows the active tool and has a button per tool and "None", which send `RunScriptCommand("ToolChange")` with `CommandSource.UserInterface`.
- The Heaters, Outputs and Axes sections grey out inactive entities rather than hiding them.
