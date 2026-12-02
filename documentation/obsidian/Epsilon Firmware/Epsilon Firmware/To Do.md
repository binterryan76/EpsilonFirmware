Tasks for Epsilon Firmware. Decisions and the reasons behind them live in the notes under `Architecture Decisions`; this page only tracks the work.

# Outstanding

## Event types that need the communication protocol
Keep events generic, so one event type covers many kinds of hardware and the catalog stays small.
- **Digital input event.** Replaces the planned `EndstopChangedEvent` with a generic event raised for any digital input on any pin, e.g. `DigitalReadHighEvent(pinId)`. Consider one event that carries the new level (high or low), so falling edges are covered without a second type. Endstops, filament sensors and buttons can all use it. Needs a board-to-host message reporting pin changes.
- **Measurement event.** Replaces the planned `TemperatureMeasuredEvent`. Consider one generic sensor reading event (sensor id and value) if other sensors besides thermometers will report values. Needs a temperature or sensor report message. Once it exists, write the values into [[MeasuredValues]] (`Measured.Temperatures` has no writer yet).

## Communication protocol
These need a dedicated grilling session on the [[Communication Protocol]].
- **Fault codes.** A board fault reaches the host only as "reported a fault", with no type, so fault policies can't be applied to MCU faults. Proposal: a new `FAULT_REPORT` message (board to host, codes 240–255) carrying a `FaultType` byte and an entity ID. Until then board faults latch `FaultType.BoardFault`, and `HeaterRunaway`, `HeaterUnreachable`, `ThermistorOpen` and `MotorOvercurrent` are never raised.
- **Planning errors while commands are in flight.** A planning error (`CommandInvalid`) stops planning but leaves already-sent commands in flight, and [[ClearFaultsCommand]] then resets the host's per-board buffer accounting while those commands may still complete. The fix depends on how boards clear their buffers.

## Smaller cleanups
- Move `Endstop.Activated` out of [[MachineState]] into [[MeasuredValues]].
- Store actuators once and refer to them by id from [[CompositeKinematicSystem]], like axes.
- Rename names left over from the `Machine` → `MachineState` rename, e.g. `QueuedCommand.ResultantMachine` and `initialMachine` parameters.
- Consider an analyzer warning for ignoring the result of an immutable collection method (this caused the `SetItem` bug in `MoveCommand`).

# Completed

## Machine refactor, faults and triggers
- **Step 1:** store each axis only once, in [[Entities]], and look it up by id. Also fixed: moves never updated axis positions (discarded `SetItem` results), kinematics actuator order, and the rotational memory index.
- **Step 2:** split `Machine` into a mutable class holding immutable `MachineState` snapshots, `Measured` and `LiveAdjustments`. Removed `Temp` from [[Thermometer]].
- **Step 3:** `FaultType`, sticky fault latches (`Machine.Faults`), `FaultPolicy` with `SetFaultPolicyCommand`, and automatic clears in [[ClearFaultsCommand]]. Also fixed: planning stopped the queue on warnings.
- **Step 4:** per-machine internal events (`Machine.EventRaised`) with a typed `MachineEvent` catalog, including `FaultDetectedEvent`. The public engine events are temporarily re-raised from it.
- **Step 5:** triggers. `Trigger.On<TEvent>` and `Trigger.OnTimer` (timer, `TimerTickEvent`), modes `Every`/`Once`/`OnRisingEdge`, cooldown and `DisableOnFault`. `AddTriggerCommand`, `SetTriggerEnabledCommand` (also re-arms) and `RemoveTriggerCommand`. Definitions in `MachineState.Triggers`, bookkeeping in `TriggerRuntime`, run by `TriggerDispatcher` on a dedicated thread with coalescing. Clears sent from the trigger thread are automatic.
- **Step 6:** moved the desktop UI onto triggers (command logging, machine status, axis positions, jog buttons) and removed every public engine event except `EpsilonEngine.MachineAdded` (renamed from `MachineQueueAdded`). Also fixed: the axis view models reacted to every machine's commands, and the jog buttons were updated from an engine thread. The position list now also refreshes after moves.
