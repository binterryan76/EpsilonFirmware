Decided 2026-12-04 in a design interview ("grilling" session) about the main loop of [[EpsilonEngine]].

# Summary
**Original question:** is the single `MainLoop` thread in [[EpsilonEngine]] the right design?

**Problems found in the current loop:**
- `MoveQueue.SolveAllMoves` runs while holding `MachineQueue.SyncRoot`. A long solve blocks the communicators' receive threads and every `SendImmediate` caller (except emergency stop), so solving moves blocks communication. This is unacceptable.
- One thread serves every machine, so one machine's planning delays another machine's sending, watchdogs and clock sync.
- There is no exception handling. An exception kills the thread silently: `Running` stays true, watchdogs stop and `CompleteAllCommands` spins forever.
- Moves are flushed (solved down to zero velocity) whenever the input queue is momentarily empty, so a caller that enqueues one move at a time makes the machine stop between moves at random.
- The loop polls (20 ms when blocked, 500 ms when idle), so timeouts such as the pause confirmation can be detected up to 500 ms late.
- The finalizer never runs (the thread holds a reference to the engine), and nothing shuts the boards down when the app exits.

**Conclusion:** split the engine into two owners that only exchange messages. A `Planner` (a pool of worker threads) plans, and an `IoManager` (one pinned, high-priority thread) talks to the boards. Every piece of state has exactly one writer, so `SyncRoot` is removed. Planning becomes a pure function, so the whole program can be planned ahead to give exact run times.

The diagram is also kept as an editable file in `documentation/drawio/Engine Threading.drawio`.

```mermaid
flowchart TB
    Callers["Callers: UI, scripts, trigger effects"] --> Engine["EpsilonEngine (thin facade, no thread)"]
    Engine -- "CommandsEnqueued, ReplanMotion(SpeedFactor)" --> PlannerInbox
    Engine -- "SendImmediate(cmd)" --> IoInbox
    Engine -. "E-stop: Send() on caller thread first, then posted" .-> Communicators

    subgraph Planner["Planner: N workers"]
        PlannerInbox["Inbox: CommandsEnqueued, ResetTo, BarrierResolved, ReplanMotion"]
        Priority["Urgent tier: keep 4 s planned, earliest run-dry first. Spare tier: plan the rest, round-robin"]
        Workers["Workers 1..N, at most one per machine at a time"]
        MachinePlan["MachinePlan: Queued, MoveQueue, LatestQueuedState, PendingBarrier, PlanningGeneration"]
        MotionPlanner["MotionPlanner (pure): state + commands to timed plan"]
    end

    subgraph IoManager["IoManager: 1 thread, highest priority, pinned"]
        IoInbox["Inbox: PacketReceived, PlannedCommands, SendImmediate, Dispose"]
        IoThread["Wait on inbox or next deadline, then send while board buffers have space"]
        MachineIo["MachineIo: ReadyToSend, InFlight, BoardStates, CurrentState, Faults, Status"]
        Deadlines["Deadlines: watchdogs, clock sync, pause timeout, reconnect poll, 5 min fault hold"]
    end

    IoInbox -- "ResetTo, BarrierResolved" --> PlannerInbox
    Priority -- "planned commands, PlanFailed" --> IoThread
    IoManager -- "writes" --> Snapshots["Published snapshots: CurrentState, MachineStateMeasured, Faults, scheduled end per board"]
    Snapshots -. "read for deadlines" .-> Planner
    IoManager -- "events" --> Triggers["TriggerDispatcher thread"]
    IoManager -- "Send" --> Communicators["Communicators, one per board"]
    Communicators -- "PacketReceived" --> IoManager
    Communicators <-- "USB serial" --> Boards["MCU boards: motion on a virtual clock times k, 5 min host-loss shutdown"]
```

# Resulting Design

## Owners and the state they own
| State | Only writer | How others see it |
|---|---|---|
| `MachinePlan`: `Queued`, [[MoveQueue]], `LatestQueuedState`, `PendingBarrier`, `PlanningGeneration` | `Planner` (the worker holding that machine) | Not read by anyone else. `IoManager` changes them only by sending `ResetTo` or `BarrierResolved`. |
| `ReadyToSend` | `Planner` enqueues, `IoManager` dequeues | Single-producer, single-consumer queue |
| `MachineIo`: `InFlight`, `BoardStates` (sequence numbers, buffer bytes, `ClockSync`), watchdogs | `IoManager` | Not shared |
| `CurrentState`, `MachineStateMeasured`, `Faults`, status, scheduled end per board | `IoManager` | Immutable snapshots published with `Volatile.Write` |
| `TriggerRuntime` | `TriggerDispatcher` thread | Not shared |

