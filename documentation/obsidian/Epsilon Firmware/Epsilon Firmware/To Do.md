Tasks for Epsilon Firmware. Decisions and the reasons behind them live in the notes under `Architecture Decisions`; this page only tracks the work.

# Outstanding

## Engine threading refactor
Decided in [[Engine Threading]]. The app must build and run after each stage, and each stage is committed on its own.

**Stage 1: renames only (one commit). Done.**
- Renamed `MachineState` → [[MachineStatePredicted]] and `MeasuredValues` → [[MachineStateMeasured]] in the code, `CLAUDE.md` and the Obsidian links.

**Stage 2: solve moves outside the lock. Done.**
- In today's single `MainLoop`, `EnqueueNextCommand` returns a `MoveSolveJob` (a copy of the `MoveQueue` and the precisions) instead of solving under `SyncRoot`. The loop runs `SolveAllMoves` on it with the lock released, then `CommitSolvedMoves` marks the commands ready to send under the lock.
- Added `MachineQueue.PlanningGeneration`. `ClearAllUnresolvedCommands` (pause, fault, emergency stop) increments it, and a commit with an older generation is discarded.
**Stage 3: split the engine into `Planner` and `IoManager`. Done.**
- `EpsilonEngine` becomes a thin facade (`AddMachineQueue`, `EnqueueCommands`, `SendImmediate`, `Dispose`).
- Split [[MachineQueue]] into `MachinePlan` (owned by the `Planner`) and `MachineIo` (owned by the `IoManager`). Every field has a single writer. Remove `SyncRoot`.
- Give each owner one inbox (`Channel`). `Planner` messages: `CommandsEnqueued`, `ResetTo(state, generation)`, `BarrierResolved(state)`, `ReplanMotion(SpeedFactor)`. `IoManager` messages: `PacketReceived`, `PlannedCommands`, `PlanFailed`, `SendImmediate`, `Dispose`.
- Make `ReadyToSend` a single-producer, single-consumer queue.
- Communicators' receive callbacks only post `PacketReceived`. Move sequence numbers and buffer counters from [[ICommunicator]] into `BoardState`.
- Publish `CurrentState`, `LatestQueuedState`, `MachineStateMeasured`, `Faults`, status and each board's scheduled end as immutable snapshots (`Volatile.Write`).
- The `IoManager` waits on its inbox or its earliest deadline (watchdog, pause timeout, clock sync) instead of fixed 20 ms and 500 ms waits.
- Catch exceptions on engine threads: latch a new `FaultType.InternalError` on that machine only and keep the thread running.
- Add `Task<Result> SendImmediateAsync` (message with a `TaskCompletionSource`). `Result SendImmediate` blocks on it with a timeout in `Constants` and asserts that it isn't on the `IoManager` thread. Emergency stop sends from the caller's thread first, then posts.
- Replace `CompleteAllCommands` with `Task<Result> WhenAllCommandsComplete(machineId)`. Update the startup scripts.
- Make `EpsilonEngine` `IDisposable` and delete the finalizer. `Dispose` stops the threads, stops motion, turns heaters off, disables motors and disconnects the communicators.
- In the desktop app, ask for confirmation before disposing while a machine is running or heating.
- Differences from the plan:
	- The inboxes are `BlockingCollection`s, not `Channel`s: both owners are dedicated threads that block, and the `IoManager` needs a timed wait (`TryTake(timeout)`).
	- No separate single-producer, single-consumer `ReadyToSend`: planned commands arrive as `PlannedCommandsMessage` batches, so only the `IoManager` touches `ReadyToSend`.
	- The `Planner` is one thread for now; the pool is stage 4.
	- Snapshots: `CurrentState` and `LatestQueuedState` were already volatile, and `MachineStateMeasured` and `Faults` already swap immutable dictionaries. Status is published as `MachineIo.Status`. Each board's scheduled end isn't published yet because nothing outside the `IoManager` reads it.
	- `Dispose` sends `EMERGENCY_STOP` as the safe shutdown, because the protocol has no heater-off or motor-disable command yet. See stage 4 of "Communication protocol v2" below.
	- After a `CommandInvalid`, the planner discards the commands it hadn't planned yet, so clearing the fault doesn't run commands planned from a state the invalid command never reached. The commands before the invalid one are solved and still run.
	- Faults found while sending follow the rule "commands before the faulting command still run, everything after it is discarded" where the protocol allows it. If a command can't be sent and no board has received any of it (a missing communicator, a bad timing header, or a send failure on its first packet), the commands already sent finish and the rest is discarded without pausing the boards. If some boards already received part of it, every board is paused, everything is discarded and all axes are unhomed (`PositionLost`), because a sent packet can't be taken back. `CANCEL_FROM` replaces this in stage 3 of "Communication protocol v2" below.
	- `ClearFaults` is refused while commands sent before the fault are still in flight, because boards empty their buffers when they clear faults. It also resets the planner to `CurrentState`, which may differ from the prediction it stopped at.

**Stage 4: worker pool and priorities. Done.**
- `Planner` worker pool. The default count lives in `EpsilonCore.Constants` (for example `max(1, ProcessorCount - 1)`) and a setting overrides it. It is never tied to Debug or Release.
- At most one worker holds a machine at a time.
- Two-tier priority queue: urgent (keep 4 s planned, earliest run-dry first) and spare (plan beyond 4 s, round-robin, in chunks). Machines with a full horizon or an unresolved barrier leave the queue, and a resolved barrier makes the machine urgent with its deadline set to now.
- Replace the "flush when the input queue is empty" rule with this time-based horizon.
- `IoManager` thread: `ThreadPriority.Highest` and pinned to one core.
- Consider parallelizing the per-move steps of `SolveAllMoves` (`Parallel.For`). Not done yet: measure first, once moves produce curve segments (stage 5 of "Communication protocol v2").
- How it was built:
	- A scheduler thread owns the inbox and the priority decision; workers take machines from a work queue and hand them back with `WorkerDoneMessage`. Messages for a machine wait in `MachinePlan.Mailbox` and the worker holding the machine applies them first, so no lock is needed. Machines with messages are served before urgent planning.
	- `MachinePlan.PlannedUntil` is the run-dry time: each handed-off command adds its `ExpectedDuration`. Moves had no expected duration, so a move's solved duration (its last point's `Time`) is now attached when it is handed off.
	- Queued moves with nothing pending behind them are solved (ending at zero velocity) only once the machine has less than `Constants.PLANNING_HORIZON_SECONDS` planned; the scheduler wakes at that moment. An idle machine still flushes at once.
	- Workers plan in chunks of `Constants.PLANNING_CHUNK_MILLISECONDS` (10 ms) and stop early if new messages arrive or an urgent machine stops being urgent.
	- The worker count is `EngineOptions.PlannerWorkerCount` (default `Constants.DEFAULT_PLANNER_WORKER_COUNT`), set in the desktop app's settings window (applies after a restart).
	- The `IoManager` thread is pinned to the last logical processor on Windows and Linux (`EngineOptions.PinIoThread`, default on); a warning is logged if pinning fails. The scheduler runs at `AboveNormal`, workers at normal priority.

