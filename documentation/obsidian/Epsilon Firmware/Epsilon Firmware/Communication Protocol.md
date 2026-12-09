This page specifies protocol v2: how the host ([[EpsilonEngine]]) and the microcontroller boards talk to each other. The reasons behind each choice, and the alternatives that were rejected, are in [[Communication Protocol v2]].

> **Status:** stages 1 and 2 are built: the schema, framing and link run on both sides, and the engine talks to boards in v2 with one message per frame. Packing, `PROGRESS`, `IDENTIFY`, curve segments and the rest of recovery follow in later stages (see [[To Do]]); update this page as each stage settles the details marked *to be decided*. [[Communication Protocol v1]] is no longer used.

The board firmware (C++, in `src_mcu`) and the host (C#, in `src_host`) implement the same layers. Both read the same message definitions from one file, `protocol.def`.

Diagrams (editable in draw.io):
- `documentation/drawio/Communication Architecture.drawio`: the layers, the data at each stage and which thread owns it, on the host and on the board.
- `documentation/drawio/Communication Recovery Flow.drawio`: connecting, streaming, losing a board mid-stream and recovering, for a machine with two boards.

# Layers

```mermaid
flowchart LR
    Cmd["Commands (QueuedCommand)"] -- "CommunicationSchema.Encode" --> Msg["Messages"]
    Msg -- "Packing.PackFrames" --> Frm["Frames ≤ 64 B"]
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
| n | The payload: one message until packing (stage 3), then one or more. Empty for an ack-only frame |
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
- They carry **no command number**. The link delivers them in order without gaps, so the board numbers them itself: the nth queued frame it receives in a session is number n (from 0), including frames it drops (see [[#Link]]); a frame it refuses for lack of space gets its number when it is accepted. `COMMAND_COMPLETE`, `COMMAND_RESULT`, `STATUS_REPORT` and later `PROGRESS` and `CANCEL_FROM` use a **16-bit running count**, which the host extends to 64 bits from its own count of queued frames sent (there are never 32,768 unfinished commands). A new link session starts both counts at 0 again.
- Each starts with its timing: a mode byte, then a VLQ. Stage 2: mode 0 (`AfterPrevious`) waits that many ticks after the previous queued command finished; mode 1 (`AtClock`) starts when the board's virtual clock reaches that tick (at once if it has passed). *Planned:* a **delta in ticks from the previous queued command's start**, so it is usually 2 to 4 bytes and never wraps.
- Until packing (stage 3), a queued command travels alone in a frame whose payload is the timing and the message, so a queued message can be at most `CommandTiming.MAX_QUEUED_MESSAGE_LENGTH` (46) bytes and an immediate one 57. `QueuedCommand.WithMessages` refuses longer ones when the command is queued (for example homing more than a few endstops on one board).
- A command too big for one frame is split across frames. Each part carries a "last part" flag, and the board starts a command only once it holds every part, so a board that loses the host mid-command never runs half a command.
- The host only sends a queued command if it believes the board's buffer has room. Each command takes its frame payload's length (timing and message). Stage 2: the size comes from `ICommunicator.BoardCommandBufferSize` (the firmware's is 4096 bytes), and the board reports freed space with `BUFFER_BYTES_FREED` after each command's completion. Discarding its buffer frees everything without a message; the host forgets its count at the same time. *Planned:* the size comes from `IDENTIFY` and freed space from `PROGRESS`.
- When a command finishes, the board sends `COMMAND_COMPLETE` (or `COMMAND_RESULT` for a conditional command) and then `BUFFER_BYTES_FREED`. It waits until its link has room for both. Everything the board sends is in order, so a `STATUS_REPORT` never overtakes a completion.

## Immediate commands
Acted on as soon as they arrive, outside the command buffer. Existing ones keep their meaning from [[Communication Protocol v1]] (`EMERGENCY_STOP`, `PAUSE`, `RESUME`, `CLEAR_FAULTS`, `BABYSTEP`, `STATUS_QUERY`, `CLOCK_SYNC_REQUEST`, `SET_TIME_SCALE_NOW`, `SET_TEMPERATURE_OFFSET`, `SET_PIN_OUTPUT`, `RESET`). New ones:

| Name | Payload | Board behaviour |
|---|---|---|
| `IDENTIFY` | none | Reply with `IDENTIFY_RESPONSE`. |
| `CANCEL_FROM` | command count (16-bit) | Discard buffered commands from that count onward, and any that arrive later, but keep running the ones before it. |
| `HEATERS_OFF` | none | Turn every heater off. Motors and positions are untouched. |
| `MOTORS_DISABLE` | none | Disable every motor driver. Positions are lost. |
| `WATCH_PIN` | pin id, debounce, edges to report | Start (or stop) reporting a digital input's changes with `PIN_CHANGED`. |

## Messages from the board

| Name | Payload |
|---|---|
| `IDENTIFY_RESPONSE` | firmware version (text), schema hash (32-bit), restart id (32-bit, random at power-up), clock frequency, command buffer bytes, curve evaluation capability, maximum actuators, MCU unique id, then the pin list: each pin's name (such as `GPIO5`) and capability flags (PWM, ADC, step output, UART, ...) |
| `PROGRESS` | command count of the last finished queued command (16-bit), total buffer bytes freed, tick. Cumulative, so a lost or skipped report heals itself. Sent when something changes, at most about every 10 ms. Replaces v1's `COMMAND_COMPLETE` and `BUFFER_BYTES_FREED`. |
| `COMMAND_RESULT` | command count, status (`Success`, `TimedOut`, `Failed`), completion tick, command-specific data. Conditional commands only. |
| `FAULT_REPORT` | fault code (fixed numbers assigned in `protocol.def`, mapped to [[FaultType]]), entity id (VLQ), tick, optional detail. One per fault; a board can report several. |
| `PIN_CHANGED` | pin id, new level, tick at which the level settled |
| `STATUS_REPORT` | run state (`Running`, `Paused`, `EmergencyStopped`, `Faulted`) as in v1. *Why* a board faulted comes from `FAULT_REPORT`. |
| `CLOCK_SYNC_RESPONSE`, `DISPLAY_TEXT`, `ERROR` | as in v1. `ERROR` is for protocol and firmware errors, not machine faults. |

`SET_TARGET_TEMP` gains a temperature controller id.

## Versions
On connecting, the host sends `IDENTIFY`. If the board's schema hash or firmware version doesn't match the host's, the host latches `FaultType.ProtocolMismatch` on that board: it stays connected (so `STATUS_QUERY`, `IDENTIFY` and reflashing still work) but every queued command is refused until it is reflashed.

## What the board knows before a host connects
Anything known before a host connects is reported by the board, never configured by the host:
- **Hardware facts:** clock frequency, buffer sizes, evaluation capability, unique id, and the pin list with each pin's capabilities. Setup commands and scripts refer to pins **by name**; the host turns names into the 1-byte ids used on the wire, and a setup command naming a missing pin or one without the needed capability fails validation before anything is sent.
- **The safe state at boot:** every output off, heaters off, motors disabled.
- **How to reach it:** USB, or UART with a baud rate, compiled in.
- **The board-side hold** (5 minutes): compiled in as a default because it may apply before any host connects.

Everything else (what each pin is for, steps per mm, thermistor tables, PID values, T_stop, instant-stop speeds) comes from the host at setup.

# Motion
## Curve segments
Kinematics stay on the host. For each actuator the host fits **cubic Hermite segments** to the actuator's joint-space position over time, within a per-actuator tolerance (default ¼ microstep, or the encoder equivalent). A segment is:
- its duration (VLQ ticks),
- the **end position** as an exact integer change in actuator units,
- the **end velocity** (fixed point).

The start position and velocity come from the previous segment, so velocity is continuous by construction and rounding can't build up over many segments.

## On the board
- **Steppers:** the curve evaluator calculates **exact step times** from each segment into a ring buffer of step intervals. The RP2040 port drains it with PIO and DMA, so there are no per-step interrupts and the timing resolution is one PIO cycle. A port without PIO drains the same buffers with timer DMA or a single timer interrupt.
- **Servos** (ODrive, hobby servos): the output samples the curve at the drive's own rate and sends position plus velocity and torque feedforward, which the curve gives exactly.
- **Virtual clock k** scales curve time as step times are calculated (see [[Communication Protocol v1#Virtual Clock]] for the rules, which are unchanged). Babystep offsets and k changes take effect after the step buffers' lead time (a few milliseconds), which is fine because both are ramped.
- **Babystep** adds an offset to the evaluated position, ramped with a small trapezoid limited by the actuator's `SquareCornerSpeed` and a babystep acceleration set at setup.
- The evaluator is a single `motion_service()` function. The `Hal` decides how it runs: on core 1 on dual-core boards, or in a low-priority interrupt on single-core boards.

## Running out of commands mid-motion
If a board's buffer runs dry while an actuator is moving:
- if every actuator is below its **instant-stop speed** (a per-actuator hardware limit for stopping without lost steps, at least `SquareCornerSpeed`), it stops at once;
- otherwise it runs a **stop tail**: every actuator decelerates linearly to zero over the same machine-wide time **T_stop**. Every board ramps down over the same T_stop from the same tick, so the actuators slow in proportion and the tool coasts straight along its current direction. T_stop is computed by the host as the maximum over actuators of (maximum speed ÷ `StopTailDeceleration`) and sent to every board at setup. It is meant to be gentle, so the hardware never sees a sudden stop. The cost is overshoot of about v·T_stop/2 along the current direction.

Either way steps stay counted and axes stay homed. The board reports `Paused` and the host latches a fault.

Setup warns (but doesn't refuse) when actuators that move together are on different boards, because they are then only coordinated as well as clock sync allows.

# Recovery
See the recovery flow diagram for the whole sequence. In short, for a machine whose board B goes silent:

1. B is lost when its resends run out (20 with nothing received, see [[#Link]]), a send to it fails, or (once it has answered a clock sync) after 5 s of silence. The host keeps streaming to the other boards. *Stage 2:* a lost board faults the machine at once (`CommunicationFailed`); steps 2 to 4 come later.
2. Let C be the first command B doesn't hold. The host waits until about **50 ms** (3 to 5 round trips) before C is due to start.
3. If B comes back before that deadline with the same restart id, the host resends B's unacked frames, logs a warning, and motion never stops.
4. Otherwise the host sends `CANCEL_FROM C` to every other board (in each board's own command count) and latches `CommunicationFailed`. Every board finishes C − 1 at the same tick, then stops at once or runs its stop tail, keeping positions.
5. The host polls B every second. If the host's 5-minute hold expires first, it sends `EMERGENCY_STOP` to the other boards and unhomes everything.
6. When B answers: if it rebooted (new restart id), its own timeout fired or the hold expired, the machine is rebuilt (`RESET` to every board, setup again, home again). Otherwise the host pauses B and reads each board's last finished command.
7. If the boards finished different commands (possible because B may have received frames whose acks were lost), each actuator's position is still known, but the path between them was not followed: the host keeps positions and latches a fault for the user to check the machine.
8. The user clears faults, and the host **replans from the end of C − 1** rather than resending C, whose start ticks and entry velocity are stale.

**First contact:** whenever a host starts, it sends `RESET` to every board it hasn't configured during this session, which covers the host process restarting while boards kept running.

# Clock synchronization
Unchanged from [[Communication Protocol v1#Clock Synchronization]]. `CLOCK_SYNC_RESPONSE` still carries the full 64-bit tick count; queued commands carry only deltas.
