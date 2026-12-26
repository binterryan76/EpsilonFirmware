## Overview
Where each part of the firmware runs: callers talk only to [[EpsilonEngine]]; on the host the [[Planner]] plans commands and the [[IoManager]] talks to the boards, each on its own thread; the board firmware runs the same core on every port behind the Hal. Words you don't know are defined in [[Terminology]]. The diagram is also kept as an editable file in `documentation/drawio/System Overview.drawio`.

```mermaid
flowchart TB
    subgraph Callers
        Desktop["EpsilonDesktop: WPF UI; C# scripts through EpsilonScripting (Roslyn)"]
        Tests["EpsilonCore.Tests (xUnit)"]
    end
    Desktop -- "commands" --> Engine
    Tests --> Engine
    Engine["EpsilonEngine: thin facade, no thread of its own"]

    subgraph Host["Host: EpsilonCore (C#, src_host)"]
        subgraph PlannerT["Planner: scheduler thread + worker pool"]
            MachinePlan["MachinePlan: call stack of frames, MoveQueue"]
            MotionPlanner["MotionPlanner (pure): validate, solve moves"]
            Fit["TrajectoryEncoder + CurveFitter: trajectory slices (MOVE curves)"]
        end
        subgraph IoT["IoManager: one pinned, high-priority thread"]
            MachineIo["MachineIo: ReadyToSend, InFlight, Status"]
            BoardIo["BoardIo per board: LinkWindow, Packing, Framing"]
            Clock["ClockSync, watchdogs, reconnect polls"]
        end
        Triggers["Trigger thread: TriggerDispatcher"]
        Machine["Machine: CurrentState, LatestQueuedState (immutable); Measured, Faults, LiveAdjustments (never reverted)"]
    end

    Engine -- "CommandsEnqueuedMessage" --> PlannerT
    Engine -- "SendImmediate" --> IoT
    PlannerT -- "PlannedCommandsMessage" --> IoT
    IoT -- "MachineEvents" --> Triggers
    PlannerT -- "LatestQueuedState" --> Machine
    IoT -- "CurrentState, Measured, Faults" --> Machine

    BoardIo <-- "frames" --> Comm["ICommunicator: SerialCommunicator (USB / UART), or FakeBoard in tests"]

    subgraph Board["Board firmware (C++20, src_mcu)"]
        Core["core: epsilon::Firmware (link, command buffer, StepGenerator, faults)"]
        Hal["hal.hpp: the Hal"]
        Ports["ports: rp2040 (PIO steps, TinyUSB) or the desktop DLL (tests)"]
        Core --> Hal
        Ports -. "define" .-> Hal
    end
    Comm <-- "USB / UART" --> Core
    Hal --> Hardware["Stepper drivers, heaters, thermometers, endstops, pins"]
    Def["protocol.def: every message, read by both sides"]
```

## Visual Studio Projects
### EpsilonCore
This is a Visual Studio project which contains most of the firmware code on the host side (not microcontroller code). It compiles into a .dll file so that multiple types of user interfaces can be used.

#### Immutable Records
EpsilonCore uses many immutable records and the core idea is that each machine can receive commands and each command will result in a new machine. For example, a move command will result in a new machine where the axes are at a different position and a set temperature command will result in a machine where a heater has a different target temperature. Not everything about a machine's state can be predicted solely by the commands sent to it, such as a heater's actual temperature. Consequently, this value must be continually measured by a thermometer to keep the system state updated. Measured values like this are kept in a mutable portion of memory because there is never a situation where we need to revert to a previous measurement. Conversely, if some commands are queued and sent to a microcontroller and then those commands are cancelled, we do need to be able to revert to a previous machine state since those commands will no longer be applied. Immutable objects make reverting to a previous machine state trivial.

The diagram below shows this in practice. Each [[MachineStatePredicted]] is made by one command from the one before it. [[Machine]] points at two of them: `CurrentState`, which the [[IoManager]] moves on as commands resolve on the boards, and `LatestQueuedState`, which the [[Planner]] moves on as it queues commands. Cancelling commands just moves `LatestQueuedState` back to `CurrentState`, and the cause of the stop is then applied as a new change. `Measured`, `Faults` and `LiveAdjustments` live beside the states and are never reverted. The diagram is also kept as an editable file in `documentation/drawio/Predicted State Timeline.drawio`.