The only synchronization left is inside concurrent queues and inboxes, inside each communicator's thread-safe `Send`, and a short lock (or concurrent structure) on the `Planner`'s scheduler queue. Sequence numbers and buffer counters move from [[ICommunicator]] into `BoardState`, so communicators only send and receive.

## Messages
| Message | From → to | Effect |
|---|---|---|
| `CommandsEnqueued` | Engine → `Planner` | The machine becomes eligible for planning. |
| `PlannedCommands` | `Planner` → `IoManager` | Timed commands are added to `ReadyToSend`. |
| `PlanFailed` | `Planner` → `IoManager` | Latches `CommandInvalid` and stops the queue. The planner never writes status itself. |
| `ResetTo(state, generation)` | `IoManager` → `Planner` | Discards unsent plans and restarts from `state` after a pause, cancel, fault or emergency stop. Work from an older generation is thrown away. |
| `BarrierResolved(state)` | `IoManager` → `Planner` | Planning continues after an unpredictable conditional command. The machine becomes urgent, with its deadline set to now. |
| `ReplanMotion(SpeedFactor)` | Engine → `Planner` | Replans moves outside the frozen window at the new speed factor. |
| `SendImmediate(cmd)` | Engine → `IoManager` | Validated and sent on the next wake, ahead of all queued traffic. |
| `PacketReceived` | Communicator → `IoManager` | Completions, freed buffer bytes, clock sync responses and board status. |
| `Dispose` | Engine → both | Safe shutdown (see below). |

# Questions and Answers

## Threads and priority
**Q: One thread for every machine, one thread per machine, or something else?**
A: Two tiers. A dedicated, high-priority `IoManager` thread handles I/O and safety, and a `Planner` pool of worker threads takes tasks from a priority queue. A pool (rather than a thread per machine) keeps control of priority between machines in our code instead of leaving it to the OS. The worker count defaults to a value in `EpsilonCore.Constants` and can be overridden by a setting. It is never tied to Debug or Release builds, so both run the same code.

**Q: How do we stop one machine's best-effort planning from starving another machine?**
A: Thread priorities between machines are the wrong tool, because a high-priority thread waiting on a lock held by a low-priority one is stuck (priority inversion). Instead:
- The board's buffer is the real-time guarantee: a few seconds of buffered motion makes host scheduling jitter irrelevant.
- Priority is a deadline: the time each machine's planned motion runs out.
- Urgent work (planning) and I/O work never share a lock.

**Q: Can more than one worker plan the same machine?**
A: No. Each command is planned from the state the previous one produced, so planning is sequential per machine. At most one worker holds a machine at a time. One machine can still use several cores through data parallelism inside a solve: most of `SolveAllMoves` is independent per move, and only the junction pass links neighbors.

**Q: How does the `IoManager` thread stay responsive?**
A: Both `ThreadPriority.Highest` and pinning to a core, since the firmware usually runs on a computer dedicated to it. This only works because the `IoManager` never waits on anything a planner holds.

**Q: How is the planner's priority queue ordered?**
A: Two tiers:
- **Urgent:** planning needed to keep each machine's planned motion 4 s ahead, ordered by the time that motion runs out (earliest first).
- **Spare:** planning beyond 4 s (the rest of the program, for exact run times), round-robin across machines, only while no urgent task waits. It is broken into chunks.

A machine whose board is running a long conditional command (such as PID autotuning) has no urgent work, because its board can't run dry. When a barrier resolves, the machine becomes urgent with its deadline set to now.

## Planning
**Q: How is solving moved out of the lock?**
A: The worker takes a snapshot, solves with no lock held, then commits. `MachineStatePredicted` is immutable, so the snapshot can't change underneath it. `Move` objects are mutated during solving, so the worker must own them exclusively. With single ownership there is no lock at all: a `ResetTo` increments `PlanningGeneration`, and a solve that finishes with an older generation is discarded. Without that check, a solve finishing after an emergency stop would put stale moves back into the queue.

