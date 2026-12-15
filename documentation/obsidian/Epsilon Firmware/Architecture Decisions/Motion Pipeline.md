Decided 2026-12-10 in a design interview ("grilling" session) about mesh bed leveling, pressure advance, input shaping and phase stepping.

# Summary
**Original question:** will mesh bed leveling, pressure advance, input shaping and phase stepping fit the architecture being built now? Which run on the host and which on the board, and are extruder moves solved like any other axis?

**Problems found in the current design:**
- Every move starts and ends at rest. `Move.CalculateDsDtValuesAndPointTimes` solves each move on its own from `StartDsDt` (zero by default) down to zero, and `MoveEncoder.Sample` pins both ends of every move to zero (a guard against floating error, because a `MOVE` that ends moving with nothing after it faults with `RAN_DRY`). The junction limits in [[MoveQueue]] only cap the end points, which are zero anyway. There is no junction blending, so the machine stops at the end of every G-code line.
- Each move command owns its `MOVE` messages and resolves when they complete. Input shaping delays part of each move's motion by up to the shaper's duration D (about 1/f), into the next move's time, and many short G-code lines each cost a `MOVE` with its own timing prefix.
- Extruders are plain axes: `IsExtrusionAxis` is only read by the desktop UI. E counts in `Move.AxisHypotenuseDistanceLinear` (so F is the XYZE speed, not the XYZ speed G-code means) and in the junction angle.
- The host tracks each board stepper's position in whole microsteps (`MachineIo.StepperMicrosteps`), which only works while every command boundary is a whole microstep.

**Conclusion:** mesh leveling, pressure advance and input shaping run on the host, between solving and curve fitting; phase stepping runs on the board behind the `Hal`. The board only ever follows curves. Motion becomes one continuous trajectory per actuator, sent as a stream of [[TrajectorySlice]]s that commands no longer own; commands are points in time on that stream. Extruders become their own entity. Nothing on the wire changes for phase stepping: the curves are already in substeps (1/256 microstep), not steps.

```mermaid
flowchart TB
    Axes["1. Logical axis positions (each 0.1 mm point)"] --> Comp["2. Compensation (mesh): logical to physical axes"]
    Comp --> IK["3. Inverse kinematics"]
    IK --> Solve["4. Solve ds/dt and times across the batch (per-actuator jumps at junctions allowed)"]
    Solve --> Time["5. Each actuator as a trajectory over time (+ history of the last D seconds)"]
    Time --> PA["6. Pressure advance (extruder actuators)"]
    Time --> IS["7. Input shaping (other actuators)"]
    PA --> Smooth["8. Smoothing (every actuator without a shaper)"]
    IS --> Smooth
    Smooth --> Cut["9. Slice cut times: shared by every board, at non-motion commands, longest that fit"]
    Cut --> Fit["10. CurveFitter over each slice"]
    Fit --> Move["11. MOVE messages, each slice ending on an integer substep"]
    Move --> Board["Board: steps (step/dir) or coil currents (phase stepping)"]
```

Steps 1 to 4 are the existing [[MotionPlanner]] and [[MoveQueue]]. Steps 5 to 11 are a new pure stage in `Planning/` that is the [[TrajectoryEncoder]], which already does steps 5, 8 and 9 to 11 (steps 6 and 7 come with pressure advance and input shaping).

# Resulting Design

## Where each feature runs
| Feature | Where | How |
|---|---|---|
| Mesh bed leveling | Host | Compensation transform on axis positions before inverse kinematics; moves are already sampled every 0.1 mm, so long moves follow the mesh. |
| Pressure advance | Host | E + K × smoothed extrusion speed on the extruder's trajectory, before curve fitting. |
| Input shaping | Host | Shaper applied to each actuator's trajectory over time, before curve fitting. |
| Phase stepping | Board | An output mode of the stepper; the board sets coil currents from the curve instead of making steps. |