**Stage 5: pure planner and run-time estimates. Done.**
- Extract a pure `MotionPlanner`: `(MachineStatePredicted, commands) → planned commands with exact durations`, independent of the queue, the communicators and threads.
- Plan the whole program ahead in spare time, and support run-time previews before a program runs.
- Run-time estimates as a single number: homing 10 s per axis, heaters at their `HeatingRate`, instant commands and user inputs 0 s. Previews start from measured temperatures, or 25 °C if not connected. Waiting for cooling uses the heating rate for now. Recompute continuously during a run (remaining time divided by `k`).
- Add `HeaterKind` (`Hotend`, `Bed`, `Chamber`, `Other`) and `HeatingRate` to [[Heater]], defaulting to 1.5, 0.1, 0.02 °C/s (and a value for `Other`), overridable in `AddHeaterCommand`.
- Memory budget for solved plans per machine (`Constants`, for example 256 MB). Beyond it, compute durations only and discard step data.
- How it was built:
	- `Planning/MotionPlanner` (pure, public): `Plan(command)` returns a `PlanStep` (`Planned`, `Skipped` or `Invalid`, plus the commands released for sending), `Flush()` and `Reset(state)`. The live `Planner` and previews both use it, so the planning rules live in one place.
	- `Planning/RunTimePreview` plans commands with its own `MotionPlanner` and keeps only durations. `RunTimePreview.Estimate(state, commands, temps)` previews a whole program; `EpsilonEngine.EstimateRunTime(machineId, commands)` previews from `LatestQueuedState` with measured temperatures. The preview works in steps and accepts appended commands, so the planner runs it in spare time (a fourth, lowest tier) for pending commands it can't plan for real (behind homing, while paused, or beyond the memory budget).
	- `Planning/RunTimeEstimator` and `ThermalEstimate`: moves use their solved durations, conditional commands use the new `IConditionalCommand.EstimateDuration` (homing `Constants.HOMING_ESTIMATE_SECONDS_PER_AXIS` per endstop; waiting for a temperature uses a model where each controller moves toward its target at its heater's `HeatingRate`, or the timeout if the target never reaches the range). The estimate goes in the new `QueuedCommand.EstimatedDuration`; `RunTimeEstimate` is that or `ExpectedDuration`.
	- `Machine.RemainingRunTime` is one number: the I/O thread's unresolved commands (minus the running command's elapsed time) plus the planner's preview of pending commands and its estimate of the moves waiting for more moves. `IsRunTimeEstimateComplete` is false while the preview is still catching up. The desktop machine view shows it every second.
	- `Heater` has `Kind` (`HeaterKind`) and `HeatingRateOverride`; `HeatingRate` defaults to 1.5, 0.1 and 0.02 °C/s for a hotend, bed and chamber, and 0.1 °C/s for `Other`. Added `AddHeaterCommand`, which didn't exist.
	- Memory budget: spare-time planning stops while a machine's unresolved data packets exceed `Constants.PLAN_MEMORY_BUDGET_BYTES`; the rest is previewed instead and planned when the machine becomes urgent. Only data packets are counted, and moves don't produce step packets yet, so today the budget only limits non-move commands.
	- Not done: dividing the remaining time by `k` (stage 6). Moves resolve as soon as they are sent because they have no packets yet, so the live estimate drops them immediately; it will count them down once moves send curve segments (stage 5 of "Communication protocol v2").

**Stage 6: live adjustments. Done, except the parts below marked "not done".**
- Board-side virtual clock scaled by `k` (10% to 100%), ramped at a limited rate and switched at a shared virtual tick on every board. Only motion durations scale. Update the [[Communication Protocol]].
- One user-facing speed factor `S`: set `k = min(1, S / m)` immediately, replan unfrozen moves at `m = S` (`ReplanMotion`), and return `k` to 1 at the first replanned move. The frozen window is 1 s (`Constants`).
- Solver support for a fixed, nonzero start velocity, for replanning after the frozen window.
- Flow multiplier per extruder, spindle multiplier per spindle, fan multiplier per fan (0% to 100%), and temperature offset per heater.
- The temperature offset applies to heater targets and wait-for-temperature targets while the heater is activated, clamped to the heater's maximum.
- Add `TurnHeaterOffCommand` (`Activated = false`). `SetHeaterTargetCommand` sets `Activated = true`. A `WaitForTempCommand` on a heater that is off fails validation.
- `LiveAdjustable` flag on `AddPinCommand` (default false). Only flagged pins accept live overrides, and validation refuses commands whose planning depends on a flagged pin. The last write at execution time wins.
- How it was built:
	- The solver now applies each move's requested speed (it only used actuator limits before), multiplied by the speed factor: `Move.CalculateActuatorDerivativesAndVelocityLimits(speedFactor)`, `MoveQueue.SolveAllMoves(precisions, speedFactor)`, `MotionPlanner.SpeedFactor`. Solved moves record their factor in `QueuedCommand.PlannedSpeedFactor` (m). This makes moves with a low requested speed take longer than before.
	- `SetSpeedFactorCommand(S)` (immediate, 10% to 1000%, `Constants`) is handled on the I/O thread (`IoManager.ChangeSpeedFactor`): sent commands and unsent ones starting within `Constants.FROZEN_WINDOW_SECONDS` are kept; k = min(1, S / highest kept m) is sent to every board with `SET_TIME_SCALE_NOW` from a shared tick; the rest is discarded with `MachineIo.KeepUnsentCommands` and replanned through a `ResetToMessage` with `IsReplan` (waiters kept, halted planners stay halted, a kept unresolved barrier stays pending). The planner puts a queued `RestoreTimeScaleCommand` (`SET_TIME_SCALE` k = 1) in front of the replanned commands. `Machine.LiveAdjustments` publishes `SpeedFactor` and `TimeScale`; `RemainingRunTime` divides the slowed commands by k. The desktop machine view has a speed box.
	- `Move.StartDsDt` gives the solver a fixed start velocity.
	- `TurnHeaterOffCommand` (queued, `TURN_HEATER_OFF`), keyed by temperature controller like `SetTargetTempCommand` (which keeps its name and now turns the heater on). `WaitForTempCommand` refuses an off heater, and the thermal estimate doesn't heat an off heater.
	- `SetTemperatureOffsetCommand(heaterId, offset)` (immediate, `SET_TEMPERATURE_OFFSET`, one packet per temperature controller using the heater) is stored in `LiveAdjustments.TemperatureOffsets`. The board adds it and clamps.
	- `Pin.LiveAdjustable`, set by `AddPinCommand(pin, lineNumber, LiveAdjustable: true)`. `SetPinOutputCommand` (immediate, `SET_PIN_OUTPUT`) only accepts such output pins. `AddEndstopCommand` and `AddHeaterCommand` refuse them.
	- Fixed a stage 5 bug: the planner remembered a barrier (homing) by reference, but the run-time estimator hands the I/O thread a copy, so planning never resumed after homing.
	- Not done:
		- Flow, spindle and fan multipliers: there are no extruder, spindle or fan entities yet.
		- Moves don't send step data yet (see `MOVE`), so they never stay in flight and the frozen window and k are never exercised for real. Moves send curve segments in stage 5 of "Communication protocol v2".
		- Replanning always starts at zero velocity: every move still starts and ends at zero (no junction blending), so `StartDsDt` is only used once it exists.
		- If a speed change arrives after a `RestoreTimeScaleCommand` was sent but before it ran, frozen moves after it run at k = 1 at their old speed factor.
		- Run-time estimates ignore temperature offsets.

