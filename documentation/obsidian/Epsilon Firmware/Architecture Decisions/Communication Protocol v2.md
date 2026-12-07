Decided 2026-12-05 and 2026-12-06 in a design interview ("grilling" session) about the [[Communication Protocol]]. The resulting specification is [[Communication Protocol]]; the protocol the code implements today is [[Communication Protocol v1]]. The work is split into stages in [[To Do]].

Diagrams (editable in draw.io):
- `documentation/drawio/Communication Architecture.drawio`: layers, data at each stage, threads, host and board.
- `documentation/drawio/Communication Recovery Flow.drawio`: one machine with two boards, each driving one stepper: connecting, streaming, losing a board mid-stream, recovering before and after its buffer runs out.

# Summary
**Original questions:** should data be compressed or run-length encoded? How can the host know what a board received after a lost packet, and resend? Should step timings have their own format? Which libraries would help? What should be copied from Klipper? What about the open communication items in [[To Do]] (`CANCEL_FROM`, fault codes)?

**Problems found in v1:**
- Frames are only `[length][sequence][code][payload]`, with no delimiter and no checksum. One lost or corrupted byte makes `SerialCommunicator.Read` misread every length after it, permanently.
- Nothing detects or recovers a lost packet; a loss either goes unnoticed or faults the machine.
- One 1-byte sequence number per board limits it to 256 packets in flight, which per-actuator motion data would hit within a fraction of a second.
- Numbers are mostly 8-byte doubles, and timing headers are 9 bytes.
- A board fault arrives without a reason, so fault policies can't apply to it.

**Conclusion:** a layered protocol (byte stream → COBS frames with CRC16 → a reliable link → packed messages → one shared schema), cubic curve segments per actuator instead of step lists, the RP2040 as the first board, and a recovery design that keeps positions whenever possible.

# Decisions

## Framing: COBS + CRC16 + `0x00` delimiter
- **Chosen** because resynchronizing after corruption is guaranteed (the delimiter never appears inside a frame), there's no length field to corrupt, and overhead is a fixed 4 bytes per frame of at most 64 bytes.
- **Rejected:** a Klipper-style length + header CRC + payload CRC + sync byte. It needs a second CRC to protect the length, and its sync byte can appear in the payload. DMA on STM32 and USB delivery don't favour either design, because frame boundaries are found in software either way.
- **Rejected:** keeping v1's format and trusting USB's own CRC, because bytes are still lost to overruns, reconnects and buffer flushes, and UART and CAN don't have it.
- Frames are at most 64 bytes, so one fits a USB full-speed packet and a resend after a loss is cheap. Every transport is treated as a byte stream so USB, UART and CAN behave the same.

## Link: go-back-N with cumulative acks, in both directions
- **Chosen** because the cumulative ack *is* the answer to "what did the board receive", and commands never see a lost packet.
- Immediate frames are acted on as soon as they arrive, even out of order, and remembered so a resend is never applied twice. Otherwise an `EMERGENCY_STOP` would wait behind a lost frame.
- **Rejected:** no retransmission (any loss faults the machine).
- **Rejected:** recovery at the command level using the last finished sequence. It can't tell "received" from "lost", notices losses late, and a gap in the middle of the buffer would make the board skip a move unless it checks continuity, at which point it's just "fault on loss".
- The board → host direction is reliable too, because a lost `COMMAND_RESULT` or `FAULT_REPORT` would leave the host waiting for a watchdog.

## No compression or run-length encoding
- Packets are small and mostly numbers, so a general-purpose compressor has almost nothing to work with, and RLE only helps with long runs of identical bytes. Both would make the traffic harder to debug.
- About 95% of the traffic will be motion data, so the savings come from its format (curve segments) and from VLQ integers in fixed units instead of 8-byte doubles.