## Trajectory slices
- Move commands send no messages of their own (`QueuedCommand.Messages` stays empty for them). They keep their `ExpectedDuration`, their predicted [[MachineStatePredicted]], line number, events and triggers.
- The new stage produces [[TrajectorySlice]]s: `MOVE` messages cut from the continuous trajectory. A cut keeps the velocity continuous; it only adds a segment boundary. Every slice ends on an exact integer substep.
- Slices are cut at the same times on every board of a machine (slice k covers the same time interval everywhere; a board with nothing moving gets nothing for it), at the time of every non-motion queued command (pin outputs, fans, temperatures), which then runs between two slices at its `AtClock` tick, and otherwise as long as fits a queued command.
- Slices are what boards number, acknowledge, complete and cancel. Recovery deadlines, `CANCEL_FROM`, `InterruptedCommand`/`PathInterrupted`, the frozen window, k and the plan memory budget work on slices.
- A command resolves by time: once the stream has completed past its planned end plus the shaper delay. *Built differently:* each shaper is centered (its raw motion moved earlier by its centroid), so every actuator keeps the smoothing window's delay w/2 and commands resolve at their planned end + w/2. After a stop, every command whose end is after the stop point is unfinished and is planned again, as today.
- The stream ends D after the last command's planned end, so the shaped tail is part of the stream. Barrier commands (homing, probing, waiting for temperature) wait for the stream to come to rest, tail included.
- The host tracks stepper positions in substeps, from the slices' integer end positions; whole microsteps are only guaranteed at rest.

## Junctions and smoothing
- The solver solves a whole batch together, with junction speeds as boundary conditions; only the batch's last move ends at zero. Each actuator may change velocity at once at a junction, within its square corner velocity (`MoveQueue.CalculateJunctionDsDtLimits`).
- The `MOVE` wire format stays velocity-continuous. The jumps are removed on the host: input shaping smooths them, and every actuator without a shaper (extruders included) gets a mandatory smoothing window, a short default one when none is set. *Built differently:* the shaper's discrete impulses only split a jump into smaller jumps, so a shaped actuator gets the smoothing window too (shaper, then box window).
- [[MotionPlanner]] keeps each actuator's last D seconds of trajectory before shaping across batches and across speed-factor replans after the frozen window (which also gives solving from a fixed non-zero start velocity its start conditions). A real stop (pause, fault, `Reset` to `CurrentState`) clears it.

## Stops
- The board's stop tail stays unshaped, and pressure advance doesn't run on it: the extruder just slows down with everything else.
- Setting up shaping warns when the machine's stop tail is shorter than 1/f.
- After a stop the host runs forward kinematics on the reported stepper positions, then the inverse of the compensation transform.