**Stage 7: communication fault recovery. Done.**
- A lost board faults its machine (`CommunicationFailed`) while the machine's other boards stay connected. The `IoManager` polls the lost board every 1 s and keeps its id.
- Board side: after 5 minutes without the host, shut down safely (heaters off, motors off) and set a communication-timeout flag. Boards report a restart id. Update the [[Communication Protocol]].
- Host side: the same 5-minute hold for the machine's healthy boards, then heaters off and motors off.
- On reconnect, re-initialize if the board rebooted, its timeout fired, or the host's hold expired (the most cautious side wins). Assert that the clock sync interval stays well below 5 minutes.
- Re-initialization rebuilds the whole machine: reset every board, start from an empty state and run the machine's initialization delegate (passed to `AddMachineQueue`; the desktop app wraps a script such as `InitializeMachineA.cs`). All axes become unhomed.
- A failed initialization latches `FaultType.InitializationFailed`, isn't retried automatically, and isn't in the default `FaultPolicy`.
- How it was built:
	- `IoManager.BoardLost`: a failed send (queued packet or clock sync request) or, once the board has answered a clock sync, 5 s of silence (`Constants.BOARD_LOST_AFTER_SECONDS`). The board stays in `MachineIo.BoardStates` with its id; its machine faults (`CommunicationFailed`) unless already stopped. A failed queued send still runs the stage 3 rules first (`StopBeforeCommand` or `FaultPartlySentCommand`).
	- Lost boards are polled with `CLOCK_SYNC_REQUEST` every `Constants.LOST_BOARD_POLL_SECONDS`. Any packet brings a board back (`Reconnected`), which sends it `PAUSE` and forgets its buffer accounting. If commands were unresolved when it was lost, all axes are unhomed (`PositionLost`), because the board may have run commands the host discarded. `ClearFaults` is refused while a board is lost or the machine must be rebuilt.
	- Restart id and communication-timeout flag are optional extra bytes of `CLOCK_SYNC_RESPONSE` (`IoManager.CheckRestart`). A new restart id resets the board's clock sync.
	- Host hold (`IoManager.CheckCommunicationHold`, `Constants.COMMUNICATION_HOLD_SECONDS`): `EMERGENCY_STOP` to the healthy boards and all axes unhomed. A static check in `IoManager` asserts that clock sync runs well within the loss timeout and the hold.
	- `AddMachineQueue(machine, initialize)` takes the initialization routine (`Func<EpsilonEngine, uint, Task<Result>>`). The engine doesn't run it the first time; the caller awaits it. `IoManager.StartReinitialization` sends `RESET` to every board, starts from an empty `MachineStatePredicted` that keeps the triggers, discards everything (pending program commands too), clears faults and runs the routine on the thread pool. `EpsilonEngine.ReinitializeAsync` does the same on request (to retry after `InitializationFailed`).
	- `SerialCommunicator` closes its port after a failed write, so the next send reconnects, and attaches its event handlers only once.
	- `sample_data/StartupFile.cs` wraps its setup in `InitializeMainMachine` and passes it to `AddMachineQueue`.
	- Not done: the board-side behaviour (5-minute shutdown, restart id, `RESET`) is only specified in the [[Communication Protocol]]; the firmware implements it in stages 2–4 of "Communication protocol v2". The host's hold isn't adjustable per machine.

**Later.**
- Resume a program after a communication fault, from the first unresolved command (using `LineNumber` and the `CurrentState` at the fault). Easier after stage 5. Now planned as stage 6 of "Communication protocol v2" below.
- Safe speed-up above 100% without waiting for unsent moves, replanning within acceleration limits.
- Reuse a preview's plan when the program starts from the same state.
- Cooling rates for run-time estimates.
- `AddThermometerCommand` and `AddTempControllerCommand`. Nothing adds temperature controllers yet, so `SetTargetTempCommand` and `WaitForTempCommand` (and their run-time estimates) can't be used outside tests.

## Event types that need the communication protocol
Keep events generic, so one event type covers many kinds of hardware and the catalog stays small.
- **Digital input event.** Done in stage 4 of "Communication protocol v2" as `DigitalInputChangedEvent`. Replaces the planned `EndstopChangedEvent` with a generic event raised for any digital input on any pin, e.g. `DigitalReadHighEvent(pinId)`. Consider one event that carries the new level (high or low), so falling edges are covered without a second type. Endstops, filament sensors and buttons can all use it. The message is `PIN_CHANGED`, after `WATCH_PIN` (stage 4 of "Communication protocol v2").
- **Measurement event.** Replaces the planned `TemperatureMeasuredEvent`. Consider one generic sensor reading event (sensor id and value) if other sensors besides thermometers will report values. Needs a temperature or sensor report message. Once it exists, write the values into [[MachineStateMeasured]] (`Measured.Temperatures` has no writer yet).