## Message definitions: one handwritten X-macro file, no code generation
- `protocol.def` is included by C++ and parsed by C# at start-up. Both sides hash its text, and a mismatch latches `ProtocolMismatch` on that board.
- **Rejected:** generated source code, because it's hard to read before it's generated.
- **Rejected:** JSON or YAML, which the MCU can't read without a generator or a parser in firmware (an MCU has no file system).
- **Rejected:** protobuf / nanopb, whose tags add overhead to every message and which help with neither framing nor resending.
- **Rejected:** Klipper's data dictionary sent by the MCU at connect. A hash of a shared file gives the same safety more simply.
- **Rejected:** filling packets from command properties by reflection, because renaming a property would silently break the protocol at runtime. Commands pass their values explicitly; the encoder checks them against the schema on every call, and a unit test encodes every command.

## Commands carry no sequence number
- The link delivers in order without gaps, so the board numbers queued commands itself. Completions and `CANCEL_FROM` use a 16-bit count that the host extends.
- At 1,000 segments per second this saves about 1 KB/s each way, compared with 1 byte per command and per `COMMAND_COMPLETE`, and removes the 256-in-flight limit.

## Several messages per frame; one cumulative `PROGRESS` message
- Small curve segments share the frame overhead, as in Klipper's blocks.
- `PROGRESS` (last finished command, total bytes freed) replaces per-command `COMMAND_COMPLETE` and `BUFFER_BYTES_FREED`. It cuts return traffic by about 100× once moves are many segments, and a lost report heals itself. This reverses v1's rule that completion and buffer space are separate messages.

## Motion: per-actuator cubic Hermite segments; the board makes the steps
- Kinematics stay in C#. New kinematic systems never need C++, which keeps the firmware easy to contribute to.
- Babystepping becomes an offset added to the evaluated position, and k scales curve time.
- **Servos are the deciding case:** an ODrive or other servo wants position plus velocity and torque feedforward, which a curve gives exactly and a list of step times doesn't.
- Hermite form (end position as an exact integer, end velocity) needs only 2 numbers per actuator per segment, keeps velocity continuous by construction, and prevents drift.
- **Rejected:** Klipper's exact step lists (`queue_step` interval, count, add). The MCU is simpler, but it uses far more bandwidth, babystepping means mixing extra steps into a list, and servos get no feedforward.
- **Rejected:** Cartesian moves with kinematics on the MCU (Marlin, RepRapFirmware), because every kinematic system would need C++.
- With the RP2040's PIO, step times are calculated exactly from the curves into ring buffers that PIO drains with DMA. This replaced an earlier plan to sample the curves at a fixed 50 kHz, which would have added up to 10 µs of jitter.

## Losing a board mid-stream
- `CANCEL_FROM` replaces `IoManager.FaultPartlySentCommand`. It isn't sent until about 50 ms before the first missing command is due, so a short USB drop never stops the machine.
- When a board runs out of commands mid-motion, it stops at once below a per-actuator **instant-stop speed**, and otherwise runs a **stop tail**: every actuator ramps to zero over one machine-wide T_stop, so all boards slow in proportion without talking to each other. The aim is that the hardware never sees a sudden stop. The overshoot along the current direction is acceptable because normal motion keeps its distance from the travel limits.
- The instant-stop speed is a new setting, not `SquareCornerSpeed`: square corner speed is about print quality, while the instant-stop speed is the hardware limit for not losing steps.
- **Boards may finish different commands.** No protocol can be sure where a silent board stopped, because its acks may have been lost (the Two Generals problem). Each board reports what it finished, so positions are kept and the host latches a fault for the user to check the machine, instead of unhoming.
- Resuming replans from the last command every board finished, instead of resending the cancelled commands.
- The host resets every board on its first contact after starting. A configuration hash was rejected, because the only realistic way for a board's configuration to change without its restart id changing is the host restarting, and this rule covers it.

