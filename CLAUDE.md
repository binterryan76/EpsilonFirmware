# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Overview

Epsilon Firmware is firmware for machines like 3D printers, pen plotters and CNC machines, inspired by Klipper/RepRap. Like Klipper, it is split into a host side (C#, .NET 10, in `src_host`) and an MCU side (C++20, in `src_mcu`), both in this repo. The project is early in development and large architectural changes are still happening.

## Commands

The solution file is `src_host/EpsilonFirmware.slnx` (new XML solution format; needs a recent .NET SDK). It lists `src_mcu` as a solution folder of files; the C++ is built by CMake, not by the solution.

```sh
dotnet build src_host/EpsilonFirmware.slnx
dotnet run --project src_host/EpsilonDesktop        # WPF app, Windows only
dotnet test src_host/EpsilonCore.Tests              # xUnit tests; also builds the MCU desktop DLL
dotnet test src_host/EpsilonCore.Tests --filter "FullyQualifiedName~MoveTests"   # one class
dotnet test src_host/EpsilonCore.Tests -p:SkipMcuBuild=true   # without a C++ toolchain (native tests fail)
```

The MCU side is built with CMake presets, from `src_mcu`:

```sh
cmake --preset desktop && cmake --build --preset desktop   # build/desktop/bin/epsilon_mcu_desktop.dll
cmake --preset rp2040  && cmake --build --preset rp2040    # build/rp2040/ports/rp2040/epsilon_rp2040.uf2
```

Toolchain setup:
- **Desktop DLL:** CMake 3.25+ and a C++20 compiler: MSVC (Visual Studio with "Desktop development with C++", which also bundles CMake) on Windows, gcc or clang elsewhere. The `desktop` preset uses the platform's default generator (Visual Studio on Windows). `EpsilonCore.Tests` runs `cmake --preset desktop` (once) and `cmake --build --preset desktop` after every build and copies the DLL next to the tests. It finds CMake through `-p:CMakeExe=...`, then `PATH`, then Visual Studio's bundled copy (via `vswhere`).
- **RP2040:** the Pico SDK submodule and its TinyUSB submodule (`git submodule update --init src_mcu/lib/pico-sdk`, then `git -C src_mcu/lib/pico-sdk submodule update --init --depth 1 lib/tinyusb`), Python 3, and the Arm GNU toolchain, Ninja, `pioasm` and `picotool`. The easiest way to get them is the Raspberry Pi Pico VS Code extension: it installs them in `~/.pico-sdk`, and `cmake/PicoExtensionTools.cmake` finds them there, so the preset then works from any shell. Tools on `PATH` or passed with `-DPICO_TOOLCHAIN_PATH=...`, `-Dpicotool_DIR=...` and `-Dpioasm_DIR=...` win. Without prebuilt `pioasm`/`picotool` the SDK downloads and builds them with a native compiler.

There is no linter configured.

Documentation (Doxygen + Obsidian markdown) is generated with `documentation/doxygen/GenerateDocs.bat`, run from inside `documentation/doxygen` (needs doxygen, GraphViz `dot`, and python3 on PATH). Doxygen reads `src_host` and `src_mcu` (not the Pico SDK). It rewrites wikilinks in `documentation/obsidian` in place, regenerates `documentation/obsidian_formatted_for_doxygen` (generated, don't hand-edit), then runs doxygen. `doxygen_record_filter.py` is a Doxygen input filter that turns C# records/primary constructors into classes because Doxygen can't parse them.

## Projects

`src_host` (C#):
- **EpsilonCore** (`net10.0`, library): almost all firmware logic. `GenerateDocumentationFile` is on, so public members without XML doc comments produce CS1591 warnings.
- **EpsilonDesktop** (`net10.0-windows`, WPF, CommunityToolkit.Mvvm): debugging/desktop UI. MVVM with `ViewModels/` and `Views/` (UserControls).
- **EpsilonPlotter**: ScottPlot-based plotting, mainly for debugging.
- **EpsilonCore.Tests** (xUnit): tests for EpsilonCore. `TestMachines` builds machines from setup commands (a homed SCARA machine needs no engine; `ScaraWithDrivers` gives its steppers drivers so moves send curves) with `TestMachines.Identity()`, the identity the desktop firmware reports; `Fakes/FakeBoard` is an `ICommunicator` that runs the real firmware core (the desktop DLL) in real time on a driver thread, with fault injection on the wire (`DropProbability`, `CorruptProbability`, `Delay`) and test hooks (`AutoComplete`/`CompleteNext`, `ReportStop`, `FailSends`, `Restart`, `ReportFault`, `SkipTime`, `SetPin`, `PinOutput`, `Stepper`, `SetTemperature`, `Received`/`ReceivedQueued` as decoded messages), so engine tests run the real planner, I/O thread, link and firmware without hardware.
- **GenericHelpers**: `Result<T>`, `Option`, `OptionalResult` types.
- **UnitsNetHelpers**: extensions to the UnitsNet library (e.g. `ReciprocalDuration`, `Duration2`).

`src_mcu` (C++20, CMake; no heap after setup, no exceptions, no RTTI, fixed-size buffers):
- **`core/`**: the portable firmware (`epsilon_core` static library). Ports own one `epsilon::Firmware` (`firmware.hpp`; statically allocated) and call `setup()` once and `poll()` repeatedly. It splits frames, runs the link and the command buffer (completions, clock sync replies with a restart id, `PAUSE`, `RESUME`, `EMERGENCY_STOP`, `CLEAR_FAULTS`, `STATUS_QUERY`, `RESET`, blink, homing and wait-for-temperature), steppers (`CONFIG_STEPPER`; `MOVE` runs for its duration and updates the steppers' positions, without steps yet), pin watches (`WATCH_PIN`), fault reports, and the board-side hold (5 minutes without the host), and has test hooks (`hold_commands`, `complete_next`, `report_stop`, `report_fault`).
- **`core/include/epsilon/hal.hpp`**: the `Hal`, a link-time interface. The core only declares its functions (clock ticks, bytes to and from the host, a random number, the board's name, unique id and pin list for `IDENTIFY`, digital inputs and outputs, thermometers in millikelvin, and a trace of accepted messages); each port defines them.
- **`core/include/epsilon/link.hpp`**, **`packing.hpp`**: the link (`epsilon::link::Link`) and packing (`epsilon::packing`), the same rules as the host's `LinkWindow` and `Packing`.
- **`core/include/epsilon/schema.hpp`, `framing.hpp`, `vlq.hpp`**: the protocol v2 encoder and decoder generated from `protocol.def` by X-macros (`epsilon::protocol`), and COBS + CRC16 framing. CMake passes the schema hash as `EPSILON_SCHEMA_HASH`.
- **`ports/desktop`**: the core as a shared library (`epsilon_mcu_desktop`), driven by the C API in `epsilon_desktop.h` (ABI 6): up to 16 boards by handle, each with a simulated clock that only moves when advanced, byte queues, simulated input pins, recorded outputs, steppers' positions and thermometers, and a log of accepted messages. Not thread safe (`NativeBoard.BoardLock`). It also exports the schema, CRC and framing functions for cross tests. `EpsilonCore.Tests/Fakes/NativeBoard` declares it for P/Invoke; bump `EPSILON_DESKTOP_ABI_VERSION` and `NativeBoard.EXPECTED_ABI_VERSION` together when the C API changes.
- **`ports/rp2040`**: RP2040 boards (BTT SKR Pico) on the Pico SDK (`lib/pico-sdk`, a git submodule); builds a `.uf2`. The host connection is USB CDC on TinyUSB directly (own descriptors in `usb_descriptors.c`, `tud_task()` called from `hal::read_from_host`; not `pico_stdio_usb`); opening the port at 1200 baud reboots into BOOTSEL. GPIOs are set up on first use. `sample_data/SkrPicoBlink.cs` connects to one, identifies it and blinks a pin.
- **`protocol.def`**: the message definitions shared by both sides (format in `Communication Protocol.md`). `EpsilonCore` embeds it from that path as the resource `Constants.PROTOCOL_DEFINITION_RESOURCE`.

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
Queued commands implement `ICommand.EnqueueCommandSpecific(Machine initialMachine)`, which validates against the initial machine and returns a `QueuedCommand` that holds the `ErrorLevel`, a message, the `ResultantMachine`, the `BoardMessage`s to send to the board(s) (`Messages`) and an `ExpectedDuration`. Timing prefixes are **not** set there; the engine adds them just before sending, and boards number queued commands themselves. `RequiresZeroVelocity` forces the motion planner to bring the machine to a stop first. Commands that come from a program carry an optional `LineNumber`.

There are three kinds of commands:
- `IScheduledCommand` (and plain `ICommand`s such as setup commands): run in order and take a known time. The resultant machine is predicted when queued.
- `IConditionalCommand`: run in order but finish at an unknown time (`MoveIntoEndstopsCommand`, `WaitForTempCommand`). The board reports a `CommandOutcome` and `Resolve` builds the real resultant machine. If `IsResultPredictable` is false the command is a **barrier**: nothing after it is planned until it resolves. If it is true, `Resolve` must not change planned state, because later commands were already planned from the prediction.
- `IImmediateCommand`: sent with `EpsilonEngine.SendImmediateAsync` (or the blocking `SendImmediate`), handled on the I/O thread, skipping every queue and the board's buffer (emergency stop, pause, resume, clear faults, babystep, status query, watch pin). They are not `ICommand`s.

### Engine and command lifecycle
- `EpsilonEngine` is a thin, `IDisposable` facade over two owners (threads started on the first `AddMachineQueue`, configured with `EngineOptions`): the `Planner` (a scheduler thread plus a pool of workers; owns one `MachinePlan` per machine, and at most one worker holds a machine at a time) and the `IoManager` (one thread at `ThreadPriority.Highest`, pinned to the last core; owns one `MachineIo` per machine). The scheduler serves machines with mailbox messages first, then urgent ones (less than `Constants.PLANNING_HORIZON_SECONDS` planned, earliest `PlannedUntil` first), then the rest round-robin, in 10 ms chunks. Queued moves with nothing pending behind them are only solved (ending at zero velocity) once the machine is running low. `Dispose` shuts every machine down safely (`PAUSE`, `HEATERS_OFF`, `MOTORS_DISABLE`; the machine is left `Paused` and unhomed) and disconnects the boards.
- Commands move through these stages: `MachinePlan.Pending` → `MachinePlan.Queued` (step times not solved yet, waits in `MoveQueue`) → handed off in a `PlannedCommandsMessage` batch → `MachineIo.ReadyToSend` → `MachineIo.InFlight` (sent; tracked per board by command number in `BoardIo`) → resolved. Commands resolve strictly in queue order once all of their messages have completed. The planner advances `Machine.LatestQueuedState`; the `IoManager` advances `CurrentState`.
- **Threading:** there are no shared locks. Every field has a single writer, and the owners talk only through their inboxes (`Engine/EngineMessages.cs`; `Post` is safe from any thread). Communicators' receive threads only split bytes into frames (`FrameSplitter`) and post `FrameReceivedMessage`. Other threads read only published values (`MachineIo.Status`, `AllowsPlanning`, `LastAcceptedBatchId`, `Machine.CurrentState`/`LatestQueuedState`, which are volatile). After a pause, fault or emergency stop the `IoManager` increments `MachineIo.Generation` and posts `ResetToMessage`; batches and failures from an older generation are dropped. An unpredictable conditional command is a barrier: the `IoManager` posts `BarrierResolvedMessage` when it resolves. Exceptions on either thread latch `FaultType.InternalError` on that machine only. `EpsilonEngine.SendImmediate` blocks (with a timeout in `Constants`), so never call it on the I/O thread; await `SendImmediateAsync` or `WhenAllCommandsComplete(machineId)` instead. Trigger effects must not block on the UI thread (use `Dispatcher.BeginInvoke`), because scripts can block the UI thread in `SendImmediate`.
- Statuses (`MachineQueueStatus`): `Running`, `Pausing`, `Paused`, `Stopped` (fault, needs `ClearFaults`), `EmergencyStopped`. A failed conditional command, a board fault report or a watchdog timeout calls `IoManager.Fault`: it latches a fault, pauses the boards, discards all unresolved commands and stops the queue. When planning, a `QueuedCommand` with `Warning` is logged and still runs, `Unnecessary` is logged and skipped, and `Error` makes the planner post `PlanFailedMessage` (latches `CommandInvalid`), discard its pending commands and stop planning until faults are cleared; the commands before it still run. A command that can't be sent (missing communicator, too long for one frame with its timing) calls `IoManager.StopBeforeCommand`: commands already sent finish, that command and everything after it are discarded. Once a message is on a board's link it is sure to arrive unless the board is lost. `ClearFaults` is refused while sent commands are still in flight, and resets the planner to `CurrentState`.
- Communication faults: a queued command must be acked by all its boards `Constants.RECOVERY_DEADLINE_SECONDS` before it is due (`IoManager.CheckRecoveryDeadlines`); otherwise it and everything after it are cancelled on every board (`CANCEL_FROM`, sent ahead of queued frames with `BoardIo.SendImmediateAhead`), `CommunicationFailed` is latched and the commands before it still finish. A board is lost when a send to it fails or, once it has answered a clock sync request, after `Constants.LINK_MAX_RESENDS_WITHOUT_REPLY` link resends with nothing received or `Constants.BOARD_LOST_AFTER_SECONDS` of silence; a running machine keeps running until a deadline is missed, and a board back in time loses nothing. A board that starts its own link session has restarted. The board keeps its id and is polled every second, and the other boards hold for `Constants.COMMUNICATION_HOLD_SECONDS` before the host turns them off. A reconnected board carries on if the host still tracks everything it holds, and is otherwise paused; if it rebooted (new restart id in `CLOCK_SYNC_RESPONSE`), its timeout fired or the hold expired, the machine is rebuilt with the initialization routine passed to `AddMachineQueue` (`RESET` to every board, empty state keeping triggers, faults cleared). A failed rebuild latches `InitializationFailed`; retry with `EpsilonEngine.ReinitializeAsync`.
- Events: the engine publishes typed `MachineEvent` records (`Machines/Events/`: `CommandQueuedEvent`, `CommandSentEvent`, `CommandResolvedEvent`, `CommandFailedEvent`, `FaultDetectedEvent`, `StatusChangedEvent`, `BoardStatusEvent`, `DigitalInputChangedEvent`) on each machine's internal `Machine.EventRaised` stream: `CommandQueuedEvent` from the planner thread, the rest from the I/O thread with `MachineIo.PublishEvent`. Each event carries the `CurrentState` at the time it happened.
- Triggers (`Machines/Triggers/`): `Trigger.On<TEvent>(name, condition, effect)` or `Trigger.OnTimer(name, period, condition, effect)` (timer), customized with `with` (`Mode`, `Cooldown`, `DisableOnFault`). Added/enabled/removed with `Commands/TriggerCommands/` and take effect when those commands resolve; definitions live in `MachineStatePredicted.Triggers`. `TriggerDispatcher` runs conditions and effects in order on one dedicated thread (never under a lock), keeps mutable bookkeeping in `Machine.TriggerRuntime` (trigger thread only), coalesces events that have a `CoalesceKey`, and runs timer ticks. A `ClearFaultsCommand` sent from the trigger thread is always automatic.
- The only public event is `EpsilonEngine.MachineAdded`, raised synchronously inside `AddMachineQueue` before anything else can be queued. The desktop UI observes machines only through triggers: its `MachineAdded` handler and view models enqueue `AddTriggerCommand`s there, so UI triggers always come first. Scripts should likewise add their triggers right after `AddMachineQueue`. Trigger effects that touch bound properties must use `Helpers.RunOnUiThread` (`BeginInvoke`). In WPF files, alias `Trigger` because `System.Windows.Trigger` conflicts.
- `ClockSync` estimates each board's clock from `CLOCK_SYNC_REQUEST`/`RESPONSE` exchanges. Once synced, queued commands get an `AtClock` start tick (one shared start time across boards). Before sync, or while a conditional command is unresolved on that board, they get `AfterPrevious`.
- Live adjustments are mutable `Machine.LiveAdjustments`, not part of the immutable `MachineStatePredicted`: babystep offsets, temperature offsets, the speed factor S and the boards' virtual clock rate k. Moves are solved at S (`MotionPlanner.SpeedFactor`; requested speed × S). `SetSpeedFactorCommand` is handled on the I/O thread: commands sent or starting within `Constants.FROZEN_WINDOW_SECONDS` are kept and slowed by k = min(1, S / m) on the boards' virtual clocks, and the rest are replanned (`ResetToMessage` with `IsReplan`) behind a `RestoreTimeScaleCommand` that returns k to 1. Boards reset k to 1 whenever they discard their queues. Only pins added with `LiveAdjustable` accept `SetPinOutputCommand`; endstops and heaters refuse them.

### Planning and run-time estimates
`Planning/` is pure (no queue, communicator, lock or thread) and public, so it can be used and tested without hardware. `MotionPlanner` plans commands one at a time from a `MachineStatePredicted` (`Plan`, `Flush`, `Reset`) and solves moves in batches; solved move commands carry their duration in `ExpectedDuration`. `RunTimePreview` plans with its own `MotionPlanner` and keeps only durations (`EpsilonEngine.EstimateRunTime` previews a program before it runs). `RunTimeEstimator`/`ThermalEstimate` estimate conditional commands through `IConditionalCommand.EstimateDuration` (homing per axis, heaters at their `HeatingRate`) into `QueuedCommand.EstimatedDuration`. `Machine.RemainingRunTime` combines the I/O thread's unresolved commands with the planner's spare-time preview of what it can't plan yet. Spare-time planning stops beyond `Constants.PLAN_MEMORY_BUDGET_BYTES` of unresolved data packets.

### Communication protocol
Protocol v2 is being built in stages (decided in `Architecture Decisions/Communication Protocol v2.md`, specified in `Epsilon Firmware/Communication Protocol.md`, staged in `To Do.md`): messages defined once in `src_mcu/protocol.def`, COBS + CRC16 framing, a sliding-window link and several messages per frame, with the host and the C++ firmware built in parallel and tested against each other through the desktop DLL. Stages 1 to 4 are done, except stage 3's hardware milestone with an SKR Pico, which waits for the board; stage 5 (motion) is in progress (part 1 of 4: curves on the wire).

- **Messages:** `Communication/CommunicationSchema` parses the embedded `protocol.def` (`Load()`, called by the `EpsilonEngine` constructor) and encodes and decodes messages with count, type, unit and range checks; `DecodedMessage` reads fields by name; `CommunicationSchema.Describe` decodes bytes for logs. Commands build their messages (`QueuedCommand.Messages` with `WithMessages`, `IImmediateCommand.CreateMessages`) as `BoardMessage`s; `WithMessages` refuses a message too long for its kind (245 bytes queued, 56 immediate). `CommandEncodingTests` checks every command type, so a new command type needs a case there. Conditional commands decode their `COMMAND_RESULT` data with `CommunicationSchema.DecodeResult`.
- **Wire:** `Framing` (COBS + CRC16 + `0x00`, frames of at most 64 bytes), `LinkWindow` (sequence numbers, cumulative acks, NAK, go-back-N, immediates acted on ahead of gaps once, sessions with `RESYNC`, unsequenced frames for the emergency stop's fast path) and `Packing` (entries with a length header; long queued commands split across frames). Each board's `Engine/BoardIo` holds its link and does `SendQueued`, `SendImmediate`, `Transmit` and `Receive`. A queued command is its `CommandTiming` prefix (mode byte, then a VLQ delay or an SVLQ delta from the previous `AtClock` tick) and its message. Boards number queued commands from 0 per session and report 16-bit numbers, which `BoardIo` extends. Completions come from the cumulative `PROGRESS` (and `COMMAND_RESULT` for conditional commands), which also reports the bytes freed.
- **Identity:** the engine sends `RESET` and `IDENTIFY` when a communicator is added; queued commands wait until the board is identified. Scripts call `EpsilonEngine.IdentifyBoardAsync` and pass the `BoardIdentity` (name, firmware version, schema hash, clock, buffer size, pins with capabilities) to `Board`; pins are added by the board's names for them (`new Pin("GPIO5", ...)`), resolved by `AddPinCommand`. A mismatched schema hash or `Constants.FIRMWARE_VERSION` (bump with `epsilon::FIRMWARE_VERSION`) latches `ProtocolMismatch`.
- **Motion:** an `IStepper` (`StepperMotor`, `StepperMotorLinear`) with a `StepperDriver` is set up on its board when added (`CONFIG_STEPPER`, one of the board's 8 steppers). When the planner releases a solved move, `Planning/MoveEncoder` samples each stepper's motion, `Planning/CurveFitter` fits cubic Hermite segments in substeps (1/256 microstep) within the stepper's `FitTolerance`, and each board gets `MOVE` messages (several back to back for a long move: a command's later messages to the same board are sent `AfterPrevious`). Moves start and end on whole microsteps, so a stepper's board position is the rounded planned position.
- **Faults and pins:** a faulting board sends `FAULT_REPORT` (codes in the `FAULT` enum of `protocol.def`), which `FaultReport` maps by name to a `FaultType` (add new codes to `FaultReport.FaultTypes`; a test checks every code is mapped), then a `Faulted` `STATUS_REPORT`. `WatchPinCommand` (immediate) starts `PIN_CHANGED` reports, which raise `DigitalInputChangedEvent` and update `Machine.Measured.DigitalInputs`.
- **Transport:** `ICommunicator` is a byte stream (`Send(ReadOnlySpan<byte>)`, `BytesReceived` event) that reports `ResendTimeout` and `WindowFrames`; the board's buffer size comes from its identity. `SerialCommunicator` (System.IO.Ports) implements it; `Send` must be thread-safe (the emergency stop's fast path sends from the caller's thread) and must not interleave two calls' bytes.

Code ranges: 1–127 queued, 128–191 immediate, 240–255 board-to-host. Update `Communication Protocol.md` whenever the protocol changes.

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