## Communication protocol v2
Decided in [[Communication Protocol v2]]; specified in [[Communication Protocol]]. Host (`src_host`, C#) and firmware (`src_mcu`, C++) are built in parallel. Each stage ends with tests passing across C# and C++, and is committed on its own. The earlier open items "cancel from a sequence number" (now `CANCEL_FROM`, stage 3) and "fault codes" (now `FAULT_REPORT`, stage 4) are part of these stages.

**Stage 0: restructure. Done.**
- Rename `src` → `src_host` (the `.slnx` stays inside it). Update `CLAUDE.md`, the Doxygen paths and `GenerateDocs.bat`.
- Create `src_mcu`: `core/`, `ports/rp2040`, `ports/desktop`, `CMakePresets.json` (`rp2040`, `desktop`), the Pico SDK (git submodule), the `Hal` interface and an empty `protocol.def`. C++20, no heap after setup, no exceptions or RTTI. The `rp2040` preset builds a `.uf2`.
- Toolchains: Arm GNU toolchain (`arm-none-eabi-gcc`) for the board, MSVC or clang for the desktop DLL. Document the setup in `CLAUDE.md`.
- An MSBuild target in `EpsilonCore.Tests` builds the desktop DLL with `cmake --build --preset desktop` and copies it next to the tests, so `dotnet test` still builds everything. List `src_mcu` as a solution folder of files.
- `EpsilonCore` embeds `src_mcu/protocol.def` as a resource from that path.
- Update `CLAUDE.md`'s protocol paragraph and project list.
- Notes:
	- The `Hal` (`core/include/epsilon/hal.hpp`) has only what the core needs so far: `init`, a 64-bit `ticks` counter with `ticks_per_second`, and non-blocking `read_from_host`/`write_to_host`. GPIO joins it in stage 3. The core's entry points are `epsilon::setup()` and `epsilon::poll()`; `poll()` reads and drops bytes until the link exists (stage 2).
	- The desktop DLL (`epsilon_mcu_desktop`) has a C API (`ports/desktop/epsilon_desktop.h`) with a simulated clock that only moves when the host advances it, and fixed-size byte queues. Its state is global, so a process simulates one board; stage 2 needs several boards per test, so the port will need a board handle or one loaded copy per board. `EpsilonCore.Tests/Fakes/NativeBoard` declares the API, and `McuBuildTests` checks that the DLL loads and the core runs.
	- The RP2040 `Hal` reads the 1 MHz `time_us_64()` timer; its host connection returns nothing until USB CDC in stage 3. `PICO_BOARD` is `pico` until the SKR Pico's pin list exists (stage 3).
	- The `desktop` preset uses the platform's default generator (Visual Studio on Windows), so `dotnet test` needs no developer prompt.
	- Doxygen also reads `src_mcu`. Its `bin`/`obj` exclusions moved to `EXCLUDE_PATTERNS`, because `EXCLUDE` doesn't accept wildcards (the generated docs included `obj` files).
	- The `rp2040` preset builds `epsilon_rp2040.uf2` (Pico SDK 2.3.1, arm-none-eabi-gcc 15.2) without warnings. `cmake/PicoExtensionTools.cmake` finds the toolchain, Ninja, `pioasm` and `picotool` that the Pico VS Code extension installs in `~/.pico-sdk`.
	- The SDK's TinyUSB submodule (needed for USB CDC in stage 3) is a submodule of the SDK, so a fresh clone needs `git -C src_mcu/lib/pico-sdk submodule update --init --depth 1 lib/tinyusb` after the SDK itself (listed in `CLAUDE.md`).

**Stage 1: `CommunicationSchema` and `Framing`, on both sides. Done.**
- `protocol.def` format (positional X-macro arguments, no `#if`). C#: static `CommunicationSchema` with `Load()` returning a `Result`, called by the `EpsilonEngine` constructor, plus `Encode`/`Decode` with count, type and range checks and VLQ. C++: the same from the included file.
- Define every existing v1 message in `protocol.def` with v2 field encodings (VLQ in fixed units, float32 for ratios), and give every command an encode path that passes its values explicitly.
- Static `Framing` (COBS + CRC16 + `0x00`) on both sides.
- Tests: C# encodes and the C++ DLL decodes, and the other way round; a test encodes every command; a packet decoder for logs.
- The engine still sends v1 `DataPacket`s, and the current C# `FakeBoard` keeps the engine tests running.
- Differences from the plan and notes:
	- The format (in [[Communication Protocol#The protocol.def format]]) adds `RESULT(command)` blocks for `COMMAND_RESULT` data, `REPEAT` for lists such as homing's endstops, and `ENUM` for run states, statuses and error codes. A message has at most 64 values so C++ decodes into a fixed array.
	- v1's `MOVE` isn't in `protocol.def`: it sends no data until curve segments (stage 5).
	- Commands build their v2 messages alongside their v1 packets: `QueuedCommand.Messages` (set with `WithMessages`) and `IImmediateCommand.CreateMessages`, as `BoardMessage`s (communicator id and bytes). Stage 2 sends them instead of the packets.
	- Linear actuators have no distance per rotation yet, so positions and speeds go as micrometres or microradians (`ACTUATOR_DISTANCE`, `ACTUATOR_SPEED`) until actuator units arrive in stage 5.
	- `SET_TIME_SCALE`'s v1 `double`s became `F32`, and `SET_TARGET_TEMP` still has no controller id (it gains one with the new commands).
	- The schema hash is computed by CMake from the file with `\r` removed and passed to the firmware as `EPSILON_SCHEMA_HASH`; nothing sends it until `IDENTIFY` (stage 3).
	- The desktop DLL (ABI 2) exports the schema hash, the encoder and decoder (values as `epsilon_raw_value`), the CRC and the framing, for the cross tests in `EpsilonCore.Tests/Communication`. The C++ decoder doesn't check enum values; the C# one does.
	- The every-command test (`CommandEncodingTests`) found that `SetTargetTempCommand` threw for any target in °C (UnitsNet converts an `Equals` tolerance of 0.01 K to °C); fixed.

**Stage 2: the link. Done.**
- `LinkWindow` on both sides: sequence numbers, cumulative acks, NAK, go-back-N, out-of-order immediates with duplicate detection, in both directions. `ICommunicator` becomes a byte stream reporting `ResendTimeout` and `WindowFrames`.
- Per-board `BoardIo` holding each stage's data; the stage functions move out of `IoManager`, which only calls them in order. The receive thread decodes frames and posts only checked frames.
- The engine switches to v2 on the wire: `CommunicationSchema` → `Framing` → `LinkWindow`, one message per frame until `Packing` (stage 3). `DataPacket` and the v1 `CommandTiming` header go away, and `DataPacketTests` is replaced.
- The C++ core implements the board behaviour the C# `FakeBoard` simulates today: the command buffer and completions, clock sync replies with a restart id, `PAUSE`, `RESUME`, `EMERGENCY_STOP`, `CLEAR_FAULTS`, `STATUS_QUERY` and `RESET`. The desktop port simulates endstops and thermistors for conditional commands.
- `FakeBoard` switches to the C++ DLL, with fault injection (drop, corrupt and delay bytes) between the host and the DLL, and test hooks matching today's (`AutoComplete`/`CompleteNext`, `ReportStop`, `FailSends`, `RestartId`, inspecting received commands), so `EngineTests` keeps passing.
- Decide the number of resends before a board is lost.
- Differences from the plan and notes:
	- The link details are in [[Communication Protocol#Link]]. Added beyond the plan: **sessions** (`RESYNC`/`RESYNC_ACK` with a 32-bit id), so both sides agree where numbering starts and a board that restarted is noticed as soon as the host next sends to it (it starts its own session, which the host treats as a restart; see [[Communication Protocol#Sessions]]); **ack-only frames** (no payload, never numbered); **unsequenced frames** for the emergency stop's fast path from the caller's thread (the I/O thread then sends it through the link too); and **backpressure** (the board doesn't ack a queued frame while its buffer is full).
	- Queued frames that an immediate `PAUSE`, `EMERGENCY_STOP`, `CLEAR_FAULTS` or `RESET` overtook are dropped when they arrive, and so are queued frames that arrive while the board isn't running. They still count toward the command numbers.
	- Command numbers already left the wire here, not in stage 3: the board numbers queued frames from 0 in each session, and the host extends the 16-bit numbers in `COMMAND_COMPLETE`, `COMMAND_RESULT` and `STATUS_REPORT` from its own count (`BoardIo.ExtendCommandNumber`).
	- The timing prefix is a mode byte and a VLQ (absolute `AtClock` ticks or an `AfterPrevious` delay), not yet the delta from the previous command's start (stage 3). A queued message can be at most 46 bytes until packing, an immediate one 57; `QueuedCommand.WithMessages` refuses longer ones when the command is queued.
	- Resends before a board is lost: `Constants.LINK_MAX_RESENDS_WITHOUT_REPLY` = 20 with nothing received, about 1 s at the default 50 ms `ResendTimeout`. The board's resend timeout is also 50 ms (20 ms caused needless resends through Windows' timer granularity).
	- `BoardIo` replaced `BoardState`: it holds the link, the immediates waiting for window space (4 slots are kept free for them), command numbers, buffer accounting and the clock sync, and does `SendQueued`, `SendImmediate`, `Transmit` and `Receive`. Outgoing frames wait inside `LinkWindow` rather than in a separate queue.
	- A failed send no longer stops before the command (`StopBeforeCommand`) or calls `FaultPartlySentCommand` (removed): once on a link a frame is sure to arrive unless the board is lost, and a lost board faults the machine and marks positions uncertain.
	- `CommandOutcome` and `BoardStatus` carry 64-bit command numbers and are built from decoded messages; conditional commands decode their result data with `CommunicationSchema.DecodeResult`. `DecodedMessage` gained field accessors by name.
	- The firmware (`epsilon::Firmware`, FIRMWARE_VERSION 2) has a 4096-byte command buffer (512 commands), runs `BLINK_PIN`, `WAIT_FOR_TEMP` (through `hal::read_temperature`), `MOVE_INTO_ENDSTOPS` (through `hal::read_digital`), `SET_TIME_SCALE` and `SET_TIME_SCALE_NOW`, and ignores `BABYSTEP`, `SET_TEMPERATURE_OFFSET`, `SET_PIN_OUTPUT`, `SET_TARGET_TEMP` and `TURN_HEATER_OFF` until motion, heaters and outputs exist. Malformed messages get `ERROR(INVALID_MESSAGE)`.
	- The desktop DLL (ABI 3) simulates up to 16 boards by handle, each with a configurable clock rate, simulated pins and thermometers, and a log of accepted messages. `FakeBoard` runs one in real time at 180 MHz on a driver thread and injects drops, bit flips and delay in both directions; it also has `Restart`, `SetPin` and `SetTemperature`. New engine tests: a lossy wire, a restarting board, a silent board, and homing that succeeds or times out.

**Stage 3: messages, recovery basics and the first hardware.**
- Static `Packing`: several messages per frame, frames of at most 64 bytes, split commands with a "last part" flag; the board starts a command only once it has every part.
- `PROGRESS` replaces `COMMAND_COMPLETE` and `BUFFER_BYTES_FREED`. VLQ timing deltas from the previous command's start replace stage 2's absolute ticks. (No command numbers on the wire is done, in stage 2.)
- `CANCEL_FROM` with the deadline (about 50 ms before the first missing command starts) and the fast path when a board returns in time. (`IoManager.FaultPartlySentCommand` was removed in stage 2; today a lost board faults the whole machine.) A board that returns before the deadline with the same restart id gets its unacked frames resent instead of `PAUSE` (today any returning board is paused); after the deadline, reconnection works as in engine stage 7.
- `IDENTIFY`: version and schema hash (`FaultType.ProtocolMismatch`), restart id, hardware facts and the pin list; pins by name in setup commands and scripts (update `sample_data/StartupFile.cs`); `SerialCommunicator`'s buffer-size argument goes away. First contact sends `RESET`.
- Planning errors while commands are in flight: a `CommandInvalid` fault followed by `ClearFaults` used to reset the host's buffer accounting while sent commands could still complete; check that the cumulative `PROGRESS` fixes this.
- RP2040 port: USB CDC (TinyUSB, part of the Pico SDK), the 64-bit tick counter, GPIO, the pin list for the SKR Pico. Done.
- **Hardware milestone:** an SKR Pico connects, identifies itself, syncs its clock and blinks a pin. Waiting for the board to arrive (see the progress notes below).
- Move the clock sync and virtual clock sections from the v1 protocol page into [[Communication Protocol]], then delete the v1 page. Done.
- Progress:
	- Done: packing (entries with a length header and a "more parts" bit, in [[Communication Protocol#Packing]]); commands numbered per command instead of per frame; `AtClock` timings as SVLQ deltas; `PROGRESS` with cumulative bytes freed (so the host never resets its buffer count when it discards commands, which fixes the `CommandInvalid` + `ClearFaults` accounting problem above); `IDENTIFY` / `IDENTIFY_RESPONSE` / `PIN_LIST`, `FaultType.ProtocolMismatch`, first-contact `RESET`, and pins by name. `FIRMWARE_VERSION` is 3 on both sides.
	- Pins by name: scripts call `EpsilonEngine.IdentifyBoardAsync` and pass the `BoardIdentity` to `Board`, so planning stays pure. `Board` lost v1's timers, int and float sizes and byte writers, and `BoardTimer` was deleted. `AddEndstopCommand` and `AddHeaterCommand` now take the machine's copy of their pin, so the pin must be added first. `BttOctopusProMacros` adds the pins the board reports (it used to mark input pins as outputs).
	- The board's replies are packed too, and `IDENTIFY_RESPONSE` doesn't carry curve capability or maximum actuators yet (they come with curve segments).
	- Done: `CANCEL_FROM` (first and end numbers, so commands after the cancelled ones run again) with the recovery deadline and the fast path ([[Communication Protocol#Recovery]]). Differences from the plan: the deadline applies to every board, not only lost ones (a command that isn't on all its boards in time would start on some and not others, which stage 2 silently allowed); commands never start before an earlier one, so cancelling never cancels a started command; `CANCEL_FROM` also goes unsequenced ahead of every frame until acked, because a returning board gets the cancelled commands' frames first; `SCHEDULE_LEAD_SECONDS` went from 0.1 to 0.25 s to leave room for resends before the deadline. A lost board no longer faults a running machine by itself. Not done: reading each board's last finished command when a board returns after a watchdog fault (it still unhomes), and the stop tail.
	- Done: the RP2040 port. USB CDC runs TinyUSB directly (`ports/rp2040/usb_descriptors.c`, `tusb_config.h`; `tud_task()` is called from `read_from_host`), not through `pico_stdio_usb`, which runs TinyUSB from an interrupt. Bytes are dropped while no host has the port open (DTR), and opening it clears stale bytes; 1200 baud reboots into BOOTSEL. GPIO is set up as an input or output on first use. The `Hal` gained `write_digital`, and `BLINK_PIN` now drives its pin (high, then low, once per blink; left low when it finishes or is discarded), checked through the desktop port's new `epsilon_desktop_pin_output` (ABI 4). The host logs each board's measured clock once it is fitted. `sample_data/SkrPicoBlink.cs` is the milestone script.
	- Done: the v1 page is deleted. Besides its clock sync and virtual clock sections, [[Communication Protocol]] took what v1 still said about the immediate commands, `STATUS_REPORT`, `CLOCK_SYNC_RESPONSE`, `DISPLAY_TEXT` and `ERROR`, what each queued command does, the restart id and the board-side hold, all checked against the firmware (`PAUSE` discards the running command too, until motion brings the stop tail; the board-side hold is still to be built).
	- Still to do: the hardware milestone waits for the SKR Pico to arrive: flash `epsilon_rp2040.uf2`, set `PORT_NAME` in `sample_data/SkrPicoBlink.cs`, plug a fan or an LED into FAN1 (GPIO17; check the pin against the board's pinout) and run the script; the log should show the identity, the measured clock and "Blinks finished".

**Stage 4: faults, pins and small gaps. Done.**
- `FAULT_REPORT` with fault codes numbered in `protocol.def` and mapped to [[FaultType]], so `HeaterRunaway`, `HeaterUnreachable`, `ThermistorOpen` and `MotorOvercurrent` can be raised.
- `WATCH_PIN` / `PIN_CHANGED`, and the digital input event above.
- Immediate `HEATERS_OFF` and `MOTORS_DISABLE`, so `EpsilonEngine.Dispose` can shut down without an emergency stop (which unhomes every axis).
- `SET_TARGET_TEMP` gains a temperature controller id.
- Board-side hold: after 5 minutes without the host, shut down safely and set the communication-timeout flag until `RESET` (specified in engine stage 7, not built on a board yet).
- Progress:
	- Done: `FAULT_REPORT` (code, entity, tick, signed detail) with the `FAULT` enum in `protocol.def`; the host maps codes to [[FaultType]] by name in `FaultReport.FaultTypes` (unknown codes become `BoardFault`), latches the type and stops the machine, and latches faults reported while already stopped too. The board queues up to 4 faults and sends its `Faulted` status after them. Only the test hook (`Firmware::report_fault`, `FakeBoard.ReportFault`) raises them until heaters and motors exist.
	- Done: `WATCH_PIN` / `PIN_CHANGED` with debounce and edges (`PinEdges`), `WatchPinCommand` (an immediate command, as specified, so watches go in the initialization routine), `DigitalInputChangedEvent` (one event carrying the level, as the digital input event item above suggested) and `MachineStateMeasured.DigitalInputs`. The board reports the level once when watching starts.
	- Done: `HEATERS_OFF` and `MOTORS_DISABLE`. `EpsilonEngine.Dispose` now sends `PAUSE`, `HEATERS_OFF` and `MOTORS_DISABLE` instead of an emergency stop, leaving the machine `Paused` with no fault latched. Disabling the motors still loses positions, so the axes are still unhomed; what shutdown gains is boards left paused rather than emergency stopped. Not done: commands for scripts, because the host's predicted state would still say the heaters are on (they need a host action that updates it).
	- Done: `SET_TARGET_TEMP` carries the temperature controller id, as `TURN_HEATER_OFF` does.
	- Done: the board-side hold (`HOST_SILENCE_TIMEOUT_MS`, 5 minutes since the last intact frame); the flag shows in `CLOCK_SYNC_RESPONSE` until `RESET`, and the host rebuilds the machine. Tested by jumping the fake board's clock (`FakeBoard.SkipTime`).
	- The firmware's heater and motor shutdown (`turn_heaters_off`, `disable_motors`) are empty until heaters and motors exist; emergency stop, `RESET`, faults and the hold already call them.

**Stage 5: motion. In progress (parts 1 to 4 of 4 built; the hardware milestone waits for the board).**
- Parts: (1) the host fits curves and sends `MOVE`, the board sets up steppers and runs each `MOVE` for its duration; (2) the board's curve evaluator with exact step times, on the desktop port first, cross-tested against the host's curves; (3) k scaling, babystep, instant stop and the stop tail, and the cross-board warning; (4) the RP2040's PIO step output fed from core 1, and the hardware milestone script.
- Host: fit cubic Hermite segments per actuator (exact integer end position, end velocity) to a per-actuator tolerance (default ¼ microstep); moves send their segments at last, so `MOVE` stops resolving instantly, the frozen window and k are exercised for real, and the plan memory budget starts counting moves.
	- Part 1, how it was built:
		- `IStepper` (implemented by `StepperMotor` and `StepperMotorLinear`): an optional `StepperDriver` (step, direction and optional enable pins, direction inversion, enable polarity), `MicrostepsPerUnit`, `FitTolerance` (default ¼ microstep) and `BoardStepper`, assigned when it is added. `StepperMotorLinear` takes a `RotationDistance` (it had no way to convert to microsteps). A stepper without a driver still plans but sends nothing.
		- `AddActuatorLinearCommand` / `AddActuatorRotationalCommand` resolve the driver's pins (digital outputs on the stepper's board, not live adjustable), give it the board's next stepper (at most 8) and send `CONFIG_STEPPER`. They also now warn about a duplicate actuator name instead of a duplicate board name.
		- `Planning/CurveFitter` (pure) fits segments in substeps (1/256 microstep) with knots at samples, rounded to the wire's integers and ticks. `Planning/MoveEncoder` samples each stepper of a solved move, makes it start and end on whole microsteps, and splits each board's curves into `MOVE`s of at most 20 segments that fit a queued command. `MotionPlanner` encodes moves as it releases them (`EncodeMoves`, off for run-time previews), and a command's later messages to the same board are sent `AfterPrevious` with no delay. `Move.New` puts its last point exactly on the target, so the next move's first point gives the same actuator positions.
		- Board: `CONFIG_STEPPER` sets up a stepper and enables its driver; `MOVE` is checked against the set-up steppers (otherwise `ERROR` and `Faulted`) and runs for its duration, then adds its end positions to the steppers' counts. `MOTORS_DISABLE` (and faults, emergency stops, the hold and `RESET`) disable the drivers; the next `MOVE` re-enables them. `RESET` forgets the steppers. Desktop ABI 6 reads a stepper's position and whether it is enabled (`FakeBoard.Stepper`).
		- Not done yet: durations use the board's nominal clock rate, not the rate clock sync measures, which matters once moves blend and boards move together (part 3). Homing still only waits for the endstops.
- Board: `motion_service()` calculates exact step times into ring buffers, which the port times (PIO on the RP2040). Steppers only; servo outputs are listed under "Later" below.
	- Part 2, how it was built:
		- `core/motion.hpp` / `motion.cpp`: `StepGenerator` turns one Hermite segment at a time into steps (a step where the curve crosses halfway between microsteps; turning points split each segment into rising and falling stretches; safeguarded Newton to a quarter tick; integer step counts, so each segment ends on its end position's microstep). `StepQueue` holds 256 steps per stepper.
		- `Firmware::motion_service()` feeds each stepper of the active `MOVE` its segments and calculates steps 2 ms ahead (`STEP_LEAD_US`); `drain_steps()` makes the due ones with the new `hal::step()`. A `MOVE` finishes once its duration is over and all its steps are made. Discarding the queue drops the steps not made and leaves each stepper on the microstep it reached.
		- Scheduled commands now start exactly when due (their `AtClock` tick or the previous command's end), not at the poll that noticed.
		- Desktop port (ABI 7): records every step with its due tick (`epsilon_desktop_take_steps`, `FakeBoard.Steps`), reports a stepper's microstep, and takes queued commands straight into the buffer (`epsilon_desktop_inject_queued`, `Firmware::inject_queued`) so `StepGenerationTests` runs MOVEs on a hand-driven clock and checks every step against the host's curve (within 1 tick at 180 MHz).
		- RP2040 port: `hal::step()` sets the direction pin and pulses the step pin from the main loop, so a stepper moves (late by up to one poll) before PIO exists.
		- Not done yet: the evaluator uses `double`, which the RP2040 does in software (measure in part 4); it doesn't look ahead into the next buffered `MOVE`, so on real hardware the first steps of each `MOVE` wait for the poll that starts it (part 4, with PIO); stopping mid-move is still an instant stop (part 3).
- k scales curve time; babystep is a ramped offset (limits: `SquareCornerSpeed` and a new babystep acceleration set at setup).
- New actuator settings `InstantStopSpeed` (≥ `SquareCornerSpeed`, checked at setup), `StopTailDeceleration` and the fit tolerance; the host computes T_stop and sends it at setup. On running dry, stop at once or run the stop tail, keeping positions.
- Setup warns when actuators that move together are on different boards.
	- Part 3, how it was built:
		- Board, virtual clock: every scheduled command now runs on the virtual clock (its start and its duration), so k slows curves, stop tails, babysteps and blinks; conditional commands' timeouts stay real (`times_out_at`). Steps are calculated and made on the virtual clock, and `hal::step()` gets each step's real tick at today's k. `StepGenerationTests.TimeScaleSlowsCurves` checks a curve at k = ½ against the host's curve on a half-speed clock.
		- Board, stops: `stop_motion()` (for `PAUSE`, faults that leave the motors on, `CANCEL_FROM` of the running `MOVE`, running dry) makes the steps already due, then stops at once if every stepper is below its instant-stop speed, and otherwise starts a stop tail per moving stepper: one Hermite segment from the microstep it is on, at its curve's speed (`StepGenerator::velocity_at`), to rest over T_stop. Nothing else starts until the tails end. `halt_motion()` (emergency stop, `MOTORS_DISABLE`, motor-off faults, the hold) still stops at once. `STATUS_REPORT` says `moving` while a tail runs and the board reports again at rest; `STEPPER_POSITIONS` goes before every `STATUS_REPORT`. A `MOVE` that ends moving with no `MOVE` after it runs dry: `FAULT_REPORT` `RAN_DRY`, stop, pause with the drivers on.
		- Board, babysteps: `BABYSTEP` is now a board stepper and whole microsteps. Each stepper has its own babystep queue (32) and generator fed by `motion::plan_ramp()` (a trapezoid or triangle of up to 3 segments from rest to rest); `drain_steps()` merges both queues in tick order. Babysteps are counted apart from the curves. `StepQueue` now works on storage it doesn't own (`StepBuffer<N>`), so the two queues have different lengths.
		- Setup: `StepperMotor` and `StepperMotorLinear` have `InstantStopSpeed` (default `SquareCornerSpeed`; below it is refused), `StopTailDeceleration` and `BabystepAcceleration` (default `MaxAcceleration`), and `IStepper.Limits` gives them in microsteps. `CONFIG_STEPPER` carries the instant-stop speed and the babystep limits; the new `CONFIG_STOP_TAIL` sends T_stop (the longest maximum speed ÷ stop tail deceleration) to every board with steppers whenever a stepper is added. Adding a stepper on a different board from another warns (`StepperSetup`).
		- Host, positions after a stop: the I/O thread counts each board stepper's microsteps as commands resolve (`MachineIo.StepperMicrosteps`, `Motion/StepperPositions.Track`). When a pause finishes (every board `Paused` and at rest) or every board has stopped after a fault (`MachineIo.BoardsYetToStop`), `StepperPositions.Apply` moves the actuators by the reported differences and runs forward kinematics, so the axes stay homed where they stopped, and the unfinished commands are planned again from there. This replaced unhoming when a pause split a command across boards. A `ClearFaultsCommand` sent while boards are still stopping waits for them (`MachineIo.DeferredClears`). `CompositeKinematicSystem` now locks its scratch buffers, since the I/O thread runs kinematics too.
		- `BabystepCommand` sends the change in the actuator's rounded total offset, using the live adjustments now passed in `ImmediateCommandContext`.
		- Desktop ABI 8: `epsilon_desktop_stepper_position` also reports babysteps (`FakeBoard.Stepper`), and `epsilon_desktop_inject_immediate` acts on an immediate message without the link. New tests: k, the stop tail, instant stops, running dry, babysteps (`StepGenerationTests`), pausing and faulting mid-move then carrying on, and babysteps through the engine (`EngineTests`). `FIRMWARE_VERSION` is 4.
		- Not done yet: durations still use the board's nominal clock rate, not the rate clock sync measures (matters only for long moves on several boards); boards stopped by a pause start their tails when the `PAUSE` arrives, not at one shared tick; two babysteps sent before the first reaches the I/O thread can round by a microstep; homing still only waits for the endstops.
- RP2040: steps timed by PIO.
	- Part 4, how it was built:
		- Core: the new `hal::step_lead_us()` is how early a port wants each step. `drain_steps()` hands steps over that far ahead of their ticks (the lead is real time, so on the virtual clock it is k times as many ticks), and a `MOVE` starts and finishes that lead early, so back to back `MOVE`s join on time; the timeline (`ends_at`, `last_finished_at_`) is unchanged. Stops drain the handed-over steps first and start the tail at the end of the lead.
		- RP2040 port: `stepper.pio` (a delay, then a 2 µs pulse, per FIFO word) and `rp2040_steppers.cpp`: a state machine per driver, claimed on its first step (8 in all, over both PIO blocks), a 512-step ring per driver from core 0 to core 1, and core 1 computing delays from the previous rising edge on an ideal cycle timeline, or from now when the state machine has stalled (the PIO's `TXSTALL` flag, cleared after each push). Pins a state machine owns are skipped by `write_digital`/`read_digital`. Step lead 3 ms.
		- Desktop ABI 9: `epsilon_desktop_set_step_lead` gives a simulated board a lead; `StepGenerationTests` runs planned moves, a stop tail and running dry with a 3 ms lead and checks every step is handed over before it is due and still lands on the same tick.
		- `sample_data/SkrPicoSteppers.cs`: two motors on the SKR Pico's X and Y drivers as a small SCARA arm, moving back and forth at rising speeds.
		- Not done yet: it hasn't run on hardware. The TMC2209s run on their power-up defaults (microsteps and current) because UART setup isn't built. How fast the double precision evaluator is on the RP2040 is still to be measured. Steps already handed to the port are still made after an emergency stop (up to 3 ms).
- **Hardware milestone:** a stepper moves: flash `epsilon_rp2040.uf2`, set `PORT_NAME` (and check `MICROSTEPS`) in `sample_data/SkrPicoSteppers.cs`, plug motors into X and Y and run it. Waiting for the board.

**Stage 6: resuming after a communication fault. Done.**
- After a reconnect, compare each board's last finished command. If they differ, keep positions and latch a fault for the user to check the machine.
- Resume by replanning from the end of the last command every board finished (using `LineNumber` and `CurrentState`).
- How it was built:
	- A board that returns after the machine faulted while it was lost (and may have run discarded commands on its own) is paused as before, but no longer unhomes the machine: the host waits for it to report at rest (`MachineIo.BoardsYetToStop`) and moves the axes to where its steppers are (`FinishStop`, `CorrectPositions`), from its absolute `STEPPER_POSITIONS`. Clearing faults waits for that.
	- When the fault happens, every discarded command that spans several boards is recorded with the last message each board still had pending (`InterruptedCommand`, `MachineIo.InterruptedCommands`). Once every board is back and at rest, each board's last finished command (`BoardIo.LastFinishedReported`, from `STATUS_REPORT`) shows which boards finished their part; if they disagree, the new `FaultType.PathInterrupted` is latched. `PositionLost` now only means the kinematics couldn't place the axes where the steppers are.
	- Replanning needed nothing new: clearing faults plans from `CurrentState`, which is now where every stepper stopped, and moves go to absolute targets. Commands the host discarded aren't sent again; resubmitting from a program's `LineNumber` is left to whatever sends the program.
	- Fixed on the way: a board's reported positions are used once and cleared whenever a stop is asked for, so a stale report (such as one from before a board was lost) can't move the axes.
	- Tests: `InterruptedCommandTests`, and `EngineTests.LostBoardThatRanOnKeepsPositions` (a board lost mid-move runs on alone, comes back, and the next move starts from where it stopped).

**Later.**
- Servo outputs (ODrive over UART or CAN, hobby servos): sample the curve at the drive's rate with velocity and torque feedforward. CAN on the RP2040 would use `can2040` (PIO).
- More boards: the RP2350 (same SDK and PIO model), then single-core STM32 boards, where the `Hal` runs `motion_service()` in a low-priority interrupt and drains the step buffers with timer DMA or one timer interrupt.

**Not covered by the protocol session** (needs its own): TMC2209 configuration over UART, whether heater PID and thermistor conversion run on the board, step buffer sizes and lead time, and the sensor report message for the measurement event above.

## Smaller cleanups
- Move `Endstop.Activated` out of [[MachineStatePredicted]] into [[MachineStateMeasured]].
- Store actuators once and refer to them by id from [[CompositeKinematicSystem]], like axes.
- Rename names left over from the `Machine` → `MachineState` (now `MachineStatePredicted`) rename, e.g. `QueuedCommand.ResultantMachine` and `initialMachine` parameters.
- Consider an analyzer warning for ignoring the result of an immutable collection method (this caused the `SetItem` bug in `MoveCommand`).

# Completed

## Machine refactor, faults and triggers
- **Step 1:** store each axis only once, in [[Entities]], and look it up by id. Also fixed: moves never updated axis positions (discarded `SetItem` results), kinematics actuator order, and the rotational memory index.
- **Step 2:** split `Machine` into a mutable class holding immutable `MachineState` snapshots, `Measured` and `LiveAdjustments`. Removed `Temp` from [[Thermometer]].
- **Step 3:** `FaultType`, sticky fault latches (`Machine.Faults`), `FaultPolicy` with `SetFaultPolicyCommand`, and automatic clears in [[ClearFaultsCommand]]. Also fixed: planning stopped the queue on warnings.
- **Step 4:** per-machine internal events (`Machine.EventRaised`) with a typed `MachineEvent` catalog, including `FaultDetectedEvent`. The public engine events are temporarily re-raised from it.
- **Step 5:** triggers. `Trigger.On<TEvent>` and `Trigger.OnTimer` (timer, `TimerTickEvent`), modes `Every`/`Once`/`OnRisingEdge`, cooldown and `DisableOnFault`. `AddTriggerCommand`, `SetTriggerEnabledCommand` (also re-arms) and `RemoveTriggerCommand`. Definitions in `MachineState.Triggers`, bookkeeping in `TriggerRuntime`, run by `TriggerDispatcher` on a dedicated thread with coalescing. Clears sent from the trigger thread are automatic.
- **Step 6:** moved the desktop UI onto triggers (command logging, machine status, axis positions, jog buttons) and removed every public engine event except `EpsilonEngine.MachineAdded` (renamed from `MachineQueueAdded`). Also fixed: the axis view models reacted to every machine's commands, and the jog buttons were updated from an engine thread. The position list now also refreshes after moves.

## Fixes
- `Move.New` spaced points at `i / pointCount`, so the last point was at `segmentCount / (segmentCount + 1)` of the path and every move stopped short of its target. Points are now spaced at `i / segmentCount`, from 0 to 1.