## Fault codes and pin changes
- `FAULT_REPORT` carries a fault code, entity and tick. `BoardRunState` stays a small state machine (what the board is doing), while `FAULT_REPORT` says why, and a board can report several faults at once. Fault codes get fixed numbers in `protocol.def`, because [[FaultType]]'s implicit enum values would change if it were reordered.
- Pin changes are reported only after `WATCH_PIN`. Endstops used by `MOVE_INTO_ENDSTOPS` stay board-local.

## The board reports its hardware
- Anything the board knows before a host connects (clock, buffers, pins and their capabilities, unique id) is reported in `IDENTIFY`, never configured by the host, so the firmware is the single source of truth for hardware facts.
- Pins are referred to by name in setup commands and scripts.

## Host code: data at each stage, static steps, one link class
- `BoardIo` holds each stage's data so every queue is visible in the debugger.
- The stateless steps are static classes:
  - `Framing` (COBS + CRC16 together, because nothing else needs a CRC on its own);
  - `Packing`;
  - `CommunicationSchema`, which holds the private schema data. It is loaded once by the engine and returns a `Result` rather than throwing from a static constructor. One schema serves every board.
- **Rejected:** a design built mainly from classes that do the work (`BoardConnection` owning a codec, link and packer), because it hides the data flow.
- **Rejected:** pure stage data with every step free to change any field, because the sequence, ack and resend fields could drift apart. `IoManager`, already 1,769 lines, would also keep growing.
- **`LinkWindow` stays separate from the communicators:**
  - only numbers (timeout, window size) depend on the transport;
  - communicators have their own receive thread, which would break the single-writer rule;
  - inside the communicators, `FakeBoard` would replace the host's link and no test would run it;
  - unacked frames must survive the serial port being reopened.

## Host in C#, firmware in C++, tests across both
- **Rejected:** writing the protocol once in C++ and using it from C# as a DLL in production:
  - the shared part is only about 400 lines;
  - a native DLL would have to be built and shipped for each host OS and CPU (hosts are often Raspberry Pis);
  - converting values between C# commands and messages has to be C# anyway;
  - the host would inherit the MCU's limits;
  - debugging across the boundary is poor;
  - a bug in shared code is made identically on both ends, so tests can't see it.
- Instead `FakeBoard` loads the **real C++ core as a desktop DLL** in tests, so every engine test is the C# host talking to the actual firmware logic.

## Firmware: RP2040 first, CMake and a thin `Hal`
- **RP2040 first** (BTT SKR Pico), with more boards added for more I/O:
  - PIO with DMA produces step pulses without per-step interrupts;
  - the Pico SDK is CMake;
  - flashing is a `.uf2` drag-and-drop;
  - the two cores split motion (core 1) from everything else (core 0) with no RTOS.
  - The RP2350 keeps the same model and is the natural next target. Single-core STM32 boards stay in mind but come later.
- **CMake with a link-time `Hal` interface,** one port folder per MCU family plus a desktop port. Every vendor SDK (Pico SDK, STM32Cube, ESP-IDF) already uses CMake, and the desktop DLL is one more preset. A link-time `Hal` costs nothing in the timing-critical code.
- **Rejected:** STM32CubeMX as the build system (STM32 only).
- **Rejected:** PlatformIO (fiddly on newer chips).
- **Rejected:** Zephyr (steepest learning curve for contributors, and an RTOS layer between the code and the step timing).
- The core is C++20 with no heap after setup, no exceptions or RTTI, fixed-size buffers and fixed-point maths (the RP2040 has no FPU). Motion is one `motion_service()` function that the `Hal` runs on core 1 or in a low-priority interrupt on single-core boards.
- **One repository:** `src_host` and `src_mcu`, because the two sides are so interconnected. The MCU side is developed in parallel, so the host never decides something the MCU can't do.
- `protocol.def` lives in `src_mcu` and is embedded in `EpsilonCore` from that path, so there is only one copy.

# Not covered
These are board features rather than protocol, and need their own session: TMC2209 configuration over UART, whether heater PID and thermistor conversion run on the board, step buffer sizes and lead time, and a temperature/sensor report message for [[MachineStateMeasured]].