## Extruders and pressure advance
- An `Extruder` entity, added with an `AddExtruderCommand`, ties together the extrusion axis, its stepper, its heater, the pressure advance K and smooth time, and the flow multiplier. It joins the [[CompositeKinematicSystem]] through a one-to-one `KinematicsExtruder`, which also tells the pipeline which actuators are extruders.
- Extrusion axes are left out of the speed hypotenuse (F is the XYZ speed; E-only moves use the extruder's own speed) and out of the junction angle, but their own speed and acceleration limits still cap ds/dt. They aren't input shaped.
- Pressure advance only applies while the toolhead moves and extrudes forward; retracts, unretracts and loading filament are left alone.
- K and smooth time live in predicted state and are set with a queued command, so a calibration print can change K per layer. Automatic calibration (for example with an extrusion force sensor) ends by sending that same command.

## Mesh bed leveling
- A compensation transform in `Motion/`: pure and invertible, mapping logical axis positions to physical ones. It runs before inverse kinematics and its inverse after forward kinematics (including `StepperPositions`). The mesh is the first compensation; skew and axis twist corrections can join the same chain.
- The mesh lives in predicted state: a grid with bicubic interpolation and a fade height (full correction at Z = 0, none above the fade height). It stays through re-homing; its Z = 0 is whatever homing or the probe defined. It changes only through commands (load and clear a mesh, and probing).
- A `ZProbe` entity holds the probe's pin and its XY offset from the nozzle.
- Probing is a new conditional `PROBE` message, separate from homing (homing sets a position, probing measures one): a barrier (`IsResultPredictable` false), with debounce like endstops, that stops at once when the probe triggers and reports each stepper's position at the trigger with sub-microstep precision in `COMMAND_RESULT`. The host turns that into Z with forward kinematics and the inverse compensation.
- Mesh leveling is a macro of many commands: travel moves and one `PROBE` per grid point, then a command that builds the mesh into predicted state.

## Phase stepping
- An output mode per stepper, set when the stepper is configured: step/dir, or direct phase through the driver (for example TMC `XDIRECT`). Phase stepping adds a `Hal` function such as `hal::set_phase(stepper, electrical_angle, current)`; the step generation in `motion.hpp` stays the step/dir path.
- Each motor's correction table is measured on the host from the sensor stream (an accelerometer or encoder while the motor runs at constant speed), stored on the stepper's driver configuration in predicted state with a setup command and sent with the stepper's configuration. The board only looks values up.
- The RP2040 port needs TMC driver communication over SPI or UART first.

## Sensor stream
- One generic, sequenced board-to-host `SENSOR_DATA` message: a stream id, a start tick on the board's clock, packed samples at a fixed rate, and a count of samples dropped when the board's buffer overflowed. Immediate commands start and stop streams; the I/O thread buffers each stream and hands it to calibration code.
- Samples carry board-clock timestamps, so latency to the host doesn't reduce their accuracy; a run with dropped samples is rejected.
- Used by input shaping calibration (accelerometer at 1 to 3 kHz), pressure advance calibration (force sensor) and phase stepping correction tables. Reserved now; built when the first sensor arrives.

# Questions and Answers

## Where the features run
**Q: Do these run on the board or the host?** Mesh leveling, pressure advance and input shaping on the host: shaping and pressure advance need the planned future of the motion and mesh leveling needs the kinematics, which the host owns; doing them on the board would put kinematics and filtering in C++ with fixed-size buffers. Phase stepping is how a curve becomes coil current, which is the board's job.

**Q: If mesh leveling is a command, are the results sent back to the host?** Yes. The probe reports stepper positions in `COMMAND_RESULT`; the host does all the math and keeps the mesh in predicted state.

**Q: Same for pressure advance?** Only automatic calibration measures anything, and it ends with a setting. More often K is tuned by printing an object with a different K per layer and picking the best, so K is known when commands are planned.

**Q: Are extruder moves solved like any other axis?** They were: E was a plain axis. Now extruders are their own entity, out of the speed hypotenuse and the junction angle, not shaped, and changed by pressure advance.

## Junctions
**Q: Why does `MoveEncoder.Sample` force velocities to zero?** Because the solver does too: junction blending was never built, so every move starts and ends at rest; the encoder's lines guard against floating error causing `RAN_DRY`. So the decision was how blending should work, not whether to drop a simplification.

**Q: Per-actuator velocity jumps, a smooth path, or jumps on the wire?** Jumps in the solver, smoothed on the host (as in Klipper). Rounding corners would leave the commanded path, and jumps on the wire would push the problem into the board's step timing. Input shaping smooths the jumps, and then the curve fitter fits the smoothed trajectory.

## Commands and curves
**Q: Should each command own a window of curves, including tails of earlier commands?** No. The curves don't correspond one to one to the requested moves, so the motion is tracked as its own stream of slices and commands are points in time on it. That removes the tails from command windows, lets one segment span many short G-code lines, and makes position tracking per slice.

**Q: What are slices called?** [[TrajectorySlice]]. "Chunk" was vague, and segment, frame, packet, message, entry, part, window and span already mean something in the code (span collides with `ReadOnlySpan`). "Block" suggests the per-G-code planner blocks of Marlin and Klipper, the model this replaces.

**Q: How do non-motion commands fit in the stream?** Slices are cut at their times rather than giving the board a second queue: they are rare in print streams, and one queue keeps ordering simple.

**Q: Should boards share cut times?** Yes, so cancels, deadlines and `PathInterrupted` compare boards at one boundary, at a small cost in packing.

## Input shaping
**Q: In which space?** Per actuator, after inverse kinematics. On a Cartesian machine that equals shaping the axes; on SCARA and CoreXY it shapes the motors that ring.

**Q: What about stops?** The board's stop tail stays unshaped; planning stop tails on the host would bring back the round trip the board-side tail avoids. A warning catches a stop tail shorter than 1/f.
