# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Overview

Epsilon Firmware is host-side firmware (C#, .NET 10) for machines like 3D printers, pen plotters and CNC machines, inspired by Klipper/RepRap. Like Klipper, it is split into a host side and an MCU side (C++); **only the host side lives in this repo**. The project is early in development and large architectural changes are still happening.

## Commands

The solution file is `src/EpsilonFirmware.slnx` (new XML solution format; needs a recent .NET SDK).

```sh
dotnet build src/EpsilonFirmware.slnx
dotnet run --project src/EpsilonDesktop        # WPF app, Windows only
```

There is no test project and no linter configured.

Documentation (Doxygen + Obsidian markdown) is generated with `documentation/doxygen/GenerateDocs.bat`, run from inside `documentation/doxygen` (needs doxygen, GraphViz `dot`, and python3 on PATH). It rewrites wikilinks in `documentation/obsidian` in place, regenerates `documentation/obsidian_formatted_for_doxygen` (generated, don't hand-edit), then runs doxygen. `doxygen_record_filter.py` is a Doxygen input filter that turns C# records/primary constructors into classes because Doxygen can't parse them.

## Projects

- **EpsilonCore** (`net10.0`, library): almost all firmware logic. `GenerateDocumentationFile` is on, so public members without XML doc comments produce CS1591 warnings.
- **EpsilonDesktop** (`net10.0-windows`, WPF, CommunityToolkit.Mvvm): debugging/desktop UI. MVVM with `ViewModels/` and `Views/` (UserControls).
- **EpsilonPlotter**: ScottPlot-based plotting, mainly for debugging.
- **GenericHelpers**: `Result<T>`, `Option`, `OptionalResult` types.
- **UnitsNetHelpers**: extensions to the UnitsNet library (e.g. `ReciprocalDuration`, `Duration2`).

## Architecture

### Immutable machine state
`Machine` is a mutable class with a stable identity (scripts and the UI hold it; `EpsilonEngine.GetMachine(id)` looks it up). It holds:
- `CurrentState` / `LatestQueuedState`: immutable `MachineStatePredicted` records (and most of their contents: `Entities`, `MotionSystem`, axes, actuators, boards). Each command applied to a state produces a **new** `MachineStatePredicted`. Cancelling sent-but-unexecuted commands discards the predictions by setting `LatestQueuedState` back to `CurrentState`; errors are then applied as a new change to `CurrentState`. Only the engine sets these, under `MachineQueue.SyncRoot`.
- `Measured` (`MachineStateMeasured`): latest measured values (temperatures, board statuses). Never reverted; thread safe by swapping immutable dictionaries.
- `Faults` (`FaultLatches`): sticky latches keyed by `FaultType` (closed enum). Every path that stops the queue latches one; never reverted; cleared only by `ClearFaultsCommand`. An automatic clear (`ClearFaultsCommand(Automatic: true)`, used by code such as future triggers) is refused if any latched type isn't allowed by `MachineStatePredicted.FaultPolicy` (cautious default, changed with `SetFaultPolicyCommand`, which warns when loosening a default).
- `LiveAdjustments`: babystep offsets. Never reverted.

Each fact is stored once: e.g. axes live only in `Entities`, and `CompositeKinematicSystem` refers to them by id. `ICommunicator`s are mutable engine internals, so they live on `MachineQueue`. Design decisions (e.g. faults and triggers) are in `documentation/obsidian/Epsilon Firmware/Architecture Decisions/`; outstanding and completed tasks are in `documentation/obsidian/Epsilon Firmware/Epsilon Firmware/To Do.md`.

Even machine setup is done with commands (`Commands/SetupCommands/Add*Command`: add a board, pin, axis, kinematics, endstop, and so on), not by mutating a `MachineStatePredicted`.

### Commands
Queued commands implement `ICommand.EnqueueCommandSpecific(Machine initialMachine)`, which validates against the initial machine and returns a `QueuedCommand` that holds the `ErrorLevel`, a message, the `ResultantMachine`, the `DataPacket`s to send to the MCU(s) and an `ExpectedDuration`. Sequence numbers and timing headers are **not** set there; the engine adds them just before sending. `RequiresZeroVelocity` forces the motion planner to bring the machine to a stop first. Commands that come from a program carry an optional `LineNumber`.

There are three kinds of commands:
- `IScheduledCommand` (and plain `ICommand`s such as setup commands): run in order and take a known time. The resultant machine is predicted when queued.
- `IConditionalCommand`: run in order but finish at an unknown time (`MoveIntoEndstopsCommand`, `WaitForTempCommand`). The board reports a `CommandOutcome` and `Resolve` builds the real resultant machine. If `IsResultPredictable` is false the command is a **barrier**: nothing after it is planned until it resolves. If it is true, `Resolve` must not change planned state, because later commands were already planned from the prediction.
- `IImmediateCommand`: sent with `EpsilonEngine.SendImmediate` from the caller's thread, skipping every queue and the board's buffer (emergency stop, pause, resume, clear faults, babystep, status query). They are not `ICommand`s.

### Engine and command lifecycle
- `EpsilonEngine` owns one `MachineQueue` per machine and runs a single background `MainLoop` thread, started on the first `AddMachineQueue`. The loop waits on an `AutoResetEvent` that is set when commands are enqueued or packets arrive.
- `MachineQueue` moves commands through these stages: `CommandsToEnqueue` → `Queued` (step times not solved yet, waits in `MoveQueue`) → `ReadyToSend` → `InFlight` (sent; tracked per board by sequence number in `BoardState`) → resolved. Commands resolve strictly in queue order once all of their packets have completed. It advances its `Machine`'s `LatestQueuedState` when commands are queued and `CurrentState` when they resolve.
- **Threading:** the main loop, the communicators' receive threads and `SendImmediate` callers all touch a `MachineQueue`. Everything except `CommandsToEnqueue` is guarded by `MachineQueue.SyncRoot`; use `RunLocked`, which raises events (queued with `DeferEvent`) only after releasing the lock. The exception is solving moves: `EnqueueNextCommand` returns a `MoveSolveJob` (a copy of the `MoveQueue`), the main loop solves it with the lock released, and `CommitSolvedMoves` applies it only if `MachineQueue.PlanningGeneration` (incremented by `ClearAllUnresolvedCommands`) hasn't changed. Trigger effects must not block on the UI thread (use `Dispatcher.BeginInvoke`), because startup scripts can call `CompleteAllCommands` on the UI thread.
- Statuses (`MachineQueueStatus`): `Running`, `Pausing`, `Paused`, `Stopped` (fault, needs `ClearFaults`), `EmergencyStopped`. A failed conditional command, a board fault report or a watchdog timeout calls `Fault`: it latches a fault, pauses the boards, discards all unresolved commands and stops the queue. When planning, a `QueuedCommand` with `Warning` is logged and still runs, `Unnecessary` is logged and skipped, and `Error` latches `CommandInvalid` and stops planning.
- Events: the engine publishes typed `MachineEvent` records (`Machines/Events/`: `CommandQueuedEvent`, `CommandSentEvent`, `CommandResolvedEvent`, `CommandFailedEvent`, `FaultDetectedEvent`, `StatusChangedEvent`, `BoardStatusEvent`) on each machine's internal `Machine.EventRaised` stream with `MachineQueue.PublishEvent` (deferred until the lock is released, in order). Each event carries the `CurrentState` at the time it happened.
- Triggers (`Machines/Triggers/`): `Trigger.On<TEvent>(name, condition, effect)` or `Trigger.OnTimer(name, period, condition, effect)` (timer), customized with `with` (`Mode`, `Cooldown`, `DisableOnFault`). Added/enabled/removed with `Commands/TriggerCommands/` and take effect when those commands resolve; definitions live in `MachineStatePredicted.Triggers`. `TriggerDispatcher` runs conditions and effects in order on one dedicated thread (never under a lock), keeps mutable bookkeeping in `Machine.TriggerRuntime` (trigger thread only), coalesces events that have a `CoalesceKey`, and runs timer ticks. A `ClearFaultsCommand` sent from the trigger thread is always automatic.
- The only public event is `EpsilonEngine.MachineAdded`, raised synchronously inside `AddMachineQueue` before anything else can be queued. The desktop UI observes machines only through triggers: its `MachineAdded` handler and view models enqueue `AddTriggerCommand`s there, so UI triggers always come first. Scripts should likewise add their triggers right after `AddMachineQueue`. Trigger effects that touch bound properties must use `Helpers.RunOnUiThread` (`BeginInvoke`). In WPF files, alias `Trigger` because `System.Windows.Trigger` conflicts.
- `ClockSync` estimates each board's clock from `CLOCK_SYNC_REQUEST`/`RESPONSE` exchanges. Once synced, queued packets get an `AtClock` start tick (one shared start time across boards). Before sync, or while a conditional command is unresolved on that board, they get `AfterPrevious`.
- Babystep offsets are mutable `Machine.LiveAdjustments`, not part of the immutable `MachineStatePredicted`.

### Communication protocol
`DataPacket` byte layout: `[0]` data length (max 255), `[1]` sequence number, `[2]` `CommandCode`, then the payload. Queued packets have a 9 byte `CommandTiming` header at the start of the payload. Code ranges: 1–127 queued, 128–191 immediate, 240–255 board-to-host. Completion (`COMMAND_COMPLETE`/`COMMAND_RESULT`) and buffer space (`BUFFER_BYTES_FREED`) are separate messages. The full protocol, which the MCU-side C++ firmware must match, is in `documentation/obsidian/Epsilon Firmware/Epsilon Firmware/Communication Protocol.md`; update it whenever packet formats change. `SerialCommunicator` (System.IO.Ports) implements `ICommunicator`; `Send` must be thread-safe and must not check buffer space.

### Units
Physical quantities use UnitsNet types throughout (`Length`, `Angle`, `Duration`, `RotationalSpeed`, ...), not raw doubles. `Units/` defines `DefaultUnits`, `CommunicationUnits` (units used when encoding to MCU bytes) and `DisplayUnits`.

### Error handling
Fallible operations return `GenericHelpers.Result<T>` (implicitly convertible from a value or an `Exception`) or `OptionalResult`, not exceptions. Check `IsSuccess` before reading `.Value`; the accessors throw on the wrong branch. User-facing messages go through `IResultMessageLogger`.

### Desktop scripting
EpsilonDesktop configures machines with **C# scripts** run through Roslyn (`CSharpScript.RunAsync` in `MainViewModel`), using `ScriptGlobals` as globals (exposes `Engine` and `TextboxResultLogger`). A startup script runs on launch; its path is `AppSettings.StartupFilePath`, stored in `%APPDATA%/.../settings.json` (see `EpsilonDesktop/Constants.cs`). `sample_data/StartupFile.cs` is an example startup script that builds a SCARA machine on a BTT Octopus Pro. It is not compiled with the solution.

## Documentation

Design notes live in the Obsidian vault at `documentation/obsidian/Epsilon Firmware/` (Architecture, Primary Classes, Communication Protocol, Event System, Unique Problems). In those notes, link to classes as `[[ClassName]]` and to members as `[[ClassName#MemberName]]`.

# Code Styling
- Prefer `Regex myRegex = new();` over `var myRegex = new Regex();`
- In each file order code elements as follows:
  - Enums
  - Records
  - Structs
  - Classes
  - Constants
  - Member variables
  - Properties
  - Functions (in depth first search order)
- Use XML documentation on every class, record, enum, function, and property. 
	- Include descriptions of the input and output variables.
	- List any specific exception types that could be thrown by the function.
	- Use `<see cref="member"/>` tags to reference other code members so renaming the member updates the XML documentation.