This page defines the words used throughout Epsilon Firmware's code and documentation, so new contributors can read the other notes and the code without guessing. Terms are grouped by area and roughly ordered so each one only relies on terms defined above it. For the bigger picture, read [[Architecture]] first; for the wire details, [[Communication Protocol]].

# General
- **Host**: the computer side of the firmware, written in C# (`src_host`). It does almost all of the thinking: planning, kinematics, curve fitting, faults and recovery. One host can run several machines.
- **MCU / board**: a microcontroller board (for example a BTT SKR Pico or Octopus Pro) running the C++ side of the firmware (`src_mcu`). A board follows the host's instructions, makes steps, reads sensors and reports back. One machine can have several boards. On the host a board is a [[Board]].
- **Port**: one build of the board firmware for one kind of hardware. `ports/rp2040` runs on RP2040 boards; `ports/desktop` builds the same firmware as a DLL so tests can run it on a PC.
- **Core** (MCU): the portable part of the board firmware (`src_mcu/core`, `epsilon::Firmware`), shared by every port.
- **HAL** (hardware abstraction layer): the functions the core needs from the hardware (clock, bytes to and from the host, pins, steps, thermometers), declared in `hal.hpp` and defined by each port.
- **Machine**: one physical machine (a printer, plotter, CNC...). On the host it is a [[Machine]], with a stable id that scripts and the UI hold on to.
- **Script**: a C# file (`.cs`) that sets up and drives a machine, run with Roslyn by EpsilonScripting's `ScriptRunner` (from EpsilonDesktop, tests or any host). It can enqueue bound commands (built directly) and unbound ones (from G-code), send immediate commands, add triggers and do anything conditional. The **startup script** runs when the app launches (`sample_data/LilBinSkrPico.cs` is an example). A script is **registered** with `AddScriptCommand` under a name, with its parameters, before it can be called (`RunScriptCommand`, `M98`); **supported scripts** (homing, bed mesh probing) ship with EpsilonCore. See [[G-code Syntax]].
- **Macro**: a G-code file (`.g`, `.gcode` or `.txt`). It consists only of unbound commands, and has no variables, conditions or loops: anything conditional is a script. See [[G-code Syntax]].

# Machine state
- **Entity**: anything looked up by id: boards, pins, axes, actuators, endstops, heaters, thermometers, LEDs ([[IEntity]]). Every entity of a machine lives once in its [[Entities]] lists; other objects refer to it by id.
- **Predicted state**: a [[MachineStatePredicted]], an immutable record of everything the commands decide (positions, target temperatures, entities, triggers). Applying a command produces a *new* predicted state; the old one is untouched, which makes cancelling commands simple.
- **Current state** (`Machine.CurrentState`): the predicted state after the last command that actually finished on the boards.
- **Latest queued state** (`Machine.LatestQueuedState`): the predicted state after the last command queued. Cancelling commands sets it back to the current state.
- **Resultant machine**: the predicted state a command leaves behind (`QueuedCommand.ResultantMachine`).
- **Measured state**: a [[MachineStateMeasured]], values only sensors can tell (actual temperatures, board statuses, digital inputs). Never reverted, because a measurement is still true after commands are cancelled.
- **Live adjustments**: changes made while running that apply on top of what was already planned ([[LiveAdjustments]]): babysteps, the speed factor and temperature offsets. Never reverted.
- **Setup command**: a command that builds the machine (`Add*Command`: add a board, pin, axis, kinematics, endstop...). Even setup is done with commands instead of editing a state directly.

