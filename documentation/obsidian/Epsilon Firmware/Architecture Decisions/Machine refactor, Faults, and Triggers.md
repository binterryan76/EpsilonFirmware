Decided 2026-12-01 in a design interview ("grilling" session).

# Summary
**Original question:** does the immutable [[Machine]] design actually make the code base simpler, or are immutable designs a poor fit for physical hardware with live updates? The worry was that error handling isn't always "revert to a previous state". For example, a heater that fails to reach its target should put the machine into a new error state that stops heaters being turned on again until the hardware is fixed.

**Conclusion:** keep immutability, but only for **timeline state**: state that commands change and that later commands are planned against. The engine never actually restores an old snapshot. It keeps a confirmed state ([[MachineQueue#CurrentMachine]]) and a predicted future ([[MachineQueue#LatestQueuedMachine]]). On a fault it discards the predictions and then applies an *error change* to the confirmed state, as [[EpsilonEngine]] already does with `WithAllAxesUnhomed()` after an emergency stop. A heater lockout fits this model, as long as it lives in mutable, sticky fault state rather than in revertible state. Much of the pain blamed on immutability actually comes from duplicated data: axes are stored in both [[Entities]] and [[CompositeKinematicSystem]].

**Key decisions:**
- `Machine` becomes a mutable class with a stable identity. It is made of an immutable `MachineStatePredicted` (today's record, renamed) plus mutable `Measured`, `Faults`, `LiveAdjustments` and `TriggerRuntime`.
- Measured data (temperatures, endstop states and so on) is read from its own store, not from inside entity records. `Temp` is removed from [[Thermometer]].
- Faults are mutable and sticky latches. `FaultType` is an enum. A fault policy set by a command controls whether each type can be cleared automatically, with cautious defaults.
- There are no public events except `EpsilonEngine.MachineAdded`. All other observation goes through **triggers**, which are built on per-machine internal events.
- Triggers are created and switched on or off by queued commands, and take effect when those commands **resolve**. They run on a dedicated trigger thread.
- Each axis is stored once, in [[Entities]], and looked up by ID.
- Fault codes in the communication protocol are **tabled** for a separate protocol design session.

# Resulting Design

```
Machine (class, stable identity, the user-facing object)
├─ State: CurrentMachine / LatestQueuedMachine   immutable MachineStatePredicted snapshots (timeline state)
│    ├─ configuration (boards, pins, axes, kinematics, ...), each fact stored once
│    ├─ commanded state (positions, homed, target temps, ...)
│    ├─ fault policy (which FaultTypes may be cleared automatically)
│    └─ Triggers: ImmutableDictionary<id, Trigger>   (definitions + enabled flag)
├─ Measured        mutable, no history (temperatures, endstop states, board status)
├─ Faults          mutable, sticky latches, cleared only by ClearFaults
├─ LiveAdjustments mutable (babysteps), moved here from MachineQueue
└─ TriggerRuntime  mutable bookkeeping per trigger id (last fired, last condition result, pending event)
```

[[MachineQueue]] keeps the engine internals: the command queues, communicators and per-board state.

| Kind of state | Mutability | Reverted on fault? | Examples |
|---|---|---|---|
| Timeline state | Immutable snapshots | Predictions are discarded; confirmed state is kept | Configuration, positions, target temps, trigger definitions |
| Measured state | Mutable, swapped immutable dictionary | No | Temperatures, endstop states |
| Fault latches | Mutable, sticky | No | Heater lockout, motor overcurrent |
| Runtime bookkeeping | Mutable | No | Trigger cooldowns, edge detection |

# Questions and Answers

## Measuring simplicity
**Q: What does "simpler" mean when judging the design?**
A: Mainly fewer bugs, especially around cancel, pause, fault and reads from other threads. Locality of behavior and code organization matter too, but come second.

**Q: Should the model be described as "revert to a previous state"?**
A: No. It is **confirmed state plus discardable predictions**. Error handling is always written as a change applied to `CurrentMachine` after the predictions are discarded.

## Machine structure
**Q: Should `Machine` include its measured state and configuration in one place?**
A: Yes. `Machine` becomes a mutable class composed of an immutable `MachineStatePredicted` (timeline), `Measured`, `Faults`, `LiveAdjustments` and `TriggerRuntime`. This gives locality, since scripts and the UI hold one object, without losing the two-timeline protection.

**Q: Should the live temperature be a getter on the [[Thermometer]] record?**
A: No. Measured data is read from its separate store, e.g. `machine.Measured.GetTemp(thermometerId)`. A live getter on a snapshot would return *today's* temperature from an *old* snapshot, which breaks the rule that a snapshot never changes. `Temp` is removed from the `Thermometer` record.

**Q: How are `Measured` and `Faults` made thread-safe? (Receive threads write; the trigger thread and the UI read.)**
A: With the same pattern [[LiveAdjustments]] uses: an immutable dictionary behind a reference that writers swap. Readers never block and always see a consistent snapshot.

**Q: Should axes still be stored in both [[Entities]] and [[CompositeKinematicSystem]]?**
A: No. Each axis is stored once, in `Entities`, and looked up by ID. This removes most of the deep nested `with` chains, e.g. in `Machine.WithAxes`.

## Faults
**Q: Where do safety latches such as a heater lockout live?**
A: In `Machine.Faults`, which is mutable and sticky. A latch must never disappear because predictions were discarded. A fault event is raised when a fault is detected, and [[ClearFaultsCommand]] (which already exists as an immediate command) is extended to clear the latches. The MCU also enforces latches on its own, so they still hold if the host or the USB link fails.

**Q: Can a fault be cleared automatically, for example by a crash recovery trigger?**
A: Each fault type has a property saying whether it can be cleared automatically. Users can change it, but the defaults are cautious. For example, a user may decide their heater is so low-powered that clearing its fault automatically is no safety risk.

**Q: Where does that fault policy live?**
A: In the immutable machine configuration, set with a `SetFaultPolicyCommand` like any other setup. The command logs a warning whenever it loosens a cautious default, so the startup script records every weakened safety setting.

**Q: What form does a fault type take?**
A: A closed `enum FaultType` (e.g. `HeaterRunaway`, `HeaterUnreachable`, `ThermistorOpen`, `MotorOvercurrent`, `CommandFailed`, `WatchdogTimeout`, `EmergencyStop`). Details such as which heater or which board travel in `FaultDetectedEvent`. An enum works in `ImmutableHashSet`, IntelliSense lists the options, and it maps directly to a protocol byte. A user-extensible fault hierarchy can wait until someone needs custom fault types.

## Events
**Q: Should events live on [[EpsilonEngine]] or on each machine?**
A: On each machine. Beyond that, publicly exposed events are replaced by **triggers**, which are built on internal per-machine events. Users then don't need the C# event syntax, only delegates.

**Q: How does the UI learn that a machine was added, since that can't be a per-machine trigger?**
A: `EpsilonEngine.MachineAdded` stays as the single public event. It is the smallest exception and the only notification that can't belong to a machine.

## Triggers
**Q: What are triggers used for?**
A: Examples: notify when a print is complete, warn in the UI when a temperature limit is exceeded, update the UI when an endstop is triggered, show a message when PID autotune finishes, and crash recovery after a crash is detected. Triggers may serve safety features, but not ones that need a very fast reaction, such as motor overcurrent or crash *detection*. Those run on the MCU. Host-side triggers have USB and OS scheduling latency.

**Q: Is a trigger a registration or a command?**
A: A command. Triggers are added, and switched on or off, at given points in the program's timeline. This applies to UI triggers as well. They are set up once by the startup file, and failures still reach the UI through the `IResultMessageLogger`.

**Q: When does a trigger command take effect: when it is planned, sent or resolved?**
A: When it **resolves**, so the trigger can rely on everything in the previous command's resultant machine. Taking effect when planned could switch it on seconds before the hardware gets there.

**Q: Where do trigger definitions and their bookkeeping live?**
A: `AddTriggerCommand(trigger)` puts the definition (ID, event type, condition and effect delegates, mode, cooldown, enabled flag) into the immutable `MachineStatePredicted.Triggers`. `SetTriggerEnabledCommand(id, bool)` turns a trigger on or off. Runtime bookkeeping (when it last fired, the last condition result, a coalesced pending event) lives in the mutable `TriggerRuntime`, keyed by ID. The definitions follow the timeline and the counters don't, the same split as configuration versus measured data. A rollback must not reset a cooldown.

**Q: How is trigger bookkeeping cleaned up?**
A: A runtime entry is created the first time its trigger is evaluated. It is deleted in `ResolveCompletedCommands` when a resolved machine no longer contains its ID. Trigger IDs only ever increase, so a re-added trigger never picks up an old cooldown. Orphaned entries can't come from rollbacks, because triggers only run from `CurrentMachine` and faults never roll that back. So no background sweep is needed.

**Q: Are conditions event-based or polled?**
A: Mostly event-based. Each trigger names the event type it listens to and tests that event's data. There is also a **timer trigger** that works like RepRapFirmware's daemon. It is expressed as a `TimerTickEvent`, so both kinds run through the same pipeline.

**Q: What does the trigger API look like?**
A: A typed catalog of event records deriving from `MachineEvent` (originally called `TriggerEvent`; renamed in step 4 because the same records are the per-machine internal events): `CommandQueuedEvent`, `CommandSentEvent` (added in step 4 because the UI uses them), `CommandResolvedEvent`, `CommandFailedEvent`, `FaultDetectedEvent`, `StatusChangedEvent`, `BoardStatusEvent`, `TimerTickEvent`, and generic measurement and digital input events (which replace the originally planned `TemperatureMeasuredEvent` and `EndstopChangedEvent`; see below). Usage looks like `Trigger.On<TEvent>(condition: (e, m) => ..., effect: (e, m) => ...)` and `Trigger.OnTimer(period, condition, effect)` (originally `Trigger.Every`; renamed in step 5 to avoid confusion with `TriggerMode.Every`). Users learn one idea, IntelliSense lists the events, and the daemon behavior isn't a separate system.

**Q: How often does a trigger fire?**
A: Modes are `Once`, `Every` and `OnRisingEdge`, with **`Every` as the default**. An optional cooldown turns the trigger off for a set time after it fires, to limit how often it fires.

**Q: Which thread runs trigger effects?**
A: A dedicated trigger thread that takes jobs from a queue. Effects run in order, can be slow, and can safely call `Engine.Enqueue` and `SendImmediate` the same way a script does. Some effects will just set a flag for UI threads to read. Effects never run inside [[MachineQueue#SyncRoot]] or on a receive thread.

**Q: What happens if effects fall behind?**
A: Fault and command events are never dropped. Measurement and timer events are coalesced: each trigger keeps only the latest pending event. A timer tick is skipped if that trigger's previous run is still going. A backlog of stale temperature readings is useless.

**Q: What happens to a program-scoped trigger when a fault discards the command that would turn it off?**
A: Each trigger has a `DisableOnFault` property: an immutable set of `FaultType`s that turn the trigger off when they occur. An empty set means the trigger stays on through faults, which suits UI and recovery triggers.

**Q: What if a fault happens during startup, before the UI's trigger commands have resolved?**
A: Documented convention: startup scripts add triggers **before** any board, setup or motion command. Commands with no packets resolve as soon as nothing is in flight ahead of them, so the window closes. Letting trigger commands skip the stopped-queue check was rejected, because it adds a special case to the engine for a problem the script order already solves.

**Q: How many event types should there be?**
A: As few as possible. Events are kept generic so one type covers many kinds of hardware. For example, instead of an `EndstopChangedEvent`, a generic digital input event is raised for any digital input on any pin, which endstops, filament sensors and buttons can all use.

# Refinements Made During Implementation
- **Trigger ids are assigned when a trigger is created** (`Trigger.On`/`Trigger.OnTimer`), from a global counter, not when `AddTriggerCommand` is planned. A script knows the id immediately for `SetTriggerEnabledCommand`, and ids still only increase.
- **`RemoveTriggerCommand` was added**, since bookkeeping cleanup assumes triggers can be removed.
- **Trigger bookkeeping is only touched by the trigger thread**, so it needs no locking. Bookkeeping of removed triggers is deleted on the trigger thread (each pass, comparing with `CurrentState.Triggers`) instead of in `ResolveCompletedCommands`.
- **Each event is evaluated against the trigger definitions in `CurrentState` at the moment the event happened**, captured under the lock when the event is published. A trigger therefore never sees events from before its add command resolved, however far behind the trigger thread is.
- **Re-arming:** `DisableOnFault` turns a trigger off in its bookkeeping (not in the timeline, because commands already in flight carry snapshots with the trigger on). `SetTriggerEnabledCommand` increases the trigger's `Revision`, which re-arms it: clears the fault-off flag and lets a `Once` trigger fire again. Cooldowns are kept. A trigger sees its disabling fault already turned off.
- **Coalescing** is chosen per event type with `MachineEvent.CoalesceKey` (e.g. one pending `BoardStatusEvent` per board). Timer ticks run on the trigger thread itself, so a late timer runs once and skips missed periods.
- **Clears from the trigger thread are always automatic:** `SendImmediate` turns any `ClearFaultsCommand` sent from the trigger thread into an automatic one, so a trigger can't bypass the fault policy.

# Tabled
- **Fault codes in the communication protocol.** Deferred to a dedicated grilling session on the [[Communication Protocol]], together with planning errors while commands are in flight. See [[To Do]].

# Implementation
The implementation steps and their status are tracked in [[To Do]].
