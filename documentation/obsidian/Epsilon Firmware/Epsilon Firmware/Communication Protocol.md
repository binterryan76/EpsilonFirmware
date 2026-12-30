This page specifies protocol v2: how the host ([[EpsilonEngine]]) and the microcontroller boards talk to each other. The reasons behind each choice, and the alternatives that were rejected, are in [[Communication Protocol v2]].

> **Status:** stages 1 to 4 are built: the schema, framing, link, packing, `PROGRESS`, `IDENTIFY`, `CANCEL_FROM`, `FAULT_REPORT`, pin watching, `HEATERS_OFF`, `MOTORS_DISABLE` and the board-side hold run on both sides. The RP2040 port is built and waits for its first hardware test. Stage 5 (motion) is under way: the host fits curve segments and sends them in `MOVE`, boards set up steppers with `CONFIG_STEPPER` and make exact steps from the curves (the RP2040 times them with PIO), on the virtual clock, with babysteps, and stop mid-move at once or with the stop tail, keeping positions. The motion milestone on an SKR Pico (Lil Bin, `sample_data/LilBinSkrPico.cs`) and the rest of recovery (reading each board's last finished command, replanning from it) follow (see [[To Do]]); update this page as each stage settles the details marked *to be decided*. Protocol v1 is gone; the parts of it that still apply are on this page.

The board firmware (C++, in `src_mcu`) and the host (C#, in `src_host`) implement the same layers. Both read the same message definitions from one file, `protocol.def`.

Diagrams (editable in draw.io):
- `documentation/drawio/Communication Architecture.drawio`: the layers, the data at each stage and which thread owns it, on the host and on the board.
- `documentation/drawio/Communication Recovery Flow.drawio`: connecting, streaming, losing a board mid-stream and recovering, for a machine with two boards.

# Layers

```mermaid
flowchart LR
    Cmd["Commands (QueuedCommand)"] -- "CommunicationSchema.Encode" --> Msg["Messages"]
    Msg -- "Packing.AddCommand" --> Frm["Frames ≤ 64 B"]
    Frm -- "LinkWindow: sequence, ack, resend" --> Lnk["Sequenced frames"]
    Lnk -- "Framing.Encode: COBS + CRC16" --> Bytes["Bytes"]
    Bytes -- "ICommunicator: USB, UART, later CAN" --> Board["Board"]
```

| Layer | Host (C#) | Job |
|---|---|---|
| Transport | `ICommunicator` (`SerialCommunicator`, `FakeBoard`) | A byte stream. Also reports the transport's `ResendTimeout` and `WindowFrames`. Nothing else differs between transports. |
| Framing | `Framing` (static) | COBS encoding, CRC16, `0x00` delimiter. Drops corrupted frames. |
| Link | `LinkWindow` (one per board) | Sequence numbers, cumulative acks, go-back-N resends, out-of-order immediates. |
| Packing | `Packing` (static) | Packs messages into frames of at most 64 bytes and splits commands that don't fit. |
| Messages | `CommunicationSchema` (static) | Turns values into message bytes and back, using `protocol.def`. |

On the host, each board's link and bookkeeping live in a per-board `BoardIo`, which also holds the stage functions: `SendQueued` and `SendImmediate` hand messages to the link, `Transmit` sends what the link has due (framed, in one `ICommunicator.Send`), and `Receive` runs a checked frame through the link and decodes its message. `LinkWindow` keeps its sequence, ack and resend fields private because they must always agree. `IoManager` only calls the steps in order. Received bytes are split into frames and checked by a `FrameSplitter` on the communicator's receive thread, which posts each frame (or the fact that one was corrupted) to the `IoManager`'s inbox; everything else runs on the `IoManager` thread. On the board, `epsilon::link::Link` (`link.hpp`) is the same link, and `epsilon::Firmware` (`firmware.hpp`) splits frames, runs the link and handles the messages.

# Framing
Every transport is treated as a byte stream, so USB CDC, UART and CAN (with frames packed into a stream) use the same framing.

A frame before encoding:

| Bytes | Meaning |
|---|---|
| 1 | Link sequence number of this frame |
| 1 | Ack: the next sequence number this side expects from the other side |
| 1 | Flags (see [[#Link]]): `0x01` immediate, `0x02` NAK, `0x04` RESYNC, `0x08` RESYNC_ACK, `0x10` unsequenced |
| n | The payload: one or more entries (see [[#Packing]]). Empty for an ack-only frame |
| 2 | CRC-16/CCITT-FALSE over all of the above, little endian |

The frame is then COBS-encoded and followed by a single `0x00`. CRC-16/CCITT-FALSE is polynomial `0x1021`, initial value `0xFFFF`, no reflection, no final XOR (the check value of `123456789` is `0x29B1`). `Framing` (C#) and `epsilon::framing` (C++) do the CRC, COBS and delimiter; the 3 header bytes belong to the link (stage 2), so they treat everything before the CRC as content (at most 60 bytes). COBS guarantees `0x00` never appears inside a frame, so after any corruption the receiver resynchronizes at the next `0x00`. A frame whose CRC fails is dropped.

The encoded frame, delimiter included, is at most **64 bytes**, so it fits one USB full-speed packet and a resend after a loss is cheap. With at most 64 bytes, COBS adds exactly one byte, so the overhead per frame is 4 bytes (COBS, CRC, delimiter) plus the 3-byte header.

# Link
Both directions use the same link layer: `LinkWindow` on the host and `epsilon::link::Link` on the board follow the same rules, and the host's tests run them against each other (`LinkWindowTests`, and the engine tests over a lossy wire with the real firmware).

- **Sequence numbers.** Each side numbers the frames it sends that have a payload (1 byte, wrapping). The window (frames sent but not yet acked) is at most `WindowFrames` (the host's comes from `ICommunicator`, 32 by default; the board's is 64), and never more than 128.
- **Acks.** Every frame carries the next sequence number its sender expects, so acks normally ride along on other traffic. A side with nothing else to send sends an **ack-only frame** (no payload; never numbered or acked) after about 1 ms.
- **Go-back-N.** A receiver acts on the frame it expects next. When it sees a gap or a bad CRC it sets the NAK flag (once per gap), and the sender resends every unacked frame from the ack onward. The sender also resends everything when nothing has been acked for `ResendTimeout` (50 ms by default on both sides). Frames are kept until acked, so the host always knows exactly what the board has. An ack is only accepted if it covers frames that were really sent (the sender remembers the highest it sent, so acks arriving after a resend rewound are still accepted).
- **Backpressure.** A receiver may refuse the frame it expects (the board does when its command buffer is full); it isn't acked, so the sender resends it later. The host also tracks the board's buffer and normally never sends more than fits.
- **Immediate frames** (`0x01`) are acted on as soon as they arrive, even ahead of missing frames (up to 127 ahead), so an `EMERGENCY_STOP` or `PAUSE` never waits behind a lost frame. The receiver remembers the sequence numbers it applied ahead, skips them when the gap fills, and never applies them twice (a doubled `BABYSTEP` would move the machine). Queued frames ahead of a gap are dropped and arrive again with the resend. Immediate and queued messages are never mixed in one frame. The host keeps 4 slots of its window free for immediates, and holds immediates that don't fit until the window has room.
- **Queued frames overtaken by an immediate.** When a `PAUSE`, `EMERGENCY_STOP`, `CLEAR_FAULTS` or `RESET` is applied ahead of missing frames, the board discards its buffer at once, and also drops every queued frame numbered before it when those arrive. They still count toward the command numbers (see [[#Queued commands]]). Queued frames that arrive while the board is paused, stopped or faulted are dropped the same way.
- **Unsequenced frames** (`0x10`) are delivered at once, need no session and are never acked or numbered; their ack field is ignored. Only the emergency stop uses them: `EpsilonEngine.SendImmediateAsync` sends one straight from the caller's thread, and the I/O thread then sends the same `EMERGENCY_STOP` through the link so it is sure to arrive.
- **Sessions.** The link numbers frames only within a session, which both sides start together with a `RESYNC` handshake. See [[#Sessions]].
- **Giving up.** The host declares a board lost after `Constants.LINK_MAX_RESENDS_WITHOUT_REPLY` = **20** resends with nothing at all received from it, about 1 s at the default timeout: long enough to ride out noise or a busy USB bus, short enough that a pulled cable stops the machine quickly. Any frame received resets the count. Silence while nothing is outstanding is caught by the heartbeat instead (clock sync, 5 s). The count only starts once the board has answered a clock sync request. A board that fails to send to the host doesn't give up; it keeps resending.

Transport-specific numbers come from `ICommunicator`: a round trip is about 1 ms on USB, a 64-byte frame takes about 2.6 ms on a 250 kbaud UART (`SerialCommunicator.ResendTimeout` allows four frames and 10 ms, at least 20 ms), and a TCP link would make resends unnecessary but harmless.

## Sessions
A session is the two ends of a link agreeing on where their frame numbering starts.

**Why.** Each side numbers its frames with a 1-byte counter that wraps, and acks say which number is expected next, which only works if both sides started counting at the same moment. Without sessions:
- a board that reboots mid-stream expects frame 0 while the host keeps sending frame 37, so go-back-N drops everything forever, or, if the numbers happen to line up, the board accepts the middle of a stream it doesn't have the start of;
- a host that restarts while the board keeps running meets a board expecting to continue a stream the new host knows nothing about;
- command numbers, which the board counts from the queued frames it receives (see [[#Queued commands]]), wouldn't match the host's count.

**Handshake.** Two flags, each with a 32-bit session id (little endian) as the payload:
1. The side that starts a session picks an id, forgets its unacked frames, resets its numbering to 0 and sends `RESYNC` (`0x04`). It repeats this every `ResendTimeout` until it is answered.
2. A receiver whose session id differs adopts the new session: it forgets everything (unacked frames, immediates applied ahead, numbering) and starts at 0.
3. The receiver always answers `RESYNC_ACK` (`0x08`) with the same id, even when the id already matches. A lost `RESYNC_ACK` is therefore harmless: the starter sends `RESYNC` again and gets a new answer, and nothing changes.

Until a session exists, a side doesn't number or send queued or immediate frames; they wait. Unsequenced frames (`0x10`) need no session, so the emergency stop's fast path works even while a session is being set up.

**Who starts one.**
- The **host** starts a session with a random id when a board is added (`BoardIo`'s constructor). The id is random so that a restarted host never reuses the id of a session the board still holds, and the board always starts over.
- The **board** starts with no session after power-up and normally adopts the host's when its `RESYNC` arrives. If a numbered frame arrives while the board has no session, the host must still be talking in a session from before the board restarted, so the board starts a session itself, with its restart id as the session id.

**Restart detection.** A board only starts a session after it has restarted. When the host receives a `RESYNC` it didn't start, `BoardIo.Receive` reports `SessionReset`, and the host:
- sets its count of queued frames sent back to 0 and forgets the board's in-flight commands and buffer accounting, because the board's buffer is gone;
- treats the board as lost and then reconnected (`IoManager.BoardRestarted`): the machine faults with `CommunicationFailed` and is rebuilt with its initialization routine (see [[#Recovery]]).

The restart id in `CLOCK_SYNC_RESPONSE` still catches a reboot on its own. The session catches it at the link level, before any message from the new boot is misread as part of the old stream.

**Limits.**
- A restarted board is noticed when the host next sends a numbered frame: almost at once while streaming, at the next clock sync heartbeat when the machine is idle.
- If the board reboots before the host's first `RESYNC` reaches it, it simply adopts the host's session. That is correct, because nothing numbered had been sent yet, so the board lost nothing the host relies on. (Setup commands send nothing to the board, so tests that restart a board wait until the link is up first.)

# Packing
A frame's payload is one or more **entries**, so small messages share a frame and a long queued command can span several. Each entry is a header byte followed by a part:

| Bits of the header | Meaning |
|---|---|
| 0-5 | The part's length, 1 to 63 bytes (never past the end of the payload) |
| 6 | Reserved, always 0 |
| 7 | More parts of the same queued command follow, in this frame or the next ones |

- An immediate message, and every message from the board, is one whole part, so it can be at most 56 bytes (`Packing.MAX_MESSAGE_LENGTH`). Immediate and queued entries are never mixed in one frame.
- A queued command (its timing and message) goes whole into the frame being filled if it fits, otherwise whole into a new frame if it fits one, otherwise it is split: it fills the rest of the current frame and continues in new frames. A queued command can be at most 256 bytes (`Packing.MAX_COMMAND_LENGTH`), so a queued message at most 245.
- The board collects the parts of a split command and only buffers it once the last part arrives, so it never runs half a command. The host queues all of a command's frames on the link at once (it checks the link has room for them first), so a command never stops halfway on the host's side either.
- The length headers let the board count and skip the commands in a frame it drops without decoding them.
- The host packs queued commands into `BoardIo`'s open frame; full frames go to the link at once and the open one goes with the next `Transmit` or immediate, so packing adds no delay. The board packs its replies the same way (`epsilon::packing::Packer`). Packing is `Packing` (C#) and `epsilon::packing` (C++); `PackingTests` checks the real firmware reassembles a split command.

# Messages and the schema
Every message is defined once in `src_mcu/protocol.def`, a handwritten X-macro file. C++ `#include`s it; the host embeds the same file as a resource and parses it once at engine start-up with `CommunicationSchema.Load()`, which returns a `Result` (the engine refuses to start on failure). All boards use the same schema. Arguments are positional plain tokens, and the file has no `#if` and no nested macros, so the host can read it without a preprocessor. For example:

```
MESSAGE(WAIT_FOR_TEMP, 21, QUEUED)
    FIELD(thermometer_pin, U8, 1, NONE)
    FIELD(min_temp, VLQ, 1000, KELVIN)   // sent in millikelvin
    FIELD(max_temp, VLQ, 1000, KELVIN)
    FIELD(timeout, VLQ, 1000, SECOND)    // sent in milliseconds
END
```

- A message is its code (1 byte) followed by its fields. There is **no length prefix**: the schema says where each message ends.
- Commands pass their values to `CommunicationSchema.Encode` explicitly, in schema order. The encoder checks the count, types and ranges, and returns an error `Result` on a mismatch. A unit test encodes every command, so a mismatch between C# and the schema fails the tests before it reaches hardware.
- The same schema drives a packet decoder for logs, which prints every message by name and field.

## The protocol.def format
One macro per line; `//` comments and blank lines are ignored.

| Macro | Meaning |
|---|---|
| `MESSAGE(name, code, kind)` … `END` | A message. `code` is 1–255 and unique; `kind` is `QUEUED` (1–127), `IMMEDIATE` (128–191) or `FROM_BOARD` (240–255). |
| `RESULT(command)` … `END` | The data a queued command's `COMMAND_RESULT` carries. Must follow the command's `MESSAGE`. |
| `FIELD(name, type, scale, unit)` | One value. On the wire it is the value in SI units (kelvin, seconds, metres or radians) times `scale`, rounded to the nearest integer for integer types. |
| `REPEAT(name, max)` … `END_REPEAT` | A VLQ entry count (at most `max`), then each entry's fields. Not nested. |
| `ENUM(name)`, `VALUE(name, number)`, `END_ENUM` | Named numbers. A field whose unit is an enum's name only takes that enum's values. |

Types: `U8`, `U16`, `U32`, `U64` (little endian), `VLQ` (unsigned LEB128: 7 bits per byte, least significant first, top bit set on every byte but the last), `SVLQ` (zigzag, then VLQ: 0, −1, 1, −2 → 0, 1, 2, 3), `F32` (IEEE 754, little endian), `BOOL` (one byte, 0 or 1), `TEXT` (VLQ length, then UTF-8) and `BYTES` (VLQ length, then bytes).

Units: `NONE`, `TICKS` (board clock ticks), `KELVIN`, `KELVIN_DELTA`, `SECOND`, `ACTUATOR_DISTANCE` and `ACTUATOR_SPEED` (metres or radians, per second, depending on the actuator, until actuator units arrive with curve segments), or an enum's name. `BOOL`, `TEXT`, `BYTES` and enum fields have scale 1.

A message has at most 64 values, counting each REPEAT's count and every field of every entry at its maximum, so C++ decodes into a fixed array.

The **schema hash** is the first 4 bytes, read big endian, of the SHA-256 of `protocol.def` with every `\r` removed (so CRLF and LF checkouts agree). CMake computes it for the firmware (`EPSILON_SCHEMA_HASH`) and `CommunicationSchema` computes it on load; a test checks they match.

`CommunicationSchema.Describe` is the log decoder: it prints every message in a byte array by name and field, in the fields' units, such as `WAIT_FOR_TEMP(thermometer_pin=3, min_temp=473.15 K, max_temp=483.15 K, timeout=60 s)`.

## Numbers
- Motion and timing values are **VLQ integers** (Klipper style: small values take 1 or 2 bytes) in fixed units: board clock ticks, actuator units (microsteps for steppers, encoder counts for servos), millikelvin.
- **float32** is used only where a ratio is natural: k, PWM duty, PID values.
- All multi-byte fixed-width numbers are little endian.

## Queued commands
- Stored in the board's command buffer and run in order.
- They carry **no command number**. The link delivers them in order without gaps, so the board numbers them itself: the nth queued command it receives in a session is number n (from 0), counted when its last part arrives, including commands it drops (see [[#Link]]). A frame it refuses for lack of space numbers its commands when it is accepted. `PROGRESS`, `COMMAND_RESULT`, `STATUS_REPORT` and later `CANCEL_FROM` use a **16-bit running count**, which the host extends to 64 bits from its own count of queued commands sent (there are never 32,768 unfinished commands). A new link session starts both counts at 0 again.
- Each starts with its timing: a mode byte, then the ticks. Mode 0 (`AfterPrevious`): a VLQ delay after the previous queued command finished. Mode 1 (`AtClock`): start when the board's virtual clock reaches a tick (at once if it has passed), sent as an **SVLQ delta from the previous `AtClock` command's tick** in the same session (from 0 at its start), so it is usually 2 to 4 bytes. The board follows the timing of every command, even one it drops, so both sides always agree on the reference.
- The host only sends a queued command if it believes the board's buffer has room, which it can only know once the board is identified: the size comes from `IDENTIFY_RESPONSE`. Each command takes its length (timing and message, without packing headers). The board refuses a frame whose commands don't all fit (see [[#Link]]).
- Buffer space is counted from the start of the session on both sides: the host adds up the bytes it sends, and `PROGRESS` reports the bytes that left the board's buffer (finished, discarded or dropped). So the host never resets its count when it discards commands; space frees up when the board says so.
- When a conditional command finishes, the board sends `COMMAND_RESULT` at once. Other completions are only reported by the next `PROGRESS`, which comes after any `COMMAND_RESULT` it covers. Everything the board sends is in order, and the board sends a pending `PROGRESS` before a `STATUS_REPORT`, so a status never overtakes a completion.

What each queued command does (fields and units are in `protocol.def`):

| Name | Board behaviour |
|---|---|
| `MOVE` | Move the listed steppers along their curves for the duration (see [[#Curve segments]]). The board refuses (`ERROR` `INVALID_MESSAGE`, then `Faulted`) a `MOVE` whose steppers aren't set up or whose segments don't add up to the duration. A driver disabled by `MOTORS_DISABLE` is enabled again by the next `MOVE` that uses it. It finishes at the end of its duration once every one of its steps has been made. |
| `CONFIG_STEPPER` | Set up one of the board's steppers (0 to 7): its step, direction and enable pins and their polarity, its instant-stop speed, and its babystep speed and acceleration (in substeps per second, and per second squared). The driver is enabled at once and the stepper's counts start at 0. Takes no time. Sent when a stepper with a driver is added. |
| `CONFIG_TMC_UART` | Tie a board stepper to a TMC2209 on a half-duplex UART: TX pin (through a resistor) and RX pin, both on the drivers' shared PDN_UART line, so the board reads back every byte it sends; the driver's address (0 to 3) and the baud rate. Opens the UART; pins the board can't use as one make the message invalid. Takes no time, and survives `CONFIG_STEPPER`. Sent before `CONFIG_STEPPER` when a stepper whose `StepperDriver` has a `Tmc2209` is added. |
| `TMC_WRITE` | Write a register (address 0 to 127, 32-bit value) of a stepper's TMC2209. The board reads the driver's write counter (`IFCNT`) before and after the write and expects it 1 higher; it tries 3 times, then sends `FAULT_REPORT` with `DRIVER_UNREACHABLE` (a TMC2209 doesn't answer without motor power). Its entity is the board stepper and its detail the register (bits 0 to 7) and why each attempt failed, 16 bits per attempt from bits 8, 24 and 40: the phase (bits 0 and 1: reading `IFCNT` before, writing, reading `IFCNT` after), the failure (bits 2 and 3: timeout, echo mismatch, bad reply, `IFCNT` not 1 higher), the bytes received (bits 4 to 8) and, in bits 9 to 15, the first differing echo byte, the reply's problem (sync, address, register, CRC) or how much `IFCNT` rose. The host spells it out (`Tmc2209.DescribeWriteFailure`). Takes a few milliseconds, so it needs the steppers at rest, like `BLINK_PIN`. The host computes every value (`Tmc2209.Registers`); the board only moves them. |
| `CONFIG_STOP_TAIL` | Set the stop tail T_stop (µs) for every stepper on the board (see [[#Stopping mid-move]]). Takes no time. Sent to every board with steppers whenever a stepper is added, with the machine's longest (maximum speed ÷ `StopTailDeceleration`). Until it arrives, every stop is instant. |
| `MOVE_INTO_ENDSTOPS` (conditional) | Each entry names an endstop pin, whether it is inverted, its debounce time, a board stepper (255: none, only wait for the endstop) and a signed speed and an acceleration in substeps. The stepper speeds up from rest and runs at that speed until its endstop triggers, then stops at once (steps not yet handed to the port are dropped). An endstop only counts as triggered once it has read triggered for its debounce time without a break, so noise doesn't stop homing and one already triggered stops its stepper after that long. Finishes once every endstop has triggered, or fails with `TimedOut`, stopping every stepper still moving. The result lists each endstop pin, whether it triggered, its stepper and how many microsteps the stepper moved, which the host adds to its stepper counts in substeps (`StepperPositions.TrackHoming`). The host sends each actuator's homing speed and maximum acceleration, and warns if the homing speed is above the stepper's instant stop speed. |
| `PROBE` (conditional) | Names the probe pin, whether it is inverted, its debounce time, and each board stepper that moves with a signed speed and an acceleration in substeps. Every listed stepper speeds up from rest and runs at its speed until the probe has read triggered for its debounce time without a break, then every one stops at once. Unlike homing it sets nothing. When the probe starts reading triggered, the board records where each stepper's curve is (`StepGenerator::position_at`, finer than a microstep); a break in the reading records it again the next time. Finishes once the probe has triggered, or fails with `TimedOut`, stopping every stepper. The result says whether the probe triggered and, for each stepper, its position at the trigger in substeps from where it started and how many microsteps it moved before it stopped (`StepperPositions.TrackProbe`). The host (`ProbeCommand`) works out which steppers move, and how fast, from the kinematics, and times out once Z would pass its minimum. |
| `CONFIG_THERMISTOR` | Set up a thermistor on an analog input (a pin with the analog input capability, or the message is invalid): the pull-up resistor (ohms) and the Steinhart-Hart coefficients a, b, c (1/T = a + b ln R + c ln³ R), as F32s. The board samples it every 5 ms (`hal::read_analog`, a fraction of the ADC's reference), averages the samples over each 100 ms control period into a temperature, and reports it in `TEMPERATURES`. Up to 8 per board. Takes no time. Sent by `AddThermometerCommand`. |
| `CONFIG_HEATER` | Set up a temperature controller, by the host's controller id: a heater on a digital output, its thermistor's pin (set up first), the PID gains kp, ki, kd (power 0 to 1 per kelvin, per kelvin second, per kelvin per second), the maximum power, the PWM period (µs), the minimum and maximum temperatures, the maximum target, and the heater check: hysteresis, maximum error (K·s), gain time and heating gain. The heater starts off. Up to 8 per board. Takes no time. Sent by `AddTempControllerCommand`. See [[#Heaters]]. |
| `CONFIG_TEMPERATURE_FAN` | Set up a temperature controlled fan: its digital output, the pin of a thermistor on the same board (set up first), whether it is inverted, the temperature at which it switches on and the hysteresis below it at which it switches off (mK). A fan already on the pin is replaced; a heater's pin, or a thermistor that isn't set up, makes the message invalid. Up to 8 per board. Takes no time. Sent by `AddIoDeviceCommand` for an output with a `TemperatureControl`. See [[#Temperature controlled fans]]. |
| `WAIT_FOR_TEMP` (conditional) | Wait until the thermistor on the pin (set up with `CONFIG_THERMISTOR`, or the message is invalid) reads between the minimum and the maximum, shifted by the offset of a heater on that thermistor while it is on, or fail with `TimedOut`. Later commands wait in the buffer. The result carries the measured temperature. |
| `SET_TARGET_TEMP` | Set the temperature controller's target and turn its heater on. An unknown controller makes the message invalid. Takes no time. |
| `TURN_HEATER_OFF` | Turn the controller's heater off until the next `SET_TARGET_TEMP`. Off is not a target of 0 °C, and temperature offsets don't apply while it is off. Takes no time. |
| `SET_TIME_SCALE` | Start ramping the virtual clock toward k when the command starts (see [[#Virtual clock]]). Takes no time. The host queues it with k = 1 in front of the first move replanned after a speed change. |
| `DWELL` | Wait for the duration (µs, on the virtual clock) with the steppers at rest (G-code's `G4`). The host sends it to every board so they all wait together. |
| `SET_MOTORS_ENABLED` | Enable or disable the board steppers in the mask (bit n: stepper n; steppers not set up are ignored), with the steppers at rest (G-code's `M17`, `M18`, `M84`). Disabling stops their motion at once, as `MOTORS_DISABLE` does; the host unhomes the axes they drive. Takes no time. |
| `QUEUED_SET_PIN_OUTPUT` | `SET_PIN_OUTPUT` when the queue gets there, for any digital output (G-code's `M106` and `M107`): a value of half or more drives the pin high. Takes no time, so it can run between two `MOVE`s. |
| `QUEUED_EMERGENCY_STOP` | `EMERGENCY_STOP` when the queue gets there (G-code's `M112`): the board discards its buffer, turns its heaters and motors off and reports `EmergencyStopped`. The host sends one to every board, scheduled at the same time. A `MOVE` before it doesn't run dry. |
| `MARKER` | Does nothing and takes no time, so it can run between two `MOVE`s. It completes when the board reaches it, which tells the host that everything before it has run: the host's queueable pause, status query, pin watch, babystep and temperature offset (`IQueuedImmediateCommand`) send their immediate command then. |
| `BLINK_PIN` | Drive the pin high for the high time, then low for the low time, blink count times; the pin is left low when it finishes or is discarded. A test command. |

If a conditional command fails (`TimedOut` or `Failed`), the board reports it in `COMMAND_RESULT`, and the host faults the machine and pauses every board.

## Immediate commands
Acted on as soon as they arrive, outside the command buffer, even when it is full. They are never reported by `PROGRESS`.

| Name | Board behaviour |
|---|---|
| `EMERGENCY_STOP` | Stop all motors, turn heaters off, set outputs to their safe states, discard the command buffer, report `EmergencyStopped` and run no queued commands until `CLEAR_FAULTS` or `RESET`. Also sent unsequenced as a fast path (see [[#Link]]). |
| `PAUSE` | Discard the command buffer, the running command included, then send `STATUS_REPORT` with `Paused`. Run no queued commands until `RESUME`. A running `MOVE` stops at once or with its stop tail, keeping positions: the report says `moving` until the steppers are at rest, then the board reports again (see [[#Stopping mid-move]]). |
| `RESUME` | Leave `Paused` and run queued commands again. |
| `CLEAR_FAULTS` | Leave `EmergencyStopped`, `Faulted` or `Paused` with an empty command buffer. |
| `BABYSTEP` | Shift a board stepper by whole microsteps on top of whatever it is running, ramped at its babystep speed and acceleration (see [[#On the board]]). Several babysteps add up. A disabled driver is enabled again. The host sends the change in the actuator's rounded total offset (`BabystepImmediateCommand`), so rounding never builds up. |
| `STATUS_QUERY` | Send `STATUS_REPORT`. |
| `CLOCK_SYNC_REQUEST` | Reply with `CLOCK_SYNC_RESPONSE` at once (see [[#Clock synchronization]]). |
| `SET_TIME_SCALE_NOW` | From the start tick (a real tick on this board's clock; 0 means on arrival), ramp the virtual clock toward k at the ramp rate (see [[#Virtual clock]]). |
| `SET_TEMPERATURE_OFFSET` | Replace the controller's offset and its maximum target. While its heater is on, add the offset to its target and to `WAIT_FOR_TEMP` ranges on its thermistor, clamping the target to the maximum. Built. |
| `SET_PIN_OUTPUT` | Set the output pin now (0 to 1). A queued command that writes the pin later overrides it. *Built with outputs.* |
| `RESET` | Return to the state after power-up: stop motors, turn heaters off, discard the command buffer and all configuration (pin watches included), leave any fault or paused state and clear the communication-timeout flag. The link session and the restart id stay, and so do the temperature controlled fans and the thermistors they read, until the host has set the board up again (see [[#Temperature controlled fans]]). |

New in v2:

| Name | Payload | Board behaviour |
|---|---|---|
| `IDENTIFY` | none | Reply with `IDENTIFY_RESPONSE`, then `PIN_LIST` messages until every pin is listed (as the link has room). Built. |
| `CANCEL_FROM` | first and end command numbers (16-bit) | Discard the commands numbered first to end − 1: those buffered (stopping the active one where it is, if it is one of them) and those still to arrive. The ones before first keep running, and end is the next number the host will send, so later commands run again. Harmless to repeat. Built. |
| `HEATERS_OFF` | none | Turn every heater off. Motors, positions and the command buffer are untouched. Built. |
| `MOTORS_DISABLE` | none | Disable every motor driver. Positions are lost. Heaters and the command buffer are untouched. Built (the board has no motors yet). |
| `WATCH_PIN` | pin id, debounce (µs), edges to report (`NONE` stops watching, `RISING`, `FALLING`, `BOTH`) | Report the pin's level once with `PIN_CHANGED`, then each reported edge once the level has been steady for the debounce time. A newer edge replaces one not sent yet. Up to 16 pins. Built. |

The host sends `HEATERS_OFF` and `MOTORS_DISABLE` only when it shuts down (`EpsilonEngine.Dispose`: `PAUSE`, `HEATERS_OFF`, `MOTORS_DISABLE`, each also unsequenced because the communicators close at once), so the boards are left paused rather than emergency stopped. Scripts can't send them yet, because the host's predicted state would still say the heaters are on. Scripts watch pins with `WatchPinImmediateCommand`; each report raises a `DigitalInputChangedEvent` for triggers and updates `Machine.Measured.DigitalInputs`. Watches are board configuration, so a rebuilt machine's initialization routine must add them again.

## Messages from the board

| Name | Payload |
|---|---|
| `IDENTIFY_RESPONSE` | firmware version (VLQ), schema hash (32-bit), restart id (32-bit, random at power-up), clock frequency (Hz), command buffer bytes, pin count, board name (at most 16 bytes), MCU unique id (at most 8 bytes). Built. *Planned with curve segments:* curve evaluation capability, maximum actuators. |
| `PIN_LIST` | first pin id, then up to 8 pins: name (such as `GPIO5`) and capability flags (`0x01` digital input, `0x02` digital output, `0x04` PWM, `0x08` analog input). A pin's id is its index. As many pins as fit in one entry. Built. |
| `PROGRESS` | any finished (bool), the 16-bit number of the last finished queued command, the tick it finished, and the total command bytes freed this session (32-bit, wrapping). Cumulative, so a skipped report costs nothing. Sent when something changes, at most every 10 ms. Replaced v1's `COMMAND_COMPLETE` and `BUFFER_BYTES_FREED`. Built. |
| `COMMAND_RESULT` | command count, status (`Success`, `TimedOut`, `Failed`), completion tick, command-specific data. Conditional commands only. |
| `FAULT_REPORT` | fault code (the `FAULT` enum in `protocol.def`: `HEATER_RUNAWAY`, `HEATER_UNREACHABLE`, `THERMISTOR_OPEN`, `MOTOR_OVERCURRENT`, `RAN_DRY`, `DRIVER_UNREACHABLE`), entity id (VLQ: a temperature controller, thermometer pin, actuator or board stepper, by code), tick, and a code-specific detail (SVLQ, 0 if none). One per fault, then a `STATUS_REPORT` with `Faulted`; a board can report several. A faulting board turns heaters and motors off and discards its buffer. The host maps codes to [[FaultType]] by name (`FaultReport`, an unknown code becomes `BoardFault`), latches the type and stops the machine; a fault reported while the machine is already stopped is latched too. Heaters raise `HEATER_RUNAWAY`, `HEATER_UNREACHABLE` and `THERMISTOR_OPEN` (see [[#Heaters]]); `MOTOR_OVERCURRENT` is only raised by test hooks so far. Built. |
| `PIN_CHANGED` | pin id, new level, tick at which the level settled. Built. |
| `TEMPERATURES` | each thermistor's pin and temperature (mK, 0 until its first reading), then each temperature controller's id and heater power (0 to 255). Sent every 250 ms while the board has any. The host stores them in `Machine.Measured.Temperatures` and `HeaterPowers` and raises a `TemperaturesMeasuredEvent` (coalesced per board). Built. |
| `STATUS_REPORT` | run state (`Running`, `Paused`, `EmergencyStopped`, `Faulted`), whether any queued command has finished, the number of the last one, and `moving`: a stop tail is still running, and the board reports again once its steppers are at rest. *Why* a board faulted comes from `FAULT_REPORT`. |
| `STEPPER_POSITIONS` | each set-up stepper's microstep count from its curves since `CONFIG_STEPPER` (not counting babysteps). A board with steppers sends it just before every `STATUS_REPORT`. |
| `CLOCK_SYNC_RESPONSE` | the full 64-bit tick count, read as close to sending as possible, the restart id and the communication-timeout flag (see [[#Clock synchronization]]). |
| `DISPLAY_TEXT` | text for the user. |
| `ERROR` | a code from the `BOARD_ERROR` enum in `protocol.def`, and the line number and file name if known. For protocol and firmware errors, not machine faults. |

If a board stops on its own (for example a hardware emergency stop button), it sends `STATUS_REPORT` with `EmergencyStopped` or `Faulted`. The host then stops the machine and forwards the emergency stop to its other boards.

## Versions and identity
When a communicator is added, the host sends `RESET` (first contact: the board may hold commands or faults from an earlier host run) and `IDENTIFY`. Queued commands wait until the board is identified. If the board's schema hash or firmware version (`Constants.FIRMWARE_VERSION`, bumped with `epsilon::FIRMWARE_VERSION` whenever the protocol changes outside `protocol.def`) doesn't match the host's, the machine stops with `FaultType.ProtocolMismatch`: the board stays connected (so `STATUS_QUERY`, `IDENTIFY` and reflashing still work) but every queued command for it is refused until it is reflashed. `IDENTIFY_RESPONSE`'s restart id is checked like `CLOCK_SYNC_RESPONSE`'s, and a board that restarts forgets its identity.

Scripts connect to a board and get its identity with `EpsilonEngine.ConnectBoardAsync(machineId, definition)` (a [[CommunicatorDefinition]] says how to reach it; `IdentifyBoardAsync(machineId, communicatorId)` asks a connected board again), enqueue an `AddCommunicatorDefinitionCommand` with the same definition, and pass the identity to the `Board` of an `AddBoardCommand`. Pins are then added by the board's names for them (`new Pin("GPIO5", "X Endstop", ...)`): `AddPinCommand` looks the name up in the identity when it is planned, fills in the pin's id and checks the pin can do what it is added for. Planning stays pure, because the identity is part of the machine's state. An initialization routine identifies its boards again on every rebuild, which also catches a board that was reflashed.

## What the board knows before a host connects
Anything known before a host connects is reported by the board, never configured by the host:
- **Hardware facts:** clock frequency, buffer sizes, evaluation capability, unique id, and the pin list with each pin's capabilities. Setup commands and scripts refer to pins **by name**; the host turns names into the 1-byte ids used on the wire, and a setup command naming a missing pin or one without the needed capability fails validation before anything is sent.
- **The safe state at boot:** every output off (but saved temperature controlled fans, which run by their thermistors), heaters off, motors disabled.
- **How to reach it:** USB, or UART with a baud rate, compiled in.
- **The board-side hold** (5 minutes): compiled in as a default because it may apply before any host connects.
- **Its saved settings:** the temperature controlled fans and the thermistors they read, which the host set up last and the board saved (see [[#Temperature controlled fans]]). They are the one thing configured by the host that a board keeps across power cycles, so a hotend fan runs from power-up, before any host connects.

Everything else (what each pin is for, steps per mm, thermistor tables, PID values, T_stop, instant-stop speeds) comes from the host at setup.

# Motion
## Curve segments
Kinematics stay on the host. For each actuator the host fits **cubic Hermite segments** to the actuator's joint-space position over time, within a per-actuator tolerance (default ¼ microstep, or the encoder equivalent). A segment is:
- its duration (VLQ ticks),
- the **end position** as an exact integer change in **substeps** (1/256 microstep), so knots inside a move needn't fall on whole microsteps,
- the **end velocity** in substeps per second (SVLQ).

The start position and velocity come from the previous segment, so velocity is continuous by construction and rounding can't build up over many segments.

How the host builds them (`CurveFitter`, `TrajectoryEncoder`):
- Moves are solved together, so the motion only stops where it has to (a reversal, the end of a batch, a command that takes time). Each stepper's planned motion is sampled at every point of the solved moves (about every 0.1 mm or 0.1°) and smoothed with a box window (the machine's smooth time, 20 ms by default): the smoothed position at t is the average of the planned position over the last window, which removes the velocity jumps at junctions. The steppers lag the plan by about half a window while moving, and the last move before rest is a window longer so they settle.
- The smoothed motion is cut into **trajectory slices** (`TrajectorySlice`), not per move command: a slice is one `MOVE` for each board with a stepper that moves, all covering the same stretch of time, and is one queued command on each board, so boards number, acknowledge, complete and cancel slices. Slices are cut at every queued command that isn't a move (which runs between two slices, at its `AtClock` tick), and otherwise as long as fits (20 segments and a queued command per board) up to 0.5 s; a full slice ends at a move's end in its second half instead, so the host can plan the rest again from there after a speed factor change. One slice can hold many short moves, and a long move spans several.
- Move commands send nothing: each is a point on the stream, at its planned end plus half the smoothing window (where the steppers are), and resolves once the slice that passes it completes. A command that takes time or needs the machine at rest waits until the smoothed motion has settled. All of a machine's queued commands and slices run one after another on one timeline, so a slice that only moves one board still starts when the slice before it ends on another.
- Knots are samples, with their position and velocity rounded to integers and their time to a board tick from the start of the slice, so the board's curve passes exactly through every knot. Each segment is as long as the tolerance allows, checked against every sample it spans, and at most 1 s.
- Each slice ends on a **whole substep**, and on a **whole microstep** where the motion comes to rest: the rounding is spread linearly along the slice, the next slice starts exactly there, and its first segment starts at the previous slice's end velocity. So from rest to rest a stepper's position on the board is the rounded position of where the planner put it. The host records where each slice leaves its steppers, which tells it where a stepper that stops mid-motion is in its own frame.
- In each `MOVE` the steppers mask lists the board's steppers that move, and each one's segments follow, lowest stepper first, adding up to exactly the `MOVE`'s duration (independent knots per stepper, without nested repeats).
- Durations use the board's nominal clock rate from `IDENTIFY_RESPONSE`. *To be decided with several boards:* converting at the rate clock sync measures, so boards that move together don't drift apart during long continuous motion.

## On the board
- **Steppers:** the curve evaluator calculates **exact step times** from each segment into a ring buffer of steps per stepper. The port is handed each step up to its **step lead** (`hal::step_lead_us()`) before the step's tick and makes it at that tick. A port without PIO drains the same buffers with timer DMA or a single timer interrupt.
	- Built (`core/motion.hpp`, `StepGenerator`): a stepper steps when its curve crosses **halfway between two microsteps**, so it is always on the microstep nearest its curve. Each segment is split where it turns, and in each stretch that only rises or only falls every crossing is solved with Newton's method kept inside the stretch, to a quarter tick. Step counts are integers: a segment always ends on the microstep of its end position, so rounding never adds or loses a step. Steps are calculated 2 ms ahead of the clock, a few at a time, into a queue of 256 per stepper, which the core hands to the port with `hal::step()` once each step is within the port's lead (0 on the desktop port, which records due ticks). A `MOVE` also starts that lead early and finishes that lead early (once all its steps are handed over), so the next `MOVE`'s first steps are on time; its timeline (`ends_at`, when the next command is due) doesn't move.
	- A scheduled command now starts exactly when it was due (its `AtClock` tick, or when the previous command finished), not when the board happened to poll, so curves and the commands after them don't drift.
	- If the queue is discarded mid-move (`PAUSE`, a fault, `CANCEL_FROM` of the running `MOVE`), the steppers stop at once or with the stop tail (see [[#Stopping mid-move]]). `EMERGENCY_STOP`, `MOTORS_DISABLE`, the board-side hold and a board fault that turns the motors off always stop at once: the steps not made yet are dropped.
	- **RP2040** (`ports/rp2040/rp2040_steppers.cpp`, `stepper.pio`): the step lead is 3 ms. Each driver gets one of the 8 PIO state machines the first time it steps, which takes over its step and direction pins. A word in its TX FIFO (8 deep) is one step: the direction level and a delay in clock cycles; the state machine sets the direction, waits, then makes a 2 µs pulse. Core 0 runs the firmware core (which calculates the steps) and puts each step into the driver's ring (512 steps); core 1 does nothing but move steps from the rings into the FIFOs, working out each delay: from the previous step's rising edge while the state machine is busy (so back to back steps keep exact time, to the cycle), or from now once it has stalled with nothing to do. A step whose tick has passed is made at once; a change of direction gets at least 1 µs before the step. Timing resolution is one clock cycle (8 ns at 125 MHz) within a run of steps and 1 µs from rest.
	- Steps handed to the port are counted as made. `EMERGENCY_STOP` and `MOTORS_DISABLE` drop the steps the core still holds, but the port still makes those it has (up to one lead); stops and tails start where those end.
	- *To be decided with the hardware milestone:* the evaluator uses double precision, which the RP2040 does in software; measure how many steps per second core 0 keeps up with, and switch to single precision or fixed point if it is too few. DMA from the rings would free core 1, which isn't needed yet.
- **Servos** (ODrive, hobby servos): the output samples the curve at the drive's own rate and sends position plus velocity and torque feedforward, which the curve gives exactly.
- **Virtual clock k** scales curve time: step times are calculated and made on the virtual clock (see [[#Virtual clock]]), and each step's real tick is worked out from today's k as it is made. Babysteps and k changes take effect after the step buffers' lead time (2 ms, plus the port's step lead), which is fine because both are ramped.
- **Babystep** moves a stepper by whole microsteps along its own little curve, a trapezoid (or a triangle if it is short) from rest to rest, limited by a babystep speed and acceleration set at setup (`StepperMotor.BabystepSpeed`, default the square corner speed and at most the instant-stop speed, and `StepperMotor.BabystepAcceleration`, default the maximum acceleration). Its steps go into their own queue of 32 and are made in tick order with the curve's steps, so the stepper follows the curve plus the offset. Babysteps asked for during a ramp start a new ramp where it ends. The board counts babysteps apart from the curves, so its reported positions (`STEPPER_POSITIONS`) stay the planned ones.
- The evaluator is a single `motion_service()` function, run from the core's poll; ports time the steps it makes (the RP2040 with PIO fed from core 1). Single-core boards may run it in a low-priority interrupt.

## Running out of commands mid-motion
If a board's buffer runs dry while an actuator is moving (a `MOVE` ends with a stepper moving and no `MOVE` is buffered after it, with only commands that finish at once in between: `SET_TIME_SCALE`, `CONFIG_STEPPER`, `CONFIG_STOP_TAIL`, `CONFIG_TMC_UART`, `CONFIG_THERMISTOR`, `CONFIG_HEATER`, `CONFIG_TEMPERATURE_FAN`, `SET_TARGET_TEMP`, `TURN_HEATER_OFF`, `QUEUED_SET_PIN_OUTPUT` and `MARKER` can run between two `MOVE`s while the steppers keep moving), it stops as below, sends `FAULT_REPORT` with `RAN_DRY`, and pauses with its drivers enabled. The host maps `RAN_DRY` to `CommunicationFailed`: it didn't deliver the next `MOVE` in time, which the recovery deadline should normally prevent.

## Stopping mid-move
A board that stops mid-move (`PAUSE`, a fault that leaves the motors on, `CANCEL_FROM` of the running `MOVE`, or running dry):
- if every stepper is below its **instant-stop speed** (a per-stepper hardware limit for stopping without lost steps, at least `SquareCornerSpeed`, checked at setup; `StepperMotor.InstantStopSpeed`, default `SquareCornerSpeed`), it stops at once;
- otherwise it runs a **stop tail**: every moving stepper slows linearly to rest over the same machine-wide time **T_stop**, from the microstep it is on and the speed its curve had. Every board ramps down over the same T_stop, so the actuators slow in proportion and the tool coasts straight along its current direction. T_stop is computed by the host as the maximum over steppers of (maximum speed ÷ `StopTailDeceleration`, default the maximum acceleration) and sent to every board with `CONFIG_STOP_TAIL`. It is meant to be gentle, so the hardware never sees a sudden stop. The cost is overshoot of about v·T_stop/2 along the current direction. Nothing else starts on the board until the tail ends.
	- *To be decided:* boards stopped by a pause each start their tail when the `PAUSE` arrives, not at one shared tick, and each board decides instant or tail from its own steppers.

Either way steps stay counted and axes stay homed:
- The board reports `moving` in its `STATUS_REPORT` while a tail runs, then, at rest, `STEPPER_POSITIONS` and `STATUS_REPORT` again.
- The host counts each board stepper's position in substeps as the commands that move it resolve (`MachineIo.StepperSubsteps`, `StepperPositions.Track`), so a command may end between microsteps. A stepper at rest is always on a whole microstep, so the board reports microsteps; the difference from the reported position (in substeps) is how far each stepper got, and `StepperPositions.Apply` moves its actuator that far and runs forward kinematics to put the axes there, still homed.
- After a pause the host does this once every board has reported `Paused` at rest, then plans the unfinished commands again from there (moves go to absolute targets, so a move that was cut short finishes from where it stopped). This replaced unhoming when a pause stopped boards partway through a command spanning several boards.
- After a fault it waits for every connected board to report at rest (`MachineIo.BoardsYetToStop`); a `ClearFaultsImmediateCommand` sent meanwhile waits for that too, and fails if the machine stops again first.

Setup warns (but doesn't refuse) when actuators that move together are on different boards, because they are then only coordinated as well as clock sync allows.

# Heaters
The board controls its heaters itself, so they stay safe whatever the host and the link do (`core/thermal.hpp`). Every 100 ms (real time) it works out each thermistor's temperature from its averaged samples and runs each temperature controller whose heater is on: Klipper's PID loop (the derivative smoothed over 2 s; the integral kept between 0 and what gives the maximum power on its own, and only growing while the output isn't clamped). The heater pin is switched by software PWM: on for the power's share of each PWM period (100 ms by default).

It faults (turning heaters and motors off, see `FAULT_REPORT`) when:
- a thermistor reads above its controller's maximum temperature, heater on or off: `HEATER_RUNAWAY` (entity: the controller; detail: the temperature in mK);
- a heater is on and its thermistor reads below the minimum temperature, or reads as disconnected or shorted (an ADC reading at either end): `THERMISTOR_OPEN` (entity: the thermistor's pin);
- the heater check fails (Klipper's `verify_heater`): while the heater is on and more than the hysteresis below its target, it must gain the heating gain every gain time; once it stops gaining, its error (kelvin seconds below target - hysteresis) may only add up to the maximum error: `HEATER_UNREACHABLE` if it never reached the target, `HEATER_RUNAWAY` if it fell away after reaching it.

A faulted board checks nothing until its faults are cleared, then faults again if the condition remains. `RESET` forgets every controller, and every thermistor but those temperature controlled fans read. The desktop port simulates each thermistor's ADC reading from the temperature a test sets (25 °C until then) through the thermistor's own model, so the whole path is tested.

## Temperature controlled fans
A temperature controlled fan (`CONFIG_TEMPERATURE_FAN`, such as a hotend fan that guards against heat creep) is a digital output the board switches itself every 100 ms, after the thermistors are read and before the heaters are controlled: on from its temperature up, off once its thermistor reads more than the hysteresis below it, unchanged in between, and on for a reading that means the thermistor is disconnected or shorted. Until its thermistor's first reading, its pin is left alone. It runs whatever the board is doing: paused, faulted, emergency stopped, after the board-side hold, or with no host at all. The host refuses to set such an output (it can't be live adjustable, and `QUEUED_SET_PIN_OUTPUT` isn't sent for it).

**Saved settings.** The board keeps its temperature controlled fans and the thermistors they read across power cycles (`core/settings.hpp`: a magic, a format version, the thermistors, the fans and a CRC16, at most 256 bytes; the Hal's `load_settings` and `save_settings`, the flash's last sector on the RP2040, memory that survives `epsilon_desktop_start` on the desktop port). At power-up it sets them up again and runs them, without a host. Other thermistors, heaters and everything else are not saved, so a board never heats by itself.
- `RESET` keeps the fans and the thermistors they read running, marked as kept, and forgets everything else. Each `CONFIG_THERMISTOR` and `CONFIG_TEMPERATURE_FAN` from the host confirms the one on its pin (the same thermistor set up again keeps its reading, so its fans don't wait).
- Once the board's thermistors and fans have been left unchanged for 5 s (`SETTINGS_SAVE_DELAY_MS`) after a `RESET` or a change, with the steppers at rest, the settings **settle**: the fans the host didn't set up again are switched off and dropped, kept thermistors no fan reads are dropped, and the rest is saved if it differs from what was saved (so connecting the same machine again writes nothing, and a board that never had fans never writes its flash). Without a host nothing settles, so saved fans run until a host has set the board up.
- A kept fan gives way at once to a host that uses its pin for something else (a heater, a stepper, a pin output or a blink), and a kept thermistor or fan makes room for one the host sets up when every slot is full.
- On the RP2040 a save erases and writes one flash sector (about 50 ms with interrupts off); core 1, which feeds the step state machines, is parked in RAM meanwhile (`flash_safe_execute`, set up with `flash_safe_execute_core_init` on core 1). Only saving may block in the Hal, and only at rest.

*Not built yet:* PID autotuning, fan speeds between off and on for temperature controlled fans, and refusing cold extrusion on the host.

# Recovery
See the recovery flow diagram for the whole sequence. In short, for a machine whose board B goes silent:

1. B is lost when its resends run out (20 with nothing received, see [[#Link]]), a send to it fails, or (once it has answered a clock sync) after 5 s of silence. A running machine keeps running and the host keeps streaming to the other boards (a machine that is pausing or paused faults at once).
2. Let C be the first command B doesn't hold: the host counts a command as held once every frame carrying it is acked (`BoardIo.CommandsHeld`). The deadline is **50 ms** before C is due to start (`Constants.RECOVERY_DEADLINE_SECONDS`, 3 to 5 round trips). The rule applies to every board, lost or not: a command that isn't on all of its boards by then would start on some and not others. If C's start isn't known (it waits for the board's previous command, before clock sync or behind a conditional command), the deadline is when B is found lost.
3. If B comes back before that deadline with the same restart id, its link resends whatever it missed, the host logs a warning, and motion never stops.
4. Otherwise the host sends `CANCEL_FROM` to every board that has any of C and the commands after it (in each board's own command numbers: from its first such command to the next number it would send), latches `CommunicationFailed` and stops the machine. Every board finishes C − 1, then stops. Moves start and end at rest today, so C − 1 ends at rest. The host plans again from the state after C − 1, and faults can be cleared once C − 1 has finished and every board is connected.
	- Commands are scheduled so that none starts before an earlier one (`MachineIo.LastScheduledStart`), so at the deadline none of the cancelled commands has started on any board.
	- `CANCEL_FROM` must reach a board before the cancelled commands' frames, which may still be on their way (a lost board gets them all at once when it returns). So until the board acks it, an unsequenced copy goes ahead of every frame the host sends it (`BoardIo.SendImmediateAhead`). Unsequenced frames are acted on at once, and `CANCEL_FROM` is harmless to repeat.
	- Scheduled commands start at least 250 ms after they are sent (`SCHEDULE_LEAD_SECONDS`), which leaves about four resend timeouts before the deadline.
5. The host polls B every second. If the host's 5-minute hold expires first, it sends `EMERGENCY_STOP` to the other boards and unhomes everything.
6. When B answers: if it rebooted (new restart id), its own timeout fired or the hold expired, the machine is rebuilt (`RESET` to every board, setup again, home again). If the host still tracks everything B holds (only `CANCEL_FROM` happened), B carries on and its link sends it what it missed. Otherwise (the machine faulted some other way while B was lost, such as a pause that B never confirmed, and discarded commands B may still run on its own) the host pauses B and waits for it to report at rest: its `STEPPER_POSITIONS` say where its steppers stopped, however many of the discarded commands it ran, and the axes move there, still homed (as after any stop, see [[#Stopping mid-move]]).
7. Then, with every board back, the host compares each board's last finished command (from its `STATUS_REPORT`) with the commands spanning several boards that it discarded while B was lost (`InterruptedCommand`, recorded from the messages each still had pending). If the boards finished different amounts of one, each actuator's position is still known, but the path between them was not followed: the host latches `PathInterrupted` for the user to check the machine (and the work) before clearing faults.
8. The user clears faults, and the host **replans from the end of C − 1** rather than resending C, whose start ticks and entry velocity are stale.

**First contact:** whenever a host starts, it sends `RESET` to every board it hasn't configured during this session, which covers the host process restarting while boards kept running.

# Clock synchronization
Each board keeps a free-running 64-bit tick counter at the clock frequency it reports in `IDENTIFY_RESPONSE` (1 MHz on the RP2040). The host sends `CLOCK_SYNC_REQUEST` every 0.2 s for the first four samples, then every second, and fits the board's clock from the replies (`ClockSync`):
- Each reply is a sample: the host time halfway between sending the request and receiving the reply, and the board's tick. The last 16 are kept.
- Host times convert to ticks through the sample with the shortest round trip, at the fitted frequency.
- The frequency is the least-squares slope of ticks against host time, once the samples span at least 2 s; until then, or if the fit is more than 1% from the nominal frequency, the nominal frequency is used. The host logs each board's measured clock once it is first fitted.

Once a board is synchronized, its queued commands use `AtClock` timing, so a command on several boards starts at the same moment on each. Before then, and while a conditional command is unresolved on that board, they use `AfterPrevious`. `CLOCK_SYNC_RESPONSE` carries the full 64-bit tick count; queued commands carry only deltas (see [[#Queued commands]]).

## Heartbeat, restart id and the board-side hold
Clock sync requests are also the host's heartbeat. How the host finds a board lost and recovers it is in [[#Recovery]]. The board's part:
- **Restart id:** a random number the board picks at power-up and reports in every `CLOCK_SYNC_RESPONSE` and `IDENTIFY_RESPONSE`. A different id tells the host the board rebooted and lost its configuration, and the host rebuilds the machine.
- **Board-side hold:** if a board hears nothing from the host for 5 minutes, it shuts down safely (heaters off, motors off), discards its command buffer and sets the communication-timeout flag in `CLOCK_SYNC_RESPONSE` until `RESET`. Until then it keeps its heaters, motor positions and configuration. Any intact frame counts as hearing from the host. The board keeps its watches, link session and restart id, and the host rebuilds the machine when it sees the flag.

# Virtual clock
Each board runs its queued schedule (`AtClock` start ticks, and later the times inside curve segments) on a **virtual clock** that advances at rate k (0.1 to 1) relative to its real tick counter. k is 1 unless the user slowed the machine down (`SetSpeedFactorImmediateCommand`). Changes of k are ramped at the given rate, never jumped, because a jump in speed would need infinite acceleration. Every board receives the same changes at the same virtual ticks, so motion on several boards stays in step: `SET_TIME_SCALE_NOW` carries a shared start time (converted to each board's real ticks by the host), and `SET_TIME_SCALE` starts where it is scheduled in the queue.

Every scheduled command runs on the virtual clock: its start (`AtClock`, or `AfterPrevious` from when the previous command finished) and its duration, so k scales curves, stop tails, babystep ramps and `BLINK_PIN` alike. Heaters, timeouts (including those of `MOVE_INTO_ENDSTOPS`, `PROBE` and `WAIT_FOR_TEMP`), clock sync replies and the board's communication timeouts use real time. Completion ticks are reported in real ticks.

A board returns k to 1, and its virtual clock to its real clock, whenever it discards its command buffer (`PAUSE`, `EMERGENCY_STOP`, `CLEAR_FAULTS`, `RESET`, a fault).