# Motion terms
- **Axis**: a coordinate of the tool in the user's space, such as X, Y or Z ([[AxisLinear]], [[AxisRotational]]). G-code and moves are written in axes.
- **Actuator**: something that physically moves, such as a stepper motor ([[IActuator]]). A SCARA arm's two joints are actuators; its X and Y are axes.
- **Kinematics**: the maths that turns axis positions into actuator positions (**inverse kinematics**) and back (**forward kinematics**) ([[IKinematics]]: [[KinematicsCartesian3D]], [[KinematicsScara2D]], [[KinematicsLinear]] for a single axis such as a SCARA's Z). A machine's [[MotionSystem]] combines one or more [[CompositeKinematicSystem]]s.
- **Logical / physical position**: a logical axis position is where commands and G-code say the tool is; the physical one is where the machine must really put it. **Compensations** ([[ICompensation]], `CompositeKinematicSystem.Compensations`) map one to the other before inverse kinematics and back after forward kinematics, so axis positions are always logical and actuator positions physical.
- **Bed mesh** ([[BedMesh]]): the first compensation. A grid of measured bed heights, interpolated bicubically, added to Z. **Fade height**: above it the mesh no longer corrects Z; below it the correction fades in linearly, full at Z = 0.
- **Z probe** ([[ZProbe]]): a switch on the toolhead that triggers when it touches the bed. **Probing** ([[ProbeCommand]]) moves Z down until it triggers and measures the bed's height there ([[ProbeMeasurement]]); unlike homing it doesn't set a position. Mesh bed leveling probes a grid and builds a mesh from the measurements ([[BuildBedMeshCommand]], the supported script `ProbeMesh`).
- **Joint space**: positions in actuator terms (angles or motor distances), as opposed to axis space.
- **Stepper / stepper driver**: a stepper motor ([[IStepper]]: [[StepperMotor]], [[StepperMotorLinear]]) and the step/direction chip that powers it ([[StepperDriver]]: a [[StepDirDriver]] or a [[Tmc2209Driver]], an entity added before its stepper, which refers to it by id). Each board has up to 8 steppers, set up with `CONFIG_STEPPER`.
- **Step / microstep / substep**: a step is one pulse to the driver, which moves the motor one **microstep**. A **substep** is 1/256 of a microstep; curves sent to boards are in substeps so they can be exact integers without falling on whole microsteps.
- **Endstop**: a switch an axis moves into to find where it is ([[Endstop]], [[EndstopSet]]). **Debounce time**: how long an endstop must read triggered before homing believes it.
- **Homing**: moving into the endstops so the machine knows its positions. An **unhomed** machine doesn't know where its axes are. Homing is a conditional command ([[MoveIntoEndstopsCommand]]).
- **Move**: one planned straight or arc motion ([[Move]]), sampled into [[MovePoint]]s about every 0.1 mm (or 0.1°).
- **ds/dt**: the speed along a move's path. Solving a move means finding ds/dt at every point within the speed and acceleration limits, which gives each point its time.
- **Solving**: working out a move's timing ([[MotionPlanner]], [[MoveQueue]]). Moves are solved in batches; a batch ends at zero velocity.
- **Junction**: the point where one move meets the next. **Square corner speed**: the speed change an actuator can take at once at a junction; like its speed and acceleration it has an absolute limit (`MaxSquareCornerSpeed`) and a quality limit (`QualitySquareCornerSpeed`) that the speed factor scales up to it.
- **Curve / curve segment**: what the host sends a board for each stepper: cubic Hermite segments of position over time, each with a duration, an end position (substeps) and an end velocity ([[CurveFitter]], [[TrajectoryEncoder]]). **Fit tolerance**: how far a curve may stray from the planned motion (default ¼ microstep).
- **Trajectory slice** ([[TrajectorySlice]]): a stretch of the motion sent as one `MOVE` per board, the same stretch on every board; what boards number, acknowledge and cancel. Move commands are points in time on the stream of slices. **Stream boundary** (`QueuedCommand.IsStreamBoundary`): a point between two slices the motion can be planned again from.
- **Smoothing window** (`MotionSystem.SmoothTime`): the moving average over each stepper's planned motion that removes the speed jumps at junctions; the steppers follow the plan half a window late. An extruder's stepper uses its own window (`Extruder.PressureAdvanceSmoothTime`), shifted so it still follows half the machine's window late.
- **Input shaper** (`InputShaper`): a filter that replaces an actuator's planned motion with weighted, delayed copies of itself, so the ringing each copy excites at the shaper's frequency cancels out ([[SetInputShaperCommand]]). Centered, so a shaped stepper still follows the plan half the smoothing window late.
- **Pressure advance** (K, `Extruder.PressureAdvance`): pushing the filament ahead of the plan by K times its speed while the toolhead prints, so the pressure in the nozzle keeps up with speed changes ([[SetPressureAdvanceCommand]]).
- **Step generation**: the board turning curves into exact step times (`StepGenerator` in `motion.hpp`). A stepper steps where its curve crosses halfway between two microsteps.
- **Step lead**: how early the core hands a step to the port before it is due (3 ms on the RP2040, using PIO; 0 on the desktop port).
- **PIO**: the RP2040's programmable I/O state machines, which time the step pulses to the clock cycle.
- **Stop tail**: the gentle ramp to rest a board runs when it must stop mid-move. Every stepper slows over the same machine-wide time T_stop, so the tool coasts straight. **Instant-stop speed** (`InstantStopSpeed`): below this every stepper may just stop at once.
- **Stepper positions**: the microsteps each board stepper is at, reported in `STEPPER_POSITIONS` after a stop. The host compares them with its own counts ([[StepperPositions]]) and moves the axes there, so they stay homed.
- **Babystep**: a small live nudge of an actuator in whole microsteps while running ([[BabystepImmediateCommand]]).
- **Speed factor (S)**: the user's speed override; moves are planned at the requested speed × S ([[SetSpeedFactorImmediateCommand]]).
- **Virtual clock / k**: each board runs its schedule on a clock that advances at rate k (0.1 to 1) of real time. Lowering k slows commands already sent without resending them. See [[Communication Protocol#Virtual clock]].
- **Frozen window** (`Constants.FROZEN_WINDOW_SECONDS`): commands sent or starting this soon are kept (and slowed with k) when the speed factor changes; the rest are planned again.

# Commands
- **Command**: anything that changes a machine. Queued commands implement [[ICommand]]; `EnqueueCommandSpecific` checks it against the machine and returns a [[QueuedCommand]].
- **QueuedCommand**: the result of queuing a command: its [[ErrorLevel]] and message, resultant machine, the [[BoardMessage]]s to send, and its expected duration.
- **Scheduled command** ([[IScheduledCommand]]): runs in order and takes a known time (a move, setting a target temperature). Its result is predicted when queued.
- **Conditional command** ([[IConditionalCommand]]): runs in order but finishes at an unknown time, decided by a sensor (homing, waiting for a temperature). The board reports a [[CommandOutcome]] and `Resolve` builds the real result.
- **Barrier**: a conditional command whose result can't be predicted (`IsResultPredictable` is false). Nothing after it is planned until it resolves.
- **Immediate command** ([[IImmediateCommand]]): skips every queue and the board's buffer and acts at once: emergency stop, pause, resume, clear faults, babystep, status query, watch pin.
- **Direct command**: a command built in C# (by a script, the UI or a test), such as `MoveCommand.New(...)`. It is already **bound**: its axes, entities and quantities are ids and UnitsNet values.
- **G-code**: the text language slicers write. Epsilon accepts it only to support existing slicers; a new slicer could write a script instead, which is the ideal. Each G-code command becomes an unbound command ([[G-code Syntax]]).
- **Unbound command** (`IUnboundCommand`): a command whose names and plain numbers (axis names, `X10` without a unit) aren't tied to the machine yet. Only EpsilonGCodeInterpreter makes them; EpsilonCore wraps each direct command in one that binds to itself, so every command takes the same path.
- **Bind**: turning an unbound command into an ordered list of bound commands against the predicted state it is planned on (axis names to ids, numbers to quantities in the machine's unit set). Done by the planner, just before planning. Not the same as **resolve** below.
- **Resolve**: a command is resolved once every board has finished all of its messages; it then becomes part of the current state. Commands resolve strictly in queue order.
- **In flight**: sent to a board but not yet resolved.
- **Requires zero velocity** (`RequiresZeroVelocity`): the planner brings the machine to rest before this command.
- **Expected / estimated duration**: how long a scheduled command takes (`ExpectedDuration`), or a guess for a conditional one (`EstimatedDuration`, from [[RunTimeEstimator]]).

# Engine and threads
- **Engine**: [[EpsilonEngine]], the facade scripts and the UI talk to. It owns two workers: the planner and the I/O manager.
- **Planner**: [[Planner]], a scheduler thread and a pool of workers that plan each machine's commands ([[MachinePlan]]). It advances the latest queued state.
- **I/O manager / I/O thread**: [[IoManager]], one high-priority thread that sends to and receives from every board ([[MachineIo]], one [[BoardIo]] per board). It advances the current state.
- **Inbox / message** (engine): the planner and the I/O manager don't share locks; they post messages to each other's inboxes (`Engine/EngineMessages.cs`). Not to be confused with a board message.
- **Generation**: a counter the I/O manager increments after a pause, fault or emergency stop, so stale batches from the planner are dropped.
- **Planning horizon** (`Constants.PLANNING_HORIZON_SECONDS`): how far ahead the planner tries to stay. A machine with less planned is urgent.
- **Communicator**: [[ICommunicator]], a byte stream to one board ([[SerialCommunicator]] for USB/UART; `FakeBoard` in tests).
- **Event**: a typed [[MachineEvent]] the engine publishes as things happen (command queued, sent, resolved, fault, status changed, pin changed...).
- **Trigger**: a rule that runs an effect when an event happens and a condition holds, or on a timer ([[Trigger]], [[TriggerDispatcher]]). The desktop UI observes machines through triggers.
- **Run-time estimate**: how long a program or the rest of the queue will take ([[RunTimePreview]], `Machine.RemainingRunTime`).

# Statuses and faults
- **Machine statuses** (`MachineQueueStatus`): `Running`, `Pausing`, `Paused`, `Stopped` (after a fault; needs faults cleared) and `EmergencyStopped`.
- **Fault**: something that stopped the machine. Each kind is a [[FaultType]], latched in [[FaultLatches]].
- **Latch**: a fault stays set ("latched") until cleared on purpose with a [[ClearFaultsImmediateCommand]], even if the cause goes away, so nothing restarts silently.
- **Fault policy** ([[FaultPolicy]]): which fault types an *automatic* clear (from a trigger) may clear.
- **Fault report**: a board telling the host it faulted (`FAULT_REPORT`, mapped by [[FaultReport]]).
- **Error levels** ([[ErrorLevel]]): when planning, `Warning` is logged and still runs, `Unnecessary` is logged and skipped, `Error` stops planning.
- **Ran dry**: a board's buffer emptied while a stepper was still moving, because the next `MOVE` arrived too late.
- **Path interrupted**: boards finished different parts of a command that spans several of them, so positions are known but the path between them wasn't followed.

# Communication
- **Protocol v2**: the current host-to-board protocol, specified in [[Communication Protocol]] and decided in [[Communication Protocol v2]].
- **`protocol.def`**: the one file that defines every message, read by both the C++ (X-macros) and the C# ([[CommunicationSchema]]). The **schema hash** of it must match on both sides.
- **Message** (board message): one encoded instruction or report, such as `MOVE` or `PROGRESS` ([[BoardMessage]], [[DecodedMessage]]). Codes 1–127 are queued, 128–191 immediate, 240–255 from the board.
- **Frame**: up to 64 bytes on the wire, holding one or more messages, protected by a CRC and separated by `0x00` ([[Framing]]).
- **COBS / CRC16**: COBS encodes a frame so it never contains `0x00`; CRC16 detects corrupted frames, which are dropped.
- **VLQ / SVLQ**: variable-length unsigned and signed integers, so small numbers take few bytes.
- **Packing**: putting several messages into a frame, and splitting long queued commands across frames ([[Packing]]).
- **Link / link window**: the layer that numbers frames, acks them and resends lost ones ([[LinkWindow]] on the host, `epsilon::link::Link` on the board).
- **Ack / NAK**: an ack says which frame a side expects next; a NAK asks for a resend after a gap.
- **Go-back-N**: after a loss, the sender resends every unacked frame from the gap onward.
- **Session / RESYNC**: both ends of a link agreeing on where frame numbering starts. A board that starts its own session has restarted.
- **Unsequenced frame**: a frame outside the numbering, used only for the emergency stop's fast path.
- **Command timing** ([[CommandTiming]]): the prefix of each queued command that says when it starts: `AtClock` (a board clock tick) or `AfterPrevious` (when the board's previous command finishes).
- **Command number**: boards number queued commands from 0 in each session; completions refer to these numbers.
- **Progress / completion**: `PROGRESS` reports the last command a board finished and the buffer bytes freed; `COMMAND_RESULT` reports a conditional command's outcome.
- **Clock sync**: the host estimating each board's clock from `CLOCK_SYNC_REQUEST`/`RESPONSE` exchanges ([[ClockSync]]), so commands on several boards can start at the same tick. Clock sync requests are also the host's heartbeat.
- **Restart id**: a random number a board picks at power-up. A new one means the board rebooted and lost its setup.
- **Identity**: what a board reports in reply to `IDENTIFY`: name, firmware version, schema hash, clock rate, buffer size and pins ([[BoardIdentity]]).
- **Lost board**: a board the host stopped hearing from (resends ran out, a send failed, or too long without a reply).
- **Recovery deadline** (`Constants.RECOVERY_DEADLINE_SECONDS`): every board must hold a command this long before it is due, or it and everything after it are cancelled (`CANCEL_FROM`) on every board.
- **Board-side hold**: a board that hears nothing from the host for 5 minutes shuts down safely by itself.
- **Rebuild / initialization routine**: after a board reboots, the machine is set up again from the routine passed to `AddMachineQueue`.

# Testing
- **Desktop DLL**: `epsilon_mcu_desktop`, the real board firmware built for a PC, with a simulated clock and pins.
- **FakeBoard**: a test communicator that runs the desktop DLL in real time, with fault injection on the wire (drops, corruption, delay) and hooks to complete commands, report faults, set pins and so on.
- **TestMachines**: helpers in `EpsilonCore.Tests` that build test machines from setup commands.