**Q: How far ahead is motion planned?**
A: As far as possible. The goal is to see exact program run times, ideally by planning the whole program before it runs (excluding live adjustments). The 4 s horizon only separates urgent planning from spare-time planning. Sending is limited only by board buffer space.

**Q: How is planning organized so previews are possible?**
A: A pure `MotionPlanner`: `(MachineStatePredicted, commands) → planned commands with exact durations`. It doesn't touch the queue, the communicators or any lock. The live queue and run-time previews both use it, and it can be tested without hardware.

**Q: How are run times estimated across commands whose duration isn't known?**
A: With simple estimates, reported as a single number with no uncertainty range:
- Homing: 10 s per axis.
- Heating: each heater gets a `HeaterKind` (`Hotend`, `Bed`, `Chamber`, `Other`) and a `HeatingRate` that can be overridden in `AddHeaterCommand`. Defaults: hotend 1.5 °C/s, bed 0.1 °C/s, chamber 0.02 °C/s.
- Instant commands (such as adding a heater) and user inputs (such as clicking OK on a popup) take 0 s.
- A preview starts from measured temperatures if the machine is connected, otherwise from 25 °C. Waiting for a heater to cool uses the heating rate until cooling rates exist.
- During a run the estimate is recomputed continuously: remaining planned time divided by `k`, plus the remaining conditional estimates.

**Q: Should the plan made for a preview be reused when the program runs?**
A: Not for now. Users usually either start a program right away or upload it and run it much later, so caching rarely helps. It may be worth adding later.

**Q: How much planned-ahead data is kept?**
A: Fully solved plans are kept up to a byte budget per machine (in `Constants`, for example 256 MB). Beyond it, the spare tier only computes durations for the run-time estimate and discards the step data, which is solved again when the urgent tier reaches it.

## Live adjustments
**Q: Which adjustments must take effect sooner than planned motion?**
A: Babystepping, pausing, setting a pin output, speed changes, extrusion flow, spindle speed, fan speed and heater temperature. Slowing down and babystepping are the urgent ones, because they can save a nozzle from clogging or a first layer from failing. Speeding up isn't urgent.
- **Speed:** slowing down uses board-side time scaling `k ≤ 1`, which is always safe. Speeding up replans moves that haven't been sent and aren't about to be.
- **Flow and spindle speed:** multipliers per extruder and per spindle.
- **Fan:** a multiplier from 0% to 100% per fan.
- **Temperature:** a flat offset of ±X °C per heater, so later commands still take effect.
- **Pin output:** an absolute value that later commands override (the last write at execution time wins).

**Q: How do other firmwares implement a feed-rate override?**
A: None of them compress step times that have already been computed. Klipper's `M220` scales the speed of moves as they are read, so the change appears after its roughly 2 s buffer. Marlin scales moves as they enter its planner buffer. Grbl and LinuxCNC plan on the controller and ramp to the new rate in real time.

**Q: How does board-side time scaling work?**
A: Each board runs its queued motion schedule on a **virtual clock** that advances at rate `k`. A change of `k` takes effect on every board at the same virtual tick, because commands are scheduled at one shared start time across boards. `k` is ramped at a limited rate, since a jump in speed would mean infinite acceleration. Only motion durations scale: heaters, communication timeouts and host watchdogs use real time, and heating is still estimated at the same rate. `k` is limited to 100% or less, because scaling time by `k` scales acceleration by `k²`.

**Q: How do slowing down and speeding up combine?**
A: The user sets one speed factor `S`. The effective speed is `k·m`, where `m` is the factor moves were planned at. On any change of `S`:
1. Immediately set `k = min(1, S / m)` (ramped). This applies to moves already sent or frozen.
2. Replan every move that isn't frozen with `m = S`.
3. At the virtual tick where the first replanned move starts, `k` returns to 1.

Moves that are sent, or that start within 1 s (`Constants`) of being sent, are frozen, so the board's buffer can't run dry during recalculation. The replanned motion starts at the last frozen move's exit velocity, not at zero, so the solver needs a fixed start velocity. Run-time estimates are recomputed after replanning.

**Q: Does overriding a pin ever require replanning?**
A: No, by rule. `AddPinCommand` takes a `LiveAdjustable` flag that defaults to false. Only pins with the flag (lights, buzzers) can be overridden live, and validation refuses commands whose planning depends on such a pin.