```mermaid
flowchart LR
    subgraph Running["While running"]
        direction LR
        S0["State 0: after setup"] -- "Home" --> S1["State 1: homed"]
        S1 -- "Move to A" --> S2["State 2: at A"]
        S2 -- "Move to B (in flight)" --> S3["State 3: at B"]
        S3 -- "Set temp (planned)" --> S4["State 4: heater 210 °C"]
        S4 -- "Move to C (planned)" --> S5["State 5: at C"]
        Cur(["CurrentState"]) -.-> S2
        Lat(["LatestQueuedState"]) -.-> S5
    end
    subgraph Stopped["After a pause, a fault or cancelled commands"]
        direction LR
        T2["State 2: at A"] -- "stop applied as a new change" --> T2b["State 2′: axes where the steppers stopped"]
        T3["States 3 to 5: discarded"]
        Both(["CurrentState and LatestQueuedState"]) -.-> T2b
    end
    Running --> Stopped
```

##### Performance Analysis
I'm worried about heap churn for these relatively short lived machine state records.

2 hr 30 min print (9000 seconds)(total of about 400440 G-code commands):
G1    231943 line move (25.7 linear moves per second)
G3    84435 arc move (9 arc moves per second)
M204  29864 set acceleration
M106  20583 set speed of fan
G2    16529 arc move (1.8 arc moves per second)
G17   11219 set XY plane of arc move
M622  1326 conditional statement begin
M1002 681 update LCD

total of 332907 moves
total of 36 moves per second

#### Life of a Command
How one [[MoveCommand]] goes from a script to the board and back. The stages along the top of the diagram are where the command waits: `MachinePlan.Pending`, the [[MoveQueue]], `MachineIo.ReadyToSend` and `MachineIo.InFlight`, until it resolves. The diagram is also kept as an editable file in `documentation/drawio/Life of a Command.drawio`, which also shows what happens when planning fails or the machine stops.

```mermaid
sequenceDiagram
    participant Caller as Caller (script, UI)
    participant Planner as Planner thread
    participant Io as IoManager thread
    participant Recv as Communicator receive thread
    participant Board as Board firmware
    participant Trig as Trigger thread

    Caller->>Planner: 1. EnqueueCommand → CommandsEnqueuedMessage
    Note over Planner: 2. MachinePlan.Pending
    Note over Planner: 3. EnqueueCommandSpecific(LatestQueuedState) → QueuedCommand<br/>LatestQueuedState = ResultantMachine, CommandQueuedEvent
    Note over Planner: 4. Moves solved in a batch (MoveQueue)<br/>TrajectoryEncoder + CurveFitter cut the motion into slices (MOVE messages)
    Planner->>Io: PlannedCommandsMessage (batch, generation)
    Note over Io: 5. MachineIo.ReadyToSend
    Note over Io: 6. CommandTiming prefix (AtClock or AfterPrevious)<br/>BoardIo.SendQueued → InFlight, CommandSentEvent
    Io->>Board: frames (Packing → LinkWindow → Framing → ICommunicator.Send)
    Note over Board: 7. Buffered; starts at its tick<br/>StepGenerator → hal::step()
    Board->>Recv: 8. PROGRESS (COMMAND_RESULT for conditional commands)
    Recv->>Io: 9. FrameReceivedMessage
    Note over Io: 10. Resolved in queue order once every board finished it<br/>CurrentState = ResultantMachine, CommandResolvedEvent
    Io->>Trig: MachineEvent
    Note over Trig: 11. TriggerDispatcher runs matching triggers
```

If planning fails (`ErrorLevel.Error`), the planner posts `PlanFailedMessage` and stops until faults are cleared. If the machine pauses, faults or is emergency stopped, the [[IoManager]] increments `MachineIo.Generation`, discards unresolved commands and sends the planner back to `CurrentState` with `ResetToMessage`.

### EpsilonDesktop
This is a Visual Studio project which contains a desktop interface for Epsilon Firmware. It compiles into an .exe file which can run on Windows. It is a useful tool for debugging EpsilonCore because it can run with the Visual Studio debugger on the same machine used to develop code so you don't have to use a web interface for most debugging.

## UnitsNetHelpers
This is a Visual Studio project which contains helper functions and classes to extend the [UnitsNet](https://github.com/angularsen/UnitsNet) library. It compiles into a .dll file.

## EpsilonPlotter
This is a Visual Studio project which contains code to generate plots for EpsilonCore. It was mainly created for debugging purposes and may be removed at some point but if plots are used more within Epsilon Firmware then it may survive. It compiles into a .dll file.