**Q: How do temperature offsets interact with "off"?**
A: "Off" is its own command, `TurnHeaterOffCommand`, which sets `Activated = false`. A target of 0 °C is different from off, because a machine in a room below freezing would have to heat to reach it. `SetHeaterTargetCommand` sets the target and `Activated = true`. The offset applies to heater targets and wait-for-temperature targets while the heater is activated, clamped to the heater's maximum. A `WaitForTempCommand` on a heater that is off fails validation.

## Faults and recovery
**Q: What happens when code on the engine threads throws?**
A: The exception is caught. It latches a new `FaultType.InternalError` on that machine only, and the thread keeps serving the other machines.

**Q: What happens when a board loses communication?**
A: The machine's queue faults (`CommunicationFailed`). Its other boards keep clock sync, temperature reports and safety monitoring. The `IoManager` polls the lost board every 1 s to reconnect. The board keeps its id.

**Q: What does a board do without the host, and when is re-initialization needed?**
A: A board that loses the host keeps its heaters and motor positions for 5 minutes, then shuts down safely (heaters off, motors off). Anything longer is a fire risk. The host applies the same 5-minute hold to the machine's healthy boards, so the whole machine either recovers within 5 minutes or shuts down together. Each side times on its own clock, and the most cautious side wins. On reconnect, the machine needs re-initialization if any of these are true:
- The board reports a new restart id (it rebooted).
- The board reports that its timeout fired.
- The host's own hold expired.

Clock sync requests act as the heartbeat, so their interval must stay well below 5 minutes.

**Q: How is a machine re-initialized?**
A: By rebuilding the whole machine. The host tells every board to reset, starts from an empty state and runs the machine's initialization routine again (passed to `AddMachineQueue` as a delegate; the desktop app wraps a script such as `InitializeMachineA.cs`). All axes end up unhomed. This is rare enough not to justify re-initializing a single board, and after a 5-minute timeout every motor has been shut down anyway. If initialization fails, it latches `FaultType.InitializationFailed`, which is not retried automatically and isn't in the default `FaultPolicy`. Outages shorter than 5 minutes with no reboot need no re-initialization.

**Q: Can a program resume after a communication fault?**
A: Not for now. The program is aborted. Resuming from the first unresolved command (using `LineNumber`) is a later task, and is easier once the pure planner exists.

## Engine API and lifecycle
**Q: Does the `IoManager` poll?**
A: No. It waits on its inbox or the earliest deadline (watchdog expiry, pause timeout, next clock sync request, reconnect poll, fault hold). Planner workers block on their queue. When every machine is faulted, all threads sleep, and clearing a fault is a message that wakes them.

**Q: Why can't `SendImmediate` just validate on the caller's thread?**
A: Validation reads state that only the `IoManager` may touch. The core is `Task<Result> SendImmediateAsync`, which posts a message carrying a `TaskCompletionSource`. `Result SendImmediate` blocks on it with a timeout (in `Constants`), so scripts and the UI keep a simple synchronous call while triggers and async code can await it. The blocking version asserts that it isn't called from the `IoManager` thread, which would deadlock. Emergency stop keeps its fast path: it sends from the caller's thread, then posts.

**Q: How do callers wait for a machine to finish?**
A: With `Task<Result> WhenAllCommandsComplete(machineId)`, completed by the `IoManager` when the queues empty or the machine faults. The polling `CompleteAllCommands` is removed.

**Q: How does the engine shut down?**
A: `EpsilonEngine` implements `IDisposable`, and the finalizer is deleted. `Dispose` stops the threads and shuts the boards down safely (stop motion, heaters off, motors off), then disconnects the communicators. Before calling it, the desktop app asks for confirmation if a machine is running or heating.

## Naming and order of work
**Q: What are the new names?**
A: `Planner`, `IoManager`, `MachinePlan` and `MachineIo` for the new classes. `MachineState` became [[MachineStatePredicted]] and `MeasuredValues` became [[MachineStateMeasured]].

**Q: In what order is this built?**
A: In stages, where the app builds and runs after each one and each can be committed on its own:
1. Renames only.
2. Move solving out of the lock, with a generation check, inside today's single loop.
3. Split the engine into `Planner` and `IoManager`.
4. Thread priority, pinning, worker pool and the two-tier priority queue.
5. Pure `MotionPlanner`, full-program look-ahead and run-time estimates.
6. Live adjustments.
7. Communication fault recovery.

Stages 6 and 7 also need updates to the [[Communication Protocol]]. The tasks for each stage are in [[To Do]].
